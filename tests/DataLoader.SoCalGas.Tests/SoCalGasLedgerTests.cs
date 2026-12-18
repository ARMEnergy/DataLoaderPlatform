using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.SoCalGas.Tests;

/// <summary>
/// The maintenance ledger (design §4.2, §7.3, §13a item 12): the saved bodies (2010, 2014, 2015, 2020, 2024, 2026, 2027,
/// the 90-day default and the reversed range), the Available-0 clamp counts, the range guard that keeps the 223 MB
/// all-zero page and the silent empty page from ever being requested, the year walk, the invariants and the strict
/// <c>maintData</c> grammar.
/// </summary>
public class SoCalGasLedgerTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Day = Kit.D("2026-12-16");

    public static TheoryData<string> BodyFiles
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var (file, _, _) in Kit.LedgerBodies()) data.Add(file);
            return data;
        }
    }

    private static LedgerRead Parse(string html, DateTime from, DateTime to) => LedgerParser.Parse(html, LedgerScope.Create(from, to));

    private static LedgerRead ParseFile(DateTime from, DateTime to) => Parse(Kit.LedgerHtml(Kit.LedgerFile(from, to)), from, to);

    private static LedgerRead Synthetic(LedgerBuilder b) => Parse(b.Build(), b.From, b.To);

    // ---- the saved bodies ----------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(BodyFiles))]
    public void Every_saved_body_parses_to_one_capacity_cell_per_day_and_non_header_point(string file)
    {
        var (_, from, to) = Kit.LedgerBodies().Single(b => b.File == file);
        var read = Parse(Kit.LedgerHtml(file), from, to);
        var days = (to - from).Days + 1;

        Assert.Equal(days * 25, read.Capacity.Count);
        Assert.DoesNotContain(read.Capacity, c => c.PointNo is 1 or 25);
        Assert.All(read.Capacity, c => Assert.InRange(c.FlowDate, from, to));
        Assert.All(read.Events, e => Assert.InRange(e.FlowDate, from, to));
        Assert.Equal(read.Events.Count, read.Events.Select(e => (e.FlowDate, e.PointNo, e.EventId)).Distinct().Count());
        Assert.Equal(read.RowCount, read.TvpRows.Count());
        Assert.All(read.Capacity, c => Assert.Equal(Math.Max(0m, c.FirmCapacity - (c.CapacityReduction ?? 0m)), c.AvailableFirmCapacity));
        Assert.All(read.Capacity, c => Assert.Equal(read.Events.Where(e => e.FlowDate == c.FlowDate && e.PointNo == c.PointNo).Sum(e => e.Reduction), c.CapacityReduction ?? 0m));
        // No drift and no header value on any saved page. The only warnings are clamps on a point other than 26/27.
        var clampedElsewhere = read.Capacity.Where(c => c.IsClamped && c.PointNo is not (26 or 27)).Select(c => c.PointNo).Distinct().ToList();
        Assert.Equal(clampedElsewhere.Select(p => $"maint:clamp:{p}").OrderBy(k => k), read.Warnings.Select(w => w.Key).Distinct().OrderBy(k => k));
        Assert.Equal("12/14/2026 12:21 PM PCT", read.LastPublished.Text);
        Assert.True(new DateTimeOffset(2026, 12, 14, 14, 21, 0, TimeSpan.FromHours(-6)).EqualsExact(read.LastPublished.Central!.Value));
    }

    [Theory]
    [InlineData("2014-12-01", "2014-12-31", 31)]
    [InlineData("2015-12-01", "2015-12-31", 61)]
    [InlineData("2020-12-01", "2020-12-31", 62)]
    [InlineData("2026-12-01", "2026-12-10", 0)]
    [InlineData("2026-12-16", "2027-03-15", 0)]
    [InlineData("2027-03-01", "2027-06-30", 0)]
    public void The_Available_0_clamp_counts_of_13a_item_12_are_reproduced_and_stored_as_valid_data(string from, string to, int clamped)
    {
        var read = ParseFile(Kit.D(from), Kit.D(to));
        var cells = read.Capacity.Where(c => c.IsClamped).ToList();

        Assert.Equal(clamped, cells.Count);
        Assert.All(cells, c =>
        {
            Assert.Contains(c.PointNo, new byte[] { 26, 27 });                  // Storage - INJ / Storage - WTH only
            Assert.Equal(0m, c.FirmCapacity);
            Assert.Equal(0m, c.AvailableFirmCapacity);
            Assert.True(c.CapacityReduction > c.FirmCapacity);

            // The TVP row carries what arm.LedgerCapacity.IsClamped (a computed column) is derived from.
            var row = c.ToTvpRow();
            Assert.True((decimal)row[6]! > (decimal)row[4]!);
        });
        Assert.DoesNotContain(read.Warnings, w => w.Key.StartsWith("maint:clamp", StringComparison.Ordinal));
        Assert.All(read.Capacity.Where(c => !c.IsClamped), c => Assert.False(c.CapacityReduction > c.FirmCapacity));
    }

    [Fact]
    public void The_saved_March_2024_body_clamps_point_13_with_a_non_zero_firm_capacity_stored_with_a_warning()
    {
        // NOT in §13a item 12 ("only 26/27, all with firm 0"): Topock Sub Zone, firm 553,000, events 4582 + 6872 =
        // 553,338, Available shown as 0, on 2024-03-25..27. The loader stores it (IsClamped) and warns, as §4.2 asks.
        var read = ParseFile(Kit.D("2024-03-25"), Kit.D("2024-03-27"));
        var cells = read.Capacity.Where(c => c.IsClamped).ToList();

        Assert.Equal(3, cells.Count);
        Assert.All(cells, c =>
        {
            Assert.Equal(13, c.PointNo);
            Assert.Equal((553_000m, 0m, 553_338m), (c.FirmCapacity, c.AvailableFirmCapacity, c.CapacityReduction!.Value));
        });
        var warning = Assert.Single(read.Warnings.Select(w => w.Key).Distinct());
        Assert.Equal("maint:clamp:13", warning);
    }

    [Fact]
    public void The_computed_IsClamped_column_in_001_is_the_rule_the_parser_applies()
    {
        var ddl = SqlScript.StripComments(SqlScript.Database);
        Assert.Matches(@"IsClamped\s+AS\s+CONVERT\(\s*BIT\s*,\s*CASE\s+WHEN\s+CapacityReduction\s*>\s*FirmCapacity\s+THEN\s+1\s+ELSE\s+0\s+END\s*\)\s+PERSISTED", ddl);
    }

    [Fact]
    public void The_one_day_probe_body_carries_firm_capacity_events_and_descriptions_as_published()
    {
        var read = ParseFile(Day, Day);

        var cp85 = read.Capacity.Single(c => c.PointNo == 2);
        Assert.Equal((65_376m, 43_584m, 21_792m), (cp85.FirmCapacity, cp85.AvailableFirmCapacity, cp85.CapacityReduction!.Value));
        var ev = read.Events.Single(e => e.PointNo == 2);
        Assert.Equal(("7885", 21_792m, "L8109 Maintenance"), (ev.EventId, ev.Reduction, ev.Description));

        var inj = read.Capacity.Single(c => c.PointNo == 26);
        Assert.Equal((1_032_200m, 495_456m, 536_744m), (inj.FirmCapacity, inj.AvailableFirmCapacity, inj.CapacityReduction!.Value));
        var events = read.Events.Where(e => e.PointNo == 26).ToList();
        Assert.Equal(new[] { "8873", "8874", "8932", "8933", "8982", "9081", "9119", "9136", "9139" }, events.Select(e => e.EventId));
        Assert.Equal("Mechanical limitations at Olive St. Compressor Station.\n Originally posted Feb 23, 2017", events[1].Description);
        Assert.EndsWith("injection. ", events[0].Description, StringComparison.Ordinal);                // trailing space kept
        Assert.StartsWith("\t\nStorage Integrity Management Program", events[4].Description, StringComparison.Ordinal);   // tab + \n escape

        var noEvents = read.Capacity.Single(c => c.PointNo == 3);
        Assert.Null(noEvents.CapacityReduction);
        Assert.Equal(noEvents.FirmCapacity, noEvents.AvailableFirmCapacity);
    }

    [Fact]
    public void The_2010_days_have_firm_capacity_and_no_reductions()
    {
        var read = ParseFile(Kit.D("2010-01-01"), Kit.D("2010-01-03"));
        Assert.Empty(read.Events);
        Assert.All(read.Capacity, c => Assert.Null(c.CapacityReduction));
        Assert.Contains(read.Capacity, c => c.FirmCapacity > 0);
    }

    [Fact]
    public void TVP_rows_put_capacity_and_events_in_one_table_with_a_Kind_discriminator()
    {
        var read = ParseFile(Day, Day);
        var rows = read.TvpRows.ToList();

        Assert.All(rows, r => Assert.Equal(9, r.Length));
        var c = rows.First(r => (string)r[0]! == "C" && (byte)r[2]! == 2);
        Assert.Equal(new object?[] { "C", Day, (byte)2, string.Empty, 65_376m, 43_584m, 21_792m, null, null }, c);
        var e = rows.Single(r => (string)r[0]! == "E" && (byte)r[2]! == 2);
        Assert.Equal(new object?[] { "E", Day, (byte)2, "7885", null, null, null, 21_792m, "L8109 Maintenance" }, e);
        Assert.Equal(read.Capacity.Count, rows.Count(r => (string)r[0]! == "C"));
        Assert.Equal(read.Events.Count, rows.Count(r => (string)r[0]! == "E"));
    }

    // ---- the range guard: the 223 MB and empty-page traps are never requested ---------------------------------

    [Theory]
    [InlineData(null, "2026-12-16", "needs both dates")]
    [InlineData("2026-12-16", null, "needs both dates")]
    [InlineData("2026-12-22", "2026-12-20", "is reversed")]
    [InlineData("2026-01-01", "2026-05-03", "spans 123 days, more than 122")]
    [InlineData("1999-12-31", "2000-01-01", "is before 2000")]
    public void A_range_that_would_draw_a_trap_page_is_refused_in_code(string? from, string? to, string says)
    {
        var ex = Assert.Throws<SoCalGasUnitException>(() => LedgerScope.Create(from is null ? null : Kit.D(from), to is null ? null : Kit.D(to)));
        Assert.Contains(says, ex.Message);
        Assert.Contains("refused without a request", ex.Message);
    }

    [Fact]
    public void One_day_and_122_days_are_the_accepted_extremes_and_times_of_day_are_dropped()
    {
        Assert.Equal(1, LedgerScope.Create(Day, Day).Days);
        Assert.Equal(122, LedgerScope.Create(Kit.D("2027-03-01"), Kit.D("2027-06-30")).Days);
        var scope = LedgerScope.Create(Day.AddHours(13), Day.AddDays(2).AddHours(1));
        Assert.Equal((Day, Day.AddDays(2)), (scope.From, scope.To));
        Assert.Equal(new[] { Day, Day.AddDays(1), Day.AddDays(2) }, scope.Dates);
    }

    [Fact]
    public async Task A_reversed_scope_fails_the_unit_without_any_request()
    {
        var rig = new Rig();
        rig.ServeHealthy();
        var unit = Rig.LedgerUnit(SoCalGasUnitKind.MaintPastHot, Kit.D("2026-12-22"), Kit.D("2026-12-20"), 'H');

        var error = await Record.ExceptionAsync(() => rig.LedgerReader().ReadAsync(unit, rig.Run(new DateTime(2026, 12, 16, 13, 7, 0)), Ct));

        Assert.IsType<SoCalGasUnitException>(error);
        Assert.Contains("is reversed", error!.Message);
        Assert.Empty(rig.Http.Sent);
    }

    [Fact]
    public void The_saved_reversed_range_page_has_no_date_columns_and_fails()
    {
        var html = Kit.LedgerHtml("maint/reversed_2026-12-22_2026-12-20.html.gz");
        var ex = Assert.Throws<SoCalGasFormatException>(() => Parse(html, Kit.D("2026-12-20"), Kit.D("2026-12-22")));
        Assert.Contains("no date columns", ex.Message);
    }

    [Fact]
    public async Task The_223_MB_all_zero_shape_is_aborted_at_the_8_MB_cap_once_and_never_retried()
    {
        var rig = new Rig();
        var content = new EndlessZeroContent();
        rig.Http.Route(Urls.Ledger(Day, Day.AddDays(89)), () => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        var unit = Rig.LedgerUnit(SoCalGasUnitKind.MaintWindow, Day, Day.AddDays(89));

        var error = await Record.ExceptionAsync(() => rig.LedgerReader().ReadAsync(unit, rig.Run(new DateTime(2026, 12, 16, 8, 7, 0)), Ct));

        Assert.IsType<SoCalGasUnitException>(error);
        Assert.Contains("8,388,608-byte cap (MaxResponseBytes)", error!.Message);
        Assert.Contains("223 MB all-zero ledger shape", error.Message);
        Assert.Equal(1, rig.Http.Count(Urls.Ledger(Day, Day.AddDays(89))));
        Assert.InRange(content.BytesServed, 8L * 1024 * 1024, 9L * 1024 * 1024);   // read to the cap, not to 223 MB
        Assert.Empty(rig.Writers.Writers.Values.SelectMany(w => w.Sessions));
    }

    [Fact]
    public void A_page_where_every_capacity_is_0_is_the_garbage_shape_and_fails()
    {
        var b = new LedgerBuilder(Day, Day.AddDays(2));
        foreach (var p in SoCalGasDescriptors.Points)
            foreach (var d in b.Days)
                b[p.PointNo, d].Firm = 0;

        var ex = Assert.Throws<SoCalGasFormatException>(() => Synthetic(b));
        Assert.Contains("garbage shape", ex.Message);
    }

    [Fact]
    public void Columns_other_than_the_requested_range_fail_as_an_ignored_range()
    {
        var html = Kit.LedgerHtml(Kit.LedgerFile(Kit.D("2026-12-01"), Kit.D("2026-12-10")));
        var ex = Assert.Throws<SoCalGasFormatException>(() => Parse(html, Kit.D("2026-12-02"), Kit.D("2026-12-11")));
        Assert.Contains("the range was ignored, or drift", ex.Message);
    }

    [Fact]
    public void The_URL_carries_both_dates_in_MM_dd_yyyy_inclusive()
    {
        var api = new SoCalGasApiClient(new HttpClient(), Kit.Settings(), new ListLogger());
        Assert.Equal(Urls.Base + "Public/ViewExternalSystemMaintenance.getMaintenanceImpactLedger?fromDate=02/29/2028&toDate=03/01/2028",
            api.LedgerUri(new DateTime(2028, 2, 29), new DateTime(2028, 3, 1)));
        Assert.Equal(Urls.Ops(new DateTime(2026, 1, 2)), api.DailyOpsUri(new DateTime(2026, 1, 2)));

        var bare = new SoCalGasApiClient(new HttpClient(), Kit.Settings(s => s.BaseUrl = " https://www.socalgas-envoy.com "), new ListLogger());
        Assert.Equal(Urls.Base, bare.BaseUrl);
    }

    // ---- the year walk: no year is ever appended to "Mon dd" --------------------------------------------------

    [Theory]
    [InlineData("2027-12-30", "2028-01-02")]
    [InlineData("2028-02-27", "2028-03-01")]   // Feb 29 exists in 2028
    [InlineData("2024-02-28", "2024-03-02")]
    [InlineData("2026-12-31", "2027-01-01")]
    public void The_year_comes_from_walking_the_columns_from_fromDate(string from, string to)
    {
        var b = new LedgerBuilder(Kit.D(from), Kit.D(to)).Event(26, Kit.D(to), "9001", 500);
        var read = Synthetic(b);

        Assert.Equal(b.Days, read.Capacity.Select(c => c.FlowDate).Distinct());
        Assert.Equal(Kit.D(to), read.Events.Single().FlowDate);
    }

    [Fact]
    public void A_Feb_29_column_requested_in_a_common_year_is_refused()
    {
        // Labels for 2028-02-28..03-01 (Feb 28, Feb 29, Mar 01) read as 2027-02-28..03-02 (Feb 28, Mar 01, Mar 02).
        var html = new LedgerBuilder(Kit.D("2028-02-28"), Kit.D("2028-03-01")).Build();
        var ex = Assert.Throws<SoCalGasFormatException>(() => Parse(html, Kit.D("2027-02-28"), Kit.D("2027-03-02")));
        Assert.Contains("the range was ignored, or drift", ex.Message);
        Assert.Equal("Feb 29", LedgerParser.DayLabel(new DateTime(2028, 2, 29)));
        Assert.Equal("Jan 01", LedgerParser.DayLabel(new DateTime(2028, 1, 1)));
    }

    [Fact]
    public void A_cell_dated_against_its_column_fails()
    {
        var b = new LedgerBuilder(Day, Day.AddDays(1));
        var html = b.Build().Replace("showReductionDetailsPanel(this,'7','Dec 17'", "showReductionDetailsPanel(this,'7','Dec 18'", StringComparison.Ordinal);
        var ex = Assert.Throws<SoCalGasFormatException>(() => Parse(html, b.From, b.To));
        Assert.Contains("point 7 cell 2 is dated 'Dec 18', expected 'Dec 17'", ex.Message);
    }

    // ---- invariants (API §2.6 as corrected by §13a item 12) ----------------------------------------------------

    [Fact]
    public void A_clamp_on_26_or_27_is_stored_silently_and_elsewhere_stored_with_a_warning()
    {
        var b = new LedgerBuilder(Day, Day);
        b[26, Day].Firm = 0;
        b.Event(26, Day, "8001", 5_000);
        b[2, Day].Firm = 1_000;
        b.Event(2, Day, "8002", 4_000).Event(2, Day, "8003", 1_500);

        var read = Synthetic(b);

        var inj = read.Capacity.Single(c => c.PointNo == 26);
        Assert.True(inj.IsClamped);
        Assert.Equal((0m, 0m, 5_000m), (inj.FirmCapacity, inj.AvailableFirmCapacity, inj.CapacityReduction!.Value));
        var cp = read.Capacity.Single(c => c.PointNo == 2);
        Assert.True(cp.IsClamped);
        Assert.Equal(5_500m, cp.CapacityReduction);
        Assert.Equal(0m, cp.AvailableFirmCapacity);

        Assert.Single(read.Warnings, w => w.Key.StartsWith("maint:clamp", StringComparison.Ordinal));
        Assert.Contains(read.Warnings, w => w.Key == "maint:clamp:2" && w.Message.Contains("IsClamped = 1"));
    }

    [Theory]
    [InlineData("available", "Available 1000 <> max(0, firm 10000 - reductions 500) = 9500")]
    [InlineData("displayed", "displayed reduction")]
    [InlineData("comment", "the reduction comment")]
    [InlineData("event id", "is not a non-empty number")]
    [InlineData("empty event id", "is not a non-empty number")]
    [InlineData("repeated event", "event 8002 appears twice")]
    [InlineData("event on two points", "event 8002 appears on points 2 and 3")]
    [InlineData("no sentinel", "do not end with the 0/''/'' sentinel")]
    [InlineData("long description", "more than NVARCHAR(2000)")]
    [InlineData("negative reduction", "is negative")]
    [InlineData("missing available", "shows no available capacity")]
    public void A_broken_invariant_or_shape_fails_the_read(string broken, string says)
    {
        var b = new LedgerBuilder(Day, Day);
        b[2, Day].Firm = 10_000;
        switch (broken)
        {
            case "available":
                b.Event(2, Day, "8002", 500);
                b[2, Day].AvailableText = "1,000";   // a synthetic Available <> max(0, firm - sum) cell
                break;
            case "displayed":
                b.Event(2, Day, "8002", 500);
                b[2, Day].ReductionText = "(400)";
                break;
            case "comment":
                b.Event(2, Day, "8002", 500);
                b[2, Day].CommentText = "400";
                break;
            case "event id": b.Event(2, Day, "EV1", 500); break;
            case "empty event id": b.Event(2, Day, "", 500); break;
            case "repeated event": b.Event(2, Day, "8002", 500).Event(2, Day, "8002", 100); break;
            case "event on two points": b.Event(2, Day, "8002", 500).Event(3, Day, "8002", 100); break;
            case "no sentinel":
                b.Event(2, Day, "8002", 500);
                b[2, Day].OmitSentinel = true;
                break;
            case "long description": b.Event(2, Day, "8002", 500, new string('x', 2001)); break;
            case "negative reduction": b.Event(2, Day, "8002", -5); break;
            default: b[2, Day].AvailableText = " "; break;
        }

        var ex = Assert.Throws<SoCalGasFormatException>(() => Synthetic(b));
        Assert.Contains(says, ex.Message);
    }

    [Fact]
    public void A_cell_without_events_may_omit_the_empty_placeholder_entry()
    {
        var b = new LedgerBuilder(Day, Day);
        b[5, Day].OmitEmptyPlaceholder = true;
        var read = Synthetic(b);
        Assert.Null(read.Capacity.Single(c => c.PointNo == 5).CapacityReduction);
    }

    [Fact]
    public void A_value_on_a_header_point_is_a_warning_and_is_never_stored()
    {
        var b = new LedgerBuilder(Day, Day);
        b[1, Day].AvailableText = "12,345";
        var read = Synthetic(b);
        Assert.Contains(read.Warnings, w => w.Key == "maint:header-value:1");
        Assert.DoesNotContain(read.Capacity, c => c.PointNo == 1);
    }

    [Theory]
    [InlineData("missing block", "maintData has no block for point 27")]
    [InlineData("unknown block", "maintData holds unknown point(s) 28")]
    [InlineData("repeated block", "maintData holds point 3 twice")]
    [InlineData("missing row", "point row(s), not 27")]
    [InlineData("header flag", "header flag 'Y' differs from the seed")]
    [InlineData("no table", "the ledger table (table.ledger_table) is missing")]
    public void A_layout_change_or_truncation_fails_the_read(string change, string says)
    {
        var b = new LedgerBuilder(Day, Day);
        var html = b.Build();
        html = change switch
        {
            "missing block" => html[..html.IndexOf("maintData.capacity['27']", StringComparison.Ordinal)] + "</script></body></html>",
            "unknown block" => html.Replace("</script>", "maintData.capacity['28']={head:'x',subhead:'x',};\n</script>", StringComparison.Ordinal),
            "repeated block" => html.Replace("</script>", "maintData.capacity['3']={head:'x',subhead:'x',};\n</script>", StringComparison.Ordinal),
            "missing row" => html.Replace("id=\"maintStyle27\"", "id=\"otherStyle27\"", StringComparison.Ordinal),
            "header flag" => html.Replace("showReductionDetailsPanel(this,'4','Dec 16', 'N')", "showReductionDetailsPanel(this,'4','Dec 16', 'Y')", StringComparison.Ordinal),
            _ => html.Replace("class=\"ledger_table", "class=\"other_table", StringComparison.Ordinal)
        };

        var ex = Assert.Throws<SoCalGasFormatException>(() => Parse(html, Day, Day));
        Assert.Contains(says, ex.Message);
    }

    [Fact]
    public void Last_Published_Date_never_fails_a_read()
    {
        var unparsable = Synthetic(new LedgerBuilder(Day, Day, "sometime"));
        Assert.Null(unparsable.LastPublished.Central);
        Assert.Equal("sometime", unparsable.LastPublished.Text);
        Assert.Contains(unparsable.Warnings, w => w.Message.Contains("is not 'MM/dd/yyyy hh:mm AM PCT'"));

        var missing = LedgerParser.ReadLastPublished("<html>no stamp</html>");
        Assert.Null(missing.Text);
        Assert.Contains("not found", missing.Warning);

        var stamp = LedgerParser.ReadLastPublished("<div class=\"caption\">Last Published Date: 07/01/2026 09:05 AM PCT</div>");
        Assert.True(new DateTimeOffset(2026, 7, 1, 11, 5, 0, TimeSpan.FromHours(-5)).EqualsExact(stamp.Central!.Value));
        Assert.Equal(new DateTime(2026, 7, 1, 9, 5, 0), stamp.Local);
    }

    // ---- the maintData object-literal grammar -----------------------------------------------------------------

    [Fact]
    public void The_tokenizer_decodes_JavaScript_escapes_and_keeps_tabs_and_trailing_spaces()
    {
        var pos = 0;
        var obj = (JsObject)MaintDataParser.ParseValue(
            "{a:'x\\ny\\t\\'q\\' \\\\ \\x41\\u00B0\tz ', 'b c':[1,-2.5,'3',],}", ref pos);
        Assert.Equal("x\ny\t'q' \\ A°\tz ", obj["a"]);
        var list = Assert.IsType<List<object>>(obj["b c"]);
        Assert.Equal(new object[] { new JsNumber("1"), new JsNumber("-2.5"), "3" }, list);
        Assert.Equal(new[] { "a", "b c" }, obj.Keys);
    }

    [Theory]
    [InlineData("{a:\"double\"}", "unexpected character '\"'")]
    [InlineData("{a:'x', a:'y'}", "duplicate key 'a'")]
    [InlineData("{a:'x\\q'}", "unknown escape")]
    [InlineData("{a:'line\nbreak'}", "raw line break inside a string")]
    [InlineData("{a:1 /* note */}", "',' or '}' expected")]
    [InlineData("{a:'unterminated}", "unterminated string")]
    [InlineData("{a:[1,2}", "',' or ']' expected")]
    [InlineData("{a:1.}", "no digits after '.'")]
    [InlineData("{a:-}", "a number has no digits")]
    [InlineData("{a:x+1}", "unexpected character 'x'")]
    public void Anything_outside_the_grammar_fails(string script, string says)
    {
        var pos = 0;
        var ex = Assert.Throws<SoCalGasFormatException>(() => MaintDataParser.ParseValue(script, ref pos));
        Assert.Contains(says, ex.Message);
        Assert.Contains("script grammar", ex.Message);
    }

    [Fact]
    public void A_block_not_closed_by_a_semicolon_fails()
    {
        var ex = Assert.Throws<SoCalGasFormatException>(() => MaintDataParser.ParseBlocks("maintData.capacity['2']={head:'x'}\nnext"));
        Assert.Contains("not terminated by ';'", ex.Message);
    }

    // ---- the reader -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_read_stages_once_and_applies_once_with_AllowEmptyLedger_mapped_to_ShrinkExempt(bool allowEmpty)
    {
        var rig = new Rig(s => s.AllowEmptyLedger = allowEmpty);
        rig.Http.Route(Urls.Ledger(Day, Day), () => Res.Ledger(Kit.Fixture(Kit.LedgerFile(Day, Day))));
        var unit = Rig.LedgerUnit(SoCalGasUnitKind.MaintWindow, Day, Day, 'W');

        var outcome = await rig.LedgerReader().ReadAsync(unit, rig.Run(new DateTime(2026, 12, 16, 8, 7, 0)), Ct);

        var session = rig.Writers.Ledger.Session;
        var expected = ParseFile(Day, Day);
        Assert.Equal(expected.RowCount, session.StagedRows);
        Assert.Equal(1, session.StageCalls);
        Assert.Equal(new[] { "@From", "@To", "@ReadAt", "@ReadKind", "@LastPublishedText", "@LastPublishedAt", "@RunId" },
            session.ApplyRequest!.ScopeParameters.Select(p => p.Name));
        Assert.Equal(Day, session.Parameter("@From"));
        Assert.Equal(Day, session.Parameter("@To"));
        Assert.Equal("W", session.Parameter("@ReadKind"));
        Assert.Equal(Kit.RunId, session.Parameter("@RunId"));
        Assert.Equal("12/14/2026 12:21 PM PCT", session.Parameter("@LastPublishedText"));
        Assert.Equal(allowEmpty, session.ApplyRequest.ShrinkExempt);
        Assert.Equal(0m, session.ApplyRequest.MaxDeleteFraction);
        Assert.Contains($"{expected.Capacity.Count} cell(s), {expected.Events.Count} event(s)", outcome.Note);
    }

    [Fact]
    public async Task A_probe_apply_takes_the_held_body_and_sends_nothing()
    {
        var rig = new Rig();
        var response = Res.Response(Kit.Fixture(Kit.LedgerFile(Day, Day)), "ISO-8859-4");
        var probe = new LedgerProbeResult(LedgerProbeOutcome.Fetched, LedgerScope.Create(Day, Day), response, LedgerParser.ReadLastPublished(Kit.LedgerHtml(Kit.LedgerFile(Day, Day))), null);
        var unit = Rig.LedgerUnit(SoCalGasUnitKind.MaintProbe, Day, Day, 'P', probe);

        await rig.LedgerReader().ReadAsync(unit, rig.Run(new DateTime(2026, 12, 16, 9, 7, 0)), Ct);

        Assert.Empty(rig.Http.Sent);
        Assert.Equal("P", rig.Writers.Ledger.Session.Parameter("@ReadKind"));
        Assert.True(new DateTimeOffset(2026, 12, 15, 22, 20, 0, TimeSpan.FromHours(-6)).EqualsExact((DateTimeOffset)rig.Writers.Ledger.Session.Parameter("@ReadAt")!));
    }

    [Fact]
    public async Task An_event_guard_trip_keeps_the_stage_and_names_the_release()
    {
        var rig = new Rig();
        rig.Writers.Configure = w => w.Apply = (_, _) =>
            throw new StagedScopeApplyException(w.Table.Name, StagedScopeFailureKind.ShrinkGuard, 51603, "zero events read over 90 days", new Exception());
        rig.Http.Route(Urls.Ledger(Day, Day), () => Res.Ledger(Kit.Fixture(Kit.LedgerFile(Day, Day))));

        var error = await Record.ExceptionAsync(() => rig.LedgerReader().ReadAsync(
            Rig.LedgerUnit(SoCalGasUnitKind.MaintWindow, Day, Day), rig.Run(new DateTime(2026, 12, 16, 8, 7, 0)), Ct));

        Assert.Contains("EVENT GUARD TRIPPED (51603)", error!.Message);
        Assert.Contains("AllowEmptyLedger: true", error.Message);
        Assert.False(rig.Writers.Ledger.Session.Discarded);   // kept for diagnosis
    }

    [Fact]
    public async Task A_layout_failure_applies_nothing_and_is_not_retried()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Ledger(Day, Day), () => Res.Ledger(Kit.Fixture("maint/reversed_2026-12-22_2026-12-20.html.gz")));

        var error = await Record.ExceptionAsync(() => rig.LedgerReader().ReadAsync(
            Rig.LedgerUnit(SoCalGasUnitKind.MaintWindow, Day, Day), rig.Run(new DateTime(2026, 12, 16, 8, 7, 0)), Ct));

        Assert.IsType<SoCalGasUnitException>(error);
        Assert.Contains("Nothing was applied", error!.Message);
        Assert.Equal(1, rig.Http.Sent.Count);
        Assert.Empty(rig.Writers.Writers.Values.SelectMany(w => w.Sessions));
    }

    [Fact]
    public async Task The_ledger_body_is_decoded_as_ISO_8859_4_by_its_header()
    {
        var b = new LedgerBuilder(Day, Day).Event(2, Day, "8002", 500, "Temp 50\u00B0 limit");
        var rig = new Rig();
        rig.Http.Route(Urls.Ledger(Day, Day), () => Res.Ledger(b));

        await rig.LedgerReader().ReadAsync(Rig.LedgerUnit(SoCalGasUnitKind.MaintWindow, Day, Day), rig.Run(new DateTime(2026, 12, 16, 8, 7, 0)), Ct);

        var e = rig.Writers.Ledger.Session.Rows.Single(r => (string)r[0]! == "E");
        Assert.Equal("Temp 50° limit", e[8]);
        Assert.Contains(rig.Log.At(LogLevel.Debug), l => l.Contains("SoCalGas GET"));
    }
}
