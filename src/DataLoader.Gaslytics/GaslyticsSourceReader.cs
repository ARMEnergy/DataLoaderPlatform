using System.Globalization;
using System.Text;
using System.Text.Json;
using DataLoader.Core.Resilience;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.Gaslytics;

/// <summary>What one unit did.</summary>
internal sealed class GaslyticsUnitOutcome
{
    public int RowsRead { get; init; }
    public int Pages { get; init; }
    public int Restarts { get; init; }
    public StagedScopeApplyResult Applied { get; init; }

    /// <summary>The vintage the forecast's rows carried; null for other endpoints.</summary>
    public DateTime? Vintage { get; init; }

    public bool EmptyRead => RowsRead == 0;
}

/// <summary>
/// The scope changed (or a page came back short) while it was being read: discard the stage and
/// restart from page 1, ONCE (design §3). Internal to the reader.
/// </summary>
internal sealed class GaslyticsRestartException : GaslyticsUnitException
{
    public GaslyticsRestartException(string message) : base(message) { }
}

/// <summary>
/// Reads one unit page by page into its own stage slice, then applies it ONCE (P1, design §6.2).
/// Every guard of the status matrix (§3) that concerns a 200's CONTENT lives here; the status
/// codes themselves are classified by <see cref="GaslyticsApiClient"/>.
///
/// <list type="number">
///   <item><b>Page 1</b>: <c>metadata.count</c> must be within the scope's ceiling (the
///     ignored-filter guard) BEFORE any second request; <c>count: 0</c> succeeds only where §4.6
///     allows it.</item>
///   <item><b>Every page</b>: <c>metadata.count</c> must equal page 1's, else discard and restart
///     once (the vendor is publishing). Each page before the last holds exactly <c>pageSize</c>
///     rows and the last holds the remainder; a short or empty page is re-requested twice, then the
///     unit restarts. Each row is built (§6.4), asserted in scope (P2) and its key checked for a
///     repeat — compared AS SQL WILL (case-insensitive, trailing blanks ignored), because the
///     stage's primary key uses the database collation. Then ONE stage call per page.</item>
///   <item><b>End</b>: rows read = <c>count</c> = rows staged, then ONE apply. Only changes are
///     counted, so a healthy re-read reports 0.</item>
///   <item><b>Failure</b>: the stage is discarded (best effort; swept after 24 h anyway), EXCEPT
///     after a shrink-guard trip, whose stage is kept for diagnosis (§9).</item>
/// </list>
/// </summary>
internal sealed class GaslyticsSourceReader
{
    private const int PageReRequests = 2;
    private const char KeySeparator = '\u001F';

    private readonly GaslyticsEndpoint _endpoint;
    private readonly GaslyticsApiClient _api;
    private readonly IStagedScopeWriter _writer;
    private readonly GaslyticsSettings _settings;
    private readonly GaslyticsRowBuilder _builder;
    private readonly ILogger _logger;
    private int _unknownFieldsWarned;

    public GaslyticsSourceReader(
        GaslyticsEndpoint endpoint, GaslyticsApiClient api, IStagedScopeWriter writer, GaslyticsSettings settings, ILogger logger)
    {
        _endpoint = endpoint;
        _api = api;
        _writer = writer;
        _settings = settings;
        _builder = new GaslyticsRowBuilder(endpoint);
        _logger = logger;
    }

    public async Task<GaslyticsUnitOutcome> ReadAsync(GaslyticsWorkUnit unit, GaslyticsWindows windows, CancellationToken ct)
    {
        var restarts = 0;

        while (true)
        {
            var session = _writer.BeginSession();
            try
            {
                var (rowsRead, pages, vintage) = await StageAllAsync(unit, session, ct).ConfigureAwait(false);

                if (unit.Scope.IsVintage)
                    await WarnOnVintageGapAsync(unit, vintage, ct).ConfigureAwait(false);

                var applied = await session
                    .ApplyAsync(unit.Scope.ApplyRequest(_settings.MaxDeleteFraction, vintage), ct)
                    .ConfigureAwait(false);

                var outcome = new GaslyticsUnitOutcome
                {
                    RowsRead = rowsRead, Pages = pages, Restarts = restarts, Applied = applied, Vintage = vintage
                };

                // After the apply on purpose: a late vintage is still the current one, and keeping
                // it is never wrong. The unit then fails so the lateness alerts (§4.3).
                if (unit.Scope.IsVintage)
                    EnforceForecastDeadline(unit, vintage, windows);

                return outcome;
            }
            catch (GaslyticsRestartException ex) when (restarts == 0)
            {
                restarts++;
                await session.TryDiscardAsync(ex).ConfigureAwait(false);
                _logger.LogWarning("Gaslytics {Unit}: {Reason}. Stage discarded; restarting from page 1 (once)",
                    unit.DisplayName, ex.Message);
            }
            catch (Exception ex)
            {
                await session.TryDiscardAsync(ex).ConfigureAwait(false);
                if (ex is StagedScopeApplyException apply)
                    throw new GaslyticsUnitException(DescribeApplyFailure(unit, apply), apply);
                throw;
            }
        }
    }

    /// <summary>Reads every page into the session. Returns rows read, pages fetched and the forecast vintage.</summary>
    private async Task<(int Rows, int Pages, DateTime? Vintage)> StageAllAsync(
        GaslyticsWorkUnit unit, IStagedScopeSession session, CancellationToken ct)
    {
        var scope = unit.Scope;
        var pageSize = _settings.EffectivePageSize;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DateTime? vintage = null;
        long declared = -1;
        var expectedPages = 1;
        var rowsRead = 0;
        var page = 1;

        while (true)
        {
            var uri = BuildPageUri(scope, page, pageSize);
            var what = $"{unit.DisplayName} page {page}";
            List<object?[]>? rows = null;

            for (var attempt = 1; rows is null; attempt++)
            {
                using var document = await _api.GetJsonAsync(uri, what, ct).ConfigureAwait(false);
                var (count, results) = ReadEnvelope(document.RootElement, what, pageSize);

                if (page == 1)
                {
                    // ⚠ The ignored-filter guard, BEFORE any second request: a malformed filter
                    // answers 200 with the whole 203.8M-row dataset (API §3.1).
                    if (count > scope.Ceiling)
                        throw new GaslyticsUnitException(
                            $"{what}: metadata.count {count:N0} exceeds this unit's ceiling of {scope.Ceiling:N0}, so the " +
                            $"filter was not applied (API §3.1). Nothing further was requested. Filter: " +
                            $"{scope.Filter ?? "(none)"}");

                    if (count == 0 && !scope.EmptySucceeds && !scope.EmptySucceedsIfStoredEmpty)
                        throw new GaslyticsUnitException(
                            $"{what}: 0 rows for {scope.Describe()}, a scope that always has rows (design §4.6). " +
                            "Failed so it alerts and is retried, rather than recorded done.");

                    if (count == 0 && scope.EmptySucceedsIfStoredEmpty)
                        _logger.LogInformation(
                            "Gaslytics {What}: 0 rows for {Scope}; applied with the shrink guard on, so it succeeds only " +
                            "if the stored scope holds no live rows either", what, scope.Describe());

                    declared = count;
                    expectedPages = count == 0 ? 1 : (int)((count + pageSize - 1) / pageSize);
                }
                else if (count != declared)
                {
                    throw new GaslyticsRestartException(
                        $"{what}: metadata.count changed from {declared:N0} (page 1) to {count:N0}; the vendor is " +
                        "publishing into this scope");
                }

                var expectedOnPage = page < expectedPages
                    ? pageSize
                    : (int)(declared - (long)(expectedPages - 1) * pageSize);

                if (results.GetArrayLength() != expectedOnPage)
                {
                    var problem = $"{what}: {results.GetArrayLength():N0} row(s) where {expectedOnPage:N0} were due " +
                                  $"(count {declared:N0}, pageSize {pageSize:N0})";
                    if (attempt <= PageReRequests)
                    {
                        _logger.LogWarning("Gaslytics {Problem}; re-requesting the page", problem);
                        continue;
                    }
                    throw new GaslyticsRestartException(problem);
                }

                rows = BuildRows(unit, results, keys, ref vintage, page);
            }

            if (rows.Count > 0)
                await session.StageAsync(rows, ct).ConfigureAwait(false);
            rowsRead += rows.Count;

            if (page >= expectedPages) break;
            page++;
        }

        if (rowsRead != declared || session.StagedRows != rowsRead)
            throw new GaslyticsUnitException(
                $"{unit.DisplayName}: read {rowsRead:N0} row(s) and staged {session.StagedRows:N0}, but " +
                $"metadata.count is {declared:N0}. Paging was unstable; nothing was applied.");

        return (rowsRead, page, vintage);
    }

    private List<object?[]> BuildRows(
        GaslyticsWorkUnit unit, JsonElement results, HashSet<string> keys, ref DateTime? vintage, int page)
    {
        var rows = new List<object?[]>(results.GetArrayLength());
        var index = 0;

        foreach (var element in results.EnumerateArray())
        {
            index++;

            // A new vendor field never stops the data: one warning per run per endpoint.
            if (index == 1 && Volatile.Read(ref _unknownFieldsWarned) == 0)
            {
                var unknown = _builder.UnknownProperties(element);
                if (unknown.Count > 0 && Interlocked.Exchange(ref _unknownFieldsWarned, 1) == 0)
                    _logger.LogWarning(
                        "Gaslytics {Endpoint}: the vendor sent field(s) this loader does not store: {Fields}. " +
                        "Data keeps flowing; model them in sql/Gaslytics/002 and GaslyticsDescriptors to keep them",
                        _endpoint.Name, string.Join(", ", unknown));
            }

            object?[] row;
            try
            {
                row = _builder.Build(element);
            }
            catch (GaslyticsRowException ex)
            {
                throw new GaslyticsUnitException(
                    $"{unit.DisplayName} page {page} row {index}: {ex.Message}. The unit fails rather than store a " +
                    "wrong or truncated value (design §6.4).", ex);
            }

            if (unit.Scope.Violation(row, ref vintage) is { } violation)
                throw new GaslyticsUnitException(
                    $"{unit.DisplayName} page {page} row {index}: a row outside the unit's scope ({violation}). The " +
                    $"filter was ignored or the vendor drifted; nothing was applied. Filter: {unit.Scope.Filter ?? "(none)"}");

            var key = KeyToken(row);
            if (!keys.Add(key))
                throw new GaslyticsUnitException(
                    $"{unit.DisplayName} page {page} row {index}: key ({KeyNames()}) = {key.Replace(KeySeparator, '|')} " +
                    "repeats within the read. Either paging is unstable or the key does not identify a row; " +
                    "nothing was applied.");

            rows.Add(row);
        }

        return rows;
    }

    /// <summary>Parses the success envelope: <c>metadata.count</c> and the <c>results</c> array.</summary>
    private static (long Count, JsonElement Results) ReadEnvelope(JsonElement root, string what, int pageSize)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object)
            throw new GaslyticsUnitException($"{what}: HTTP 200 without a 'metadata' envelope.");

        if (!metadata.TryGetProperty("count", out var countElement) ||
            countElement.ValueKind != JsonValueKind.Number || !countElement.TryGetInt64(out var count) || count < 0)
            throw new GaslyticsUnitException($"{what}: metadata.count is missing or not a non-negative number.");

        // The vendor's default is 1,000; a page size it did not honour would make every page
        // "short" and look like truncation. Say so plainly instead.
        if (metadata.TryGetProperty("pageSize", out var echoed) && echoed.ValueKind == JsonValueKind.Number &&
            echoed.TryGetInt32(out var size) && size != pageSize)
            throw new GaslyticsUnitException(
                $"{what}: requested pageSize {pageSize} but metadata.pageSize is {size}; the vendor did not honour it.");

        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            if (count == 0 && root.TryGetProperty("results", out var r) && r.ValueKind == JsonValueKind.Null)
                return (0, EmptyArray.RootElement);
            throw new GaslyticsUnitException($"{what}: HTTP 200 without a 'results' array.");
        }

        return (count, results);
    }

    private static readonly JsonDocument EmptyArray = JsonDocument.Parse("[]");

    /// <summary>The page request (§6.2). Filter and sort strings are pinned by tests, byte for byte.</summary>
    internal string BuildPageUri(GaslyticsScope scope, int page, int pageSize)
    {
        var query = new List<KeyValuePair<string, string>>(4);
        if (scope.Filter is not null) query.Add(KeyValuePair.Create("filter", scope.Filter));
        query.Add(KeyValuePair.Create("sort", scope.Sort));
        query.Add(KeyValuePair.Create("pageSize", pageSize.ToString(CultureInfo.InvariantCulture)));
        query.Add(KeyValuePair.Create("page", page.ToString(CultureInfo.InvariantCulture)));
        return _api.BuildUri(_endpoint.Name, query);
    }

    /// <summary>The row's natural key as SQL compares it: strings case-insensitive (the set's comparer), trailing blanks ignored.</summary>
    private string KeyToken(object?[] row)
    {
        var sb = new StringBuilder(64);
        foreach (var i in _endpoint.KeyIndexes)
        {
            if (sb.Length > 0) sb.Append(KeySeparator);
            sb.Append(row[i] switch
            {
                DateTime d => GaslyticsTime.Iso(d),
                string s => s.TrimEnd(' '),
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                null => "<null>",
                var other => other.ToString()
            });
        }
        return sb.ToString();
    }

    private string KeyNames() => string.Join(", ", _endpoint.KeyIndexes.Select(i => _endpoint.Columns[i].Name));

    // ---- forecast vintage rules (§4.3) ---------------------------------------------------------

    /// <summary>
    /// Fails the forecast unit (AFTER its apply) when the vendor's vintage is late: a run STARTING at
    /// or after <c>ForecastDeadlineHourCentral</c> without today's vintage, or a vintage more than a
    /// day old at any hour. Before the deadline, yesterday's vintage is a success ("not yet published").
    /// </summary>
    private void EnforceForecastDeadline(GaslyticsWorkUnit unit, DateTime? vintage, GaslyticsWindows windows)
    {
        if (vintage is not { } v) return;
        var today = windows.Today;

        if (v >= today)
        {
            if (v > today)
                _logger.LogWarning("Gaslytics {Unit}: the vendor's vintage {Vintage} is after today ({Today}, Central)",
                    unit.DisplayName, GaslyticsTime.Iso(v), GaslyticsTime.Iso(today));
            return;
        }

        var deadline = _settings.ForecastDeadlineHourCentral;
        if (v < today.AddDays(-1))
            throw new GaslyticsUnitException(
                $"{unit.DisplayName}: the vendor still serves vintage {GaslyticsTime.Iso(v)}, more than a day before " +
                $"today ({GaslyticsTime.Iso(today)}). It was applied; at least one vintage was never published or " +
                "never captured, and a missed vintage is lost for good (API §3.3).");

        if (windows.StartCentral.Hour >= deadline)
            throw new GaslyticsUnitException(
                $"{unit.DisplayName}: today's vintage not published by {deadline:00}:00 CT (the vendor still serves " +
                $"{GaslyticsTime.Iso(v)}, which was applied). The next run retries.");

        _logger.LogInformation(
            "Gaslytics {Unit}: today's vintage is not yet published (the vendor serves {Vintage}; deadline {Deadline:00}:00 CT)",
            unit.DisplayName, GaslyticsTime.Iso(v), deadline);
    }

    /// <summary>
    /// Warns when the vintage is more than one day after the newest stored one, naming the missed
    /// vintages (they cannot be recovered; the validator reports them too). Best effort, read-only.
    /// </summary>
    private async Task WarnOnVintageGapAsync(GaslyticsWorkUnit unit, DateTime? vintage, CancellationToken ct)
    {
        if (vintage is not { } v) return;

        DateTime? newest;
        try
        {
            await using var conn = new SqlConnection(_settings.ConnectionString);
            await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
            await using var cmd = new SqlCommand(
                "SELECT MAX(ForecastDate) FROM arm.DemandForecast WHERE IsDeleted = 0", conn) { CommandTimeout = 60 };
            var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            newest = value is DateTime d ? d.Date : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Gaslytics {Unit}: could not read the newest stored vintage ({Error}); gap check skipped",
                unit.DisplayName, ex.Message);
            return;
        }

        if (newest is { } n && (v - n).Days > 1)
        {
            var missed = Enumerable.Range(1, (v - n).Days - 1).Select(i => GaslyticsTime.Iso(n.AddDays(i))).ToList();
            _logger.LogWarning(
                "Gaslytics {Unit}: vintage {Vintage} follows the newest stored vintage {Newest}; {Count} vintage(s) were " +
                "never captured and cannot be recovered: {Missed}",
                unit.DisplayName, GaslyticsTime.Iso(v), GaslyticsTime.Iso(n), missed.Count,
                string.Join(", ", missed.Take(20)));
        }
    }

    private static string DescribeApplyFailure(GaslyticsWorkUnit unit, StagedScopeApplyException ex) => ex.Kind switch
    {
        StagedScopeFailureKind.ShrinkGuard =>
            $"{unit.DisplayName}: SHRINK GUARD. {ex.Message} Nothing changed. The stage is kept for diagnosis; see " +
            "docs/runbooks/gaslytics.md (shrink-guard trip).",
        _ => $"{unit.DisplayName}: the apply refused ({ex.Kind}, error {ex.SqlErrorNumber}): {ex.Message} Nothing changed."
    };
}
