using System.Globalization;
using System.Text;
using System.Text.Json;
using DataLoader.Core.Sinks;
using Xunit;

namespace DataLoader.ERCOT.Tests;

/// <summary>
/// One unit end to end over a stub transport and fake writers (§7.2): read → verify → repair → stage → apply
/// once, with the scope parameters the SQL apply expects.
/// </summary>
public class ErcotReaderTests
{
    private static readonly ErcotWindows W = Make.Windows(Make.Settings(), new DateTime(2026, 12, 17, 9, 7, 30));

    private static string Api(SentRequest r, ErcotReport report, IEnumerable<object?[]> rows) =>
        Envelope.Build(Envelope.Fields(report), rows, Envelope.EchoOf(r));

    private static object?[] AslCells(AslRow a) => new object?[]
    {
        ErcotTime.Date(a.OperatingDay), $"{a.HourEnding:00}:00", 1.5, 2.5, 3.5, 4.5, 12.0, a.Dst
    };

    private static ErcotWorkUnit AslUnit(DateTime d) => new()
    {
        Report = ErcotReports.Asl, Kind = ErcotUnitKind.AslDay, Tier = ErcotTier.DailyPass, ResumeKey = ErcotKeys.AslHot(d, W.Slot), Day = d, Label = "t"
    };

    private static string AslCsv(DateTime d) =>
        "OperDay,HourEnding,NORTH,SOUTH,WEST,HOUSTON,TOTAL,DSTFlag\n" + string.Join("\n",
            ErcotTime.DayLabels(d, 3, true).Select(l => $"{d.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture)},{l.HourEnding:00}:00,1.50,2.50,3.50,4.50,12.00,{(l.Repeat ? "Y" : "N")}"));

    [Fact]
    public async Task Asl_ACompleteDay_IsStagedAsSourceD_AndAppliedOnTheOperatingDay()
    {
        var rig = Make.Reader((r, _) => Http.Json(RepoPaths.Fixture("api/asl_20261214.json").Replace("\"pageSize\":1000", "\"pageSize\":2000000")));
        var outcome = await rig.Reader.ReadAsync(AslUnit(new DateTime(2026, 12, 14)), W, CancellationToken.None);

        var s = rig.Writers["arm.ActualSystemLoad"].Last;
        Assert.Equal(24, s.StagedRows);
        Assert.Equal(new DateTime(2026, 12, 14), s.Param("@OperatingDay"));
        Assert.Null(s.Param("@ArchiveDocumentsJson"));
        Assert.All(s.Rows, row => Assert.Equal("D", row[9]));
        Assert.Equal(16446.66m, s.Rows[0][4]);
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 1, 0, 0, TimeSpan.FromHours(-6)), s.Rows[0][3]);
        Assert.Equal(24, outcome.RowsRead);
    }

    [Fact]
    public async Task Asl_IncompleteOnTheDataEndpoint_IsRepairedFromTheArchive_R6()
    {
        var d = new DateTime(2026, 10, 30);
        var rows = ErcotCompletenessTests.AslDay(d).Take(20).Select(AslCells).ToList();
        var rig = Make.Reader((r, _) =>
        {
            if (r.Uri.AbsolutePath.EndsWith("act_sys_load_by_fzn")) return Http.Json(Api(r, ErcotReports.Asl, rows));
            if (r.Uri.Query.Contains("download=1292996185")) return Http.Zip(Make.ZipOf("cdr.00014836.0000000000000000.20261031.055000.ACTUALSYSLOADFZNP6346.csv", AslCsv(d)));
            return Http.Json(Make.ArchiveList("NP6-346-CD", (1292996185, "ACTUALSYSLOADFZNP6346_csv", "2026-10-31T05:50:00.000")));
        });

        var outcome = await rig.Reader.ReadAsync(AslUnit(d), W, CancellationToken.None);
        var s = rig.Writers["arm.ActualSystemLoad"].Last;
        Assert.Equal(24, s.StagedRows);
        Assert.All(s.Rows, row => Assert.Equal("A", row[9]));
        Assert.All(s.Rows, row => Assert.Equal(1292996185L, row[10]));
        var json = (string)s.Param("@ArchiveDocumentsJson")!;
        Assert.Contains("\"usedFor\":\"repair\"", json);
        Assert.Contains("\"emil\":\"NP6-346-CD\"", json);
        Assert.Contains(outcome.Warnings, w => w.Contains("repaired from archive DocID 1292996185"));
        Assert.Contains(rig.Api.Stub.Requests, x => x.PathAndQuery.Contains("archive/np6-346-cd?postDatetimeFrom=2026-10-31T00:00:00&postDatetimeTo=2026-10-31T23:59:59&size=1000"));
    }

    [Fact]
    public async Task Asl_MissingInBothSources_FailsAndDiscards_UnlessAKnownVendorGap()
    {
        var d = new DateTime(2026, 10, 30);
        var rows = ErcotCompletenessTests.AslDay(d).Take(20).Select(AslCells).ToList();
        HttpResponseMessage Respond(SentRequest r, int n) => r.Uri.AbsolutePath.EndsWith("act_sys_load_by_fzn")
            ? Http.Json(Api(r, ErcotReports.Asl, rows))
            : Http.Json(Make.ArchiveList("NP6-346-CD"));

        var rig = Make.Reader(Respond);
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => rig.Reader.ReadAsync(AslUnit(d), W, CancellationToken.None));
        Assert.Contains("missing in data endpoint and archive", ex.Message);
        Assert.False(rig.Writers["arm.ActualSystemLoad"].Last.Applied);

        var listed = Make.Reader(Respond, Make.Settings(s => s.KnownVendorGaps.Add(new ErcotKnownVendorGap
            { Report = "asl", Date = d, ObservedRows = 20, Reason = "test" })));
        var outcome = await listed.Reader.ReadAsync(AslUnit(d), W, CancellationToken.None);
        Assert.Equal(20, listed.Writers["arm.ActualSystemLoad"].Last.StagedRows);
        Assert.Contains(outcome.Warnings, w => w.Contains("KnownVendorGaps"));
    }

    [Fact]
    public async Task Asl_TheRepairBudget_FailsNowNamingTheVendorError_NotAsATimeout()
    {
        // A4: one more request (4 × 30 s + backoff) + the 900 s apply would exceed WorkUnitTimeoutSeconds 1000.
        var d = new DateTime(2026, 10, 30);
        var rows = ErcotCompletenessTests.AslDay(d).Take(20).Select(AslCells).ToList();
        var rig = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.Asl, rows)), Make.Settings(s => s.WorkUnitTimeoutSeconds = 1000));
        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => rig.Reader.ReadAsync(AslUnit(d), W, CancellationToken.None));
        Assert.Contains("repair budget exhausted", ex.Message);
        Assert.Contains("20 of 24 hours", ex.Message);
        Assert.Single(rig.Api.Stub.Requests);

        // Elapsed time counts too: a data read that took 1,500 s leaves no room under the shipped 2,400 s.
        Make.ReaderRig? slow = null;
        slow = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.Asl, rows)));
        slow.Api.Stub.BeforeAnswer = _ => slow!.Api.Time.Advance(TimeSpan.FromSeconds(1500));
        Assert.Contains("repair budget exhausted after 1,500s", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            slow.Reader.ReadAsync(AslUnit(d), W, CancellationToken.None))).Message);
    }

    [Fact]
    public async Task Asl_MwRoundingIsWarnedOncePerUnit()
    {
        var d = new DateTime(2026, 12, 14);
        var rows = ErcotCompletenessTests.AslDay(d).Select(a => new object?[] { ErcotTime.Date(d), $"{a.HourEnding:00}:00", 1.1234567, 2.5, 3.5, 4.5, 12.0, a.Dst });
        var rig = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.Asl, rows)));
        var outcome = await rig.Reader.ReadAsync(AslUnit(d), W, CancellationToken.None);
        Assert.Single(outcome.Warnings, w => w.StartsWith("24 value(s) carried more than 6 decimals", StringComparison.Ordinal));
        Assert.Equal(1.123457m, rig.Writers["arm.ActualSystemLoad"].Last.Rows[0][4]);
    }

    [Fact]
    public void TheFakeWritersCheckEveryScopeParameterAgainst003_APositiveControl()
    {
        var bogus = new StagedScopeApplyRequest(new[] { new StagedScopeParameter("@NotAParameter", System.Data.SqlDbType.Int, 1) }, 0m, false, "t");
        Assert.Contains("declares no @NotAParameter", Assert.Throws<InvalidOperationException>(() =>
            ApplyContract.Check(ErcotTables.ActualSystemLoad, bogus)).Message);
    }

    // ---- forecasts ---------------------------------------------------------------------------------

    private static object?[] LfsaCells(ForecastRow f) => new object?[]
    {
        ErcotTime.Iso(f.PostedWall), ErcotTime.Date(f.DeliveryDate), $"{f.HourEnding}:00", 1.25, f.Model, f.Dst
    };

    private static string LfsaCsv(IEnumerable<ForecastRow> rows) =>
        "DeliveryDate,HourEnding,Valley,Model,DSTFlag\n" + string.Join("\n",
            rows.Select(f => $"{f.DeliveryDate.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture)},{f.HourEnding}:00,1.25,{f.Model},{(f.Dst ? "Y" : "N")}"));

    private static ErcotWorkUnit PostDay(ErcotReport r, DateTime d) => new()
    {
        Report = r, Kind = ErcotUnitKind.ForecastWindow, Tier = ErcotTier.DailyPass, ResumeKey = ErcotKeys.ForecastPostDayHot(r, d, W.Slot),
        Day = d, From = d, To = d.AddDays(1).AddSeconds(-1), WholeDay = true, Label = "t"
    };

    [Fact]
    public async Task PostDay_AMissingPostingIsRepairedFromTheArchive_TheRestComeFromTheDataEndpoint()
    {
        var r = ErcotReports.LfStudyArea;
        var d = new DateTime(2026, 12, 12);
        var all = Enumerable.Range(0, 24).SelectMany(h => ErcotCompletenessTests.LfPosting(r, d.AddHours(h).AddMinutes(30))).ToList();
        var missing = d.AddHours(4).AddMinutes(30); // LFSA 2026-12-12 04:30 was missing from the data endpoint for days (§13a item 5)
        var rig = Make.Reader((req, _) =>
        {
            if (req.Uri.AbsolutePath.EndsWith("lf_by_model_study_area"))
                return Http.Json(Api(req, r, all.Where(x => x.PostedWall != missing).Select(LfsaCells)));
            if (req.Uri.Query.Contains("download=1309000004"))
                return Http.Zip(Make.ZipOf("cdr.csv", LfsaCsv(all.Where(x => x.PostedWall == missing))));
            return Http.Json(Make.ArchiveList("NP3-566-CD", (1309000004, "LFMODSTUDYAREA3566_csv", "2026-12-12T04:30:00.000")));
        });

        var outcome = await rig.Reader.ReadAsync(PostDay(r, d), W, CancellationToken.None);
        var s = rig.Writers["arm.LoadForecastStudyArea"].Last;
        Assert.Equal(24 * 768, s.StagedRows);
        Assert.Equal(768, s.Rows.Count(x => (string)x[8]! == "A"));
        Assert.Equal(d, s.Param("@PostedFrom"));
        Assert.Equal(d.AddDays(1).AddSeconds(-1), s.Param("@PostedTo"));
        Assert.Contains("\"usedFor\":\"repair\"", (string)s.Param("@ArchiveDocumentsJson")!);
        Assert.Contains(outcome.Warnings, w => w.Contains("missing from the data endpoint"));
        // Only the missing hour went to the archive.
        Assert.Single(rig.Api.Stub.Requests, x => x.PathAndQuery.Contains("postDatetimeFrom=2026-12-12T04:00:00&postDatetimeTo=2026-12-12T04:59:59"));
    }

    /// <summary>
    /// ERCOT sometimes publishes a posting short (2026-12-12 08:55 WPP and solar: 215 of 216 rows, the window
    /// ending an hour early), identically on the data endpoint and in the archive document. Two copies that
    /// agree are the final publication: applied as published, with a warning. If they disagree, it still fails.
    /// </summary>
    [Theory]
    [InlineData(700, true)]   // the archive holds the same 700 rows -> applied as published
    [InlineData(699, false)]  // the archive differs -> still a failure, retried next run
    public async Task PostDay_APostingPublishedShortIdenticallyAtBothSources_IsAppliedAsPublished(int archiveRows, bool applied)
    {
        var r = ErcotReports.LfStudyArea;
        var d = new DateTime(2026, 12, 12);
        var all = Enumerable.Range(0, 24).SelectMany(h => ErcotCompletenessTests.LfPosting(r, d.AddHours(h).AddMinutes(30))).ToList();
        var shortAt = d.AddHours(8).AddMinutes(30);
        var shortRows = all.Where(x => x.PostedWall == shortAt).Take(700).ToList();
        var rig = Make.Reader((req, _) =>
        {
            if (req.Uri.AbsolutePath.EndsWith("lf_by_model_study_area"))
                return Http.Json(Api(req, r, all.Where(x => x.PostedWall != shortAt).Concat(shortRows).Select(LfsaCells)));
            if (req.Uri.Query.Contains("download=1309000008"))
                return Http.Zip(Make.ZipOf("cdr.csv", LfsaCsv(shortRows.Take(archiveRows))));
            return Http.Json(Make.ArchiveList("NP3-566-CD", (1309000008, "LFMODSTUDYAREA3566_csv", "2026-12-12T08:30:00.000")));
        });

        if (applied)
        {
            var outcome = await rig.Reader.ReadAsync(PostDay(r, d), W, CancellationToken.None);
            Assert.Equal(23 * 768 + 700, rig.Writers["arm.LoadForecastStudyArea"].Last.StagedRows);
            Assert.Contains(outcome.Warnings, w => w.Contains("2026-12-12 08:xx PUBLISHED SHORT") && w.Contains("DocID 1309000008"));
        }
        else
        {
            var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => rig.Reader.ReadAsync(PostDay(r, d), W, CancellationToken.None));
            Assert.Contains("2026-12-12 08:xx", ex.Message);
        }
    }

    [Fact]
    public async Task PostDay_MissingInBothSources_AppliesTheCompleteOnesThenFails()
    {
        var r = ErcotReports.LfStudyArea;
        var d = new DateTime(2026, 12, 12);
        var all = Enumerable.Range(0, 24).Where(h => h != 4).SelectMany(h => ErcotCompletenessTests.LfPosting(r, d.AddHours(h).AddMinutes(30))).ToList();
        var rig = Make.Reader((req, _) => req.Uri.AbsolutePath.EndsWith("lf_by_model_study_area")
            ? Http.Json(Api(req, r, all.Select(LfsaCells)))
            : Http.Json(Make.ArchiveList("NP3-566-CD")));

        var ex = await Assert.ThrowsAsync<ErcotUnitException>(() => rig.Reader.ReadAsync(PostDay(r, d), W, CancellationToken.None));
        Assert.Contains("2026-12-12 04:xx", ex.Message);
        Assert.True(rig.Writers["arm.LoadForecastStudyArea"].Last.Applied);
        Assert.Equal(23 * 768, rig.Writers["arm.LoadForecastStudyArea"].Last.StagedRows);
    }

    [Fact]
    public async Task PostDay_AModelSetChangeBetweenPostingsIsWarned()
    {
        // B5 (§5.9): still 4 models, but E3 became E9 from 05:30 on.
        var r = ErcotReports.LfStudyArea;
        var d = new DateTime(2026, 12, 12);
        var all = Enumerable.Range(0, 24).SelectMany(h => ErcotCompletenessTests.LfPosting(r, d.AddHours(h).AddMinutes(30))
            .Select(x => h >= 5 && x.Model == "E3" ? x with { Model = "E9" } : x)).ToList();
        var rig = Make.Reader((req, _) => Http.Json(Api(req, r, all.Select(LfsaCells))));
        var outcome = await rig.Reader.ReadAsync(PostDay(r, d), W, CancellationToken.None);
        Assert.Single(outcome.Warnings, w => w.Contains("model set changed at posting 2026-12-12T05:30:00") && w.Contains("+[E9]") && w.Contains("-[E3]"));
    }

    [Fact]
    public async Task DataEndpointRowsInTheFallBackRepeatedHour_AreDiscarded()
    {
        var r = ErcotReports.LfStudyArea;
        var f = new DateTime(2026, 11, 1);
        var postings = Enumerable.Range(0, 24).SelectMany(h => ErcotCompletenessTests.LfPosting(r, f.AddHours(h).AddMinutes(30))).ToList();
        // The vendor serves BOTH 01:30 postings under one wall-clock time: 1,536 rows.
        var withPair = postings.Concat(postings.Where(x => x.PostedWall.Hour == 1)).ToList();
        var rig = Make.Reader((req, _) => Http.Json(Api(req, r, withPair.Select(LfsaCells))));

        var outcome = await rig.Reader.ReadAsync(PostDay(r, f), W, CancellationToken.None);
        var s = rig.Writers["arm.LoadForecastStudyArea"].Last;
        Assert.Equal(23 * 768, s.StagedRows);
        Assert.DoesNotContain(s.Rows, x => ((DateTime)x[0]!).Hour == 1);
        Assert.Contains(outcome.Warnings, w => w.Contains("1536 data-endpoint row(s) posted in the fall-back repeated hour discarded"));
        Assert.DoesNotContain(rig.Api.Stub.Requests, x => x.PathAndQuery.Contains("archive"));
    }

    private static ErcotWorkUnit Fallback(ErcotReport r, DateTime f) => new()
    {
        Report = r, Kind = ErcotUnitKind.ForecastFallback, Tier = ErcotTier.Fallback, ResumeKey = ErcotKeys.ForecastFallback(r, f), Day = f,
        From = f.AddHours(1), To = f.AddHours(1).AddMinutes(59).AddSeconds(59), Label = "t"
    };

    private static Make.ReaderRig FallbackRig(ErcotReport r, DateTime f, string listFixture, long plainDoc, long xhrDoc)
    {
        var plain = ErcotCompletenessTests.LfPosting(r, f.AddHours(1).AddMinutes(30));
        return Make.Reader((req, _) =>
        {
            if (req.Uri.Query.Contains($"download={plainDoc}") || req.Uri.Query.Contains($"download={xhrDoc}"))
                return Http.Zip(Make.ZipOf("cdr.csv", LfsaCsv(plain)));
            return Http.Json(RepoPaths.Fixture(listFixture));
        });
    }

    [Fact]
    public async Task Fallback_TheArchivePair_IsPostedRepeatFlag0And1_FromItsOwnDocuments()
    {
        // The real 2026-11-01 NP3-566 list: _csv 1293316933 and _xhr_csv 1293329290, both posted 01:30:00.000.
        var r = ErcotReports.LfStudyArea;
        var f = new DateTime(2026, 11, 1);
        var rig = FallbackRig(r, f, "api/arch_lfsa_fb2026.json", 1293316933, 1293329290);
        var outcome = await rig.Reader.ReadAsync(Fallback(r, f), W, CancellationToken.None);

        var s = rig.Writers["arm.LoadForecastStudyArea"].Last;
        Assert.Equal(1536, s.StagedRows);
        var first = s.Rows.Where(x => (bool)x[1]! == false).ToList();
        var second = s.Rows.Where(x => (bool)x[1]!).ToList();
        Assert.Equal(768, first.Count);
        Assert.Equal(768, second.Count);
        Assert.All(first, x => Assert.Equal(1293316933L, x[9]));
        Assert.All(second, x => Assert.Equal(1293329290L, x[9]));
        Assert.All(first, x => Assert.Equal(TimeSpan.FromHours(-5), ((DateTimeOffset)x[6]!).Offset));
        Assert.All(second, x => Assert.Equal(TimeSpan.FromHours(-6), ((DateTimeOffset)x[6]!).Offset));
        Assert.Equal(new DateTime(2026, 11, 1, 1, 0, 0), s.Param("@PostedFrom"));
        Assert.Equal(new DateTime(2026, 11, 1, 1, 59, 59), s.Param("@PostedTo"));

        using var docs = JsonDocument.Parse((string)s.Param("@ArchiveDocumentsJson")!);
        Assert.Equal(2, docs.RootElement.GetArrayLength());
        Assert.All(docs.RootElement.EnumerateArray(), e => Assert.Equal("fallback", e.GetProperty("usedFor").GetString()));
        Assert.Equal(1536, outcome.RowsRead);
    }

    [Fact]
    public void Fallback_ExactlyTwoDocuments_AndTheXhrDocIdMustBeGreater()
    {
        static ErcotArchiveDocument D(long id, string name) => new(id, name, "2026-11-01T01:30:00.000", new DateTime(2026, 11, 1, 1, 30, 0));
        var (plain, xhr) = ErcotUnitReader.SelectFallbackPair(new[] { D(10, "X_csv"), D(20, "X_xhr_csv"), D(30, "X_xml") }, "t");
        Assert.Equal(10, plain.DocId);
        Assert.Equal(20, xhr.DocId);

        Assert.Contains("not greater", Assert.Throws<ErcotUnitException>(() =>
            ErcotUnitReader.SelectFallbackPair(new[] { D(20, "X_csv"), D(10, "X_xhr_csv") }, "t")).Message);
        Assert.Contains("exactly one", Assert.Throws<ErcotUnitException>(() =>
            ErcotUnitReader.SelectFallbackPair(new[] { D(10, "X_csv") }, "t")).Message);
        Assert.Contains("exactly one", Assert.Throws<ErcotUnitException>(() =>
            ErcotUnitReader.SelectFallbackPair(new[] { D(10, "X_csv"), D(11, "X_csv"), D(20, "X_xhr_csv") }, "t")).Message);
    }

    // ---- DAM ---------------------------------------------------------------------------------------

    private static ErcotWorkUnit DamUnit(ErcotReport r, DateTime d, long? probe = null) => new()
    {
        Report = r, Kind = ErcotUnitKind.DamDay, Tier = ErcotTier.DamFresh, ResumeKey = ErcotKeys.DamSppFresh(d), Day = d, ProbeTotal = probe, Label = "t"
    };

    private static IEnumerable<object?[]> DamRows(DateTime d, int points) =>
        ErcotTime.DayLabels(d, 3, true).SelectMany(l => Enumerable.Range(0, points)
            .Select(p => new object?[] { ErcotTime.Date(d), $"{l.HourEnding:00}:00", $"P{p:0000}", 30.25, l.Repeat }));

    [Fact]
    public async Task Dam_AFallBackDayOf25Hours_IsAppliedOnTheDeliveryDate()
    {
        var d = new DateTime(2026, 11, 1);
        var rig = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.DamSpp, DamRows(d, 40))));
        rig.Points.Median = 40;
        await rig.Reader.ReadAsync(DamUnit(ErcotReports.DamSpp, d, 1000), W, CancellationToken.None);
        var s = rig.Writers["arm.DamSettlementPointPrice"].Last;
        Assert.Equal(1000, s.StagedRows);
        Assert.Equal(d, s.Param("@DeliveryDate"));
        Assert.Equal(0m, s.ApplyRequest!.MaxDeleteFraction);
        Assert.Equal(40, s.Rows.Count(x => (bool)x[2]!));
    }

    [Fact]
    public async Task Dam_ZeroRowsOrAProbeMismatchFails_AndDiscardsTheStage()
    {
        var d = new DateTime(2026, 12, 18);
        var empty = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.DamSpp, Array.Empty<object?[]>())));
        Assert.Contains("0 rows", (await Assert.ThrowsAsync<ErcotUnitException>(() =>
            empty.Reader.ReadAsync(DamUnit(ErcotReports.DamSpp, d), W, CancellationToken.None))).Message);

        var grew = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.DamSpp, DamRows(d, 10))));
        await Assert.ThrowsAsync<ErcotUnitException>(() => grew.Reader.ReadAsync(DamUnit(ErcotReports.DamSpp, d, 300), W, CancellationToken.None));
        Assert.True(grew.Writers["arm.DamSettlementPointPrice"].Last.Discarded);
    }

    // ---- SCED ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Sced_ADayIsReadInOneRequest_AndAppliedOnItsWindow()
    {
        var d = new DateTime(2025, 11, 2);
        var rows = new List<object?[]>();
        for (var t = d.AddSeconds(13); t < d.AddDays(1); t = t.AddMinutes(5))
            foreach (var flag in ErcotTime.IsRepeatHour(t) ? new[] { false, true } : new[] { false })
                foreach (var p in new[] { "HB_HOUSTON", "HB_NORTH" })
                    rows.Add(new object?[] { ErcotTime.Iso(t), flag, p, 22.5 });
        var rig = Make.Reader((r, _) => Http.Json(Api(r, ErcotReports.Sced, rows)));
        var unit = new ErcotWorkUnit
        {
            Report = ErcotReports.Sced, Kind = ErcotUnitKind.ScedDay, Tier = ErcotTier.Settled, ResumeKey = ErcotKeys.ScedDay(d), Day = d,
            From = d, To = d.AddDays(1).AddSeconds(-1), Label = "t"
        };
        await rig.Reader.ReadAsync(unit, W, CancellationToken.None);
        var s = rig.Writers["arm.ScedLmp"].Last;
        Assert.Equal(rows.Count, s.StagedRows);
        Assert.Equal(d, s.Param("@ScedFrom"));
        Assert.Equal(d.AddDays(1).AddSeconds(-1), s.Param("@ScedTo"));
        Assert.Contains(rig.Api.Stub.Requests, x => x.PathAndQuery.Contains("SCEDTimestampFrom=2025-11-02T00:00:00&SCEDTimestampTo=2025-11-02T23:59:59&size=2000000"));
    }

    // ---- corrections -------------------------------------------------------------------------------

    [Fact]
    public async Task Corrections_SplmpGoesToScedPriceCorrection_WithTheCorrectionTimeScope()
    {
        var e = ErcotCorrectionEndpoints.RtmSplmp;
        var rig = Make.Reader((r, _) => Http.Json(Envelope.Build(Envelope.Fields(e),
            new[] { new object?[] { "2026-12-01T10:05:13", "HB_HOUSTON", 10.5, 10.25, "2026-12-15T16:00:00", false } }, Envelope.EchoOf(r))));
        var unit = new ErcotWorkUnit
        {
            Report = ErcotReports.Corrections, Kind = ErcotUnitKind.CorrectionsWindow, Tier = ErcotTier.DailyPass, Endpoint = e,
            ResumeKey = ErcotKeys.CorrectionsHot(e, W.Slot), From = W.CorrectionsHotFrom, To = W.CorrectionsHotTo, Label = "t"
        };
        await rig.Reader.ReadAsync(unit, W, CancellationToken.None);
        Assert.Empty(rig.Writers["arm.PriceCorrection"].Sessions);
        var s = rig.Writers["arm.ScedPriceCorrection"].Last;
        Assert.Equal(1, s.StagedRows);
        Assert.Equal("rtm_price_corrections_splmp", s.Param("@Endpoint"));
        Assert.Equal(new DateTime(2026, 12, 8), s.Param("@CorrectedFrom"));
        Assert.Equal(new DateTime(2026, 12, 18, 23, 59, 59), s.Param("@CorrectedTo"));
        Assert.Contains(rig.Api.Stub.Requests, x => x.PathAndQuery.Contains(
            "np4-197-m/rtm_price_corrections_splmp?priceCorrectionTimeFrom=2026-12-08T00:00:00&priceCorrectionTimeTo=2026-12-18T23:59:59&size=2000000"));
    }

    [Fact]
    public async Task Corrections_AnEmptyWindowIsALegitimateEmptyRead()
    {
        var e = ErcotCorrectionEndpoints.DamSpp;
        var rig = Make.Reader((r, _) => Http.Json(Envelope.Build(Envelope.Fields(e), Array.Empty<object?[]>(), Envelope.EchoOf(r))));
        var unit = new ErcotWorkUnit
        {
            Report = ErcotReports.Corrections, Kind = ErcotUnitKind.CorrectionsWindow, Tier = ErcotTier.Settled, Endpoint = e,
            ResumeKey = ErcotKeys.CorrectionsMonth(e, new DateTime(2026, 11, 1)), From = new DateTime(2026, 11, 1), To = new DateTime(2026, 11, 30, 23, 59, 59), Label = "t"
        };
        await rig.Reader.ReadAsync(unit, W, CancellationToken.None);
        var s = rig.Writers["arm.PriceCorrection"].Last;
        Assert.True(s.Applied);
        Assert.Equal(0, s.StagedRows);
        Assert.Equal("dam_price_corrections_spp", s.Param("@Endpoint"));
    }

    // ---- fuel mix ----------------------------------------------------------------------------------

    [Fact]
    public async Task FuelMix_KeysKeepTheirOffset_AllTenFuels_CapacityVerbatim()
    {
        var body = RepoPaths.Fixture("dashboard/fuel-mix_3x2.json");
        var w = Make.Windows(Make.Settings(), new DateTime(2026, 12, 16, 13, 40, 0));
        var rig = Make.Reader((_, _) => Http.Status(404), dashboard: (_, _) => Http.Json(body));
        var unit = new ErcotWorkUnit { Report = ErcotReports.FuelMix, Kind = ErcotUnitKind.FuelMix, Tier = ErcotTier.FuelMix, ResumeKey = ErcotKeys.FuelMix(w.Slot), Label = "t" };
        await rig.Reader.ReadAsync(unit, w, CancellationToken.None);

        var s = rig.Writers["arm.FuelMix"].Last;
        Assert.Equal(6 * 10, s.StagedRows);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.FromHours(-6)), s.Rows[0][0]);
        Assert.Contains(s.Rows, x => (string)x[1]! == "Power Storage Discharging");
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 13, 36, 0, TimeSpan.FromHours(-6)), s.Param("@LastUpdated"));
        Assert.StartsWith("{\"Power Storage\":21136", (string)s.Param("@MonthlyCapacityJson")!);
    }

    [Fact]
    public void FuelMix_AKeyWithoutAnOffsetOrANonNumericGenFails_AFallBackPairStaysDistinct()
    {
        var w = new List<string>();
        Assert.Throws<ErcotUnitException>(() => ErcotFuelMix.Parse(Encoding.UTF8.GetBytes(
            "{\"lastUpdated\":\"2026-12-16 13:36:00-0600\",\"monthlyCapacity\":{},\"data\":{\"2026-12-16\":{\"2026-12-16 00:00:00\":{\"Wind\":{\"gen\":1}}}}}"),
            new DateTime(2026, 12, 16, 19, 40, 0), w));
        Assert.Throws<ErcotUnitException>(() => ErcotFuelMix.Parse(Encoding.UTF8.GetBytes(
            "{\"lastUpdated\":\"2026-12-16 13:36:00-0600\",\"monthlyCapacity\":{},\"data\":{\"2026-12-16\":{\"2026-12-16 00:00:00-0600\":{\"Wind\":{\"gen\":\"x\"}}}}}"),
            new DateTime(2026, 12, 16, 19, 40, 0), w));

        var pair = ErcotFuelMix.Parse(Encoding.UTF8.GetBytes(
            "{\"lastUpdated\":\"2026-11-01 03:00:00-0600\",\"monthlyCapacity\":{\"Wind\":1},\"data\":{\"2026-11-01\":{" +
            "\"2026-11-01 01:05:00-0500\":{\"Wind\":{\"gen\":1}},\"2026-11-01 01:05:00-0600\":{\"Wind\":{\"gen\":2}}}}}"),
            new DateTime(2026, 11, 1, 9, 0, 0), w);
        Assert.Equal(2, pair.Rows.Count);
        Assert.NotEqual(pair.Rows[0][0], pair.Rows[1][0]);

        // A wrong Central offset outside the repeated hour is refused.
        Assert.Throws<ErcotUnitException>(() => ErcotFuelMix.CheckCentralOffset(new DateTimeOffset(2026, 7, 1, 10, 0, 0, TimeSpan.FromHours(-6)), "t"));
    }

    [Fact]
    public void FuelMix_StaleOver24HoursFails_Over2HoursWarns()
    {
        var body = RepoPaths.FixtureBytes("dashboard/fuel-mix_3x2.json");
        var warnings = new List<string>();
        ErcotFuelMix.Parse(body, new DateTime(2026, 12, 16, 23, 0, 0), warnings);
        Assert.Contains(warnings, w => w.Contains("more than 2 h"));
        Assert.Throws<ErcotUnitException>(() => ErcotFuelMix.Parse(body, new DateTime(2026, 12, 18, 0, 0, 0), new List<string>()));
    }

    // ---- annual ------------------------------------------------------------------------------------

    [Fact]
    public async Task Annual_DownloadParseApply_WithTheDocumentScope()
    {
        var b = new XlsxBuilder().Sheet("Jan").Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray());
        foreach (var l in ErcotTime.DayLabels(new DateTime(2026, 1, 1), 3, true))
            b.Row("01/01/2026", $"{l.HourEnding:00}:00", "N", "HB_HOUSTON", 30.5m);
        var zip = Make.ZipOf("rpt.00013060.0000000000000000.DAMLZHBSPP_2026.xlsx", b.Build());
        var doc = new MisDocument(1309975000, "DAMLZHBSPP_2026", "rpt.00013060.0000000000000000.20260104.081539758.DAMLZHBSPP_2026.zip",
            "2026-01-04T08:15:37-06:00", zip.Length, 2026, new DateTime(2026, 1, 4, 8, 15, 39, 758));
        var rig = Make.Reader((_, _) => Http.Status(404), mis: (r, _) => Http.Zip(zip));
        var unit = new ErcotWorkUnit
        {
            Report = ErcotReports.DamHubZone, Kind = ErcotUnitKind.Annual, Tier = ErcotTier.Annual, ResumeKey = ErcotKeys.Annual(ErcotReports.DamHubZone, doc),
            Document = doc, Label = "t"
        };
        await rig.Reader.ReadAsync(unit, W, CancellationToken.None);
        var s = rig.Writers["arm.DamHubZonePrice"].Last;
        Assert.Equal(24, s.StagedRows);
        Assert.Equal((short)2026, s.Param("@Year"));
        Assert.Equal(1309975000L, s.Param("@DocId"));
        Assert.Equal(new DateTime(2026, 1, 4, 8, 15, 39, 758), s.Param("@PublishedWall"));
        Assert.Equal("2026-01-04T08:15:37-06:00", s.Param("@PublishDateText"));
        Assert.Equal((long)zip.Length, s.Param("@ContentSize"));
        Assert.Contains(rig.MisStub.Requests, x => x.PathAndQuery == "/misdownload/servlets/mirDownload?doclookupId=1309975000");
    }

    [Fact]
    public async Task Annual_AnOlderVersionRefusal51605_IsAnOrdinaryFailure()
    {
        var b = new XlsxBuilder().Sheet("Jan").Row(ErcotAnnualReader.DamHeader.Cast<object?>().ToArray());
        foreach (var l in ErcotTime.DayLabels(new DateTime(2026, 1, 1), 3, true))
            b.Row("01/01/2026", $"{l.HourEnding:00}:00", "N", "HB_HOUSTON", 30.5m);
        var zip = Make.ZipOf("a.xlsx", b.Build());
        var doc = new MisDocument(1, "DAMLZHBSPP_2026", "c", "p", zip.Length, 2026, new DateTime(2026, 1, 4));
        var rig = Make.Reader((_, _) => Http.Status(404), mis: (_, _) => Http.Zip(zip));
        rig.Writers["arm.DamHubZonePrice"].Apply = (_, _) => throw new InvalidOperationException("51605 OLDER VERSION");
        var unit = new ErcotWorkUnit { Report = ErcotReports.DamHubZone, Kind = ErcotUnitKind.Annual, Tier = ErcotTier.Annual, ResumeKey = "k", Document = doc, Label = "t" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Reader.ReadAsync(unit, W, CancellationToken.None));
        Assert.True(rig.Writers["arm.DamHubZonePrice"].Last.Discarded);
    }
}
