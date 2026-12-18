using Microsoft.Extensions.Logging;

namespace DataLoader.SoCalGas;

internal enum LedgerProbeOutcome
{
    /// <summary>A 200 ledger body for [T, T]: its <c>Last Published Date</c> keys the window; the body may be applied.</summary>
    Fetched,

    /// <summary>The GET failed (transient after retries, or a non-200): the window key falls back to <c>lp=unknown</c>.</summary>
    Failed
}

/// <summary>The enumeration-time one-day ledger GET (design §5.4).</summary>
/// <param name="LastPublished">The R1 token's stamp (parsed or not); null when the GET failed.</param>
/// <param name="IsRunStop">403/429/503+Retry-After: the run stops before any unit.</param>
internal sealed record LedgerProbeResult(
    LedgerProbeOutcome Outcome,
    LedgerScope Scope,
    SoCalGasResponse? Response,
    PacificStamp? LastPublished,
    string? Error,
    bool IsRunStop = false);

/// <summary>
/// The hourly ledger probe (design §5.4): one GET of [T, T] (51 KB decoded, 6.8 KB on the wire). Its
/// <c>Last Published Date</c> keys the 90-day window (R1); its body is held so the probe-apply unit can store
/// today's column without a second request. The token's reliability is unverified (§13 item 11), so the
/// hourly probe apply and the daily past-hot read are the safety net.
/// </summary>
internal sealed class LedgerTokenProbe
{
    private readonly SoCalGasFetcher _fetcher;
    private readonly ILogger _logger;

    public LedgerTokenProbe(SoCalGasFetcher fetcher, ILogger logger)
    {
        _fetcher = fetcher;
        _logger = logger;
    }

    public async Task<LedgerProbeResult> ProbeAsync(DateTime today, CancellationToken ct)
    {
        var scope = LedgerScope.Create(today, today);
        SoCalGasResponse response;
        try
        {
            response = await _fetcher.FetchOkAsync(SoCalGasDescriptors.Maintenance,
                _fetcher.Api.LedgerUri(scope.From, scope.To), $"maintenance probe {scope}", ct).ConfigureAwait(false);
        }
        catch (SoCalGasRunStopException ex)
        {
            return new LedgerProbeResult(LedgerProbeOutcome.Failed, scope, null, null, ex.Message, IsRunStop: true);
        }
        catch (SoCalGasUnitException ex)
        {
            _logger.LogWarning("SoCalGas maintenance probe failed ({Error}); the window key falls back to lp=unknown", ex.Message);
            return new LedgerProbeResult(LedgerProbeOutcome.Failed, scope, null, null, ex.Message);
        }

        string html;
        try
        {
            html = SoCalGasHttp.Decode(response, SoCalGasDescriptors.Maintenance);
        }
        catch (SoCalGasUnitException ex)
        {
            return new LedgerProbeResult(LedgerProbeOutcome.Failed, scope, null, null, ex.Message);
        }

        var stamp = LedgerParser.ReadLastPublished(html);
        _logger.LogInformation("SoCalGas maintenance probe {Scope}: {Bytes:N0} bytes, Last Published {Stamp}",
            scope, response.Body.Length, stamp.Text ?? "(not found)");
        return new LedgerProbeResult(LedgerProbeOutcome.Fetched, scope, response, stamp, null);
    }
}

/// <summary>The outcome of a vendor floor probe.</summary>
internal sealed record VendorFloorProbeResult(DateTime? FloorDate, DateTimeOffset ProbedAtUtc, string? Error, bool IsRunStop = false);

/// <summary>
/// The Daily Operations archive floor probe (design §5.3): GET <c>estimateDate=01/01/2000</c>, which answers
/// <c>[msg:24526] Estimate Date cannot be earlier than MM/dd/yyyy</c>; the date in that text is the floor.
/// Run once a day (the first run at or after <c>CorrectionHourCentral</c>) and in any run while none is stored.
/// </summary>
internal sealed class VendorFloorProbe
{
    private readonly SoCalGasFetcher _fetcher;
    private readonly ILogger _logger;

    public VendorFloorProbe(SoCalGasFetcher fetcher, ILogger logger)
    {
        _fetcher = fetcher;
        _logger = logger;
    }

    public async Task<VendorFloorProbeResult> ProbeAsync(DateTime today, CancellationToken ct)
    {
        SoCalGasResponse response;
        try
        {
            response = await _fetcher.FetchOkAsync(SoCalGasDescriptors.DailyOperations,
                _fetcher.Api.DailyOpsUri(SoCalGasWindows.FloorProbeDate), "daily-operations floor probe", ct).ConfigureAwait(false);
        }
        catch (SoCalGasRunStopException ex)
        {
            return new VendorFloorProbeResult(null, DateTimeOffset.UtcNow, ex.Message, IsRunStop: true);
        }
        catch (SoCalGasUnitException ex)
        {
            return new VendorFloorProbeResult(null, DateTimeOffset.UtcNow, ex.Message);
        }

        string html;
        try
        {
            html = SoCalGasHttp.Decode(response, SoCalGasDescriptors.DailyOperations);
        }
        catch (SoCalGasUnitException ex)
        {
            return new VendorFloorProbeResult(null, response.FetchedAtUtc, ex.Message);
        }

        var classification = DailyOpsParser.Classify(html);
        if (classification is not { Kind: DailyOpsPageKind.BeforeFloor, FloorDate: { } floor })
            return new VendorFloorProbeResult(null, response.FetchedAtUtc,
                $"the floor probe answered {classification.Kind} ({classification.Message ?? "no message"}), not msg:24526 with a date");

        if (floor > today || floor <= SoCalGasWindows.FloorProbeDate)
            return new VendorFloorProbeResult(null, response.FetchedAtUtc,
                $"the floor probe's date {SoCalGasTime.Iso(floor)} is outside ({SoCalGasTime.Iso(SoCalGasWindows.FloorProbeDate)}, {SoCalGasTime.Iso(today)}]");

        _logger.LogInformation("SoCalGas: Daily Operations vendor floor is {Floor}", SoCalGasTime.Iso(floor));
        return new VendorFloorProbeResult(floor, response.FetchedAtUtc, null);
    }
}
