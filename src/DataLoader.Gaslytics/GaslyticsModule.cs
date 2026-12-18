using DataLoader.Core.Abstractions;
using DataLoader.Core.Hosting;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.Gaslytics;

/// <summary>
/// Plugin entry point for the Gaslytics loader: S&amp;P Global's North American gas analytics
/// (<c>api.ci.spglobal.com/analytics/gas/na-gas/v1</c>), three endpoints into database
/// <c>Gaslytics</c>, schema <c>arm</c>. Replaces legacy <c>API_Loader</c> rows 63, 64 and 65 and
/// feeds Mako through <c>Mako.DLP.merge_gaslytics</c> (a <c>core.AdditionalProcesses</c> step, not C#).
/// See docs/design/Gaslytics.md and docs/apis/Gaslytics.md.
///
/// <para>Vendor behaviours that are silent if you get them wrong:</para>
/// <list type="number">
///   <item><b>A malformed filter answers HTTP 200 with the WHOLE dataset</b> (203.8M rows), and two
///     endpoints accept no filter at all. Every unit therefore carries one scope object (P2) that
///     bounds page 1's <c>count</c> and asserts every row (<see cref="GaslyticsScope"/>).</item>
///   <item><b>Rows disappear upstream</b>, so a scope is MIRRORED, not merged: staged page by page,
///     applied once, missing keys tombstoned behind a shrink guard (P1, <c>StagedScopeWriter</c>).</item>
///   <item><b><c>lastModifiedDate</c> moves without any value changing</b> (1.8M rows a day), so
///     writes are driven by a content comparison, never by the stamp.</item>
///   <item><b>The forecast serves only the CURRENT vintage</b>; one not captured on its day is lost.
///     It runs first and every run.</item>
///   <item><b>Market balances restate ALL history several times a day</b>; there is no settled zone.</item>
///   <item><b>The remaining-day rate-limit header is not monotonic</b> and the 20,000/day quota is
///     shared with the legacy loader, so every send reserves a request in our own ledger (P3).</item>
/// </list>
///
/// <para>The endpoints run in sequence, forecast → pipeline-flows → market-balances (§4.5). One
/// endpoint's failure does not stop the others; a run stop (§3) does.</para>
/// </summary>
public sealed class GaslyticsModule : ILoaderModule
{
    public const string Id = "Gaslytics";
    public const string HttpClientName = "Gaslytics";

    public string LoaderId => Id;
    public string DisplayName => "Gaslytics - S&P Global pipeline flows, market balances, modeled demand forecast";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        // Fail at startup if a descriptor is internally inconsistent (would otherwise surface as a
        // failing apply or silently shifted TVP columns).
        GaslyticsDescriptors.Validate();

        // AddLoaderSettings (not a bare Configure<>) wires the SEE_DB resolver for BasicCredential.
        services.AddLoaderSettings<GaslyticsSettings>(configuration, Id);

        services.AddSingleton(sp =>
            new GaslyticsRateLimiter(sp.GetRequiredService<IOptions<GaslyticsSettings>>().Value.MaxRequestsPerSecond));
        services.AddSingleton<GaslyticsRunGuard>();
        services.AddSingleton<GaslyticsRequestMeter>();
        services.AddSingleton<IGaslyticsRequestLedger>(sp =>
        {
            var s = sp.GetRequiredService<IOptions<GaslyticsSettings>>().Value;
            return new SqlGaslyticsRequestLedger(s.ConnectionString, s.DailyRequestBudget, TimeProvider.System);
        });

        services.AddHttpClient(HttpClientName, client =>
        {
            // ⚠ INFINITE on purpose: HttpClient.Timeout would bound the WHOLE retried operation.
            // The real budget is per attempt, inside GaslyticsHttp.Build (the EIA lesson).
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.Add("Accept", "application/json");
        })
        // 🔒 Never follow a redirect: the Basic header must never be re-sent to another URL. A 3xx
        // fails the unit instead (§3). A page is ~13 MB of JSON, so compressed transfer is accepted
        // (decompressed transparently while GaslyticsBufferingHandler reads the body).
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        })
        // 🔒 The factory's own handlers log requests; nothing it could log may carry the credential.
        .RemoveAllLoggers()
        // Outer to inner (§6.1): retry (429-aware) with a per-attempt timeout → BODY BUFFERING (so the
        // per-attempt timeout covers the whole ~13 MB download, not just the headers, and a stream
        // dropped mid-body is retried) → pace limiter → budget (every send, each retry included,
        // reserves a request; fails closed) → Basic auth.
        .AddPolicyHandler((sp, _) =>
        {
            var s = sp.GetRequiredService<IOptions<GaslyticsSettings>>().Value;
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Gaslytics.Http");
            var options = sp.GetRequiredService<IOptions<GaslyticsSettings>>();
            return GaslyticsHttp.Build(s.RetryCount, s.RetryDelayMs, s.HttpTimeoutSeconds, log,
                () => options.Value.BasicCredential);
        })
        .AddHttpMessageHandler(() => new GaslyticsBufferingHandler())
        .AddHttpMessageHandler(sp => new GaslyticsRateLimitingHandler(sp.GetRequiredService<GaslyticsRateLimiter>()))
        .AddHttpMessageHandler(sp => new GaslyticsBudgetHandler(
            sp.GetRequiredService<IGaslyticsRequestLedger>(),
            sp.GetRequiredService<GaslyticsRequestMeter>(),
            sp.GetRequiredService<GaslyticsRunGuard>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Gaslytics.Budget")))
        .AddHttpMessageHandler(sp => new GaslyticsBasicAuthHandler(sp.GetRequiredService<IOptions<GaslyticsSettings>>()));

        // The shared staged-scope writer factory (Core). TryAdd: every staged-scope module registers
        // the same one, and a test can substitute it.
        services.TryAddSingleton<IStagedScopeWriterFactory, StagedScopeWriterFactory>();

        services.AddSingleton(sp => new GaslyticsLoadHistory(
            configuration["Platform:LoadLogConnectionString"],
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Gaslytics.History")));

        services.AddSingleton<IReadOnlyList<IGaslyticsPipeline>>(BuildPipelines);
    }

    private static IReadOnlyList<IGaslyticsPipeline> BuildPipelines(IServiceProvider sp)
    {
        var settings = sp.GetRequiredService<IOptions<GaslyticsSettings>>().Value;
        var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
        var loadLog = sp.GetRequiredService<ILoadLogRepository>();
        var httpFactory = sp.GetRequiredService<IHttpClientFactory>();
        var meter = sp.GetRequiredService<GaslyticsRequestMeter>();
        var guard = sp.GetRequiredService<GaslyticsRunGuard>();
        var history = sp.GetRequiredService<GaslyticsLoadHistory>();
        var writers = sp.GetRequiredService<IStagedScopeWriterFactory>();

        var writerOptions = new StagedScopeWriterOptions
        {
            StaleStageHours = Math.Max(1, settings.StaleStageHours),
            ApplyCommandTimeoutSeconds = Math.Max(30, settings.ApplyCommandTimeoutSeconds)
        };
        var provider = new GaslyticsWorkUnitProvider(settings);
        var api = new GaslyticsApiClient(
            httpFactory.CreateClient(HttpClientName), settings, loggerFactory.CreateLogger("Gaslytics.Api"));

        var pipelines = new List<IGaslyticsPipeline>(GaslyticsDescriptors.All.Count);
        foreach (var endpoint in GaslyticsDescriptors.All)
        {
            var writer = writers.Create(endpoint.StagedTable, settings.ConnectionString, writerOptions);

            var reader = new GaslyticsSourceReader(
                endpoint, api, writer, settings, loggerFactory.CreateLogger($"Gaslytics.{endpoint.Name}.Reader"));

            var isFlows = endpoint.Kind == GaslyticsEndpointKind.PipelineFlows;
            pipelines.Add(new GaslyticsPipeline(
                endpoint, provider, reader,
                isFlows ? new GaslyticsProbe(api, loggerFactory.CreateLogger($"Gaslytics.{endpoint.Name}.Probe")) : null,
                isFlows ? history : null,
                meter, guard, loadLog, settings,
                loggerFactory.CreateLogger($"Gaslytics.{endpoint.Name}.Pipeline")));
        }

        return pipelines;
    }

    public async Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Gaslytics.Module");
        var settings = services.GetRequiredService<IOptions<GaslyticsSettings>>().Value;

        // A configuration that cannot work fails the run before any request (never names a secret).
        var errors = settings.Validate();
        if (errors.Count > 0)
        {
            var message = $"Gaslytics configuration is invalid: {string.Join("; ", errors)}";
            logger.LogError("{Message}", message);
            return LoaderRunResult.Failed(Id, message, TimeSpan.Zero);
        }

        WarnAboutConfiguration(settings, logger);

        var pipelines = services.GetRequiredService<IReadOnlyList<IGaslyticsPipeline>>();
        var guard = services.GetRequiredService<GaslyticsRunGuard>();
        var meter = services.GetRequiredService<GaslyticsRequestMeter>();

        // GaslyticsDescriptors.All is in run order; keep it.
        var enabled = pipelines.Where(p => settings.IsEnabled(p.Endpoint)).ToList();

        // The base URL is logged; the credential never is, in any form.
        logger.LogInformation(
            "Gaslytics: running {Endpoints} against {BaseUrl}; pageSize {PageSize}, concurrency {Concurrency}, " +
            "{Rps}/s, soft cap {SoftCap} request(s)/run, ledger cap {Budget}/day (fill stops at {FillStop})",
            string.Join(" -> ", enabled.Select(p => p.Endpoint.Name)), settings.BaseUrl, settings.EffectivePageSize,
            settings.MaxConcurrentWorkUnits, settings.MaxRequestsPerSecond, settings.RunRequestSoftCap,
            settings.DailyRequestBudget, settings.BackfillStopAtRequests);

        var results = new List<LoaderRunResult>();
        var failures = new List<string>();
        var notAttempted = new List<string>();

        foreach (var pipeline in enabled)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            if (guard.IsTripped)
            {
                notAttempted.Add(pipeline.Endpoint.Name);
                continue;
            }

            LoaderRunResult result;
            try
            {
                result = await pipeline.ExecuteAsync(context).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var message = GaslyticsHttp.Redact(ex.Message, settings.BasicCredential);
                logger.LogError("Gaslytics: endpoint {Endpoint} threw out of its pipeline: {Message}",
                    pipeline.Endpoint.Name, message);
                failures.Add(pipeline.Endpoint.Name);
                results.Add(LoaderRunResult.Failed(Id, $"{pipeline.Endpoint.Name}: {message}", TimeSpan.Zero));
                continue;
            }

            if (!result.Success) failures.Add(pipeline.Endpoint.Name);
            results.Add(result);
        }

        if (settings.ValidateAfterRun && !context.CancellationToken.IsCancellationRequested)
        {
            var validator = new GaslyticsLoadValidator(
                settings, services.GetRequiredService<ILoggerFactory>().CreateLogger("Gaslytics.Validation"));
            await validator.ValidateAsync(new GaslyticsWindows(settings, context), context.CancellationToken)
                           .ConfigureAwait(false);
        }

        var duration = results.Aggregate(TimeSpan.Zero, (acc, r) => acc + r.Duration);
        var errorParts = new List<string>();
        if (failures.Count > 0) errorParts.Add($"Failed endpoint(s): {string.Join(", ", failures)}");
        if (guard.IsTripped)
        {
            errorParts.Add($"Run STOPPED: {guard.Reason}");
            if (notAttempted.Count > 0)
                errorParts.Add($"Not attempted: {string.Join(", ", notAttempted)}");
        }

        var aggregate = LoaderRunResult.Aggregate(
            Id, results, duration, errorParts.Count > 0 ? string.Join(" | ", errorParts) : null);

        // A run stop fails the run even when no unit was mid-flight to record it.
        if (guard.IsTripped && aggregate.Success)
            aggregate = LoaderRunResult.Aggregate(
                Id, results.Append(LoaderRunResult.Failed(Id, $"Run STOPPED: {guard.Reason}", TimeSpan.Zero)),
                duration, aggregate.ErrorMessage);

        logger.LogInformation(
            "Gaslytics run complete: {Succeeded} succeeded, {Skipped} skipped, {Failed} failed, {Records} row(s) " +
            "changed, {Requests} request(s) sent (ledger {Ledger} today)",
            aggregate.WorkUnitsSucceeded, aggregate.WorkUnitsSkipped, aggregate.WorkUnitsFailed,
            aggregate.RecordsProcessed, meter.RequestsThisRun, meter.LedgerUsed);

        return aggregate;
    }

    /// <summary>Startup checks that warn rather than fail: configurations that "work" but do less, or more, than expected.</summary>
    internal static void WarnAboutConfiguration(GaslyticsSettings settings, ILogger logger)
    {
        if (settings.PageSize != settings.EffectivePageSize)
            logger.LogWarning(
                "Gaslytics PageSize={PageSize} is outside [1, {Max}] (the vendor answers 422 above it); using {Effective}",
                settings.PageSize, GaslyticsSettings.VendorMaxPageSize, settings.EffectivePageSize);

        var worstCase = GaslyticsHttp.WorstCaseSeconds(settings);
        if (settings.WorkUnitTimeoutSeconds > 0 && worstCase >= settings.WorkUnitTimeoutSeconds)
            logger.LogWarning(
                "Gaslytics timeout budgets are inconsistent: one request can take {Worst:N0}s across {Attempts} attempt(s), " +
                "but WorkUnitTimeoutSeconds is {Unit}s, so a unit can be cancelled mid-retry",
                worstCase, settings.RetryCount + 1, settings.WorkUnitTimeoutSeconds);

        if (settings.WorkUnitTimeoutSeconds > 0 && settings.ApplyCommandTimeoutSeconds >= settings.WorkUnitTimeoutSeconds)
            logger.LogWarning(
                "Gaslytics ApplyCommandTimeoutSeconds={Apply} is not below WorkUnitTimeoutSeconds={Unit}; the unit budget " +
                "becomes the apply's real ceiling", settings.ApplyCommandTimeoutSeconds, settings.WorkUnitTimeoutSeconds);

        if (settings.MaxRequestsPerSecond is <= 0 or > 10)
            logger.LogWarning(
                "Gaslytics MaxRequestsPerSecond={Rps}: the vendor allows 10/s per credential (shared with the legacy " +
                "loader); 0 means unpaced", settings.MaxRequestsPerSecond);

        if (settings.SettledAfterDays > settings.DaysBack)
            logger.LogWarning(
                "Gaslytics SettledAfterDays={Settled} exceeds DaysBack={DaysBack}; the flows floors (28/21) still apply",
                settings.SettledAfterDays, settings.DaysBack);

        if (settings.AuditCycleDays <= 0)
            logger.LogWarning("Gaslytics AuditCycleDays={Days}: the audit is OFF, so settled-zone deletes go unseen",
                settings.AuditCycleDays);

        if (!settings.FillSettledZone)
            logger.LogWarning("Gaslytics FillSettledZone=false: missing settled days and cold aggregates are not filled");

        if (settings.BackfillStopAtRequests > settings.DailyRequestBudget)
            logger.LogWarning(
                "Gaslytics BackfillStopAtRequests={Stop} is above DailyRequestBudget={Budget}; the hard cap stops the " +
                "fill first, and can then starve the next runs' Recent tier", settings.BackfillStopAtRequests,
                settings.DailyRequestBudget);

        if (settings.DailyRequestBudget is > 0 and < 3000)
            logger.LogWarning(
                "Gaslytics DailyRequestBudget={Budget} is below ~3,000; the Recent tier alone needs ~1,100 a day",
                settings.DailyRequestBudget);

        if (settings.MaxDeleteFraction > 0.05m)
            logger.LogWarning(
                "Gaslytics MaxDeleteFraction={Fraction} is above 5%; restore 0.01 after the shrink-guard investigation " +
                "that raised it", settings.MaxDeleteFraction);

        if (!settings.BasicCredential.Contains(':'))
            logger.LogWarning("Gaslytics BasicCredential has no ':'; it is expected to be the raw user:password");
    }
}
