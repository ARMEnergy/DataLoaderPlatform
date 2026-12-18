using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;

namespace DataLoader.TCEnergy;

/// <summary>The parsed chart CSV: one TVP row per gas day of its window, and where the window came from.</summary>
internal sealed record ChartFile(IReadOnlyList<object?[]> Rows, DateTime WindowFrom, DateTime WindowTo, bool WindowFromHeader);

/// <summary>
/// The chart CSV's strict parser (design §4.4, §7.3, API §6.1). Pure: no I/O.
/// <list type="bullet">
///   <item>CRLF (or LF), no quoting: every line is split on commas and must have EXACTLY 27 fields, so a
///     comma inside a description (a 28-field line) fails the unit instead of shifting every later column.</item>
///   <item>The header is the 27 names verbatim.</item>
///   <item><c>Gas Day</c> is <c>dd-MMM-yy</c>, parsed invariantly with the year set to 2000 + yy EXPLICITLY
///     (the EOX two-digit-year lesson). Days are unique and contiguous.</item>
///   <item>The window: <c>Content-Disposition</c>'s filename dates must equal the body's min/max; without
///     the header (a warning), the body's min/max is the window. Its first day must be at least
///     <c>ChartMinPastDays</c> before today, so a file that suddenly starts later fails instead of
///     silently shrinking the hot zone.</item>
///   <item>An empty cell is NULL. <c>387000</c> and <c>387000.0</c> are the same value (decimal, scale 3).
///     Descriptions are kept AS PUBLISHED, leading space and <c>;  </c> joins included.</item>
/// </list>
/// </summary>
internal static partial class ChartParser
{
    [GeneratedRegex(@"(?<fy>\d{4})_(?<fm>\d{2})_(?<fd>\d{2})-(?<ty>\d{4})_(?<tm>\d{2})_(?<td>\d{2})", RegexOptions.CultureInvariant)]
    private static partial Regex WindowInFilename();

    [GeneratedRegex(@"^(?<d>\d{2})-(?<m>[A-Za-z]{3})-(?<y>\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex GasDayPattern();

    /// <summary>The window in a <c>Content-Disposition</c> value (<c>…NGTL Chart Data 2025_06_17-2027_10_31.csv</c>), or null.</summary>
    public static (DateTime From, DateTime To)? WindowFromContentDisposition(string? contentDisposition)
    {
        if (string.IsNullOrWhiteSpace(contentDisposition)) return null;
        var m = WindowInFilename().Match(contentDisposition);
        if (!m.Success) return null;

        static DateTime? Date(Match m, string y, string mo, string d) =>
            DateTime.TryParseExact($"{m.Groups[y].Value}-{m.Groups[mo].Value}-{m.Groups[d].Value}", "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

        var from = Date(m, "fy", "fm", "fd");
        var to = Date(m, "ty", "tm", "td");
        return from is { } f && to is { } t && f <= t ? (f, t) : null;
    }

    /// <summary><c>dd-MMM-yy</c> → a date in 2000–2099 (invariant month names, case-insensitive).</summary>
    public static DateTime ParseGasDay(string text, int line)
    {
        var m = GasDayPattern().Match(text);
        if (m.Success)
        {
            var monthNames = CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedMonthNames;
            var month = Array.FindIndex(monthNames, n => n.Length > 0 &&
                                                         string.Equals(n, m.Groups["m"].Value, StringComparison.OrdinalIgnoreCase)) + 1;
            var day = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
            var year = 2000 + int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
            if (month >= 1 && day >= 1 && day <= DateTime.DaysInMonth(year, month))
                return new DateTime(year, month, day);
        }

        throw new TCEnergyFormatException($"chart line {line}: Gas Day '{TCEnergyHttp.Quote(text)}' is not dd-MMM-yy");
    }

    public static ChartFile Parse(ReadOnlyMemory<byte> body, string? contentDisposition, DateTime todayCentral, int minPastDays)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(TCEnergyHttp.TrimBom(body).Span);
        }
        catch (DecoderFallbackException ex)
        {
            throw new TCEnergyFormatException("the chart body is not valid UTF-8 text", ex);
        }

        var lines = text.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count == 0)
            throw new TCEnergyFormatException("the chart body is empty");

        var columns = TCEnergyEndpoints.ChartColumns;
        var header = lines[0].Split(',');
        if (header.Length != columns.Count || !header.SequenceEqual(columns.Select(c => c.Header), StringComparer.Ordinal))
            throw new TCEnergyFormatException(
                $"the chart header is not the expected {columns.Count} names verbatim: '{TCEnergyHttp.Quote(lines[0])}'");

        if (lines.Count == 1)
            throw new TCEnergyFormatException("the chart has a header and no rows");

        var rows = new List<object?[]>(lines.Count - 1);
        var days = new HashSet<DateTime>();

        for (var i = 1; i < lines.Count; i++)
        {
            var line = i + 1;
            var fields = lines[i].Split(',');
            if (fields.Length != columns.Count)
                throw new TCEnergyFormatException(
                    $"chart line {line} has {fields.Length} field(s), expected {columns.Count} (a comma inside a description " +
                    "would make 28; the CSV is unquoted, so nothing is guessed)");

            var row = new object?[columns.Count];
            for (var c = 0; c < columns.Count; c++)
            {
                var column = columns[c];
                var cell = fields[c];
                row[c] = column.Kind switch
                {
                    ChartColumnKind.GasDay => ParseGasDay(cell, line),
                    ChartColumnKind.Description => Description(cell, column, line),
                    _ => cell.Length == 0
                        ? null
                        : TCEnergyNumbers.Parse(cell, TCEnergyEndpoints.PrecisionOf(column.Kind), TCEnergyEndpoints.ChartScale,
                            $"chart line {line} '{column.Header}'")
                };
            }

            var gasDay = (DateTime)row[0]!;
            if (!days.Add(gasDay))
                throw new TCEnergyFormatException($"chart line {line}: Gas Day {TCEnergyTime.Iso(gasDay)} appears twice");
            rows.Add(row);
        }

        var min = days.Min();
        var max = days.Max();
        if ((max - min).Days + 1 != days.Count)
            throw new TCEnergyFormatException(
                $"chart gas days are not contiguous: {days.Count} day(s) between {TCEnergyTime.Iso(min)} and {TCEnergyTime.Iso(max)}");

        var window = WindowFromContentDisposition(contentDisposition);
        if (window is { } w && (w.From != min || w.To != max))
            throw new TCEnergyFormatException(
                $"chart body covers {TCEnergyTime.Iso(min)}..{TCEnergyTime.Iso(max)} but Content-Disposition says " +
                $"{TCEnergyTime.Iso(w.From)}..{TCEnergyTime.Iso(w.To)} (truncated or drifted)");

        var latestStart = todayCentral.Date.AddDays(-Math.Max(0, minPastDays));
        if (min > latestStart)
            throw new TCEnergyFormatException(
                $"chart window starts {TCEnergyTime.Iso(min)}, later than {TCEnergyTime.Iso(latestStart)} (today − ChartMinPastDays " +
                $"{minPastDays}); refusing to shrink the ~39-day revision zone silently");

        return new ChartFile(rows, min, max, window is not null);
    }

    private static string? Description(string cell, ChartColumn column, int line)
    {
        if (cell.Length == 0) return null;
        if (cell.Length > TCEnergyEndpoints.ChartDescriptionMaxLength)
            throw new TCEnergyFormatException(
                $"chart line {line} '{column.Header}' is {cell.Length} characters, longer than NVARCHAR({TCEnergyEndpoints.ChartDescriptionMaxLength})");
        return cell;
    }
}

/// <summary>
/// One chart unit (design §5.5, §7.2): GET the whole window (an empty 200 body is re-requested
/// <c>RetryCount</c> times, then fails), parse strictly, stage, apply once over <c>[WindowFrom, open)</c>.
/// Rows before <c>WindowFrom</c> are never touched (L25-3). A gas day after <c>WindowTo</c> that the
/// vendor stopped serving is tombstoned only when <c>ChartAllowHorizonShrink</c> (TC10); otherwise the
/// apply's horizon guard raises 51603 and KEEPS the stage for diagnosis.
/// </summary>
internal sealed class ChartReader
{
    private readonly TCEnergyFetcher _fetcher;
    private readonly TCEnergyStager _stager;
    private readonly TCEnergySettings _settings;
    private readonly ILogger _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public ChartReader(TCEnergyFetcher fetcher, TCEnergyStager stager, TCEnergySettings settings, ILogger logger,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _fetcher = fetcher;
        _stager = stager;
        _settings = settings;
        _logger = logger;
        _delay = delay ?? Task.Delay;
    }

    public async Task<TCEnergyUnitOutcome> ReadAsync(TCEnergyWorkUnit unit, TCEnergyRunState run, CancellationToken ct)
    {
        var endpoint = TCEnergyEndpoints.Chart;
        var uri = _fetcher.Api.ChartUri();
        TCEnergyResponse response;
        var attempt = 0;

        while (true)
        {
            response = await _fetcher.FetchAsync(endpoint, uri, noRetryOn502: false, ifNoneMatch: null, "chart", ct)
                                     .ConfigureAwait(false);
            if (response.StatusCode != 200)
                throw TCEnergyHttp.StatusFailure("chart", response);

            if (!response.Body.IsEmpty) break;

            if (attempt >= Math.Max(0, _settings.RetryCount))
                throw new TCEnergyUnitException(
                    $"chart: 200 with an EMPTY body {attempt + 1} time(s) (truncated); nothing applied. The next run retries.");

            attempt++;
            var delay = TCEnergyHttp.Backoff(attempt, _settings.RetryDelayMs);
            _logger.LogWarning("TCEnergy {Unit}: 200 with an empty body; re-request {Attempt} in {Delay}ms",
                unit.DisplayName, attempt, delay.TotalMilliseconds);
            await _delay(delay, ct).ConfigureAwait(false);
        }

        ChartFile file;
        try
        {
            file = ChartParser.Parse(response.Body, response.ContentDisposition, run.Windows.Today, _settings.ChartMinPastDays);
        }
        catch (TCEnergyFormatException ex)
        {
            throw new TCEnergyUnitException($"chart: {ex.Message}. Nothing was applied; not retried in this run.", ex);
        }

        if (!file.WindowFromHeader)
            run.WarnOnce("chart:no-content-disposition", _logger,
                $"chart: Content-Disposition absent or unparsable ('{TCEnergyHttp.Quote(response.ContentDisposition ?? "(none)")}'); " +
                $"the window is taken from the body ({TCEnergyTime.Iso(file.WindowFrom)}..{TCEnergyTime.Iso(file.WindowTo)})");

        var request = new StagedScopeApplyRequest(
            new[]
            {
                new StagedScopeParameter("@WindowFrom", SqlDbType.Date, file.WindowFrom),
                new StagedScopeParameter("@WindowTo", SqlDbType.Date, file.WindowTo),
                new StagedScopeParameter("@RunId", SqlDbType.UniqueIdentifier, run.RunId)
            },
            // The horizon guard: 0 trips on any shrink; 1 (TC10, one release) lets it through.
            MaxDeleteFraction: _settings.ChartAllowHorizonShrink ? 1m : 0m,
            ShrinkExempt: false,
            ScopeDescription: $"chart window {TCEnergyTime.Iso(file.WindowFrom)}..{TCEnergyTime.Iso(file.WindowTo)}");

        var applied = await _stager.StageAndApplyAsync(TCEnergyEndpoints.ChartTable, file.Rows, request, "chart", ct)
                                   .ConfigureAwait(false);

        return TCEnergyUnitOutcome.AppliedRows(applied, file.Rows.Count,
            $"window {TCEnergyTime.Iso(file.WindowFrom)}..{TCEnergyTime.Iso(file.WindowTo)}, {file.Rows.Count} day(s), " +
            $"{response.Body.Length:N0} bytes");
    }
}
