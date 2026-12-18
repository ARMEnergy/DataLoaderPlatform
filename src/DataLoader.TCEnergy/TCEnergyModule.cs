using DataLoader.Core.Abstractions;
using DataLoader.Core.Hosting;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.TCEnergy;

/// <summary>
/// Plugin entry point for the TCEnergy loader: TC Energy's public NGTL feeds into database
/// <c>TCEnergy</c>, schema <c>arm</c>. Replaces legacy <c>API_Loader</c> rows 16, 23, 24 and 25 and feeds
/// Mako through <c>Mako.DLP.merge_tcenergy</c> (#16, #24, #25) and <c>Mako.DLP.merge_tcenergy_gpmmcf</c>
/// (#23, derived from the GDSR JSON at 35.30096 in <c>arm.vw_Mako_NgtlGpMmcf</c>): both are
/// <c>core.AdditionalProcesses</c> steps, not C#. See docs/design/TCEnergy.md, docs/apis/TCEnergy.md and
/// docs/runbooks/tcenergy.md.
///
/// <para>Vendor behaviours that are silent if you get them wrong:</para>
/// <list type="number">
///   <item><b>An omitted or ignored GDSR date answers HTTP 200 with the LATEST day</b>: every row's
///     <c>data.gasDay</c> must echo the day asked, or the unit fails (the AGSI trap).</item>
///   <item><b>"Not yet published" is a 500</b> ("There isn't enough data") for the fresh day, and future or
///     malformed dates are 502s. Only D = today − 1 treats them as a 0-row success; older days fail and alert.</item>
///   <item><b>Alberta has been UTC-6 year-round since 2026-11-01</b> and Windows' Mountain zone does not know:
///     local stamps go through <see cref="AlbertaTime"/>'s fixed rule table, never a zone lookup.</item>
///   <item><b>Every DOP value is a string</b>: <c>" "</c> means unrestricted, and free text such as
///     <c>"331 (…)"</c> carries a number; the raw text is always kept (L24-1, L24-2).</item>
///   <item><b>The DOP JSON holds only the current state</b> and is republished intraday: each distinct
///     content is a version, captured by a 15-minute conditional GET (T3).</item>
///   <item><b>The chart CSV is unquoted</b>: a comma in a description would shift every later column, so a
///     line that is not exactly 27 fields fails the unit.</item>
/// </list>
/// </summary>
public sealed class TCEnergyModule : ILoaderModule
{
    public const string Id = "TCEnergy";

    public string LoaderId => Id;
    public string DisplayName => "TCEnergy - TC Energy NGTL gas day summary, daily operating plan, capability/outage chart";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        // Fail at startup if a descriptor is internally inconsistent (would otherwise surface as a failing
        // apply or silently shifted TVP columns).
        TCEnergyEndpoints.Validate();

        // AddLoaderSettings for the standard binding + connection-string defaults. Nothing here is a
        // secret: the feeds are anonymous, and the database uses integrated security.
        services.AddLoaderSettings<TCEnergySettings>(configuration, Id);

        AddClient(services, TCEnergyHttp.AwsClientName);
        AddClient(services, TCEnergyHttp.WebClientName);

        // The shared staged-scope writer factory (Core), unchanged. TryAdd: every staged-scope module
        // registers the same one, and a test can substitute it.
        services.TryAddSingleton<IStagedScopeWriterFactory, StagedScopeWriterFactory>();

        services.AddSingleton<ITCEnergyLoadHistory>(sp => new SqlTCEnergyLoadHistory(
            configuration["Platform:LoadLogConnectionString"],
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("TCEnergy.History")));

        services.AddSingleton<IDopEtagSource>(sp => new SqlDopEtagSource(
            sp.GetRequiredService<IOptions<TCEnergySettings>>().Value.ConnectionString,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("TCEnergy.DopEtag")));

        services.AddSingleton<TCEnergyPipeline>(BuildPipeline);
    }

    /// <summary>
    /// One named client per host: INFINITE client timeout (the budget is per attempt, inside the policy:
    /// the EIA lesson), no redirects (a 3xx fails the unit), no request logging, the platform User-Agent
    /// (accepted by both hosts, design §13a item 12), and the body read INSIDE each attempt under the
    /// request's cap. Outer to inner: retry → per-attempt timeout → body buffering → the socket handler.
    /// No cache headers are sent and nothing assumes a cache (§13a item 13); 51605 guards a stale GDSR.
    /// </summary>
    private static void AddClient(IServiceCollection services, string name)
    {
        services.AddHttpClient(name, (sp, client) =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            var userAgent = sp.GetRequiredService<IOptions<TCEnergySettings>>().Value.UserAgent;
            if (!string.IsNullOrWhiteSpace(userAgent))
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent.Trim());
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        })
        .RemoveAllLoggers()
        .AddPolicyHandler((sp, _) =>
        {
            var s = sp.GetRequiredService<IOptions<TCEnergySettings>>().Value;
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger($"TCEnergy.Http.{name}");
            return TCEnergyHttp.Build(s.RetryCount, s.RetryDelayMs, s.HttpTimeoutSeconds, log, name);
        })
        .AddHttpMessageHandler(sp =>
        {
            // The per-request cap (MaxResponseBytes) rides on the request; this default only backs it up.
            var s = sp.GetRequiredService<IOptions<TCEnergySettings>>().Value;
            return new TCEnergyBufferingHandler(TCEnergyEndpoints.All.Max(s.MaxBytesFor));
        });
    }

    private static TCEnergyPipeline BuildPipeline(IServiceProvider sp)
    {
        var settings = sp.GetRequiredService<IOptions<TCEnergySettings>>().Value;
        var loggers = sp.GetRequiredService<ILoggerFactory>();
        var http = sp.GetRequiredService<IHttpClientFactory>();
        var writers = sp.GetRequiredService<IStagedScopeWriterFactory>();

        var api = new TCEnergyApiClient(
            http.CreateClient(TCEnergyHttp.AwsClientName), http.CreateClient(TCEnergyHttp.WebClientName),
            settings, loggers.CreateLogger("TCEnergy.Api"));
        var fetcher = new TCEnergyFetcher(api, settings);

        var writerOptions = new StagedScopeWriterOptions
        {
            StaleStageHours = Math.Max(1, settings.StaleStageHours),
            StageCommandTimeoutSeconds = 120,
            ApplyCommandTimeoutSeconds = Math.Max(30, settings.ApplyCommandTimeoutSeconds),
            DiscardCommandTimeoutSeconds = 60
        };
        var stager = new TCEnergyStager(
            new[] { TCEnergyEndpoints.GdsrTable, TCEnergyEndpoints.DopTable, TCEnergyEndpoints.ChartTable }
                .Select(t => writers.Create(t, settings.ConnectionString, writerOptions)),
            settings.StageBatchRows);

        var reader = new TCEnergyUnitReader(
            new GdsrReader(fetcher, stager, loggers.CreateLogger("TCEnergy.Gdsr")),
            new DopReader(fetcher, stager, loggers.CreateLogger("TCEnergy.Dop")),
            new ChartReader(fetcher, stager, settings, loggers.CreateLogger("TCEnergy.Chart")));

        return new TCEnergyPipeline(
            new TCEnergyWorkUnitProvider(settings),
            reader,
            new DopProbe(fetcher, sp.GetRequiredService<IDopEtagSource>(), loggers.CreateLogger("TCEnergy.DopProbe")),
            sp.GetRequiredService<ITCEnergyLoadHistory>(),
            sp.GetRequiredService<ILoadLogRepository>(),
            settings,
            loggers.CreateLogger("TCEnergy.Pipeline"));
    }

    public async Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context)
    {
        var loggers = services.GetRequiredService<ILoggerFactory>();
        var logger = loggers.CreateLogger("TCEnergy.Module");
        var settings = services.GetRequiredService<IOptions<TCEnergySettings>>().Value;

        // A configuration that cannot work fails the run before any request.
        var errors = settings.Validate();
        if (errors.Count > 0)
        {
            var message = $"TCEnergy configuration is invalid: {string.Join("; ", errors)}";
            logger.LogError("{Message}", message);
            return LoaderRunResult.Failed(Id, message, TimeSpan.Zero);
        }

        WarnAboutConfiguration(settings, logger);

        var pipeline = services.GetRequiredService<TCEnergyPipeline>();

        logger.LogInformation(
            "TCEnergy: endpoints {Endpoints} from {Aws} and {Web}; GDSR {DaysBack}/{Settled} (floors 2/2), fill {Fill} x{FillMax}/run " +
            "from {Start}; chart hours [{ChartHours}] Central; DOP history from {DopHour}:00 Central; concurrency {Concurrency}",
            string.Join(" -> ", TCEnergyEndpoints.All.Where(e => settings.IsEnabled(e.Name)).Select(e => e.Name)),
            settings.AwsBaseUrl, settings.WebBaseUrl, settings.DaysBack, settings.SettledAfterDays,
            settings.FillSettledZone ? "on" : "OFF", settings.FillMaxUnitsPerRun, TCEnergyTime.Iso(settings.GdsrHistoryStart),
            string.Join(", ", settings.ChartReadHoursCentral ?? new List<int>()), settings.DopHistoryHourCentral,
            settings.MaxConcurrentWorkUnits);

        var result = await pipeline.ExecuteAsync(context).ConfigureAwait(false);

        if (settings.ValidateAfterRun && !context.CancellationToken.IsCancellationRequested && pipeline.LastWindows is { } windows)
        {
            var validator = new TCEnergyLoadValidator(settings, loggers.CreateLogger("TCEnergy.Validation"));
            await validator.ValidateAsync(windows, context.CancellationToken).ConfigureAwait(false);
        }

        logger.LogInformation(
            "TCEnergy run complete: {Succeeded} succeeded, {Skipped} already done, {Failed} failed, {Records:N0} row(s) changed{Stop}",
            result.WorkUnitsSucceeded, result.WorkUnitsSkipped, result.WorkUnitsFailed, result.RecordsProcessed,
            pipeline.StopReason is null ? string.Empty : " - run STOPPED");

        return result;
    }

    /// <summary>Startup checks that warn rather than fail: configurations that "work" but do less, or more, than expected.</summary>
    internal static void WarnAboutConfiguration(TCEnergySettings settings, ILogger logger)
    {
        var budget = settings.UnitBudgetSeconds;
        if (settings.WorkUnitTimeoutSeconds > 0 && budget >= settings.WorkUnitTimeoutSeconds)
            logger.LogWarning(
                "TCEnergy timeout budgets are inconsistent: one unit can take {Budget:N0}s ({Attempts} attempt(s) of {Http}s + backoff " +
                "+ ~{Stage}s staging + {Apply}s apply), but WorkUnitTimeoutSeconds is {Unit}s, so a unit can be cancelled mid-way",
                budget, settings.RetryCount + 1, settings.HttpTimeoutSeconds, TCEnergySettings.StageAllowanceSeconds,
                settings.ApplyCommandTimeoutSeconds, settings.WorkUnitTimeoutSeconds);

        if (settings.SettledAfterDays < TCEnergyWindows.GdsrMinSettledAfterDays || settings.DaysBack < TCEnergyWindows.GdsrMinDaysBack)
            logger.LogWarning(
                "TCEnergy DaysBack={DaysBack}/SettledAfterDays={Settled} are below the GDSR floors 2/2; the floors apply " +
                "(v1/v2 must never be frozen)", settings.DaysBack, settings.SettledAfterDays);

        if (settings.SettledAfterDays > settings.DaysBack)
            logger.LogWarning(
                "TCEnergy SettledAfterDays={Settled} exceeds DaysBack={DaysBack}; DaysBack is raised to it so the settled band " +
                "keeps one day", settings.SettledAfterDays, settings.DaysBack);

        if (!settings.FillSettledZone || settings.FillMaxUnitsPerRun <= 0)
            logger.LogWarning("TCEnergy GDSR fill is OFF (FillSettledZone={Fill}, FillMaxUnitsPerRun={Max}): missing settled " +
                              "days are not backfilled", settings.FillSettledZone, settings.FillMaxUnitsPerRun);

        if (settings.ChartMinPastDays < 40)
            logger.LogWarning(
                "TCEnergy ChartMinPastDays={Days} is below 40: a short file could shrink the chart's hot zone under the observed " +
                "39-day revision lag", settings.ChartMinPastDays);

        if (settings.ChartAllowHorizonShrink)
            logger.LogWarning(
                "TCEnergy ChartAllowHorizonShrink=true: the chart apply may tombstone gas days after a shorter forward window. " +
                "Set it back to false after the release that needed it (TC10, docs/runbooks/tcenergy.md)");

        if (settings.MaxConcurrentWorkUnits > 4)
            logger.LogWarning("TCEnergy MaxConcurrentWorkUnits={Concurrency}: these are small public endpoints (fair use); 2 is " +
                              "the design setting", settings.MaxConcurrentWorkUnits);

        if (settings.ApplyCommandTimeoutSeconds >= settings.WorkUnitTimeoutSeconds && settings.WorkUnitTimeoutSeconds > 0)
            logger.LogWarning(
                "TCEnergy ApplyCommandTimeoutSeconds={Apply} is not below WorkUnitTimeoutSeconds={Unit}; the unit budget becomes " +
                "the apply's real ceiling", settings.ApplyCommandTimeoutSeconds, settings.WorkUnitTimeoutSeconds);
    }
}
