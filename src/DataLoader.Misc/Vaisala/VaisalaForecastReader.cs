using System.Text.Json;
using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace DataLoader.Misc.Vaisala;

/// <summary>One validated run (vintage) of a page. <see cref="Values"/> is indexed by descriptor variable; null = not requested.</summary>
internal sealed record VaisalaRun(
    DateTimeOffset CreationTime, DateTimeOffset InitializationTime, DateTimeOffset StartTime, int Length, double?[]?[] Values);

/// <summary>
/// One validated page. <see cref="Runs"/> has one run per <c>creation_time</c>; <see cref="VendorCount"/> is
/// how many the vendor sent (copies included), which is what the short-page stop must test (design §4).
/// </summary>
internal sealed record VaisalaPage(IReadOnlyList<VaisalaRun> Runs, int VendorCount, IReadOnlyList<VaisalaCollapsedCopy> Collapsed);

/// <summary>
/// A vendor copy dropped because it repeats the run before it on the page (same <c>creation_time</c>, same
/// metadata, same deterministic series). <see cref="DifferingVariables"/> lists the quantile series that
/// differed (empty when the copy was identical). Design §5.2 rule 5.
/// </summary>
internal sealed record VaisalaCollapsedCopy(DateTimeOffset CreationTime, IReadOnlyList<string> DifferingVariables);

/// <summary>
/// Reads one unit — one project, one Central creation day — by paging BACKWARDS (design §4), because
/// the vendor ignores <c>min_creation_time</c> (API doc §4):
/// <code>
/// bound = WindowEnd
/// loop: GET limit=10, variables, max_creation_time=bound (exclusive)
///       validate the page (§5.2); collapse vendor copies of one run (rule 5); de-duplicate the overlap run
///       keep runs with WindowStart ≤ creation_time &lt; WindowEnd
///       stop when the vendor sent &lt; 10 runs or the oldest run is before WindowStart
///       fail when the page added no new run (stuck paging)
///       bound = oldest creation_time + 1 s
/// </code>
/// The +1 s re-request means every page after the first must repeat the previous page's oldest run, and it
/// brings back every run created in that same second, so all copies of a run meet on one page as long as a
/// second holds at most 10 runs (the page limit). More than that cannot be paged past and fails the unit.
///
/// <para>⚠ The vendor DOES return two runs with one <c>creation_time</c> (Aktina Solar 2025-07-12
/// 07:46:21 CDT): same metadata and identical deterministic series, but different <c>power_P5</c>…<c>P95</c>,
/// always in the same order. The key (project, CreationTime, HourEndingAt) can hold one, so the FIRST copy
/// is kept and the rest dropped, with one Warning per run of the unit's day. A copy that differs in its
/// metadata or in any deterministic series is a different run, and it still fails the unit, even when it was
/// created on the neighbouring day (every page read is validated). A run served again on a later page is
/// compared on its values too; if the vendor's first copy changed between requests, the earlier page's copy
/// is kept, with a Warning.</para>
///
/// <para>Every rule failure FAILS the unit (<see cref="VaisalaDataException"/>); nothing is silently
/// dropped. An empty page 1 (<c>forecasts: []</c>) is a legitimate empty read (design §5.2): discovery
/// guarantees every requested variable exists, so the "unknown variable" form of an empty answer cannot
/// occur. All pages are validated before any row is returned, so nothing is written after a validation
/// failure. The writes that follow are ≤ 10-run TVP calls (<see cref="VaisalaRunBatchingSink"/>) and are
/// NOT one transaction: a SQL failure on call k leaves calls 1…k−1 committed. That is harmless — the procs
/// upsert, and the failed unit records no key, so it is re-read and re-merged next run.</para>
///
/// <para>A non-empty page 1 whose runs are ALL older than the window means the vendor has history before
/// the day but no run on it (a vendor gap, e.g. Lockett 2026-09-29 → 11-03): one Warning, 0 rows, success.
/// An empty page 1 (before history start) stays quiet, and so does today's unit, whose day is not over.</para>
/// </summary>
public sealed class VaisalaForecastReader : ISourceReader<VaisalaWorkUnit, VaisalaForecastRow>
{
    /// <summary>Paging backstop: 3TIER's busiest day seen had 86 runs (≈ 10 pages).</summary>
    internal const int MaxPagesPerUnit = 200;

    private readonly IVaisalaApi _api;
    private readonly VaisalaApiDescriptor _descriptor;
    private readonly ILogger _logger;

    public VaisalaForecastReader(IVaisalaApi api, VaisalaApiDescriptor descriptor, ILogger logger)
    {
        _api = api;
        _descriptor = descriptor;
        _logger = logger;
    }

    public async Task<IReadOnlyList<VaisalaForecastRow>> ReadAsync(VaisalaWorkUnit unit, CancellationToken cancellationToken)
    {
        var where = $"{_descriptor.LoaderId} {unit.Project.Name} {VaisalaTime.Format(unit.Day)}";
        var from = unit.WindowStart;
        var to = unit.WindowEnd;
        var bound = to;
        DateTimeOffset? overlap = null;
        var seen = new Dictionary<DateTimeOffset, VaisalaRun>();   // DateTimeOffset equality is on the instant
        // Per run with vendor copies: the most copies one page showed, and every series any copy differed in.
        // Logged once per run after paging, because a run's copies can straddle a page boundary.
        var copies = new Dictionary<DateTimeOffset, (int Count, List<string> Differing)>();
        var kept = new List<VaisalaRun>();
        var pages = 0;

        for (var page = 1; ; page++)
        {
            if (page > MaxPagesPerUnit)
                throw new VaisalaDataException($"{where}: still paging after {MaxPagesPerUnit} pages; refusing to page further");

            var at = $"{where} page {page}";
            VaisalaPage parsed;
            using (var doc = await _api.GetForecastPageAsync(unit.Project, bound, at, cancellationToken).ConfigureAwait(false))
                parsed = ParsePage(doc.RootElement, _descriptor, unit.Project, bound, at);
            var runs = parsed.Runs;
            pages = page;

            foreach (var group in parsed.Collapsed.GroupBy(c => c.CreationTime))
            {
                var onPage = group.Count() + 1;   // the kept first copy plus the dropped ones
                if (!copies.TryGetValue(group.Key, out var tally)) tally = (0, new List<string>());
                foreach (var name in group.SelectMany(c => c.DifferingVariables))
                    if (!tally.Differing.Contains(name, StringComparer.Ordinal)) tally.Differing.Add(name);
                copies[group.Key] = (Math.Max(tally.Count, onPage), tally.Differing);
            }

            // History exists before the day but no run was created on it: a vendor gap (design §5.2). Today's
            // unit is exempt: its day is not over, and before the first run of the day this is normal.
            if (page == 1 && runs.Count > 0 && runs[0].CreationTime < from && unit.Zone != VaisalaZone.Today)
                _logger.LogWarning("[{Loader}] {Project}: no runs created on {Day} although the vendor has earlier runs " +
                                   "(latest before it {Latest}); vendor gap, 0 rows",
                    _descriptor.LoaderId, unit.Project.Name, VaisalaTime.Format(unit.Day), VaisalaTime.Format(runs[0].CreationTime));

            // The +1 s bound must return the previous page's oldest run again (design §4).
            if (overlap is { } o && (runs.Count == 0 || runs[0].CreationTime != o))
                throw new VaisalaDataException(
                    $"{at}: max_creation_time {VaisalaTime.FormatBound(bound)} did not return the run created {VaisalaTime.Format(o)} again; " +
                    "the vendor's paging bound no longer behaves as verified (exclusive, whole seconds)");

            var added = 0;
            foreach (var run in runs)
            {
                if (seen.TryGetValue(run.CreationTime, out var prior))
                {
                    // The expected overlap run. It must be the same run, compared on its values too (rule 5): a
                    // metadata or deterministic difference fails the unit. A quantile difference means the vendor's
                    // first copy changed between the two requests; the earlier page's copy stays.
                    var again = Collapse(prior, run, _descriptor, unit.Project, at);
                    if (again.DifferingVariables.Count > 0)
                        _logger.LogWarning("[{Loader}] {Project}: the vendor's first copy of the run created {Creation} changed between " +
                                           "two requests (differing: {Differing}); kept the earlier page's copy",
                            _descriptor.LoaderId, unit.Project.Name, VaisalaTime.Format(run.CreationTime),
                            string.Join(", ", again.DifferingVariables));
                    continue;
                }

                seen.Add(run.CreationTime, run);
                added++;
                if (run.CreationTime >= from && run.CreationTime < to) kept.Add(run);
            }

            // The VENDOR's count, not the collapsed one: a page of 10 holding two copies of one run is a full page,
            // and stopping on its 9 runs would silently lose every older run of the day.
            if (parsed.VendorCount < VaisalaApiClient.PageLimit || runs[^1].CreationTime < from) break;
            if (added == 0)
                throw new VaisalaDataException(parsed.Collapsed.Count > 0
                    ? $"{at}: the vendor sent {parsed.VendorCount} runs and they hold only {runs.Count} creation_time(s), " +
                      $"down to {VaisalaTime.Format(runs[^1].CreationTime)}; whole-second paging cannot get past more than " +
                      $"{VaisalaApiClient.PageLimit} runs in one second (stuck paging at max_creation_time {VaisalaTime.FormatBound(bound)})"
                    : $"{at}: the page added no new run (stuck paging at max_creation_time {VaisalaTime.FormatBound(bound)})");

            overlap = runs[^1].CreationTime;
            bound = overlap.Value.AddSeconds(1);
        }

        // One Warning per run of the unit's day; a neighbouring day's copies are that unit's to report.
        foreach (var (creation, tally) in copies.OrderByDescending(c => c.Key))
        {
            if (creation < from || creation >= to) continue;
            _logger.LogWarning("[{Loader}] {Project}: the vendor returned {Copies} runs created {Creation}; kept its first copy " +
                               "(same metadata and deterministic series; differing: {Differing})",
                _descriptor.LoaderId, unit.Project.Name, tally.Count, VaisalaTime.Format(creation),
                tally.Differing.Count == 0 ? "none, identical" : string.Join(", ", tally.Differing));
        }

        var rows = new List<VaisalaForecastRow>(kept.Sum(r => r.Length));
        foreach (var run in kept) rows.AddRange(ToRows(run, unit.Project, _descriptor));

        _logger.LogDebug("[{Loader}] {Unit}: {Runs} run(s), {Rows} row(s) from {Pages} page(s)",
            _descriptor.LoaderId, unit.DisplayName, kept.Count, rows.Count, pages);
        return rows;
    }

    /// <summary>Hour <c>i</c> of a run → one row; <c>HourEndingAt = start + i × 3600 s</c>, all instants in Central.</summary>
    internal static IEnumerable<VaisalaForecastRow> ToRows(VaisalaRun run, VaisalaProject project, VaisalaApiDescriptor descriptor)
    {
        var creation = VaisalaTime.ToCentral(run.CreationTime);
        var init = VaisalaTime.ToCentral(run.InitializationTime);
        var width = descriptor.Variables.Count;
        for (var i = 0; i < run.Length; i++)
        {
            var values = new double?[width];
            for (var v = 0; v < width; v++)
                values[v] = run.Values[v] is { } series ? series[i] : null;

            yield return new VaisalaForecastRow
            {
                ProjectName = project.Name,
                ProjectId = project.Id,
                CreationTime = creation,
                InitializationTime = init,
                HourEndingAt = VaisalaTime.HourEnding(run.StartTime, i),
                Values = values,
            };
        }
    }

    /// <summary>Design §5.2 rules 1, 4, 5 on the envelope; rules 2-3 per run in <see cref="ParseRun"/>.</summary>
    internal static VaisalaPage ParsePage(JsonElement root, VaisalaApiDescriptor d, VaisalaProject project, DateTimeOffset bound, string where)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new VaisalaContractException($"{where}: the body is not a JSON object");

        // Rule 1: the envelope echoes the project name and the source (ordinal).
        var echoedProject = Str(root, "project");
        if (!string.Equals(echoedProject, project.Name, StringComparison.Ordinal))
            throw new VaisalaDataException($"{where}: envelope project is '{Short(echoedProject)}' but '{project.Name}' was requested");
        var echoedSource = Str(root, "source");
        if (!string.Equals(echoedSource, d.Source, StringComparison.Ordinal))
            throw new VaisalaDataException($"{where}: envelope source is '{Short(echoedSource)}' but '{d.Source}' was requested");

        if (!root.TryGetProperty("forecasts", out var forecasts) || forecasts.ValueKind != JsonValueKind.Array)
            throw new VaisalaContractException($"{where}: the envelope has no 'forecasts' array");
        var count = forecasts.GetArrayLength();
        if (count > VaisalaApiClient.PageLimit)
            throw new VaisalaDataException($"{where}: {count} runs on a page requested with limit={VaisalaApiClient.PageLimit}; the vendor ignored the limit");

        var runs = new List<VaisalaRun>(count);
        var collapsed = new List<VaisalaCollapsedCopy>();
        var n = 0;
        foreach (var item in forecasts.EnumerateArray())
        {
            var at = $"{where} run {n}";
            var run = ParseRun(item, d, project, at);
            n++;

            // Rule 4: every run strictly before the bound, newest first.
            if (run.CreationTime >= bound)
                throw new VaisalaDataException(
                    $"{at}: creation_time {VaisalaTime.Format(run.CreationTime)} is not before max_creation_time {VaisalaTime.FormatBound(bound)}");
            if (runs.Count > 0)
            {
                var previous = runs[^1];
                // Rule 5: a second run with the same creation_time is kept out of the key, or it fails the unit.
                if (run.CreationTime == previous.CreationTime)
                {
                    collapsed.Add(Collapse(previous, run, d, project, at));
                    continue;
                }
                if (run.CreationTime > previous.CreationTime)
                    throw new VaisalaDataException(
                        $"{at}: creation_time {VaisalaTime.Format(run.CreationTime)} is newer than the run before it; the page is not newest-first");
            }

            runs.Add(run);
        }

        return new VaisalaPage(runs, count, collapsed);
    }

    /// <summary>
    /// Rule 5 (design §5.2). <paramref name="copy"/> shares <paramref name="kept"/>'s creation_time. It is the same
    /// run, and is dropped in favour of the vendor's first copy, only when its initialization_time, start_time and
    /// length match and every deterministic series is identical; only quantile series may differ. The vendor's
    /// order of such copies was verified stable (7 requests, 4 bounds, limits 10 and 3), so "first" is
    /// deterministic; a later page that serves another copy first is caught by the cross-page compare. Anything else
    /// is two different runs the key cannot hold, and fails the unit.
    /// </summary>
    internal static VaisalaCollapsedCopy Collapse(VaisalaRun kept, VaisalaRun copy, VaisalaApiDescriptor d, VaisalaProject project, string where)
    {
        var shared = $"{where}: two different runs share creation_time {VaisalaTime.Format(copy.CreationTime)}";
        const string key = "the key (project, CreationTime, HourEndingAt) cannot hold both";

        if (kept.InitializationTime != copy.InitializationTime || kept.StartTime != copy.StartTime || kept.Length != copy.Length)
            throw new VaisalaDataException($"{shared} (initialization_time, start_time or length differ); {key}");

        var differing = new List<string>();
        foreach (var v in project.Requested)
        {
            var index = d.IndexOf(v.ApiName);
            if (SameSeries(kept.Values[index], copy.Values[index])) continue;
            if (!v.IsQuantile)
                throw new VaisalaDataException($"{shared} ('{v.ApiName}' differs, and it is not a quantile series); {key}");
            differing.Add(v.ApiName);
        }

        return new VaisalaCollapsedCopy(kept.CreationTime, differing);
    }

    /// <summary>Value-for-value equality; both values came from vendor JSON, so equal text gives equal doubles.</summary>
    private static bool SameSeries(double?[]? a, double?[]? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    /// <summary>Design §3 and §5.2 rules 2-3 for one run.</summary>
    internal static VaisalaRun ParseRun(JsonElement item, VaisalaApiDescriptor d, VaisalaProject project, string where)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new VaisalaDataException($"{where} is not a JSON object");

        var creation = Time(item, "creation_time", where);
        var init = Time(item, "initialization_time", where);
        var start = Time(item, "start_time", where);

        // Hour-ending semantics were verified only for whole-hour starts and 3600 s samples (design §3).
        if (start.Minute != 0 || start.Second != 0 || start.UtcDateTime.Minute != 0)
            throw new VaisalaDataException($"{where}: start_time {VaisalaTime.Format(start)} is not on a whole hour");
        var samplePeriod = Int(item, "sample_period", where);
        if (samplePeriod != VaisalaTime.SamplePeriodSeconds)
            throw new VaisalaDataException($"{where}: sample_period is {samplePeriod}; only {VaisalaTime.SamplePeriodSeconds} is supported");
        var length = Int(item, "length", where);
        if (length < 1)
            throw new VaisalaDataException($"{where}: length is {length}; expected at least 1");

        if (!item.TryGetProperty("variables", out var variables) || variables.ValueKind != JsonValueKind.Object)
            throw new VaisalaDataException($"{where}: 'variables' is missing or not an object");

        var values = new double?[]?[d.Variables.Count];
        foreach (var v in project.Requested)
        {
            var index = d.IndexOf(v.ApiName);
            var at = $"{where} variable '{v.ApiName}'";
            if (!variables.TryGetProperty(v.ApiName, out var variable) || variable.ValueKind != JsonValueKind.Object)
                throw new VaisalaDataException($"{at} was requested but is missing from the run");

            var unit = Str(variable, "unit");
            if (!string.Equals(unit, v.Unit, StringComparison.Ordinal))
                throw new VaisalaDataException($"{at}: unit is '{Short(unit)}', expected '{v.Unit}'; a unit change would store wrong numbers");

            if (!variable.TryGetProperty("values", out var array) || array.ValueKind != JsonValueKind.Array)
                throw new VaisalaDataException($"{at}: 'values' is missing or not an array");
            if (array.GetArrayLength() != length)
                throw new VaisalaDataException($"{at}: {array.GetArrayLength()} value(s) but length is {length}");

            var series = new double?[length];
            var i = 0;
            foreach (var element in array.EnumerateArray())
            {
                series[i] = Value(element, v, $"{at} value {i}");
                i++;
            }
            values[index] = series;
        }

        return new VaisalaRun(creation, init, start, length, values);
    }

    /// <summary>Rule 3: a JSON number (finite) or <c>null</c>; a category must be an integer 0…255.</summary>
    private static double? Value(JsonElement element, VaisalaVariable v, string where)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.Number when element.TryGetDouble(out var d) && double.IsFinite(d):
                if (v.Kind == VaisalaValueKind.Category && (d != Math.Floor(d) || d < byte.MinValue || d > byte.MaxValue))
                    throw new VaisalaDataException($"{where} is {element.GetRawText()}; a category must be an integer 0..255");
                return d;
            case JsonValueKind.Number:
                throw new VaisalaDataException($"{where} is {Short(element.GetRawText())}, which is not a finite double");
            default:
                throw new VaisalaDataException($"{where} is a {element.ValueKind}; expected a number or null");
        }
    }

    private static DateTimeOffset Time(JsonElement item, string name, string where)
    {
        var text = Str(item, name);
        if (!VaisalaTime.TryParseVendor(text, out var value))
            throw new VaisalaDataException(
                $"{where}: {name} '{Short(text)}' is not yyyy-MM-ddTHH:mm:ss±hh:mm (a missing offset or fractional seconds would change the key)");
        return value;
    }

    private static int Int(JsonElement item, string name, string where) =>
        item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n
            : throw new VaisalaDataException($"{where}: '{name}' is missing or not an integer");

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A vendor value quoted into a message: bounded.</summary>
    internal static string Short(string? s) => s is null ? "(missing)" : s.Length <= 60 ? s : s[..60] + "...";
}
