using DataLoader.Core.Sinks;
using Xunit;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// The page loop end to end through the <see cref="IStagedScopeWriter"/> seam (design §3, §6.2, §6.3):
/// multi-page reconciliation, an empty page past page 1, a <c>metadata.count</c> change between pages,
/// staging before the next request, exactly one apply per unit, and the empty non-Daily balances rule.
/// The writer is an in-memory fake; nothing reaches a database.
/// </summary>
public class GaslyticsPagingTests
{
    private static readonly DateTime D = new(2026, 12, 13);
    private static readonly DateTime Slot = Make.Today.AddHours(10).AddMinutes(10);

    private static GaslyticsWorkUnit DayUnit(DateTime? day = null, bool emptyOk = false) =>
        Make.Unit(GaslyticsScope.FlowsDay(day ?? D, emptyOk, emptyOk), GaslyticsTier.FlowsRecent, "pipeline-flows;day=test;run=2026121610");

    private static Task<GaslyticsUnitOutcome> Read(Seam.Harness h, GaslyticsWorkUnit unit, DateTime? startCentral = null) =>
        h.Reader.ReadAsync(unit, Make.Windows(h.Settings, startCentral ?? Slot), CancellationToken.None);

    private static GaslyticsSettings PageSize2 => Make.Settings(x => x.PageSize = 2);

    private static readonly string[] FullRead = { "begin", "GET 1", "stage 2", "GET 2", "stage 2", "GET 3", "stage 1", "apply" };

    // ---- reconciliation, ordering, one apply -------------------------------------------------------

    [Fact]
    public async Task AMultiPageReadStagesEachPageBeforeTheNextRequestAndAppliesOnce()
    {
        var rows = Seam.FlowsRows(D, 5);
        var h = Seam.Reader(GaslyticsDescriptors.PipelineFlows, (r, _) => Seam.Serve(r, rows, 2), PageSize2);

        var outcome = await Read(h, DayUnit());

        Assert.Equal(FullRead, h.Events);
        Assert.Equal((5, 3, 0), (outcome.RowsRead, outcome.Pages, outcome.Restarts));
        Assert.Equal(5, outcome.Applied.Inserted);

        var session = Assert.Single(h.Writer.Sessions);
        Assert.Equal(new[] { 2, 2, 1 }, session.Batches.Select(b => b.Count));
        Assert.Equal(5, session.StagedRowsAtApply);   // @ExpectedRows = every row read
        Assert.Equal(1, h.Writer.Applies);
        Assert.Empty(session.DiscardCauses);

        var point = GaslyticsDescriptors.PipelineFlows.IndexOf("ComponentPointId");
        Assert.Equal(new[] { "P000", "P001", "P002", "P003", "P004" }, session.Batches.SelectMany(b => b).Select(r => (string)r[point]!));

        // Every page asks the same question; only the page number moves.
        Assert.Single(h.Http.Requests.Select(r => r.Query("filter")).Distinct());
        Assert.Single(h.Http.Requests.Select(r => r.Query("sort")).Distinct());
        Assert.All(h.Http.Requests, r => Assert.Equal("2", r.Query("pageSize")));

        var request = session.ApplyRequest!;
        Assert.False(request.ShrinkExempt);
        Assert.Equal(0.01m, request.MaxDeleteFraction);
        Assert.Equal(D, request.ScopeParameters.Single(p => p.Name == "@FlowDateFrom").Value);
        Assert.Equal(D, request.ScopeParameters.Single(p => p.Name == "@FlowDateTo").Value);
    }

    [Fact]
    public async Task AnExactMultipleOfThePageSizeStopsWithoutAnExtraRequest()
    {
        var rows = Seam.FlowsRows(D, 4);
        var h = Seam.Reader(GaslyticsDescriptors.PipelineFlows, (r, _) => Seam.Serve(r, rows, 2), PageSize2);

        var outcome = await Read(h, DayUnit());

        Assert.Equal(new[] { "begin", "GET 1", "stage 2", "GET 2", "stage 2", "apply" }, h.Events);
        Assert.Equal(2, outcome.Pages);
    }

    /// <summary>
    /// A stage that confirms fewer rows than were read breaks the end-of-read reconciliation
    /// (rows read = count = rows staged): the unit fails and nothing is applied.
    /// </summary>
    [Fact]
    public async Task RowsStagedMustReconcileWithRowsReadOrNothingIsApplied()
    {
        var rows = Seam.FlowsRows(D, 5);
        var h = Seam.Reader(GaslyticsDescriptors.PipelineFlows, (r, _) => Seam.Serve(r, rows, 2), PageSize2);
        h.Writer.LostRowsPerBatch = 1;

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Read(h, DayUnit()));

        Assert.Contains("Paging was unstable; nothing was applied", ex.Message);
        Assert.Equal(0, h.Writer.Applies);
        Assert.True(Assert.Single(h.Writer.Sessions).Discarded);
    }

    // ---- an empty page past page 1 -------------------------------------------------------------------

    [Fact]
    public async Task AnEmptyPageTwoIsReRequestedTwiceThenTheUnitRestartsOnceAndSucceeds()
    {
        var rows = Seam.FlowsRows(D, 5);
        var page2Hits = 0;
        var h = Seam.Reader(GaslyticsDescriptors.PipelineFlows, (r, _) =>
            Seam.Page(r) == 2 && ++page2Hits <= 3
                ? Http.Ok(Vendor.Page(Array.Empty<object>(), 5, 2, 2))
                : Seam.Serve(r, rows, 2), PageSize2);

        var outcome = await Read(h, DayUnit());

        Assert.Equal(new[]
        {
            "begin", "GET 1", "stage 2", "GET 2", "GET 2", "GET 2", "discard",
            "begin", "GET 1", "stage 2", "GET 2", "stage 2", "GET 3", "stage 1", "apply"
        }, h.Events);
        Assert.Equal(1, outcome.Restarts);
        Assert.Equal(5, outcome.RowsRead);

        Assert.Equal(2, h.Writer.Sessions.Count);
        Assert.NotEqual(h.Writer.Sessions[0].LoadToken, h.Writer.Sessions[1].LoadToken);   // a restart is a new stage token
        Assert.IsType<GaslyticsRestartException>(Assert.Single(h.Writer.Sessions[0].DiscardCauses));
        Assert.Equal(0, h.Writer.Sessions[0].ApplyCalls);
        Assert.Equal(1, h.Writer.Applies);
        Assert.Equal(5, h.Writer.Sessions[1].StagedRowsAtApply);
    }

    [Fact]
    public async Task AnEmptyPageTwoThatPersistsFailsAfterOneRestartWithNothingApplied()
    {
        var rows = Seam.FlowsRows(D, 5);
        var h = Seam.Reader(GaslyticsDescriptors.PipelineFlows, (r, _) =>
            Seam.Page(r) == 2 ? Http.Ok(Vendor.Page(Array.Empty<object>(), 5, 2, 2)) : Seam.Serve(r, rows, 2), PageSize2);

        var ex = await Assert.ThrowsAsync<GaslyticsRestartException>(() => Read(h, DayUnit()));

        Assert.Contains("page 2", ex.Message);
        Assert.Equal(8, h.Http.Requests.Count);    // (page 1 + page 2 three times) x 2 passes
        Assert.Equal(2, h.Writer.Sessions.Count);
        Assert.All(h.Writer.Sessions, s => Assert.True(s.Discarded));
        Assert.Equal(0, h.Writer.Applies);
    }

    // ---- metadata.count changing between pages (the vendor is publishing) ----------------------------

    [Fact]
    public async Task ACountChangeBetweenPagesRestartsFromPageOneOnce()
    {
        var rows = Seam.FlowsRows(D, 5);
        var changed = false;
        var h = Seam.Reader(GaslyticsDescriptors.PipelineFlows, (r, _) =>
        {
            if (Seam.Page(r) == 2 && !changed)
            {
                changed = true;
                return Seam.Serve(r, rows, 2, count: 6);
            }
            return Seam.Serve(r, rows, 2);
        }, PageSize2);

        var outcome = await Read(h, DayUnit());

        Assert.Equal(new[]
        {
            "begin", "GET 1", "stage 2", "GET 2", "discard",
            "begin", "GET 1", "stage 2", "GET 2", "stage 2", "GET 3", "stage 1", "apply"
        }, h.Events);
        Assert.Equal(1, outcome.Restarts);
        Assert.Contains(h.Log.Entries, e => e.Text.Contains("metadata.count changed from") && e.Text.Contains("restarting from page 1 (once)"));
        Assert.Equal(1, h.Writer.Applies);
    }

    [Fact]
    public async Task ACountChangeThatPersistsFailsTheUnit()
    {
        var rows = Seam.FlowsRows(D, 5);
        var h = Seam.Reader(GaslyticsDescriptors.PipelineFlows, (r, _) =>
            Seam.Serve(r, rows, 2, count: Seam.Page(r) == 1 ? 5 : 6), PageSize2);

        var ex = await Assert.ThrowsAsync<GaslyticsRestartException>(() => Read(h, DayUnit()));

        Assert.Contains("metadata.count changed from", ex.Message);
        Assert.Equal(new[] { "1", "2", "1", "2" }, h.Http.Requests.Select(r => r.Query("page")));   // a count change is never re-requested
        Assert.All(h.Writer.Sessions, s => Assert.True(s.Discarded));
        Assert.Equal(0, h.Writer.Applies);
    }

    [Fact]
    public async Task AKeyRepeatedAcrossPagesFailsTheUnitAndDiscardsTheStage()
    {
        var rows = new object[]
        {
            Vendor.Flows(D, point: "A"), Vendor.Flows(D, point: "B"),
            Vendor.Flows(D, point: "a "), Vendor.Flows(D, point: "C")   // "a " is "A" as SQL compares it
        };
        var h = Seam.Reader(GaslyticsDescriptors.PipelineFlows, (r, _) => Seam.Serve(r, rows, 2), PageSize2);

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Read(h, DayUnit()));

        Assert.Contains("page 2 row 1", ex.Message);
        Assert.Contains("repeats within the read", ex.Message);
        Assert.Equal(new[] { "begin", "GET 1", "stage 2", "GET 2", "discard" }, h.Events);
        Assert.Equal(0, h.Writer.Applies);
    }

    // ---- apply refusals --------------------------------------------------------------------------------

    [Theory]
    [InlineData(StagedScopeFailureKind.ExpectedRowsMismatch, 51601, true)]
    [InlineData(StagedScopeFailureKind.OutOfScope, 51602, true)]
    [InlineData(StagedScopeFailureKind.ApplyLockTimeout, 51604, true)]
    [InlineData(StagedScopeFailureKind.ShrinkGuard, 51603, false)]
    public async Task AnApplyRefusalDiscardsTheStageExceptTheShrinkGuardWhichKeepsIt(StagedScopeFailureKind kind, int number, bool discarded)
    {
        var rows = Seam.FlowsRows(D, 2);
        var h = Seam.Reader(GaslyticsDescriptors.PipelineFlows, (r, _) => Seam.Serve(r, rows, 2), PageSize2);
        h.Writer.Apply = (_, _) => throw new StagedScopeApplyException("arm.PipelineFlows", kind, number, $"refused {number}", new Exception("sql"));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Read(h, DayUnit()));

        var refusal = Assert.IsType<StagedScopeApplyException>(ex.InnerException);
        Assert.Equal(number, refusal.SqlErrorNumber);
        Assert.Contains(kind == StagedScopeFailureKind.ShrinkGuard ? "SHRINK GUARD" : $"error {number}", ex.Message);
        var session = Assert.Single(h.Writer.Sessions);
        Assert.Equal(discarded, session.Discarded);
        Assert.False(session.Applied);
        Assert.Equal(1, session.ApplyCalls);   // never retried within the unit
    }

    // ---- empty scopes (§4.6) ------------------------------------------------------------------------

    [Fact]
    public async Task ALegitimatelyEmptyFlowsDayIsAppliedShrinkExempt()
    {
        var h = Seam.Reader(GaslyticsDescriptors.PipelineFlows, (_, _) => Http.Ok(Vendor.Page(Array.Empty<object>(), 0, 10_000)));

        var outcome = await Read(h, DayUnit(Make.Today.AddDays(2), emptyOk: true));

        Assert.Equal(new[] { "begin", "GET 1", "apply" }, h.Events);
        Assert.Equal(0, outcome.RowsRead);
        var session = Assert.Single(h.Writer.Sessions);
        Assert.True(session.ApplyRequest!.ShrinkExempt);
        Assert.Equal(0, session.StagedRowsAtApply);
    }

    public static TheoryData<string> NonDailyFrequencies() => new() { "Weekly", "Monthly", "Seasonal", "Annual" };

    private static GaslyticsWorkUnit BalancesYear(string frequency) =>
        Make.Unit(GaslyticsScope.Balances(new DateTime(2025, 1, 1), new DateTime(2025, 11, 11), frequency, 315),
            GaslyticsTier.BalancesWeekly, $"market-balances-data;freq={frequency};year=2025;week=20261212");

    /// <summary>A 0-row non-Daily balances scope goes to the apply with the shrink guard ON; an empty stored scope makes that a success.</summary>
    [Theory]
    [MemberData(nameof(NonDailyFrequencies))]
    public async Task AnEmptyNonDailyBalancesScopeSucceedsWhenTheStoredScopeIsEmptyToo(string frequency)
    {
        var h = Seam.Reader(GaslyticsDescriptors.MarketBalances, (_, _) => Http.Ok(Vendor.Page(Array.Empty<object>(), 0, 10_000)));
        h.Writer.Apply = (_, _) => new StagedScopeApplyResult(0, 0, 0);

        var outcome = await Read(h, BalancesYear(frequency));

        Assert.Equal(new[] { "begin", "GET 1", "apply" }, h.Events);
        Assert.Equal(0, outcome.RowsRead);
        var request = Assert.Single(h.Writer.Sessions).ApplyRequest!;
        Assert.False(request.ShrinkExempt);
        Assert.Equal(frequency, request.ScopeParameters.Single(p => p.Name == "@DateFrequency").Value);
        Assert.Contains(h.Log.Entries, e => e.Text.Contains("applied with the shrink guard on"));
    }

    /// <summary>... and when the stored scope still holds rows, the apply refuses (51603) and the stage is KEPT.</summary>
    [Theory]
    [MemberData(nameof(NonDailyFrequencies))]
    public async Task AnEmptyNonDailyBalancesScopeTripsTheShrinkGuardWhenRowsAreStored(string frequency)
    {
        var h = Seam.Reader(GaslyticsDescriptors.MarketBalances, (_, _) => Http.Ok(Vendor.Page(Array.Empty<object>(), 0, 10_000)));
        h.Writer.Apply = (_, _) => throw new StagedScopeApplyException(
            "arm.MarketBalances", StagedScopeFailureKind.ShrinkGuard, 51603, "SHRINK GUARD: S=52 live, N=0 staged", new Exception("sql"));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Read(h, BalancesYear(frequency)));

        Assert.Contains("SHRINK GUARD", ex.Message);
        var session = Assert.Single(h.Writer.Sessions);
        Assert.True(StagedScopeWriter.KeepsStage(Assert.Single(session.DiscardCauses)));
        Assert.False(session.Discarded);
        Assert.False(session.Applied);
    }

    [Fact]
    public async Task AnEmptyDailyBalancesScopeStillFailsWithoutAnApply()
    {
        var h = Seam.Reader(GaslyticsDescriptors.MarketBalances, (_, _) => Http.Ok(Vendor.Page(Array.Empty<object>(), 0, 10_000)));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Read(h, BalancesYear("Daily")));

        Assert.Contains("a scope that always has rows", ex.Message);
        Assert.Equal(0, h.Writer.Applies);
        Assert.Single(h.Http.Requests);
    }

    [Fact]
    public void OnlyNonDailyBalancesScopesMayBeEmptyIfTheStoredScopeIs()
    {
        foreach (var f in new[] { "Weekly", "Monthly", "Seasonal", "Annual" })
            Assert.True(GaslyticsScope.Balances(D, D, f, 1).EmptySucceedsIfStoredEmpty, f);

        Assert.False(GaslyticsScope.Balances(D, D, "Daily", 1).EmptySucceedsIfStoredEmpty);
        Assert.False(GaslyticsScope.FlowsDay(D, false, false).EmptySucceedsIfStoredEmpty);
        Assert.False(GaslyticsScope.FlowsAggregate(D, "Monthly").EmptySucceedsIfStoredEmpty);
        Assert.False(GaslyticsScope.FlowsThr(D.AddDays(-5), D).EmptySucceedsIfStoredEmpty);
        Assert.False(GaslyticsScope.Forecast().EmptySucceedsIfStoredEmpty);

        var s = Make.Settings();
        var units = new GaslyticsWorkUnitProvider(s).BuildBalances(Make.Windows(s, Slot));
        Assert.All(units, u => Assert.Equal(u.Scope.DateFrequency != "Daily", u.Scope.EmptySucceedsIfStoredEmpty));
        Assert.All(units, u => Assert.False(u.Scope.ShrinkExempt));
    }

    // ---- the forecast through the seam ----------------------------------------------------------------

    [Fact]
    public async Task TheForecastIsAppliedUnderTheVintageItsRowsCarry()
    {
        var v = Make.Today;
        var rows = new object[] { Vendor.Forecast(v, v.AddDays(1), 316001), Vendor.Forecast(v, v.AddDays(1), 316002) };
        var h = Seam.Reader(GaslyticsDescriptors.DemandForecast, (_, _) => Http.Ok(Vendor.Page(rows, 2, 10_000)));

        var outcome = await Read(h, Make.Unit(GaslyticsScope.Forecast(), GaslyticsTier.ForecastVintage));

        Assert.Equal(v, outcome.Vintage);
        var request = Assert.Single(h.Writer.Sessions).ApplyRequest!;
        Assert.Equal(v, Assert.Single(request.ScopeParameters).Value);
        Assert.Equal("@ForecastDate", request.ScopeParameters[0].Name);
        Assert.Null(h.Http.Requests[0].Query("filter"));
    }

    [Fact]
    public async Task ALateVintageIsAppliedFirstAndThenFailsTheUnitWithoutADiscard()
    {
        var v = Make.Today.AddDays(-1);
        var rows = new object[] { Vendor.Forecast(v, v.AddDays(1), 316001) };
        var h = Seam.Reader(GaslyticsDescriptors.DemandForecast, (_, _) => Http.Ok(Vendor.Page(rows, 1, 10_000)));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() =>
            Read(h, Make.Unit(GaslyticsScope.Forecast(), GaslyticsTier.ForecastVintage), Make.Today.AddHours(10).AddMinutes(5)));

        Assert.Contains("not published by 10:00 CT", ex.Message);
        var session = Assert.Single(h.Writer.Sessions);
        Assert.True(session.Applied);
        Assert.False(session.Discarded);
    }
}
