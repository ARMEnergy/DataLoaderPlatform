using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.ERCOT.Tests;

/// <summary>
/// CODE_TESTER additions (design §12 "Tests to pin", the §4 status matrices, the §5.9 completeness rows): rules
/// the first 314 tests did not pin, or pinned only through a static helper and not through the reader or the
/// client. Each test names the rule it pins. No network, no SQL Server: stub transports and fake writers.
/// </summary>
public class ErcotCoverageGapTests
{
    private static readonly ErcotWindows W = Make.Windows(Make.Settings(), new DateTime(2026, 12, 17, 9, 7, 30));

    private static readonly ErcotRequest AslDay =
        ErcotRequest.Range(ErcotReports.Asl.ApiPath, "operatingDay", "DATE", new DateTime(2026, 12, 14), new DateTime(2026, 12, 14));

    private static string Api(SentRequest r, ErcotReport report, IEnumerable<object?[]> rows, long? totalRecords = null) =>
        Envelope.Build(Envelope.Fields(report), rows, Envelope.EchoOf(r), totalRecords: totalRecords);

    private static object?[] AslCells(AslRow a) => new object?[]
    {
        ErcotTime.Date(a.OperatingDay), $"{a.HourEnding:00}:00", 1.5, 2.5, 3.5, 4.5, 12.0, a.Dst
    };

    private static object?[] LfsaCells(ForecastRow f) => new object?[]
    {
        ErcotTime.Iso(f.PostedWall), ErcotTime.Date(f.DeliveryDate), $"{f.HourEnding}:00", 1.25, f.Model, f.Dst
    };

    private static IEnumerable<object?[]> DamRows(DateTime d, int points) =>
        ErcotTime.DayLabels(d, 3, true).SelectMany(l => Enumerable.Range(0, points)
            .Select(p => new object?[] { ErcotTime.Date(d), $"{l.HourEnding:00}:00", $"P{p:0000}", 30.25, l.Repeat }));

    private static ErcotWorkUnit AslUnit(DateTime d) => new()
    {
        Report = ErcotReports.Asl, Kind = ErcotUnitKind.AslDay, Tier = ErcotTier.DailyPass, ResumeKey = ErcotKeys.AslHot(d, W.Slot), Day = d, Label = "t"
    };

    private static ErcotWorkUnit DamUnit(DateTime d) => new()
    {
        Report = ErcotReports.DamSpp, Kind = ErcotUnitKind.DamDay, Tier = ErcotTier.DailyPass, ResumeKey = ErcotKeys.DamSppHot(d, W.Slot), Day = d, Label = "t"
    };

    private static ErcotWorkUnit PostDay(ErcotReport r, DateTime d) => new()
    {
        Report = r, Kind = ErcotUnitKind.ForecastWindow, Tier = ErcotTier.DailyPass, ResumeKey = ErcotKeys.ForecastPostDayHot(r, d, W.Slot),
        Day = d, From = d, To = d.AddDays(1).AddSeconds(-1), WholeDay = true, Label = "t"
    };

    private static ErcotWorkUnit CorrectionsHot(ErcotCorrectionEndpoint e) => new()
    {
        Report = ErcotReports.Corrections, Kind = ErcotUnitKind.CorrectionsWindow, Tier = ErcotTier.DailyPass, Endpoint = e,
        ResumeKey = ErcotKeys.CorrectionsHot(e, W.Slot), From = W.CorrectionsHotFrom, To = W.CorrectionsHotTo, Label = "t"
    };

    private static ErcotEnvelope Open(string json) => ErcotEnvelope.Open(Encoding.UTF8.GetBytes(json));

    private static ErcotEnvelope Gunzip(string fixture)
    {
        using var input = new GZipStream(new MemoryStream(RepoPaths.FixtureBytes(fixture)), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        input.CopyTo(ms);
        return ErcotEnvelope.Open(ms.ToArray());
    }

    // =================================================================================================
    // §4.2 data endpoint: scope, truncation, duplicates, contract failures through the client
    // =================================================================================================

    [Fact]
    public async Task Dam_ARowOutsideTheRequestedDay_FailsTheUnit_AndDiscardsWhatWasStaged()
    {
        // §4.2 "200, a row outside the scope (date, posting window): filter ignored → fail the unit, discard the stage".
        var d = new DateTime(2026, 12, 18);
        var rows = DamRows(d, 2).ToList();
        rows.Add(new object?[] { "2026-12-19", "01:00", "P0000", 30.25, false });
        var rig = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.DamSpp, rows)), Make.Settings(s => s.StageBatchRows = 1));

        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => rig.Reader.ReadAsync(DamUnit(d), W, CancellationToken.None));
        Assert.Contains("outside the requested day", ex.Message);
        var session = rig.Writers["arm.DamSettlementPointPrice"].Last;
        Assert.True(session.StageCalls > 0, "the in-scope rows before it were staged");
        Assert.True(session.Discarded);
        Assert.False(session.Applied);
    }

    [Fact]
    public void Forecast_ARowPostedOutsideTheWindow_FailsTheUnit()
    {
        var r = ErcotReports.LfStudyArea;
        var rows = ErcotCompletenessTests.LfPosting(r, new DateTime(2026, 12, 12, 5, 30, 0)).Select(LfsaCells);
        var env = Open(Envelope.Build(Envelope.Fields(r), rows, new Dictionary<string, string>()));
        var ex = Assert.Throws<ErcotUnitException>(() =>
            ErcotUnitReader.ReadForecastApi(env, r, new DateTime(2026, 12, 12), new DateTime(2026, 12, 12, 4, 59, 59), "t"));
        Assert.Contains("outside the window", ex.Message);
    }

    [Fact]
    public async Task Sced_ARowOutsideTheWindow_FailsTheUnit()
    {
        var rig = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.Sced, new[]
        {
            new object?[] { "2026-12-17T06:00:13", false, "HB_HOUSTON", 22.5 },
            new object?[] { "2026-12-17T05:55:13", false, "HB_HOUSTON", 22.5 }
        })));
        var unit = new ErcotWorkUnit
        {
            Report = ErcotReports.Sced, Kind = ErcotUnitKind.ScedWindow, Tier = ErcotTier.ScedRecent, ResumeKey = ErcotKeys.ScedRecent(W.Slot),
            From = new DateTime(2026, 12, 17, 6, 0, 0), To = new DateTime(2026, 12, 17, 9, 7, 30), Label = "t"
        };
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => rig.Reader.ReadAsync(unit, W, CancellationToken.None));
        Assert.Contains("outside the window", ex.Message);
        Assert.False(rig.Writers["arm.ScedLmp"].Last.Applied);
    }

    [Fact]
    public async Task Corrections_ACorrectionStampedOutsideTheWindow_FailsTheUnit()
    {
        // The hot window is 2026-12-08T00:00:00 .. 2026-12-18T23:59:59; a stamp of 12-01 means the filter was ignored.
        var e = ErcotCorrectionEndpoints.DamSpp;
        var rig = Make.Reader((r, _) => Http.Json(Envelope.Build(Envelope.Fields(e),
            new[] { new object?[] { "2026-11-28", 10, "HB_HOUSTON", 45.95, 45.96, "2026-12-01T10:00:00", false } }, Envelope.EchoOf(r))));
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => rig.Reader.ReadAsync(CorrectionsHot(e), W, CancellationToken.None));
        Assert.Contains("outside the window", ex.Message);
        Assert.False(rig.Writers["arm.PriceCorrection"].Last.Applied);
    }

    [Fact]
    public async Task RowsShortOfTotalRecords_FailAsTruncated_AndAreNeverApplied()
    {
        // §4.2 "200, rows ≠ totalRecords → truncated or unstable: fail the unit, retry next run".
        var d = new DateTime(2026, 12, 18);
        var dam = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.DamSpp, DamRows(d, 2), totalRecords: 49)));
        Assert.Contains("truncated", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            dam.Reader.ReadAsync(DamUnit(d), W, CancellationToken.None))).Message);
        Assert.False(dam.Writers["arm.DamSettlementPointPrice"].Last.Applied);
        Assert.True(dam.Writers["arm.DamSettlementPointPrice"].Last.Discarded);

        var day = new DateTime(2026, 12, 14);
        var asl = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.Asl, ErcotCompletenessTests.AslDay(day).Select(AslCells), totalRecords: 25)));
        Assert.Contains("truncated", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            asl.Reader.ReadAsync(AslUnit(day), W, CancellationToken.None))).Message);
        Assert.False(asl.Writers["arm.ActualSystemLoad"].Last.Applied);
    }

    [Fact]
    public async Task ADuplicateNaturalKeyInOneRead_FailsAsUnstable()
    {
        // §4.2 "a duplicate natural key → truncated or unstable: fail the unit".
        var day = new DateTime(2026, 12, 14);
        var aslRows = ErcotCompletenessTests.AslDay(day).Select(AslCells).ToList();
        aslRows.Add(aslRows[4]);
        var asl = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.Asl, aslRows)));
        Assert.Contains("appears twice", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            asl.Reader.ReadAsync(AslUnit(day), W, CancellationToken.None))).Message);
        Assert.False(asl.Writers["arm.ActualSystemLoad"].Last.Applied);

        var d = new DateTime(2026, 12, 18);
        var damRows = DamRows(d, 2).ToList();
        damRows.Add(damRows[0]);
        var dam = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.DamSpp, damRows)));
        Assert.Contains("appears twice", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            dam.Reader.ReadAsync(DamUnit(d), W, CancellationToken.None))).Message);
        Assert.False(dam.Writers["arm.DamSettlementPointPrice"].Last.Applied);

        var sced = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.Sced, new[]
        {
            new object?[] { "2026-12-17T06:00:13", false, "HB_HOUSTON", 22.5 },
            new object?[] { "2026-12-17T06:00:13", false, "HB_HOUSTON", 22.6 }
        })));
        var unit = new ErcotWorkUnit
        {
            Report = ErcotReports.Sced, Kind = ErcotUnitKind.ScedWindow, Tier = ErcotTier.ScedRecent, ResumeKey = ErcotKeys.ScedRecent(W.Slot),
            From = new DateTime(2026, 12, 17, 6, 0, 0), To = new DateTime(2026, 12, 17, 9, 7, 30), Label = "t"
        };
        Assert.Contains("appears twice", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            sced.Reader.ReadAsync(unit, W, CancellationToken.None))).Message);
    }

    [Theory]
    [InlineData("echo-value")]
    [InlineData("echo-injected")]
    [InlineData("pages")]
    [InlineData("fields")]
    public async Task AContractFailureThroughTheClient_IsOneRequest_NeverRetried_NeverARunOrReportStop(string kind)
    {
        // §4.2: an echo mismatch, totalPages > 1 and a field-set change all "fail the unit, no retry". The other
        // tests pin the static assertions; this pins that the CLIENT sends exactly one request for them.
        var rig = Make.Api((r, _) => Http.Json(kind switch
        {
            "echo-value" => Envelope.Build(Envelope.Fields(ErcotReports.Asl), Array.Empty<object?[]>(),
                new Dictionary<string, string> { ["operatingDayFrom"] = "2026-12-15", ["operatingDayTo"] = "2026-12-15" }),
            "echo-injected" => Envelope.Build(Envelope.Fields(ErcotReports.Asl), Array.Empty<object?[]>(),
                new Dictionary<string, string>(Envelope.EchoOf(r)) { ["deliveryDateFrom"] = "2026-12-17" }),
            "pages" => Envelope.Build(Envelope.Fields(ErcotReports.Asl), Array.Empty<object?[]>(), Envelope.EchoOf(r), totalRecords: 2_500_000, totalPages: 2),
            _ => Envelope.Build(Envelope.Fields(ErcotReports.Asl).Append(("newField", "STRING")).ToList(), Array.Empty<object?[]>(), Envelope.EchoOf(r))
        }));
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() =>
            rig.Client.GetDataAsync(AslDay, ErcotReports.Asl.Fields, Array.Empty<string>(), "t", CancellationToken.None));
        Assert.Contains("not retried", ex.Message);
        Assert.Single(rig.Stub.Requests);
        Assert.False(rig.Guard.IsTripped);
        Assert.False(rig.Circuit.IsOpen);
    }

    // =================================================================================================
    // §4.3 archive: the list's emilId, and what a good download is
    // =================================================================================================

    [Fact]
    public async Task ArchiveList_AWrongEmilIdFailsTheUnit_NotTheReport()
    {
        var from = new DateTime(2026, 12, 12, 4, 0, 0);
        var to = new DateTime(2026, 12, 12, 4, 59, 59);
        var wrong = Make.Api((_, _) => Http.Json(Make.ArchiveList("NP3-565-CD", (1309000004, "LFMODWEATHERZONE3565_csv", "2026-12-12T04:30:00.000"))));
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => wrong.Client.ListArchiveAsync("NP3-566-CD", from, to, "t", CancellationToken.None));
        Assert.Contains("emilId is not NP3-566-CD", ex.Message);
        Assert.Single(wrong.Stub.Requests);

        // Positive control: the right EMIL lists its document (the EMIL compares case-insensitively).
        var right = Make.Api((_, _) => Http.Json(Make.ArchiveList("NP3-566-CD", (1309000004, "LFMODSTUDYAREA3566_csv", "2026-12-12T04:30:00.000"))));
        var doc = Assert.Single(await right.Client.ListArchiveAsync("np3-566-cd", from, to, "t", CancellationToken.None));
        Assert.Equal(new DateTime(2026, 12, 12, 4, 30, 0), doc.PostedWall);
    }

    private static byte[] ZipOfEntries(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in entries)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                w.Write(content);
            }

        return ms.ToArray();
    }

    [Theory]
    [InlineData("no-disposition")]
    [InlineData("not-a-zip")]
    [InlineData("two-csv")]
    [InlineData("no-csv")]
    public async Task ArchiveDownload_NeedsDispositionAPkBodyAndExactlyOneCsv_ElseTheUnitFails(string kind)
    {
        // §4.3: "200 with Content-Disposition AND a body starting PK, and exactly one CSV inside; otherwise fail the
        // unit (retry next run). Never recorded as permanently missing" (and never a report stop).
        const string csv = "OperDay,HourEnding,NORTH,SOUTH,WEST,HOUSTON,TOTAL,DSTFlag\n10/30/2026,01:00,1,2,3,4,10,N";
        var rig = Make.Api((_, _) => kind switch
        {
            "no-disposition" => Http.Zip(Make.ZipOf("a.csv", csv), disposition: false),
            "not-a-zip" => Http.Zip(Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><error>Document not found</error>")),
            "two-csv" => Http.Zip(ZipOfEntries(("a.csv", csv), ("b.csv", csv))),
            _ => Http.Zip(ZipOfEntries(("a.xml", "<x/>")))
        });
        var doc = new ErcotArchiveDocument(1292996185, "ACTUALSYSLOADFZNP6346_csv", "2026-10-31T05:50:00.000", new DateTime(2026, 10, 31, 5, 50, 0));
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => rig.Client.DownloadArchiveCsvAsync("NP6-346-CD", doc, "t", CancellationToken.None));
        Assert.Contains("1292996185", ex.Message);
        Assert.Single(rig.Stub.Requests);

        // Positive control: the same document as a proper zip with one CSV reads.
        var good = Make.Api((_, _) => Http.Zip(Make.ZipOf("cdr.csv", csv)));
        var read = await good.Client.DownloadArchiveCsvAsync("NP6-346-CD", doc, "t", CancellationToken.None);
        Assert.Single(read.Rows);
    }

    // =================================================================================================
    // §4.4 MIS
    // =================================================================================================

    private static byte[] DocListWithout(int year)
    {
        var root = JsonNode.Parse(RepoPaths.FixtureBytes("mis/doclist_13061.json"))!;
        var list = root["ListDocsByRptTypeRes"]!["DocumentList"]!.AsArray();
        var item = list.Single(x => (string?)x!["Document"]!["FriendlyName"] == $"RTMLZHBSPP_{year}");
        list.Remove(item);
        return Encoding.UTF8.GetBytes(root.ToJsonString());
    }

    [Fact]
    public void DocList_AMissingPastYearFailsTheReport_TheCurrentYearMayBeAbsent()
    {
        // §4.4: "≥ 1 document per year from the first listed year to the current year − 1"; otherwise the report fails.
        var today = new DateTime(2026, 12, 17);
        var ex = Assert.Throws<ErcotUnitException>(() => ErcotMisClient.ParseAnnualList(DocListWithout(2015), ErcotReports.RtmHubZone, today));
        Assert.Contains("no document for 2015", ex.Message);

        // The current year's document is not required (it may not be published yet in early January).
        Assert.Equal(16, ErcotMisClient.ParseAnnualList(DocListWithout(2026), ErcotReports.RtmHubZone, today).Count);
    }

    [Fact]
    public async Task DocList_A503IsMaintenance_TheReportIsSkipped_AfterTheDocListRetry()
    {
        // §4.4: "HTML or 503 → MIS unavailable: the report is skipped this run with a warning, not a failure".
        var stub = new StubHandler((_, _) => Http.Status(503));
        var s = Make.Settings();
        var mis = new ErcotMisClient(Make.Plain(stub, s, ErcotHttp.MisHandlers), s, new ListLogger());
        await Assert.ThrowsAsync<ErcotMisUnavailableException>(() =>
            mis.GetAnnualDocumentsAsync(ErcotReports.RtmHubZone, new DateTime(2026, 12, 17), CancellationToken.None));
        Assert.Equal(ErcotHttp.DocListRetryCount + 1, stub.Requests.Count);
    }

    private sealed class MaintenanceDocs : IErcotEnumerationSource
    {
        public Task<long> ProbeDayAsync(ErcotReport report, DateTime day, CancellationToken ct) => Task.FromResult(0L);

        public Task<IReadOnlyList<MisDocument>> DocListAsync(ErcotReport report, DateTime today, CancellationToken ct) =>
            throw new ErcotMisUnavailableException("MIS doc list 13061: HTTP 503 (maintenance)");
    }

    private sealed class EmptyHistory : IErcotLoadHistory
    {
        public Task<ErcotHistory> ReadAsync(DateTime failedSinceUtc, CancellationToken ct) =>
            Task.FromResult(new ErcotHistory(true, new HashSet<string>(StringComparer.Ordinal)));
    }

    private sealed class NoAnnual : IErcotAnnualState
    {
        public Task<ErcotAppliedAnnual> ReadAsync(CancellationToken ct) => Task.FromResult(new ErcotAppliedAnnual(true, new Dictionary<(int, int), long>()));
    }

    private sealed class OkRunner : IErcotUnitRunner
    {
        public List<string> Ran { get; } = new();

        public Task<ErcotUnitOutcome> ReadAsync(ErcotWorkUnit unit, ErcotWindows w, CancellationToken ct)
        {
            lock (Ran) Ran.Add(unit.Key);
            return Task.FromResult(new ErcotUnitOutcome(1, new StagedScopeApplyResult(1, 0, 0), Array.Empty<string>()));
        }
    }

    [Fact]
    public async Task AMisMaintenanceAnswer_SkipsTheAnnualReportWithAWarning_AndTheRunStillSucceeds()
    {
        var s = Make.Settings(x =>
        {
            x.MaxConcurrentWorkUnits = 1;
            x.EnabledReports.Clear();
            x.EnabledReports.AddRange(new[] { "rtm-hubzone", "fuelmix" });
        });
        var runner = new OkRunner();
        var log = new FakeLoadLog();
        var logger = new ListLogger();
        var pipeline = new ErcotPipeline(s, new ErcotWorkUnitProvider(s), runner, new MaintenanceDocs(), new EmptyHistory(), new NoAnnual(), log,
            new ErcotRunGuard(), new ErcotApiCircuit(60), TimeProvider.System, logger);
        var start = new DateTime(2026, 12, 17, 9, 7, 0);
        var result = await pipeline.ExecuteAsync(Make.Context(start), Make.Windows(s, start));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(log.Begun, k => k.StartsWith("rtm-hubzone", StringComparison.Ordinal));
        Assert.Empty(log.Failed);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains("MIS unavailable"));
        Assert.Contains("fuelmix;run=2026121709", runner.Ran);
    }

    // =================================================================================================
    // §4.5 dashboard
    // =================================================================================================

    private static readonly DateTime DashboardStartUtc = new(2026, 12, 16, 19, 40, 0, DateTimeKind.Utc);

    private static string Interval(string stamp, IEnumerable<string> fuels) =>
        $"\"{stamp}\":{{{string.Join(",", fuels.Select((f, i) => $"\"{f}\":{{\"gen\":{100 + i}.5}}"))}}}";

    private static byte[] Dashboard(params string[] intervals) => Encoding.UTF8.GetBytes(
        "{\"lastUpdated\":\"2026-12-16 13:36:00-0600\",\"monthlyCapacity\":{\"Wind\":40000},\"data\":{\"2026-12-16\":{" +
        string.Join(",", intervals) + "}}}");

    [Fact]
    public void FuelMix_NoDataObjectFails()
    {
        var ex = Assert.Throws<ErcotUnitException>(() => ErcotFuelMix.Parse(
            "{\"lastUpdated\":\"2026-12-16 13:36:00-0600\",\"monthlyCapacity\":{\"Wind\":1}}"u8.ToArray(), DashboardStartUtc, new List<string>()));
        Assert.Contains("no data", ex.Message);
    }

    [Fact]
    public void FuelMix_AKnownFuelMissingFromAnInterval_IsNoRow_NeverZero_AndIsWarned()
    {
        // §4.5 / decision C: "A known fuel missing from an interval → stored as missing (no row), warning; never 0".
        var withoutHydro = ErcotFuelMix.KnownFuels.Where(f => f != "Hydro");
        var warnings = new List<string>();
        var read = ErcotFuelMix.Parse(Dashboard(
            Interval("2026-12-16 13:30:00-0600", ErcotFuelMix.KnownFuels),
            Interval("2026-12-16 13:35:00-0600", withoutHydro)), DashboardStartUtc, warnings);

        Assert.Equal(19, read.Rows.Count);
        var at1335 = new DateTimeOffset(2026, 12, 16, 13, 35, 0, TimeSpan.FromHours(-6));
        Assert.DoesNotContain(read.Rows, r => (DateTimeOffset)r[0]! == at1335 && (string)r[1]! == "Hydro");
        Assert.Single(read.Rows, r => (DateTimeOffset)r[0]! != at1335 && (string)r[1]! == "Hydro");
        Assert.Equal(1, read.MissingKnownFuels);
        Assert.Contains(warnings, w => w.StartsWith("1 known fuel value(s) missing across 2 interval(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FuelMix_AnUnknownFuelIsStored_AndWarnedOncePerRun()
    {
        // §4.5: "An unknown fuel → stored (long table), warning once per run, not mapped to Mako until seeded".
        var body = Dashboard(Interval("2026-12-16 13:30:00-0600", ErcotFuelMix.KnownFuels.Append("Batteries")));
        var w = Make.Windows(Make.Settings(), new DateTime(2026, 12, 16, 13, 40, 0));
        var rig = Make.Reader((_, _) => Http.Status(404), dashboard: (_, _) => Http.Json(Encoding.UTF8.GetString(body)));
        ErcotWorkUnit Unit(string key) => new() { Report = ErcotReports.FuelMix, Kind = ErcotUnitKind.FuelMix, Tier = ErcotTier.FuelMix, ResumeKey = key, Label = "t" };

        var first = await rig.Reader.ReadAsync(Unit("fuelmix;run=2026121613"), w, CancellationToken.None);
        var second = await rig.Reader.ReadAsync(Unit("fuelmix;run=2026121614"), w, CancellationToken.None);

        Assert.Single(first.Warnings, x => x.Contains("unknown fuel 'Batteries'"));
        Assert.DoesNotContain(second.Warnings, x => x.Contains("unknown fuel"));
        Assert.All(rig.Writers["arm.FuelMix"].Sessions, s => Assert.Contains(s.Rows, r => (string)r[1]! == "Batteries"));
        Assert.Equal(11, rig.Writers["arm.FuelMix"].Last.StagedRows);
    }

    [Fact]
    public async Task Dashboard_A403StopsTheFuelMixPipeline_A503IsRetried()
    {
        // §4.5: "403 / 429 → stop the fuel-mix pipeline for this run; 5xx / timeout → transient: retry".
        var s = Make.Settings();
        var forbidden = new StubHandler((_, _) => Http.Status(403));
        await Assert.ThrowsAsync<ErcotReportStopException>(() =>
            ErcotFuelMix.FetchAsync(Make.Plain(forbidden, s, ErcotHttp.DashboardHandlers), s, CancellationToken.None));
        Assert.Single(forbidden.Requests);

        var flaky = new StubHandler((_, n) => n == 1 ? Http.Status(503) : Http.Json("{}"));
        var body = await ErcotFuelMix.FetchAsync(Make.Plain(flaky, s, ErcotHttp.DashboardHandlers), s, CancellationToken.None);
        Assert.Equal("{}", Encoding.UTF8.GetString(body));
        Assert.Equal(2, flaky.Requests.Count);
    }

    // =================================================================================================
    // §5.9 completeness: the posting day on DST days, SCED day edges, annual missing day / per-sheet header
    // =================================================================================================

    [Theory]
    [InlineData("2026-12-12", 24, -1)]
    [InlineData("2026-03-08", 23, 2)]
    [InlineData("2026-11-01", 23, 1)]
    public void PostDay_ExpectsEveryHour_23OnTheSpringForwardDay_23FromTheDataEndpointOnTheFallBackDay(string day, int count, int absentHour)
    {
        // §5.3.2 / §5.9 "Posting day: every expected posting (24 / 23 / 23 + archive pair)".
        var d = DateTime.Parse(day, CultureInfo.InvariantCulture);
        foreach (var r in ErcotReports.Forecasts)
        {
            var hours = ErcotUnitReader.ExpectedPostingHours(PostDay(r, d), W, r.Forecast!);
            Assert.Equal(count, hours.Count);
            Assert.All(hours, h => Assert.Equal(d, h.Day));
            Assert.DoesNotContain(hours, h => h.Hour == absentHour);
        }
    }

    [Fact]
    public void Recent_ExpectsOnlyTheOverduePostings_ThoseNominallyPostedBeforeRepairAfterMinutes()
    {
        // §5.3.1: an incomplete posting still loading is skipped; only one older than RepairAfterMinutes is repaired.
        var s = Make.Settings();
        var w = Make.Windows(s, new DateTime(2026, 12, 17, 9, 7, 30));
        var inputs = ErcotProviderInputs.Empty(new ErcotHistory(true, new HashSet<string>(StringComparer.Ordinal)));
        foreach (var r in ErcotReports.Forecasts)
        {
            var recent = Assert.Single(new ErcotWorkUnitProvider(s).Build(r, w, inputs).Units, u => u.Tier == ErcotTier.ForecastRecent);
            Assert.Equal(new DateTime(2026, 12, 17, 6, 0, 0), recent.From);
            // Cutoff 07:07:30: LF's 06:30 and WPP/solar's 06:55 are overdue; 07:30 / 07:55 are still landing.
            Assert.Equal(new[] { 6 }, ErcotUnitReader.ExpectedPostingHours(recent, w, r.Forecast!).Select(h => h.Hour));
        }

        var eager = Make.Settings(x => x.RepairAfterMinutes = 0);
        var we = Make.Windows(eager, new DateTime(2026, 12, 17, 9, 7, 30));
        var unit = Assert.Single(new ErcotWorkUnitProvider(eager).Build(ErcotReports.LfStudyArea, we, inputs).Units, u => u.Tier == ErcotTier.ForecastRecent);
        Assert.Equal(new[] { 6, 7, 8 }, ErcotUnitReader.ExpectedPostingHours(unit, we, ErcotReports.LfStudyArea.Forecast!).Select(h => h.Hour));
    }

    [Fact]
    public async Task PostDay_TheSpringForwardDay_23CompletePostings_AreAppliedWithNoArchiveRequestForHour02()
    {
        var r = ErcotReports.LfStudyArea;
        var d = new DateTime(2026, 3, 8);
        var all = Enumerable.Range(0, 24).Where(h => h != 2).SelectMany(h => ErcotCompletenessTests.LfPosting(r, d.AddHours(h).AddMinutes(30))).ToList();
        var rig = Make.Reader((req, _) => req.Uri.AbsolutePath.EndsWith("lf_by_model_study_area", StringComparison.Ordinal)
            ? Http.Json(Api(req, r, all.Select(LfsaCells)))
            : Http.Json(Make.ArchiveList("NP3-566-CD")));

        var outcome = await rig.Reader.ReadAsync(PostDay(r, d), W, CancellationToken.None);
        var s = rig.Writers["arm.LoadForecastStudyArea"].Last;
        Assert.True(s.Applied);
        Assert.Equal(23 * 764, s.StagedRows); // 4 models × (23 labels on 03-08 + 7 × 24)
        Assert.Single(rig.Api.Stub.Requests);
        Assert.DoesNotContain(outcome.Warnings, x => x.Contains("archive"));
    }

    [Fact]
    public void RealData_LfsaSpringForward2026_23PostingsWithoutA0230_EachOnTheLfSpringLabels()
    {
        // Cut from scratchpad/probes/ERCOT/api/lfsa_spring_postday.json (model E, posted 2026-03-08, 4,393 rows).
        // Real data for the LF side of §3.2: LF labels the spring day 1, 2, 4..24 (absent HE 03) and posts no 02:30.
        var r = ErcotReports.LfStudyArea;
        var d = new DateTime(2026, 3, 8);
        var env = Gunzip("api/lfsa_spring_2026_postday_model_e.json.gz");
        Assert.Equal(4393, env.TotalRecords);

        var (postings, discarded) = ErcotUnitReader.ReadForecastApi(env, r, d, d.AddDays(1).AddSeconds(-1), "t");
        Assert.Equal(0, discarded);
        Assert.Equal(23, postings.Count);
        Assert.Equal(ErcotUnitReader.ExpectedPostingHours(PostDay(r, d), W, r.Forecast!).Select(h => h.Hour),
            postings.Keys.Select(p => p.Hour).OrderBy(h => h));

        var labels = Enumerable.Range(0, 8).SelectMany(i => ErcotTime.DayLabels(d.AddDays(i), r.SpringAbsentHour, r.Forecast!.FallBackRepeat)).ToList();
        Assert.Equal(191, labels.Count);
        foreach (var p in postings.Values)
        {
            Assert.All(p.Rows, x => Assert.Equal("E", x.Model));
            Assert.Equal(labels, p.Rows.Select(x => x.Label).OrderBy(l => l));
        }
    }

    [Theory]
    [InlineData(0, 0, true)]   // 00:00:12 .. 23:55:12
    [InlineData(14, 0, true)]  // first run 14.2 min after 00:00
    [InlineData(16, 0, false)] // first run 16.2 min after 00:00
    [InlineData(0, 10, true)]  // last run 23:45:12, 14.8 min before 24:00
    [InlineData(0, 15, false)] // last run 23:40:12, 19.8 min before 24:00
    public void Sced_TheFirstRunWithin15MinOf0000_TheLastWithin15MinOf2400(int lateStartMinutes, int earlyEndMinutes, bool complete)
    {
        // §5.9 SCED day: "first within 15 min of 00:00, last within 15 min of 24:00".
        var d = new DateTime(2026, 12, 15);
        var runs = new Dictionary<(DateTime, bool), int>();
        for (var t = d.AddMinutes(lateStartMinutes).AddSeconds(12); t < d.AddDays(1).AddMinutes(-earlyEndMinutes); t = t.AddMinutes(5))
            runs[(t, false)] = 1000;
        var check = ErcotCompleteness.ScedDay(ErcotCompleteness.ScedStats(d, runs), 15, Array.Empty<ErcotKnownVendorGap>(), out _);
        Assert.True(check.Complete == complete, check.Reason);
    }

    private static async Task<(AnnualParseResult Parsed, AnnualCompleteness Completeness)> ReadAnnual(byte[] xlsx, ErcotReport r, int year)
    {
        var completeness = new AnnualCompleteness(r, Array.Empty<ErcotKnownVendorGap>());
        var parsed = await ErcotAnnualReader.ReadAsync(new MemoryStream(xlsx), r, year, completeness, (_, _) => Task.CompletedTask, "t", CancellationToken.None);
        return (parsed, completeness);
    }

    private static XlsxBuilder DamDays(XlsxBuilder b, params DateTime[] days)
    {
        foreach (var day in days)
            foreach (var l in ErcotTime.DayLabels(day, 3, true))
                b.Row(day.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture), $"{l.HourEnding:00}:00", l.Repeat ? "Y" : "N", "HB_HOUSTON", 30.5m);
        return b;
    }

    [Fact]
    public async Task Annual_ADayMissingBetweenTheFirstAndTheLast_IsIncomplete()
    {
        // §5.9 annual year: "every day from the file's first date to its last is present".
        var header = ErcotAnnualReader.DamHeader.Cast<object?>().ToArray();
        var gap = DamDays(new XlsxBuilder().Sheet("Jan").Row(header), new DateTime(2025, 1, 1), new DateTime(2025, 1, 3));
        var (_, c) = await ReadAnnual(gap.Build(), ErcotReports.DamHubZone, 2025);
        var check = c.Check(2025, new DateTime(2025, 1, 5), final: false);
        Assert.False(check.Complete);
        Assert.Contains("day 2025-01-02 is missing", check.Reason);

        var full = DamDays(new XlsxBuilder().Sheet("Jan").Row(header), new DateTime(2025, 1, 1), new DateTime(2025, 1, 2), new DateTime(2025, 1, 3));
        var (_, ok) = await ReadAnnual(full.Build(), ErcotReports.DamHubZone, 2025);
        Assert.True(ok.Check(2025, new DateTime(2025, 1, 5), final: false).Complete);
    }

    [Fact]
    public async Task Annual_TheHeaderIsCheckedOnEverySheet_NotOnlyTheFirst()
    {
        // §5.6: "Header row of every sheet must match exactly."
        var b = DamDays(new XlsxBuilder().Sheet("Jan").Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray()), new DateTime(2025, 1, 1));
        b.Sheet("Feb").Row("Delivery Date", "Hour Ending", "DST Flag", "Settlement Point", "Settlement Point Price");
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => ReadAnnual(b.Build(), ErcotReports.DamHubZone, 2025));
        Assert.Contains("sheet Feb header column 3", ex.Message);
    }

    [Fact]
    public async Task Annual_ASparseSerialDateRowThatHasAPointAndAPrice_Fails_CellsArePlacedByTheirReference()
    {
        // §5.6 + §7.3: a non-text date is skipped ONLY as the trailer (point AND price empty). Here A (a serial date),
        // E (the point) and G (the price) are the only cells: placed by their r reference the point and price are
        // present, so it fails. A reader placing cells by position would see E/G empty and skip it as a trailer.
        var b = new XlsxBuilder().Sheet("Oct_16").Row(ErcotAnnualReader.RtmHeader.Cast<object?>().ToArray());
        b.RawRow("<row r=\"{r}\"><c r=\"A{r}\"><v>41640</v></c><c r=\"E{r}\" t=\"inlineStr\"><is><t>HB_HOUSTON</t></is></c><c r=\"G{r}\"><v>24.33</v></c></row>");
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => ReadAnnual(b.Build(), ErcotReports.RtmHubZone, 2013));
        Assert.Contains("not MM/dd/yyyy text", ex.Message);
    }

    // =================================================================================================
    // KnownVendorGaps on the forecast and DAM paths (§5.3, §5.9, §11.1)
    // =================================================================================================

    [Fact]
    public async Task PostDay_APostingShortAtEverySource_FailsUntilListedWithItsExactRowCount_ThenIsAppliedAsServed()
    {
        var r = ErcotReports.LfStudyArea;
        var d = new DateTime(2026, 12, 12);
        var shortAt = d.AddHours(4).AddMinutes(30);
        var all = Enumerable.Range(0, 24).SelectMany(h => ErcotCompletenessTests.LfPosting(r, d.AddHours(h).AddMinutes(30))).ToList();
        var served = all.Where(x => x.PostedWall != shortAt).Concat(all.Where(x => x.PostedWall == shortAt).Take(700)).ToList();
        HttpResponseMessage Respond(SentRequest req, int n) => req.Uri.AbsolutePath.EndsWith("lf_by_model_study_area", StringComparison.Ordinal)
            ? Http.Json(Api(req, r, served.Select(LfsaCells)))
            : Http.Json(Make.ArchiveList("NP3-566-CD"));
        ErcotKnownVendorGap Gap(int rows) => new() { Report = "lf-study-area", PostedWall = shortAt, ObservedRows = rows, Reason = "short at MIS too" };

        var unlisted = Make.Reader(Respond);
        Assert.Contains("2026-12-12 04:xx", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            unlisted.Reader.ReadAsync(PostDay(r, d), W, CancellationToken.None))).Message);

        var wrongCount = Make.Reader(Respond, Make.Settings(s => s.KnownVendorGaps.Add(Gap(699))));
        await Assert.ThrowsAsync<ErcotUnitException>(() => wrongCount.Reader.ReadAsync(PostDay(r, d), W, CancellationToken.None));

        var listed = Make.Reader(Respond, Make.Settings(s => s.KnownVendorGaps.Add(Gap(700))));
        var outcome = await listed.Reader.ReadAsync(PostDay(r, d), W, CancellationToken.None);
        Assert.Equal(23 * 768 + 700, listed.Writers["arm.LoadForecastStudyArea"].Last.StagedRows);
        Assert.Contains(outcome.Warnings, x => x.Contains("short at every source") && x.Contains("KnownVendorGaps"));
    }

    [Fact]
    public async Task Dam_AnIncompleteDay_FailsUntilListedWithItsRowCount_ThenPassesWithAWarning()
    {
        var d = new DateTime(2026, 12, 15);
        var rows = DamRows(d, 2).Where(x => !((string)x[2]! == "P0001" && (string)x[1]! == "24:00")).ToList();
        Assert.Equal(47, rows.Count);
        HttpResponseMessage Respond(SentRequest req, int n) => Http.Json(Api(req, ErcotReports.DamSpp, rows));

        var unlisted = Make.Reader(Respond);
        Assert.Contains("incomplete", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            unlisted.Reader.ReadAsync(DamUnit(d), W, CancellationToken.None))).Message);
        Assert.True(unlisted.Writers["arm.DamSettlementPointPrice"].Last.Discarded);

        // An entry for the day but with another row count does not describe this read.
        var wrongCount = Make.Reader(Respond, Make.Settings(s => s.KnownVendorGaps.Add(new ErcotKnownVendorGap
            { Report = "dam-spp", Date = d, ObservedRows = 46, Reason = "short at MIS too" })));
        await Assert.ThrowsAsync<ErcotUnitException>(() => wrongCount.Reader.ReadAsync(DamUnit(d), W, CancellationToken.None));

        var listed = Make.Reader(Respond, Make.Settings(s => s.KnownVendorGaps.Add(new ErcotKnownVendorGap
            { Report = "dam-spp", Date = d, ObservedRows = 47, Reason = "short at MIS too" })));
        var outcome = await listed.Reader.ReadAsync(DamUnit(d), W, CancellationToken.None);
        Assert.True(listed.Writers["arm.DamSettlementPointPrice"].Last.Applied);
        Assert.Contains(outcome.Warnings, x => x.Contains("listed in KnownVendorGaps"));
    }

    // =================================================================================================
    // Tolerance edges (§5.9) and the shared limiter (§4.2): pinned exactly, not just far from the edge
    // =================================================================================================

    [Theory]
    [InlineData(1010, true)]  // 1.0% off the modal 1000: within
    [InlineData(990, true)]
    [InlineData(1011, false)] // 1.1%: beyond
    [InlineData(989, false)]
    public void Sced_ARunsPointCountMayBeAtMostOnePercentOffTheModal(int oneRun, bool complete)
    {
        var d = new DateTime(2026, 12, 15);
        var runs = new Dictionary<(DateTime, bool), int>();
        for (var t = d.AddSeconds(12); t < d.AddDays(1); t = t.AddMinutes(5)) runs[(t, false)] = 1000;
        runs[(d.AddHours(12).AddSeconds(12), false)] = oneRun;
        var check = ErcotCompleteness.ScedDay(ErcotCompleteness.ScedStats(d, runs), 15, Array.Empty<ErcotKnownVendorGap>(), out _);
        Assert.True(check.Complete == complete, check.Reason);
    }

    [Theory]
    [InlineData(1050, true)]  // +5.0% of the trailing median 1000: within
    [InlineData(950, true)]
    [InlineData(1051, false)] // +5.1%: a partially ingested (or re-shaped) day
    [InlineData(949, false)]
    public void Dam_ThePointCountMayBeAtMostFivePercentOffTheTrailingMedian(int points, bool complete)
    {
        var d = new DateTime(2026, 12, 15);
        var perPoint = Enumerable.Range(0, points).ToDictionary(i => i, _ => 24);
        var check = ErcotCompleteness.DamDay(d, points * 24L, null, perPoint, points, 1000);
        Assert.True(check.Complete == complete, check.Reason);
    }

    [Fact]
    public async Task Annual_ACurrentYearFileMayEndAtMostEightDaysBeforeItsPublication()
    {
        // §5.9: "a current-year file ends ≥ publish date − 8 days". The file below ends 2025-06-10.
        var b = DamDays(new XlsxBuilder().Sheet("Jun").Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray()), new DateTime(2025, 6, 10));
        var (_, c) = await ReadAnnual(b.Build(), ErcotReports.DamHubZone, 2025);
        Assert.True(c.Check(2025, new DateTime(2025, 6, 18, 8, 15, 0), final: false).Complete);
        Assert.False(c.Check(2025, new DateTime(2025, 6, 19, 8, 15, 0), final: false).Complete);
    }

    [Fact]
    public async Task A429PausesTheSharedApiLimiter_ForItsRetryAfter()
    {
        // §4.2 "429 → wait Retry-After, pausing the SHARED limiter": every api.ercot.com send, from any unit, waits.
        var s = Make.Settings(x => x.RetryCount = 0);
        var limiter = new ErcotRateLimiter(s.RequestsPerMinute);
        var stub = new StubHandler((_, _) => Http.TooMany(retryAfterSeconds: 1));
        var deps = new ErcotHttpDeps(s, new FakeTokens(), limiter, ErcotRateLimiter.FromIntervalMs(0), new ErcotApiCircuit(s.SlowFailureSeconds),
            new ErcotRunGuard(), new ErcotRequestMeter(), new ManualTime(), new ListLogger(), new SemaphoreSlim(1, 1));
        var http = new HttpClient(ErcotHttp.Compose(stub, ErcotHttp.ApiHandlers, deps)) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new ErcotApiClient(http, s, deps.Circuit, deps.Tokens, new ListLogger());

        var idle = System.Diagnostics.Stopwatch.StartNew();
        await limiter.WaitAsync(CancellationToken.None);
        Assert.True(idle.ElapsedMilliseconds < 500, "control: an idle limiter does not wait");

        Assert.Contains("HTTP 429", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            client.GetDataAsync(AslDay, ErcotReports.Asl.Fields, Array.Empty<string>(), "t", CancellationToken.None))).Message);
        var paused = System.Diagnostics.Stopwatch.StartNew();
        await limiter.WaitAsync(CancellationToken.None);
        Assert.True(paused.ElapsedMilliseconds >= 800, $"the next send waited only {paused.ElapsedMilliseconds} ms after a Retry-After of 1 s");
    }

    // =================================================================================================
    // §5.8 corrections: per-endpoint labels, the range flag
    // =================================================================================================

    private static (ErcotRowMap Map, ErcotCell[] Row) FirstRow(string json)
    {
        var env = Open(json);
        var batch = new List<ErcotCell[]>();
        env.ReadRows(1, batch);
        return (new ErcotRowMap(env.Fields), batch[0]);
    }

    [Fact]
    public async Task Corrections_DamEblmp_StagesInterval0AndAnEmptyType_IntoPriceCorrection()
    {
        // §5.8: "DAM rows carry DeliveryInterval 0 and PointType ''" — for eblmp as for spp.
        var e = ErcotCorrectionEndpoints.DamEblmp;
        var row = new object?[] { "2026-12-14", 10, "7RNCHSLR_ALL", 30.5, 31.25, "2026-12-15T10:00:00", false };
        var (map, cells) = FirstRow(Envelope.Build(Envelope.Fields(e), new[] { row }, new Dictionary<string, string>()));
        var tvp = ErcotUnitReader.BuildCorrectionRow(e, map, cells, "t", out _);
        Assert.Equal(ErcotTables.PriceCorrectionColumns.Count, tvp.Length);
        Assert.Equal("dam_price_corrections_eblmp", tvp[0]);
        Assert.Equal(new DateTime(2026, 12, 14), tvp[1]);
        Assert.Equal((byte)10, tvp[2]);
        Assert.Equal((byte)0, tvp[3]);
        Assert.Equal("7RNCHSLR_ALL", tvp[5]);
        Assert.Equal(string.Empty, tvp[6]);
        Assert.Equal(30.5m, tvp[8]);
        Assert.Equal(31.25m, tvp[9]);

        var rig = Make.Reader((r, _) => Http.Json(Envelope.Build(Envelope.Fields(e), new[] { row }, Envelope.EchoOf(r))));
        await rig.Reader.ReadAsync(CorrectionsHot(e), W, CancellationToken.None);
        Assert.Empty(rig.Writers["arm.ScedPriceCorrection"].Sessions);
        Assert.Equal("dam_price_corrections_eblmp", rig.Writers["arm.PriceCorrection"].Last.Param("@Endpoint"));
    }

    [Theory]
    [InlineData(0, "HU")]
    [InlineData(5, "HU")]
    [InlineData(1, "")]
    public void Corrections_RtmSpp_NeedsAnInterval1To4AndAType(int interval, string type)
    {
        var e = ErcotCorrectionEndpoints.RtmSpp;
        var (map, cells) = FirstRow(Envelope.Build(Envelope.Fields(e), new[]
        {
            new object?[] { "2026-11-02", 10, interval, "HB_HOUSTON", type, 30.5, 31.25, "2026-11-04T10:00:00", false }
        }, new Dictionary<string, string>()));
        Assert.Throws<ErcotParseException>(() => ErcotUnitReader.BuildCorrectionRow(e, map, cells, "t", out _));
    }

    [Fact]
    public async Task Corrections_AnEndpointWhosePriceCorrectionTimeHasNoRange_FailsTheUnit()
    {
        // §5.8: the time-range flag is confirmed for _spp only; an endpoint without it must fall back, never read silently.
        var e = ErcotCorrectionEndpoints.DamEblmp;
        var rig = Make.Reader((r, _) => Http.Json(Regex.Replace(
            Envelope.Build(Envelope.Fields(e), Array.Empty<object?[]>(), Envelope.EchoOf(r)),
            "(\"name\":\"priceCorrectionTime\"[^}]*\"hasRange\":)true", "$1false")));
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => rig.Reader.ReadAsync(CorrectionsHot(e), W, CancellationToken.None));
        Assert.Contains("not range-filterable", ex.Message);
        Assert.False(rig.Writers["arm.PriceCorrection"].Last.Applied);
    }

    // =================================================================================================
    // Keys and windows (§3.1, §5.11)
    // =================================================================================================

    [Fact]
    public void NoReportBuildsAFillUnit_WhenTheLoadHistoryReadFailed()
    {
        // §5.11: "if that read fails, no fill units are built" — for EVERY report, the corrections months and the older
        // fall-back pairs included (the existing test covers ASL and DAM LMP only).
        var s = Make.Settings();
        var w = Make.Windows(s, new DateTime(2026, 12, 17, 9, 7, 30));
        ErcotProviderInputs Inputs(ErcotHistory h) => new(h, new ErcotAppliedAnnual(true, new Dictionary<(int, int), long>()), 24,
            new Dictionary<string, long?> { ["dam-spp"] = 0, ["dam-lmp"] = 0 }, new Dictionary<string, ErcotDocList>());
        List<ErcotWorkUnit> Units(ErcotHistory h) => ErcotReports.All.SelectMany(r => new ErcotWorkUnitProvider(s).Build(r, w, Inputs(h)).Units).ToList();

        var none = Units(ErcotHistory.Unavailable);
        Assert.DoesNotContain(none, u => u.IsFill || u.Tier == ErcotTier.Fill);
        Assert.DoesNotContain(none, u => u.Kind == ErcotUnitKind.ForecastFallback && u.Day < w.SettledFrom);

        // Positive control: with the history available every report with a fill builds one.
        var some = Units(new ErcotHistory(true, new HashSet<string>(StringComparer.Ordinal)));
        foreach (var name in new[] { "asl", "lf-weather-zone", "lf-study-area", "wpp", "solar", "dam-spp", "dam-lmp", "sced", "corrections" })
            Assert.Contains(some, u => u.Report.Name == name && u.IsFill);
        Assert.Contains(some, u => u.Key == "wpp;fallback=20241103");
    }

    [Fact]
    public void Deadlines_FollowTheStart_EveryHourGateFollowsTheSlot()
    {
        // §3.1: ScheduleClockUtc decides every key token and hour gate; StartedAtUtc decides the ASL/DAM deadlines.
        var s = Make.Settings();
        var noon = Make.Windows(s, new DateTime(2026, 12, 17, 12, 3, 0), new DateTime(2026, 12, 17, 11, 57, 0));
        Assert.True(noon.AslDeadlinePassed);   // started 12:03 ≥ 12
        Assert.False(noon.DamFreshGate);       // slot 11:57 < 12
        Assert.True(noon.Blackout);            // slot hour 11 is a blackout hour

        var five = Make.Windows(s, new DateTime(2026, 12, 17, 17, 2, 0), new DateTime(2026, 12, 17, 16, 57, 0));
        Assert.True(five.DamDeadlinePassed);
        Assert.False(Make.Windows(s, new DateTime(2026, 12, 17, 16, 59, 0), new DateTime(2026, 12, 17, 16, 57, 0)).DamDeadlinePassed);

        var eight = Make.Windows(s, new DateTime(2026, 12, 17, 8, 3, 0), new DateTime(2026, 12, 17, 7, 57, 0));
        Assert.False(eight.DailyPass);         // slot 07:57 < CorrectionHourCentral 8
        var four = Make.Windows(s, new DateTime(2026, 12, 17, 4, 3, 0), new DateTime(2026, 12, 17, 3, 57, 0));
        Assert.False(four.ScedDayGate);        // slot 03:57 < ScedSettleHourCentral 4
        Assert.False(Make.Windows(s, new DateTime(2026, 12, 17, 6, 3, 0), new DateTime(2026, 12, 17, 5, 57, 0)).AslFreshGate);
    }

    // =================================================================================================
    // §7.2 / §7.3 parsing
    // =================================================================================================

    private static object? ToObject(ErcotCell c) => c.Kind switch
    {
        JsonTokenType.Number => decimal.Parse(c.Text!, NumberStyles.Float, CultureInfo.InvariantCulture),
        JsonTokenType.String => c.Text,
        JsonTokenType.True => true,
        JsonTokenType.False => false,
        _ => null
    };

    [Fact]
    public async Task FieldsAreMappedByName_TheRealAslDayWithItsFieldsAndCellsReversed_StagesIdenticalRows()
    {
        // §12 "fields[] by name with reordered fixtures" through the READER (the existing test checks the field set only).
        var real = ErcotEnvelope.Open(RepoPaths.FixtureBytes("api/asl_20261214.json"));
        var fields = real.Fields.Select(f => (f.Name, f.DataType)).ToList();
        var rows = new List<object?[]>();
        var batch = new List<ErcotCell[]>();
        while (real.ReadRows(100, batch) > 0) rows.AddRange(batch.Select(c => c.Select(ToObject).ToArray()));

        async Task<List<object?[]>> Stage(IReadOnlyList<(string, string)> f, IEnumerable<object?[]> data)
        {
            var rig = Make.Reader((r, _) => Http.Json(Envelope.Build(f, data, Envelope.EchoOf(r))));
            await rig.Reader.ReadAsync(AslUnit(new DateTime(2026, 12, 14)), W, CancellationToken.None);
            return rig.Writers["arm.ActualSystemLoad"].Last.Rows;
        }

        var straight = await Stage(fields, rows);
        var reversed = await Stage(fields.AsEnumerable().Reverse().ToList(), rows.Select(x => Enumerable.Reverse(x).ToArray()));
        Assert.Equal(24, reversed.Count);
        Assert.Equal(16446.66m, reversed[0][4]);
        Assert.Equal(straight, reversed);
    }

    [Fact]
    public void MwValues_IntegerOverflowFails()
    {
        // §7.3: "MW and forecast values (DECIMAL(19,6)) ... Integer overflow fails."
        Assert.Equal(9_999_999_999_999.999999m, ErcotValues.ParseMw("9999999999999.999999", "t", out _));
        Assert.Throws<ErcotParseException>(() => ErcotValues.ParseMw("10000000000000", "t", out _));
        Assert.Throws<ErcotParseException>(() => ErcotValues.ParsePrice("10000000000", "t"));
    }

    [Fact]
    public void JsonFlags_AStringWhereABooleanIsExpectedFails()
    {
        // §7.3: "Flags: JSON true/false; CSV and XLSX N/Y; anything else fails."
        Assert.Throws<ErcotParseException>(() => ErcotRowMap.Bool(new[] { new ErcotCell(JsonTokenType.String, "true") }, 0, "t"));
        Assert.Throws<ErcotParseException>(() => ErcotRowMap.Bool(new[] { new ErcotCell(JsonTokenType.Null, null) }, 0, "t"));
        Assert.True(ErcotRowMap.Bool(new[] { new ErcotCell(JsonTokenType.True, null) }, 0, "t"));
    }
}
