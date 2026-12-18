using System.IO.Compression;
using System.Text.RegularExpressions;

namespace DataLoader.ERCOT;

/// <summary>What one annual workbook held, beyond its rows.</summary>
internal sealed class AnnualParseResult
{
    public int Rows { get; set; }
    public int TrailerRowsSkipped { get; set; }
    public int FloatNoiseRounded { get; set; }
    public List<string> Sheets { get; } = new();
    public DateTime? FirstDate { get; set; }
    public DateTime? LastDate { get; set; }
}

/// <summary>
/// The annual hub/zone workbook (design §5.6, §7.3): zip → exactly one <c>.xlsx</c> → every sheet whose
/// name matches <c>^(Jan|…|Dec)(_\d+)?$</c>, in workbook order, as ONE row stream (a sheet boundary is
/// never a day boundary: RTM 2012–2016 split a 31-day month mid-day, even mid-interval). Any other sheet
/// name fails. The header must match exactly in every sheet. A stray trailer row (RTM 2011–2021) is
/// skipped only if its date cell is not <c>MM/dd/yyyy</c> text AND its point name AND price are empty;
/// any other malformed row fails. 2010's float noise is rounded (<see cref="ErcotValues.ParseAnnualPrice"/>).
/// Completeness (§5.9) is tracked while streaming (<see cref="AnnualCompleteness"/>).
/// </summary>
internal static class ErcotAnnualReader
{
    public static readonly Regex SheetName = new(@"^(Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)(_\d+)?$", RegexOptions.Compiled);

    public static readonly IReadOnlyList<string> RtmHeader = new[]
    {
        "Delivery Date", "Delivery Hour", "Delivery Interval", "Repeated Hour Flag", "Settlement Point Name", "Settlement Point Type",
        "Settlement Point Price"
    };

    public static readonly IReadOnlyList<string> DamHeader = new[]
    {
        "Delivery Date", "Hour Ending", "Repeated Hour Flag", "Settlement Point", "Settlement Point Price"
    };

    private static readonly string[] Months = { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };

    /// <summary>Opens the single <c>.xlsx</c> inside the MIS zip; anything else fails the unit.</summary>
    public static Stream OpenWorkbook(byte[] zipBody, string what)
    {
        try
        {
            var zip = new ZipArchive(new MemoryStream(zipBody, writable: false), ZipArchiveMode.Read);
            var xlsx = zip.Entries.Where(e => e.FullName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)).ToList();
            if (xlsx.Count != 1 || zip.Entries.Count(e => e.Length > 0) != 1)
                throw new ErcotUnitException($"{what}: the zip holds {xlsx.Count} .xlsx file(s) among {zip.Entries.Count} entr(ies); exactly one expected.");

            // The xlsx is itself a zip, which needs a seekable stream: copy the entry (≈ 22 MB at most).
            var ms = new MemoryStream();
            using (var s = xlsx[0].Open()) s.CopyTo(ms);
            ms.Position = 0;
            zip.Dispose();
            return ms;
        }
        catch (InvalidDataException)
        {
            throw new ErcotUnitException($"{what}: the MIS document is a corrupt zip.");
        }
    }

    /// <summary>
    /// Streams the workbook's rows as TVP arrays (<c>arm.RtmHubZonePrice_Type</c> or
    /// <c>arm.DamHubZonePrice_Type</c>) into <paramref name="sink"/>, validating every row, the year and
    /// the per-sheet month, and feeding <paramref name="completeness"/>.
    /// </summary>
    public static async Task<AnnualParseResult> ReadAsync(
        Stream xlsx, ErcotReport report, int year, AnnualCompleteness completeness,
        Func<object?[], CancellationToken, Task> sink, string what, CancellationToken ct)
    {
        var rtm = report.Kind == ErcotReportKind.RtmHubZone;
        var header = rtm ? RtmHeader : DamHeader;
        var result = new AnnualParseResult();

        using var reader = new ErcotXlsxReader(xlsx);
        if (reader.Sheets.Count == 0) throw new ErcotUnitException($"{what}: the workbook has no sheet.");
        foreach (var (name, _) in reader.Sheets)
            if (!SheetName.IsMatch(name))
                throw new ErcotUnitException($"{what}: sheet '{ErcotValues.Clip(name)}' is not a month sheet (Jan…Dec, optionally _n); the layout changed.");

        foreach (var (name, _) in reader.Sheets)
        {
            result.Sheets.Add(name);
            var month = Array.IndexOf(Months, name[..3]) + 1;
            var first = true;
            foreach (var row in reader.ReadRows(name, header.Count))
            {
                ct.ThrowIfCancellationRequested();
                if (row.HasCellsBeyondWidth)
                    throw new ErcotUnitException(
                        $"{what}: sheet {name} row {row.RowNumber} has a non-empty cell beyond the expected {header.Count} columns (an appended column?).");
                if (first)
                {
                    first = false;
                    for (var i = 0; i < header.Count; i++)
                        if (!string.Equals(row.Cells[i].Value?.Trim(), header[i], StringComparison.Ordinal))
                            throw new ErcotUnitException(
                                $"{what}: sheet {name} header column {i + 1} is '{ErcotValues.Clip(row.Cells[i].Value)}', expected '{header[i]}'.");
                    continue;
                }

                if (row.Cells.All(c => c.IsEmpty)) continue;

                var at = $"{what}: sheet {name} row {row.RowNumber}";
                var dateCell = row.Cells[0];
                var nameCell = row.Cells[rtm ? 4 : 3];
                var priceCell = row.Cells[rtm ? 6 : 4];
                if (!(dateCell.IsText && ErcotValues.IsUsDate(dateCell.Value)))
                {
                    // §5.6: the stray trailer row (an Excel serial date, a small integer in D, a time fraction in F).
                    if (nameCell.IsEmpty && priceCell.IsEmpty)
                    {
                        result.TrailerRowsSkipped++;
                        continue;
                    }

                    throw new ErcotUnitException($"{at}: Delivery Date '{ErcotValues.Clip(dateCell.Value)}' is not MM/dd/yyyy text (an Excel serial date is never guessed).");
                }

                object?[] tvp;
                try
                {
                    var date = ErcotValues.ParseUsDate(dateCell.Value, at);
                    if (date.Year != year)
                        throw new ErcotParseException($"{at}: {date:yyyy-MM-dd} is not in the file's year {year}.");
                    if (date.Month != month)
                        throw new ErcotParseException($"{at}: {date:yyyy-MM-dd} is not in sheet {name}'s month.");

                    int hour, interval;
                    if (rtm)
                    {
                        hour = ErcotValues.ParseSmallInt(row.Cells[1].Value, 1, 24, $"{at} Delivery Hour");
                        interval = ErcotValues.ParseSmallInt(row.Cells[2].Value, 1, 4, $"{at} Delivery Interval");
                    }
                    else
                    {
                        hour = ErcotValues.ParseHourEnding(row.Cells[1].Value, ErcotHourFormat.TwoDigit, $"{at} Hour Ending");
                        interval = 0;
                    }

                    var flag = ErcotValues.ParseYesNo(row.Cells[rtm ? 3 : 2].Value, $"{at} Repeated Hour Flag");
                    ErcotTime.ValidateLabel(date, hour, flag, report.SpringAbsentHour, at);
                    var point = ErcotValues.Text(nameCell.Value?.Trim(), 50, rtm ? "Settlement Point Name" : "Settlement Point", at);
                    var type = rtm ? ErcotValues.Text(row.Cells[5].Value?.Trim(), 10, "Settlement Point Type", at) : string.Empty;
                    var price = ErcotValues.ParseAnnualPrice(priceCell.Value, $"{at} Settlement Point Price", out var rounded);
                    if (rounded) result.FloatNoiseRounded++;

                    completeness.Add(date, hour, interval, flag, point, type, at);
                    tvp = rtm
                        ? new object?[] { date, (byte)hour, (byte)interval, flag, point, type, price }
                        : new object?[] { date, (byte)hour, flag, point, price };

                    result.FirstDate = result.FirstDate is { } f && f <= date ? f : date;
                    result.LastDate = result.LastDate is { } l && l >= date ? l : date;
                }
                catch (Exception ex) when (ex is ErcotParseException or ErcotTimeException)
                {
                    throw new ErcotUnitException(ex.Message);
                }

                result.Rows++;
                await sink(tvp, ct).ConfigureAwait(false);
            }

            if (first)
                throw new ErcotUnitException($"{what}: sheet {name} has no header row (an empty month sheet).");
        }

        return result;
    }
}

/// <summary>
/// An annual year's completeness (§5.9), accumulated while streaming: every day from the file's first date
/// to its last is present; every day rectangular over THAT day's own point/type set (each point/type has
/// all its labels), which may differ from the previous day only by ADDITIONS (<c>LZEW</c> from 2012-02-24,
/// <c>HB_PAN</c> from 2019-04-05/06); a final (published in Y+1) ends 12-31; a current-year file ends
/// ≥ publish date − 8 days. A listed vendor gap (a label absent for every point that day) passes with a
/// warning. Also refuses a duplicate natural key.
/// </summary>
internal sealed class AnnualCompleteness
{
    private readonly bool _rtm;
    private readonly int _springAbsent;
    private readonly IReadOnlyList<ErcotKnownVendorGap> _gaps;
    private readonly Dictionary<(string, string), int> _pointIds = new();
    private readonly Dictionary<DateTime, Dictionary<int, int>> _labelsPerPoint = new();
    private readonly HashSet<long> _keys = new();

    public AnnualCompleteness(ErcotReport report, IEnumerable<ErcotKnownVendorGap> knownGaps)
    {
        _rtm = report.Kind == ErcotReportKind.RtmHubZone;
        _springAbsent = report.SpringAbsentHour;
        _gaps = knownGaps.Where(g => string.Equals(g.Report, report.Name, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public List<string> Warnings { get; } = new();

    private static long Key(DateTime day, int hour, int interval, bool flag, int pointId) =>
        ((long)day.DayOfYear << 40) | ((long)hour << 32) | ((long)interval << 28) | ((flag ? 1L : 0L) << 27) | (uint)pointId;

    public void Add(DateTime date, int hour, int interval, bool flag, string point, string type, string at)
    {
        if (!_pointIds.TryGetValue((point, type), out var id))
        {
            id = _pointIds.Count;
            _pointIds[(point, type)] = id;
        }

        var day = date.Date;
        var key = Key(day, hour, interval, flag, id);
        if (!_keys.Add(key))
            throw new ErcotUnitException($"{at}: a duplicate natural key ({day:yyyy-MM-dd} {hour} {interval} {(flag ? "Y" : "N")} {point} {type}).");

        if (!_labelsPerPoint.TryGetValue(day, out var perPoint))
            _labelsPerPoint[day] = perPoint = new Dictionary<int, int>();
        perPoint[id] = perPoint.TryGetValue(id, out var n) ? n + 1 : 1;
    }

    /// <summary>The listed vendor gaps of <paramref name="day"/> as labels (DAM: interval 0).</summary>
    private List<(int Hour, int Interval, bool Flag, ErcotKnownVendorGap Entry)> GapsOf(DateTime day) =>
        _gaps.Where(g => g.Date?.Date == day && g.Hour is not null)
             .Select(g => (g.Hour!.Value, _rtm ? g.Interval ?? 0 : 0, g.RepeatedHourFlag, g))
             .Distinct().ToList();

    /// <summary>Labels a point has on <paramref name="day"/> (RTM: × 4 intervals), less the listed vendor gaps.</summary>
    private int ExpectedLabels(DateTime day, int gaps) => ErcotTime.Slots(day) * (_rtm ? 4 : 1) - gaps;

    /// <summary>The verdict; <paramref name="final"/> for a document published in Y+1.</summary>
    public ErcotCheck Check(int year, DateTime publishedWall, bool final)
    {
        if (_labelsPerPoint.Count == 0) return ErcotCheck.Short(0, "the workbook holds no data row");

        var days = _labelsPerPoint.Keys.OrderBy(d => d).ToList();
        var first = days[0];
        var last = days[^1];
        for (var d = first; d <= last; d = d.AddDays(1))
            if (!_labelsPerPoint.ContainsKey(d))
                return ErcotCheck.Short(0, $"day {d:yyyy-MM-dd} is missing between {first:yyyy-MM-dd} and {last:yyyy-MM-dd}");

        HashSet<int>? previous = null;
        foreach (var d in days)
        {
            var perPoint = _labelsPerPoint[d];
            var dayGaps = GapsOf(d);
            var gaps = dayGaps.Count;
            var expected = ExpectedLabels(d, gaps);

            // B4: a listed gap passes only when EXACTLY its label is absent for EVERY point/type of the day;
            // with the per-point count below (every other label present, no duplicate), nothing else may be.
            foreach (var g in dayGaps)
            {
                var present = perPoint.Keys.Where(id => _keys.Contains(Key(d, g.Hour, g.Interval, g.Flag, id))).ToList();
                if (present.Count > 0)
                    return ErcotCheck.Short(0,
                        $"{d:yyyy-MM-dd}: the listed vendor gap HE {g.Hour}{(_rtm ? $" int {g.Interval}" : string.Empty)} {(g.Flag ? "Y" : "N")} " +
                        $"is present for {present.Count} of {perPoint.Count} point/type(s); KnownVendorGaps does not describe this file");
            }
            var ragged = perPoint.Where(kv => kv.Value != expected).Select(kv => kv.Key).ToList();
            if (ragged.Count > 0)
            {
                var name = _pointIds.First(p => p.Value == ragged[0]).Key;
                return ErcotCheck.Short(0,
                    $"{d:yyyy-MM-dd}: {ragged.Count} point/type(s) without exactly {expected} labels (e.g. {name.Item1} {name.Item2}: {perPoint[ragged[0]]})" +
                    (gaps > 0 ? " even after the listed vendor gap" : string.Empty));
            }

            foreach (var g in dayGaps)
                Warnings.Add($"{d:yyyy-MM-dd}: HE {g.Hour}{(_rtm ? $" int {g.Interval}" : string.Empty)} {(g.Flag ? "Y" : "N")} is absent for all " +
                             $"{perPoint.Count} point/types, as KnownVendorGaps lists: {g.Entry.Reason}");

            var set = perPoint.Keys.ToHashSet();
            if (previous is not null && !set.IsSupersetOf(previous))
            {
                var lost = previous.Except(set).Select(id => _pointIds.First(p => p.Value == id).Key).First();
                return ErcotCheck.Short(0, $"{d:yyyy-MM-dd}: point/type {lost.Item1} {lost.Item2} disappeared (only additions are expected)");
            }

            previous = set;
        }

        if (final && last != new DateTime(year, 12, 31))
            return ErcotCheck.Short(0, $"a final (published {publishedWall:yyyy-MM-dd}) ends {last:yyyy-MM-dd}, not {year}-12-31");
        if (!final && last < publishedWall.Date.AddDays(-8))
            return ErcotCheck.Short(0, $"a current-year file published {publishedWall:yyyy-MM-dd} ends {last:yyyy-MM-dd}, more than 8 days earlier");

        return ErcotCheck.Ok(days.Count);
    }
}
