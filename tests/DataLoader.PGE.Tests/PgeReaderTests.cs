using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.PGE.Tests;

/// <summary>
/// The archive reader's status matrix (design §4) over the real retry/buffering stack: the backward-counting
/// <c>start_date</c>, a T..T+2 answer = "plan not yet posted", the empty and default-8-day traps, the 301 and the
/// 0-byte 200 on a malformed date, placeholders in the staged rows, and forecast versions only on change.
/// </summary>
public class PgeReaderTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime T = Kit.D("2026-12-16");
    private static readonly DateTime Late = new(2026, 12, 16, 23, 7, 0);   // Central; 21:07 PT, when the verification bodies were read

    private static PgeEndpoint Storage => PgeDescriptors.Storage;
    private static PgeEndpoint Supply => PgeDescriptors.SupplyDemand;

    private static async Task<(Rig Rig, PgeUnitOutcome? Outcome, Exception? Error)> Read(PgeWorkUnit unit, Func<HttpResponseMessage> answer)
    {
        var rig = new Rig();
        rig.Http.Route(Urls.For(unit.Endpoint, unit.Scope.From, unit.Scope.To), answer);
        try
        {
            return (rig, await rig.Reader().ReadAsync(unit, rig.Run(Late), Ct), null);
        }
        catch (Exception ex)
        {
            return (rig, null, ex);
        }
    }

    private static PgeWorkUnit ForecastUnit(PgeEndpoint e) => Rig.Unit(e, PgeUnitKind.Forecast, T, T.AddDays(3));

    // ---- the request: start_date is ALWAYS the later date ------------------------------------------------------

    [Theory]
    [InlineData("2026-12-16", "2026-12-19", "start_date=2026-12-19&end_date=2026-12-16")]
    [InlineData("2026-12-13", "2026-12-15", "start_date=2026-12-15&end_date=2026-12-13")]
    [InlineData("2015-01-01", "2015-01-31", "start_date=2015-01-31&end_date=2015-01-01")]
    [InlineData("2026-12-15", "2026-12-15", "start_date=2026-12-15&end_date=2026-12-15")]
    public void The_archive_URL_puts_the_later_date_in_start_date(string from, string to, string query)
    {
        var api = new PgeApiClient(new HttpClient(), Kit.Settings(), new ListLogger());
        Assert.Equal($"{Urls.Base}bin/pipeline/storageactivityarchive?{query}", api.ArchiveUri(ArchiveScope.Create(Storage, Kit.D(from), Kit.D(to))));
        Assert.Equal($"{Urls.Base}bin/pipeline/supplydemandarchive?{query}", api.ArchiveUri(ArchiveScope.Create(Supply, Kit.D(from), Kit.D(to))));
    }

    [Fact]
    public void A_scope_is_refused_before_any_request_when_reversed_or_longer_than_366_days()
    {
        Assert.Contains("is reversed", Assert.Throws<PgeUnitException>(() => ArchiveScope.Create(Storage, T, T.AddDays(-1))).Message);
        Assert.Contains("longer than 366", Assert.Throws<PgeUnitException>(() => ArchiveScope.Create(Storage, T.AddDays(-366), T)).Message);
        Assert.Equal(366, ArchiveScope.Create(Storage, T.AddDays(-365), T).Days);
        Assert.Equal(new[] { T.AddDays(3), T.AddDays(2), T.AddDays(1), T }, ArchiveScope.Create(Storage, T, T.AddDays(3)).ExpectedDescending);
    }

    // ---- forecasts -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_four_column_forecast_is_staged_with_its_placeholders_and_applied_with_the_archive_plan_identity()
    {
        var (rig, outcome, error) = await Read(ForecastUnit(Storage), () => Res.Archive(Body.KeepNewest(Kit.Text(Body.StorageVerify), 4)));
        Assert.Null(error);

        Assert.Equal("https://www.pge.com/bin/pipeline/storageactivityarchive?start_date=2026-12-19&end_date=2026-12-16", Assert.Single(rig.Http.Requests));
        var session = rig.Writers.Forecast.Session;
        Assert.Equal(64, session.StagedRows);
        Assert.Equal(1, session.StageCalls);
        Assert.All(session.Rows, r => Assert.Equal(("storage", T), ((string)r[0]!, (DateTime)r[1]!)));
        Assert.Equal(10, session.Rows.Count(r => (bool)r[6]!));
        Assert.All(session.Rows.Where(r => (bool)r[6]!), r => Assert.Contains((byte)r[3]!, new byte[] { 13, 14, 16 }));

        Assert.Equal(new[] { "@Endpoint", "@IssueDate", "@SeenAt", "@Horizon", "@ContentHash", "@PlanNum", "@PlanTimestamp", "@PlanTimestampText", "@ValueSource" },
            session.ApplyRequest!.ScopeParameters.Select(p => p.Name));
        Assert.Equal("storage", session.Parameter("@Endpoint"));
        Assert.Equal(T, session.Parameter("@IssueDate"));
        Assert.Equal(T.AddDays(3), session.Parameter("@Horizon"));
        Assert.Equal("A", session.Parameter("@ValueSource"));
        Assert.Null(session.Parameter("@PlanNum"));
        Assert.Null(session.Parameter("@PlanTimestamp"));
        Assert.Equal(32, ((byte[])session.Parameter("@ContentHash")!).Length);
        var seenAt = (DateTimeOffset)session.Parameter("@SeenAt")!;
        Assert.Equal(0, seenAt.Ticks % TimeSpan.TicksPerSecond);
        Assert.Equal(0m, session.ApplyRequest.MaxDeleteFraction);
        Assert.False(session.ApplyRequest.ShrinkExempt);
        Assert.Contains("10 placeholder zero(s)", outcome!.Note);
    }

    [Fact]
    public async Task The_supply_and_demand_forecast_stages_124_rows_and_no_placeholder()
    {
        var (rig, _, error) = await Read(ForecastUnit(Supply), () => Res.Archive(Body.KeepNewest(Kit.Text(Body.SupplyVerify), 4)));
        Assert.Null(error);
        Assert.Equal(124, rig.Writers.Forecast.Session.StagedRows);
        Assert.DoesNotContain(rig.Writers.Forecast.Session.Rows, r => (bool)r[6]!);
    }

    [Theory]
    [InlineData("storage")]
    [InlineData("supplydemand")]
    public async Task A_T_to_T_plus_2_answer_means_the_plan_is_not_yet_posted_and_stores_nothing(string endpoint)
    {
        var e = PgeDescriptors.Find(endpoint)!;
        var verify = e == Storage ? Body.StorageVerify : Body.SupplyVerify;
        var clipped = Body.DropNewest(Body.KeepNewest(Kit.Text(verify), 4));   // 12/18..12/16: T+3 dropped by the vendor

        var (rig, outcome, error) = await Read(ForecastUnit(e), () => Res.Archive(clipped));

        Assert.Null(error);
        Assert.True(outcome!.NotYet);
        Assert.Contains("plan not yet posted", outcome.Note);
        Assert.Empty(rig.Writers.Writers.Values.SelectMany(w => w.Sessions));
        Assert.Equal(1, rig.Http.Requests.Count);
    }

    [Fact]
    public async Task An_empty_date_line_for_a_forecast_is_a_0_row_success_with_a_warning()
    {
        var (rig, outcome, error) = await Read(ForecastUnit(Storage), () => Res.Fixture("raw/stor_start_date_2026-12-21_end_date_2026-12-20.txt"));
        Assert.Null(error);
        Assert.True(outcome!.NotYet);
        Assert.Contains(rig.Log.At(LogLevel.Warning), w => w.Contains("EMPTY date line"));
        Assert.Empty(rig.Writers.Writers.Values.SelectMany(w => w.Sessions));
    }

    [Theory]
    [InlineData("raw/stor_start_date_2026-12-16_end_date_2026-12-19.txt")]   // the natural-order trap: 12/16..12/13 back
    [InlineData("raw/stor_x_1.txt")]                                         // parameters ignored: the default 8 days
    [InlineData("raw/stor_2026-12-14.txt")]                                  // one day
    public async Task Any_other_date_set_for_a_forecast_fails_and_is_not_retried(string file)
    {
        var (rig, _, error) = await Read(ForecastUnit(Storage), () => Res.Fixture(file));
        Assert.IsType<PgeUnitException>(error);
        Assert.Contains("parameters ignored or swapped", error!.Message);
        Assert.Equal(1, rig.Http.Requests.Count);
        Assert.Empty(rig.Writers.Writers.Values.SelectMany(w => w.Sessions));
    }

    [Fact]
    public async Task Forecast_versions_are_stored_only_on_change_and_a_placeholder_filled_in_is_a_new_version()
    {
        var rig = new Rig();
        var a = Body.KeepNewest(Kit.Text(Body.StorageVerify), 4);
        var b = a.Replace("PG&E Working Gas in Storage\t0\t", "PG&E Working Gas in Storage\t38,000\t", StringComparison.Ordinal);
        Assert.NotEqual(a, b);
        rig.Http.Route(Urls.Storage(T, T.AddDays(3)), () => Res.Archive(a), () => Res.Archive(a), () => Res.Archive(b), () => Res.Archive(a));
        var reader = rig.Reader();

        var changes = new List<int>();
        for (var i = 0; i < 4; i++)
            changes.Add((await reader.ReadAsync(ForecastUnit(Storage), rig.Run(Late), Ct)).Applied.Changed);

        Assert.Equal(new[] { 64, 0, 64, 64 }, changes);
        Assert.Equal(3, rig.Versions.Versions[("storage", T)].Count);
        Assert.Equal(9, rig.Writers.Forecast.Sessions[2].Rows.Count(r => (bool)r[6]!));   // Working on D+3 no longer a placeholder
    }

    // ---- actuals ---------------------------------------------------------------------------------------

    [Fact]
    public async Task An_actual_range_is_staged_and_mirrored_with_the_shrink_guard()
    {
        var from = Kit.D("2026-12-13");
        var to = Kit.D("2026-12-15");
        var unit = Rig.Unit(Storage, PgeUnitKind.Recent, from, to);
        var body = Body.For(Storage, from, to);

        var (rig, outcome, error) = await Read(unit, () => Res.Archive(body));

        Assert.Null(error);
        var session = rig.Writers.Actual.Session;
        Assert.Equal(48, session.StagedRows);
        Assert.Equal(new[] { "@Endpoint", "@GasDayFrom", "@GasDayTo" }, session.ApplyRequest!.ScopeParameters.Select(p => p.Name));
        Assert.Equal((from, to), ((DateTime)session.Parameter("@GasDayFrom")!, (DateTime)session.Parameter("@GasDayTo")!));
        Assert.Equal(0.01m, session.ApplyRequest.MaxDeleteFraction);
        Assert.False(session.ApplyRequest.ShrinkExempt);
        Assert.Contains("3 day(s), 48 cell(s), 0 day(s) with placeholders", outcome!.Note);
    }

    [Fact]
    public async Task The_real_2014_backfill_month_is_read_as_published_with_N_A()
    {
        var from = Kit.D("2014-12-01");
        var to = Kit.D("2014-12-31");
        var (rig, _, error) = await Read(Rig.Unit(Storage, PgeUnitKind.Fill, from, to), () => Res.Fixture("verify/stor_2014-12_31d.txt"));
        Assert.Null(error);
        var rows = rig.Writers.Actual.Session.Rows;
        Assert.Equal(31 * 16, rows.Count);
        Assert.Equal(62, rows.Count(r => (string)r[4]! == "N/A" && r[3] is null));
    }

    [Theory]
    [InlineData("missing day", "1 past day(s) not served")]
    [InlineData("empty", "no dates")]
    [InlineData("default 8 days", "parameters ignored or swapped")]
    [InlineData("backward trap", "parameters ignored or swapped")]
    public async Task An_actual_unit_fails_unless_exactly_the_requested_days_come_back(string answer, string says)
    {
        var from = Kit.D("2026-12-08");
        var to = Kit.D("2026-12-15");
        var unit = Rig.Unit(Storage, PgeUnitKind.Hot, from, to);
        Func<HttpResponseMessage> respond = answer switch
        {
            "missing day" => () => Res.Archive(Body.For(Storage, from.AddDays(1), to)),
            "empty" => () => Res.Fixture("raw/stor_start_date_2026-12-21_end_date_2026-12-20.txt"),
            "default 8 days" => () => Res.Archive(Body.For(Storage, from.AddDays(-1), to.AddDays(-1))),
            _ => () => Res.Archive(Body.For(Storage, from.AddDays(-7), from))
        };

        var (rig, _, error) = await Read(unit, respond);

        Assert.IsType<PgeUnitException>(error);
        Assert.Contains(says, error!.Message);
        Assert.Equal(1, rig.Http.Requests.Count);
        Assert.Empty(rig.Writers.Writers.Values.SelectMany(w => w.Sessions));
    }

    // ---- malformed requests: 301 (storage) and a 0-byte 200 (S&D) ------------------------------------------

    [Fact]
    public async Task The_storage_301_to_the_error_page_is_not_followed_and_fails_once()
    {
        var (rig, _, error) = await Read(Rig.Unit(Storage, PgeUnitKind.Recent, T.AddDays(-3), T.AddDays(-1)), Res.Storage301);
        Assert.IsType<PgeUnitException>(error);
        Assert.IsNotType<PgeRunStopException>(error);
        Assert.Contains("HTTP 301 to http://www.pge.com/en/errors/500.html", error!.Message);
        Assert.Contains("MALFORMED date", error.Message);
        Assert.Equal(1, rig.Http.Requests.Count);
    }

    [Fact]
    public async Task A_3xx_on_supply_and_demand_is_an_ordinary_not_followed_redirect()
    {
        var (_, _, error) = await Read(Rig.Unit(Supply, PgeUnitKind.Recent, T.AddDays(-3), T.AddDays(-1)),
            () => Res.Status(302, "moved", location: "https://www.pge.com/login"));
        Assert.Contains("redirects are not followed (Location: https://www.pge.com/login)", error!.Message);
    }

    [Fact]
    public async Task The_0_byte_200_is_the_supply_and_demand_answer_to_a_malformed_date_and_fails_once()
    {
        var (rig, _, error) = await Read(Rig.Unit(Supply, PgeUnitKind.Recent, T.AddDays(-3), T.AddDays(-1)),
            () => Res.Fixture("raw/supp_start_date_abc_end_date_2026-12-14.txt"));
        Assert.IsType<PgeUnitException>(error);
        Assert.Contains("0-byte body", error!.Message);
        Assert.Contains("MALFORMED date", error.Message);
        Assert.Equal(1, rig.Http.Requests.Count);
        Assert.Empty(Kit.Fixture("raw/supp_start_date_12-14-2026_end_date_12-14-2026.txt"));   // both saved S&D malformed answers are 0 bytes
    }

    // ---- refusals, transients, caps ----------------------------------------------------------------------

    [Theory]
    [InlineData(403, false)]
    [InlineData(429, false)]
    [InlineData(401, false)]
    [InlineData(503, true)]
    public async Task A_refusal_stops_the_run_and_is_never_retried(int status, bool retryAfter)
    {
        var (rig, _, error) = await Read(ForecastUnit(Storage), () => Res.Status(status, "Access denied", retryAfter));
        Assert.IsType<PgeRunStopException>(error);
        Assert.Equal(1, rig.Http.Requests.Count);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task A_transient_status_is_retried_then_fails_only_the_unit(int status)
    {
        var (rig, _, error) = await Read(ForecastUnit(Storage), () => Res.Status(status, "busy"));
        Assert.IsType<PgeUnitException>(error);
        Assert.Contains("Transient; the next run retries", error!.Message);
        Assert.Equal(4, rig.Http.Requests.Count);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(404)]
    public async Task Other_statuses_are_deterministic_and_not_retried(int status)
    {
        var (rig, _, error) = await Read(ForecastUnit(Storage), () => Res.Status(status, "error"));
        Assert.Contains("Deterministic; not retried", error!.Message);
        Assert.Equal(1, rig.Http.Requests.Count);
    }

    [Fact]
    public async Task A_body_over_the_256_KB_cap_is_refused_once()
    {
        var (rig, _, error) = await Read(ForecastUnit(Storage), () => Res.Archive(new string('9', 300 * 1024)));
        Assert.Contains("MaxResponseBytes", error!.Message);
        Assert.Equal(1, rig.Http.Requests.Count);
    }

    [Fact]
    public async Task A_body_dropped_mid_read_is_retried_as_a_transport_fault()
    {
        var bytes = Body.Bytes(Body.KeepNewest(Kit.Text(Body.StorageVerify), 4));
        var (rig, _, error) = await Read(ForecastUnit(Storage), () => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new DroppingContent(bytes[..100]) });
        Assert.Contains("could not be read completely", error!.Message);
        Assert.Equal(4, rig.Http.Requests.Count);
    }

    [Fact]
    public async Task A_layout_change_applies_nothing_and_names_itself()
    {
        var body = Body.KeepNewest(Kit.Text(Body.StorageVerify), 4).Replace("Lodi\t", "Lodi Storage\t", StringComparison.Ordinal);
        var (rig, _, error) = await Read(ForecastUnit(Storage), () => Res.Archive(body));
        Assert.Contains("is labelled 'Lodi Storage', expected 'Lodi'", error!.Message);
        Assert.Contains("Nothing was applied", error.Message);
        Assert.Empty(rig.Writers.Writers.Values.SelectMany(w => w.Sessions));
    }

    [Fact]
    public async Task Apply_refusals_discard_the_stage_except_a_shrink_guard_trip()
    {
        var older = new Rig();
        older.Writers.Configure = w => w.Apply = (_, _) => throw SqlErrors.Make(51605, "OLDER READ");
        older.Http.Route(Urls.Storage(T, T.AddDays(3)), () => Res.Archive(Body.KeepNewest(Kit.Text(Body.StorageVerify), 4)));
        var e1 = await Record.ExceptionAsync(() => older.Reader().ReadAsync(ForecastUnit(Storage), older.Run(Late), Ct));
        Assert.Contains("OLDER READ refused (51605)", e1!.Message);
        Assert.True(older.Writers.Forecast.Session.Discarded);

        var guard = new Rig();
        guard.Writers.Configure = w => w.Apply = (_, _) =>
            throw new StagedScopeApplyException(w.Table.Name, StagedScopeFailureKind.ShrinkGuard, 51603, "Del=16", new Exception());
        var from = T.AddDays(-3);
        guard.Http.Route(Urls.Storage(from, T.AddDays(-1)), () => Res.Archive(Body.For(Storage, from, T.AddDays(-1))));
        var e2 = await Record.ExceptionAsync(() => guard.Reader().ReadAsync(Rig.Unit(Storage, PgeUnitKind.Recent, from, T.AddDays(-1)), guard.Run(Late), Ct));
        Assert.Contains("SHRINK GUARD TRIPPED (51603)", e2!.Message);
        Assert.False(guard.Writers.Actual.Session.Discarded);
    }

    [Fact]
    public void A_body_is_decoded_by_its_charset_with_UTF8_as_the_default()
    {
        Assert.Equal("ok", PgeHttp.Decode(Res.Response(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'o', (byte)'k' })));
        Assert.Equal("é", PgeHttp.Decode(Res.Response(new byte[] { 0xC3, 0xA9 }, null)));
        Assert.Equal("é", PgeHttp.Decode(Res.Response(new byte[] { 0xE9 }, "iso-8859-1")));
        Assert.Throws<PgeUnitException>(() => PgeHttp.Decode(Res.Response(new byte[] { 1 }, "no-such-charset")));
    }
}
