using System.Data;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;

namespace DataLoader.TCEnergy;

/// <summary>
/// The two DOP sources into ONE table pair (<c>arm.DopVersion</c> + <c>arm.DopValue</c>, design §5.3, §5.4,
/// §7.4), versions keyed on <c>(ScheduledDate, ContentHash)</c> (T3):
/// <list type="bullet">
///   <item><b>JSON</b> (<c>@Source 'J'</c>): the body the probe fetched, parsed strictly (§4.2), 24 rows,
///     <c>HistoryOrdinal</c> NULL (stored as 0 by the stage proc), applied with the publication's
///     <c>Last-Modified</c> (Central), <c>ETag</c> and the optional <c>dash*</c> fields.</item>
///   <item><b>History file</b> (<c>@Source 'H'</c>): every row a version of its date with its ordinal
///     within that date in file order, ~65k rows staged in batches, applied once with the file's window.
///     The apply NEVER deletes: a version arm holds is never removed because the file changed.</item>
/// </list>
/// </summary>
internal sealed class DopReader
{
    private readonly TCEnergyFetcher _fetcher;
    private readonly TCEnergyStager _stager;
    private readonly ILogger _logger;

    public DopReader(TCEnergyFetcher fetcher, TCEnergyStager stager, ILogger logger)
    {
        _fetcher = fetcher;
        _stager = stager;
        _logger = logger;
    }

    // ---- the JSON publication (legacy #24) -----------------------------------------------------------

    public async Task<TCEnergyUnitOutcome> ReadJsonAsync(TCEnergyWorkUnit unit, TCEnergyRunState run, CancellationToken ct)
    {
        var response = unit.Probe?.Response
                       ?? throw new InvalidOperationException($"{unit.Key}: a DOP unit must carry the probe's body.");

        if (response.Body.IsEmpty || !TCEnergyHttp.LooksLikeJsonObject(response.Body.Span))
            throw new TCEnergyUnitException(
                $"dop: 200 that is empty or not JSON (an edge error page): {TCEnergyHttp.Describe(response.Body)}. " +
                "Nothing applied; the next run retries.");

        DopVersionPayload version;
        IReadOnlyList<string> unknownKeys;
        int unparsedPercents;
        try
        {
            version = DopParser.ParseJson(response.Body, run.Windows.Today, out unknownKeys, out unparsedPercents);
        }
        catch (TCEnergyFormatException ex)
        {
            throw new TCEnergyUnitException($"dop: {ex.Message}. Nothing was applied (drift).", ex);
        }

        foreach (var key in unknownKeys)
            run.WarnOnce($"dop:unknown-key:{key}", _logger,
                $"dop: new key '{TCEnergyHttp.Quote(key)}' in the DOP JSON is ignored (only dashGasDay/dashMessage are stored)");
        if (unparsedPercents > 0)
            run.WarnOnce("dop:percent-text", _logger,
                $"dop: {unparsedPercents} FT/IT percent value(s) are text, not numbers; stored as NULL with the raw text " +
                "(extend DopValueGrammar if it is a new pattern)");

        var etag = response.ETag;
        if (etag is { Length: > TCEnergyEndpoints.DopETagMaxLength })
            throw new TCEnergyUnitException(
                $"dop: the ETag is {etag.Length} characters, longer than VARCHAR({TCEnergyEndpoints.DopETagMaxLength}); not truncated silently");

        DateTimeOffset? publishedAt = response.LastModified is { } lm
            ? TCEnergyTime.TruncateToSecond(TCEnergyTime.ToCentralOffset(lm))
            : null;

        var request = new StagedScopeApplyRequest(
            new[]
            {
                new StagedScopeParameter("@Source", SqlDbType.Char, "J", Size: 1),
                new StagedScopeParameter("@ScheduledDate", SqlDbType.Date, version.ScheduledDate),
                new StagedScopeParameter("@PublishedAt", SqlDbType.DateTimeOffset, publishedAt),
                new StagedScopeParameter("@ETag", SqlDbType.VarChar, etag, Size: TCEnergyEndpoints.DopETagMaxLength),
                new StagedScopeParameter("@DashGasDay", SqlDbType.NVarChar, version.DashGasDay, Size: TCEnergyEndpoints.DopDashGasDayMaxLength),
                new StagedScopeParameter("@DashMessage", SqlDbType.NVarChar, version.DashMessage, Size: TCEnergyEndpoints.DopDashMessageMaxLength)
            },
            MaxDeleteFraction: 0m, // accepted and ignored by the proc: the DOP apply never tombstones
            ShrinkExempt: false,
            ScopeDescription: $"DOP JSON scheduledDate {TCEnergyTime.Iso(version.ScheduledDate)}");

        var rows = version.ToTvpRows().ToList();
        var applied = await _stager.StageAndApplyAsync(TCEnergyEndpoints.DopTable, rows, request, "dop", ct).ConfigureAwait(false);

        return TCEnergyUnitOutcome.AppliedRows(applied, rows.Count,
            $"scheduledDate {TCEnergyTime.Iso(version.ScheduledDate)}, hash {Convert.ToHexString(version.ContentHash)[..12]}…, " +
            (applied.Inserted > 0 ? "a NEW version" : "a known version (timestamps only)"));
    }

    // ---- the vendor's history file (TC4, TC5) ----------------------------------------------------------

    public async Task<TCEnergyUnitOutcome> ReadHistoryAsync(TCEnergyWorkUnit unit, TCEnergyRunState run, CancellationToken ct)
    {
        var response = await _fetcher.FetchAsync(TCEnergyEndpoints.DopHistory, _fetcher.Api.DopHistoryUri(),
            noRetryOn502: false, ifNoneMatch: null, "dop-history", ct).ConfigureAwait(false);

        if (response.StatusCode != 200)
            throw TCEnergyHttp.StatusFailure("dop-history", response);

        DopParser.DopHistoryFile file;
        try
        {
            file = DopParser.ParseHistory(response.Body, run.Windows.Today);
        }
        catch (TCEnergyFormatException ex)
        {
            throw new TCEnergyUnitException($"dop-history: {ex.Message}. Nothing was applied.", ex);
        }

        if (file.UnparsedPercents > 0)
            run.WarnOnce("dop-history:percent-text", _logger,
                $"dop-history: {file.UnparsedPercents} FT/IT percent value(s) are text, not numbers; stored as NULL with the raw text");

        var request = new StagedScopeApplyRequest(
            new[]
            {
                new StagedScopeParameter("@Source", SqlDbType.Char, "H", Size: 1),
                new StagedScopeParameter("@WindowFrom", SqlDbType.Date, file.WindowFrom),
                new StagedScopeParameter("@WindowTo", SqlDbType.Date, file.WindowTo)
            },
            MaxDeleteFraction: 0m,
            ShrinkExempt: false,
            ScopeDescription: $"DOP history file {TCEnergyTime.Iso(file.WindowFrom)}..{TCEnergyTime.Iso(file.WindowTo)}");

        var applied = await _stager.StageAndApplyAsync(
            TCEnergyEndpoints.DopTable, file.Versions.SelectMany(v => v.ToTvpRows()), request, "dop-history", ct).ConfigureAwait(false);

        var dates = file.Versions.Select(v => v.ScheduledDate).Distinct().Count();
        return TCEnergyUnitOutcome.AppliedRows(applied, file.Versions.Count * TCEnergyEndpoints.DopCells.Count,
            $"{file.Versions.Count:N0} row(s) over {dates:N0} date(s) {TCEnergyTime.Iso(file.WindowFrom)}..{TCEnergyTime.Iso(file.WindowTo)}, " +
            $"{response.Body.Length:N0} bytes, Last-Modified {response.LastModified?.UtcDateTime.ToString("u") ?? "(none)"}");
    }
}
