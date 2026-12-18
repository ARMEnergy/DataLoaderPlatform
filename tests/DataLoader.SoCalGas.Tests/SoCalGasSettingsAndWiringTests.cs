using System.Diagnostics;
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

namespace DataLoader.SoCalGas.Tests;

/// <summary>
/// Settings (design §11), the timeout budgets (the EIA lesson), the retry policy and status classification (§4), and
/// the module's registration driven end to end through the real <c>IHttpClientFactory</c> pipeline (retry → per-attempt
/// timeout → body buffering → pacing) over a routed transport and fakes. Nothing opens a connection or a socket.
/// </summary>
public class SoCalGasSettingsAndWiringTests
{
    private static readonly DateTime Wed1307 = new(2026, 12, 16, 13, 7, 0);

    private static IConfiguration Shipped(IDictionary<string, string?>? overrides = null)
    {
        var builder = new ConfigurationBuilder().AddJsonFile(Kit.AppSettings);
        if (overrides is not null) builder.AddInMemoryCollection(overrides);
        return builder.Build();
    }

    private static SoCalGasSettings Bind(IConfiguration config)
    {
        var settings = new SoCalGasSettings();
        config.GetSection("Loaders:SoCalGas").Bind(settings);
        return settings;
    }

    // ---- the shipped configuration ------------------------------------------------------------------------

    [Fact]
    public void Shipped_settings_are_the_design_table_and_validate()
    {
        var s = Bind(Shipped());

        Assert.Empty(s.Validate());
        Assert.Equal("Server=ARMH-OPSDB01;Database=SoCalGas;Integrated Security=SSPI;TrustServerCertificate=True;", s.ConnectionString);
        Assert.DoesNotContain("Password", s.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SEE_DB", s.ConnectionString);
        Assert.Equal("https://www.socalgas-envoy.com/", s.BaseUrl);
        Assert.Equal(new[] { "daily-operations", "maintenance" }, s.EnabledEndpoints);
        Assert.Equal((10, 10, 13), (s.DaysBack, s.SettledAfterDays, s.CorrectionHourCentral));
        Assert.Equal((20, 2, true), (s.OpsFillMaxUnitsPerRun, s.MaintFillMaxUnitsPerRun, s.FillSettledZone));
        Assert.Equal(90, s.MaintenanceWindowDays);
        Assert.Equal(Enumerable.Range(6, 18), s.MaintenanceProbeHoursCentral);
        Assert.Equal(Kit.D("2015-01-01"), s.MaintenanceHistoryStart);
        Assert.Equal((90, DayOfWeek.Sunday, false), (s.MaintAuditDays, s.AuditDay, s.AllowEmptyLedger));
        Assert.Equal("ARM-DataLoaderPlatform", s.UserAgent);
        Assert.Equal((90, 3, 5000), (s.HttpTimeoutSeconds, s.RetryCount, s.RetryDelayMs));
        Assert.Equal((2000, 1), (s.MinRequestIntervalMs, s.MaxConcurrentWorkUnits));
        Assert.Equal(1_048_576, s.MaxBytesFor(SoCalGasDescriptors.DailyOperations));
        Assert.Equal(8_388_608, s.MaxBytesFor(SoCalGasDescriptors.Maintenance));
        Assert.Equal(600, s.WorkUnitTimeoutSeconds);
        Assert.Equal((120, 24), (s.ApplyCommandTimeoutSeconds, s.StaleStageHours));
        Assert.Equal((true, 120), (s.ValidateAfterRun, s.ValidationCommandTimeoutSeconds));
    }

    /// <summary>Deployed 2026-12-18 (design §11): enabled, watched at 8 h, run deadline 30 min.</summary>
    [Fact]
    public void SoCalGas_is_switched_on_under_Platform_with_the_design_values()
    {
        var config = Shipped();
        Assert.Contains("SoCalGas", config.GetSection("Platform:EnabledLoaders").Get<string[]>() ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(8, config.GetValue<int>("Platform:Watchdog:Loaders:SoCalGas:MaxGapHours"));
        Assert.Equal(30, config.GetValue<int>("Platform:RunDeadlineMinutes:SoCalGas"));
    }

    [Fact]
    public void Each_body_cap_is_well_above_the_largest_saved_body()
    {
        var s = Bind(Shipped());
        var ops = Kit.OpsPages().Max(p => Kit.Fixture(p.File).Length);
        var maint = Kit.LedgerBodies().Max(b => Kit.Fixture(b.File).Length);   // the 122-day page, 3.19 MB
        Assert.True(s.MaxBytesFor(SoCalGasDescriptors.DailyOperations) >= 18L * ops, $"ops {ops}");
        Assert.True(s.MaxBytesFor(SoCalGasDescriptors.Maintenance) >= 2L * maint, $"maint {maint}");
        Assert.True(s.MaxBytesFor(SoCalGasDescriptors.Maintenance) < 223L * 1024 * 1024);
        Assert.All(SoCalGasDescriptors.All, e => Assert.Equal(s.MaxBytesFor(e), new SoCalGasSettings().MaxBytesFor(e)));
    }

    [Fact]
    public void Class_default_lists_are_empty_so_the_binder_cannot_double_them()
    {
        var s = new SoCalGasSettings();
        Assert.Empty(s.EnabledEndpoints);
        Assert.Empty(s.MaintenanceProbeHoursCentral);
        Assert.Empty(s.MaxResponseBytes);
        Assert.Contains("EnabledEndpoints is empty", s.Validate());

        var shipped = Bind(Shipped());
        Assert.Equal(2, shipped.EnabledEndpoints.Count);
        Assert.Equal(18, shipped.MaintenanceProbeHoursCentral.Count);
    }

    [Theory]
    [InlineData("no endpoints")]
    [InlineData("unknown endpoint")]
    [InlineData("duplicate endpoint")]
    [InlineData("no probe hours")]
    [InlineData("probe hour 24")]
    [InlineData("http base")]
    [InlineData("relative base")]
    [InlineData("no connection string")]
    [InlineData("no user agent")]
    [InlineData("HttpTimeoutSeconds 0")]
    [InlineData("RetryCount -1")]
    [InlineData("DaysBack -1")]
    [InlineData("SettledAfterDays -1")]
    [InlineData("CorrectionHourCentral 24")]
    [InlineData("OpsFillMaxUnitsPerRun -1")]
    [InlineData("MaintFillMaxUnitsPerRun -1")]
    [InlineData("window 0")]
    [InlineData("window 123")]
    [InlineData("MaintAuditDays -1")]
    [InlineData("history before 2000")]
    [InlineData("StaleStageHours 0")]
    [InlineData("ApplyCommandTimeoutSeconds 29")]
    [InlineData("cap for an unknown endpoint")]
    [InlineData("cap below 1024")]
    public void A_configuration_that_cannot_work_is_refused(string problem)
    {
        Action<SoCalGasSettings> tweak = problem switch
        {
            "no endpoints" => s => s.EnabledEndpoints.Clear(),
            "unknown endpoint" => s => s.EnabledEndpoints.Add("gas-quality"),
            "duplicate endpoint" => s => s.EnabledEndpoints.Add(" Maintenance "),
            "no probe hours" => s => s.MaintenanceProbeHoursCentral.Clear(),
            "probe hour 24" => s => s.MaintenanceProbeHoursCentral.Add(24),
            "http base" => s => s.BaseUrl = "http://www.socalgas-envoy.com/",
            "relative base" => s => s.BaseUrl = "Public/",
            "no connection string" => s => s.ConnectionString = " ",
            "no user agent" => s => s.UserAgent = "",
            "HttpTimeoutSeconds 0" => s => s.HttpTimeoutSeconds = 0,
            "RetryCount -1" => s => s.RetryCount = -1,
            "DaysBack -1" => s => s.DaysBack = -1,
            "SettledAfterDays -1" => s => s.SettledAfterDays = -1,
            "CorrectionHourCentral 24" => s => s.CorrectionHourCentral = 24,
            "OpsFillMaxUnitsPerRun -1" => s => s.OpsFillMaxUnitsPerRun = -1,
            "MaintFillMaxUnitsPerRun -1" => s => s.MaintFillMaxUnitsPerRun = -1,
            "window 0" => s => s.MaintenanceWindowDays = 0,
            "window 123" => s => s.MaintenanceWindowDays = 123,
            "MaintAuditDays -1" => s => s.MaintAuditDays = -1,
            "history before 2000" => s => s.MaintenanceHistoryStart = new DateTime(1999, 12, 1),
            "StaleStageHours 0" => s => s.StaleStageHours = 0,
            "ApplyCommandTimeoutSeconds 29" => s => s.ApplyCommandTimeoutSeconds = 29,
            "cap for an unknown endpoint" => s => s.MaxResponseBytes["gas-quality"] = 1_000_000,
            _ => s => s.MaxResponseBytes["maintenance"] = 1023
        };

        Assert.Empty(Kit.Settings().Validate());
        Assert.NotEmpty(Kit.Settings(tweak).Validate());
    }

    [Fact]
    public void Probe_hours_are_only_required_when_the_ledger_is_enabled()
    {
        var s = Kit.Settings(x => { x.EnabledEndpoints = new List<string> { "daily-operations" }; x.MaintenanceProbeHoursCentral.Clear(); });
        Assert.Empty(s.Validate());
    }

    // ---- budgets (the EIA lesson) --------------------------------------------------------------------------

    [Fact]
    public void The_shipped_unit_budget_stays_below_WorkUnitTimeoutSeconds()
    {
        var s = Bind(Shipped());

        // One logical request: (3 + 1) x 90 s attempts + 5 + 10 + 20 s backoff = 395 s.
        Assert.Equal(395, SoCalGasHttp.WorstCaseSeconds(s.RetryCount, s.HttpTimeoutSeconds, s.RetryDelayMs));
        Assert.Equal(new[] { 5.0, 10.0, 20.0 }, Enumerable.Range(1, 3).Select(a => SoCalGasHttp.Backoff(a, s.RetryDelayMs).TotalSeconds));

        // The design's sum (§11): 4 x 90 + 35 + 120 = 515 s < 600 s.
        Assert.Equal(515, s.UnitBudgetSeconds);
        Assert.True(s.UnitBudgetSeconds < s.WorkUnitTimeoutSeconds);

        // The fetch deadline outlasts every retry, so a vendor error is named, never "timed out".
        Assert.Equal(450, s.FetchBudgetSeconds);
        Assert.True(s.FetchBudgetSeconds >= SoCalGasHttp.WorstCaseSeconds(s.RetryCount, s.HttpTimeoutSeconds, s.RetryDelayMs));
        Assert.Equal(0, new SoCalGasSettings { WorkUnitTimeoutSeconds = 0 }.FetchBudgetSeconds);
        Assert.Equal(30, new SoCalGasSettings { WorkUnitTimeoutSeconds = 100 }.FetchBudgetSeconds);
    }

    [Fact]
    public void Shipped_settings_raise_no_startup_warning()
    {
        var log = new ListLogger();
        SoCalGasModule.WarnAboutConfiguration(Bind(Shipped()), log);
        Assert.Empty(log.At(LogLevel.Warning));
    }

    [Theory]
    [InlineData("budget", "budgets are inconsistent")]
    [InlineData("fetch", "is below one request's worst case")]
    [InlineData("floors", "below a descriptor floor")]
    [InlineData("pacing", "below the 2,000 ms design pacing")]
    [InlineData("fill off", "a backfill is OFF")]
    [InlineData("maint fill 0", "a backfill is OFF")]
    [InlineData("audit off", "MaintAuditDays=0")]
    [InlineData("allow empty", "AllowEmptyLedger=true")]
    public void Risky_configurations_warn_at_startup(string risk, string says)
    {
        var s = Bind(Shipped());
        switch (risk)
        {
            case "budget": s.WorkUnitTimeoutSeconds = 500; break;
            case "fetch": s.WorkUnitTimeoutSeconds = 500; break;
            case "floors": s.SettledAfterDays = 3; break;
            case "pacing": s.MinRequestIntervalMs = 500; break;
            case "fill off": s.FillSettledZone = false; break;
            case "maint fill 0": s.MaintFillMaxUnitsPerRun = 0; break;
            case "audit off": s.MaintAuditDays = 0; break;
            default: s.AllowEmptyLedger = true; break;
        }

        var log = new ListLogger();
        SoCalGasModule.WarnAboutConfiguration(s, log);
        Assert.Contains(log.At(LogLevel.Warning), w => w.Contains(says, StringComparison.Ordinal));
    }

    // ---- the retry policy (§4) ------------------------------------------------------------------------------

    private static async Task<(int Calls, Exception? Error)> Execute(
        Func<CancellationToken, Task<HttpResponseMessage>> attempt, int retryCount = 3, int timeoutSeconds = 30)
    {
        var calls = 0;
        var policy = SoCalGasHttp.Build(retryCount, 0, timeoutSeconds, NullLogger.Instance);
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
    [InlineData(500, 1)]
    [InlineData(200, 1)]   // every Envoy outcome is a 200: the body decides
    [InlineData(301, 1)]
    [InlineData(302, 1)]
    [InlineData(400, 1)]
    [InlineData(401, 1)]
    [InlineData(403, 1)]
    [InlineData(404, 1)]
    [InlineData(429, 1)]
    public async Task The_policy_retries_408_502_503_504_only(int status, int calls)
    {
        var (n, error) = await Execute(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)));
        Assert.Null(error);
        Assert.Equal(calls, n);
    }

    [Fact]
    public async Task A_503_with_Retry_After_is_not_retried()
    {
        var (n, _) = await Execute(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            r.Headers.TryAddWithoutValidation("Retry-After", "60");
            return Task.FromResult(r);
        });
        Assert.Equal(1, n);
    }

    [Fact]
    public async Task The_policy_retries_transport_faults_but_not_an_oversized_body()
    {
        var (n, error) = await Execute(_ => throw new HttpRequestException("No such host is known."));
        Assert.Equal(4, n);
        Assert.True(SoCalGasHttp.IsTransport(error!));

        (n, error) = await Execute(_ => throw new SoCalGasBodyTooLargeException("over the cap"));
        Assert.Equal(1, n);
        Assert.False(SoCalGasHttp.IsTransport(error!));
    }

    [Fact]
    public async Task The_timeout_is_per_attempt_and_is_itself_retried()
    {
        var (n, error) = await Execute(async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }, retryCount: 1, timeoutSeconds: 1);

        Assert.Equal(2, n);
        Assert.IsType<TimeoutRejectedException>(error);
        Assert.True(SoCalGasHttp.IsTransport(error!));
    }

    [Theory]
    [InlineData(401, false, true)]
    [InlineData(403, false, true)]
    [InlineData(407, false, true)]
    [InlineData(429, false, true)]
    [InlineData(503, true, true)]
    [InlineData(503, false, false)]
    [InlineData(404, false, false)]
    [InlineData(500, true, false)]
    public void Run_stop_is_a_refusal_of_this_client(int status, bool retryAfter, bool stop)
    {
        Assert.Equal(stop, SoCalGasHttp.IsRunStop(status, retryAfter));
        var r = new SoCalGasResponse(status, Encoding.UTF8.GetBytes("x"), "text/html", "utf-8", retryAfter, null, DateTimeOffset.UtcNow);
        Assert.Equal(stop, SoCalGasHttp.StatusFailure("w", r) is SoCalGasRunStopException);
    }

    [Fact]
    public void Quoted_vendor_text_is_one_redacted_line_of_at_most_300_characters()
    {
        var quoted = SoCalGasHttp.Quote("line one\r\nline two password=hunter2 " + new string('x', 400));
        Assert.DoesNotContain("\n", quoted);
        Assert.DoesNotContain("hunter2", quoted);
        Assert.True(quoted.Length <= 303);
        Assert.EndsWith("...", quoted, StringComparison.Ordinal);

        var empty = new SoCalGasResponse(200, ReadOnlyMemory<byte>.Empty, null, null, false, null, DateTimeOffset.UtcNow);
        Assert.Equal("(empty body)", SoCalGasHttp.Describe(empty));
    }

    [Fact]
    public async Task The_pacer_spaces_request_starts_at_least_MinRequestIntervalMs_apart()
    {
        var pacer = new SoCalGasRequestPacer(150);
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 4; i++) await pacer.WaitAsync(CancellationToken.None);
        Assert.True(sw.ElapsedMilliseconds >= 400, $"{sw.ElapsedMilliseconds} ms");   // 3 gaps of 150 ms, small timer slack

        var none = new SoCalGasRequestPacer(0);
        sw.Restart();
        for (var i = 0; i < 50; i++) await none.WaitAsync(CancellationToken.None);
        Assert.True(sw.ElapsedMilliseconds < 1000);
    }

    // ---- the module, wired through DI --------------------------------------------------------------------------

    private sealed class Wired
    {
        public List<string> Events { get; } = new();
        public Transport Http { get; }
        public FakeWriterFactory Writers { get; }
        public FakeLoadLog LoadLog { get; }
        public FakeLoadHistory History { get; } = new();
        public FakeFloorStore Floor { get; } = new();
        public ServiceProvider Services { get; }

        public Wired(Dictionary<string, string?>? overrides = null, bool substituteWriterFactory = true, bool routePrimary = true)
        {
            Http = new Transport(Events);
            Writers = new FakeWriterFactory(Events);
            LoadLog = new FakeLoadLog(Events);

            var settings = new Dictionary<string, string?>
            {
                ["Loaders:SoCalGas:ConnectionString"] = "Server=unit-test-no-such-host;Database=SoCalGas;Integrated Security=SSPI;",
                ["Loaders:SoCalGas:RetryDelayMs"] = "0",
                ["Loaders:SoCalGas:MinRequestIntervalMs"] = "0",
                ["Loaders:SoCalGas:ValidateAfterRun"] = "false"
            };
            foreach (var kv in overrides ?? new()) settings[kv.Key] = kv.Value;
            var config = Shipped(settings);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(config);
            services.AddSingleton<ISeeDbParamStore>(new NoSeeDbStore());
            if (substituteWriterFactory) services.AddSingleton<IStagedScopeWriterFactory>(Writers);
            new SoCalGasModule().RegisterServices(services, config);
            services.AddSingleton<ISoCalGasLoadHistory>(History);
            services.AddSingleton<IVendorFloorStore>(Floor);
            services.AddSingleton<ILoadLogRepository>(LoadLog);
            if (routePrimary)
                services.AddHttpClient(SoCalGasHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => Http);
            Services = services.BuildServiceProvider();

            Http.Fallback = url =>
                url == Urls.Floor ? Res.BeforeFloor()
                : Urls.OpsDay(url) is { } e ? Res.OpsPage(e)
                : Urls.LedgerRange(url) is { } r ? Res.Ledger(new LedgerBuilder(r.From, r.To))
                : null;
        }

        public Task<LoaderRunResult> RunAsync(DateTime? at = null) =>
            new SoCalGasModule().RunAsync(Services, Kit.Context(at ?? Wed1307, at ?? Wed1307));
    }

    [Fact]
    public async Task The_registered_module_runs_the_shipped_configuration_end_to_end()
    {
        var wired = new Wired();

        var result = await wired.RunAsync();

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(wired.Http.Unrouted);
        Assert.Equal(Urls.Ops(Kit.D("2026-12-16")), wired.Http.Requests[0]);
        Assert.All(wired.Http.Sent, r => Assert.Equal("ARM-DataLoaderPlatform", r.UserAgent));
        Assert.Equal(1, wired.History.Reads);
        Assert.Equal(1, wired.Floor.Reads);
        Assert.Equal(14, result.WorkUnitsSucceeded);   // live, window, 9 hot, past hot, settled page, settled month (no history: no fill)
    }

    [Fact]
    public async Task The_registered_client_retries_a_503_RetryCount_times_and_fails_only_that_unit()
    {
        var wired = new Wired();
        var hot = Kit.D("2026-12-13");
        wired.Http.Route(Urls.Ops(hot), () => Res.Status(503, "Service Unavailable"));

        var result = await wired.RunAsync();

        Assert.Equal(4, wired.Http.Count(Urls.Ops(hot)));
        Assert.Equal(1, result.WorkUnitsFailed);
        Assert.Contains("Transient", Assert.Single(wired.LoadLog.Failed).Message);
    }

    [Fact]
    public async Task The_registered_client_never_follows_a_redirect_or_retries_a_429()
    {
        var wired = new Wired();
        var hot = Kit.D("2026-12-13");
        wired.Http.Route(Urls.Ops(hot), () => Res.Status(302, "moved", location: "https://www.socalgas-envoy.com/maintenance.html"));
        wired.Http.Route(Urls.Ops(Kit.D("2026-12-11")), () => Res.Status(429, "Too Many Requests"));

        var result = await wired.RunAsync();

        Assert.Equal(1, wired.Http.Count(Urls.Ops(hot)));
        Assert.DoesNotContain(wired.Http.Requests, u => u.Contains("maintenance.html", StringComparison.Ordinal));
        Assert.Equal(1, wired.Http.Count(Urls.Ops(Kit.D("2026-12-11"))));
        Assert.False(result.Success);
        Assert.Contains("Run STOPPED", result.ErrorMessage);
    }

    [Fact]
    public async Task A_body_dropped_mid_copy_is_retried_by_the_registered_client_and_then_fails_only_its_unit()
    {
        var wired = new Wired();
        var hot = Kit.D("2026-12-13");
        var bytes = Ops.Bytes(Ops.For(hot));
        wired.Http.Route(Urls.Ops(hot), () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new DroppingContent(bytes[..500]) });

        var result = await wired.RunAsync();

        Assert.Equal(4, wired.Http.Count(Urls.Ops(hot)));
        Assert.Equal(1, result.WorkUnitsFailed);
        Assert.Contains("could not be read completely", Assert.Single(wired.LoadLog.Failed).Message);
    }

    [Fact]
    public async Task An_invalid_configuration_fails_the_run_before_any_request()
    {
        var wired = new Wired(new Dictionary<string, string?> { ["Loaders:SoCalGas:EnabledEndpoints:2"] = "gas-quality" });

        var result = await wired.RunAsync();

        Assert.False(result.Success);
        Assert.Contains("gas-quality", result.ErrorMessage);
        Assert.Empty(wired.Http.Sent);
        Assert.Empty(wired.LoadLog.Begun);
        Assert.Equal(0, wired.History.Reads);
    }

    [Fact]
    public void The_client_is_retry_then_buffering_then_pacing_over_a_handler_that_never_follows_redirects()
    {
        var wired = new Wired(routePrimary: false);
        var chain = new List<HttpMessageHandler>();
        for (HttpMessageHandler? h = wired.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(SoCalGasHttp.ClientName); h is not null;
             h = (h as DelegatingHandler)?.InnerHandler)
            chain.Add(h);

        var names = chain.Select(h => h.GetType().Name).ToList();
        var policy = names.IndexOf("PolicyHttpMessageHandler");
        var buffering = names.IndexOf(nameof(SoCalGasBufferingHandler));
        var pacing = names.IndexOf(nameof(SoCalGasPacingHandler));
        Assert.True(policy >= 0 && buffering > policy && pacing > buffering, "the body is read INSIDE each attempt and every attempt is paced: " + string.Join(" > ", names));
        Assert.DoesNotContain(names, n => n.Contains("Logging", StringComparison.Ordinal));

        var primary = Assert.IsType<HttpClientHandler>(chain[^1]);
        Assert.False(primary.AllowAutoRedirect);
        Assert.False(primary.UseCookies);
        Assert.Equal(DecompressionMethods.GZip | DecompressionMethods.Deflate, primary.AutomaticDecompression);

        var client = wired.Services.GetRequiredService<IHttpClientFactory>().CreateClient(SoCalGasHttp.ClientName);
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
        Assert.Equal("ARM-DataLoaderPlatform", client.DefaultRequestHeaders.UserAgent.ToString());
    }

    [Fact]
    public void Registration_keeps_a_substituted_writer_factory_and_sizes_each_writer()
    {
        var wired = new Wired();
        Assert.Same(wired.Writers, wired.Services.GetRequiredService<IStagedScopeWriterFactory>());
        wired.Services.GetRequiredService<SoCalGasPipeline>();

        Assert.Equal(2, wired.Writers.Writers.Count);
        Assert.Same(SoCalGasDescriptors.DailyOpsTable, wired.Writers.Ops.Table);
        Assert.Same(SoCalGasDescriptors.LedgerTable, wired.Writers.Ledger.Table);
        foreach (var w in wired.Writers.Writers.Values)
            Assert.Equal((120, 120, 60, 24), (w.Options!.ApplyCommandTimeoutSeconds, w.Options.StageCommandTimeoutSeconds,
                w.Options.DiscardCommandTimeoutSeconds, w.Options.StaleStageHours));
        Assert.All(wired.Writers.ConnectionStrings, c => Assert.Contains("Initial Catalog=SoCalGas", c));
    }

    [Fact]
    public void Without_a_substitute_the_module_registers_the_shared_Core_writer_factory()
    {
        var wired = new Wired(substituteWriterFactory: false);
        Assert.IsType<StagedScopeWriterFactory>(wired.Services.GetRequiredService<IStagedScopeWriterFactory>());
        Assert.Single(wired.Services.GetServices<IStagedScopeWriterFactory>());
    }

    [Fact]
    public void The_bound_options_never_consult_SEE_DB_and_the_module_names_itself()
    {
        var wired = new Wired();
        var s = wired.Services.GetRequiredService<IOptions<SoCalGasSettings>>().Value;
        Assert.Empty(s.Validate());

        var module = new SoCalGasModule();
        Assert.Equal("SoCalGas", module.LoaderId);
        Assert.Equal("SoCalGas", SoCalGasModule.Id);
        Assert.False(string.IsNullOrWhiteSpace(module.DisplayName));
        SoCalGasDescriptors.Validate();
    }
}

/// <summary>A SEE_DB store that fails the test if anything asks it: SoCalGas has no secret.</summary>
internal sealed class NoSeeDbStore : ISeeDbParamStore
{
    public string? GetParam(string loaderName, string paramName) =>
        throw new InvalidOperationException($"SEE_DB lookup of {loaderName}:{paramName}; SoCalGas has no secret");
}
