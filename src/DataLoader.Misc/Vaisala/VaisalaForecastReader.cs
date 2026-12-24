using System.Text.Json;
using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace DataLoader.Misc.Vaisala;

/// <summary>One validated run (vintage) of a page. <see cref="Values"/> is indexed by descriptor variable; null = not requested.</summary>
internal sealed record VaisalaRun(
    DateTimeOffset CreationTime, DateTimeOffset InitializationTime, DateTimeOffset StartTime, int Length, double?[]?[] Values);

/// <summary>
/// Reads one unit — one project, one Central creation day — by paging BACKWARDS (design §4), because
/// the vendor ignores <c>min_creation_time</c> (API doc §4):
/// <code>
/// bound = WindowEnd
/// loop: GET limit=10, variables, max_creation_time=bound (exclusive)
///       validate the page (§5.2); de-duplicate runs on creation_time (the overlap run)
///       keep runs with WindowStart ≤ creation_time &lt; WindowEnd
///       stop when the page has &lt; 10 runs or its oldest run is before WindowStart
///       fail when the page added no new run (stuck paging)
///       bound = oldest creation_time + 1 s
/// </code>
/// The +1 s re-request means every page after the first must repeat the previous page's oldest run; a
/// second run created in that same second then shows up as two runs sharing a <c>creation_time</c> on
/// one page, which fails the unit rather than being lost (the table key could not hold both anyway).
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
        var kept = new List<VaisalaRun>();
        var pages = 0;

        for (var page = 1; ; page++)
        {
            if (page > MaxPagesPerUnit)
                throw new VaisalaDataException($"{where}: still paging after {MaxPagesPerUnit} pages; refusing to page further");

            var at = $"{where} page {page}";
            IReadOnlyList<VaisalaRun> runs;
            using (var doc = await _api.GetForecastPageAsync(unit.Project, bound, at, cancellationToken).ConfigureAwait(false))
                runs = ParsePage(doc.RootElement, _descriptor, unit.Project, bound, at);
            pages = page;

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
                    if (prior.InitializationTime != run.InitializationTime || prior.StartTime != run.StartTime || prior.Length != run.Length)
                        throw new VaisalaDataException(
                            $"{at}: two different runs share creation_time {VaisalaTime.Format(run.CreationTime)}; the key (project, CreationTime, HourEndingAt) cannot hold both");
                    continue;   // the expected overlap run
                }

                seen.Add(run.CreationTime, run);
                added++;
                if (run.CreationTime >= from && run.CreationTime < to) kept.Add(run);
            }

            if (runs.Count < VaisalaApiClient.PageLimit || runs[^1].CreationTime < from) break;
            if (added == 0)
                throw new VaisalaDataException($"{at}: the page added no new run (stuck paging at max_creation_time {VaisalaTime.FormatBound(bound)})");

            overlap = runs[^1].CreationTime;
            bound = overlap.Value.AddSeconds(1);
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
    internal static IReadOnlyList<VaisalaRun> ParsePage(JsonElement root, VaisalaApiDescriptor d, VaisalaProject project, DateTimeOffset bound, string where)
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
        var n = 0;
        foreach (var item in forecasts.EnumerateArray())
        {
            var run = ParseRun(item, d, project, $"{where} run {n}");

            // Rule 4: every run strictly before the bound, newest first.
            if (run.CreationTime >= bound)
                throw new VaisalaDataException(
                    $"{where} run {n}: creation_time {VaisalaTime.Format(run.CreationTime)} is not before max_creation_time {VaisalaTime.FormatBound(bound)}");
            if (runs.Count > 0)
            {
                var previous = runs[^1].CreationTime;
                // Rule 5: no two runs share a creation_time.
                if (run.CreationTime == previous)
                    throw new VaisalaDataException(
                        $"{where}: two runs share creation_time {VaisalaTime.Format(run.CreationTime)}; the key (project, CreationTime, HourEndingAt) cannot hold both");
                if (run.CreationTime > previous)
                    throw new VaisalaDataException(
                        $"{where} run {n}: creation_time {VaisalaTime.Format(run.CreationTime)} is newer than the run before it; the page is not newest-first");
            }

            runs.Add(run);
            n++;
        }

        return runs;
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
