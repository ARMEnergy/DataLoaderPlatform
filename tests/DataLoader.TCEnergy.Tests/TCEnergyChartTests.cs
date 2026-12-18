using System.Text;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.TCEnergy.Tests;

/// <summary>
/// Chart CSV (design §4.4, §5.5, §7.3; API §6): 27 unquoted fields, the verbatim header, 2000 + yy, unique
/// contiguous days, the window from <c>Content-Disposition</c>, the 45-day guard, whole-window reads and the
/// horizon guard, on the two captured vintages.
/// </summary>
public class TCEnergyChartTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Today = Kit.D("2026-12-16");
    private static readonly DateTime Start = new(2026, 12, 16, 19, 35, 0);

    private static byte[] Body => Kit.Fixture(Res.ChartFile);
    private static string Text => Encoding.ASCII.GetString(Body);
    private static List<string> Lines => Text.Split("\r\n").ToList();

    private static byte[] Join(IEnumerable<string> lines) => Encoding.ASCII.GetBytes(string.Join("\r\n", lines));

    private static ChartFile Parse(byte[] body, string? disposition = Res.ChartDisposition, DateTime? today = null, int minPastDays = 45) =>
        ChartParser.Parse(body, disposition, today ?? Today, minPastDays);

    private static TCEnergyFormatException Refused(byte[] body, string? disposition = Res.ChartDisposition, DateTime? today = null) =>
        Assert.Throws<TCEnergyFormatException>(() => Parse(body, disposition, today));

    private static object? Cell(object?[] row, string tvpColumn) =>
        row[TCEnergyEndpoints.ChartColumns.Select(c => c.TvpColumn).ToList().IndexOf(tvpColumn)];

    // ---- the captured vintages --------------------------------------------------------------------------

    [Fact]
    public void The_current_file_is_one_27_field_row_per_day_of_its_Content_Disposition_window()
    {
        Assert.Equal(Res.ChartDisposition, Kit.Meta(Res.ChartFile.Replace(".gz", string.Empty))["Content-Disposition"]);

        var file = Parse(Body);

        Assert.Equal((Kit.D("2025-06-17"), Kit.D("2027-10-31")), (file.WindowFrom, file.WindowTo));
        Assert.True(file.WindowFromHeader);
        Assert.Equal((file.WindowTo - file.WindowFrom).Days + 1, file.Rows.Count);
        Assert.Equal(867, file.Rows.Count);
        Assert.All(file.Rows, r => Assert.Equal(27, r.Length));
        Assert.Equal(Enumerable.Range(0, 867).Select(i => file.WindowFrom.AddDays(i)), file.Rows.Select(r => (DateTime)r[0]!));
    }

    [Fact]
    public void Values_are_stored_as_published()
    {
        var first = Parse(Body).Rows[0];

        Assert.Equal(Kit.D("2025-06-17"), first[0]);
        Assert.Equal(350000m, Cell(first, "UsjrActualFlow"));
        Assert.Equal(5000m, Cell(first, "UsjrImpact"));
        Assert.Equal(" NPS 36 Western Alberta Mainline Extension - Pipeline Maintenance", Cell(first, "UsjrOutageDescription"));   // leading space kept
        Assert.Equal(" Didsbury - Compressor Station Maintenance ;  NPS 36 Western Alberta Mainline Extension - Pipeline Maintenance",
            Cell(first, "EgatOutageDescription"));                                                                                      // ";  " join kept
        Assert.Equal(40.5m, Cell(first, "UsjrAssumedHeatValue"));
        Assert.Equal(3322m, Cell(first, "AbBcFtD"));                    // "3322.0": FT-D whole numbers (TJ/d), not ÷28.3
        Assert.Equal(5431m, Cell(first, "EgatFtD"));
        Assert.Null(Cell(first, "OsdaOutageCapability"));                // empty = none = NULL (§13a item 8)
        Assert.Null(Cell(first, "OsdaOutageDescription"));
        Assert.Equal(39.5m, Cell(first, "OsdaAssumedHeatValue"));
    }

    [Fact]
    public void The_earlier_vintage_starts_a_day_earlier_and_both_end_on_the_same_horizon()
    {
        var earlier = Kit.Fixture("chart/chart_20261216T1925Z.csv.gz");
        var disposition = Kit.Meta("chart/chart_20261216T1925Z.csv")["Content-Disposition"];
        Assert.Equal("attachment; filename=\"NGTL Chart Data 2025_06_16-2027_10_31.csv\"", disposition);

        var a = Parse(earlier, disposition);
        var b = Parse(Body);

        Assert.Equal((Kit.D("2025-06-16"), Kit.D("2027-10-31"), 868), (a.WindowFrom, a.WindowTo, a.Rows.Count));
        Assert.Equal(a.WindowFrom.AddDays(1), b.WindowFrom);   // one row aged out (window start follows the UTC date)
        Assert.Equal(a.WindowTo, b.WindowTo);
    }

    [Fact]
    public void Number_drift_between_vintages_is_the_same_value()
    {
        var lines = Lines;
        lines[1] = lines[1].Replace("350000.0,379000.0", "350000,379000");
        var drifted = Parse(Join(lines)).Rows[0];
        var original = Parse(Body).Rows[0];

        Assert.Equal(original.Skip(1).Where(v => v is decimal), drifted.Skip(1).Where(v => v is decimal));
        Assert.Equal(350000m, Cell(drifted, "UsjrActualFlow"));
        Assert.Equal(TCEnergyNumbers.Parse("387000", 19, 3, "c"), TCEnergyNumbers.Parse("387000.0", 19, 3, "c"));
    }

    // ---- the strict layout ---------------------------------------------------------------------------

    [Fact]
    public void A_comma_inside_a_description_fails_the_unit_instead_of_shifting_columns()
    {
        var lines = Lines;
        lines[3] = ReplaceFirst(lines[3], "Pipeline Maintenance", "Pipeline, Maintenance");
        var ex = Refused(Join(lines));
        Assert.Contains("chart line 4 has 28 field(s), expected 27", ex.Message);
    }

    [Theory]
    [InlineData("renamed")]
    [InlineData("quoted")]
    [InlineData("extra column")]
    [InlineData("reordered")]
    public void The_header_must_be_the_27_names_verbatim(string problem)
    {
        var lines = Lines;
        lines[0] = problem switch
        {
            "renamed" => lines[0].Replace("Gas Day,", "GasDay,"),
            "quoted" => string.Join(",", lines[0].Split(',').Select(h => $"\"{h}\"")),
            "extra column" => lines[0] + ",Notes",
            _ => lines[0].Replace("USJR Actual Flow (10^3m^3/d),USJR Base Capability (10^3m^3/d)", "USJR Base Capability (10^3m^3/d),USJR Actual Flow (10^3m^3/d)")
        };
        Assert.Contains("header", Refused(Join(lines)).Message);
    }

    [Theory]
    [InlineData("01-Jan-99", "2099-01-01")]
    [InlineData("31-Oct-27", "2027-10-31")]
    [InlineData("17-jun-25", "2025-06-17")]
    [InlineData("29-Feb-28", "2028-02-29")]
    [InlineData("01-Jan-00", "2000-01-01")]
    public void The_gas_day_year_is_2000_plus_yy_explicitly(string text, string expected)
    {
        Assert.Equal(Kit.D(expected), ChartParser.ParseGasDay(text, 2));
    }

    [Theory]
    [InlineData("1-Jan-26")]
    [InlineData("31-Feb-26")]
    [InlineData("29-Feb-26")]
    [InlineData("17-Jun-2025")]
    [InlineData("17-Juin-25")]
    [InlineData("2025-06-17")]
    [InlineData("")]
    public void A_gas_day_that_is_not_dd_MMM_yy_fails_naming_the_line(string text)
    {
        Assert.Contains("chart line 9", Assert.Throws<TCEnergyFormatException>(() => ChartParser.ParseGasDay(text, 9)).Message);
    }

    [Fact]
    public void Days_must_be_unique_and_contiguous()
    {
        var duplicated = Lines;
        duplicated.Insert(3, duplicated[2]);
        Assert.Contains("appears twice", Refused(Join(duplicated), disposition: null).Message);

        var gap = Lines;
        gap.RemoveAt(400);
        Assert.Contains("not contiguous", Refused(Join(gap), disposition: null).Message);
    }

    [Fact]
    public void A_body_that_disagrees_with_Content_Disposition_is_truncated_or_drifted()
    {
        Assert.Contains("Content-Disposition says", Refused(Body, "attachment; filename=\"NGTL Chart Data 2025_06_16-2027_10_31.csv\"").Message);

        var truncated = Lines.Take(Lines.Count - 30).ToList();   // the tail (the forward horizon) cut off
        Assert.Contains("truncated or drifted", Refused(Join(truncated)).Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("attachment")]
    [InlineData("attachment; filename=\"NGTL Chart Data.csv\"")]
    [InlineData("attachment; filename=\"NGTL Chart Data 2027_10_31-2025_06_17.csv\"")]   // inverted: unparsable
    public void Without_a_usable_Content_Disposition_the_window_is_the_bodys_own(string? disposition)
    {
        var file = Parse(Body, disposition);
        Assert.False(file.WindowFromHeader);
        Assert.Equal((Kit.D("2025-06-17"), Kit.D("2027-10-31")), (file.WindowFrom, file.WindowTo));
    }

    [Theory]
    [InlineData("2025-08-01", true)]    // window start = today − 45
    [InlineData("2025-07-31", false)]   // a file that starts later than today − 45 would shrink the hot zone
    public void The_window_must_reach_at_least_ChartMinPastDays_into_the_past(string today, bool accepted)
    {
        if (accepted)
            Assert.Equal(Kit.D("2025-06-17"), Parse(Body, today: Kit.D(today)).WindowFrom);
        else
            Assert.Contains("ChartMinPastDays", Refused(Body, today: Kit.D(today)).Message);
    }

    [Fact]
    public void Numbers_and_descriptions_are_checked_against_their_columns()
    {
        var text = Lines;
        text[5] = ReplaceField(text[5], 1, "n/a");
        Assert.Contains("'USJR Actual Flow (10^3m^3/d)'", Refused(Join(text)).Message);

        var huge = Lines;
        huge[5] = ReplaceField(huge[5], 6, "1000000");   // heat value: DECIMAL(9,3)
        Assert.Contains("DECIMAL(9,3)", Refused(Join(huge)).Message);

        var flow = Lines;
        flow[5] = ReplaceField(flow[5], 2, "10000000000000000");   // DECIMAL(19,3): 16 integer digits
        Assert.Contains("DECIMAL(19,3)", Refused(Join(flow)).Message);

        var longText = Lines;
        longText[5] = ReplaceField(longText[5], 5, new string('d', 501));
        Assert.Contains("NVARCHAR(500)", Refused(Join(longText)).Message);

        var fits = Lines;
        fits[5] = ReplaceField(fits[5], 5, new string('d', 500));
        Assert.Equal(500, ((string)Cell(Parse(Join(fits)).Rows[4], "UsjrOutageDescription")!).Length);
    }

    private static string ReplaceFirst(string line, string what, string with)
    {
        var i = line.IndexOf(what, StringComparison.Ordinal);
        return line[..i] + with + line[(i + what.Length)..];
    }

    private static string ReplaceField(string line, int index, string value)
    {
        var fields = line.Split(',');
        fields[index] = value;
        return string.Join(",", fields);
    }

    [Fact]
    public void Line_endings_a_BOM_and_a_trailing_newline_are_tolerated_but_an_empty_body_is_not()
    {
        var lf = Encoding.ASCII.GetBytes(Text.Replace("\r\n", "\n"));
        Assert.Equal(867, Parse(lf).Rows.Count);
        Assert.Equal(867, Parse(new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Body).ToArray()).Rows.Count);
        Assert.Equal(867, Parse(Encoding.ASCII.GetBytes(Text.TrimEnd('\r', '\n') + "\r\n")).Rows.Count);

        Assert.Contains("empty", Refused(Array.Empty<byte>(), disposition: null).Message);
        Assert.Contains("no rows", Refused(Encoding.ASCII.GetBytes(Lines[0] + "\r\n"), disposition: null).Message);
    }

    // ---- the reader: whole window, guards ------------------------------------------------------------

    [Fact]
    public async Task Chart_unit_reads_the_whole_window_once_stages_it_once_and_never_scopes_before_its_first_day()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Chart, () => Res.Chart());

        var outcome = await rig.Chart().ReadAsync(Rig.Unit(TCEnergyEndpoints.Chart, TCEnergyUnitKind.Chart), rig.Run(Start), Ct);

        Assert.Equal(new[] { Urls.Chart }, rig.Http.Requests);
        var s = rig.Writers.Chart.Session;
        Assert.Equal(new[] { 867 }, s.BatchSizes);
        Assert.Equal(1, s.ApplyCalls);
        Assert.Equal(Kit.D("2025-06-17"), s.Parameter("@WindowFrom"));
        Assert.Equal(Kit.D("2027-10-31"), s.Parameter("@WindowTo"));
        Assert.Equal(Kit.RunId, s.Parameter("@RunId"));
        Assert.All(s.Rows, r => Assert.InRange((DateTime)r[0]!, Kit.D("2025-06-17"), Kit.D("2027-10-31")));
        Assert.Equal(0m, s.ApplyRequest!.MaxDeleteFraction);   // the horizon guard: any shrink trips 51603
        Assert.False(s.ApplyRequest.ShrinkExempt);
        Assert.Equal(867, outcome.RowsStaged);
    }

    [Fact]
    public async Task ChartAllowHorizonShrink_lets_the_apply_tombstone_past_the_horizon()
    {
        var rig = new Rig(s => s.ChartAllowHorizonShrink = true);
        rig.Http.Route(Urls.Chart, () => Res.Chart());

        await rig.Chart().ReadAsync(Rig.Unit(TCEnergyEndpoints.Chart, TCEnergyUnitKind.Chart), rig.Run(Start), Ct);

        Assert.Equal(1m, rig.Writers.Chart.Session.ApplyRequest!.MaxDeleteFraction);
    }

    [Fact]
    public async Task A_horizon_guard_trip_keeps_the_stage_and_names_the_lever()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Chart, () => Res.Chart());
        var reader = rig.Chart();
        rig.Writers.Chart.Apply = (_, _) => throw new StagedScopeApplyException("arm.ChartDay", StagedScopeFailureKind.ShrinkGuard, 51603,
            "3 live day(s) after WindowTo", SqlErrors.Make(51603, "3 live day(s) after WindowTo"));

        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() => reader.ReadAsync(Rig.Unit(TCEnergyEndpoints.Chart, TCEnergyUnitKind.Chart), rig.Run(Start), Ct));

        Assert.Contains("GUARD TRIPPED (51603)", ex.Message);
        Assert.Contains("ChartAllowHorizonShrink", ex.Message);
        Assert.False(rig.Writers.Chart.Session.Discarded);
    }

    [Fact]
    public async Task An_empty_200_is_re_requested_RetryCount_times_with_backoff_then_fails()
    {
        var rig = new Rig(s => s.RetryDelayMs = 5000);
        rig.Http.Route(Urls.Chart, () => Res.Chart(Array.Empty<byte>()));

        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() =>
            rig.Chart().ReadAsync(Rig.Unit(TCEnergyEndpoints.Chart, TCEnergyUnitKind.Chart), rig.Run(Start), Ct));

        Assert.Equal(4, rig.Http.Count(Urls.Chart));
        Assert.Equal(new[] { 5.0, 10.0, 20.0 }, rig.Delays.Waits.Select(w => w.TotalSeconds));
        Assert.Contains("EMPTY body 4 time(s)", ex.Message);
        Assert.Empty(rig.Writers.Chart.Sessions);
    }

    [Fact]
    public async Task An_empty_200_that_recovers_loads_the_window()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Chart, () => Res.Chart(Array.Empty<byte>()), () => Res.Chart());

        var outcome = await rig.Chart().ReadAsync(Rig.Unit(TCEnergyEndpoints.Chart, TCEnergyUnitKind.Chart), rig.Run(Start), Ct);

        Assert.Equal(2, rig.Http.Count(Urls.Chart));
        Assert.Equal(867, outcome.RowsStaged);
    }

    [Fact]
    public async Task A_malformed_file_fails_once_with_nothing_applied()
    {
        var lines = Lines;
        lines[3] = ReplaceFirst(lines[3], "Pipeline Maintenance", "Pipeline, Maintenance");
        var rig = new Rig();
        rig.Http.Route(Urls.Chart, () => Res.Chart(Join(lines)));

        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() =>
            rig.Chart().ReadAsync(Rig.Unit(TCEnergyEndpoints.Chart, TCEnergyUnitKind.Chart), rig.Run(Start), Ct));

        Assert.Contains("Nothing was applied; not retried in this run", ex.Message);
        Assert.Single(rig.Http.Requests);
        Assert.Empty(rig.Writers.Chart.Sessions);
    }

    [Fact]
    public async Task A_missing_Content_Disposition_warns_once_and_still_loads()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Chart, () => Res.Chart(disposition: null));
        var run = rig.Run(Start);
        var reader = rig.Chart();

        await reader.ReadAsync(Rig.Unit(TCEnergyEndpoints.Chart, TCEnergyUnitKind.Chart), run, Ct);
        await reader.ReadAsync(Rig.Unit(TCEnergyEndpoints.Chart, TCEnergyUnitKind.Chart), run, Ct);

        Assert.Single(rig.Log.At(LogLevel.Warning), w => w.Contains("Content-Disposition absent"));
        Assert.Equal(2, rig.Writers.Chart.Sessions.Count);
    }

    [Theory]
    [InlineData(404, 1, typeof(TCEnergyEndpointStopException))]
    [InlineData(429, 1, typeof(TCEnergyRunStopException))]
    [InlineData(503, 4, typeof(TCEnergyUnitException))]
    [InlineData(500, 1, typeof(TCEnergyUnitException))]
    public async Task Chart_statuses_follow_the_GDSR_matrix(int status, int requests, Type exception)
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Chart, () => Res.Text(status, "no"));

        var ex = await Assert.ThrowsAnyAsync<TCEnergyUnitException>(() =>
            rig.Chart().ReadAsync(Rig.Unit(TCEnergyEndpoints.Chart, TCEnergyUnitKind.Chart), rig.Run(Start), Ct));

        Assert.Equal(exception, ex.GetType());
        Assert.Equal(requests, rig.Http.Requests.Count);
    }
}
