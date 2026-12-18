using DataLoader.Core.Abstractions;
using DataLoader.Core.Hosting;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.SoCalGas;

/// <summary>
/// Plugin entry point for the SoCalGas loader: SoCalGas Envoy's public Daily Operations page and Maintenance
/// Impact ledger into database <c>SoCalGas</c>, schema <c>arm</c>. Replaces legacy <c>API_Loader</c> rows 3, 6
/// and 7 and feeds Mako through <c>Mako.DLP.merge_socalgas</c> (sources 1, 4, 5), a
/// <c>core.AdditionalProcesses</c> step, not C#. See docs/design/SoCalGas.md, docs/apis/SoCalGas.md and
/// docs/runbooks/socalgas.md.
///
/// <para>Vendor behaviours that are silent if you get them wrong:</para>
/// <list type="number">
///   <item><b>Every outcome is HTTP 200</b>: not published (msg:6006), before the floor (msg:24526) and malformed
///     (msg:6007) are 200 pages; the body decides (§4.1).</item>
///   <item><b>A bad ledger <c>fromDate</c> returns 223 MB of zeros</b> and a reversed range an empty table:
///     ranges are refused in code before any request, and the body is capped at 8 MB (§4.2).</item>
///   <item><b><c>Last updated</c> is not a change token</b>: a version is stored only when the 140-cell content
///     hash changes, so the 15-minute poll keeps every distinct intra-day version and the ~20:20 PT final (S2).</item>
///   <item><b>Available is clamped at 0</b> when reductions exceed firm capacity: valid data, flagged
///     <c>IsClamped</c> in SQL, never a failure (§13a item 12).</item>
///   <item><b>Stamps say <c>PCT</c> in PST and PDT alike</b>: converted by Core's <c>UsPacificTime</c> rule table.</item>
///   <item><b>Ledger day headers have no year</b>: the year comes from walking the columns from the requested
///     <c>fromDate</c>, never from appending a year to <c>Mon dd</c> (the legacy's Feb 29 bug).</item>
/// </list>
/// </summary>
public sealed class SoCalGasModule : ILoaderModule
{
    public const string Id = "SoCalGas";

    public string LoaderId => Id;
    public string DisplayName => "SoCalGas - Envoy Daily Operations (intra-day versions) and Maintenance Impact ledger";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        // Fail at startup if a descriptor is internally inconsistent; ISO-8859-4 needs the code pages.
        SoCalGasDescriptors.Validate();
        SoCalGasDescriptors.RegisterEncodings();

        // Nothing here is a secret: the site is anonymous, and the database uses integrated security.
        services.AddLoaderSettings<SoCalGasSettings>(configuration, Id);

        services.AddSingleton(sp => new SoCalGasRequestPacer(sp.GetRequiredService<IOptions<SoCalGasSettings>>().Value.MinRequestIntervalMs));

        // INFINITE client timeout (the budget is per attempt, inside the policy: the EIA lesson), no redirects
        // (a 3xx fails the unit), no cookies kept, gzip, no request logging, the platform User-Agent, every
        // request start paced, and the body read INSIDE each attempt under the request's (decoded) cap.
        // Outer to inner: retry → per-attempt timeout → body buffering → pacing → the socket handler.
        services.AddHttpClient(SoCalGasHttp.ClientName, (sp, client) =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            var userAgent = sp.GetRequiredService<IOptions<SoCalGasSettings>>().Value.UserAgent;
            if (!string.IsNullOrWhiteSpace(userAgent))
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent.Trim());
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        })
        .RemoveAllLoggers()
        .AddPolicyHandler((sp, _) =>
        {
            var s = sp.GetRequiredService<IOptions<SoCalGasSettings>>().Value;
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("SoCalGas.Http");
            return SoCalGasHttp.Build(s.RetryCount, s.RetryDelayMs, s.HttpTimeoutSeconds, log);
        })
        .AddHttpMessageHandler(sp =>
        {
            var s = sp.GetRequiredService<IOptions<SoCalGasSettings>>().Value;
            return new SoCalGasBufferingHandler(SoCalGasDescriptors.All.Max(s.MaxBytesFor));
        })
        .AddHttpMessageHandler(sp => new SoCalGasPacingHandler(sp.GetRequiredService<SoCalGasRequestPacer>()));

        // The shared staged-scope writer factory (Core), unchanged. TryAdd: every staged-scope module registers it.
        services.TryAddSingleton<IStagedScopeWriterFactory, StagedScopeWriterFactory>();

        services.AddSingleton<ISoCalGasLoadHistory>(sp => new SqlSoCalGasLoadHistory(
            configuration["Platform:LoadLogConnectionString"],
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("SoCalGas.History")));

        services.AddSingleton<IVendorFloorStore>(sp => new SqlVendorFloorStore(
            sp.GetRequiredService<IOptions<SoCalGasSettings>>().Value.ConnectionString,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("SoCalGas.VendorFloor")));

        services.AddSingleton<SoCalGasPipeline>(BuildPipeline);
    }

    private static SoCalGasPipeline BuildPipeline(IServiceProvider sp)
    {
        var settings = sp.GetRequiredService<IOptions<SoCalGasSettings>>().Value;
        var loggers = sp.GetRequiredService<ILoggerFactory>();
        var writers = sp.GetRequiredService<IStagedScopeWriterFactory>();

        var api = new SoCalGasApiClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(SoCalGasHttp.ClientName), settings, loggers.CreateLogger("SoCalGas.Api"));
        var fetcher = new SoCalGasFetcher(api, settings);

        var writerOptions = new StagedScopeWriterOptions
        {
            StaleStageHours = Math.Max(1, settings.StaleStageHours),
            StageCommandTimeoutSeconds = 120,
            ApplyCommandTimeoutSeconds = Math.Max(30, settings.ApplyCommandTimeoutSeconds),
            DiscardCommandTimeoutSeconds = 60
        };
        var stager = new SoCalGasStager(
            new[] { SoCalGasDescriptors.DailyOpsTable, SoCalGasDescriptors.LedgerTable }
                .Select(t => writers.Create(t, settings.ConnectionString, writerOptions)));

        var reader = new SoCalGasUnitReader(
            new DailyOpsReader(fetcher, stager, loggers.CreateLogger("SoCalGas.DailyOps")),
            new LedgerReader(fetcher, stager, settings, loggers.CreateLogger("SoCalGas.Ledger")));

        return new SoCalGasPipeline(
            new SoCalGasWorkUnitProvider(settings),
            reader,
            new LedgerTokenProbe(fetcher, loggers.CreateLogger("SoCalGas.LedgerProbe")),
            new VendorFloorProbe(fetcher, loggers.CreateLogger("SoCalGas.FloorProbe")),
            sp.GetRequiredService<IVendorFloorStore>(),
            sp.GetRequiredService<ISoCalGasLoadHistory>(),
            sp.GetRequiredService<ILoadLogRepository>(),
            settings,
            loggers.CreateLogger("SoCalGas.Pipeline"));
    }

    public async Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context)
    {
        var loggers = services.GetRequiredService<ILoggerFactory>();
        var logger = loggers.CreateLogger("SoCalGas.Module");
        var settings = services.GetRequiredService<IOptions<SoCalGasSettings>>().Value;

        // A configuration that cannot work fails the run before any request.
        var errors = settings.Validate();
        if (errors.Count > 0)
        {
            var message = $"SoCalGas configuration is invalid: {string.Join("; ", errors)}";
            logger.LogError("{Message}", message);
            return LoaderRunResult.Failed(Id, message, TimeSpan.Zero);
        }

        WarnAboutConfiguration(settings, logger);

        var pipeline = services.GetRequiredService<SoCalGasPipeline>();

        logger.LogInformation(
            "SoCalGas: pages {Endpoints} from {Base}; Daily Operations {DaysBack}/{Settled} (floors 2/2), fill {Fill} x{OpsFill}/run; " +
            "maintenance window {Window} days, probes at [{ProbeHours}] Central, past days floor 10/10, fill x{MaintFill}/run from {Start}, " +
            "audit {AuditDays} days on {AuditDay}; correction hour {Hour}:00 Central; serial, >= {Interval} ms apart",
            string.Join(" -> ", SoCalGasDescriptors.All.Where(settings.IsEnabled).Select(e => e.Name)), settings.BaseUrl,
            settings.DaysBack, settings.SettledAfterDays, settings.FillSettledZone ? "on" : "OFF", settings.OpsFillMaxUnitsPerRun,
            settings.MaintenanceWindowDays, string.Join(", ", settings.MaintenanceProbeHoursCentral ?? new List<int>()),
            settings.MaintFillMaxUnitsPerRun, SoCalGasTime.Iso(settings.MaintenanceHistoryStart), settings.MaintAuditDays,
            settings.AuditDay, settings.CorrectionHourCentral, settings.MinRequestIntervalMs);

        var result = await pipeline.ExecuteAsync(context).ConfigureAwait(false);

        if (settings.ValidateAfterRun && !context.CancellationToken.IsCancellationRequested && pipeline.LastWindows is { } windows)
        {
            var validator = new SoCalGasLoadValidator(settings, loggers.CreateLogger("SoCalGas.Validation"));
            await validator.ValidateAsync(windows, context.CancellationToken).ConfigureAwait(false);
        }

        logger.LogInformation(
            "SoCalGas run complete: {Succeeded} succeeded, {Skipped} already done, {Failed} failed, {Records:N0} change(s){Stop}",
            result.WorkUnitsSucceeded, result.WorkUnitsSkipped, result.WorkUnitsFailed, result.RecordsProcessed,
            pipeline.StopReason is null ? string.Empty : " - run STOPPED");

        return result;
    }

    /// <summary>Startup checks that warn rather than fail: configurations that "work" but do less, or more, than expected.</summary>
    internal static void WarnAboutConfiguration(SoCalGasSettings settings, ILogger logger)
    {
        if (settings.WorkUnitTimeoutSeconds > 0 && settings.UnitBudgetSeconds >= settings.WorkUnitTimeoutSeconds)
            logger.LogWarning(
                "SoCalGas timeout budgets are inconsistent: one unit can take {Budget:N0}s ({Attempts} attempt(s) of {Http}s + backoff " +
                "+ {Apply}s apply), but WorkUnitTimeoutSeconds is {Unit}s, so a unit can be cancelled mid-way",
                settings.UnitBudgetSeconds, settings.RetryCount + 1, settings.HttpTimeoutSeconds, settings.ApplyCommandTimeoutSeconds,
                settings.WorkUnitTimeoutSeconds);

        var worstRequest = SoCalGasHttp.WorstCaseSeconds(settings.RetryCount, settings.HttpTimeoutSeconds, settings.RetryDelayMs);
        if (settings.FetchBudgetSeconds > 0 && settings.FetchBudgetSeconds < worstRequest)
            logger.LogWarning(
                "SoCalGas fetch deadline {Fetch}s is below one request's worst case {Worst:N0}s: the last retry can be cut off; raise " +
                "WorkUnitTimeoutSeconds", settings.FetchBudgetSeconds, worstRequest);

        if (settings.SettledAfterDays < SoCalGasWindows.MaintMinSettledAfterDays || settings.DaysBack < SoCalGasWindows.OpsMinDaysBack)
            logger.LogWarning(
                "SoCalGas DaysBack={DaysBack}/SettledAfterDays={Settled} are below a descriptor floor (Daily Operations 2/2, " +
                "maintenance 10); the floors apply", settings.DaysBack, settings.SettledAfterDays);

        if (settings.MinRequestIntervalMs < 2000)
            logger.LogWarning("SoCalGas MinRequestIntervalMs={Interval} is below the 2,000 ms design pacing for a public utility site",
                settings.MinRequestIntervalMs);

        if (!settings.FillSettledZone || settings.OpsFillMaxUnitsPerRun <= 0 || settings.MaintFillMaxUnitsPerRun <= 0)
            logger.LogWarning("SoCalGas: a backfill is OFF (FillSettledZone={Fill}, OpsFillMaxUnitsPerRun={Ops}, MaintFillMaxUnitsPerRun={Maint})",
                settings.FillSettledZone, settings.OpsFillMaxUnitsPerRun, settings.MaintFillMaxUnitsPerRun);

        if (settings.MaintAuditDays <= 0)
            logger.LogWarning("SoCalGas MaintAuditDays=0: the weekly late-edit audit of the maintenance ledger is off");

        if (settings.AllowEmptyLedger)
            logger.LogWarning(
                "SoCalGas AllowEmptyLedger=true: the ledger apply's empty-event guard (51603) is released. Set it back to false " +
                "after the run that needed it (docs/runbooks/socalgas.md)");
    }
}
