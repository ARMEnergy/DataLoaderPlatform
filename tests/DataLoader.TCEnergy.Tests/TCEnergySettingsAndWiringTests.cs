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

namespace DataLoader.TCEnergy.Tests;

/// <summary>
/// Settings (design §11), the timeout budgets (the EIA lesson), the retry policy and status classification
/// (§4), and the module's registration driven end to end through the real <c>IHttpClientFactory</c> pipeline
/// (retry → per-attempt timeout → body buffering) over a routed transport, fake writers, a fake load log,
/// a fake ETag source and a fake load history. Nothing opens a connection or a socket.
/// </summary>
public class TCEnergySettingsAndWiringTests
{
    private static readonly DateTime At1105 = new(2026, 12, 16, 11, 5, 0);

    private static IConfiguration Shipped(IDictionary<string, string?>? overrides = null)
    {
        var builder = new ConfigurationBuilder().AddJsonFile(Kit.AppSettings);
        if (overrides is not null) builder.AddInMemoryCollection(overrides);
        return builder.Build();
    }

    private static TCEnergySettings Bind(IConfiguration config)
    {
        var settings = new TCEnergySettings();
        config.GetSection("Loaders:TCEnergy").Bind(settings);
        return settings;
    }

    // ---- the shipped configuration ----------------------------------------------------------------------

    [Fact]
    public void Shipped_settings_are_the_design_table_and_validate()
    {
        var s = Bind(Shipped());

        Assert.Empty(s.Validate());
        Assert.Contains("Database=TCEnergy", s.ConnectionString);
        Assert.Contains("Integrated Security=SSPI", s.ConnectionString);
        Assert.DoesNotContain("Password", s.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SEE_DB", s.ConnectionString);
        Assert.Equal(Urls.Aws, s.AwsBaseUrl);
        Assert.Equal(Urls.Web, s.WebBaseUrl);
        Assert.Equal(new[] { "gdsr", "dop", "dop-history", "chart" }, s.EnabledEndpoints);
        Assert.Equal("ARM-DataLoaderPlatform", s.UserAgent);
        Assert.Equal((60, 3, 5000), (s.HttpTimeoutSeconds, s.RetryCount, s.RetryDelayMs));
        Assert.Equal((10, 10), (s.DaysBack, s.SettledAfterDays));
        Assert.Equal(Kit.D("2021-09-10"), s.GdsrHistoryStart);
        Assert.Equal((true, 100), (s.FillSettledZone, s.FillMaxUnitsPerRun));
        Assert.Empty(s.GdsrKnownMissingDays);
        Assert.Equal(11, s.DopHistoryHourCentral);
        Assert.Equal(new[] { 7, 13, 19 }, s.ChartReadHoursCentral);
        Assert.Equal((45, false), (s.ChartMinPastDays, s.ChartAllowHorizonShrink));
        Assert.Equal((2, 600), (s.MaxConcurrentWorkUnits, s.WorkUnitTimeoutSeconds));
        Assert.Equal((120, 10_000, 24), (s.ApplyCommandTimeoutSeconds, s.StageBatchRows, s.StaleStageHours));
        Assert.Equal((true, 120), (s.ValidateAfterRun, s.ValidationCommandTimeoutSeconds));
        Assert.Equal(262_144, s.MaxBytesFor(TCEnergyEndpoints.Gdsr));
        Assert.Equal(65_536, s.MaxBytesFor(TCEnergyEndpoints.Dop));
        Assert.Equal(20_971_520, s.MaxBytesFor(TCEnergyEndpoints.DopHistory));
        Assert.Equal(5_242_880, s.MaxBytesFor(TCEnergyEndpoints.Chart));
    }

    /// <summary>Deployed 2026-12-18 (design §11): enabled, watched at 2 h (15-minute cadence), run deadline 30 min.</summary>
    [Fact]
    public void TCEnergy_is_switched_on_under_Platform_with_the_design_values()
    {
        var config = Shipped();
        Assert.Contains("TCEnergy", config.GetSection("Platform:EnabledLoaders").Get<string[]>() ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(2, config.GetValue<int>("Platform:Watchdog:Loaders:TCEnergy:MaxGapHours"));
        Assert.Equal(30, config.GetValue<int>("Platform:RunDeadlineMinutes:TCEnergy"));
    }

    [Fact]
    public void Each_body_cap_is_at_least_20_times_the_largest_captured_body()
    {
        var s = Bind(Shipped());
        var gdsr = Kit.GdsrFixtures().Max(f => Kit.Fixture(f.File).Length);
        Assert.True(s.MaxBytesFor(TCEnergyEndpoints.Gdsr) >= 20L * gdsr, $"gdsr {gdsr}");
        Assert.True(s.MaxBytesFor(TCEnergyEndpoints.Dop) >= 20L * Kit.Fixture("dop/dop_norn.json").Length);
        Assert.True(s.MaxBytesFor(TCEnergyEndpoints.DopHistory) >= 20L * Kit.Fixture(Res.HistoryFile).Length);
        Assert.True(s.MaxBytesFor(TCEnergyEndpoints.Chart) >= 20L * Kit.Fixture("chart/chart_20261216T1925Z.csv.gz").Length);

        var defaults = new TCEnergySettings();   // an unset cap falls back to the descriptor's default
        Assert.All(TCEnergyEndpoints.All, e => Assert.Equal(s.MaxBytesFor(e), defaults.MaxBytesFor(e)));
    }

    [Fact]
    public void Class_default_lists_are_empty_so_the_binder_cannot_double_them()
    {
        var s = new TCEnergySettings();
        Assert.Empty(s.EnabledEndpoints);
        Assert.Empty(s.ChartReadHoursCentral);
        Assert.Empty(s.GdsrKnownMissingDays);
        Assert.Empty(s.MaxResponseBytes);
        Assert.Contains("EnabledEndpoints is empty", s.Validate());

        var shipped = Bind(Shipped());
        Assert.Equal(4, shipped.EnabledEndpoints.Count);
        Assert.Equal(3, shipped.ChartReadHoursCentral.Count);
    }

    [Theory]
    [InlineData("no endpoints")]
    [InlineData("unknown endpoint")]
    [InlineData("duplicate endpoint")]
    [InlineData("no chart hours")]
    [InlineData("chart hour 24")]
    [InlineData("http aws")]
    [InlineData("relative web")]
    [InlineData("no connection string")]
    [InlineData("no user agent")]
    [InlineData("HttpTimeoutSeconds 0")]
    [InlineData("RetryCount -1")]
    [InlineData("DaysBack -1")]
    [InlineData("SettledAfterDays -1")]
    [InlineData("FillMaxUnitsPerRun -1")]
    [InlineData("history before the vendor")]
    [InlineData("DopHistoryHourCentral 24")]
    [InlineData("ChartMinPastDays -1")]
    [InlineData("StageBatchRows 0")]
    [InlineData("StageBatchRows 100001")]
    [InlineData("StaleStageHours 0")]
    [InlineData("ApplyCommandTimeoutSeconds 29")]
    [InlineData("cap for an unknown endpoint")]
    [InlineData("cap below 1024")]
    public void A_configuration_that_cannot_work_is_refused(string problem)
    {
        Action<TCEnergySettings> tweak = problem switch
        {
            "no endpoints" => s => s.EnabledEndpoints.Clear(),
            "unknown endpoint" => s => s.EnabledEndpoints.Add("imperial"),
            "duplicate endpoint" => s => s.EnabledEndpoints.Add(" GDSR "),
            "no chart hours" => s => s.ChartReadHoursCentral.Clear(),
            "chart hour 24" => s => s.ChartReadHoursCentral.Add(24),
            "http aws" => s => s.AwsBaseUrl = "http://f51561ras5.execute-api.us-west-2.amazonaws.com/production/",
            "relative web" => s => s.WebBaseUrl = "alberta/dashboard/",
            "no connection string" => s => s.ConnectionString = " ",
            "no user agent" => s => s.UserAgent = "",
            "HttpTimeoutSeconds 0" => s => s.HttpTimeoutSeconds = 0,
            "RetryCount -1" => s => s.RetryCount = -1,
            "DaysBack -1" => s => s.DaysBack = -1,
            "SettledAfterDays -1" => s => s.SettledAfterDays = -1,
            "FillMaxUnitsPerRun -1" => s => s.FillMaxUnitsPerRun = -1,
            "history before the vendor" => s => s.GdsrHistoryStart = Kit.D("2021-09-09"),
            "DopHistoryHourCentral 24" => s => s.DopHistoryHourCentral = 24,
            "ChartMinPastDays -1" => s => s.ChartMinPastDays = -1,
            "StageBatchRows 0" => s => s.StageBatchRows = 0,
            "StageBatchRows 100001" => s => s.StageBatchRows = 100_001,
            "StaleStageHours 0" => s => s.StaleStageHours = 0,
            "ApplyCommandTimeoutSeconds 29" => s => s.ApplyCommandTimeoutSeconds = 29,
            "cap for an unknown endpoint" => s => s.MaxResponseBytes["imperial"] = 1_000_000,
            _ => s => s.MaxResponseBytes["gdsr"] = 1023
        };

        Assert.Empty(Kit.Settings().Validate());
        Assert.NotEmpty(Kit.Settings(tweak).Validate());
    }

    [Fact]
    public void Chart_hours_are_only_required_when_the_chart_is_enabled()
    {
        var s = Kit.Settings(x => { x.EnabledEndpoints.Remove("chart"); x.ChartReadHoursCentral.Clear(); });
        Assert.Empty(s.Validate());
    }

    // ---- budgets (the EIA lesson) ----------------------------------------------------------------------

    [Fact]
    public void The_shipped_unit_budget_stays_below_WorkUnitTimeoutSeconds()
    {
        var s = Bind(Shipped());

        // One logical request: (3 + 1) x 60 s attempts + 5 + 10 + 20 s backoff.
        Assert.Equal(275, TCEnergyHttp.WorstCaseSeconds(s.RetryCount, s.HttpTimeoutSeconds, s.RetryDelayMs));
        Assert.Equal(new[] { 5.0, 10.0, 20.0 }, Enumerable.Range(1, 3).Select(a => TCEnergyHttp.Backoff(a, s.RetryDelayMs).TotalSeconds));

        // The design's sum (§11): attempts + backoff + apply = 395 s < 600 s.
        Assert.Equal(395, (s.RetryCount + 1) * s.HttpTimeoutSeconds + 35 + s.ApplyCommandTimeoutSeconds);
        // The code's own budget adds the stage allowance on top, and still fits.
        Assert.Equal(430, s.UnitBudgetSeconds);
        Assert.True(s.UnitBudgetSeconds < s.WorkUnitTimeoutSeconds);
        // The fetch phase's deadline outlasts every retry, so a vendor error is named, never "timed out".
        Assert.Equal(445, s.FetchBudgetSeconds);
        Assert.True(s.FetchBudgetSeconds >= TCEnergyHttp.WorstCaseSeconds(s.RetryCount, s.HttpTimeoutSeconds, s.RetryDelayMs));
    }

    [Fact]
    public void Shipped_settings_raise_no_startup_warning()
    {
        var log = new ListLogger();
        TCEnergyModule.WarnAboutConfiguration(Bind(Shipped()), log);
        Assert.Empty(log.At(LogLevel.Warning));
    }

    [Theory]
    [InlineData("budget", "budgets are inconsistent")]
    [InlineData("floors", "below the GDSR floors")]
    [InlineData("settled above days back", "exceeds DaysBack")]
    [InlineData("fill off", "fill is OFF")]
    [InlineData("short chart", "is below 40")]
    [InlineData("horizon shrink", "ChartAllowHorizonShrink=true")]
    [InlineData("concurrency", "fair use")]
    [InlineData("apply ceiling", "is not below WorkUnitTimeoutSeconds")]
    public void Risky_configurations_warn_at_startup(string risk, string says)
    {
        var s = Bind(Shipped());
        switch (risk)
        {
            case "budget": s.WorkUnitTimeoutSeconds = 400; break;
            case "floors": s.SettledAfterDays = 1; break;
            case "settled above days back": s.SettledAfterDays = 12; break;
            case "fill off": s.FillSettledZone = false; break;
            case "short chart": s.ChartMinPastDays = 39; break;
            case "horizon shrink": s.ChartAllowHorizonShrink = true; break;
            case "concurrency": s.MaxConcurrentWorkUnits = 5; break;
            default: s.ApplyCommandTimeoutSeconds = 600; break;
        }

        var log = new ListLogger();
        TCEnergyModule.WarnAboutConfiguration(s, log);
        Assert.Contains(log.At(LogLevel.Warning), w => w.Contains(says));
    }

    // ---- the retry policy (§4) ------------------------------------------------------------------------

    private static async Task<(int Calls, Exception? Error)> Execute(
        Func<CancellationToken, Task<HttpResponseMessage>> attempt, int retryCount = 3, int timeoutSeconds = 30, bool noRetryOn502 = false)
    {
        var calls = 0;
        var policy = TCEnergyHttp.Build(retryCount, 0, timeoutSeconds, NullLogger.Instance, "test");
        try
        {
            await policy.ExecuteAsync(async ct =>
            {
                calls++;
                var response = await attempt(ct);
                var request = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/");
                if (noRetryOn502) request.Options.Set(TCEnergyHttp.NoRetryOn502Option, true);
                response.RequestMessage = request;
                return response;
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
    [InlineData(500, 1)]   // the GDSR "not yet" is a deterministic 500
    [InlineData(501, 1)]
    [InlineData(505, 1)]
    [InlineData(200, 1)]
    [InlineData(301, 1)]
    [InlineData(304, 1)]
    [InlineData(400, 1)]
    [InlineData(401, 1)]
    [InlineData(403, 1)]
    [InlineData(404, 1)]
    [InlineData(407, 1)]
    [InlineData(429, 1)]   // fair use: stop, never retry
    public async Task The_policy_retries_408_502_503_504_only(int status, int calls)
    {
        var (n, error) = await Execute(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)));
        Assert.Null(error);
        Assert.Equal(calls, n);
    }

    [Fact]
    public async Task A_502_on_a_request_flagged_NoRetryOn502_is_answered_once_while_503_still_retries()
    {
        Assert.Equal(1, (await Execute(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)), noRetryOn502: true)).Calls);
        Assert.Equal(4, (await Execute(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)), noRetryOn502: true)).Calls);
        Assert.Equal(4, (await Execute(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)), noRetryOn502: false)).Calls);
    }

    [Fact]
    public async Task The_policy_retries_transport_faults_but_not_an_oversized_body()
    {
        var (n, error) = await Execute(_ => throw new HttpRequestException("No such host is known."));
        Assert.Equal(4, n);
        Assert.IsType<HttpRequestException>(error);
        Assert.True(TCEnergyHttp.IsTransport(error!));

        (n, error) = await Execute(_ => throw new TCEnergyBodyTooLargeException("over the cap"));
        Assert.Equal(1, n);
        Assert.IsType<TCEnergyBodyTooLargeException>(error);
        Assert.False(TCEnergyHttp.IsTransport(error!));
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
        Assert.True(TCEnergyHttp.IsTransport(error!));
    }

    [Theory]
    [InlineData(200, "Ok")]
    [InlineData(204, "Ok")]
    [InlineData(401, "RunStop")]
    [InlineData(403, "RunStop")]
    [InlineData(407, "RunStop")]
    [InlineData(429, "RunStop")]
    [InlineData(404, "EndpointStop")]
    [InlineData(408, "Transient")]
    [InlineData(500, "Transient")]
    [InlineData(502, "Transient")]
    [InlineData(599, "Transient")]
    [InlineData(400, "Deterministic")]
    [InlineData(410, "Deterministic")]
    [InlineData(301, "Deterministic")]
    [InlineData(304, "Deterministic")]
    public void Classification_is_the_status_matrix(int status, string action)
    {
        Assert.Equal(action, TCEnergyHttp.Classify(status).ToString());
    }

    [Fact]
    public void StatusFailure_throws_the_exception_the_matrix_calls_for()
    {
        TCEnergyResponse R(int status, string body = "x", string? location = null) =>
            new(status, Encoding.UTF8.GetBytes(body), "text/plain", Location: location);

        Assert.IsType<TCEnergyRunStopException>(TCEnergyHttp.StatusFailure("w", R(403)));
        Assert.IsType<TCEnergyEndpointStopException>(TCEnergyHttp.StatusFailure("w", R(404)));
        Assert.Contains("Transient", TCEnergyHttp.StatusFailure("w", R(503)).Message);
        Assert.Contains("Redirects are not followed (Location: https://x/)", TCEnergyHttp.StatusFailure("w", R(301, location: "https://x/")).Message);
        Assert.Contains("Deterministic", TCEnergyHttp.StatusFailure("w", R(400)).Message);
        Assert.Equal(typeof(TCEnergyUnitException), TCEnergyHttp.StatusFailure("w", R(400)).GetType());
        Assert.StartsWith("w: HTTP 429: ", TCEnergyHttp.StatusFailure("w", R(429)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Quoted_vendor_text_is_one_redacted_line_of_at_most_300_characters()
    {
        var quoted = TCEnergyHttp.Quote("line one\r\nline two password=hunter2 " + new string('x', 400));
        Assert.DoesNotContain("\n", quoted);
        Assert.DoesNotContain("hunter2", quoted);
        Assert.True(quoted.Length <= 303);
        Assert.EndsWith("...", quoted, StringComparison.Ordinal);

        Assert.Equal("(empty body)", TCEnergyHttp.Describe(ReadOnlyMemory<byte>.Empty));
        Assert.True(TCEnergyHttp.Describe(Encoding.UTF8.GetBytes(new string('y', 5000))).Length <= 303);
    }

    [Theory]
    [InlineData("{\"a\":1}", true)]
    [InlineData("  \r\n\t{", true)]
    [InlineData("\uFEFF{\"message\":\"Success\"}", true)]
    [InlineData("<!DOCTYPE html>", false)]
    [InlineData("[1]", false)]
    [InlineData("   ", false)]
    [InlineData("", false)]
    public void Only_a_body_opening_a_JSON_object_looks_like_JSON(string body, bool json)
    {
        Assert.Equal(json, TCEnergyHttp.LooksLikeJsonObject(Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public void A_UTF8_BOM_is_trimmed_and_nothing_else()
    {
        Assert.Equal(new byte[] { 0x7B }, TCEnergyHttp.TrimBom(new byte[] { 0xEF, 0xBB, 0xBF, 0x7B }).ToArray());
        Assert.Equal(new byte[] { 0xEF, 0xBB }, TCEnergyHttp.TrimBom(new byte[] { 0xEF, 0xBB }).ToArray());
        Assert.Equal(new byte[] { 0x7B }, TCEnergyHttp.TrimBom(new byte[] { 0x7B }).ToArray());
    }

    // ---- the module, wired through DI ------------------------------------------------------------------

    private sealed class Wired
    {
        public List<string> Events { get; } = new();
        public Transport Http { get; }
        public FakeWriterFactory Writers { get; }
        public FakeLoadLog LoadLog { get; }
        public FakeLoadHistory History { get; } = new();
        public FakeEtagSource Etags { get; } = new();
        public ServiceProvider Services { get; }

        public Wired(Dictionary<string, string?>? overrides = null, bool substituteWriterFactory = true, bool routePrimary = true)
        {
            Http = new Transport(Events);
            Writers = new FakeWriterFactory(Events);
            LoadLog = new FakeLoadLog(Events);

            var settings = new Dictionary<string, string?>
            {
                ["Loaders:TCEnergy:ConnectionString"] = "Server=unit-test-no-such-host;Database=TCEnergy;Integrated Security=SSPI;",
                ["Loaders:TCEnergy:RetryDelayMs"] = "0",
                ["Loaders:TCEnergy:ValidateAfterRun"] = "false"
            };
            foreach (var kv in overrides ?? new()) settings[kv.Key] = kv.Value;
            var config = Shipped(settings);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(config);
            // TCEnergy has no secret: the SEE_DB store must never be asked (and never reach a server).
            services.AddSingleton<ISeeDbParamStore>(new NoSeeDbStore());
            if (substituteWriterFactory) services.AddSingleton<IStagedScopeWriterFactory>(Writers);
            new TCEnergyModule().RegisterServices(services, config);
            // The module's SQL-backed seams, replaced (last registration wins).
            services.AddSingleton<ITCEnergyLoadHistory>(History);
            services.AddSingleton<IDopEtagSource>(Etags);
            services.AddSingleton<ILoadLogRepository>(LoadLog);
            if (routePrimary)
            {
                services.AddHttpClient(TCEnergyHttp.AwsClientName).ConfigurePrimaryHttpMessageHandler(() => Http);
                services.AddHttpClient(TCEnergyHttp.WebClientName).ConfigurePrimaryHttpMessageHandler(() => Http);
            }
            Services = services.BuildServiceProvider();

            Http.Fallback = url => url.StartsWith(Urls.Aws + "gdsr?date=", StringComparison.Ordinal)
                ? Res.Gdsr(Kit.D(url[(Urls.Aws.Length + "gdsr?date=".Length)..]))
                : null;
            Http.Route(Urls.Dop, () => Res.Dop());
            Http.Route(Urls.Chart, () => Res.Chart());
            Http.Route(Urls.DopHistory, () => Res.History());
        }

        public Task<LoaderRunResult> RunAsync() => new TCEnergyModule().RunAsync(Services, Kit.Context(At1105, At1105));
    }

    private static readonly DateTime Fresh = Kit.D("2026-12-15");
    private static readonly DateTime Hot = Kit.D("2026-12-13");

    [Fact]
    public async Task The_registered_module_runs_the_shipped_configuration_end_to_end()
    {
        var wired = new Wired();

        var result = await wired.RunAsync();

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(13, result.WorkUnitsSucceeded);   // dop + fresh + 8 hot + settled + chart + history (no load history: no fill)
        Assert.Equal(13, wired.Http.Sent.Count);
        Assert.Empty(wired.Http.Unrouted);
        Assert.All(wired.Http.Sent, r => Assert.Equal("ARM-DataLoaderPlatform", r.UserAgent));
        Assert.Equal(Urls.Dop, wired.Http.Requests[0]);
        Assert.Equal(1, wired.Etags.Reads);
        Assert.Equal(1, wired.History.Reads);
    }

    [Fact]
    public async Task The_registered_client_retries_a_hot_day_503_RetryCount_times_and_fails_only_that_unit()
    {
        var wired = new Wired();
        wired.Http.Route(Urls.Gdsr(Hot), () => Res.Text(503, "Service Unavailable"));

        var result = await wired.RunAsync();

        Assert.Equal(4, wired.Http.Count(Urls.Gdsr(Hot)));
        Assert.Equal((12, 1), (result.WorkUnitsSucceeded, result.WorkUnitsFailed));
        Assert.Contains("Transient", Assert.Single(wired.LoadLog.Failed).Message);
    }

    [Fact]
    public async Task The_registered_client_asks_a_fresh_day_502_once_and_the_run_succeeds()
    {
        var wired = new Wired();
        wired.Http.Route(Urls.Gdsr(Fresh), Res.Gdsr502);

        var result = await wired.RunAsync();

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, wired.Http.Count(Urls.Gdsr(Fresh)));
        Assert.Contains(("gdsr;day=20261215;run=2026121611", 0), wired.LoadLog.Succeeded);
    }

    [Fact]
    public async Task The_registered_client_never_retries_a_429_and_the_run_stops()
    {
        var wired = new Wired(new Dictionary<string, string?> { ["Loaders:TCEnergy:MaxConcurrentWorkUnits"] = "1" });
        wired.Http.Route(Urls.Gdsr(Hot), () => Res.Text(429, "Too Many Requests"));

        var result = await wired.RunAsync();

        Assert.Equal(1, wired.Http.Count(Urls.Gdsr(Hot)));
        Assert.False(result.Success);
        Assert.Contains("Run STOPPED", result.ErrorMessage);
        Assert.DoesNotContain(wired.LoadLog.Begun, k => k.StartsWith("chart", StringComparison.Ordinal) || k.StartsWith("dop-history", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_body_dropped_mid_copy_is_retried_by_the_registered_client_and_then_fails_only_its_unit()
    {
        var wired = new Wired();
        var bytes = GdsrJson.Bytes(Hot);
        wired.Http.Route(Urls.Gdsr(Hot), () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ShortContent(bytes[..100], bytes.Length) });

        var result = await wired.RunAsync();

        Assert.Equal(4, wired.Http.Count(Urls.Gdsr(Hot)));
        Assert.Equal(1, result.WorkUnitsFailed);
        Assert.Contains("could not be read completely", Assert.Single(wired.LoadLog.Failed).Message);
        Assert.DoesNotContain(wired.Writers.Gdsr.Sessions, s => s.Rows.Any(r => (DateTime)r[0]! == Hot));
    }

    [Fact]
    public async Task A_stalled_body_is_bounded_by_the_per_attempt_timeout_and_retried()
    {
        var wired = new Wired(new Dictionary<string, string?>
        {
            ["Loaders:TCEnergy:HttpTimeoutSeconds"] = "1",
            ["Loaders:TCEnergy:RetryCount"] = "1"
        });
        wired.Http.Reroute(Urls.Chart, () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StallingContent() });

        var started = DateTime.UtcNow;
        var result = await wired.RunAsync();

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20), "a stalled body must not wait for WorkUnitTimeoutSeconds");
        Assert.Equal(2, wired.Http.Count(Urls.Chart));
        Assert.Contains("TimeoutRejected", Assert.Single(wired.LoadLog.Failed).Message);
        Assert.Equal(1, result.WorkUnitsFailed);
    }

    [Fact]
    public async Task A_body_over_its_cap_is_refused_once_without_retry()
    {
        var wired = new Wired(new Dictionary<string, string?> { ["Loaders:TCEnergy:MaxResponseBytes:gdsr"] = "1024" });

        var result = await wired.RunAsync();

        Assert.Equal(10, result.WorkUnitsFailed);   // every GDSR body (~3.2 KB) is over 1 KB
        Assert.Equal(10, wired.Http.Requests.Count(u => u.Contains("gdsr?date=")));   // one attempt each
        Assert.All(wired.LoadLog.Failed, f => Assert.Contains("MaxResponseBytes", f.Message));
        Assert.Contains("chart;slot=20261216-07", wired.LoadLog.Completed);   // the other caps are untouched
    }

    [Fact]
    public async Task An_invalid_configuration_fails_the_run_before_any_request()
    {
        var wired = new Wired(new Dictionary<string, string?> { ["Loaders:TCEnergy:EnabledEndpoints:4"] = "imperial" });

        var result = await wired.RunAsync();

        Assert.False(result.Success);
        Assert.Contains("imperial", result.ErrorMessage);
        Assert.Empty(wired.Http.Sent);
        Assert.Empty(wired.LoadLog.Begun);
        Assert.Equal(0, wired.Etags.Reads);
    }

    [Theory]
    [InlineData(TCEnergyHttp.AwsClientName)]
    [InlineData(TCEnergyHttp.WebClientName)]
    public void Each_client_is_retry_then_buffering_over_a_handler_that_never_follows_redirects(string name)
    {
        var wired = new Wired(routePrimary: false);
        var chain = new List<HttpMessageHandler>();
        for (HttpMessageHandler? h = wired.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name); h is not null;
             h = (h as DelegatingHandler)?.InnerHandler)
            chain.Add(h);

        var names = chain.Select(h => h.GetType().Name).ToList();
        var policy = names.IndexOf("PolicyHttpMessageHandler");
        var buffering = names.IndexOf(nameof(TCEnergyBufferingHandler));
        Assert.True(policy >= 0 && buffering > policy, "the body must be read INSIDE each attempt: " + string.Join(" > ", names));
        Assert.DoesNotContain(names, n => n.Contains("Logging", StringComparison.Ordinal));   // no request logging (house hygiene)

        var primary = Assert.IsType<HttpClientHandler>(chain[^1]);
        Assert.False(primary.AllowAutoRedirect);
        Assert.Equal(DecompressionMethods.GZip | DecompressionMethods.Deflate, primary.AutomaticDecompression);

        var client = wired.Services.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);   // the budget is per attempt, inside the policy
        Assert.Equal("ARM-DataLoaderPlatform", client.DefaultRequestHeaders.UserAgent.ToString());
    }

    [Fact]
    public void Registration_keeps_a_substituted_writer_factory_and_sizes_each_writer()
    {
        var wired = new Wired();
        Assert.Same(wired.Writers, wired.Services.GetRequiredService<IStagedScopeWriterFactory>());
        wired.Services.GetRequiredService<TCEnergyPipeline>();

        Assert.Equal(3, wired.Writers.Writers.Count);
        Assert.Same(TCEnergyEndpoints.GdsrTable, wired.Writers.Gdsr.Table);
        Assert.Same(TCEnergyEndpoints.DopTable, wired.Writers.Dop.Table);
        Assert.Same(TCEnergyEndpoints.ChartTable, wired.Writers.Chart.Table);
        foreach (var w in wired.Writers.Writers.Values)
        {
            Assert.Equal((120, 120, 60, 24), (w.Options!.ApplyCommandTimeoutSeconds, w.Options.StageCommandTimeoutSeconds,
                w.Options.DiscardCommandTimeoutSeconds, w.Options.StaleStageHours));
        }
        Assert.All(wired.Writers.ConnectionStrings, c => Assert.Contains("Initial Catalog=TCEnergy", c));   // normalised by Core (ApplyDefaults)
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
        var s = wired.Services.GetRequiredService<IOptions<TCEnergySettings>>().Value;   // NoSeeDbStore throws if asked
        Assert.Empty(s.Validate());

        var module = new TCEnergyModule();
        Assert.Equal("TCEnergy", module.LoaderId);
        Assert.Equal("TCEnergy", TCEnergyModule.Id);
        Assert.False(string.IsNullOrWhiteSpace(module.DisplayName));
    }
}

/// <summary>A SEE_DB store that fails the test if anything asks it: TCEnergy has no secret.</summary>
internal sealed class NoSeeDbStore : ISeeDbParamStore
{
    public string? GetParam(string loaderName, string paramName) =>
        throw new InvalidOperationException($"SEE_DB lookup of {loaderName}:{paramName}; TCEnergy has no secret");
}
