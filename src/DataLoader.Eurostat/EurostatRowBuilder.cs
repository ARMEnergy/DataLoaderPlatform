using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DataLoader.Eurostat;

/// <summary>
/// A payload's structure, validated against the descriptor and the probe (design §3.5 checks 1-4, 6, 8
/// and the label part of 7), and turned into what pass 2 and the apply need: the code of every
/// category position, the row-major multipliers, the period bounds, the token and the two
/// label TVPs. Building it never touches <c>value</c>.
/// </summary>
internal sealed class EurostatReleaseLayout
{
    /// <summary>The largest cube decoded (Π size). ti/te are 6,179,848 cells; this bounds the duplicate bitset at 12.5 MB.</summary>
    public const long MaxCubeCells = 100_000_000;

    public const int MaxCodeLength = 20;
    public const int MaxLabelLength = 150;
    public const int MaxFlagLength = 10;
    public const int MaxConfStatusLength = 4;
    public const int MaxStatusKeyLength = 16;
    public const int MaxStatusLabelLength = 200;
    public const int MaxTitleLength = 400;
    public const int MaxDsdVersionLength = 20;

    /// <summary>The SDMX id charset (design §3.5 check 7).</summary>
    private static readonly Regex CodePattern = new(@"^[A-Za-z0-9_@$\-]{1,20}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private EurostatReleaseLayout() { }

    public required EurostatDatasetDescriptor Dataset { get; init; }

    /// <summary>The release the payload carries (equal to the probe's, or the unit fails).</summary>
    public required EurostatReleaseToken Token { get; init; }

    /// <summary>The payload's own <c>OBS_COUNT</c>: the number of cells with a value.</summary>
    public required long ObsCount { get; init; }

    /// <summary>The primary probe's <c>OBS_COUNT</c>; null when the token came from the fallback probe.</summary>
    public long? ProbeObsCount { get; init; }

    /// <summary>Codes of each NON-time dimension, by category position.</summary>
    public required string[][] Codes { get; init; }

    /// <summary>Boxed first-of-month <see cref="DateTime"/> of each time position (one box shared by every row).</summary>
    public required object[] Periods { get; init; }

    public required long[] Sizes { get; init; }
    public required long[] Multipliers { get; init; }
    public required long CellCount { get; init; }
    public required DateTime PeriodOldest { get; init; }
    public required DateTime PeriodLatest { get; init; }

    /// <summary><c>arm.DimensionCode_Type</c>: (DimensionId, Code, LabelEn, Position), every non-time code.</summary>
    public required DataTable CodesTable { get; init; }

    /// <summary><c>arm.StatusLabel_Type</c>: (Status, LabelEn), from <c>extension.status.label</c>. May be empty (chdd).</summary>
    public required DataTable StatusLabelsTable { get; init; }

    /// <summary>Flat index → status string. Pass 2 REMOVES each entry it uses; the rest are status-only cells.</summary>
    public required Dictionary<long, string> Status { get; init; }

    /// <summary>Each distinct status string split at its first '|' (validated up front).</summary>
    public required IReadOnlyDictionary<string, (string? Flag, string? Conf)> StatusParts { get; init; }

    public string? Title { get; init; }
    public string? DsdVersion { get; init; }
    public int CodeCount => CodesTable.Rows.Count;

    /// <summary>Non-fatal findings (period gaps, bounds that disagree with the annotations, truncated title).</summary>
    public required IReadOnlyList<string> Warnings { get; init; }

    /// <summary>
    /// Validates <paramref name="structure"/> and builds the layout. Throws
    /// <see cref="EurostatUnitException"/> naming the first problem; nothing has been staged yet.
    /// </summary>
    public static EurostatReleaseLayout Create(
        EurostatDatasetDescriptor dataset, JsonStatStructure structure, EurostatProbeResult probe)
    {
        var code = dataset.Code;
        string Fail(string problem) => $"{code}: {problem}. Nothing was staged.";
        var warnings = new List<string>();

        if (probe.Token is not { } probeToken)
            throw new InvalidOperationException($"{code}: a layout needs a successful probe.");

        // ---- check 1: a dataset body ------------------------------------------------------------
        if (structure.Class != "dataset")
            throw new EurostatUnitException(Fail($"the body is not a JSON-stat dataset (class '{structure.Class ?? "(none)"}')"));
        if (structure.DatasetId is { } bodyId && !string.Equals(bodyId, code, StringComparison.OrdinalIgnoreCase))
            throw new EurostatUnitException(Fail($"the body is dataset '{bodyId}', not '{code}'"));
        if (!structure.HasValue)
            throw new EurostatUnitException(Fail("the body has no 'value'"));

        // ---- check 2: dimensions, in the descriptor's order exactly --------------------------
        var ids = structure.Ids ?? throw new EurostatUnitException(Fail("the body has no 'id'"));
        if (!ids.SequenceEqual(dataset.DimensionIds, StringComparer.Ordinal))
            throw new EurostatUnitException(Fail(
                $"the dimensions are [{string.Join(",", ids)}], not [{dataset.DimensionOrder}]. A new, removed or " +
                "reordered dimension is a DSD change and needs a schema change (sql/Eurostat 001-003 and EurostatDescriptors)"));

        // ---- check 3: sizes and category bijections -----------------------------------------
        var sizes = structure.Sizes?.ToArray() ?? throw new EurostatUnitException(Fail("the body has no 'size'"));
        if (sizes.Length != ids.Count)
            throw new EurostatUnitException(Fail($"'size' has {sizes.Length} entries for {ids.Count} dimensions"));

        for (var i = 0; i < sizes.Length; i++)
            if (sizes[i] <= 0)
                throw new EurostatUnitException(Fail(
                    $"dimension '{ids[i]}' has size {sizes[i]}: the bad-filter shape (API §6.1). This loader sends no filter, so " +
                    "it is vendor drift, and never an empty success"));

        long cells = 1;
        foreach (var size in sizes)
        {
            if (cells > MaxCubeCells / size)
                throw new EurostatUnitException(Fail($"the cube has more than {MaxCubeCells:N0} cells (size [{string.Join(",", sizes)}])"));
            cells *= size;
        }

        var multipliers = new long[sizes.Length];
        multipliers[^1] = 1;
        for (var i = sizes.Length - 2; i >= 0; i--)
            multipliers[i] = multipliers[i + 1] * sizes[i + 1];

        var codes = new string[dataset.NonTimeDimensionCount][];
        var codesTable = NewCodesTable();

        for (var d = 0; d < ids.Count; d++)
        {
            var id = ids[d];
            if (!structure.Dimensions.TryGetValue(id, out var dimension))
                throw new EurostatUnitException(Fail($"'dimension' has no entry for '{id}'"));

            var byPosition = ByPosition(dimension, sizes[d], Fail);

            if (id == EurostatDatasetDescriptor.TimeDimension) continue;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // the database collation is CI
            for (var p = 0; p < byPosition.Length; p++)
            {
                var c = byPosition[p];
                if (!CodePattern.IsMatch(c))
                    throw new EurostatUnitException(Fail(
                        $"{id} code '{EurostatHttp.Quote(c)}' is not an SDMX id of at most {MaxCodeLength} characters [A-Za-z0-9_@$-]"));
                if (!seen.Add(c))
                    throw new EurostatUnitException(Fail($"{id} codes '{c}' collide case-insensitively (the database collation is CI)"));

                if (!dimension.Labels.TryGetValue(c, out var label) || string.IsNullOrWhiteSpace(label))
                    throw new EurostatUnitException(Fail($"{id} code '{c}' has no EN label"));
                if (label.Length > MaxLabelLength)
                    throw new EurostatUnitException(Fail(
                        $"{id} code '{c}' has a {label.Length}-character label; Mako's label columns hold {MaxLabelLength}"));

                codesTable.Rows.Add(id, c, label, p);
            }

            codes[d] = byPosition;
        }

        // ---- check 6: freq and time codes ------------------------------------------------------
        foreach (var freq in codes[0])
            if (!dataset.AllowedFreq.Contains(freq, StringComparer.Ordinal))
                throw new EurostatUnitException(Fail(
                    $"freq code '{freq}' is not one of [{string.Join(",", dataset.AllowedFreq)}]; the table holds monthly periods only"));

        var timeCodes = ByPosition(structure.Dimensions[EurostatDatasetDescriptor.TimeDimension], sizes[^1], Fail);
        var periods = new object[timeCodes.Length];
        var periodSet = new HashSet<DateTime>();
        DateTime oldest = DateTime.MaxValue, latest = DateTime.MinValue;
        for (var p = 0; p < timeCodes.Length; p++)
        {
            if (!EurostatTime.TryParsePeriod(timeCodes[p], out var period))
                throw new EurostatUnitException(Fail($"time code '{EurostatHttp.Quote(timeCodes[p])}' is not YYYY-MM with a month of 01-12"));
            if (!periodSet.Add(period))
                throw new EurostatUnitException(Fail($"time code '{timeCodes[p]}' repeats"));
            periods[p] = period;
            if (period < oldest) oldest = period;
            if (period > latest) latest = period;
        }

        var span = EurostatTime.MonthsBetween(oldest, latest) + 1;
        if (span != periodSet.Count)
            warnings.Add($"{code}: the time categories have gaps ({periodSet.Count} months between " +
                         $"{EurostatTime.Period(oldest)} and {EurostatTime.Period(latest)}, which span {span})");

        // ---- check 4: the token ------------------------------------------------------------------
        if (!EurostatTime.TryParseVendorTimestamp(structure.Updated, out var updated))
            throw new EurostatUnitException(Fail($"'updated' ('{EurostatHttp.Quote(structure.Updated)}') is not yyyy-MM-ddTHH:mm:ss±hhmm"));

        DateTimeOffset? payloadStructure = null;
        if (structure.Annotations.TryGetValue(EurostatDataflowParser.UpdateStructure, out var usAnnotation) && usAnnotation.Date is not null)
        {
            if (!EurostatTime.TryParseVendorTimestamp(usAnnotation.Date, out var us))
                throw new EurostatUnitException(Fail(
                    $"UPDATE_STRUCTURE ('{EurostatHttp.Quote(usAnnotation.Date)}') is not yyyy-MM-ddTHH:mm:ss±hhmm"));
            payloadStructure = us;
        }

        var tokenMismatch =
            updated.UtcDateTime != probeToken.UpdateData.UtcDateTime ||
            (probeToken.UpdateStructure is { } probeStructure &&
             payloadStructure?.UtcDateTime != probeStructure.UtcDateTime);
        if (tokenMismatch)
            throw new EurostatUnitException(Fail(
                $"the payload is release data={EurostatTime.Iso(updated)} struct={EurostatTime.Iso(payloadStructure)} but the " +
                $"{probe.Source} probe said {probeToken}. A stale cache node or a release landing between probe and download; " +
                "the next slot re-probes"));

        var token = new EurostatReleaseToken(updated, payloadStructure ?? probeToken.UpdateStructure);

        foreach (var duplicate in structure.DuplicateAnnotationTypes)
            throw new EurostatUnitException(Fail($"annotation {duplicate} appears more than once in the payload"));

        // ---- check 5 (first half): the payload's OBS_COUNT, against the primary probe's ----------
        if (!structure.Annotations.TryGetValue(EurostatDataflowParser.ObsCount, out var obsAnnotation) ||
            !long.TryParse(obsAnnotation.Title, NumberStyles.None, CultureInfo.InvariantCulture, out var obsCount))
            throw new EurostatUnitException(Fail("the payload has no integer OBS_COUNT annotation, so completeness cannot be proven"));
        if (probe.ObsCount is { } probeCount && probeCount != obsCount)
            throw new EurostatUnitException(Fail(
                $"the payload's OBS_COUNT is {obsCount:N0} but the dataflow's is {probeCount:N0} under the same token"));
        if (obsCount < 1)
            throw new EurostatUnitException(Fail("OBS_COUNT is 0; every Eurostat dataset has values, so this is never an empty success"));

        // ---- check 8: period bounds against the annotations (warning only) ----------------------
        var annotatedOldest = structure.Annotations.GetValueOrDefault(EurostatDataflowParser.PeriodOldest)?.Title;
        var annotatedLatest = structure.Annotations.GetValueOrDefault(EurostatDataflowParser.PeriodLatest)?.Title;
        if ((annotatedOldest is not null && annotatedOldest != EurostatTime.Period(oldest)) ||
            (annotatedLatest is not null && annotatedLatest != EurostatTime.Period(latest)))
            warnings.Add($"{code}: the time categories run {EurostatTime.Period(oldest)}..{EurostatTime.Period(latest)} but the " +
                         $"annotations say {annotatedOldest ?? "?"}..{annotatedLatest ?? "?"}");

        // ---- check 7 (status part): every status string and label fits --------------------------
        if (structure.StatusProblem is { } statusProblem)
            throw new EurostatUnitException(Fail(statusProblem));

        var parts = new Dictionary<string, (string?, string?)>(StringComparer.Ordinal);
        foreach (var (index, status) in structure.Status)
        {
            if (index >= cells)
                throw new EurostatUnitException(Fail($"status[{index}] is outside the cube of {cells:N0} cells"));
            if (!parts.ContainsKey(status))
                parts[status] = SplitStatus(status, Fail);
        }

        var statusLabels = NewStatusLabelsTable();
        var statusKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // the database collation is CI
        foreach (var (status, label) in structure.StatusLabels)
        {
            if (!statusKeys.TryAdd(status, status))
                throw new EurostatUnitException(Fail(
                    $"status label keys '{EurostatHttp.Quote(statusKeys[status])}' and '{EurostatHttp.Quote(status)}' collide " +
                    "case-insensitively; arm.StatusLabel's key (and arm.StatusLabel_Type's) is case-insensitive (the database " +
                    "collation), so the apply would reject them"));
            if (status.Length is 0 or > MaxStatusKeyLength)
                throw new EurostatUnitException(Fail($"status label key '{EurostatHttp.Quote(status)}' is empty or over {MaxStatusKeyLength} characters"));
            if (string.IsNullOrEmpty(label) || label.Length > MaxStatusLabelLength)
                throw new EurostatUnitException(Fail($"the label of status '{status}' is empty or over {MaxStatusLabelLength} characters"));
            statusLabels.Rows.Add(status, label);
        }

        // ---- informational ---------------------------------------------------------------------
        var title = structure.Label;
        if (title is { Length: > MaxTitleLength })
        {
            warnings.Add($"{code}: the title is {title.Length} characters; stored truncated to {MaxTitleLength}");
            title = title[..MaxTitleLength];
        }

        var dsd = structure.DsdVersion;
        if (dsd is { Length: > MaxDsdVersionLength })
        {
            warnings.Add($"{code}: DSD version '{EurostatHttp.Quote(dsd)}' is over {MaxDsdVersionLength} characters; not stored");
            dsd = null;
        }

        return new EurostatReleaseLayout
        {
            Dataset = dataset,
            Token = token,
            ObsCount = obsCount,
            ProbeObsCount = probe.ObsCount,
            Codes = codes,
            Periods = periods,
            Sizes = sizes,
            Multipliers = multipliers,
            CellCount = cells,
            PeriodOldest = oldest,
            PeriodLatest = latest,
            CodesTable = codesTable,
            StatusLabelsTable = statusLabels,
            Status = structure.Status,
            StatusParts = parts,
            Title = title,
            DsdVersion = dsd,
            Warnings = warnings
        };
    }

    /// <summary>Codes by position: <c>category.index</c> must be a bijection onto 0..size−1 (check 3).</summary>
    private static string[] ByPosition(JsonStatDimension dimension, long size, Func<string, string> fail)
    {
        if (dimension.Index.Count != size)
            throw new EurostatUnitException(fail(
                $"dimension '{dimension.Id}' has {dimension.Index.Count} categories but size {size}"));

        var byPosition = new string?[size];
        foreach (var (c, position) in dimension.Index)
        {
            if (position < 0 || position >= size)
                throw new EurostatUnitException(fail($"dimension '{dimension.Id}': code '{c}' has position {position}, outside 0..{size - 1}"));
            if (byPosition[position] is not null)
                throw new EurostatUnitException(fail($"dimension '{dimension.Id}': position {position} is taken twice"));
            byPosition[position] = c;
        }

        var codes = new string[size];
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        for (var p = 0; p < size; p++)
        {
            codes[p] = byPosition[p]!;
            if (!distinct.Add(codes[p]))
                throw new EurostatUnitException(fail($"dimension '{dimension.Id}': code '{codes[p]}' appears twice"));
        }
        return codes;
    }

    /// <summary>
    /// A status string split at its FIRST '|' (design §7.3): left = <c>ObsFlag</c> (empty → NULL),
    /// right = <c>ConfStatus</c> (absent or empty → NULL). <c>bp</c> stays <c>bp</c>, <c>|C</c> is
    /// (NULL, C). At most one '|', a flag of ≤ 10 and a confidentiality status of ≤ 4 characters.
    /// </summary>
    internal static (string? Flag, string? Conf) SplitStatus(string status, Func<string, string> fail)
    {
        var bar = status.IndexOf('|');
        if (bar >= 0 && status.IndexOf('|', bar + 1) >= 0)
            throw new EurostatUnitException(fail($"status '{EurostatHttp.Quote(status)}' has more than one '|'"));

        var flag = bar >= 0 ? status[..bar] : status;
        var conf = bar >= 0 ? status[(bar + 1)..] : string.Empty;

        if (flag.Length > MaxFlagLength)
            throw new EurostatUnitException(fail($"status '{EurostatHttp.Quote(status)}' has a flag over {MaxFlagLength} characters"));
        if (conf.Length > MaxConfStatusLength)
            throw new EurostatUnitException(fail(
                $"status '{EurostatHttp.Quote(status)}' has a confidentiality status over {MaxConfStatusLength} characters"));

        return (flag.Length == 0 ? null : flag, conf.Length == 0 ? null : conf);
    }

    /// <summary>The <c>arm.DimensionCode_Type</c> shape: DimensionId, Code, LabelEn, Position (NAME + ORDER + TYPE).</summary>
    internal static DataTable NewCodesTable()
    {
        var table = new DataTable();
        table.Columns.Add("DimensionId", typeof(string));
        table.Columns.Add("Code", typeof(string));
        table.Columns.Add("LabelEn", typeof(string));
        table.Columns.Add("Position", typeof(int));
        return table;
    }

    /// <summary>The <c>arm.StatusLabel_Type</c> shape: Status, LabelEn (NAME + ORDER + TYPE).</summary>
    internal static DataTable NewStatusLabelsTable()
    {
        var table = new DataTable();
        table.Columns.Add("Status", typeof(string));
        table.Columns.Add("LabelEn", typeof(string));
        return table;
    }
}

/// <summary>
/// Turns decoded cells into TVP rows in the descriptor's column order (design §7.3):
/// the non-time codes in cube order, <c>Period</c>, <c>ObsValue</c>, <c>ObsFlag</c>, <c>ConfStatus</c>.
/// It also enforces, per cell, the checks that can only run during pass 2: the flat index is inside
/// the cube and seen once, and the value fits <c>DECIMAL(19,6)</c> with no lost decimals (check 7).
/// </summary>
internal sealed class EurostatRowBuilder
{
    /// <summary>DECIMAL(19,6): 13 integer digits.</summary>
    private const decimal ValueBound = 10_000_000_000_000m;

    private readonly EurostatReleaseLayout _layout;
    private readonly ulong[] _seen;
    private readonly int _nonTime;

    public EurostatRowBuilder(EurostatReleaseLayout layout)
    {
        _layout = layout;
        _nonTime = layout.Dataset.NonTimeDimensionCount;
        _seen = new ulong[(layout.CellCount + 63) / 64];
    }

    public long ValuedRows { get; private set; }
    public long StatusOnlyRows { get; private set; }

    /// <summary>A cell from <c>value</c>. Its status, if any, is taken OUT of the layout's status map.</summary>
    public object?[] BuildValued(JsonStatCell cell)
    {
        MarkSeen(cell.Index);

        var value = cell.Value;
        if (Math.Abs(value) >= ValueBound)
            throw new EurostatUnitException($"{_layout.Dataset.Code}: value[{cell.Index}] = {value.ToString(CultureInfo.InvariantCulture)} " +
                                            "does not fit DECIMAL(19,6). Nothing was applied.");
        if (decimal.Round(value, 6) != value)
            throw new EurostatUnitException($"{_layout.Dataset.Code}: value[{cell.Index}] = {value.ToString(CultureInfo.InvariantCulture)} " +
                                            "has more than 6 decimals; DECIMAL(19,6) would round it. Nothing was applied.");

        string? flag = null, conf = null;
        if (_layout.Status.Remove(cell.Index, out var status))
            (flag, conf) = _layout.StatusParts[status];

        ValuedRows++;
        return Compose(cell.Index, value, flag, conf);
    }

    /// <summary>
    /// After <c>value</c>: every status entry left in the map is a STATUS-ONLY cell (<c>ObsValue</c>
    /// NULL, U2), in flat-index order. A status-only cell must carry a flag or a confidentiality status.
    /// </summary>
    public IEnumerable<object?[]> BuildStatusOnly()
    {
        foreach (var index in _layout.Status.Keys.OrderBy(i => i).ToList())
        {
            var status = _layout.Status[index];
            var (flag, conf) = _layout.StatusParts[status];
            if (flag is null && conf is null)
                throw new EurostatUnitException($"{_layout.Dataset.Code}: status[{index}] is empty and the cell has no value. Nothing was applied.");

            MarkSeen(index);
            StatusOnlyRows++;
            yield return Compose(index, null, flag, conf);
        }
    }

    private void MarkSeen(long index)
    {
        if (index < 0 || index >= _layout.CellCount)
            throw new EurostatUnitException($"{_layout.Dataset.Code}: flat index {index} is outside the cube of " +
                                            $"{_layout.CellCount:N0} cells. Nothing was applied.");

        var word = index >> 6;
        var bit = 1UL << (int)(index & 63);
        if ((_seen[word] & bit) != 0)
            throw new EurostatUnitException($"{_layout.Dataset.Code}: flat index {index} appears twice. Nothing was applied.");
        _seen[word] |= bit;
    }

    /// <summary>Row-major decode (API §3.2): <c>position_i = (index / mult[i]) % size[i]</c>, every dimension included.</summary>
    private object?[] Compose(long index, decimal? value, string? flag, string? conf)
    {
        var row = new object?[_nonTime + 4];
        var multipliers = _layout.Multipliers;
        var sizes = _layout.Sizes;

        for (var d = 0; d < _nonTime; d++)
            row[d] = _layout.Codes[d][(index / multipliers[d]) % sizes[d]];

        row[_nonTime] = _layout.Periods[(index / multipliers[_nonTime]) % sizes[_nonTime]];
        row[_nonTime + 1] = value;
        row[_nonTime + 2] = flag;
        row[_nonTime + 3] = conf;
        return row;
    }
}
