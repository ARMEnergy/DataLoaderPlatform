using System.Net;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Hosting;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.ERCOT;

/// <summary>Per-process run state shared by the handler chains and the pipeline (one run per process).</summary>
internal sealed class ErcotRunState
{
    public ErcotRunState(ErcotSettings settings, IErcotTokenProvider tokens, TimeProvider time)
    {
        Settings = settings;
        Tokens = tokens;
        Time = time;
        Guard = new ErcotRunGuard();
        Circuit = new ErcotApiCircuit(settings.SlowFailureSeconds);
        Meter = new ErcotRequestMeter();
        ApiLimiter = new ErcotRateLimiter(settings.RequestsPerMinute, time);
        MisLimiter = ErcotRateLimiter.FromIntervalMs(settings.MisMinIntervalMs, time);
        Notes = new ErcotRunNotes();
        MisGate = new SemaphoreSlim(1, 1);
    }

    public ErcotSettings Settings { get; }
    public IErcotTokenProvider Tokens { get; }
    public TimeProvider Time { get; }
    public ErcotRunGuard Guard { get; }
    public ErcotApiCircuit Circuit { get; }
    public ErcotRequestMeter Meter { get; }
    public ErcotRateLimiter ApiLimiter { get; }
    public ErcotRateLimiter MisLimiter { get; }
    public ErcotRunNotes Notes { get; }

    /// <summary>MIS is serial (§6): one request at a time across doc lists and downloads.</summary>
    public SemaphoreSlim MisGate { get; }

    public ErcotHttpDeps Deps(ILogger logger) =>
        new(Settings, Tokens, ApiLimiter, MisLimiter, Circuit, Guard, Meter, Time, logger, MisGate);
}

/// <summary>
/// Plugin entry point for the ERCOT loader (design <c>docs/design/ERCOT.md</c>; vendor
/// <c>docs/apis/ERCOT.md</c>): api.ercot.com public reports (ASL, LF × 2, WPP, solar, DAM SPP, DAM LMP,
/// SCED LMP, price corrections) with archive repair, the MIS annual hub/zone workbooks, and the fuel-mix
/// dashboard, into database <c>ERCOT</c>, schema <c>arm</c>. Replaces <c>API_Loader</c> ids 12, 13, 14, 22,
/// 27–30, 32, 42, 44, FileDownloader Link source 1 and ExcelParser rows 7, 8, 9, 41, 43; feeds Mako
/// through three <c>core.AdditionalProcesses</c> steps (not C#).
///
/// <para>Vendor behaviours that are silent if you get them wrong (each enforced in code and pinned by a test):</para>
/// <list type="number">
///   <item><b>Two fall-back forecast postings share one <c>postedDatetime</c></b>; only the archive's
///     <c>_csv</c>/<c>_xhr_csv</c> pair tells them apart (E2): the data endpoint's rows in that hour are
///     discarded and the fall-back unit loads both.</item>
///   <item><b>NP4-183 and NP6-788 inject "today" when the filter is omitted</b>, visible only in
///     <c>_meta.query.parameters</c>: every request's echo is asserted.</item>
///   <item><b>The data endpoint omits published postings for days</b> (and ASL 2026-10-30 for ≥ 10): every
///     scope is checked for completeness and repaired from the archive (R6).</item>
///   <item><b>MIS answers HTTP 200 for every failure</b>: a download is good only with
///     <c>Content-Disposition</c> and a <c>PK</c> body; never recorded as permanently missing.</item>
///   <item><b>An outage looks like slow 5xx/499</b> (2–4 min each): two consecutive slow failures open
///     the api.ercot.com circuit for the run; MIS and the dashboard carry on.</item>
///   <item><b>Solar labels the spring-forward day 1, 3…24; everything else 1, 2, 4…24</b> (<c>SpringAbsentHour</c>).</item>
/// </list>
/// </summary>
public sealed class ErcotModule : ILoaderModule
{
    public const string Id = "ERCOT";

    public string LoaderId => Id;

    public string DisplayName => "ERCOT - api.ercot.com reports, MIS annual hub/zone prices, fuel-mix dashboard";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        // Fail at startup if a descriptor is internally inconsistent.
        ErcotReports.Validate();

        // AddLoaderSettings (not a bare Configure<>) wires the SEE_DB resolver for TokenUrl / SubscriptionKey.
        services.AddLoaderSettings<ErcotSettings>(configuration, Id);
        services.TryAddSingleton<IStagedScopeWriterFactory, StagedScopeWriterFactory>();

        services.AddSingleton<ErcotTokenProvider>(sp => new ErcotTokenProvider(
            () => sp.GetRequiredService<IHttpClientFactory>().CreateClient(ErcotHttp.TokenClientName),
            sp.GetRequiredService<IOptions<ErcotSettings>>().Value, TimeProvider.System,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("ERCOT.Token")));

        services.AddSingleton<ErcotRunState>(sp => new ErcotRunState(
            sp.GetRequiredService<IOptions<ErcotSettings>>().Value, sp.GetRequiredService<ErcotTokenProvider>(), TimeProvider.System));

        static ErcotHttpDeps Deps(IServiceProvider sp, string category) =>
            sp.GetRequiredService<ErcotRunState>().Deps(sp.GetRequiredService<ILoggerFactory>().CreateLogger(category));

        // 🔒 Token client: the B2C URL carries the credentials in its query string. No logging handler, no
        // redirect. Its per-attempt timeout and retries live in ErcotTokenProvider.
        services.AddHttpClient(ErcotHttp.TokenClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();

        // ⚠ Timeout INFINITE on every client: HttpClient.Timeout would bound the WHOLE retried operation; the
        // per-attempt budget lives in the policy (the EIA lesson). 🔒 RemoveAllLoggers on all of them: the
        // bearer token and the subscription key ride on api requests, and nothing may log a header.
        var api = services.AddHttpClient(ErcotHttp.ApiClientName, (sp, c) =>
            {
                c.Timeout = Timeout.InfiniteTimeSpan;
                c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", sp.GetRequiredService<IOptions<ErcotSettings>>().Value.UserAgent);
                c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            })
            .RemoveAllLoggers();
        foreach (var handler in ErcotHttp.ApiHandlers)
            api.AddHttpMessageHandler(sp => handler(Deps(sp, "ERCOT.Http.Api")));

        var mis = services.AddHttpClient(ErcotHttp.MisClientName, (sp, c) =>
            {
                c.Timeout = Timeout.InfiniteTimeSpan;
                c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", sp.GetRequiredService<IOptions<ErcotSettings>>().Value.UserAgent);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            })
            .RemoveAllLoggers();
        foreach (var handler in ErcotHttp.MisHandlers)
            mis.AddHttpMessageHandler(sp => handler(Deps(sp, "ERCOT.Http.Mis")));

        var dashboard = services.AddHttpClient(ErcotHttp.DashboardClientName, (sp, c) =>
            {
                c.Timeout = Timeout.InfiniteTimeSpan;
                c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", sp.GetRequiredService<IOptions<ErcotSettings>>().Value.UserAgent);
                c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            })
            .RemoveAllLoggers();
        foreach (var handler in ErcotHttp.DashboardHandlers)
            dashboard.AddHttpMessageHandler(sp => handler(Deps(sp, "ERCOT.Http.Dashboard")));

        services.AddSingleton<IErcotLoadHistory>(sp => new SqlErcotLoadHistory(
            configuration["Platform:LoadLogConnectionString"], sp.GetRequiredService<ILoggerFactory>().CreateLogger("ERCOT.History")));
    }

    public async Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context)
    {
        var loggers = services.GetRequiredService<ILoggerFactory>();
        var logger = loggers.CreateLogger("ERCOT.Module");

        ErcotSettings settings;
        try
        {
            settings = services.GetRequiredService<IOptions<ErcotSettings>>().Value;
        }
        catch (InvalidOperationException ex)
        {
            // The SEE_DB resolver names the setting, never its value.
            logger.LogError("ERCOT configuration could not be resolved: {Message}", ex.Message);
            return LoaderRunResult.Failed(Id, $"ERCOT configuration could not be resolved: {ex.Message}", TimeSpan.Zero);
        }

        var errors = settings.Validate();
        if (errors.Count > 0)
        {
            var message = $"ERCOT configuration is invalid: {string.Join("; ", errors)}";
            logger.LogError("{Message}", message);
            return LoaderRunResult.Failed(Id, message, TimeSpan.Zero);
        }

        WarnAboutConfiguration(settings, logger);

        var state = services.GetRequiredService<ErcotRunState>();
        var httpFactory = services.GetRequiredService<IHttpClientFactory>();
        var writers = services.GetRequiredService<IStagedScopeWriterFactory>();
        var writerOptions = new StagedScopeWriterOptions
        {
            StaleStageHours = Math.Max(1, settings.StaleStageHours),
            ApplyCommandTimeoutSeconds = Math.Max(30, settings.ApplyCommandTimeoutSeconds)
        };

        var api = new ErcotApiClient(httpFactory.CreateClient(ErcotHttp.ApiClientName), settings, state.Circuit, state.Tokens,
            loggers.CreateLogger("ERCOT.Api"));
        var mis = new ErcotMisClient(httpFactory.CreateClient(ErcotHttp.MisClientName), settings, loggers.CreateLogger("ERCOT.Mis"));
        var reader = new ErcotUnitReader(api, mis, httpFactory.CreateClient(ErcotHttp.DashboardClientName),
            ErcotTables.All.ToDictionary(t => t.Name, t => writers.Create(t, settings.ConnectionString, writerOptions), StringComparer.Ordinal),
            settings, new SqlErcotPointHistory(settings.ConnectionString, loggers.CreateLogger("ERCOT.Points")), state.Notes,
            loggers.CreateLogger("ERCOT.Reader"));

        var pipeline = new ErcotPipeline(
            settings, new ErcotWorkUnitProvider(settings), new ErcotUnitRunner(reader), new ErcotEnumerationSource(api, mis, settings),
            services.GetRequiredService<IErcotLoadHistory>(), new SqlErcotAnnualState(settings.ConnectionString, loggers.CreateLogger("ERCOT.Annual")),
            services.GetRequiredService<ILoadLogRepository>(), state.Guard, state.Circuit, state.Time, loggers.CreateLogger("ERCOT.Pipeline"));

        var windows = new ErcotWindows(settings, context);
        var result = await pipeline.ExecuteAsync(context, windows).ConfigureAwait(false);

        if (settings.ValidateAfterRun && !context.CancellationToken.IsCancellationRequested)
            await new ErcotLoadValidator(settings, loggers.CreateLogger("ERCOT.Validation"))
                .ValidateAsync(windows, context.CancellationToken).ConfigureAwait(false);

        logger.LogInformation("ERCOT: {Api} api.ercot.com request(s) ({R429} answered 429)", state.Meter.ApiRequests, state.Meter.Api429);
        return result;
    }

    /// <summary>Startup checks that warn rather than fail (§12 "risks if the configuration is tightened").</summary>
    internal static void WarnAboutConfiguration(ErcotSettings s, ILogger logger)
    {
        var worst = ErcotHttp.WorstCaseUnitSeconds(s);
        if (s.WorkUnitTimeoutSeconds > 0 && worst >= s.WorkUnitTimeoutSeconds)
            logger.LogWarning(
                "ERCOT timeout budgets are inconsistent: one request can take {Request:N0}s across {Attempts} attempt(s) plus a {Apply}s apply " +
                "({Worst:N0}s), but WorkUnitTimeoutSeconds is {Unit}s", ErcotHttp.WorstCaseRequestSeconds(s), s.RetryCount + 1,
                s.ApplyCommandTimeoutSeconds, worst, s.WorkUnitTimeoutSeconds);
        if (s.HttpTimeoutSeconds <= 240)
            logger.LogWarning("ERCOT HttpTimeoutSeconds={Timeout} is at or below the gateway's 240 s cut: its 499/504 hides behind a client timeout",
                s.HttpTimeoutSeconds);
        if (s.RequestsPerMinute > 28)
            logger.LogWarning("ERCOT RequestsPerMinute={Rpm} is above ~28: 429 storms and run stops are likely", s.RequestsPerMinute);
        if (s.DamDeadlineHourCentral < 17)
            logger.LogWarning("ERCOT DamDeadlineHourCentral={Hour} fails days ERCOT posts late (16:11 seen)", s.DamDeadlineHourCentral);
        if (s.MaxDeleteFraction > 0)
            logger.LogWarning("ERCOT MaxDeleteFraction={Fraction}: the shrink guard lets tombstones through; restore 0 after the confirmed withdrawal",
                s.MaxDeleteFraction);
        foreach (var r in ErcotReports.All.Where(r => r.DefaultFillMax > 0 && s.IsEnabled(r) && s.EffectiveFillMax(r) == 0))
            logger.LogWarning("ERCOT FillMaxUnitsPerRun[{Report}]=0 stops its fill (E3)", r.Name);
    }
}
