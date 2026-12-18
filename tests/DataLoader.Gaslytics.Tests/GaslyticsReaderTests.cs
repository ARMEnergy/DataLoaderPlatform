using System.Reflection;
using System.Runtime.ExceptionServices;
using Xunit;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// The page loop's guards (design §3, §6.2) against a fake vendor. Nothing here reaches a database:
/// the writer has an EMPTY connection string, so a stage or apply call fails immediately with
/// <see cref="InvalidOperationException"/> ("ConnectionString has not been initialized"), before any
/// network I/O. That is used deliberately below to prove WHERE the loop stopped: a guard that
/// fires throws a <see cref="GaslyticsUnitException"/> before the first stage call; a page that
/// passes every guard reaches the stage and fails there instead.
///
/// <para>⚠ Multi-page behaviour (reconciliation across pages, an empty page 2, a count change on
/// page 2) is NOT reachable offline: page 1 must be staged first, and
/// <see cref="DataLoader.Core.Sinks.StagedScopeWriter"/> is sealed and opens its own
/// <c>SqlConnection</c>. See the report: the reader has no stage seam.</para>
/// </summary>
public class GaslyticsReaderTests
{
    private static readonly GaslyticsEndpoint Flows = GaslyticsDescriptors.PipelineFlows;
    private static readonly DateTime D = new(2026, 12, 13);
    private static readonly DateTime Slot = Make.Today.AddHours(10).AddMinutes(10);

    private static GaslyticsWorkUnit DayUnit(DateTime? day = null, bool emptyOk = false) =>
        Make.Unit(GaslyticsScope.FlowsDay(day ?? D, emptyOk, emptyOk), GaslyticsTier.FlowsRecent,
            $"pipeline-flows;day={GaslyticsTime.Iso(day ?? D)};run=2026121610");

    private static Task<GaslyticsUnitOutcome> Read(
        GaslyticsEndpoint endpoint, StubHandler http, GaslyticsWorkUnit unit, GaslyticsSettings? s = null, ListLogger? log = null)
    {
        s ??= Make.Settings();
        return Make.Reader(endpoint, http, s, log).ReadAsync(unit, Make.Windows(s, Slot), CancellationToken.None);
    }

    private static StubHandler Always(string body) => new((_, _) => Http.Ok(body));

    // ---- page 1: the ignored-filter ceiling ----------------------------------------------------

    /// <summary>
    /// API §3.1: a malformed filter answers 200 with all 203,766,724 rows. Page 1's count trips the
    /// ceiling and NOTHING further is requested.
    /// </summary>
    [Fact]
    public async Task AnIgnoredFilterTripsThePageOneCeilingBeforeASecondRequest()
    {
        var http = Always(Vendor.Page(Array.Empty<object>(), 203_766_724, 10_000));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Read(Flows, http, DayUnit()));

        Assert.Contains("exceeds this unit's ceiling", ex.Message);
        Assert.Contains("flowDate = \"2026-12-13\" AND dateFrequency = \"Daily\"", ex.Message);
        Assert.Single(http.Requests);
        Assert.Equal("1", http.Requests[0].Query("page"));
    }

    [Fact]
    public async Task TheUnfilteredForecastIsCeilingedToo()
    {
        var http = Always(Vendor.Page(Array.Empty<object>(), 20_001, 10_000));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() =>
            Read(GaslyticsDescriptors.DemandForecast, http, Make.Unit(GaslyticsScope.Forecast(), GaslyticsTier.ForecastVintage)));

        Assert.Contains("Filter: (none)", ex.Message);
        Assert.Single(http.Requests);
        Assert.Null(http.Requests[0].Query("filter"));
    }

    [Fact]
    public async Task TheCeilingItselfIsStillAllowed()
    {
        // count == ceiling passes the guard; the 1-row page is then "short" and is re-requested.
        var s = Make.Settings(x => x.PageSize = 10_000);
        var http = Always(Vendor.Page(new object[] { Vendor.Flows(D) }, 200_000, 10_000));

        var ex = await Assert.ThrowsAsync<GaslyticsRestartException>(() => Read(Flows, http, DayUnit(), s));
        Assert.DoesNotContain("ceiling", ex.Message);
    }

    // ---- page 1: empty results (§4.6) -----------------------------------------------------------

    [Fact]
    public async Task ZeroRowsFailsAScopeThatAlwaysHasRows()
    {
        var http = Always(Vendor.Page(Array.Empty<object>(), 0, 10_000));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Read(Flows, http, DayUnit()));

        Assert.Contains("a scope that always has rows", ex.Message);
        Assert.Single(http.Requests);
    }

    /// <summary>
    /// D+2 and Far future may be empty: the loop stops after page 1 (no page 2 request) and goes
    /// straight to the apply, which is where this offline test ends.
    /// </summary>
    [Theory]
    [InlineData("{\"metadata\":{\"count\":0,\"page\":1,\"pageSize\":10000},\"results\":[]}")]
    [InlineData("{\"metadata\":{\"count\":0,\"page\":1,\"pageSize\":10000},\"results\":null}")]
    public async Task ALegitimatelyEmptyScopeStopsAfterPageOneAndGoesToTheApply(string body)
    {
        var http = Always(body);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(Flows, http, DayUnit(Make.Today.AddDays(2), emptyOk: true)));

        Assert.Single(http.Requests);
    }

    // ---- page 1: short or empty pages -----------------------------------------------------------

    /// <summary>
    /// Count says 5 rows at pageSize 2, but page 1 holds 1 (or 0): the page is re-requested twice,
    /// then the unit restarts from page 1 ONCE with a new stage token, then fails. 3 + 3 requests,
    /// all for page 1; nothing was staged, so nothing is discarded.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task AShortPageIsReRequestedTwiceThenTheUnitRestartsOnceThenFails(int rowsOnPage)
    {
        var s = Make.Settings(x => x.PageSize = 2);
        var rows = Enumerable.Range(0, rowsOnPage).Select(i => (object)Vendor.Flows(D, point: $"P{i}")).ToArray();
        var http = Always(Vendor.Page(rows, 5, 2));
        var log = new ListLogger();

        var ex = await Assert.ThrowsAsync<GaslyticsRestartException>(() => Read(Flows, http, DayUnit(), s, log));

        Assert.Contains("were due", ex.Message);
        Assert.Equal(6, http.Requests.Count);
        Assert.All(http.Requests, r => Assert.Equal("1", r.Query("page")));
        Assert.All(http.Requests, r => Assert.Equal("2", r.Query("pageSize")));
        Assert.Equal(4, log.Entries.Count(e => e.Text.Contains("re-requesting the page")));
        Assert.Single(log.Entries, e => e.Text.Contains("restarting from page 1 (once)"));
        Assert.DoesNotContain(log.Entries, e => e.Text.Contains("could not discard"));
    }

    [Fact]
    public async Task AShortPageThatComesBackWholeOnReRequestIsUsed()
    {
        var s = Make.Settings(x => x.PageSize = 2);
        var whole = Vendor.Page(new object[] { Vendor.Flows(D, point: "A"), Vendor.Flows(D, point: "B") }, 2, 2);
        var shortPage = Vendor.Page(new object[] { Vendor.Flows(D, point: "A") }, 2, 2);
        var http = new StubHandler((_, n) => Http.Ok(n == 1 ? shortPage : whole));

        // The second answer passes every guard and reaches the stage (where the offline test ends).
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(Flows, http, DayUnit(), s));
        Assert.Equal(2, http.Requests.Count);
    }

    // ---- page 1: rows -----------------------------------------------------------------------------

    [Theory]
    [InlineData("2026-12-14", "Daily", "after the scope's 2026-12-13")]
    [InlineData("2026-12-13", "Weekly", "dateFrequency 'Weekly'")]
    public async Task AnOutOfScopeRowFailsTheUnitBeforeAnythingIsStaged(string flowDate, string frequency, string reason)
    {
        var s = Make.Settings(x => x.PageSize = 2);
        var http = Always(Vendor.Page(new object[]
        {
            Vendor.Flows(D, point: "A"),
            Vendor.Flows(DateTime.Parse(flowDate), frequency, point: "B")
        }, 2, 2));
        var log = new ListLogger();

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Read(Flows, http, DayUnit(), s, log));

        Assert.Contains("page 1 row 2: a row outside the unit's scope", ex.Message);
        Assert.Contains(reason, ex.Message);
        Assert.Single(http.Requests);
        Assert.DoesNotContain(log.Entries, e => e.Text.Contains("could not discard"));
    }

    [Theory]
    [InlineData("THR299", "THR299")]
    [InlineData("THR299", "thr299 ")]   // the stage PK compares as SQL will: case-insensitive, trailing blanks ignored
    public async Task ARepeatedKeyFailsTheUnit(string first, string second)
    {
        var s = Make.Settings(x => x.PageSize = 2);
        var http = Always(Vendor.Page(new object[] { Vendor.Flows(D, point: first), Vendor.Flows(D, point: second) }, 2, 2));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Read(Flows, http, DayUnit(), s));

        Assert.Contains("repeats within the read", ex.Message);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task AMalformedRowFailsTheUnitNamingPageRowAndColumn()
    {
        var s = Make.Settings(x => x.PageSize = 2);
        var bad = Vendor.Flows(D, point: "B");
        bad.Remove("scheduledVolume");
        var http = Always(Vendor.Page(new object[] { Vendor.Flows(D, point: "A"), bad }, 2, 2));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Read(Flows, http, DayUnit(), s));

        Assert.Contains("page 1 row 2: ScheduledVolume (scheduledVolume): field missing", ex.Message);
        Assert.IsType<GaslyticsRowException>(ex.InnerException);
    }

    [Fact]
    public async Task TwoForecastVintagesInOneReadFailTheUnit()
    {
        var v = Make.Today;
        var http = Always(Vendor.Page(new object[] { Vendor.Forecast(v, v.AddDays(1), 1), Vendor.Forecast(v.AddDays(-1), v.AddDays(1), 2) }, 2, 10_000));

        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() =>
            Read(GaslyticsDescriptors.DemandForecast, http, Make.Unit(GaslyticsScope.Forecast(), GaslyticsTier.ForecastVintage)));

        Assert.Contains("two vintages", ex.Message);
    }

    [Fact]
    public async Task AnUnknownVendorFieldWarnsOnceAndTheDataKeepsFlowing()
    {
        var s = Make.Settings(x => x.PageSize = 2);
        var row = Vendor.Flows(D, point: "A");
        row["brandNewField"] = 7;
        var row2 = Vendor.Flows(D, point: "B");
        row2["brandNewField"] = 8;
        var http = Always(Vendor.Page(new object[] { row, row2 }, 2, 2));
        var log = new ListLogger();

        // Reaches the stage (the offline end), so the field did not stop the unit.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(Flows, http, DayUnit(), s, log));
        Assert.Single(log.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Text.Contains("brandNewField"));
    }

    // ---- the envelope ----------------------------------------------------------------------------

    [Theory]
    [InlineData("{\"results\":[]}", "without a 'metadata' envelope")]
    [InlineData("{\"metadata\":{\"page\":1},\"results\":[]}", "metadata.count is missing")]
    [InlineData("{\"metadata\":{\"count\":\"5\"},\"results\":[]}", "metadata.count is missing")]
    [InlineData("{\"metadata\":{\"count\":5,\"pageSize\":1000},\"results\":[]}", "did not honour")]
    [InlineData("{\"metadata\":{\"count\":5,\"pageSize\":10000}}", "without a 'results' array")]
    public async Task AMalformedEnvelopeFailsTheUnit(string body, string reason)
    {
        var http = Always(body);
        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => Read(Flows, http, DayUnit()));
        Assert.Contains(reason, ex.Message);
        Assert.Single(http.Requests);
    }

    // ---- discard on failure ----------------------------------------------------------------------

    /// <summary>
    /// A page that passes every guard is staged; when the stage call fails, the best-effort discard
    /// runs (and fails too, offline), and the error the caller sees is still the STAGE's, not the
    /// discard's.
    /// </summary>
    [Fact]
    public async Task AFailedDiscardNeverMasksTheOriginalError()
    {
        var s = Make.Settings(x => x.PageSize = 2);
        var http = Always(Vendor.Page(new object[] { Vendor.Flows(D, point: "A"), Vendor.Flows(D, point: "B") }, 2, 2));
        var log = new ListLogger();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Read(Flows, http, DayUnit(), s, log));

        Assert.Contains("WriteAsync", ex.StackTrace);
        Assert.DoesNotContain("DiscardAsync", ex.StackTrace);
        Assert.Single(log.Entries, e => e.Text.Contains("could not discard stage token"));
        Assert.Single(http.Requests);
    }

    // ---- forecast deadline (§4.3); private and pure, so reached by reflection --------------------

    private static void Enforce(DateTime vintage, DateTime startCentral, DateTime? slotCentral = null, ListLogger? log = null)
    {
        var s = Make.Settings();
        var reader = Make.Reader(GaslyticsDescriptors.DemandForecast, Always("{}"), s, log);
        var method = typeof(GaslyticsSourceReader).GetMethod("EnforceForecastDeadline", BindingFlags.NonPublic | BindingFlags.Instance)
                     ?? throw new MissingMethodException("GaslyticsSourceReader.EnforceForecastDeadline");
        try
        {
            method.Invoke(reader, new object?[]
            {
                Make.Unit(GaslyticsScope.Forecast(), GaslyticsTier.ForecastVintage), vintage, Make.Windows(s, startCentral, slotCentral)
            });
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
        }
    }

    [Fact]
    public void TodaysVintageAlwaysSucceeds()
    {
        Enforce(Make.Today, Make.Today.AddHours(5).AddMinutes(10));
        Enforce(Make.Today, Make.Today.AddHours(23).AddMinutes(10));
    }

    [Fact]
    public void YesterdaysVintageBeforeTheDeadlineIsNotYetPublishedNotAFailure()
    {
        var log = new ListLogger();
        Enforce(Make.Today.AddDays(-1), Make.Today.AddHours(9).AddMinutes(59), log: log);
        Assert.Contains(log.Entries, e => e.Text.Contains("not yet published"));
    }

    [Fact]
    public void YesterdaysVintageAtOrAfterTheDeadlineFailsTheUnit()
    {
        var ex = Assert.Throws<GaslyticsUnitException>(() => Enforce(Make.Today.AddDays(-1), Make.Today.AddHours(10)));
        Assert.Contains("not published by 10:00 CT", ex.Message);
    }

    [Fact]
    public void TheDeadlineIsJudgedOnTheStartNotTheSlot()
    {
        // Slot 09:10 but the run started 10:05: the deadline has passed.
        Assert.Throws<GaslyticsUnitException>(() =>
            Enforce(Make.Today.AddDays(-1), Make.Today.AddHours(10).AddMinutes(5), Make.Today.AddHours(9).AddMinutes(10)));
    }

    [Fact]
    public void AVintageMoreThanADayOldFailsAtAnyHour()
    {
        var ex = Assert.Throws<GaslyticsUnitException>(() => Enforce(Make.Today.AddDays(-2), Make.Today.AddHours(5).AddMinutes(10)));
        Assert.Contains("more than a day before", ex.Message);
    }
}
