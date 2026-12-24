using System.Diagnostics;
using System.Net;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Hosting;
using DataLoader.Core.Notifications;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.Misc.Vaisala;

/// <summary>
/// Everything the two Vaisala loaders share (docs/design/Vaisala.md): settings + SEE_DB, a named
/// <c>HttpClient</c>, a run guard and a rate limiter PER LOADER (keyed by loader id, so the two never
/// share a lock, a budget or a credential failure), one pipeline per run.
///
/// <para><b>Shipped live in config:</b> both loaders are in <c>Platform:EnabledLoaders</c>, with a watchdog
/// entry (<c>MaxGapHours</c> 3) and a run deadline (50 min) each (design §0, §12). They start only once their
/// dispatcher schedule is enabled.</para>
/// </summary>
public abstract class VaisalaModuleBase<TSettings> : ILoaderModule
    where TSettings : VaisalaSettingsBase
{
    protected abstract VaisalaApiDescriptor Descriptor { get; }

    public string LoaderId => Descriptor.LoaderId;

    /// <summary>The named <c>HttpClient</c> (one per loader).</summary>
    public string HttpClientName => Descriptor.LoaderId;

    public abstract string DisplayName { get; }

    /// <summary>The production sink; tests replace the keyed <see cref="ISink{TRow}"/> registration.</summary>
    protected abstract ISink<VaisalaForecastRow> CreateSqlSink(IServiceProvider services, TSettings settings);

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        var id = LoaderId;

        // 1. Settings; SEE_DB resolves from core.Param(<id>, <name>).
        services.AddLoaderSettings<TSettings>(configuration, id);

        // 2. Per-loader limiter and run guard.
        services.AddLoaderKeyedSingleton<VaisalaRateLimiter>(id, (sp, _) =>
            new VaisalaRateLimiter(Settings(sp).RequestsPerMinute, TimeProvider.System));
        services.AddLoaderKeyedSingleton<VaisalaRunGuard>(id, (sp, _) =>
            new VaisalaRunGuard(id, sp.GetRequiredService<ILoggerFactory>().CreateLogger($"{id}.RunGuard")));

        // 3. Data client. Handler order, outer → inner:
        //      retry → limiter → per-attempt timeout → body buffering → primary (no redirects)
        //    NO default credential header: VaisalaApiClient attaches it per request.
        services.AddHttpClient(HttpClientName, client =>
        {
            // ⚠ LOAD-BEARING: the request budget lives in the per-attempt policy, not here (a policy
            // added via AddPolicyHandler runs INSIDE HttpClient.Timeout — the EIA/IHSPointLogic defect).
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.Add("Accept", "application/json");
        })
        // 🔒 Redirects are never followed: HttpClient would forward the credential header to the target.
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        })
        // 🔒 The factory's default handlers log headers at Trace; the credential is a header.
        .RemoveAllLoggers()
        .AddPolicyHandler((sp, _) =>
        {
            var s = Settings(sp);
            return VaisalaHttpPolicy.BuildRetry(id, s.RetryCount, s.RetryDelayMs, s.HttpTimeoutSeconds,
                sp.GetRequiredService<ILoggerFactory>().CreateLogger($"{id}.Http"));
        })
        .AddHttpMessageHandler(sp => new VaisalaRateLimitingHandler(sp.GetRequiredKeyedService<VaisalaRateLimiter>(id)))
        .AddPolicyHandler((sp, _) => VaisalaHttpPolicy.BuildPerAttemptTimeout(Settings(sp).HttpTimeoutSeconds))
        .AddHttpMessageHandler(() => new VaisalaBufferingHandler());

        // 4. The SQL sink (keyed so the two loaders' sinks never collide, and a test can swap it).
        services.AddLoaderKeyedSingleton<ISink<VaisalaForecastRow>>(id, (sp, _) => CreateSqlSink(sp, Settings(sp)));
    }

    protected static TSettings Settings(IServiceProvider sp) => sp.GetRequiredService<IOptions<TSettings>>().Value;

    /// <summary>Builds this run's pipeline over the loader's client, guard and keyed sink. Internal for tests.</summary>
    internal VaisalaPipeline BuildPipeline(IServiceProvider sp, TSettings settings)
    {
        var id = LoaderId;
        var lf = sp.GetRequiredService<ILoggerFactory>();
        var guard = sp.GetRequiredKeyedService<VaisalaRunGuard>(id);
        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
        var api = new VaisalaApiClient(Descriptor, http, settings, guard, lf.CreateLogger($"{id}.Http"));
        var discovery = new VaisalaDiscovery(api, Descriptor, settings, lf.CreateLogger($"{id}.Discovery"));
        var provider = new VaisalaWorkUnitProvider(Descriptor, settings, discovery, lf.CreateLogger($"{id}.Provider"));
        var reader = new VaisalaForecastReader(api, Descriptor, lf.CreateLogger($"{id}.Source"));
        var sink = new VaisalaRunBatchingSink(sp.GetRequiredKeyedService<ISink<VaisalaForecastRow>>(id));
        return new VaisalaPipeline(id, provider, reader, sink, sp.GetRequiredService<ILoadLogRepository>(), settings,
            lf.CreateLogger($"{id}.Pipeline"));
    }

    public async Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context)
    {
        var id = LoaderId;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger($"{id}.Module");
        var sw = Stopwatch.StartNew();

        // Materialising the options runs the SEE_DB resolver, which THROWS when core.Param has no row.
        // Fail the run with that (credential-free) message rather than an unhandled throw.
        TSettings settings;
        try
        {
            settings = Settings(services);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = $"{id} settings could not be resolved: " + ErrorTextRedactor.Clean(ex.Message, 300);
            logger.LogError("{Message}", message);
            return LoaderRunResult.Failed(id, message, sw.Elapsed);
        }

        // Startup validation (design §9), before any request.
        var invalid = settings.Validate(VaisalaTime.TodayCentral(context.StartedAtUtc));
        if (invalid.Count > 0)
        {
            foreach (var m in invalid) logger.LogError("{Loader} configuration invalid: {Message}", id, m);
            return LoaderRunResult.Failed(id, $"{id} configuration invalid: " + string.Join(" ", invalid), sw.Elapsed);
        }

        // The pipeline runs under a token linked to the run guard. Once a 401/403 trips it, units still
        // waiting for a slot are never begun (no core.LoadLog row each) and the run ends with ONE
        // aggregate failure. Only the unit that tripped (and any already in flight) records a row.
        var guard = services.GetRequiredKeyedService<VaisalaRunGuard>(id);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, guard.Token);
        var pipeline = BuildPipeline(services, settings);

        LoaderRunResult? result = null;
        try
        {
            result = await pipeline.ExecuteAsync(context.WithCancellationToken(linked.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (guard.IsTripped && !context.CancellationToken.IsCancellationRequested)
        {
            // The guard stopped the pipeline mid-run; its unit counts are lost with it, which is acceptable
            // because the whole run is reported failed and is re-attempted next time.
        }

        if (guard.Reason is { } reason)
        {
            var message = $"{id} run guard tripped: {reason}";
            logger.LogError("{Loader} run stopped by the run guard: {Message}", id, message);
            var parts = new List<LoaderRunResult>();
            if (result is not null) parts.Add(result);
            parts.Add(LoaderRunResult.Failed(id, message, TimeSpan.Zero));
            return LoaderRunResult.Aggregate(id, parts, sw.Elapsed, message);
        }

        return result!;
    }
}

/// <summary>
/// <c>Vaisala3Tier</c>: 3TIER Blend power forecasts from <c>energy.vaisala.com</c> into
/// <c>Misc.vaisala.Forecast_3TIER_Blend</c> (docs/design/Vaisala.md).
/// </summary>
public sealed class Vaisala3TierModule : VaisalaModuleBase<Vaisala3TierSettings>
{
    public const string Id = VaisalaApis.ThreeTierId;

    protected override VaisalaApiDescriptor Descriptor => VaisalaApis.ThreeTier;

    public override string DisplayName => "Vaisala 3TIER Blend power forecasts (energy.vaisala.com, every run kept)";

    protected override ISink<VaisalaForecastRow> CreateSqlSink(IServiceProvider services, Vaisala3TierSettings settings) =>
        new Vaisala3TierBlendSqlSink(settings, services.GetRequiredService<ILogger<Vaisala3TierBlendSqlSink>>());
}

/// <summary>
/// <c>VaisalaXweather</c>: XWEATHER power forecasts from Xweather WeatherDesk into
/// <c>Misc.vaisala.Forecast_xweather</c> (docs/design/Vaisala.md).
/// </summary>
public sealed class VaisalaXweatherModule : VaisalaModuleBase<VaisalaXweatherSettings>
{
    public const string Id = VaisalaApis.XweatherId;

    protected override VaisalaApiDescriptor Descriptor => VaisalaApis.Xweather;

    public override string DisplayName => "Vaisala Xweather WeatherDesk XWEATHER power forecasts (every run kept)";

    protected override ISink<VaisalaForecastRow> CreateSqlSink(IServiceProvider services, VaisalaXweatherSettings settings) =>
        new VaisalaXweatherSqlSink(settings, services.GetRequiredService<ILogger<VaisalaXweatherSqlSink>>());
}
