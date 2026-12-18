using DataLoader.Core.Abstractions;
using DataLoader.Core.Hosting;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.PGE;

/// <summary>
/// Plugin entry point for the PGE loader: PG&amp;E Pipe Ranger's public Storage Activity and Supply &amp; Demand
/// archives into database <c>PGE</c>, schema <c>arm</c>. Replaces legacy <c>API_Loader</c> rows 8–11 and feeds Mako
/// through <c>Mako.DLP.merge_pge</c> (sources 6–9), a <c>core.AdditionalProcesses</c> step, not C#. See
/// docs/design/PGE.md, docs/apis/PGE.md and docs/runbooks/pge.md.
///
/// <para>Vendor behaviours that are silent if you get them wrong:</para>
/// <list type="number">
///   <item><b>The range counts BACKWARD from <c>start_date</c></b>: to read A..B send <c>start_date=B&amp;end_date=A</c>,
///     and assert the returned date line equals the requested set (a "natural" request returns actuals for the wrong
///     days with HTTP 200).</item>
///   <item><b>Days past the horizon are dropped silently</b>: a forecast read before the day's plan posts returns
///     T..T+2 only, which is "plan not yet posted" and stores nothing (yesterday's plan is never labelled today's).</item>
///   <item><b>A malformed date answers 301 (storage) or a 0-byte 200 (S&amp;D)</b>: redirects are not followed, and
///     both fail without retry.</item>
///   <item><b><c>0</c> means "not yet published"</b> for inventory: flagged <c>IsPlaceholder</c> in arm and never sent to
///     Mako (§5.4).</item>
///   <item><b>A past date returns the actual, never the forecast published for it</b>: forecasts are captured live,
///     one version per content change, and are stored only once the day's plan is posted.</item>
/// </list>
/// </summary>
public sealed class PgeModule : ILoaderModule
{
    public const string Id = "PGE";

    public string LoaderId => Id;
    public string DisplayName => "PGE - PG&E Pipe Ranger storage activity and supply & demand archives (actuals, forecast versions)";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        PgeDescriptors.Validate();

        services.AddLoaderSettings<PgeSettings>(configuration, Id);

        services.AddSingleton(sp => new PgeRequestPacer(sp.GetRequiredService<IOptions<PgeSettings>>().Value.MinRequestIntervalMs));

        // Outer to inner: retry → per-attempt timeout → body buffering → pacing → the socket handler. Infinite client
        // timeout (the EIA lesson), NO redirects (the storage 301 must be seen as a 301), no cookies, gzip, no logging.
        services.AddHttpClient(PgeHttp.ClientName, (sp, client) =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            var userAgent = sp.GetRequiredService<IOptions<PgeSettings>>().Value.UserAgent;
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
            var s = sp.GetRequiredService<IOptions<PgeSettings>>().Value;
            return PgeHttp.Build(s.RetryCount, s.RetryDelayMs, s.HttpTimeoutSeconds, sp.GetRequiredService<ILoggerFactory>().CreateLogger("PGE.Http"));
        })
        .AddHttpMessageHandler(sp => new PgeBufferingHandler(sp.GetRequiredService<IOptions<PgeSettings>>().Value.MaxResponseBytes))
        .AddHttpMessageHandler(sp => new PgePacingHandler(sp.GetRequiredService<PgeRequestPacer>()));

        services.TryAddSingleton<IStagedScopeWriterFactory, StagedScopeWriterFactory>();

        services.AddSingleton<IPgeLoadHistory>(sp => new SqlPgeLoadHistory(
            configuration["Platform:LoadLogConnectionString"],
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("PGE.History")));

        services.AddSingleton<PgePipeline>(BuildPipeline);
    }

    private static PgePipeline BuildPipeline(IServiceProvider sp)
    {
        var settings = sp.GetRequiredService<IOptions<PgeSettings>>().Value;
        var loggers = sp.GetRequiredService<ILoggerFactory>();
        var writers = sp.GetRequiredService<IStagedScopeWriterFactory>();

        var api = new PgeApiClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(PgeHttp.ClientName), settings, loggers.CreateLogger("PGE.Api"));
        var fetcher = new PgeFetcher(api, settings);

        var writerOptions = new StagedScopeWriterOptions
        {
            StaleStageHours = Math.Max(1, settings.StaleStageHours),
            StageCommandTimeoutSeconds = 120,
            ApplyCommandTimeoutSeconds = Math.Max(30, settings.ApplyCommandTimeoutSeconds),
            DiscardCommandTimeoutSeconds = 60
        };
        var stager = new PgeStager(
            new[] { PgeDescriptors.ActualTable, PgeDescriptors.ForecastTable }.Select(t => writers.Create(t, settings.ConnectionString, writerOptions)));

        return new PgePipeline(
            new PgeWorkUnitProvider(settings),
            new PgeArchiveReader(fetcher, stager, settings, loggers.CreateLogger("PGE.Archive")),
            sp.GetRequiredService<IPgeLoadHistory>(),
            sp.GetRequiredService<ILoadLogRepository>(),
            settings,
            loggers.CreateLogger("PGE.Pipeline"));
    }

    public async Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context)
    {
        var loggers = services.GetRequiredService<ILoggerFactory>();
        var logger = loggers.CreateLogger("PGE.Module");
        var settings = services.GetRequiredService<IOptions<PgeSettings>>().Value;

        var errors = settings.Validate();
        if (errors.Count > 0)
        {
            var message = $"PGE configuration is invalid: {string.Join("; ", errors)}";
            logger.LogError("{Message}", message);
            return LoaderRunResult.Failed(Id, message, TimeSpan.Zero);
        }

        WarnAboutConfiguration(settings, logger);

        var pipeline = services.GetRequiredService<PgePipeline>();

        logger.LogInformation(
            "PGE: endpoints {Endpoints} from {Base}; forecasts {Source} (T..T+3, every run); actuals {DaysBack}/{Settled} (floors storage " +
            "10/10, S&D 2/2), recent {Recent} days at [{RecentHours}] Central, hot/audit from {Hour}:00, audit {AuditDays} days on {AuditDay}, " +
            "fill {Fill} x{FillMax}/run from {Start}; serial, >= {Interval} ms apart",
            string.Join(" -> ", PgeDescriptors.All.Where(settings.IsEnabled).Select(e => e.Name)), settings.BaseUrl, settings.ForecastSource,
            settings.DaysBack, settings.SettledAfterDays, settings.RecentActualDays,
            string.Join(", ", settings.RecentActualHoursCentral ?? new List<int>()), settings.CorrectionHourCentral, settings.AuditDays,
            settings.AuditDay, settings.FillSettledZone ? "on" : "OFF", settings.FillMaxUnitsPerRun, PgeTime.Iso(settings.ActualHistoryStart),
            settings.MinRequestIntervalMs);

        var result = await pipeline.ExecuteAsync(context).ConfigureAwait(false);

        if (settings.ValidateAfterRun && !context.CancellationToken.IsCancellationRequested && pipeline.LastWindows is { } windows)
        {
            var validator = new PgeLoadValidator(settings, loggers.CreateLogger("PGE.Validation"));
            await validator.ValidateAsync(windows, context.CancellationToken).ConfigureAwait(false);
        }

        logger.LogInformation(
            "PGE run complete: {Succeeded} succeeded, {Skipped} already done, {Failed} failed, {Records:N0} change(s){Stop}",
            result.WorkUnitsSucceeded, result.WorkUnitsSkipped, result.WorkUnitsFailed, result.RecordsProcessed,
            pipeline.StopReason is null ? string.Empty : " - run STOPPED");

        return result;
    }

    internal static void WarnAboutConfiguration(PgeSettings settings, ILogger logger)
    {
        if (settings.WorkUnitTimeoutSeconds > 0 && settings.UnitBudgetSeconds >= settings.WorkUnitTimeoutSeconds)
            logger.LogWarning(
                "PGE timeout budgets are inconsistent: one unit can take {Budget:N0}s ({Attempts} attempt(s) of {Http}s + backoff + {Apply}s " +
                "apply), but WorkUnitTimeoutSeconds is {Unit}s", settings.UnitBudgetSeconds, settings.RetryCount + 1, settings.HttpTimeoutSeconds,
                settings.ApplyCommandTimeoutSeconds, settings.WorkUnitTimeoutSeconds);

        var worstRequest = PgeHttp.WorstCaseSeconds(settings.RetryCount, settings.HttpTimeoutSeconds, settings.RetryDelayMs);
        if (settings.FetchBudgetSeconds > 0 && settings.FetchBudgetSeconds < worstRequest)
            logger.LogWarning(
                "PGE fetch deadline {Fetch}s is below one request's worst case {Worst:N0}s: the last retry can be cut off; raise " +
                "WorkUnitTimeoutSeconds", settings.FetchBudgetSeconds, worstRequest);

        if (settings.SettledAfterDays < PgeDescriptors.Storage.MinSettledAfterDays || settings.DaysBack < PgeDescriptors.Storage.MinDaysBack)
            logger.LogWarning("PGE DaysBack={DaysBack}/SettledAfterDays={Settled} are below the storage floors 10/10; the floors apply",
                settings.DaysBack, settings.SettledAfterDays);

        if (settings.MinRequestIntervalMs < 2000)
            logger.LogWarning("PGE MinRequestIntervalMs={Interval} is below the 2,000 ms design pacing", settings.MinRequestIntervalMs);

        if (!settings.FillSettledZone || settings.FillMaxUnitsPerRun <= 0)
            logger.LogWarning("PGE fill is OFF (FillSettledZone={Fill}, FillMaxUnitsPerRun={Max}): S4's 2015 backfill does not advance",
                settings.FillSettledZone, settings.FillMaxUnitsPerRun);

        if (settings.AuditDays <= 0)
            logger.LogWarning("PGE AuditDays=0: the weekly late-revision audit is off");
    }
}
