using System.Net;
using System.Text;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Configuration;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Polly.Timeout;
using Xunit;

namespace DataLoader.PGE.Tests;

/// <summary>
/// Settings (design §11), budgets, the retry policy and status classification (§4), and the module wired through the
/// real <c>IHttpClientFactory</c> pipeline over a routed transport and fakes.
/// </summary>
public class PgeSettingsAndWiringTests
{
    private static readonly DateTime Wed1312 = new(2026, 12, 16, 13, 12, 0);

    private static IConfiguration Shipped(IDictionary<string, string?>? overrides = null)
    {
        var builder = new ConfigurationBuilder().AddJsonFile(Kit.AppSettings);
        if (overrides is not null) builder.AddInMemoryCollection(overrides);
        return builder.Build();
    }

    private static PgeSettings Bind(IConfiguration config)
    {
        var s = new PgeSettings();
        config.GetSection("Loaders:PGE").Bind(s);
        return s;
    }

    [Fact]
    public void Shipped_settings_are_the_design_table_and_validate()
    {
        var s = Bind(Shipped());

        Assert.Empty(s.Validate());
        Assert.Equal("Server=ARMH-OPSDB01;Database=PGE;Integrated Security=SSPI;TrustServerCertificate=True;", s.ConnectionString);
        Assert.Equal("https://www.pge.com/", s.BaseUrl);
        Assert.Equal(new[] { "storage", "supplydemand" }, s.EnabledEndpoints);
        Assert.Equal((10, 10, 3, 13), (s.DaysBack, s.SettledAfterDays, s.RecentActualDays, s.CorrectionHourCentral));
        Assert.Equal(Enumerable.Range(7, 17), s.RecentActualHoursCentral);
        Assert.Equal((120, DayOfWeek.Sunday), (s.AuditDays, s.AuditDay));
        Assert.Equal((Kit.D("2015-01-01"), 4, true), (s.ActualHistoryStart, s.FillMaxUnitsPerRun, s.FillSettledZone));
        Assert.Equal((3, "Archive"), (s.ForecastDays, s.ForecastSource));
        Assert.Equal("ARM-DataLoaderPlatform", s.UserAgent);
        Assert.Equal((30, 3, 5000), (s.HttpTimeoutSeconds, s.RetryCount, s.RetryDelayMs));
        Assert.Equal((2000, 1), (s.MinRequestIntervalMs, s.MaxConcurrentWorkUnits));
        Assert.Equal(262_144, s.MaxResponseBytes);
        Assert.Equal(300, s.WorkUnitTimeoutSeconds);
        Assert.Equal((0.01m, 24, 120), (s.MaxDeleteFraction, s.StaleStageHours, s.ApplyCommandTimeoutSeconds));
        Assert.Equal((true, 120), (s.ValidateAfterRun, s.ValidationCommandTimeoutSeconds));
    }

    /// <summary>Deployed 2026-12-18 (design §11): enabled, watched at 7 h, run deadline 30 min.</summary>
    [Fact]
    public void PGE_is_switched_on_under_Platform_with_the_design_values()
    {
        var config = Shipped();
        Assert.Contains("PGE", config.GetSection("Platform:EnabledLoaders").Get<string[]>() ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(7, config.GetValue<int>("Platform:Watchdog:Loaders:PGE:MaxGapHours"));
        Assert.Equal(30, config.GetValue<int>("Platform:RunDeadlineMinutes:PGE"));
    }

    [Fact]
    public void The_body_cap_is_about_30_times_the_largest_saved_body()
    {
        var s = Bind(Shipped());
        var largest = Directory.GetFiles(Kit.FixturePath("raw"), "*.txt").Concat(Directory.GetFiles(Kit.FixturePath("verify"), "*.txt")).Max(f => new FileInfo(f).Length);
        Assert.True(s.MaxResponseBytes >= 30L * largest, $"largest {largest}");
    }

    [Fact]
    public void Class_default_lists_are_empty_so_the_binder_cannot_double_them()
    {
        var s = new PgeSettings();
        Assert.Empty(s.EnabledEndpoints);
        Assert.Empty(s.RecentActualHoursCentral);
        Assert.Contains("EnabledEndpoints is empty", s.Validate());
        Assert.Contains("RecentActualHoursCentral is empty", s.Validate());
        Assert.Equal(17, Bind(Shipped()).RecentActualHoursCentral.Count);
    }

    [Theory]
    [InlineData("no endpoints")]
    [InlineData("unknown endpoint")]
    [InlineData("duplicate endpoint")]
    [InlineData("no recent hours")]
    [InlineData("recent hour 24")]
    [InlineData("json source")]
    [InlineData("identity source")]
    [InlineData("forecast days 4")]
    [InlineData("no connection string")]
    [InlineData("http base")]
    [InlineData("no user agent")]
    [InlineData("HttpTimeoutSeconds 0")]
    [InlineData("RetryCount -1")]
    [InlineData("cap 1023")]
    [InlineData("DaysBack -1")]
    [InlineData("SettledAfterDays -1")]
    [InlineData("RecentActualDays 0")]
    [InlineData("CorrectionHourCentral 24")]
    [InlineData("AuditDays -1")]
    [InlineData("FillMaxUnitsPerRun -1")]
    [InlineData("history before 2000")]
    [InlineData("MaxDeleteFraction 1.5")]
    [InlineData("StaleStageHours 0")]
    [InlineData("ApplyCommandTimeoutSeconds 29")]
    public void A_configuration_that_cannot_work_is_refused(string problem)
    {
        Action<PgeSettings> tweak = problem switch
        {
            "no endpoints" => s => s.EnabledEndpoints.Clear(),
            "unknown endpoint" => s => s.EnabledEndpoints.Add("storageactivity"),
            "duplicate endpoint" => s => s.EnabledEndpoints.Add(" STORAGE "),
            "no recent hours" => s => s.RecentActualHoursCentral.Clear(),
            "recent hour 24" => s => s.RecentActualHoursCentral.Add(24),
            "json source" => s => s.ForecastSource = "Json",
            "identity source" => s => s.ForecastSource = "ArchiveWithJsonIdentity",
            "forecast days 4" => s => s.ForecastDays = 4,
            "no connection string" => s => s.ConnectionString = "",
            "http base" => s => s.BaseUrl = "http://www.pge.com/",
            "no user agent" => s => s.UserAgent = " ",
            "HttpTimeoutSeconds 0" => s => s.HttpTimeoutSeconds = 0,
            "RetryCount -1" => s => s.RetryCount = -1,
            "cap 1023" => s => s.MaxResponseBytes = 1023,
            "DaysBack -1" => s => s.DaysBack = -1,
            "SettledAfterDays -1" => s => s.SettledAfterDays = -1,
            "RecentActualDays 0" => s => s.RecentActualDays = 0,
            "CorrectionHourCentral 24" => s => s.CorrectionHourCentral = 24,
            "AuditDays -1" => s => s.AuditDays = -1,
            "FillMaxUnitsPerRun -1" => s => s.FillMaxUnitsPerRun = -1,
            "history before 2000" => s => s.ActualHistoryStart = new DateTime(1999, 1, 1),
            "MaxDeleteFraction 1.5" => s => s.MaxDeleteFraction = 1.5m,
            "StaleStageHours 0" => s => s.StaleStageHours = 0,
            _ => s => s.ApplyCommandTimeoutSeconds = 29
        };

        Assert.Empty(Kit.Settings().Validate());
        Assert.NotEmpty(Kit.Settings(tweak).Validate());
    }

    [Fact]
    public void The_shipped_unit_budget_stays_below_WorkUnitTimeoutSeconds()
    {
        var s = Bind(Shipped());
        Assert.Equal(155, PgeHttp.WorstCaseSeconds(s.RetryCount, s.HttpTimeoutSeconds, s.RetryDelayMs));   // 4 x 30 + 5 + 10 + 20
        Assert.Equal(275, s.UnitBudgetSeconds);                                                           // + 120 apply
        Assert.True(s.UnitBudgetSeconds < s.WorkUnitTimeoutSeconds);
        Assert.Equal(165, s.FetchBudgetSeconds);                                                          // 300 - 15 - 120
        Assert.True(s.FetchBudgetSeconds >= PgeHttp.WorstCaseSeconds(s.RetryCount, s.HttpTimeoutSeconds, s.RetryDelayMs));
    }

    [Fact]
    public void Shipped_settings_raise_no_startup_warning()
    {
        var log = new ListLogger();
        PgeModule.WarnAboutConfiguration(Bind(Shipped()), log);
        Assert.Empty(log.At(LogLevel.Warning));
    }

    [Theory]
    [InlineData("budget", "budgets are inconsistent")]
    [InlineData("fetch", "is below one request's worst case")]
    [InlineData("floors", "below the storage floors 10/10")]
    [InlineData("pacing", "below the 2,000 ms design pacing")]
    [InlineData("fill off", "fill is OFF")]
    [InlineData("audit off", "AuditDays=0")]
    public void Risky_configurations_warn_at_startup(string risk, string says)
    {
        var s = Bind(Shipped());
        switch (risk)
        {
            case "budget": s.WorkUnitTimeoutSeconds = 250; break;
            case "fetch": s.WorkUnitTimeoutSeconds = 280; break;
            case "floors": s.SettledAfterDays = 2; break;
            case "pacing": s.MinRequestIntervalMs = 100; break;
            case "fill off": s.FillMaxUnitsPerRun = 0; break;
            default: s.AuditDays = 0; break;
        }

        var log = new ListLogger();
        PgeModule.WarnAboutConfiguration(s, log);
        Assert.Contains(log.At(LogLevel.Warning), w => w.Contains(says, StringComparison.Ordinal));
    }

    // ---- the retry policy -----------------------------------------------------------------------------------

    private static async Task<(int Calls, Exception? Error)> Execute(Func<CancellationToken, Task<HttpResponseMessage>> attempt, int retryCount = 3, int timeoutSeconds = 30)
    {
        var calls = 0;
        var policy = PgeHttp.Build(retryCount, 0, timeoutSeconds, NullLogger.Instance);
        try
        {
            await policy.ExecuteAsync(async ct =>
            {
                calls++;
                return await attempt(ct);
            }, CancellationToken.None);
            return (calls, null);
        }
        catch (Exception ex)
        {
            return (calls, ex);
        }
    }

    [Theory]
    [InlineData(408, 4)]
    [InlineData(502, 4)]
    [InlineData(503, 4)]
    [InlineData(504, 4)]
    [InlineData(200, 1)]   // a 0-byte 200 is a malformed request, never a glitch
    [InlineData(301, 1)]   // the storage malformed-date answer
    [InlineData(500, 1)]
    [InlineData(403, 1)]
    [InlineData(429, 1)]
    public async Task The_policy_retries_408_502_503_504_only(int status, int calls)
    {
        var (n, error) = await Execute(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)));
        Assert.Null(error);
        Assert.Equal(calls, n);
    }

    [Fact]
    public async Task Timeouts_and_transport_faults_are_retried_an_oversized_body_is_not()
    {
        var (n, error) = await Execute(async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }, retryCount: 1, timeoutSeconds: 1);
        Assert.Equal(2, n);
        Assert.IsType<TimeoutRejectedException>(error);

        (n, error) = await Execute(_ => throw new HttpRequestException("reset"));
        Assert.Equal(4, n);
        Assert.True(PgeHttp.IsTransport(error!));

        (n, error) = await Execute(_ => throw new PgeBodyTooLargeException("cap"));
        Assert.Equal(1, n);
        Assert.False(PgeHttp.IsTransport(error!));

        (n, _) = await Execute(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            r.Headers.TryAddWithoutValidation("Retry-After", "60");
            return Task.FromResult(r);
        });
        Assert.Equal(1, n);
    }

    [Theory]
    [InlineData(401, false, true)]
    [InlineData(403, false, true)]
    [InlineData(407, false, true)]
    [InlineData(429, false, true)]
    [InlineData(503, true, true)]
    [InlineData(503, false, false)]
    [InlineData(301, false, false)]
    public void Run_stop_is_a_refusal_of_this_client(int status, bool retryAfter, bool stop)
    {
        Assert.Equal(stop, PgeHttp.IsRunStop(status, retryAfter));
        var r = new PgeResponse(status, Encoding.UTF8.GetBytes("x"), "text/html", null, retryAfter, null, DateTimeOffset.UtcNow);
        Assert.Equal(stop, PgeHttp.StatusFailure("w", r, PgeDescriptors.Storage) is PgeRunStopException);
    }

    [Fact]
    public void Quoted_vendor_text_is_one_redacted_line()
    {
        var q = PgeHttp.Quote("a\tb\r\nc token=abc123secret " + new string('y', 500));
        Assert.DoesNotContain("\n", q);
        Assert.DoesNotContain("\t", q);
        Assert.DoesNotContain("abc123secret", q);
        Assert.True(q.Length <= 303);
    }

    // ---- the module, wired through DI ---------------------------------------------------------------------

    private sealed class Wired
    {
        public Transport Http { get; } = new();
        public FakeWriterFactory Writers { get; } = new(new List<string>());
        public FakeLoadLog LoadLog { get; } = new(new List<string>());
        public FakeLoadHistory History { get; } = new();
        public ServiceProvider Services { get; }

        public Wired(Dictionary<string, string?>? overrides = null, bool routePrimary = true, bool substituteWriterFactory = true)
        {
            var settings = new Dictionary<string, string?>
            {
                ["Loaders:PGE:ConnectionString"] = "Server=unit-test-no-such-host;Database=PGE;Integrated Security=SSPI;",
                ["Loaders:PGE:RetryDelayMs"] = "0",
                ["Loaders:PGE:MinRequestIntervalMs"] = "0",
                ["Loaders:PGE:ValidateAfterRun"] = "false"
            };
            foreach (var kv in overrides ?? new()) settings[kv.Key] = kv.Value;
            var config = Shipped(settings);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(config);
            services.AddSingleton<ISeeDbParamStore>(new NoSeeDbStore());
            if (substituteWriterFactory) services.AddSingleton<IStagedScopeWriterFactory>(Writers);
            new PgeModule().RegisterServices(services, config);
            services.AddSingleton<IPgeLoadHistory>(History);
            services.AddSingleton<ILoadLogRepository>(LoadLog);
            if (routePrimary) services.AddHttpClient(PgeHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => Http);
            Services = services.BuildServiceProvider();

            Http.Fallback = url => Urls.Parse(url) is { } p ? Res.Archive(Body.For(p.Endpoint, p.End, p.Start)) : null;
        }

        public Task<LoaderRunResult> RunAsync(DateTime? at = null) => new PgeModule().RunAsync(Services, Kit.Context(at ?? Wed1312, at ?? Wed1312));
    }

    [Fact]
    public async Task The_registered_module_runs_the_shipped_configuration_end_to_end()
    {
        var wired = new Wired();

        var result = await wired.RunAsync();

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(8, result.WorkUnitsSucceeded);   // 2 forecasts, 2 recent, 2 hot, 2 settled (no load history: no fill)
        Assert.Empty(wired.Http.Unrouted);
        Assert.All(wired.Http.Sent, r => Assert.Equal("ARM-DataLoaderPlatform", r.UserAgent));
        Assert.Equal(1, wired.History.Reads);
    }

    [Fact]
    public async Task The_registered_client_does_not_follow_the_storage_301_and_never_retries_it()
    {
        var wired = new Wired();
        var url = Urls.Storage(Kit.D("2026-12-13"), Kit.D("2026-12-15"));
        wired.Http.Route(url, Res.Storage301);

        var result = await wired.RunAsync();

        Assert.Equal(1, wired.Http.Count(url));
        Assert.DoesNotContain(wired.Http.Requests, u => u.Contains("errors/500", StringComparison.Ordinal));
        Assert.Equal(1, result.WorkUnitsFailed);
        Assert.Contains("MALFORMED date", Assert.Single(wired.LoadLog.Failed).Message);
    }

    [Fact]
    public async Task An_invalid_configuration_fails_the_run_before_any_request()
    {
        var wired = new Wired(new Dictionary<string, string?> { ["Loaders:PGE:ForecastSource"] = "Json" });
        var result = await wired.RunAsync();
        Assert.False(result.Success);
        Assert.Contains("ForecastSource 'Json' is not built", result.ErrorMessage);
        Assert.Empty(wired.Http.Sent);
        Assert.Equal(0, wired.History.Reads);
    }

    [Fact]
    public void The_client_is_retry_then_buffering_then_pacing_over_a_handler_that_never_follows_redirects()
    {
        var wired = new Wired(routePrimary: false);
        var chain = new List<HttpMessageHandler>();
        for (HttpMessageHandler? h = wired.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(PgeHttp.ClientName); h is not null;
             h = (h as DelegatingHandler)?.InnerHandler)
            chain.Add(h);

        var names = chain.Select(h => h.GetType().Name).ToList();
        var policy = names.IndexOf("PolicyHttpMessageHandler");
        var buffering = names.IndexOf(nameof(PgeBufferingHandler));
        var pacing = names.IndexOf(nameof(PgePacingHandler));
        Assert.True(policy >= 0 && buffering > policy && pacing > buffering, string.Join(" > ", names));
        Assert.DoesNotContain(names, n => n.Contains("Logging", StringComparison.Ordinal));

        var primary = Assert.IsType<HttpClientHandler>(chain[^1]);
        Assert.False(primary.AllowAutoRedirect);
        Assert.False(primary.UseCookies);
        Assert.Equal(DecompressionMethods.GZip | DecompressionMethods.Deflate, primary.AutomaticDecompression);

        var client = wired.Services.GetRequiredService<IHttpClientFactory>().CreateClient(PgeHttp.ClientName);
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
        Assert.Equal("ARM-DataLoaderPlatform", client.DefaultRequestHeaders.UserAgent.ToString());
    }

    [Fact]
    public void Registration_sizes_each_writer_and_keeps_the_shared_Core_factory_when_none_is_substituted()
    {
        var wired = new Wired();
        wired.Services.GetRequiredService<PgePipeline>();
        Assert.Equal(2, wired.Writers.Writers.Count);
        Assert.Same(PgeDescriptors.ActualTable, wired.Writers.Actual.Table);
        Assert.Same(PgeDescriptors.ForecastTable, wired.Writers.Forecast.Table);
        foreach (var w in wired.Writers.Writers.Values)
            Assert.Equal((120, 120, 60, 24), (w.Options!.ApplyCommandTimeoutSeconds, w.Options.StageCommandTimeoutSeconds, w.Options.DiscardCommandTimeoutSeconds, w.Options.StaleStageHours));
        Assert.All(wired.Writers.ConnectionStrings, c => Assert.Contains("Initial Catalog=PGE", c));

        var plain = new Wired(substituteWriterFactory: false);
        Assert.IsType<StagedScopeWriterFactory>(plain.Services.GetRequiredService<IStagedScopeWriterFactory>());
        Assert.Empty(plain.Services.GetRequiredService<IOptions<PgeSettings>>().Value.Validate());

        Assert.Equal("PGE", new PgeModule().LoaderId);
        Assert.Equal("PGE", PgeModule.Id);
    }
}

internal sealed class NoSeeDbStore : ISeeDbParamStore
{
    public string? GetParam(string loaderName, string paramName) =>
        throw new InvalidOperationException($"SEE_DB lookup of {loaderName}:{paramName}; PGE has no secret");
}
