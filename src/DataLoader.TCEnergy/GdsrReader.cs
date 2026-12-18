using System.Data;
using System.Text;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;

namespace DataLoader.TCEnergy;

/// <summary>
/// One GDSR unit: <c>gdsr?date=D</c> → the status matrix of design §4.1 → 24 rows (+ unknown fields) →
/// stage once → apply once with the day header as scope parameters (§7.4).
///
/// <list type="table">
///   <item>200 with <c>data.gasDay</c> = <c>D 08:00:00</c>: data. Any other echoed day is the SILENT CLAMP and
///     fails the unit (nothing applied, no retry in this run: the AGSI lesson).</item>
///   <item>500 "There isn't enough data…" on the FRESH day (D = today − 1): not yet published, a 0-row
///     success; the hourly key re-reads it next hour.</item>
///   <item>502 on the FRESH day: treated as "not yet" too (possibly the pre-publication shape, §13 item 5),
///     and not retried there. Safe: the hot pass fails it from tomorrow if it is still missing.</item>
///   <item>500 (any text) or 502 on an older day (D ≤ today − 2): late publication or a vendor fault. 502 was
///     retried by the policy; 500 never is. The unit fails, so a day still unpublished at D+2 ALERTS.</item>
///   <item>404 fails and stops the endpoint; 401/403/407/429 stop the run; 3xx/400 fail; 408/503/504 are retried
///     then fail.</item>
/// </list>
/// </summary>
internal sealed class GdsrReader
{
    /// <summary>The vendor's "not yet" text (API §3.4), ASCII and typographic apostrophes.</summary>
    private static readonly string[] NotEnoughDataMarkers = { "There isn't enough data", "There isn\u2019t enough data" };

    private readonly TCEnergyFetcher _fetcher;
    private readonly TCEnergyStager _stager;
    private readonly ILogger _logger;

    public GdsrReader(TCEnergyFetcher fetcher, TCEnergyStager stager, ILogger logger)
    {
        _fetcher = fetcher;
        _stager = stager;
        _logger = logger;
    }

    /// <summary>True when a body carries the vendor's "not enough data" text.</summary>
    public static bool IsNotEnoughData(ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty) return false;
        var text = Encoding.UTF8.GetString(body.Span);
        return NotEnoughDataMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<TCEnergyUnitOutcome> ReadAsync(TCEnergyWorkUnit unit, TCEnergyRunState run, CancellationToken ct)
    {
        var gasDay = unit.GasDay ?? throw new InvalidOperationException($"{unit.Key}: a GDSR unit must carry its gas day.");
        var fresh = unit.Kind == TCEnergyUnitKind.GdsrFresh;
        var what = $"gdsr {TCEnergyTime.Iso(gasDay)}";

        var response = await _fetcher.FetchAsync(TCEnergyEndpoints.Gdsr, _fetcher.Api.GdsrUri(gasDay),
            noRetryOn502: fresh, ifNoneMatch: null, what, ct).ConfigureAwait(false);

        switch (response.StatusCode)
        {
            case 200:
                break;

            case 500 when fresh && IsNotEnoughData(response.Body):
                return TCEnergyUnitOutcome.NotYetPublished(
                    $"not yet published (500 \"There isn't enough data\" for D = today − 1); the next hour re-reads it");

            case 502 when fresh:
                return TCEnergyUnitOutcome.NotYetPublished(
                    "not yet published (502 for D = today − 1, treated as \"not yet\"; not retried); the next hour re-reads it");

            case 500 when fresh:
                throw new TCEnergyUnitException(
                    $"{what}: HTTP 500 without the \"not enough data\" text on the fresh day: {TCEnergyHttp.Describe(response.Body)}. " +
                    "A vendor fault; the next run retries.");

            case 500:
                throw new TCEnergyUnitException(
                    $"{what}: HTTP 500 ({TCEnergyHttp.Describe(response.Body)}) for a gas day at or before today − 2: late " +
                    "publication or a vendor fault (500 is never retried). A day still unpublished at D+2 is a finding; if it " +
                    "is a confirmed permanent hole, list it in GdsrKnownMissingDays (docs/runbooks/tcenergy.md).");

            case 502:
                throw new TCEnergyUnitException(
                    $"{what}: HTTP 502 after the retry policy ({TCEnergyHttp.Describe(response.Body)}) for a gas day at or before " +
                    "today − 2, inside the published range: a vendor fault (or late publication). The next run retries.");

            default:
                throw TCEnergyHttp.StatusFailure(what, response);
        }

        if (response.Body.IsEmpty || !TCEnergyHttp.LooksLikeJsonObject(response.Body.Span))
            throw new TCEnergyUnitException(
                $"{what}: 200 that is empty or not JSON (an edge error page): {TCEnergyHttp.Describe(response.Body)}. " +
                "Nothing applied; the next run retries.");

        GdsrDayPayload payload;
        try
        {
            payload = GdsrRowBuilder.Parse(response.Body, gasDay);
        }
        catch (TCEnergyFormatException ex)
        {
            throw new TCEnergyUnitException($"{what}: {ex.Message}. Nothing was applied; not retried in this run.", ex);
        }

        foreach (var warning in payload.Warnings)
            run.WarnOnce($"gdsr:{warning}", _logger, $"{what}: {warning}");
        foreach (var field in payload.UnknownFields)
            run.WarnOnce($"gdsr:unknown-field:{field}", _logger,
                $"gdsr: unknown vendor field '{field}' is stored in arm.GdsrValue but not mapped to Mako until arm.GdsrField names it");

        var request = new StagedScopeApplyRequest(
            new[]
            {
                new StagedScopeParameter("@GasDay", SqlDbType.Date, gasDay),
                new StagedScopeParameter("@AsOf", SqlDbType.DateTimeOffset, payload.AsOf),
                new StagedScopeParameter("@AsOfText", SqlDbType.VarChar, payload.AsOfText, Size: TCEnergyEndpoints.GdsrStampTextMaxLength),
                new StagedScopeParameter("@ToleranceLastChanged", SqlDbType.DateTimeOffset, payload.ToleranceLastChanged),
                new StagedScopeParameter("@ToleranceLastChangedText", SqlDbType.VarChar, payload.ToleranceLastChangedText,
                    Size: TCEnergyEndpoints.GdsrStampTextMaxLength)
            },
            // Only an unknown field that vanished can be tombstoned (known fields fail the apply's step 1).
            MaxDeleteFraction: 0.1m,
            ShrinkExempt: false,
            ScopeDescription: $"GasDay {TCEnergyTime.Iso(gasDay)}, asofDay {payload.AsOfText}");

        var rows = payload.Rows.Select(r => r.ToTvpRow()).ToList();
        var applied = await _stager.StageAndApplyAsync(TCEnergyEndpoints.GdsrTable, rows, request, what, ct).ConfigureAwait(false);

        return TCEnergyUnitOutcome.AppliedRows(applied, rows.Count, $"asofDay {payload.AsOfText}, {rows.Count} row(s)");
    }
}
