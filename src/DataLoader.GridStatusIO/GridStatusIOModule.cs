using DataLoader.Core.Abstractions;
using DataLoader.Core.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.GridStatusIO;

/// <summary>
/// Plugin entry point for the GridStatusIO loader (api.gridstatus.io v1, 44 ISO datasets,
/// DB <c>GridStatusIO</c>, schema <c>arm</c>). Absorbs the legacy <c>etl-tools\GridStatusIO</c>
/// console app; see docs/design/GridStatusIO.md.
///
/// <para>Vendor behaviours that are silent if you get them wrong (§2):</para>
/// <list type="number">
///   <item><b>An invalid API key answers HTTP 400</b>, not 401 — so 400 is fatal and never retried.</item>
///   <item><b>A page silently caps at 100,000 rows</b>; only <c>meta.hasNextPage</c> says more exist.</item>
///   <item><b><c>end_time</c> is exclusive.</b></item>
///   <item><b><c>*_local</c> columns carry an ISO offset</b>; they are stored as the wall clock.</item>
///   <item><b>Dotted field names</b> (NYISO <c>load.capitl</c>) map to <c>_</c> columns.</item>
/// </list>
///
/// <para>
/// One dataset, one pipeline, one table. The pipelines are INDEPENDENT: a failure in one is
/// recorded and the run carries on to the rest.
/// </para>
/// </summary>
public sealed class GridStatusIOModule : ILoaderModule
{
    public const string Id = "GridStatusIO";
    public const string HttpClientName = "GridStatusIO";

    public string LoaderId => Id;
    public string DisplayName => "GridStatusIO - ISO fuel mix, load, LMP and forecasts (api.gridstatus.io)";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        // Fail at startup if the hand-written descriptors and the generated registry disagree.
        GridStatusIODescriptors.Validate();

        // AddLoaderSettings (not a bare Configure<>) wires the SEE_DB resolver for ApiKey.
        services.AddLoaderSettings<GridStatusIOSettings>(configuration, Id);

        // ONE throttle for every request this process makes — pages and Polly retries alike —
        // because every dataset shares one API key and its 1,200/hour limit.
        services.AddSingleton(sp => new GridStatusIORequestThrottle(
            sp.GetRequiredService<IOptions<GridStatusIOSettings>>().Value.RequestDelayMs, TimeProvider.System));

        // One run per process, so one guard: tripped by a 429 / quota 403, it stops the run.
        services.AddSingleton<GridStatusIOQuotaGuard>();

        services.AddHttpClient(HttpClientName, client =>
        {
            // ⚠ INFINITE on purpose: HttpClient.Timeout would bound the WHOLE retried operation.
            // The real budget is per attempt, inside GridStatusIOHttp.Build.
            client.Timeout = Timeout.InfiniteTimeSpan;
        })
        // 🔒 MUST NOT follow redirects. .NET strips only the Authorization header on a redirect,
        // so a custom x-api-key would be re-sent to whatever host a 3xx names. The reader turns a
        // 3xx into a loud, non-retried failure instead (as NGX does for its SSO redirect).
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
        // 🔒 The factory's own handlers log request URIs; the key is a header (set per request
        // by the reader), but the log surface stays identical to every other HTTP loader.
        .RemoveAllLoggers()
        .AddPolicyHandler((sp, _) =>
        {
            var s = sp.GetRequiredService<IOptions<GridStatusIOSettings>>().Value;
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("GridStatusIO.Http");
            return GridStatusIOHttp.Build(s.RetryCount, s.RetryDelayMs, s.HttpTimeoutSeconds, log, s.ApiKey,
                sp.GetRequiredService<GridStatusIORequestThrottle>());
        })
        // Added AFTER the policy handler, so it is INSIDE it: every send, each page and each
        // retry, reserves one request from the daily budget first (fails closed).
        .AddHttpMessageHandler(sp => new GridStatusIOBudgetHandler(
            sp.GetRequiredService<IGridStatusIORequestBudget>(),
            sp.GetRequiredService<GridStatusIOQuotaGuard>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("GridStatusIO.Budget")));

        services.AddSingleton<IGridStatusIORequestBudget>(sp =>
        {
            var s = sp.GetRequiredService<IOptions<GridStatusIOSettings>>().Value;
            return new SqlGridStatusIORequestBudget(s.ConnectionString, s.DailyRequestLimit, TimeProvider.System);
        });

        services.AddSingleton<IReadOnlyList<IGridStatusIOPipeline>>(BuildPipelines);
    }

    private static IReadOnlyList<IGridStatusIOPipeline> BuildPipelines(IServiceProvider sp)
    {
        var settings = sp.GetRequiredService<IOptions<GridStatusIOSettings>>().Value;
        var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
        var loadLog = sp.GetRequiredService<ILoadLogRepository>();
        var httpFactory = sp.GetRequiredService<IHttpClientFactory>();
        var clock = TimeProvider.System;
        var throttle = sp.GetRequiredService<GridStatusIORequestThrottle>();
        var quota = sp.GetRequiredService<GridStatusIOQuotaGuard>();

        var pipelines = new List<IGridStatusIOPipeline>(GridStatusIODescriptors.All.Count);
        foreach (var dataset in GridStatusIODescriptors.All)
        {
            var units = new GridStatusIOWorkUnitProvider(
                dataset, settings, clock, loggerFactory.CreateLogger($"GridStatusIO.{dataset.Name}.Units"));

            var reader = new GridStatusIOSourceReader(
                dataset, httpFactory.CreateClient(HttpClientName), settings, throttle,
                loggerFactory.CreateLogger($"GridStatusIO.{dataset.Name}.Reader"), quota);

            var sink = new GridStatusIOBatchingSink(
                new GridStatusIOTableSink(dataset.Table, settings.ConnectionString,
                    loggerFactory.CreateLogger($"GridStatusIO.{dataset.Name}.Sink")),
                settings.BatchSize);

            pipelines.Add(new GridStatusIOPipeline(
                dataset, units, reader, sink, loadLog, settings,
                loggerFactory.CreateLogger($"GridStatusIO.{dataset.Name}.Pipeline")));
        }

        return pipelines;
    }

    public async Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("GridStatusIO.Module");
        var settings = services.GetRequiredService<IOptions<GridStatusIOSettings>>().Value;
        var pipelines = services.GetRequiredService<IReadOnlyList<IGridStatusIOPipeline>>();
        var quota = services.GetRequiredService<GridStatusIOQuotaGuard>();

        WarnAboutConfiguration(settings, logger);

        var enabled = pipelines
            .Where(p => GridStatusIODescriptors.Find(p.DatasetName) is { } d && settings.IsEnabled(d))
            .ToList();

        if (enabled.Count == 0)
        {
            logger.LogWarning("GridStatusIO: no datasets enabled - nothing to do");
            return new LoaderRunResult { LoaderId = Id, Success = true, Duration = TimeSpan.Zero };
        }

        // The base URL is logged; the api key never is.
        logger.LogInformation(
            "GridStatusIO: running {Count} of {Total} dataset(s) against {BaseUrl}; page_size {PageSize}, " +
            "max {MaxPages} page(s)/unit, {Delay}ms between requests, batch {Batch}",
            enabled.Count, pipelines.Count, settings.BaseUrl, settings.EffectivePageSize,
            settings.MaxPages, settings.RequestDelayMs, settings.BatchSize);

        var results = new List<LoaderRunResult>();
        var failures = new List<string>();
        var notAttempted = new List<string>();

        // Each pipeline runs under the run's token AND the quota guard's, so a 429 / quota 403
        // stops the remaining units before they make a request or open a load-log row.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, quota.Token);
        // WithCancellationToken copies every other field (ScheduledAt, IsOnDemandRequest,
        // RunDeadlineToken), so a deadline cancellation is still reported as the deadline.
        var guarded = context.WithCancellationToken(linked.Token);

        foreach (var pipeline in enabled)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            if (quota.IsTripped)
            {
                notAttempted.Add(pipeline.DatasetName);
                continue;
            }

            LoaderRunResult result;
            try
            {
                result = await pipeline.ExecuteAsync(guarded).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (quota.IsTripped && !context.CancellationToken.IsCancellationRequested)
            {
                // The guard, not the operator, cancelled: this dataset stopped mid-way. Its finished
                // units are recorded in core.LoadLog; the rest resume next run.
                failures.Add(pipeline.DatasetName);
                results.Add(LoaderRunResult.Failed(Id, $"{pipeline.DatasetName}: {quota.Reason}", TimeSpan.Zero));
                continue;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var message = GridStatusIOHttp.Redact(ex.Message, settings.ApiKey);
                logger.LogError("GridStatusIO: dataset {Dataset} threw out of its pipeline: {Message}",
                    pipeline.DatasetName, message);
                failures.Add(pipeline.DatasetName);
                results.Add(LoaderRunResult.Failed(Id, $"{pipeline.DatasetName}: {message}", TimeSpan.Zero));
                continue;
            }

            if (!result.Success) failures.Add(pipeline.DatasetName);
            results.Add(result);
        }

        var duration = results.Aggregate(TimeSpan.Zero, (acc, r) => acc + r.Duration);
        var errorParts = new List<string>();
        if (failures.Count > 0) errorParts.Add($"Failed dataset(s): {string.Join(", ", failures)}");
        if (quota.IsTripped)
        {
            errorParts.Add($"Run STOPPED on the vendor's request limit: {quota.Reason}");
            if (notAttempted.Count > 0)
                errorParts.Add($"Not attempted ({notAttempted.Count}): {string.Join(", ", notAttempted)}");
            logger.LogError(
                "GridStatusIO: run stopped on the vendor's request limit; {Count} dataset(s) not attempted. " +
                "They resume on the next run", notAttempted.Count);
        }
        var errorMessage = errorParts.Count > 0 ? string.Join(" | ", errorParts) : null;
        var aggregate = LoaderRunResult.Aggregate(Id, results, duration, errorMessage);

        logger.LogInformation(
            "GridStatusIO run complete: {Succeeded} succeeded, {Skipped} skipped, {Failed} failed, " +
            "{Records} row(s) changed",
            aggregate.WorkUnitsSucceeded, aggregate.WorkUnitsSkipped, aggregate.WorkUnitsFailed,
            aggregate.RecordsProcessed);

        return aggregate;
    }

    /// <summary>Startup checks that warn rather than throw; never throws itself.</summary>
    internal static void WarnAboutConfiguration(GridStatusIOSettings settings, ILogger logger)
    {
        if (settings.DatasetEnabled is not null)
            foreach (var name in settings.DatasetEnabled.Keys)
                if (GridStatusIODescriptors.Find(name) is null)
                    logger.LogWarning("GridStatusIO: DatasetEnabled names unknown dataset '{Dataset}' - ignored", name);

        if (settings.PageSize > GridStatusIOSettings.MaxVendorPageSize || settings.PageSize < 1)
            logger.LogWarning(
                "GridStatusIO PageSize={PageSize} is outside [1, 100000]; the vendor answers HTTP 400 above " +
                "100000. Using {Effective}", settings.PageSize, settings.EffectivePageSize);

        var minSpacingMs = 3_600_000 / GridStatusIOSettings.VendorRequestsPerHour;
        if (settings.RequestDelayMs < minSpacingMs)
            logger.LogWarning(
                "GridStatusIO RequestDelayMs={Delay} allows up to {PerHour:N0} requests/hour, above the vendor's " +
                "{Limit:N0}/hour per key (shared with the legacy loader). The run will stop on HTTP 429; use " +
                "at least {Min}ms", settings.RequestDelayMs,
                settings.RequestDelayMs <= 0 ? double.PositiveInfinity : 3_600_000d / settings.RequestDelayMs,
                GridStatusIOSettings.VendorRequestsPerHour, minSpacingMs);

        var worstCase = GridStatusIOHttp.WorstCaseSeconds(settings);
        if (settings.WorkUnitTimeoutSeconds > 0 && worstCase >= settings.WorkUnitTimeoutSeconds)
            logger.LogWarning(
                "GridStatusIO timeout budgets are inconsistent: one request can take {Worst:N0}s across " +
                "{Attempts} attempt(s), but WorkUnitTimeoutSeconds is {Unit}s, so a unit can be cancelled " +
                "mid-retry and reported as a unit timeout", worstCase, settings.RetryCount + 1,
                settings.WorkUnitTimeoutSeconds);

        if (settings.DailyRequestLimit <= 0)
            logger.LogWarning(
                "GridStatusIO DailyRequestLimit={Limit}: every request will be refused and nothing will load",
                settings.DailyRequestLimit);

        if (settings.RecentHours < settings.RecentEveryHours)
            logger.LogWarning(
                "GridStatusIO RecentHours={Hours} < RecentEveryHours={Every}: the recent unit skips hours between " +
                "slots; they arrive only with the next day's correction pass", settings.RecentHours, settings.RecentEveryHours);

        if (settings.EarliestHourCentral is < 0 or > 23)
            logger.LogWarning(
                "GridStatusIO EarliestHourCentral={Hour} is outside 0-23; daily and snapshot datasets will " +
                "{Effect}", settings.EarliestHourCentral, settings.EarliestHourCentral > 23 ? "never run" : "always run");

        if (string.IsNullOrWhiteSpace(settings.ApiKey) ||
            settings.ApiKey.Equals("SEE_DB", StringComparison.OrdinalIgnoreCase))
            logger.LogWarning(
                "GridStatusIO ApiKey is empty or the unresolved SEE_DB sentinel: no " +
                "core.Param(LoaderName='GridStatusIO', ParamName='ApiKey') row was found. Every request will fail");

        if (string.IsNullOrWhiteSpace(settings.ConnectionString))
            logger.LogWarning("GridStatusIO ConnectionString is empty - every merge will fail");
    }
}
