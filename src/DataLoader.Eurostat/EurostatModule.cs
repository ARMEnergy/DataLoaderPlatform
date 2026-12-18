using DataLoader.Core.Abstractions;
using DataLoader.Core.Hosting;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.Eurostat;

/// <summary>
/// Plugin entry point for the Eurostat loader: five monthly energy datasets from Eurostat's public
/// dissemination API (JSON-stat 2.0) into database <c>Eurostat</c>, schema <c>arm</c>. Replaces
/// legacy <c>API_Loader</c> rows 37-41 and feeds Mako's <c>ESTAT</c> tables through
/// <c>Mako.DLP.merge_eurostat</c> (a <c>core.AdditionalProcesses</c> step, not C#).
/// See docs/design/Eurostat.md, docs/apis/Eurostat.md and docs/runbooks/eurostat.md.
///
/// <para>Vendor behaviours that are silent if you get them wrong:</para>
/// <list type="number">
///   <item><b>A dataset is downloaded only when its release token moves</b> (UPDATE_DATA +
///     UPDATE_STRUCTURE from the ~6 KB SDMX dataflow, plus <c>ReloadEpoch</c>): the token IS the unit
///     key, so a completed key skips before any download. A data change can surface ONLY under
///     UPDATE_STRUCTURE (chdd 2026-04-20), so both are in the key.</item>
///   <item><b>413 is "come back in a minute"</b>, not an error: the identical URL is resent every 45 s
///     for up to 15 min (the legacy's commonest failure, ~half of ti/te release days).</item>
///   <item><b>An unknown code in a filter answers 200 with <c>value: {}</c></b>. No filter is sent, and
///     a zero-value read still fails: every Eurostat dataset has values.</item>
///   <item><b>Completeness is proven, not inferred</b>: the payload's token must equal the probe's, and
///     its value count must equal OBS_COUNT, before anything is applied.</item>
///   <item><b>Cells disappear and codes are renamed</b>, so a release is MIRRORED (staged, applied once,
///     missing keys tombstoned behind a withdrawal guard), and rows are keyed on codes, not labels.</item>
///   <item><b>An HTML maintenance page arrives with a 2xx</b>: the body is parsed before it is trusted,
///     and a persistent one stops the run.</item>
/// </list>
/// </summary>
public sealed class EurostatModule : ILoaderModule
{
    public const string Id = "Eurostat";

    public string LoaderId => Id;
    public string DisplayName => "Eurostat - monthly gas, electricity and degree-day statistics (JSON-stat)";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        // Fail at startup if a descriptor is internally inconsistent (would otherwise surface as a
        // failing apply or silently shifted TVP columns).
        EurostatDescriptors.Validate();

        // AddLoaderSettings for the standard binding + connection-string defaults. Nothing here is a
        // secret: the API is public, and the database uses integrated security.
        services.AddLoaderSettings<EurostatSettings>(configuration, Id);

        AddClient(services, EurostatHttp.ProbeClientName, s => s.ProbeTimeoutSeconds);
        AddClient(services, EurostatHttp.DataClientName, s => s.HttpTimeoutSeconds);

        // The shared staged-scope writer factory (Core). TryAdd: every staged-scope module registers
        // the same one, and a test can substitute it.
        services.TryAddSingleton<IStagedScopeWriterFactory, StagedScopeWriterFactory>();

        services.AddSingleton<IEurostatDatasetState>(sp => new SqlEurostatDatasetState(
            sp.GetRequiredService<IOptions<EurostatSettings>>().Value.ConnectionString,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Eurostat.State")));

        services.AddSingleton<EurostatPipeline>(BuildPipeline);
    }

    /// <summary>
    /// One named client: INFINITE client timeout (the budget is per attempt, inside the policy: the EIA
    /// lesson), no redirects (a 3xx fails the unit), no request logging, a platform User-Agent, and the
    /// body read INSIDE each attempt with the <c>MaxBodyMegabytes</c> cap. Outer to inner: retry →
    /// per-attempt timeout → body buffering → the socket handler.
    /// </summary>
    private static void AddClient(IServiceCollection services, string name, Func<EurostatSettings, int> attemptTimeout)
    {
        services.AddHttpClient(name, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(EurostatHttp.UserAgent);
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            // JSON-stat is never compressed (API §2.4); accepting it costs nothing if that changes.
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        })
        .RemoveAllLoggers()
        .AddPolicyHandler((sp, _) =>
        {
            var s = sp.GetRequiredService<IOptions<EurostatSettings>>().Value;
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger($"Eurostat.Http.{name}");
            return EurostatHttp.Build(s.RetryCount, s.RetryDelayMs, attemptTimeout(s), log, name);
        })
        .AddHttpMessageHandler(sp =>
            new EurostatBufferingHandler(sp.GetRequiredService<IOptions<EurostatSettings>>().Value.MaxBodyBytes));
    }

    private static EurostatPipeline BuildPipeline(IServiceProvider sp)
    {
        var settings = sp.GetRequiredService<IOptions<EurostatSettings>>().Value;
        var loggers = sp.GetRequiredService<ILoggerFactory>();
        var http = sp.GetRequiredService<IHttpClientFactory>();
        var writers = sp.GetRequiredService<IStagedScopeWriterFactory>();

        var api = new EurostatApiClient(
            http.CreateClient(EurostatHttp.ProbeClientName), http.CreateClient(EurostatHttp.DataClientName),
            settings, loggers.CreateLogger("Eurostat.Api"));

        var readers = new Dictionary<string, EurostatSourceReader>(StringComparer.OrdinalIgnoreCase);
        var datasets = EurostatDescriptors.All.Where(settings.IsEnabled).ToList();
        foreach (var dataset in datasets)
        {
            var writer = writers.Create(dataset.StagedTable, settings.ConnectionString, WriterOptions(settings, dataset));
            readers[dataset.Code] = new EurostatSourceReader(
                dataset, api, writer, settings, loggers.CreateLogger($"Eurostat.{dataset.Code}"));
        }

        return new EurostatPipeline(
            datasets,
            new EurostatReleaseProbe(api, settings, loggers.CreateLogger("Eurostat.Probe")),
            new EurostatWorkUnitProvider(settings),
            readers,
            sp.GetRequiredService<IEurostatDatasetState>(),
            sp.GetRequiredService<ILoadLogRepository>(),
            settings,
            loggers.CreateLogger("Eurostat.Pipeline"));
    }

    /// <summary>
    /// The writer's timeouts. A discard of a 2.66M-row ti/te token can outlast the writer's 60 s default
    /// (sql/Eurostat/003 usage note), so discards get 300 s; a timed-out discard is swept after
    /// <c>StaleStageHours</c> anyway.
    /// </summary>
    internal static StagedScopeWriterOptions WriterOptions(EurostatSettings settings, EurostatDatasetDescriptor dataset) => new()
    {
        StaleStageHours = Math.Max(1, settings.StaleStageHours),
        StageCommandTimeoutSeconds = 300,
        ApplyCommandTimeoutSeconds = Math.Max(30, settings.ApplyCommandTimeoutSeconds),
        DiscardCommandTimeoutSeconds = dataset.IsLarge ? 300 : 120
    };

    public async Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context)
    {
        var loggers = services.GetRequiredService<ILoggerFactory>();
        var logger = loggers.CreateLogger("Eurostat.Module");
        var settings = services.GetRequiredService<IOptions<EurostatSettings>>().Value;

        // A configuration that cannot work fails the run before any request.
        var errors = settings.Validate();
        if (errors.Count > 0)
        {
            var message = $"Eurostat configuration is invalid: {string.Join("; ", errors)}";
            logger.LogError("{Message}", message);
            return LoaderRunResult.Failed(Id, message, TimeSpan.Zero);
        }

        WarnAboutConfiguration(settings, logger);

        var pipeline = services.GetRequiredService<EurostatPipeline>();

        logger.LogInformation(
            "Eurostat: datasets {Datasets} from {BaseUrl}; epoch {Epoch}; audit {Audit}; caps cell {Cell} / structural {Structural}",
            string.Join(" -> ", EurostatDescriptors.All.Where(settings.IsEnabled).Select(d => d.Code)), settings.BaseUrl,
            settings.ReloadEpoch,
            settings.AuditDay is { } day ? $"{day} {settings.AuditHourCentral:00}:xx Central" : "OFF",
            settings.MaxCellWithdrawFraction, settings.MaxStructuralWithdrawFraction);

        var result = await pipeline.ExecuteAsync(context).ConfigureAwait(false);

        if (settings.ValidateAfterRun && !context.CancellationToken.IsCancellationRequested)
        {
            var validator = new EurostatLoadValidator(
                settings, services.GetRequiredService<IEurostatDatasetState>(), loggers.CreateLogger("Eurostat.Validation"));
            await validator.ValidateAsync(pipeline.LastProbes, context.StartedAtUtc, context.CancellationToken)
                           .ConfigureAwait(false);
        }

        logger.LogInformation(
            "Eurostat run complete: {Succeeded} loaded, {Skipped} already loaded, {Failed} failed, {Records:N0} row(s) changed{Stop}",
            result.WorkUnitsSucceeded, result.WorkUnitsSkipped, result.WorkUnitsFailed, result.RecordsProcessed,
            pipeline.StopReason is null ? string.Empty : " - run STOPPED");

        return result;
    }

    /// <summary>Startup checks that warn rather than fail: configurations that "work" but do less, or more, than expected.</summary>
    internal static void WarnAboutConfiguration(EurostatSettings settings, ILogger logger)
    {
        var budget = settings.UnitBudgetSeconds;
        if (settings.WorkUnitTimeoutSeconds > 0 && budget >= settings.WorkUnitTimeoutSeconds)
            logger.LogWarning(
                "Eurostat timeout budgets are inconsistent: one unit can take {Budget:N0}s (async wait {Async}s + {Attempts} " +
                "download attempt(s) of {Http}s + backoff + ~{Stage}s staging + {Apply}s apply), but WorkUnitTimeoutSeconds is " +
                "{Unit}s, so a unit can be cancelled mid-way", budget, settings.AsyncMaxWaitSeconds, settings.RetryCount + 1,
                settings.HttpTimeoutSeconds, EurostatSettings.StageAllowanceSeconds, settings.ApplyCommandTimeoutSeconds,
                settings.WorkUnitTimeoutSeconds);

        if (settings.MaxConcurrentWorkUnits != 1)
            logger.LogWarning(
                "Eurostat MaxConcurrentWorkUnits={Concurrency} is ignored: Eurostat asks for one extraction at a time (fair " +
                "use), so units always run serially", settings.MaxConcurrentWorkUnits);

        if (settings.HttpTimeoutSeconds < 60)
            logger.LogWarning(
                "Eurostat HttpTimeoutSeconds={Timeout} is below ~60 s; the 42 MB ti/te body took 31.8 s on a good day (D7)",
                settings.HttpTimeoutSeconds);

        if (settings.AuditDay is null)
            logger.LogWarning("Eurostat AuditDayOfWeek is off: a change Eurostat makes without moving either token goes unseen");

        if (settings.MaxCellWithdrawFraction > 0.01m || settings.MaxStructuralWithdrawFraction > 0.10m)
            logger.LogWarning(
                "Eurostat withdrawal caps are raised (cell {Cell}, structural {Structural}; defaults 0.01 / 0.10). Restore them " +
                "after the release that needed it (docs/runbooks/eurostat.md)",
                settings.MaxCellWithdrawFraction, settings.MaxStructuralWithdrawFraction);

        if (settings.MaxStructuralWithdrawFraction < 0.04m)
            logger.LogWarning(
                "Eurostat MaxStructuralWithdrawFraction={Cap} is below ~0.04: a CF_NR-type code change (3.7%) or chdd's annual " +
                "slide (~2.2%) would trip the guard", settings.MaxStructuralWithdrawFraction);

        if (settings.AllowOlderReleaseFor is { Count: > 0 })
            logger.LogWarning(
                "Eurostat AllowOlderReleaseFor=[{Codes}] lets an OLDER release overwrite the loaded one; remove it after the " +
                "release that needed it", string.Join(", ", settings.AllowOlderReleaseFor));
    }
}
