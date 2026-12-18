using DataLoader.Core.Sinks;

namespace DataLoader.Eurostat;

/// <summary>
/// One Eurostat dataset: its code, its <c>arm</c> table, its dimensions in CUBE order (the
/// JSON-stat <c>id</c> array, <c>time</c> last) and the TVP columns they map to (design §5.1, §8.1).
///
/// <para>⚠ The TVP contract (<c>sql/Eurostat/002</c>): a cell type holds exactly the non-time
/// dimension columns in cube order, then <c>Period DATE</c>, <c>ObsValue DECIMAL(19,6)</c>,
/// <c>ObsFlag VARCHAR(10)</c>, <c>ConfStatus VARCHAR(4)</c>. A TVP binds BY POSITION, so
/// <see cref="Columns"/> must match NAME + ORDER + TYPE exactly; a test parses 002 to pin it.</para>
/// </summary>
internal sealed class EurostatDatasetDescriptor
{
    public const string TimeDimension = "time";
    public const string FreqDimension = "freq";

    private StagedScopeTable? _stagedTable;

    /// <summary>The dataset code as the API spells it (<c>nrg_cb_gasm</c>); also the arm table name (E7).</summary>
    public required string Code { get; init; }

    /// <summary>The JSON-stat <c>id</c> array exactly as published, <c>time</c> last.</summary>
    public required IReadOnlyList<string> DimensionIds { get; init; }

    /// <summary>The TVP / table column of each NON-time dimension, in the same order as <see cref="DimensionIds"/>.</summary>
    public required IReadOnlyList<string> DimensionColumns { get; init; }

    /// <summary>The <c>freq</c> codes the dataset may carry (all five are monthly, API §7).</summary>
    public IReadOnlyList<string> AllowedFreq { get; init; } = new[] { "M" };

    /// <summary>True for ti/te: ~2.7M rows, so a discard can take minutes.</summary>
    public bool IsLarge { get; init; }

    public string TableName => $"arm.{Code}";
    public string StageProcedure => $"arm.usp_Stage_{Code}";
    public string ApplyProcedure => $"arm.usp_Apply_{Code}";
    public string DiscardProcedure => $"arm.usp_Discard_{Code}Stage";
    public string TableValuedParameterType => $"arm.{Code}_Type";

    /// <summary>Non-time dimensions (every column before <c>Period</c>).</summary>
    public int NonTimeDimensionCount => DimensionIds.Count - 1;

    /// <summary>The DimensionOrder string <c>arm.Dataset</c> stores (<c>freq,nrg_bal,siec,unit,geo,time</c>).</summary>
    public string DimensionOrder => string.Join(",", DimensionIds);

    /// <summary>The TVP columns in TVP order (NAME + ORDER + TYPE).</summary>
    public IReadOnlyList<StagedScopeColumn> Columns =>
        DimensionColumns.Select(c => new StagedScopeColumn(c, typeof(string)))
            .Append(new StagedScopeColumn("Period", typeof(DateTime)))
            .Append(new StagedScopeColumn("ObsValue", typeof(decimal)))
            .Append(new StagedScopeColumn("ObsFlag", typeof(string)))
            .Append(new StagedScopeColumn("ConfStatus", typeof(string)))
            .ToList();

    /// <summary>Index of <c>Period</c> in a row; <c>ObsValue</c>, <c>ObsFlag</c>, <c>ConfStatus</c> follow.</summary>
    public int PeriodOrdinal => NonTimeDimensionCount;

    /// <summary>
    /// The shared writer's table definition. The Eurostat procedures use the P1 error numbers
    /// (51600-51604) the writer maps by default; 51605 (an OLDER release) is Eurostat's own and
    /// surfaces as a plain <c>SqlException</c>, which the writer discards like any other failure.
    /// </summary>
    public StagedScopeTable StagedTable => _stagedTable ??= new StagedScopeTable
    {
        Name = TableName,
        StageProcedure = StageProcedure,
        ApplyProcedure = ApplyProcedure,
        DiscardProcedure = DiscardProcedure,
        TableValuedParameterType = TableValuedParameterType,
        Columns = Columns
    };

    public override string ToString() => Code;
}

/// <summary>The five datasets, in RUN order (design §5.7): chdd, cb_gasm, cb_pem, ti, te.</summary>
internal static class EurostatDescriptors
{
    public static readonly EurostatDatasetDescriptor ChddM = new()
    {
        Code = "nrg_chdd_m",
        DimensionIds = new[] { "freq", "unit", "indic_nrg", "geo", "time" },
        DimensionColumns = new[] { "Freq", "Unit", "IndicNrg", "Geo" }
    };

    public static readonly EurostatDatasetDescriptor CbGasm = new()
    {
        Code = "nrg_cb_gasm",
        DimensionIds = new[] { "freq", "nrg_bal", "siec", "unit", "geo", "time" },
        DimensionColumns = new[] { "Freq", "NrgBal", "Siec", "Unit", "Geo" }
    };

    public static readonly EurostatDatasetDescriptor CbPem = new()
    {
        Code = "nrg_cb_pem",
        DimensionIds = new[] { "freq", "siec", "unit", "geo", "time" },
        DimensionColumns = new[] { "Freq", "Siec", "Unit", "Geo" }
    };

    public static readonly EurostatDatasetDescriptor TiGasm = new()
    {
        Code = "nrg_ti_gasm",
        DimensionIds = new[] { "freq", "siec", "partner", "unit", "geo", "time" },
        DimensionColumns = new[] { "Freq", "Siec", "Partner", "Unit", "Geo" },
        IsLarge = true
    };

    public static readonly EurostatDatasetDescriptor TeGasm = new()
    {
        Code = "nrg_te_gasm",
        DimensionIds = new[] { "freq", "siec", "partner", "unit", "geo", "time" },
        DimensionColumns = new[] { "Freq", "Siec", "Partner", "Unit", "Geo" },
        IsLarge = true
    };

    /// <summary>Run order: the small datasets never wait behind a 15-minute async wait on ti/te.</summary>
    public static IReadOnlyList<EurostatDatasetDescriptor> All { get; } = new[] { ChddM, CbGasm, CbPem, TiGasm, TeGasm };

    public static EurostatDatasetDescriptor? Find(string? code) =>
        string.IsNullOrWhiteSpace(code)
            ? null
            : All.FirstOrDefault(d => string.Equals(d.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Fails at startup when a descriptor is internally inconsistent (would otherwise surface as a
    /// failing apply or silently shifted TVP columns).
    /// </summary>
    public static void Validate()
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in All)
        {
            if (!codes.Add(d.Code))
                throw new InvalidOperationException($"Eurostat descriptor {d.Code} is listed twice.");
            if (d.DimensionIds.Count < 2 || d.DimensionIds[^1] != EurostatDatasetDescriptor.TimeDimension)
                throw new InvalidOperationException($"Eurostat descriptor {d.Code}: '{EurostatDatasetDescriptor.TimeDimension}' must be the last dimension.");
            if (d.DimensionIds[0] != EurostatDatasetDescriptor.FreqDimension)
                throw new InvalidOperationException($"Eurostat descriptor {d.Code}: '{EurostatDatasetDescriptor.FreqDimension}' must be the first dimension.");
            if (d.DimensionIds.Distinct(StringComparer.Ordinal).Count() != d.DimensionIds.Count)
                throw new InvalidOperationException($"Eurostat descriptor {d.Code}: a dimension id repeats.");
            if (d.DimensionColumns.Count != d.NonTimeDimensionCount)
                throw new InvalidOperationException(
                    $"Eurostat descriptor {d.Code}: {d.DimensionColumns.Count} column(s) for {d.NonTimeDimensionCount} non-time dimension(s).");
            if (d.AllowedFreq.Count == 0)
                throw new InvalidOperationException($"Eurostat descriptor {d.Code}: no allowed freq codes.");
            d.StagedTable.Validate();
        }
    }
}
