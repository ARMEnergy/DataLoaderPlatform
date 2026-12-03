using DataLoader.Core.Abstractions;
using DataLoader.Core.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.Hyperion;

/// <summary>
/// Plugin entry point for the Hyperion loader (SynMax Hyperion API v3, 10 endpoints, DB
/// <c>Hyperion</c>, schema <c>arm</c>). Absorbs the legacy <c>etl-tools\Hyperion_API</c> console
/// app; see docs/design/Hyperion.md.
///
/// <para>Vendor behaviours that are silent if you get them wrong (§2):</para>
/// <list type="number">
///   <item><b>Data is published days to months late</b> - asking for yesterday once (the legacy
///   loader) loses almost everything; every endpoint re-reads a correction window.</item>
///   <item><b><c>pagination.total_count</c> is only true on the first page.</b></item>
///   <item><b>A malformed request answers HTTP 200</b> with <c>"pagination": {}</c>.</item>
///   <item><b>Page size is fixed at 10,000</b>; a requested size is ignored.</item>
///   <item><b>ShortTermForecast serves only the latest vintage</b> for every forecast month.</item>
/// </list>
///
/// <para>
/// One endpoint, one pipeline, one table. The pipelines are INDEPENDENT: a failure in one is
/// recorded and the run carries on, except a refused access key (401), which stops the run.
/// </para>
/// </summary>
public sealed class HyperionModule : ILoaderModule
{
    public const string Id = "Hyperion";
    public const string HttpClientName = "Hyperion";

    public string LoaderId => Id;
    public string DisplayName => "Hyperion - SynMax oil & gas production, rigs, frac crews and forecasts";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        // Fail at startup if the hand-written descriptors and the generated registry disagree.
        HyperionDescriptors.Validate();

        // AddLoaderSettings (not a bare Configure<>) wires the SEE_DB resolver for AccessKey.
        services.AddLoaderSettings<HyperionSettings>(configuration, Id);

        services.AddSingleton(sp => new HyperionRequestThrottle(
            sp.GetRequiredService<IOptions<HyperionSettings>>().Value.RequestDelayMs, TimeProvider.System));
        services.AddSingleton<HyperionRunGuard>();

        services.AddHttpClient(HttpClientName, client =>
        {
            // ⚠ INFINITE on purpose: HttpClient.Timeout would bound the WHOLE retried operation.
            // The real budget is per attempt, inside HyperionHttp.Build.
            client.Timeout = Timeout.InfiniteTimeSpan;
        })
        // 🔒 MUST NOT follow redirects: .NET strips only Authorization on a redirect, so the custom
        // access_key header would be re-sent to whatever host a 3xx names.
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
        // 🔒 The factory's own handlers log request lines; keep the log surface like every other loader.
        .RemoveAllLoggers()
        .AddPolicyHandler((sp, _) =>
        {
            var s = sp.GetRequiredService<IOptions<HyperionSettings>>().Value;
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Hyperion.Http");
            return HyperionHttp.Build(s.RetryCount, s.RetryDelayMs, s.HttpTimeoutSeconds, log, s.AccessKey,
                sp.GetRequiredService<HyperionRequestThrottle>());
        });

        services.AddSingleton<IReadOnlyList<IHyperionPipeline>>(BuildPipelines);
    }

    private static IReadOnlyList<IHyperionPipeline> BuildPipelines(IServiceProvider sp)
    {
        var settings = sp.GetRequiredService<IOptions<HyperionSettings>>().Value;
        var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
        var loadLog = sp.GetRequiredService<ILoadLogRepository>();
        var httpFactory = sp.GetRequiredService<IHttpClientFactory>();
        var throttle = sp.GetRequiredService<HyperionRequestThrottle>();
        var guard = sp.GetRequiredService<HyperionRunGuard>();
        var vintages = new SqlHyperionVintageStore(settings.ConnectionString);

        var pipelines = new List<IHyperionPipeline>(HyperionDescriptors.All.Count);
        foreach (var endpoint in HyperionDescriptors.All)
        {
            var units = new HyperionWorkUnitProvider(
                endpoint, settings, loggerFactory.CreateLogger($"Hyperion.{endpoint.Name}.Units"));

            var reader = new HyperionSourceReader(
                endpoint, httpFactory.CreateClient(HttpClientName), settings, throttle,
                loggerFactory.CreateLogger($"Hyperion.{endpoint.Name}.Reader"),
                endpoint.Mode == HyperionMode.ForecastMonth ? vintages : null, guard);

            var sink = new HyperionTableSink(endpoint.Table, settings.ConnectionString,
                loggerFactory.CreateLogger($"Hyperion.{endpoint.Name}.Sink"));

            pipelines.Add(new HyperionPipeline(
                endpoint, units, reader, sink, loadLog, settings,
                loggerFactory.CreateLogger($"Hyperion.{endpoint.Name}.Pipeline")));
        }

        return pipelines;
    }

    public async Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Hyperion.Module");
        var settings = services.GetRequiredService<IOptions<HyperionSettings>>().Value;
        var pipelines = services.GetRequiredService<IReadOnlyList<IHyperionPipeline>>();
        var guard = services.GetRequiredService<HyperionRunGuard>();

        WarnAboutConfiguration(settings, logger);

        var enabled = pipelines
            .Where(p => HyperionDescriptors.Find(p.EndpointName) is { } e && settings.IsEnabled(e))
            .ToList();

        if (enabled.Count == 0)
        {
            logger.LogWarning("Hyperion: no endpoints enabled - nothing to do");
            return new LoaderRunResult { LoaderId = Id, Success = true, Duration = TimeSpan.Zero };
        }

        // The base URL is logged; the access key never is.
        logger.LogInformation(
            "Hyperion: running {Count} of {Total} endpoint(s) against {BaseUrl}; {Delay}ms between requests, " +
            "batch {Batch}, max {MaxPages} page(s)/unit",
            enabled.Count, pipelines.Count, settings.BaseUrl, settings.RequestDelayMs, settings.BatchSize, settings.MaxPages);

        var results = new List<LoaderRunResult>();
        var failures = new List<string>();
        var notAttempted = new List<string>();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, guard.Token);
        var guarded = context.WithCancellationToken(linked.Token);

        foreach (var pipeline in enabled)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            if (guard.IsTripped)
            {
                notAttempted.Add(pipeline.EndpointName);
                continue;
            }

            LoaderRunResult result;
            try
            {
                result = await pipeline.ExecuteAsync(guarded).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (guard.IsTripped && !context.CancellationToken.IsCancellationRequested)
            {
                failures.Add(pipeline.EndpointName);
                results.Add(LoaderRunResult.Failed(Id, $"{pipeline.EndpointName}: {guard.Reason}", TimeSpan.Zero));
                continue;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var message = HyperionHttp.Redact(ex.Message, settings.AccessKey);
                logger.LogError("Hyperion: endpoint {Endpoint} threw out of its pipeline: {Message}",
                    pipeline.EndpointName, message);
                failures.Add(pipeline.EndpointName);
                results.Add(LoaderRunResult.Failed(Id, $"{pipeline.EndpointName}: {message}", TimeSpan.Zero));
                continue;
            }

            if (!result.Success) failures.Add(pipeline.EndpointName);
            results.Add(result);
        }

        var duration = results.Aggregate(TimeSpan.Zero, (acc, r) => acc + r.Duration);
        var errorParts = new List<string>();
        if (failures.Count > 0) errorParts.Add($"Failed endpoint(s): {string.Join(", ", failures)}");
        if (guard.IsTripped)
        {
            errorParts.Add($"Run STOPPED: {guard.Reason}");
            if (notAttempted.Count > 0)
                errorParts.Add($"Not attempted ({notAttempted.Count}): {string.Join(", ", notAttempted)}");
        }
        var aggregate = LoaderRunResult.Aggregate(Id, results, duration,
            errorParts.Count > 0 ? string.Join(" | ", errorParts) : null);

        logger.LogInformation(
            "Hyperion run complete: {Succeeded} succeeded, {Skipped} skipped, {Failed} failed, {Records} row(s) changed",
            aggregate.WorkUnitsSucceeded, aggregate.WorkUnitsSkipped, aggregate.WorkUnitsFailed, aggregate.RecordsProcessed);

        return aggregate;
    }

    /// <summary>Startup checks that warn rather than throw; never throws itself.</summary>
    internal static void WarnAboutConfiguration(HyperionSettings settings, ILogger logger)
    {
        if (settings.EndpointEnabled is not null)
            foreach (var name in settings.EndpointEnabled.Keys)
                if (HyperionDescriptors.Find(name) is null)
                    logger.LogWarning("Hyperion: EndpointEnabled names unknown endpoint '{Endpoint}' - ignored", name);

        if (settings.BackfillEndpoints is not null)
            foreach (var name in settings.BackfillEndpoints)
                if (HyperionDescriptors.Find(name) is not { } e)
                    logger.LogWarning("Hyperion: BackfillEndpoints names unknown endpoint '{Endpoint}' - ignored", name);
                else if (!e.SupportsBackfill)
                    logger.LogWarning("Hyperion: BackfillEndpoints names {Endpoint}, which has no backfill ({Mode})", name, e.Mode);

        var worstCase = HyperionHttp.WorstCaseSeconds(settings);
        if (settings.WorkUnitTimeoutSeconds > 0 && worstCase >= settings.WorkUnitTimeoutSeconds)
            logger.LogWarning(
                "Hyperion timeout budgets are inconsistent: one page can take {Worst:N0}s across {Attempts} attempt(s), " +
                "but WorkUnitTimeoutSeconds is {Unit}s, so a unit can be cancelled mid-retry",
                worstCase, settings.RetryCount + 1, settings.WorkUnitTimeoutSeconds);

        if (settings.EarliestHourCentral is < 0 or > 23 || settings.IntradayLastHourCentral is < 0 or > 23)
            logger.LogWarning(
                "Hyperion EarliestHourCentral={Earliest} / IntradayLastHourCentral={Last} must be 0-23",
                settings.EarliestHourCentral, settings.IntradayLastHourCentral);

        if (string.IsNullOrWhiteSpace(settings.AccessKey) ||
            settings.AccessKey.Equals("SEE_DB", StringComparison.OrdinalIgnoreCase))
            logger.LogWarning(
                "Hyperion AccessKey is empty or the unresolved SEE_DB sentinel: no " +
                "core.Param(LoaderName='Hyperion', ParamName='AccessKey') row was found. Every request will fail");

        if (string.IsNullOrWhiteSpace(settings.ConnectionString))
            logger.LogWarning("Hyperion ConnectionString is empty - every merge will fail");
    }
}
