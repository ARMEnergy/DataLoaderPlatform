using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.NUCORE.Tests;

/// <summary>
/// The intraday loader (NUCORE_Intraday): System Date detection, the per-endpoint windows and the
/// post-roll grace, resume-key isolation from the daily run, yielding to the daily run, the write
/// lock's decisions and the doubled-read guard. Design: docs/superpowers/specs/2026-12-21-nucore-intraday-design.md.
///
/// <para>Nothing here touches SQL: every endpoint read in the runner tests is a legitimate empty
/// read, so no batch ever reaches the sink. The SQL halves (the write lock taken in a transaction,
/// the two store queries) need a database and are covered on DEV.</para>
/// </summary>
public class NucoreIntradayTests
{
    // ================================================================== the harness

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> _respond;
        public List<string> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, (HttpStatusCode, string)> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request.RequestUri!.ToString());
            var (status, body) = _respond(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }

        public IReadOnlyList<string> Probes => Requests.Where(IsProbe).ToList();
        public IReadOnlyList<string> Reads => Requests.Where(r => !IsProbe(r)).ToList();
    }

    private static bool IsProbe(string uri) => uri.Contains("pageSize=1&", StringComparison.Ordinal);

    /// <summary>A load log with production's idempotency rule: "already loaded" is (loader, key) with a success.</summary>
    private sealed class FakeLoadLog : ILoadLogRepository
    {
        public sealed class Row
        {
            public required string Loader { get; init; }
            public required string Key { get; init; }
            public required string Display { get; init; }
            public bool? Ok { get; set; }
            public int? Records { get; set; }
            public string? Error { get; set; }
        }

        public List<Row> Rows { get; } = new();

        public Task<LoadLogHandle?> BeginAsync(string loaderId, Guid runId, string key, string display, CancellationToken ct)
        {
            lock (Rows)
            {
                if (Rows.Any(r => r.Loader == loaderId && r.Key == key && r.Ok == true))
                    return Task.FromResult<LoadLogHandle?>(null);

                Rows.Add(new Row { Loader = loaderId, Key = key, Display = display });
                return Task.FromResult<LoadLogHandle?>(new LoadLogHandle
                {
                    LoadLogId = Rows.Count, LoaderId = loaderId, WorkUnitKey = key, StartedAtUtc = DateTime.UtcNow
                });
            }
        }

        public Task CompleteSuccessAsync(LoadLogHandle handle, int records, CancellationToken ct)
        {
            lock (Rows) { Rows[(int)handle.LoadLogId - 1].Ok = true; Rows[(int)handle.LoadLogId - 1].Records = records; }
            return Task.CompletedTask;
        }

        public Task CompleteFailureAsync(LoadLogHandle handle, string error, CancellationToken ct)
        {
            lock (Rows) { Rows[(int)handle.LoadLogId - 1].Ok = false; Rows[(int)handle.LoadLogId - 1].Error = error; }
            return Task.CompletedTask;
        }

        public Task BeginRunAsync(Guid runId, CancellationToken ct) => Task.CompletedTask;
        public Task CompleteRunAsync(Guid runId, bool success, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeStore : INucoreIntradayStore
    {
        public DateTime? Prior { get; init; }
        public DateTime? FirstSeenUtc { get; init; }
        public Task<DateTime?> GetPriorSystemDateAsync(DateTime s, CancellationToken ct) => Task.FromResult(Prior);
        public Task<DateTime?> GetFirstSightingUtcAsync(DateTime s, CancellationToken ct) => Task.FromResult(FirstSeenUtc);
    }

    /// <summary>"Is the daily run going?" - false for the first <see cref="FalseFor"/> questions, then true.</summary>
    private sealed class FakeDailyRun : INucoreDailyRunProbe
    {
        public int FalseFor { get; init; } = int.MaxValue;
        public int Calls { get; private set; }

        public Task<bool> IsDailyRunningAsync(CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Calls > FalseFor);
        }
    }

    private static readonly DateTime UtcNow = new(2026, 12, 22, 15, 0, 0, DateTimeKind.Utc);

    private static NucoreSettings Daily() => new()
    {
        BaseUrl = "https://example.invalid",
        ApiKey = "test",
        ConnectionString = "Server=.;Database=NUCORE;Integrated Security=true",
        PageSize = 20_000,
        BatchSize = 20_000,
        MaxPagesPerUnit = 20,
        SettledAfterDays = 3,
        SkipWeekends = true
    };

    private static NucoreIntradaySettings Intraday() => new()
    {
        EnabledEndpoints = new List<string>
        {
            "PositionSummary", "PnlExplain", "CurveScalars", "RtHourlyPositions", "TradeBlotterView", "ProductSpecCurves"
        },
        MaxConcurrentWorkUnits = 1
    };

    private static LoaderRunContext Context(DateTime? startedAtUtc = null) => new()
    {
        RunId = Guid.NewGuid(),
        StartedAtUtc = startedAtUtc ?? UtcNow,
        CancellationToken = CancellationToken.None
    };

    private const string EmptyEnvelope =
        """{"success":true,"recordsReturned":0,"totalRecords":0,"pageSize":20000,"page":1,"totalPages":0,"data":[]}""";

    private static string ProbeEnvelope(DateTime echoed) =>
        $$"""{"success":true,"recordsReturned":1,"totalRecords":17000,"pageSize":1,"page":1,"totalPages":17000,"data":[{"systemDate":"{{echoed:yyyy-MM-dd}}T00:00:00"}]}""";

    private static DateTime ProbedDate(HttpRequestMessage request) =>
        DateTime.Parse(Regex.Match(request.RequestUri!.ToString(), @"SystemDate=(\d{4}-\d{2}-\d{2})").Groups[1].Value);

    /// <summary>NuCore holds a System Date for every day <paramref name="exists"/> says; every endpoint read is empty.</summary>
    private static Func<HttpRequestMessage, (HttpStatusCode, string)> Vendor(Func<DateTime, bool> exists) => request =>
    {
        if (!IsProbe(request.RequestUri!.ToString())) return (HttpStatusCode.OK, EmptyEnvelope);
        var date = ProbedDate(request);
        return (HttpStatusCode.OK, exists(date) ? ProbeEnvelope(date) : EmptyEnvelope);
    };

    private sealed record Harness(NucoreIntradayRunner Runner, FakeLoadLog Log, StubHandler Http, FakeDailyRun DailyRun);

    private static Harness Build(
        Func<HttpRequestMessage, (HttpStatusCode, string)> vendor,
        DateTime today,
        FakeStore? store = null,
        FakeDailyRun? dailyRun = null,
        NucoreIntradaySettings? intraday = null,
        DateTime? utcNow = null)
    {
        var settings = intraday ?? Intraday();
        var effective = settings.ApplyTo(Daily());
        var http = new StubHandler(vendor);
        var client = new HttpClient(http);
        var log = new FakeLoadLog();
        var daily = dailyRun ?? new FakeDailyRun();

        var detector = new NucoreSystemDateDetector(
            new NucoreSourceReader(NucoreDescriptors.Find("PositionSummary")!, client, effective, NullLogger.Instance),
            store ?? new FakeStore(), settings.ProbeMaxSteps, settings.PostRollGraceMinutes, NullLogger.Instance);

        NucorePipeline PipelineFor(NucoreEndpoint e, NucoreYieldGate gate) => new(
            e,
            new NucoreWorkUnitProvider(e, effective, NullLogger.Instance),
            new NucoreSourceReader(e, client, effective, NullLogger.Instance,
                NucoreDoubledReadGuard.For(e, settings.DoubledReadMaxRepeatPercent)),
            new NucoreTableSink(e, effective.ConnectionString, NullLogger.Instance, NucoreWriteLockPolicy.Intraday(gate)),
            new NucoreWatermarkStore(effective.ConnectionString, NullLogger.Instance),
            log, effective, NullLogger.Instance, NucoreIntradayModule.Id, gate);

        var runner = new NucoreIntradayRunner(settings, log, daily, detector, PipelineFor, NullLogger.Instance)
        {
            TodayCentral = () => today,
            UtcNow = () => utcNow ?? UtcNow
        };
        return new Harness(runner, log, http, daily);
    }

    private static DateTime D(int month, int day) => new(2026, month, day);

    /// <summary>The (endpoint, date) pairs a run read, from its load-log displays.</summary>
    private static List<string> UnitsRead(FakeLoadLog log) =>
        log.Rows.Where(r => r.Display != NucoreIntradayWindow.ProbeDisplay).Select(r => r.Display).OrderBy(d => d).ToList();

    // ============================================================ System Date detection

    [Fact]
    public async Task NormalWeekdayAfterTheRoll_FindsTodayWithOneProbe()
    {
        var h = Build(Vendor(d => d <= D(12, 22)), today: D(12, 22),
            store: new FakeStore { Prior = D(12, 21), FirstSeenUtc = UtcNow.AddHours(-5) });

        var result = await h.Runner.RunAsync(Context());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Single(h.Http.Probes);
        var probe = Assert.Single(h.Log.Rows, r => r.Display == "SystemDate");
        Assert.StartsWith("SystemDate;s=2026-12-22;p=2026-12-21;grace=0;run=", probe.Key);
        Assert.True(probe.Ok);
        Assert.Equal(1, probe.Records);

        Assert.Equal(new[]
        {
            "CurveScalars 2026-12-22", "PnlExplain 2026-12-22", "PositionSummary 2026-12-22", "ProductSpecCurves 2026-12-22",
            "RtHourlyPositions 2026-12-22", "RtHourlyPositions 2026-12-23", "TradeBlotterView 2026-12-22"
        }, UnitsRead(h.Log));
    }

    [Fact]
    public async Task MondayBeforeTheRoll_SystemDateIsFriday_AndTheWeekendIsNeverProbed()
    {
        var h = Build(Vendor(d => d <= D(12, 18)), today: D(12, 21),
            store: new FakeStore { Prior = D(12, 17), FirstSeenUtc = UtcNow.AddDays(-4) });

        var result = await h.Runner.RunAsync(Context());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[] { D(12, 21), D(12, 18) }, h.Http.Probes.Select(u =>
            DateTime.Parse(Regex.Match(u, @"SystemDate=(\d{4}-\d{2}-\d{2})").Groups[1].Value)).ToArray());
        Assert.Contains(h.Log.Rows, r => r.Key.StartsWith("SystemDate;s=2026-12-18;p=2026-12-17;grace=0;"));
        Assert.Contains("PositionSummary 2026-12-18", UnitsRead(h.Log));
        Assert.DoesNotContain("PositionSummary 2026-12-17", UnitsRead(h.Log)); // not in grace
        // RtHourly: Friday to tomorrow (weekend flow dates included); TradeBlotter: Friday to today.
        Assert.Equal(5, UnitsRead(h.Log).Count(u => u.StartsWith("RtHourlyPositions ")));
        Assert.Contains("RtHourlyPositions 2026-12-22", UnitsRead(h.Log));
        Assert.Equal(4, UnitsRead(h.Log).Count(u => u.StartsWith("TradeBlotterView ")));
    }

    [Fact]
    public async Task ChristmasDay_StepsBackOverBothHolidays()
    {
        // No Date-Roll on 12-24 or 12-25: the current System Date stays 12-23.
        var h = Build(Vendor(d => d <= D(12, 23)), today: D(12, 25),
            store: new FakeStore { Prior = D(12, 22), FirstSeenUtc = UtcNow.AddDays(-1) });

        var result = await h.Runner.RunAsync(Context());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(3, h.Http.Probes.Count); // 12-25, 12-24, 12-23
        Assert.Contains(h.Log.Rows, r => r.Key.StartsWith("SystemDate;s=2026-12-23;p=2026-12-22;grace=0;"));
    }

    [Fact]
    public async Task MondayAfterChristmas_BeforeTheRoll_SystemDateIsStillTheWednesday()
    {
        var h = Build(Vendor(d => d <= D(12, 23)), today: D(12, 28),
            store: new FakeStore { Prior = D(12, 22), FirstSeenUtc = UtcNow.AddDays(-4) });

        var result = await h.Runner.RunAsync(Context());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(4, h.Http.Probes.Count); // 12-28, 12-25, 12-24, 12-23 (weekend skipped)
        Assert.Contains(h.Log.Rows, r => r.Key.StartsWith("SystemDate;s=2026-12-23;"));
    }

    [Fact]
    public async Task MondayAfterChristmas_AfterTheRoll_TheWednesdayGetsItsPostRollRead()
    {
        // 12-28 appeared; the latest stored System Date below it is 12-23 (no rows on 12-24/25).
        // No earlier run has seen 12-28, so this run is in grace and re-reads 12-23.
        var h = Build(Vendor(d => d <= D(12, 23) || d == D(12, 28)), today: D(12, 28),
            store: new FakeStore { Prior = D(12, 23), FirstSeenUtc = null });

        var result = await h.Runner.RunAsync(Context());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Single(h.Http.Probes);
        Assert.Contains(h.Log.Rows, r => r.Key.StartsWith("SystemDate;s=2026-12-28;p=2026-12-23;grace=1;"));
        var units = UnitsRead(h.Log);
        foreach (var e in new[] { "PositionSummary", "PnlExplain", "CurveScalars", "ProductSpecCurves" })
        {
            Assert.Contains($"{e} 2026-12-23", units);
            Assert.Contains($"{e} 2026-12-28", units);
        }
        // RtHourly from P (12-23) to tomorrow (12-29); TradeBlotter from S only.
        Assert.Equal(7, units.Count(u => u.StartsWith("RtHourlyPositions ")));
        Assert.Equal(new[] { "TradeBlotterView 2026-12-28" }, units.Where(u => u.StartsWith("TradeBlotterView ")));
    }

    [Fact]
    public async Task ProbeFailure_FailsTheRun_RecordsIt_AndReadsNothing()
    {
        var h = Build(_ => (HttpStatusCode.ServiceUnavailable, "{}"), today: D(12, 22));

        var result = await h.Runner.RunAsync(Context());

        Assert.False(result.Success);
        Assert.Equal(1, result.WorkUnitsFailed);
        Assert.Contains("System Date detection failed", result.ErrorMessage);
        var row = Assert.Single(h.Log.Rows);
        Assert.Equal("SystemDate", row.Display);
        Assert.Matches("^SystemDate;run=[0-9a-f]{32}$", row.Key);
        Assert.False(row.Ok);
        Assert.Empty(h.Http.Reads);
    }

    [Fact]
    public async Task ACancelledDetection_StillLeavesANamedFailedProbeRow()
    {
        // The run deadline fires while the probes are still going (a slow vendor). The run must still
        // have a load-log row under its own name, or the e-mail streak rule and the watchdog cannot see it.
        using var cts = new CancellationTokenSource();
        var h = Build(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }, today: D(12, 22));

        var context = new LoaderRunContext { RunId = Guid.NewGuid(), StartedAtUtc = UtcNow, CancellationToken = cts.Token };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Runner.RunAsync(context));

        var row = Assert.Single(h.Log.Rows);
        Assert.Equal("SystemDate", row.Display);
        Assert.Equal($"SystemDate;run={context.RunId:N}", row.Key);
        Assert.False(row.Ok);
        Assert.Contains("cancelled", row.Error);
    }

    [Fact]
    public async Task NoSystemDateWithinTheCap_FailsRatherThanGuessing()
    {
        var settings = Intraday();
        settings.ProbeMaxSteps = 3;
        var h = Build(Vendor(_ => false), today: D(12, 22), intraday: settings);

        var result = await h.Runner.RunAsync(Context());

        Assert.False(result.Success);
        Assert.Equal(3, h.Http.Probes.Count);
        Assert.Contains("never guessed", result.ErrorMessage);
        Assert.Empty(h.Http.Reads);
    }

    [Fact]
    public async Task AnIgnoredDateParameter_IsCaughtByTheEchoCheck()
    {
        // The API answers an ignored parameter with 200 and the LATEST day.
        var h = Build(_ => (HttpStatusCode.OK, ProbeEnvelope(D(12, 18))), today: D(12, 22));

        var result = await h.Runner.RunAsync(Context());

        Assert.False(result.Success);
        Assert.Contains("ignored the parameter", result.ErrorMessage);
        Assert.Empty(h.Http.Reads);
    }

    [Theory]
    [InlineData(2026, 12, 26, "2026-12-25")] // Saturday: today is not a candidate
    [InlineData(2026, 12, 27, "2026-12-25")] // Sunday
    [InlineData(2026, 12, 28, "2026-12-28")] // Monday: today first
    public void ProbeCandidates_StartAtTheLatestWeekday(int y, int m, int d, string first)
    {
        var candidates = NucoreIntradayWindow.ProbeCandidates(new DateTime(y, m, d), 7).ToList();
        Assert.Equal(first, candidates[0].ToString("yyyy-MM-dd"));
        Assert.Equal(7, candidates.Count);
        Assert.DoesNotContain(candidates, c => c.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
    }

    // ===================================================================== the grace

    [Theory]
    [InlineData(null, true)]   // this run is the first to see S
    [InlineData(179, true)]
    [InlineData(181, false)]
    public async Task Grace_LastsPostRollGraceMinutesFromTheFirstSighting(int? minutesAgo, bool expectPrior)
    {
        var h = Build(Vendor(d => d <= D(12, 22)), today: D(12, 22),
            store: new FakeStore
            {
                Prior = D(12, 21),
                FirstSeenUtc = minutesAgo is { } m ? UtcNow.AddMinutes(-m) : null
            });

        await h.Runner.RunAsync(Context());

        Assert.Equal(expectPrior, UnitsRead(h.Log).Contains("PositionSummary 2026-12-21"));
    }

    [Fact]
    public async Task Grace_WithNoPriorStored_ReadsOnlyS()
    {
        var h = Build(Vendor(d => d <= D(12, 22)), today: D(12, 22), store: new FakeStore { Prior = null });

        await h.Runner.RunAsync(Context());

        Assert.Contains(h.Log.Rows, r => r.Key.StartsWith("SystemDate;s=2026-12-22;p=none;grace=0;"));
        Assert.Equal(new[] { "PositionSummary 2026-12-22" }, UnitsRead(h.Log).Where(u => u.StartsWith("PositionSummary ")));
    }

    [Fact]
    public async Task Grace_ZeroMinutes_NeverReadsPrior()
    {
        var settings = Intraday();
        settings.PostRollGraceMinutes = 0;
        var h = Build(Vendor(d => d <= D(12, 22)), today: D(12, 22),
            store: new FakeStore { Prior = D(12, 21), FirstSeenUtc = null }, intraday: settings);

        await h.Runner.RunAsync(Context());

        Assert.DoesNotContain("PositionSummary 2026-12-21", UnitsRead(h.Log));
    }

    // ==================================================================== the windows

    [Fact]
    public void Windows_PerEndpoint()
    {
        var notInGrace = new NucoreSystemDates(D(12, 18), D(12, 17), InGrace: false, Probes: 2, FirstSeenUtc: null);
        var inGrace = notInGrace with { InGrace = true };
        var today = D(12, 21);

        Assert.Equal(new[] { D(12, 18) },
            NucoreIntradayWindow.DatesFor(NucoreIntradayWindowKind.SystemDate, notInGrace, today));
        Assert.Equal(new[] { D(12, 17), D(12, 18) },
            NucoreIntradayWindow.DatesFor(NucoreIntradayWindowKind.SystemDate, inGrace, today));

        Assert.Equal(Enumerable.Range(18, 5).Select(d => D(12, d)),
            NucoreIntradayWindow.DatesFor(NucoreIntradayWindowKind.ThroughTomorrow, notInGrace, today));
        Assert.Equal(Enumerable.Range(17, 6).Select(d => D(12, d)),
            NucoreIntradayWindow.DatesFor(NucoreIntradayWindowKind.ThroughTomorrow, inGrace, today));

        Assert.Equal(Enumerable.Range(18, 4).Select(d => D(12, d)),
            NucoreIntradayWindow.DatesFor(NucoreIntradayWindowKind.ThroughToday, inGrace, today));
    }

    [Fact]
    public void Windows_OnlyTheSixEndpointsAreSupported_InRunOrder()
    {
        Assert.Equal(new[] { "PositionSummary", "PnlExplain", "CurveScalars", "RtHourlyPositions", "TradeBlotterView", "ProductSpecCurves" },
            NucoreIntradayWindow.RunOrder);
        Assert.Equal(NucoreIntradayWindow.RunOrder.OrderBy(n => n), NucoreIntradayWindow.Supported.Keys.OrderBy(n => n));
        foreach (var name in new[] { "VarResults", "Volatilities", "PositionDetails", "SettlementPublicationIndexPrices" })
            Assert.False(NucoreIntradayWindow.Supported.ContainsKey(name));
    }

    [Fact]
    public async Task UnsupportedEndpointNames_AreIgnored()
    {
        var settings = Intraday();
        settings.EnabledEndpoints = new List<string> { "PositionDetails", "Volatilities", "positionsummary" };
        var h = Build(Vendor(d => d <= D(12, 22)), today: D(12, 22), intraday: settings,
            store: new FakeStore { Prior = D(12, 21), FirstSeenUtc = UtcNow.AddHours(-5) });

        await h.Runner.RunAsync(Context());

        Assert.Equal(new[] { "PositionSummary 2026-12-22" }, UnitsRead(h.Log));
    }

    // ================================================================= key isolation

    [Fact]
    public void UnitKeys_VaryOnEveryRun()
    {
        var a = NucoreIntradayWindow.UnitKey("PositionSummary", D(12, 22), Guid.NewGuid());
        var b = NucoreIntradayWindow.UnitKey("PositionSummary", D(12, 22), Guid.NewGuid());
        Assert.NotEqual(a, b);
        Assert.Matches("^PositionSummary;date=2026-12-22;run=[0-9a-f]{32}$", a);
    }

    [Fact]
    public async Task AnIntradaySuccessForD_DoesNotMakeTheDailyRunSkipD_OnTheSameUtcDay()
    {
        var h = Build(Vendor(d => d <= D(12, 22)), today: D(12, 22),
            store: new FakeStore { Prior = D(12, 21), FirstSeenUtc = UtcNow.AddHours(-5) });
        await h.Runner.RunAsync(Context());
        Assert.Contains(h.Log.Rows, r => r.Display == "PositionSummary 2026-12-22" && r.Ok == true);

        // ⚠ THE guard. core.usp_BeginLoadLog decides "already loaded" on (LoaderId, WorkUnitKey), so
        // isolation holds because every intraday row is recorded under NUCORE_Intraday, even for a
        // key that happened to equal a daily one. The run-id token alone would not be enough.
        Assert.All(h.Log.Rows, r => Assert.Equal(NucoreIntradayModule.Id, r.Loader));

        // The daily run, the same UTC day, enumerating D with its own provider and keys.
        var ps = NucoreDescriptors.Find("PositionSummary")!;
        var dailyContext = new LoaderRunContext
        {
            RunId = Guid.NewGuid(), StartedAtUtc = UtcNow.AddHours(1),
            DateFrom = D(12, 22), DateTo = D(12, 22), CancellationToken = CancellationToken.None
        };
        var dailyUnit = Assert.Single(await new NucoreWorkUnitProvider(ps, Daily(), NullLogger.Instance)
            .GetWorkUnitsAsync(dailyContext));

        // Worst case: an intraday success recorded under the daily's EXACT key still does not count for
        // the daily loader.
        await h.Log.CompleteSuccessAsync(
            (await h.Log.BeginAsync(NucoreIntradayModule.Id, Guid.NewGuid(), dailyUnit.Key, dailyUnit.DisplayName, default))!,
            1, default);

        var handle = await h.Log.BeginAsync(NucoreModule.Id, dailyContext.RunId, dailyUnit.Key, dailyUnit.DisplayName, default);

        Assert.NotNull(handle); // opened, i.e. NOT skipped as already loaded
    }

    [Fact]
    public async Task TheDailyRunStartsDuringAWrite_TheUnitDoesNotComplete_AndTheRunStopsWithoutFailing()
    {
        // PositionSummary has rows, so its unit reaches the write, and the write is refused the way
        // NucoreTableSink refuses it once the daily run is seen (gate marked, NucoreYieldException).
        var ps = NucoreDescriptors.Find("PositionSummary")!;
        var row = FullRow(ps, new() { ["systemDate"] = "\"2026-12-22T00:00:00\"" });
        Func<HttpRequestMessage, (HttpStatusCode, string)> vendor = request =>
        {
            var uri = request.RequestUri!.ToString();
            if (IsProbe(uri)) return (HttpStatusCode.OK, ProbeEnvelope(ProbedDate(request)));
            return uri.Contains("/PositionSummary/", StringComparison.Ordinal)
                ? (HttpStatusCode.OK, $$"""{"success":true,"recordsReturned":1,"totalRecords":1,"pageSize":20000,"page":1,"totalPages":1,"data":[{{row}}]}""")
                : (HttpStatusCode.OK, EmptyEnvelope);
        };

        var settings = Intraday();
        var effective = settings.ApplyTo(Daily());
        var http = new StubHandler(vendor);
        var client = new HttpClient(http);
        var log = new FakeLoadLog();
        var writes = 0;

        NucorePipeline PipelineFor(NucoreEndpoint e, NucoreYieldGate gate) => new(
            e, new NucoreWorkUnitProvider(e, effective, NullLogger.Instance),
            new NucoreSourceReader(e, client, effective, NullLogger.Instance),
            new NucoreTableSink(e, effective.ConnectionString, NullLogger.Instance, NucoreWriteLockPolicy.Intraday(gate)),
            new NucoreWatermarkStore(effective.ConnectionString, NullLogger.Instance),
            log, effective, NullLogger.Instance, NucoreIntradayModule.Id, gate)
        {
            WriteOverride = (_, _) =>
            {
                writes++;
                gate.MarkYielded();
                throw new NucoreYieldException("the daily NUCORE run started");
            }
        };

        var runner = new NucoreIntradayRunner(settings, log, new FakeDailyRun(),
            new NucoreSystemDateDetector(new NucoreSourceReader(ps, client, effective, NullLogger.Instance),
                new FakeStore { Prior = D(12, 21), FirstSeenUtc = UtcNow.AddHours(-5) },
                settings.ProbeMaxSteps, settings.PostRollGraceMinutes, NullLogger.Instance),
            PipelineFor, NullLogger.Instance)
        {
            TodayCentral = () => D(12, 22),
            UtcNow = () => UtcNow
        };

        var result = await runner.RunAsync(Context());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(0, result.WorkUnitsFailed);
        Assert.Equal("Stopped early: the daily NUCORE run started", result.ErrorMessage);
        Assert.Equal(1, writes);

        // The interrupted unit is closed as NOT loaded, so neither the status view nor anything else
        // reads it as loaded; nothing after it was attempted.
        var unit = Assert.Single(log.Rows, r => r.Display != "SystemDate");
        Assert.Equal("PositionSummary 2026-12-22", unit.Display);
        Assert.False(unit.Ok);
        Assert.StartsWith("Not completed:", unit.Error);
        Assert.Single(http.Reads); // PnlExplain and the rest never asked
    }

    // =============================================================== yielding & locks

    [Fact]
    public async Task DailyRunInProgress_IntradayExitsSuccessfully_WithoutARequestOrARow()
    {
        var h = Build(Vendor(_ => true), today: D(12, 22), dailyRun: new FakeDailyRun { FalseFor = 0 });

        var result = await h.Runner.RunAsync(Context());

        Assert.True(result.Success);
        Assert.Equal(NucoreIntradayRunner.SkippedDailyRunning, result.ErrorMessage);
        Assert.Empty(h.Http.Requests);
        Assert.Empty(h.Log.Rows);
    }

    [Fact]
    public async Task DailyRunStartsMidRun_IntradayStopsBeforeItsNextUnit_AndDoesNotFail()
    {
        // Question 1: the runner's start check. 2: PositionSummary's unit. 3: PnlExplain's unit.
        // From question 4 (CurveScalars) on, the daily run is going.
        var daily = new FakeDailyRun { FalseFor = 3 };
        var h = Build(Vendor(d => d <= D(12, 22)), today: D(12, 22), dailyRun: daily,
            store: new FakeStore { Prior = D(12, 21), FirstSeenUtc = UtcNow.AddHours(-5) });

        var result = await h.Runner.RunAsync(Context());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(0, result.WorkUnitsFailed);
        Assert.Equal("Stopped early: the daily NUCORE run started", result.ErrorMessage);
        Assert.Equal(new[] { "PnlExplain 2026-12-22", "PositionSummary 2026-12-22" }, UnitsRead(h.Log));
        Assert.Equal(4, daily.Calls); // once seen, the gate never asks again
        Assert.True(result.WorkUnitsSkipped >= 5);
    }

    [Fact]
    public void TheDailyRunIsNeverBlockedByTheIntradayLock_TheyAreDifferentLoaders()
    {
        // The overlap guard and the dispatcher's "already running" check use DataLoader:<LoaderId>.
        var modules = ModuleDiscovery.Discover(NullLogger.Instance, new[] { typeof(NucoreModule).Assembly });
        Assert.Contains(modules, m => m.LoaderId == "NUCORE");
        Assert.Contains(modules, m => m.LoaderId == "NUCORE_Intraday");
        Assert.NotEqual(NucoreModule.Id, NucoreIntradayModule.Id);
    }

    [Fact]
    public void TheYieldCheck_AsksAboutTheDailyLoader_NotItself()
    {
        using var cmd = SqlNucoreDailyRunProbe.BuildCommand(null);
        Assert.Equal("core.usp_IsLoaderRunning", cmd.CommandText);
        Assert.Equal("NUCORE", cmd.Parameters["@LoaderName"].Value);
    }

    [Theory]
    // Daily: waits for the lock, never yields.
    [InlineData(0, false, false, "Proceed")]
    [InlineData(1, false, false, "Proceed")]
    [InlineData(-1, false, false, "Fail")]
    [InlineData(-3, false, false, "Fail")]
    // Intraday: never waits; yields only when the daily run is really going.
    [InlineData(0, true, false, "Proceed")]
    [InlineData(0, true, true, "Yield")]
    [InlineData(-1, true, true, "Yield")]   // the daily run is writing this table
    [InlineData(-1, true, false, "Fail")]   // something else holds the lock: loud, not a silent "yield"
    [InlineData(-3, true, false, "Fail")]
    [InlineData(-999, true, false, "Fail")]
    public void WriteLockDecision(int code, bool yieldsToDaily, bool dailyRunning, string expected) =>
        Assert.Equal(expected, NucoreWriteLock.Decide(code, yieldsToDaily, dailyRunning).ToString());

    [Fact]
    public void WriteLockPolicies()
    {
        // The daily waits as long as its write may already wait behind any blocking (its command timeout).
        var daily = NucoreWriteLockPolicy.Daily(new NucoreSettings().WriteLockTimeoutSeconds);
        Assert.Equal(300_000, daily.TimeoutMs);
        Assert.False(daily.YieldsToDaily);

        var intraday = NucoreWriteLockPolicy.Intraday(new NucoreYieldGate(new FakeDailyRun()));
        Assert.Equal(0, intraday.TimeoutMs);
        Assert.True(intraday.YieldsToDaily);

        // One lock per table, shared by both processes.
        Assert.Equal("NUCORE:Write:dbo.usp_MergePositionSummary",
            NucoreWriteLockPolicy.ResourceFor(NucoreDescriptors.Find("PositionSummary")!.MergeProc));
    }

    // ============================================================ doubled-read guard

    private static NucoreRow Row(int id) => new() { Values = new object[] { new DateTime(2026, 12, 22), id, "x", DBNull.Value } };

    private static List<NucoreRow> Rows(int distinct, int repeats) =>
        Enumerable.Range(0, distinct).Select(Row).Concat(Enumerable.Range(0, repeats).Select(i => Row(i % distinct))).ToList();

    [Theory]
    [InlineData(16_965, 35, true)]   // a normal day: 0.2%
    [InlineData(800, 200, true)]     // exactly 20%: allowed
    [InlineData(799, 201, false)]    // 20.1%: refused
    [InlineData(8_500, 8_500, false)] // doubled
    public void Guard_Threshold(int distinct, int repeats, bool passes)
    {
        var problem = new NucoreDoubledReadGuard(20).Check(Rows(distinct, repeats));
        Assert.Equal(passes, problem is null);
        if (!passes) Assert.Contains("doubled read", problem);
    }

    [Fact]
    public void Guard_AppliesToPositionSummaryOnly_AndZeroSwitchesItOff()
    {
        Assert.NotNull(NucoreDoubledReadGuard.For(NucoreDescriptors.Find("PositionSummary")!, 20));
        Assert.Null(NucoreDoubledReadGuard.For(NucoreDescriptors.Find("PositionSummary")!, 0));
        foreach (var other in new[] { "PnlExplain", "RtHourlyPositions", "TradeBlotterView", "ProductSpecCurves", "CurveScalars" })
            Assert.Null(NucoreDoubledReadGuard.For(NucoreDescriptors.Find(other)!, 20));
    }

    [Fact]
    public async Task Guard_ADoubledPositionSummaryRead_FailsBeforeAnythingIsWritten()
    {
        var ps = NucoreDescriptors.Find("PositionSummary")!;
        var row = FullRow(ps, new() { ["systemDate"] = "\"2026-12-22T00:00:00\"" });
        var body = $$"""{"success":true,"recordsReturned":4,"totalRecords":4,"pageSize":20000,"page":1,"totalPages":1,"data":[{{row}},{{row}},{{row}},{{row}}]}""";
        var unit = new NucoreWorkUnit { Endpoint = ps, Date = D(12, 22), IsHot = true, ResumeKey = "k" };
        var written = new List<NucoreRow>();
        Func<IReadOnlyList<NucoreRow>, CancellationToken, Task<int>> write = (b, _) => { written.AddRange(b); return Task.FromResult(b.Count); };

        var guarded = new NucoreSourceReader(ps, new HttpClient(new StubHandler(_ => (HttpStatusCode.OK, body))), Daily(),
            NullLogger.Instance, NucoreDoubledReadGuard.For(ps, 20));
        var ex = await Assert.ThrowsAsync<NucoreContractException>(() => guarded.ReadAsync(unit, null, write, default));
        Assert.Contains("3 of 4 rows (75.0%)", ex.Message);
        Assert.Empty(written);

        // Without the guard the same read is written, as before the guard existed.
        var unguarded = new NucoreSourceReader(ps, new HttpClient(new StubHandler(_ => (HttpStatusCode.OK, body))), Daily(),
            NullLogger.Instance);
        await unguarded.ReadAsync(unit, null, write, default);
        Assert.Equal(4, written.Count);
    }

    // ===================================================================== settings

    [Fact]
    public void Settings_ApplyToOverridesACopy_AndTheBudgetsAreCoupled()
    {
        var daily = Daily();
        var intraday = new NucoreIntradaySettings();
        var effective = intraday.ApplyTo(daily);

        Assert.Equal(120, effective.HttpTimeoutSeconds);
        Assert.Equal(2, effective.RetryCount);
        Assert.Equal(420, effective.WorkUnitTimeoutSeconds);
        Assert.Equal(daily.ConnectionString, effective.ConnectionString);
        Assert.Equal(daily.BaseUrl, effective.BaseUrl);
        Assert.Equal(300, daily.HttpTimeoutSeconds); // the daily settings are untouched

        // The coupling that bit EIA: retries are serial, so the worst case must fit the unit budget.
        Assert.True((intraday.RetryCount + 1) * intraday.HttpTimeoutSeconds <= intraday.WorkUnitTimeoutSeconds);

        // Empty by default: the binder APPENDS appsettings' list to a pre-filled one.
        Assert.Empty(intraday.EnabledEndpoints);
    }

    [Fact]
    public void Intraday_ShipsEnabled_Watched_AndDeadlined()
    {
        // A new loader ships live in config. The dispatcher's schedule row, not this list, is what
        // starts it, so the release alone runs nothing until the owner enables core.LoaderSchedule.
        using var doc = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(RepoPaths.RepoRoot, "src", "DataLoader.Host", "appsettings.json")),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var platform = doc.RootElement.GetProperty("Platform");
        const string id = NucoreIntradayModule.Id;

        Assert.Contains(id, platform.GetProperty("EnabledLoaders").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(8, platform.GetProperty("RunDeadlineMinutes").GetProperty(id).GetInt32());

        // 1 h from the last SUCCESS, tighter than the house cadence + 2 h on purpose (NUCORE.md §8.5).
        var watch = platform.GetProperty("Watchdog").GetProperty("Loaders").GetProperty(id);
        Assert.Equal(1, watch.GetProperty("MaxGapHours").GetDouble());
        Assert.True(watch.GetProperty("GapFromLastSuccess").GetBoolean());
        Assert.False(watch.GetProperty("ReportFailedRuns").GetBoolean());
        Assert.False(watch.TryGetProperty("Enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False);
    }

    // ======================================================================= helpers

    private static string FullRow(NucoreEndpoint endpoint, Dictionary<string, string> overrides)
    {
        var parts = new List<string>(endpoint.Columns.Count);
        foreach (var column in endpoint.Columns)
        {
            if (overrides.TryGetValue(column.JsonName, out var supplied)) { parts.Add($"\"{column.JsonName}\":{supplied}"); continue; }
            if (column.Nullable) { parts.Add($"\"{column.JsonName}\":null"); continue; }

            var value = column.Kind switch
            {
                NucoreColumnKind.String => "\"x\"",
                NucoreColumnKind.DateTime => "\"2026-10-14T00:00:00\"",
                NucoreColumnKind.DateTimeOffset => "\"2026-10-14T00:00:00+00:00\"",
                NucoreColumnKind.Int32 or NucoreColumnKind.Int64 => "0",
                NucoreColumnKind.Decimal => "0",
                NucoreColumnKind.Boolean => "false",
                NucoreColumnKind.Guid => "\"00000000-0000-0000-0000-000000000000\"",
                _ => "null"
            };
            parts.Add($"\"{column.JsonName}\":{value}");
        }
        return "{" + string.Join(",", parts) + "}";
    }
}
