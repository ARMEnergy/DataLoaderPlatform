using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Configuration;
using DataLoader.Misc.Vaisala;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>
/// 🔒 OPT-IN, READ-ONLY tests against the LIVE vendors. Skipped unless <c>VAISALA_LIVE=1</c>, plus
/// <c>VAISALA_3TIER_USER</c>/<c>VAISALA_3TIER_KEY</c> (3TIER cases) and/or <c>VAISALA_XWEATHER_TOKEN</c>
/// (Xweather cases), so a normal <c>dotnet test</c> never leaves the machine:
/// <code>
/// VAISALA_LIVE=1 VAISALA_3TIER_USER=... VAISALA_3TIER_KEY=... VAISALA_XWEATHER_TOKEN=... \
///   dotnet test tests/DataLoader.Misc.Tests/DataLoader.Misc.Tests.csproj -c Release \
///   --filter "FullyQualifiedName~DataLoader.Misc.Tests.Vaisala.LiveVendorTests" --logger "console;verbosity=detailed"
/// </code>
///
/// <para>What is REAL: the module's own <c>RegisterServices</c> wiring (settings + SEE_DB resolver, the named
/// HttpClient with retry → limiter → per-attempt timeout → buffering → the real no-redirect
/// <c>SocketsHttpHandler</c>, RemoveAllLoggers, keyed guard and limiter), <see cref="VaisalaApiClient"/>,
/// <see cref="VaisalaDiscovery"/>, <see cref="VaisalaForecastReader"/> and, for today's unit, the module's
/// whole <c>RunAsync</c>. What is FAKE: <c>core.Param</c> (the credentials come from the environment through
/// <see cref="FakeParamStore"/>), <c>core.LoadLog</c> (<see cref="FakeLoadLog"/>) and the SQL sink (a capturing
/// <see cref="FakeSink{TRow}"/>). No SqlConnection is opened: <see cref="SqlClientProbe"/> counts every
/// SqlClient diagnostic event and must see none (its positive control proves it would).</para>
///
/// <para>The expected run counts were measured on 2026-12-23 by an independent probe (docs/apis/Vaisala.md §3)
/// for PAST Central days, which are immutable. Credentials are never printed or asserted on. Total requests
/// ≈ 55 (discovery 5, past days ≈ 27, two module runs ≈ 22), each case printing its own count.</para>
/// </summary>
[Trait("Category", "Live")]
public sealed class LiveVendorTests : IClassFixture<LiveVendorFixture>
{
    private readonly LiveVendorFixture _fixture;
    private readonly ITestOutputHelper _out;

    public LiveVendorTests(LiveVendorFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _out = output;
    }

    private const string Aktina = "Aktina Solar";
    private const string Lockett = "Lockett Wind";
    private const string LogansGap = "Logans Gap Wind";
    private static readonly Guid LockettId = Guid.Parse("e05fd2b8-5345-4f53-8a88-eeafd56770a8");
    private static readonly Guid LogansGapId = Guid.Parse("8552e3f4-86bb-4717-9515-587987f3520e");

    private static DateOnly D(string text) => DateOnly.ParseExact(text, VaisalaTime.DateFormat, CultureInfo.InvariantCulture);

    // ---- discovery ---------------------------------------------------------------------------

    [VaisalaLiveFact(VaisalaApis.ThreeTierId)]
    public async Task ThreeTier_discovery_sees_Aktina_Solar_with_all_14_variables()
    {
        using var sql = new SqlClientProbe();
        var live = await _fixture.ForAsync(VaisalaApis.ThreeTier);
        PrintDiscovery(live);

        var project = Assert.Single(live.Projects);
        Assert.Equal((Aktina, (Guid?)null, Aktina), (project.Name, project.Id, project.Key));
        Assert.Equal(VaisalaApis.ThreeTier.Variables.Select(v => v.ApiName), project.Requested.Select(v => v.ApiName));
        Assert.Equal(14, project.Requested.Count);
        sql.AssertNone();
    }

    [VaisalaLiveFact(VaisalaApis.XweatherId)]
    public async Task Xweather_discovery_sees_Lockett_and_Logans_Gap_with_all_9_variables()
    {
        using var sql = new SqlClientProbe();
        var live = await _fixture.ForAsync(VaisalaApis.Xweather);
        PrintDiscovery(live);

        Assert.Equal(new[] { (Lockett, (Guid?)LockettId), (LogansGap, (Guid?)LogansGapId) },
            live.Projects.Select(p => (p.Name, p.Id)).OrderBy(p => p.Name, StringComparer.Ordinal));
        Assert.All(live.Projects, p =>
        {
            Assert.Equal(p.Id!.Value.ToString("D"), p.Key);
            Assert.Equal(VaisalaApis.Xweather.Variables.Select(v => v.ApiName), p.Requested.Select(v => v.ApiName));
            Assert.Equal(9, p.Requested.Count);
        });
        sql.AssertNone();
    }

    // ---- past (immutable) Central days ---------------------------------------------------------

    [VaisalaLiveFact(VaisalaApis.ThreeTierId)]
    public Task ThreeTier_Aktina_2026_12_22_has_49_runs() => ReadPastDayAsync(VaisalaApis.ThreeTier, Aktina, D("2026-12-22"), 49);

    [VaisalaLiveFact(VaisalaApis.ThreeTierId)]
    public Task ThreeTier_Aktina_2025_11_02_fall_back_day_has_86_runs() => ReadPastDayAsync(VaisalaApis.ThreeTier, Aktina, D("2025-11-02"), 86, hours: 25);

    // The two days whose vendor pages hold two runs with one creation_time (design §5.2 rule 5). Both failed the
    // first local backfill; each must now read every run once and log exactly one copy Warning.
    [VaisalaLiveFact(VaisalaApis.ThreeTierId)]
    public Task ThreeTier_Aktina_2025_07_12_has_82_runs_and_one_copied_run() =>
        ReadDayWithCopiesAsync(D("2025-07-12"), 82, "2025-07-12T07:46:21-05:00");

    [VaisalaLiveFact(VaisalaApis.ThreeTierId)]
    public Task ThreeTier_Aktina_2025_01_14_has_77_runs_and_one_copied_run() =>
        ReadDayWithCopiesAsync(D("2025-01-14"), 77, "2025-01-14T08:44:58-06:00");

    private async Task ReadDayWithCopiesAsync(DateOnly day, int expectedRuns, string copied)
    {
        var live = await ReadPastDayAsync(VaisalaApis.ThreeTier, Aktina, day, expectedRuns);
        // The fixture's log is shared by every live test, so match this run's own Warning.
        var warning = Assert.Single(live.Session.Logs.OfLevel(LogLevel.Warning),
            e => e.Message.Contains($"returned 2 runs created {copied}; kept its first copy", StringComparison.Ordinal));
        Assert.Contains("power_P5, power_P10, power_P50, power_P90, power_P95", warning.Message);
        _out.WriteLine($"  copy warning logged: {warning.Message.Split(" || ")[0]}");
    }

    [VaisalaLiveFact(VaisalaApis.XweatherId)]
    public Task Xweather_Lockett_2026_12_22_has_46_runs() => ReadPastDayAsync(VaisalaApis.Xweather, Lockett, D("2026-12-22"), 46);

    [VaisalaLiveFact(VaisalaApis.XweatherId)]
    public Task Xweather_Logans_Gap_2026_12_22_has_36_runs() => ReadPastDayAsync(VaisalaApis.Xweather, LogansGap, D("2026-12-22"), 36);

    [VaisalaLiveFact(VaisalaApis.XweatherId)]
    public async Task Xweather_Lockett_2026_10_15_is_inside_the_vendor_gap_zero_runs_and_one_warning()
    {
        var day = D("2026-10-15");
        var live = await ReadPastDayAsync(VaisalaApis.Xweather, Lockett, day, 0);

        var warnings = live.Session.Logs.OfLevel(LogLevel.Warning)
            .Where(e => e.Message.Contains("vendor gap", StringComparison.Ordinal) &&
                        e.Message.Contains($"no runs created on {VaisalaTime.Format(day)}", StringComparison.Ordinal) &&
                        e.Message.Contains(Lockett, StringComparison.Ordinal))
            .ToList();
        Assert.Single(warnings);
        _out.WriteLine($"  vendor-gap warning logged: {warnings[0].Message.Split(" || ")[0]}");
    }

    // ---- today, through the module's whole RunAsync --------------------------------------------

    [VaisalaLiveFact(VaisalaApis.ThreeTierId)]
    public Task ThreeTier_today_through_the_module_run_has_at_least_one_run() => RunTodayAsync(VaisalaApis.ThreeTier, Aktina, Aktina);

    [VaisalaLiveFact(VaisalaApis.XweatherId)]
    public Task Xweather_today_through_the_module_run_has_at_least_one_run() => RunTodayAsync(VaisalaApis.Xweather, LockettId.ToString("D"), Lockett);

    // ---- the no-SQL guard's positive control ---------------------------------------------------

    [VaisalaLiveFact]
    public async Task The_SQL_probe_sees_a_connection_attempt_positive_control()
    {
        // Loopback port 1: nothing listens, nothing leaves the machine. Proves the probe would see the
        // loader's sink or load log opening a connection, so its "none" elsewhere means something.
        using var sql = new SqlClientProbe();
        await using (var connection = new SqlConnection(
                         "Server=tcp:127.0.0.1,1;Database=master;Integrated Security=SSPI;Encrypt=False;Connect Timeout=2;Pooling=False"))
            await Assert.ThrowsAnyAsync<Exception>(() => connection.OpenAsync());
        Assert.True(sql.Events > 0, "the SqlClient diagnostic probe saw no event for an attempted Open");
        _out.WriteLine($"SQL probe positive control: {sql.Events} event(s): {string.Join(", ", sql.Names.Distinct())}");
    }

    // ---- shared case logic ------------------------------------------------------------------

    private void PrintDiscovery(LiveDiscovery live)
    {
        _out.WriteLine($"{live.Session.Descriptor.LoaderId} discovery: {live.Projects.Count} project(s), " +
                       $"{live.Requests} request(s), {live.Elapsed.TotalMilliseconds:0} ms");
        foreach (var p in live.Projects)
            _out.WriteLine($"  {p.Name}{(p.Id is { } id ? $" [{id:D}]" : string.Empty)}: {p.Requested.Count} variable(s): " +
                           string.Join(", ", p.Requested.Select(v => v.ApiName)));
    }

    private async Task<LiveDiscovery> ReadPastDayAsync(VaisalaApiDescriptor d, string projectName, DateOnly day, int expectedRuns, int hours = 24)
    {
        using var sql = new SqlClientProbe();
        var live = await _fixture.ForAsync(d);
        var s = live.Session;
        var project = live.Projects.Single(p => p.Name == projectName);

        var startedUtc = DateTime.UtcNow;
        var today = VaisalaTime.TodayCentral(startedUtc);
        var zone = VaisalaWorkUnitProvider.ZoneFor(today.DayNumber - day.DayNumber, s.Settings.SettledAfterDays);
        // The day must be OVER (no run can still be created on it; runs are immutable), or the expected
        // count could still move. Its zone may still be Hot: 2026-12-22 is inside the 10-day window.
        Assert.True(day < today, $"{day:yyyy-MM-dd} is not a completed Central day (today {today:yyyy-MM-dd})");
        var unit = new VaisalaWorkUnit
        {
            LoaderId = d.LoaderId,
            Project = project,
            Day = day,
            TodayCentral = today,
            Zone = zone,
            WindowStart = VaisalaTime.CentralMidnight(day),
            WindowEnd = VaisalaTime.CentralMidnight(day.AddDays(1)),
            KeyValue = VaisalaWorkUnitProvider.KeyFor(d.LoaderId, project.Key, day, zone, startedUtc),
        };
        Assert.Equal(TimeSpan.FromHours(hours), unit.WindowEnd - unit.WindowStart);

        // The real client and reader; the decorator only keeps a copy of each raw page for the independent check.
        var recorder = new RecordingApi(s.Client());
        var reader = new VaisalaForecastReader(recorder, d, s.Logs.CreateLogger($"{d.LoaderId}.Source"));
        var wireBefore = LiveSession.WireTotal;
        var writesBefore = s.Sink.Writes.Count;
        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));

        var rows = await reader.ReadAsync(unit, cts.Token);
        await new VaisalaRunBatchingSink(s.KeyedSink()).WriteAsync(rows, cts.Token);   // the pipeline's write path
        sw.Stop();

        var batches = s.Sink.Writes.Skip(writesBefore).ToList();
        var captured = batches.SelectMany(b => b).ToList();
        var raw = RawRunsInWindow(recorder.Pages, unit);
        var runs = captured.Select(r => r.CreationTime).Distinct().Count();
        var requests = LiveSession.WireTotal - wireBefore;
        _out.WriteLine($"{d.LoaderId} {project.Name} {VaisalaTime.Format(day)} ({hours} h window): runs={runs} rows={captured.Count} " +
                       $"pages={recorder.Pages.Count} http-attempts={requests} tvp-batches={batches.Count} elapsed={sw.ElapsedMilliseconds} ms " +
                       $"(live requests so far: {LiveSession.WireTotal})");

        // Independent of the reader: the in-window runs of the raw pages.
        Assert.Equal(expectedRuns, raw.Count);
        Assert.Equal(expectedRuns, runs);
        Assert.Equal(rows.Count, captured.Count);
        Assert.Equal(raw.Values.Sum(), captured.Count);   // rows == Σ run.length
        foreach (var group in captured.GroupBy(r => r.CreationTime))
            Assert.Equal(raw[group.Key], group.Count());
        Assert.All(batches, b => Assert.InRange(b.Select(r => r.CreationTime).Distinct().Count(), 1, VaisalaRunBatchingSink.MaxRunsPerBatch));
        AssertRowsAreSound(d, project, captured);

        Assert.Same(s.Sink, s.KeyedSink());
        sql.AssertNone();
        return live;
    }

    private async Task RunTodayAsync(VaisalaApiDescriptor d, string configuredProject, string projectName)
    {
        using var sql = new SqlClientProbe();
        var startedUtc = DateTime.UtcNow;
        var today = VaisalaTime.TodayCentral(startedUtc);
        // StartDate = today and DaysBack = 1 give the smallest window the loader allows: today + yesterday.
        using var s = LiveSession.Create(d, new()
        {
            ["Projects:0"] = configuredProject,
            ["StartDate"] = VaisalaTime.Format(today),
            ["DaysBack"] = "1",
        });
        var wireBefore = LiveSession.WireTotal;
        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));

        var result = await s.Module.RunAsync(s.Services, new LoaderRunContext
        {
            RunId = Guid.NewGuid(),
            StartedAtUtc = startedUtc,
            CancellationToken = cts.Token,
        });
        sw.Stop();

        Assert.True(result.Success, $"{result.ErrorMessage} {string.Join(" | ", result.FailedUnits.Select(f => f.ErrorText))}");
        Assert.Empty(s.LoadLog.Failures);
        var todayPrefix = $"{d.LoaderId}|{configuredProject}|{VaisalaTime.Format(today)}|run=";
        Assert.Contains(s.LoadLog.Successes, k => k.Key.StartsWith(todayPrefix, StringComparison.Ordinal));

        var all = s.Sink.AllRows.ToList();
        var todays = all.Where(r => DateOnly.FromDateTime(r.CreationTime.DateTime) == today).ToList();   // CreationTime is Central
        var runs = todays.Select(r => r.CreationTime).Distinct().OrderBy(c => c).ToList();
        _out.WriteLine($"{d.LoaderId} module run (Projects=[{configuredProject}]) units={s.LoadLog.BegunKeys.Count}: today {VaisalaTime.Format(today)} " +
                       $"runs={runs.Count} rows={todays.Count}" +
                       (runs.Count > 0 ? $" newest CreationTime={VaisalaTime.Format(runs[^1])}" : string.Empty) +
                       $"; all units rows={all.Count} http-attempts={LiveSession.WireTotal - wireBefore} elapsed={sw.ElapsedMilliseconds} ms " +
                       $"(live requests so far: {LiveSession.WireTotal})");

        Assert.NotEmpty(runs);   // ≥ 1 run created today (run it after ~01:00 Central)
        var project = Assert.Single(s.Discovered(all));
        Assert.Equal(projectName, project.Name);
        AssertRowsAreSound(d, project, all);

        Assert.Same(s.Sink, s.KeyedSink());
        Assert.IsType<FakeLoadLog>(s.Services.GetRequiredService<ILoadLogRepository>());
        sql.AssertNone();
    }

    /// <summary>Whole Central hours, Central offsets, the project's identity, power present, no repeated key (as SQL compares instants).</summary>
    private static void AssertRowsAreSound(VaisalaApiDescriptor d, VaisalaProject project, IReadOnlyList<VaisalaForecastRow> rows)
    {
        var power = d.IndexOf(VaisalaApiDescriptor.MandatoryVariable);
        Assert.All(rows, r =>
        {
            Assert.Equal((project.Name, project.Id), (r.ProjectName, r.ProjectId));
            Assert.Equal((0, 0, 0), (r.HourEndingAt.Minute, r.HourEndingAt.Second, r.HourEndingAt.Millisecond));
            Assert.Equal(VaisalaTime.ToCentral(r.HourEndingAt).Offset, r.HourEndingAt.Offset);
            Assert.Contains(r.HourEndingAt.Offset, new[] { TimeSpan.FromHours(-5), TimeSpan.FromHours(-6) });
            Assert.Equal(VaisalaTime.ToCentral(r.CreationTime).Offset, r.CreationTime.Offset);
            Assert.Equal(d.Variables.Count, r.Values.Length);
            Assert.True(r.Values[power].HasValue, $"PowerMW is NULL at {VaisalaTime.Format(r.HourEndingAt)} of the run created {VaisalaTime.Format(r.CreationTime)}");
        });
        var keys = rows.Select(r => (Project: (object?)r.ProjectId ?? r.ProjectName, Created: r.CreationTime.UtcDateTime, Hour: r.HourEndingAt.UtcDateTime)).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    /// <summary>creation instant → <c>length</c> of every distinct run on the raw pages created inside the unit's window.</summary>
    private static Dictionary<DateTimeOffset, int> RawRunsInWindow(IEnumerable<JsonElement> pages, VaisalaWorkUnit unit)
    {
        var runs = new Dictionary<DateTimeOffset, int>();
        foreach (var page in pages)
            foreach (var run in page.GetProperty("forecasts").EnumerateArray())
            {
                Assert.True(VaisalaTime.TryParseVendor(run.GetProperty("creation_time").GetString(), out var created));
                if (created >= unit.WindowStart && created < unit.WindowEnd)
                    runs.TryAdd(created, run.GetProperty("length").GetInt32());
            }
        return runs;
    }
}

/// <summary>A <see cref="FactAttribute"/> that skips unless <c>VAISALA_LIVE=1</c> and the loader's credential variables are set.</summary>
public sealed class VaisalaLiveFactAttribute : FactAttribute
{
    public VaisalaLiveFactAttribute(string? loaderId = null)
    {
        if (LiveEnv.SkipReason(loaderId) is { } reason) Skip = reason;
    }
}

/// <summary>The live switch and credential environment variables. Values are read, never printed.</summary>
internal static class LiveEnv
{
    public const string Switch = "VAISALA_LIVE";
    public const string User3Tier = "VAISALA_3TIER_USER";
    public const string Key3Tier = "VAISALA_3TIER_KEY";
    public const string TokenXweather = "VAISALA_XWEATHER_TOKEN";

    public static string? Get(string name) => Environment.GetEnvironmentVariable(name) is { } v && !string.IsNullOrWhiteSpace(v) ? v : null;

    public static string? SkipReason(string? loaderId)
    {
        if (Get(Switch) != "1")
            return $"Live vendor test (read-only): set {Switch}=1 plus {User3Tier}/{Key3Tier} and/or {TokenXweather} to run.";
        var missing = (loaderId switch
        {
            VaisalaApis.ThreeTierId => new[] { User3Tier, Key3Tier },
            VaisalaApis.XweatherId => new[] { TokenXweather },
            _ => Array.Empty<string>(),
        }).Where(n => Get(n) is null).ToList();
        return missing.Count == 0 ? null : $"Live vendor test for {loaderId}: {string.Join(", ", missing)} not set.";
    }

    /// <summary>The <c>core.Param</c> stand-in: each loader's SEE_DB credential from the environment, nothing else.</summary>
    public static FakeParamStore ParamStore() => new((loader, param) => (loader, param) switch
    {
        (VaisalaApis.ThreeTierId, "ApiUser") => Get(User3Tier),
        (VaisalaApis.ThreeTierId, "ApiKey") => Get(Key3Tier),
        (VaisalaApis.XweatherId, "ApiToken") => Get(TokenXweather),
        _ => null,
    });
}

/// <summary>Discovery runs once per loader per class (lazily, so a skipped class makes no request).</summary>
public sealed class LiveVendorFixture : IDisposable
{
    private readonly Lazy<Task<LiveDiscovery>> _threeTier = new(() => LiveDiscovery.RunAsync(VaisalaApis.ThreeTier));
    private readonly Lazy<Task<LiveDiscovery>> _xweather = new(() => LiveDiscovery.RunAsync(VaisalaApis.Xweather));

    internal Task<LiveDiscovery> ForAsync(VaisalaApiDescriptor d) => (d.LoaderId == VaisalaApis.ThreeTierId ? _threeTier : _xweather).Value;

    public void Dispose()
    {
        foreach (var lazy in new[] { _threeTier, _xweather })
            if (lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully)
                lazy.Value.Result.Session.Dispose();
    }
}

/// <summary>One loader's live session and what its real discovery found.</summary>
internal sealed class LiveDiscovery
{
    public required LiveSession Session { get; init; }
    public required IReadOnlyList<VaisalaProject> Projects { get; init; }
    public required long Requests { get; init; }
    public required TimeSpan Elapsed { get; init; }

    public static async Task<LiveDiscovery> RunAsync(VaisalaApiDescriptor d)
    {
        var session = LiveSession.Create(d);
        var invalid = session.Settings.Validate(VaisalaTime.TodayCentral(DateTime.UtcNow));
        Assert.True(invalid.Count == 0, string.Join(" ", invalid));   // messages name settings, never values

        var before = LiveSession.WireTotal;
        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var projects = await new VaisalaDiscovery(session.Client(), d, session.Settings, session.Logs.CreateLogger($"{d.LoaderId}.Discovery"))
            .DiscoverAsync(cts.Token);
        return new LiveDiscovery { Session = session, Projects = projects, Requests = LiveSession.WireTotal - before, Elapsed = sw.Elapsed };
    }
}

/// <summary>
/// The module's REAL <c>RegisterServices</c> wiring with only <c>core.Param</c>, <c>core.LoadLog</c> and the SQL
/// sink replaced, and a counting handler appended innermost (just above the real primary handler) so every
/// HTTP attempt, retries included, is counted. It records nothing but a count.
/// </summary>
internal sealed class LiveSession : IDisposable
{
    private static long _wireTotal;

    /// <summary>Every live HTTP attempt this test process has made.</summary>
    public static long WireTotal => Interlocked.Read(ref _wireTotal);

    public required VaisalaApiDescriptor Descriptor { get; init; }
    public required ILoaderModule Module { get; init; }
    public CapturingLoggerFactory Logs { get; } = new();
    public FakeLoadLog LoadLog { get; } = new();
    public FakeSink<VaisalaForecastRow> Sink { get; } = new();
    public ServiceProvider Services { get; private set; } = null!;

    public static LiveSession Create(VaisalaApiDescriptor d, Dictionary<string, string?>? config = null)
    {
        var s = new LiveSession
        {
            Descriptor = d,
            Module = d.LoaderId == VaisalaApis.ThreeTierId ? new Vaisala3TierModule() : new VaisalaXweatherModule(),
        };

        var prefix = $"Loaders:{d.LoaderId}:";
        var values = new Dictionary<string, string?>
        {
            // Required by validation, never used: the sink and load log are in memory. A reserved .invalid name,
            // so even an accidental open could not reach a server.
            [prefix + "ConnectionString"] = "Server=tcp:sql-not-used-by-live-tests.invalid,1433;Database=Misc;Integrated Security=SSPI;",
            // Everything else (BaseUrl, budgets, StartDate, ...) is the class default = the shipped values.
        };
        if (config is not null)
            foreach (var (k, v) in config) values[prefix + k] = v;

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(s.Logs);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton<ISeeDbParamStore>(LiveEnv.ParamStore());   // before RegisterServices, whose TryAdd would add the SQL store
        services.AddSingleton<ILoadLogRepository>(s.LoadLog);

        s.Module.RegisterServices(services, new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddHttpClient(d.LoaderId).AddHttpMessageHandler(() => new WireCountingHandler());
        services.AddKeyedSingleton<ISink<VaisalaForecastRow>>(d.LoaderId, s.Sink);   // last registration wins

        s.Services = services.BuildServiceProvider();
        Assert.IsType<FakeParamStore>(s.Services.GetRequiredService<ISeeDbParamStore>());
        return s;
    }

    public VaisalaSettingsBase Settings => Descriptor.LoaderId == VaisalaApis.ThreeTierId
        ? Services.GetRequiredService<IOptions<Vaisala3TierSettings>>().Value
        : Services.GetRequiredService<IOptions<VaisalaXweatherSettings>>().Value;

    public ISink<VaisalaForecastRow> KeyedSink() => Services.GetRequiredKeyedService<ISink<VaisalaForecastRow>>(Descriptor.LoaderId);

    /// <summary>Exactly as the module's BuildPipeline makes it.</summary>
    public VaisalaApiClient Client() => new(Descriptor,
        Services.GetRequiredService<IHttpClientFactory>().CreateClient(Descriptor.LoaderId),
        Settings, Services.GetRequiredKeyedService<VaisalaRunGuard>(Descriptor.LoaderId), Logs.CreateLogger($"{Descriptor.LoaderId}.Http"));

    /// <summary>The project(s) the written rows belong to, as a <see cref="VaisalaProject"/> for the row checks.</summary>
    public IEnumerable<VaisalaProject> Discovered(IEnumerable<VaisalaForecastRow> rows) =>
        rows.Select(r => (r.ProjectName, r.ProjectId)).Distinct()
            .Select(p => new VaisalaProject(p.ProjectName, p.ProjectId, p.ProjectId?.ToString("D") ?? p.ProjectName,
                p.ProjectId?.ToString("D") ?? p.ProjectName, Descriptor.Variables));

    public void Dispose() => Services?.Dispose();

    private sealed class WireCountingHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _wireTotal);
            return base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>Passes every call to the real client and keeps a clone of each raw forecast page.</summary>
internal sealed class RecordingApi : IVaisalaApi
{
    private readonly IVaisalaApi _inner;

    public RecordingApi(IVaisalaApi inner) => _inner = inner;

    public List<JsonElement> Pages { get; } = new();

    public Task<JsonDocument> GetProjectsAsync(CancellationToken cancellationToken) => _inner.GetProjectsAsync(cancellationToken);

    public Task<JsonDocument> GetForecastSourcesAsync(string projectPathValue, string projectLabel, CancellationToken cancellationToken) =>
        _inner.GetForecastSourcesAsync(projectPathValue, projectLabel, cancellationToken);

    public async Task<JsonDocument> GetForecastPageAsync(VaisalaProject project, DateTimeOffset maxCreationTimeExclusive, string where, CancellationToken cancellationToken)
    {
        var doc = await _inner.GetForecastPageAsync(project, maxCreationTimeExclusive, where, cancellationToken);
        Pages.Add(doc.RootElement.Clone());
        return doc;
    }
}

/// <summary>
/// Counts every event from SqlClient's <see cref="DiagnosticListener"/> (connection open, command execute, ...)
/// while it is alive. Process-wide, so the live class must not run beside anything that opens SQL.
/// </summary>
internal sealed class SqlClientProbe : IObserver<DiagnosticListener>, IDisposable
{
    private readonly IDisposable _all;
    private readonly List<IDisposable> _subscriptions = new();
    private int _events;

    public SqlClientProbe() => _all = DiagnosticListener.AllListeners.Subscribe(this);

    public int Events => Volatile.Read(ref _events);
    public ConcurrentQueue<string> Names { get; } = new();

    public void AssertNone() =>
        Assert.True(Events == 0, $"SqlClient was used during a live test: {string.Join(", ", Names.Distinct())}");

    public void OnNext(DiagnosticListener listener)
    {
        if (!listener.Name.Contains("SqlClient", StringComparison.OrdinalIgnoreCase)) return;
        lock (_subscriptions) _subscriptions.Add(listener.Subscribe(new EventObserver(this)));
    }

    public void OnCompleted() { }
    public void OnError(Exception error) { }

    public void Dispose()
    {
        _all.Dispose();
        lock (_subscriptions)
            foreach (var s in _subscriptions) s.Dispose();
    }

    private sealed class EventObserver : IObserver<KeyValuePair<string, object?>>
    {
        private readonly SqlClientProbe _owner;

        public EventObserver(SqlClientProbe owner) => _owner = owner;

        public void OnNext(KeyValuePair<string, object?> value)
        {
            Interlocked.Increment(ref _owner._events);
            _owner.Names.Enqueue(value.Key);
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
