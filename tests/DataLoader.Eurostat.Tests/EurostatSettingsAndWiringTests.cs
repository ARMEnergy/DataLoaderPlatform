using DataLoader.Core.Abstractions;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Polly.Timeout;
using Xunit;

namespace DataLoader.Eurostat.Tests;

/// <summary>
/// Settings (design §11, §12 risks), the HTTP retry policy (§4.2 "Polly retry, RetryCount 3"), and the
/// module's registration driven end to end through the real <c>IHttpClientFactory</c> pipeline (retry →
/// per-attempt timeout → body buffering) over a routed transport, fake writers and a fake load log.
/// Nothing here opens a connection: the connection string is overridden to a host that does not exist,
/// and the validator is switched off.
/// </summary>
public class EurostatSettingsAndWiringTests
{
    private static IConfiguration Shipped(IDictionary<string, string?>? overrides = null)
    {
        var builder = new ConfigurationBuilder().AddJsonFile(TestSupport.AppSettings);
        if (overrides is not null) builder.AddInMemoryCollection(overrides);
        return builder.Build();
    }

    private static EurostatSettings Bind(IConfiguration config)
    {
        var settings = new EurostatSettings();
        config.GetSection("Loaders:Eurostat").Bind(settings);
        return settings;
    }

    // ---- shipped configuration ------------------------------------------------------------------------

    [Fact]
    public void Shipped_settings_are_the_design_table()
    {
        var s = Bind(Shipped());

        Assert.Equal("https://ec.europa.eu/eurostat/api/dissemination/", s.BaseUrl);
        Assert.Equal(new[] { "nrg_chdd_m", "nrg_cb_gasm", "nrg_cb_pem", "nrg_ti_gasm", "nrg_te_gasm" }, s.EnabledDatasets);
        Assert.Equal(300, s.HttpTimeoutSeconds);
        Assert.Equal(3, s.RetryCount);
        Assert.Equal(5000, s.RetryDelayMs);
        Assert.Equal(30, s.ProbeTimeoutSeconds);
        Assert.Equal(45, s.AsyncRetryDelaySeconds);
        Assert.Equal(900, s.AsyncMaxWaitSeconds);
        Assert.Equal(256, s.MaxBodyMegabytes);
        Assert.Equal(1, s.MaxConcurrentWorkUnits);
        Assert.Equal(3600, s.WorkUnitTimeoutSeconds);
        Assert.Equal(50_000, s.StageBatchRows);
        Assert.Equal(900, s.ApplyCommandTimeoutSeconds);
        Assert.Equal(0.01m, s.MaxCellWithdrawFraction);
        Assert.Equal(0.10m, s.MaxStructuralWithdrawFraction);
        Assert.Empty(s.AllowOlderReleaseFor);
        Assert.Equal(1, s.ReloadEpoch);
        Assert.Equal(DayOfWeek.Saturday, s.AuditDay);
        Assert.Equal(6, s.AuditHourCentral);
        Assert.Equal(24, s.StaleStageHours);
        Assert.Equal(30, s.StaleReleaseWarnHours);
        Assert.Contains("Database=Eurostat", s.ConnectionString);
        Assert.Contains("Integrated Security=SSPI", s.ConnectionString);
        Assert.DoesNotContain("Password", s.ConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_shipped_unit_budget_is_the_design_sum_and_stays_below_WorkUnitTimeoutSeconds()
    {
        var s = Bind(Shipped());

        // 900 async + (3+1) x 300 attempts + 5+10+20 backoff + 300 stage allowance + 900 apply.
        Assert.Equal(1235, EurostatHttp.WorstCaseSeconds(s.RetryCount, s.HttpTimeoutSeconds, s.RetryDelayMs));
        Assert.Equal(3335, s.UnitBudgetSeconds);
        Assert.True(s.UnitBudgetSeconds < s.WorkUnitTimeoutSeconds);
    }

    /// <summary>Deployed 2026-12-18 (design §11): enabled, watched at 13 h, run deadline 120 min, nothing else.</summary>
    [Fact]
    public void Eurostat_is_switched_on_under_Platform_with_the_design_values()
    {
        var config = Shipped();
        Assert.Contains("Eurostat", config.GetSection("Platform:EnabledLoaders").Get<string[]>() ?? Array.Empty<string>());
        Assert.Equal(13, config.GetValue<int>("Platform:Watchdog:Loaders:Eurostat:MaxGapHours"));
        Assert.Equal(120, config.GetValue<int>("Platform:RunDeadlineMinutes:Eurostat"));

        // No other Platform key names it (e.g. no stray SkipWeekends).
        var keys = config.GetSection("Platform").AsEnumerable()
            .Where(kv => kv.Key.Contains("Eurostat", StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key).ToList();
        Assert.All(keys, k => Assert.Contains(k, new[]
        {
            "Platform:Watchdog:Loaders:Eurostat", "Platform:Watchdog:Loaders:Eurostat:MaxGapHours", "Platform:RunDeadlineMinutes:Eurostat"
        }));
    }

    [Fact]
    public void There_is_no_correction_horizon_setting_by_design()
    {
        var section = Shipped().GetSection("Loaders:Eurostat");
        foreach (var name in new[] { "DaysBack", "SettledAfterDays", "DateFrom", "DateTo", "Language", "Lang" })
        {
            Assert.False(section.GetSection(name).Exists(), $"Loaders:Eurostat:{name} is shipped");
            Assert.Null(typeof(EurostatSettings).GetProperty(name));
        }
    }

    [Fact]
    public void Class_default_lists_are_empty_so_the_binder_cannot_double_them()
    {
        var s = new EurostatSettings();
        Assert.Empty(s.EnabledDatasets);
        Assert.Empty(s.AllowOlderReleaseFor);
        Assert.Contains("EnabledDatasets is empty", s.Validate());

        Assert.Equal(5, Bind(Shipped()).EnabledDatasets.Count);
    }

    [Theory]
    [InlineData("unknown dataset")]
    [InlineData("duplicate dataset")]
    [InlineData("unknown AllowOlderReleaseFor")]
    [InlineData("http BaseUrl")]
    [InlineData("relative BaseUrl")]
    [InlineData("no connection string")]
    [InlineData("zero HttpTimeoutSeconds")]
    [InlineData("zero ProbeTimeoutSeconds")]
    [InlineData("zero AsyncRetryDelaySeconds")]
    [InlineData("negative AsyncMaxWaitSeconds")]
    [InlineData("negative RetryCount")]
    [InlineData("MaxBodyMegabytes 0")]
    [InlineData("MaxBodyMegabytes over the ceiling")]
    [InlineData("StageBatchRows 0")]
    [InlineData("StageBatchRows over 200000")]
    [InlineData("ApplyCommandTimeoutSeconds 29")]
    [InlineData("cell cap over 1")]
    [InlineData("structural cap negative")]
    [InlineData("negative ReloadEpoch")]
    [InlineData("bad audit day")]
    [InlineData("audit hour 24")]
    [InlineData("StaleStageHours 0")]
    [InlineData("StaleReleaseWarnHours 0")]
    public void A_configuration_that_cannot_work_is_refused(string problem)
    {
        Action<EurostatSettings> tweak = problem switch
        {
            "unknown dataset" => s => s.EnabledDatasets.Add("nrg_xx_gasm"),
            "duplicate dataset" => s => s.EnabledDatasets.Add(" NRG_CB_GASM "),
            "unknown AllowOlderReleaseFor" => s => s.AllowOlderReleaseFor.Add("nrg_xx"),
            "http BaseUrl" => s => s.BaseUrl = "http://ec.europa.eu/eurostat/api/dissemination/",
            "relative BaseUrl" => s => s.BaseUrl = "eurostat/api/",
            "no connection string" => s => s.ConnectionString = " ",
            "zero HttpTimeoutSeconds" => s => s.HttpTimeoutSeconds = 0,
            "zero ProbeTimeoutSeconds" => s => s.ProbeTimeoutSeconds = 0,
            "zero AsyncRetryDelaySeconds" => s => s.AsyncRetryDelaySeconds = 0,
            "negative AsyncMaxWaitSeconds" => s => s.AsyncMaxWaitSeconds = -1,
            "negative RetryCount" => s => s.RetryCount = -1,
            "MaxBodyMegabytes 0" => s => s.MaxBodyMegabytes = 0,
            "MaxBodyMegabytes over the ceiling" => s => s.MaxBodyMegabytes = EurostatSettings.MaxBodyMegabytesCeiling + 1,
            "StageBatchRows 0" => s => s.StageBatchRows = 0,
            "StageBatchRows over 200000" => s => s.StageBatchRows = 200_001,
            "ApplyCommandTimeoutSeconds 29" => s => s.ApplyCommandTimeoutSeconds = 29,
            "cell cap over 1" => s => s.MaxCellWithdrawFraction = 1.01m,
            "structural cap negative" => s => s.MaxStructuralWithdrawFraction = -0.01m,
            "negative ReloadEpoch" => s => s.ReloadEpoch = -1,
            "bad audit day" => s => s.AuditDayOfWeek = "Caturday",
            "audit hour 24" => s => s.AuditHourCentral = 24,
            "StaleStageHours 0" => s => s.StaleStageHours = 0,
            _ => s => s.StaleReleaseWarnHours = 0
        };

        Assert.Empty(TestSupport.Settings().Validate());
        Assert.NotEmpty(TestSupport.Settings(tweak).Validate());
    }

    [Theory]
    [InlineData("Saturday", DayOfWeek.Saturday)]
    [InlineData(" saturday ", DayOfWeek.Saturday)]
    [InlineData("Sunday", DayOfWeek.Sunday)]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    public void AuditDayOfWeek_binds_a_day_name_or_turns_the_audit_off(string? text, DayOfWeek? day)
    {
        var s = TestSupport.Settings(x => x.AuditDayOfWeek = text);
        Assert.Equal(day, s.AuditDay);
        Assert.Empty(s.Validate());
    }

    [Fact]
    public void Shipped_settings_raise_no_startup_warning()
    {
        var log = new ListLogger();
        EurostatModule.WarnAboutConfiguration(Bind(Shipped()), log);
        Assert.Empty(log.At(LogLevel.Warning));
    }

    [Theory]
    [InlineData("budget", "budgets are inconsistent")]
    [InlineData("concurrency", "is ignored")]
    [InlineData("http timeout", "below ~60 s")]
    [InlineData("audit off", "AuditDayOfWeek is off")]
    [InlineData("raised caps", "caps are raised")]
    [InlineData("structural cap too low", "below ~0.04")]
    [InlineData("older release allowed", "AllowOlderReleaseFor=[nrg_cb_pem]")]
    public void Risky_configurations_warn_at_startup(string risk, string says)
    {
        var s = Bind(Shipped());
        switch (risk)
        {
            case "budget": s.WorkUnitTimeoutSeconds = 3000; break;
            case "concurrency": s.MaxConcurrentWorkUnits = 4; break;
            case "http timeout": s.HttpTimeoutSeconds = 59; break;
            case "audit off": s.AuditDayOfWeek = null; break;
            case "raised caps": s.MaxCellWithdrawFraction = 0.05m; break;
            case "structural cap too low": s.MaxStructuralWithdrawFraction = 0.03m; break;
            default: s.AllowOlderReleaseFor.Add("nrg_cb_pem"); break;
        }

        var log = new ListLogger();
        EurostatModule.WarnAboutConfiguration(s, log);
        Assert.Contains(log.At(LogLevel.Warning), w => w.Contains(says));
    }

    // ---- the HTTP retry policy ----------------------------------------------------------------------

    private static async Task<(int Calls, Exception? Error)> Execute(Func<CancellationToken, Task<HttpResponseMessage>> attempt,
        int retryCount = 3, int timeoutSeconds = 30)
    {
        var calls = 0;
        var policy = EurostatHttp.Build(retryCount, 0, timeoutSeconds, NullLogger.Instance, "test");
        try
        {
            await policy.ExecuteAsync(ct => { calls++; return attempt(ct); }, CancellationToken.None);
            return (calls, null);
        }
        catch (Exception ex)
        {
            return (calls, ex);
        }
    }

    [Theory]
    [InlineData(408, 4)]
    [InlineData(500, 4)]
    [InlineData(502, 4)]
    [InlineData(503, 4)]
    [InlineData(504, 4)]
    [InlineData(200, 1)]
    [InlineData(301, 1)]
    [InlineData(400, 1)]
    [InlineData(401, 1)]
    [InlineData(403, 1)]
    [InlineData(404, 1)]
    [InlineData(407, 1)]
    [InlineData(413, 1)]   // the reader's own async loop resends a 413, never the policy
    [InlineData(429, 1)]   // fair use: never retried on a seconds scale
    [InlineData(501, 1)]
    public async Task The_policy_retries_408_and_5xx_gateway_statuses_only(int status, int calls)
    {
        var (n, error) = await Execute(_ => Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)status)));
        Assert.Null(error);
        Assert.Equal(calls, n);
    }

    [Fact]
    public async Task The_policy_retries_transport_faults_but_not_an_oversized_body()
    {
        var (n, error) = await Execute(_ => throw new HttpRequestException("No such host is known."));
        Assert.Equal(4, n);
        Assert.IsType<HttpRequestException>(error);

        (n, error) = await Execute(_ => throw new EurostatBodyTooLargeException("over the cap"));
        Assert.Equal(1, n);
        Assert.IsType<EurostatBodyTooLargeException>(error);
    }

    [Fact]
    public async Task The_timeout_is_per_attempt_and_is_itself_retried()
    {
        var (n, error) = await Execute(async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }, retryCount: 1, timeoutSeconds: 1);

        Assert.Equal(2, n);
        Assert.IsType<TimeoutRejectedException>(error);
        Assert.True(EurostatHttp.IsTransport(error!));
    }

    [Fact]
    public void Backoff_is_exponential_from_RetryDelayMs()
    {
        Assert.Equal(new[] { 5.0, 10.0, 20.0 }, Enumerable.Range(1, 3).Select(a => EurostatHttp.Backoff(a, 5000).TotalSeconds));
    }

    [Theory]
    [InlineData(200, null, "Ok")]
    [InlineData(413, "ASYNCHRONOUS_RESPONSE. Your request...", "AsyncResend")]
    [InlineData(413, null, "AsyncResend")]
    [InlineData(413, " extraction_too_big: 6M cells", "ExtractionTooBig")]
    [InlineData(401, null, "RunStop")]
    [InlineData(403, null, "RunStop")]
    [InlineData(407, null, "RunStop")]
    [InlineData(429, null, "RunStop")]
    [InlineData(408, null, "Transient")]
    [InlineData(500, null, "Transient")]
    [InlineData(599, null, "Transient")]
    [InlineData(400, null, "Deterministic")]
    [InlineData(404, null, "Deterministic")]
    [InlineData(302, null, "Deterministic")]
    [InlineData(0, null, "Deterministic")]   // an error body with no status
    public void Classification_is_the_status_matrix(int status, string? label, string action)
    {
        Assert.Equal(action, EurostatHttp.Classify(status, label).ToString());
    }

    [Fact]
    public void Quoted_vendor_text_is_one_redacted_line_of_at_most_300_characters()
    {
        var quoted = EurostatHttp.Quote("line one\r\nline two password=hunter2 " + new string('x', 400));
        Assert.DoesNotContain("\n", quoted);
        Assert.DoesNotContain("hunter2", quoted);
        Assert.True(quoted.Length <= 303);
    }

    // ---- the module, wired through DI ---------------------------------------------------------------

    private sealed class Wired
    {
        public List<string> Events { get; } = new();
        public RoutedHandler Http { get; }
        public FakeWriterFactory Writers { get; }
        public FakeLoadLog LoadLog { get; }
        public FakeDatasetState State { get; } = new();
        public ServiceProvider Services { get; }
        public Dictionary<string, JsonStat> Bodies { get; } = new();

        public Wired(Dictionary<string, string?>? overrides = null, bool substituteWriterFactory = true, bool routePrimary = true)
        {
            Http = new RoutedHandler(Events);
            Writers = new FakeWriterFactory(Events);
            LoadLog = new FakeLoadLog(Events);

            var settings = new Dictionary<string, string?>
            {
                ["Loaders:Eurostat:ConnectionString"] = "Server=unit-test-no-such-host;Database=Eurostat;Integrated Security=SSPI;",
                ["Loaders:Eurostat:RetryDelayMs"] = "0",
                ["Loaders:Eurostat:ValidateAfterRun"] = "false"
            };
            foreach (var kv in overrides ?? new()) settings[kv.Key] = kv.Value;
            var config = Shipped(settings);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(config);
            // Eurostat has no secret: the SEE_DB store must never be asked (and never reach a server).
            services.AddSingleton<DataLoader.Core.Configuration.ISeeDbParamStore>(new NoSeeDbStore());
            if (substituteWriterFactory) services.AddSingleton<IStagedScopeWriterFactory>(Writers);
            new EurostatModule().RegisterServices(services, config);
            services.AddSingleton<IEurostatDatasetState>(State);
            services.AddSingleton<ILoadLogRepository>(LoadLog);
            if (routePrimary)
            {
                services.AddHttpClient(EurostatHttp.ProbeClientName).ConfigurePrimaryHttpMessageHandler(() => Http);
                services.AddHttpClient(EurostatHttp.DataClientName).ConfigurePrimaryHttpMessageHandler(() => Http);
            }
            Services = services.BuildServiceProvider();

            foreach (var d in EurostatDescriptors.All)
            {
                var body = new JsonStat(d);
                Bodies[d.Code] = body;
                var dataflow = body.Dataflow();
                var json = body.Build();
                Http.Route(Urls.Dataflow(d.Code), () => R.Xml(dataflow));
                Http.Route(Urls.Data(d.Code), () => R.Json(json));
            }
        }

        public Task<LoaderRunResult> RunAsync() => new EurostatModule().RunAsync(Services, PipelineRig.Context(PipelineRig.Weekday, PipelineRig.Weekday));
    }

    [Fact]
    public async Task The_registered_module_probes_then_loads_in_run_order_one_unit_at_a_time()
    {
        var reversed = new Dictionary<string, string?>();
        var order = new[] { "nrg_te_gasm", "nrg_ti_gasm", "nrg_cb_pem", "nrg_cb_gasm", "nrg_chdd_m" };
        for (var i = 0; i < order.Length; i++) reversed[$"Loaders:Eurostat:EnabledDatasets:{i}"] = order[i];
        var wired = new Wired(reversed);

        var result = await wired.RunAsync();

        Assert.True(result.Success, result.ErrorMessage);
        var runOrder = Enumerable.Reverse(order).ToArray();
        Assert.Equal(runOrder.Select(c => $"GET dataflow {c}")
                .Concat(runOrder.Select(c => $"GET data {c}")),
            wired.Events.Where(e => e.StartsWith("GET ", StringComparison.Ordinal)));
        // Each unit finishes (apply + load log) before the next one's GET.
        foreach (var (current, next) in runOrder.Zip(runOrder.Skip(1)))
            Assert.True(wired.Events.IndexOf($"apply arm.{current}") < wired.Events.IndexOf($"GET data {next}"));
        Assert.Equal(5, result.WorkUnitsSucceeded);
        Assert.Empty(wired.Http.Unrouted);
    }

    [Fact]
    public async Task The_registered_client_retries_a_503_RetryCount_times_and_fails_only_that_dataset()
    {
        var wired = new Wired();
        wired.Http.Reroute(Urls.Data("nrg_cb_pem"), () => R.Body(503, "Service Unavailable", "text/plain"));

        var result = await wired.RunAsync();

        Assert.Equal(4, wired.Http.Count(Urls.Data("nrg_cb_pem")));   // the first attempt + RetryCount 3
        Assert.Equal(1, result.WorkUnitsFailed);
        Assert.Equal(4, result.WorkUnitsSucceeded);
        Assert.Contains("Transient", Assert.Single(wired.LoadLog.Failed).Message);
    }

    [Fact]
    public async Task The_registered_probe_client_retries_then_the_fallback_gives_the_token()
    {
        var wired = new Wired();
        wired.Http.Reroute(Urls.Dataflow("nrg_chdd_m"), () => R.Body(502, "Bad Gateway", "text/plain"));
        var fallback = wired.Bodies["nrg_chdd_m"].Build();   // a JSON-stat body carrying the same token
        wired.Http.Route(Urls.Fallback("nrg_chdd_m"), () => R.Json(fallback));

        var result = await wired.RunAsync();

        Assert.Equal(4, wired.Http.Count(Urls.Dataflow("nrg_chdd_m")));
        Assert.Equal(1, wired.Http.Count(Urls.Fallback("nrg_chdd_m")));
        Assert.True(result.Success, result.ErrorMessage);
    }

    [Fact]
    public async Task The_registered_client_never_retries_a_429_and_the_run_stops()
    {
        var wired = new Wired();
        wired.Http.Reroute(Urls.Data("nrg_chdd_m"), () => R.Error(429, 429, "fair use"));

        var result = await wired.RunAsync();

        Assert.Equal(1, wired.Http.Count(Urls.Data("nrg_chdd_m")));
        Assert.Single(wired.LoadLog.Begun);
        Assert.False(result.Success);
        Assert.Contains("Run STOPPED", result.ErrorMessage);
    }

    [Fact]
    public async Task An_invalid_configuration_fails_the_run_before_any_request()
    {
        var wired = new Wired(new Dictionary<string, string?> { ["Loaders:Eurostat:EnabledDatasets:5"] = "nrg_xx_gasm" });

        var result = await wired.RunAsync();

        Assert.False(result.Success);
        Assert.Contains("nrg_xx_gasm", result.ErrorMessage);
        Assert.Empty(wired.Http.Requests);
        Assert.Empty(wired.LoadLog.Begun);
    }

    [Fact]
    public void Registration_keeps_a_substituted_writer_factory_and_sizes_each_writer()
    {
        var wired = new Wired();
        Assert.Same(wired.Writers, wired.Services.GetRequiredService<IStagedScopeWriterFactory>());
        wired.Services.GetRequiredService<EurostatPipeline>();

        Assert.Equal(5, wired.Writers.Writers.Count);
        foreach (var d in EurostatDescriptors.All)
        {
            var options = wired.Writers.For(d).Options!;
            Assert.Equal(d.IsLarge ? 300 : 120, options.DiscardCommandTimeoutSeconds);
            Assert.Equal(900, options.ApplyCommandTimeoutSeconds);
            Assert.Equal(24, options.StaleStageHours);
            Assert.Same(d.StagedTable, wired.Writers.For(d).Table);
        }
        Assert.True(EurostatDescriptors.TiGasm.IsLarge && EurostatDescriptors.TeGasm.IsLarge);
        Assert.False(EurostatDescriptors.CbGasm.IsLarge || EurostatDescriptors.CbPem.IsLarge || EurostatDescriptors.ChddM.IsLarge);
    }

    [Fact]
    public void Without_a_substitute_the_module_registers_the_shared_Core_writer_factory()
    {
        var wired = new Wired(substituteWriterFactory: false);
        Assert.IsType<StagedScopeWriterFactory>(wired.Services.GetRequiredService<IStagedScopeWriterFactory>());
        Assert.Single(wired.Services.GetServices<IStagedScopeWriterFactory>());
    }

    [Theory]
    [InlineData("Eurostat.Probe")]
    [InlineData("Eurostat.Data")]
    public void Each_client_is_retry_then_buffering_over_a_handler_that_never_follows_redirects(string name)
    {
        var wired = new Wired(routePrimary: false);
        var chain = new List<HttpMessageHandler>();
        for (HttpMessageHandler? h = wired.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name); h is not null;
             h = (h as DelegatingHandler)?.InnerHandler)
            chain.Add(h);

        var names = chain.Select(h => h.GetType().Name).ToList();
        var policy = names.IndexOf("PolicyHttpMessageHandler");
        var buffering = names.IndexOf(nameof(EurostatBufferingHandler));
        Assert.True(policy >= 0 && buffering > policy, "the body must be read INSIDE each attempt: " + string.Join(" > ", names));
        Assert.DoesNotContain(names, n => n.Contains("Logging", StringComparison.Ordinal));   // URLs and bodies never logged by the factory

        var primary = Assert.IsType<HttpClientHandler>(chain[^1]);
        Assert.False(primary.AllowAutoRedirect);

        var client = wired.Services.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);                               // D7: the budget is per attempt
        Assert.Contains("ARM-DataLoaderPlatform", client.DefaultRequestHeaders.UserAgent.ToString());
    }

    [Fact]
    public async Task A_body_dropped_mid_copy_is_retried_by_the_registered_client_and_then_fails_only_its_dataset()
    {
        var wired = new Wired();
        var bytes = System.Text.Encoding.UTF8.GetBytes(wired.Bodies["nrg_cb_gasm"].Build());
        wired.Http.Reroute(Urls.Data("nrg_cb_gasm"), () => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ShortContent(bytes[..100], bytes.Length)
        });

        var result = await wired.RunAsync();

        Assert.Equal(4, wired.Http.Count(Urls.Data("nrg_cb_gasm")));
        Assert.Equal(1, result.WorkUnitsFailed);
        Assert.Contains("could not be read completely", Assert.Single(wired.LoadLog.Failed).Message);
        Assert.Empty(wired.Writers.For(EurostatDescriptors.CbGasm).Sessions);
    }

    [Fact]
    public async Task A_stalled_body_is_bounded_by_the_per_attempt_timeout_and_retried()
    {
        var wired = new Wired(new Dictionary<string, string?>
        {
            ["Loaders:Eurostat:HttpTimeoutSeconds"] = "1",
            ["Loaders:Eurostat:RetryCount"] = "1"
        });
        wired.Http.Reroute(Urls.Data("nrg_cb_pem"), () => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StallingContent() });

        var started = DateTime.UtcNow;
        var result = await wired.RunAsync();

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20), "a stalled body must not wait for WorkUnitTimeoutSeconds");
        Assert.Equal(2, wired.Http.Count(Urls.Data("nrg_cb_pem")));
        Assert.Contains("per attempt", Assert.Single(wired.LoadLog.Failed).Message);
        Assert.Equal(1, result.WorkUnitsFailed);
    }

    [Fact]
    public void Token_lag_flags_only_datasets_behind_a_release_older_than_the_horizon()
    {
        var published = new EurostatReleaseToken(DateTimeOffset.Parse("2026-12-16T11:00:00+01:00"), DateTimeOffset.Parse("2026-12-16T23:00:00+01:00"));
        var probes = new[]
        {
            new EurostatProbeResult { DatasetCode = "nrg_chdd_m", Token = published },
            new EurostatProbeResult { DatasetCode = "nrg_cb_gasm", Token = published },
            new EurostatProbeResult { DatasetCode = "nrg_cb_pem", Token = published },
            EurostatProbeResult.Failed("nrg_ti_gasm", "both failed"),
            new EurostatProbeResult { DatasetCode = "nrg_te_gasm", Token = published }
        };
        var loaded = new Dictionary<string, EurostatReleaseToken>(StringComparer.OrdinalIgnoreCase)
        {
            ["nrg_chdd_m"] = published,                                          // current
            ["nrg_cb_gasm"] = published with { UpdateStructure = published.UpdateStructure!.Value.AddHours(-12) },   // structure behind
            ["nrg_cb_pem"] = published with { UpdateStructure = null }           // structure unknown
            // te: never loaded
        };

        // The lag runs from the NEWER instant (UPDATE_STRUCTURE 22:00Z): 29 h later is inside the horizon.
        var structureUtc = published.UpdateStructure!.Value.UtcDateTime;
        Assert.Empty(EurostatLoadValidator.TokenLagFindings(probes, loaded, structureUtc.AddHours(29), 30));

        var findings = EurostatLoadValidator.TokenLagFindings(probes, loaded, structureUtc.AddHours(31), 30);
        Assert.Equal(new[] { "nrg_cb_gasm", "nrg_cb_pem", "nrg_te_gasm" }, findings.Select(f => f[..f.IndexOf(':')]));
        Assert.Contains("no release", findings[2]);
    }

    [Fact]
    public void The_module_identifies_itself_as_Eurostat()
    {
        var module = new EurostatModule();
        Assert.Equal("Eurostat", module.LoaderId);
        Assert.False(string.IsNullOrWhiteSpace(module.DisplayName));
    }
}

/// <summary>A SEE_DB store that fails the test if anything asks it: the Eurostat settings hold no secret.</summary>
internal sealed class NoSeeDbStore : DataLoader.Core.Configuration.ISeeDbParamStore
{
    public string? GetParam(string loaderName, string paramName) =>
        throw new InvalidOperationException($"SEE_DB lookup of {loaderName}:{paramName}; Eurostat has no secret");
}
