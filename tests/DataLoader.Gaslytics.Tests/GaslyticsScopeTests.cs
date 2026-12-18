using System.Data;
using System.Text.RegularExpressions;
using Xunit;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// P2: one scope object per unit produces the filter, the sort, the per-row assertion, the page-1
/// ceiling and the apply parameters (design §0, §4.1–§4.3, §6.2). Every filter and sort string is
/// pinned byte for byte, because a malformed filter answers HTTP 200 with the WHOLE dataset.
/// </summary>
public class GaslyticsScopeTests
{
    private static readonly DateTime D = new(2026, 12, 9);

    private const string SingleDateSort =
        "dateFrequency:asc,nominationCycle:asc,pipelineId:asc,componentPointId:asc,locationTypeCode:asc";

    private const string MultiDateSort = "flowDate:asc," + SingleDateSort;

    [Fact]
    public void FlowsDayFiltersOneDailyFlowDate()
    {
        var s = GaslyticsScope.FlowsDay(D, emptySucceeds: false, shrinkExempt: false);
        Assert.Equal("flowDate = \"2026-12-09\" AND dateFrequency = \"Daily\"", s.Filter);
        Assert.Equal(SingleDateSort, s.Sort);
        Assert.Equal(200_000, s.Ceiling);
        Assert.False(s.EmptySucceeds);
        Assert.False(s.ShrinkExempt);
    }

    [Fact]
    public void FarFutureIsOpenEndedEmptyOkShrinkExemptAndSortsByFlowDateFirst()
    {
        var s = GaslyticsScope.FlowsFuture(new DateTime(2026, 12, 19));
        Assert.Equal("flowDate >= \"2026-12-19\" AND dateFrequency = \"Daily\"", s.Filter);
        Assert.Equal(MultiDateSort, s.Sort);
        Assert.Null(s.To);
        Assert.Equal(200_000, s.Ceiling);
        Assert.True(s.EmptySucceeds);
        Assert.True(s.ShrinkExempt);
    }

    [Theory]
    [InlineData("Weekly", "2026-12-10")]
    [InlineData("Monthly", "2026-12-01")]
    [InlineData("Seasonal", "2026-11-01")]
    [InlineData("Annual", "2026-01-01")]
    public void AggregateFiltersOnePeriodOfOneFrequency(string frequency, string period)
    {
        var s = GaslyticsScope.FlowsAggregate(DateTime.Parse(period), frequency);
        Assert.Equal($"flowDate = \"{period}\" AND dateFrequency = \"{frequency}\"", s.Filter);
        Assert.Equal(SingleDateSort, s.Sort);
        Assert.Equal(100_000, s.Ceiling);
        Assert.False(s.EmptySucceeds);
    }

    [Fact]
    public void ThrWarmFiltersADailyRangeToThroughputRowsWithAPerDayCeiling()
    {
        var s = GaslyticsScope.FlowsThr(new DateTime(2026, 9, 17), new DateTime(2026, 11, 17));
        Assert.Equal(
            "flowDate >= \"2026-09-17\" AND flowDate <= \"2026-11-17\" AND dateFrequency = \"Daily\" AND locationTypeCode = \"THR\"",
            s.Filter);
        Assert.Equal(MultiDateSort, s.Sort);
        Assert.Equal(2_000 * 62, s.Ceiling);
        Assert.False(s.EmptySucceeds);
    }

    [Fact]
    public void BalancesRecentIsOpenEndedPerFrequency()
    {
        var s = GaslyticsScope.Balances(new DateTime(2025, 11, 12), null, "Daily", 431);
        Assert.Equal("flowDate >= \"2025-11-12\" AND dateFrequency = \"Daily\"", s.Filter);
        Assert.Equal("flowDate:asc,geographyPov:asc,concept:asc,category:asc,rowOrderRanking:asc", s.Sort);
        Assert.Equal(5_000 * 431, s.Ceiling);
    }

    [Fact]
    public void BalancesWeeklyYearIsAClosedRange()
    {
        var s = GaslyticsScope.Balances(new DateTime(2005, 1, 1), new DateTime(2005, 12, 31), "Weekly", 365);
        Assert.Equal("flowDate >= \"2005-01-01\" AND flowDate <= \"2005-12-31\" AND dateFrequency = \"Weekly\"", s.Filter);
        Assert.Equal(5_000 * 365, s.Ceiling);
    }

    [Fact]
    public void ForecastIsUnfilteredOnPurposeButStillCeilinged()
    {
        var s = GaslyticsScope.Forecast();
        Assert.Null(s.Filter);
        Assert.Equal("flowDate:asc,modelId:asc,pointOfView:asc", s.Sort);
        Assert.Equal(20_000, s.Ceiling);
        Assert.False(s.EmptySucceeds);
        Assert.True(s.IsVintage);
    }

    /// <summary>
    /// The page URI: the filter and sort escaped, pageSize and page explicit, no secret, no
    /// <c>==</c> (the ignored-filter trigger, API §3.1).
    /// </summary>
    [Fact]
    public void ThePageUriIsPinnedByteForByte()
    {
        var reader = Make.Reader(GaslyticsDescriptors.PipelineFlows, new StubHandler((_, _) => Http.Ok("{}")), Make.Settings());
        var uri = reader.BuildPageUri(GaslyticsScope.FlowsDay(D, false, false), page: 3, pageSize: 10_000);

        Assert.Equal(
            "https://api.ci.spglobal.com/analytics/gas/na-gas/v1/pipeline-flows" +
            "?filter=flowDate%20%3D%20%222026-12-09%22%20AND%20dateFrequency%20%3D%20%22Daily%22" +
            "&sort=dateFrequency%3Aasc%2CnominationCycle%3Aasc%2CpipelineId%3Aasc%2CcomponentPointId%3Aasc%2ClocationTypeCode%3Aasc" +
            "&pageSize=10000&page=3",
            uri);

        var forecast = Make.Reader(GaslyticsDescriptors.DemandForecast, new StubHandler((_, _) => Http.Ok("{}")), Make.Settings())
            .BuildPageUri(GaslyticsScope.Forecast(), 1, 10_000);
        Assert.Equal(
            "https://api.ci.spglobal.com/analytics/gas/na-gas/v1/modeled-demand-forecast" +
            "?sort=flowDate%3Aasc%2CmodelId%3Aasc%2CpointOfView%3Aasc&pageSize=10000&page=1",
            forecast);
    }

    /// <summary>Every filter of a full run uses only API §2.3 operators with double-quoted literals.</summary>
    [Fact]
    public void EveryFilterOfAFullRunUsesOnlyTheDocumentedOperators()
    {
        var settings = Make.Settings();
        var w = Make.Windows(settings, Make.Today.AddHours(10).AddMinutes(10));
        var provider = new GaslyticsWorkUnitProvider(settings);
        var aggregates = new Dictionary<string, IReadOnlyList<DateTime>>
        {
            ["Monthly"] = new[] { new DateTime(2026, 10, 1), new DateTime(2026, 12, 1) },
            ["Weekly"] = new[] { new DateTime(2026, 12, 10) }
        };
        var units = provider.BuildFlows(w, new GaslyticsFlowsInputs(Make.History(), new DateTime(2021, 12, 16), aggregates))
            .Concat(provider.BuildBalances(w)).ToList();

        var clause = @"(flowDate|dateFrequency|locationTypeCode) (=|>=|<=|!=) ""[^""]*""";
        var grammar = new Regex($"^{clause}( AND {clause})*$");
        foreach (var u in units)
        {
            Assert.NotNull(u.Scope.Filter);
            Assert.Matches(grammar, u.Scope.Filter!);
            Assert.DoesNotContain("==", u.Scope.Filter!);
            Assert.DoesNotContain("'", u.Scope.Filter!);
        }
    }

    // ---- the per-row scope assertion ------------------------------------------------------------

    private static object?[] FlowsRow(DateTime flowDate, string frequency = "Daily", string locationType = "D")
    {
        var row = new object?[GaslyticsDescriptors.PipelineFlows.Columns.Count];
        row[GaslyticsDescriptors.PipelineFlows.IndexOf("FlowDate")] = flowDate;
        row[GaslyticsDescriptors.PipelineFlows.IndexOf("DateFrequency")] = frequency;
        row[GaslyticsDescriptors.PipelineFlows.IndexOf("LocationTypeCode")] = locationType;
        return row;
    }

    [Fact]
    public void ARowInsideTheScopePasses()
    {
        DateTime? vintage = null;
        Assert.Null(GaslyticsScope.FlowsDay(D, false, false).Violation(FlowsRow(D), ref vintage));
        Assert.Null(GaslyticsScope.FlowsFuture(D).Violation(FlowsRow(D.AddDays(400)), ref vintage));
        Assert.Null(GaslyticsScope.FlowsThr(D.AddDays(-5), D).Violation(FlowsRow(D.AddDays(-2), locationType: "THR"), ref vintage));
    }

    [Fact]
    public void AnOutOfScopeRowIsRejectedWithTheReason()
    {
        DateTime? vintage = null;
        var day = GaslyticsScope.FlowsDay(D, false, false);

        Assert.Contains("after the scope's 2026-12-09", day.Violation(FlowsRow(D.AddDays(1)), ref vintage));
        Assert.Contains("before the scope's 2026-12-09", day.Violation(FlowsRow(D.AddDays(-1)), ref vintage));
        Assert.Contains("dateFrequency 'Weekly'", day.Violation(FlowsRow(D, "Weekly"), ref vintage));
        Assert.Contains("flowDate is missing", day.Violation(new object?[GaslyticsDescriptors.PipelineFlows.Columns.Count], ref vintage));

        // A whole-dataset 200 (API §3.1) carries other days and frequencies: each is caught.
        var future = GaslyticsScope.FlowsFuture(D);
        Assert.NotNull(future.Violation(FlowsRow(D.AddDays(-1)), ref vintage));
        Assert.NotNull(GaslyticsScope.FlowsAggregate(D, "Monthly").Violation(FlowsRow(D), ref vintage));
    }

    [Fact]
    public void TheThrScopeRejectsOtherLocationTypesIncludingTheEmptyCode()
    {
        DateTime? vintage = null;
        var thr = GaslyticsScope.FlowsThr(D.AddDays(-5), D);
        Assert.Contains("locationTypeCode 'D'", thr.Violation(FlowsRow(D), ref vintage));
        Assert.Contains("locationTypeCode ''", thr.Violation(FlowsRow(D, locationType: ""), ref vintage));
        Assert.NotNull(thr.Violation(FlowsRow(D, locationType: "thr"), ref vintage));
    }

    [Fact]
    public void TheForecastScopeFixesTheVintageOnTheFirstRowAndRejectsASecond()
    {
        var f = GaslyticsDescriptors.DemandForecast;
        object?[] Row(DateTime v)
        {
            var r = new object?[f.Columns.Count];
            r[f.IndexOf("ForecastDate")] = v;
            r[f.IndexOf("FlowDate")] = v.AddDays(1);
            return r;
        }

        var scope = GaslyticsScope.Forecast();
        DateTime? vintage = null;
        Assert.Null(scope.Violation(Row(Make.Today), ref vintage));
        Assert.Equal(Make.Today, vintage);
        Assert.Null(scope.Violation(Row(Make.Today), ref vintage));
        Assert.Contains("two vintages", scope.Violation(Row(Make.Today.AddDays(-1)), ref vintage));
    }

    // ---- the apply parameters --------------------------------------------------------------------

    [Fact]
    public void FlowsApplyParametersCarryTheScopeExactly()
    {
        var r = GaslyticsScope.FlowsDay(D, false, false).ApplyRequest(0.01m, null);
        var p = r.ScopeParameters.ToDictionary(x => x.Name);

        Assert.Equal(D, p["@FlowDateFrom"].Value);
        Assert.Equal(D, p["@FlowDateTo"].Value);
        Assert.Equal("Daily", p["@DateFrequency"].Value);
        Assert.Equal(16, p["@DateFrequency"].Size);
        Assert.Null(p["@LocationTypeCode"].Value);
        Assert.Equal(8, p["@LocationTypeCode"].Size);
        Assert.Equal(SqlDbType.Date, p["@FlowDateFrom"].Type);
        Assert.Equal(0.01m, r.MaxDeleteFraction);
        Assert.False(r.ShrinkExempt);
        Assert.Equal("flowDate 2026-12-09 Daily", r.ScopeDescription);

        var future = GaslyticsScope.FlowsFuture(D).ApplyRequest(0.01m, null);
        Assert.Null(future.ScopeParameters.Single(x => x.Name == "@FlowDateTo").Value);
        Assert.True(future.ShrinkExempt);

        var thr = GaslyticsScope.FlowsThr(D.AddDays(-5), D).ApplyRequest(0.01m, null);
        Assert.Equal("THR", thr.ScopeParameters.Single(x => x.Name == "@LocationTypeCode").Value);
    }

    [Fact]
    public void BalancesAndForecastApplyParameters()
    {
        var b = GaslyticsScope.Balances(D, null, "Monthly", 10).ApplyRequest(0.02m, null);
        Assert.Equal(new[] { "@FlowDateFrom", "@FlowDateTo", "@DateFrequency" }, b.ScopeParameters.Select(x => x.Name));
        Assert.Equal("Monthly", b.ScopeParameters[2].Value);

        var f = GaslyticsScope.Forecast().ApplyRequest(0.01m, Make.Today);
        Assert.Equal("@ForecastDate", Assert.Single(f.ScopeParameters).Name);
        Assert.Equal(Make.Today, f.ScopeParameters[0].Value);

        Assert.Throws<InvalidOperationException>(() => GaslyticsScope.Forecast().ApplyRequest(0.01m, null));
    }

    [Fact]
    public void OverlapIsJudgedPerEndpointFrequencyLocationTypeAndRange()
    {
        var day = GaslyticsScope.FlowsDay(D, false, false);
        Assert.True(day.Overlaps(GaslyticsScope.FlowsDay(D, true, true)));
        Assert.False(day.Overlaps(GaslyticsScope.FlowsDay(D.AddDays(1), false, false)));
        Assert.False(day.Overlaps(GaslyticsScope.FlowsAggregate(D, "Monthly")));
        Assert.True(day.Overlaps(GaslyticsScope.FlowsThr(D.AddDays(-3), D)));
        Assert.True(GaslyticsScope.FlowsFuture(D.AddDays(-10)).Overlaps(day));
        Assert.False(day.Overlaps(GaslyticsScope.Balances(D, D, "Daily", 1)));
        Assert.True(GaslyticsScope.Forecast().Overlaps(GaslyticsScope.Forecast()));
    }
}
