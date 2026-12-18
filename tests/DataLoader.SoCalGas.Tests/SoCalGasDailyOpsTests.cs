using System.Text;
using DataLoader.Core.Sinks;
using Xunit;

namespace DataLoader.SoCalGas.Tests;

/// <summary>
/// Daily Operations (design §4.1, §7.3, §7.4): the parser on every saved page (DST days included), the msg pages,
/// the HTTP-200 error pages, the decoding by each body's own charset, the content hash that decides versions, and the
/// reader's status matrix over the real retry/buffering stack.
/// </summary>
public class SoCalGasDailyOpsTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime E = Ops.TemplateDay;   // 2026-12-15
    private static readonly DateTime Noon1215 = new(2026, 12, 15, 12, 7, 0);   // Central; T = 2026-12-15

    public static TheoryData<string> PageFiles
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var (file, _) in Kit.OpsPages()) data.Add(file);
            return data;
        }
    }

    private static DailyOpsPage Parse(string html, DateTime? e = null) => DailyOpsParser.Parse(html, e ?? E);

    // ---- the saved pages ---------------------------------------------------------------------------------

    [Fact]
    public void The_fixture_set_holds_the_saved_pages_including_the_DST_days()
    {
        var pages = Kit.OpsPages().Select(p => p.Page).ToList();
        Assert.True(pages.Count >= 44, $"{pages.Count} pages");
        foreach (var dst in new[] { "2024-03-10", "2025-03-09", "2026-03-08", "2023-11-01", "2024-11-03", "2025-11-02", "2026-11-01" })
            Assert.Contains(Kit.D(dst), pages);
    }

    [Theory]
    [MemberData(nameof(PageFiles))]
    public void Every_saved_page_parses_to_its_28_seed_rows_by_5_roles(string file)
    {
        var e = Kit.OpsPages().Single(p => p.File == file).Page;
        var page = Parse(Kit.OpsHtml(file), e);

        Assert.Equal(e, page.EstimateDate);
        Assert.Equal(SoCalGasDescriptors.SeedCellCount, page.Cells.Count);
        Assert.Equal(140, page.Cells.Count);
        Assert.Empty(page.UnknownRowIds);
        Assert.Empty(page.Warnings);   // no label/section/group/header drift and a parsable stamp on every saved page
        Assert.Equal(140, page.Cells.Select(c => (c.RowId, c.Role)).Distinct().Count());
        Assert.All(page.Cells, c => Assert.Equal(e.AddDays(SoCalGasDescriptors.Roles[c.RoleIndex].DayOffset), c.ColumnDate));
        Assert.All(page.Cells, c => Assert.Equal(SoCalGasDescriptors.Roles[c.RoleIndex].Role, c.Role));
        Assert.Equal(SoCalGasDescriptors.Rows.Select(r => r.RowId), page.Cells.Where(c => c.RoleIndex == 0).Select(c => c.RowId));
        Assert.Equal(32, page.ContentHash.Length);
        Assert.NotNull(page.LastUpdated.Central);
        Assert.Contains(page.Cells, c => c.Value is not null);
        Assert.All(page.Cells.Where(c => c.Value is null), c => Assert.Null(c.DisplayText));
    }

    [Fact]
    public void Values_come_from_realValue_and_display_text_is_trimmed_of_its_NBSP_padding()
    {
        var page = Parse(Ops.Template);
        var cell = page.Cells.Single(c => c.RowId == "cumulative_customer_imbalance" && c.Role == "daf");
        Assert.Equal(5_221_331m, cell.Value);
        Assert.Equal("5,221,331", cell.DisplayText);   // "&nbsp;5,221,331&nbsp;" as published
        Assert.Equal(E.AddDays(-1), cell.ColumnDate);

        var empty = page.Cells.Single(c => c.RowId == "cumulative_customer_imbalance" && c.Role == "dof");
        Assert.Null(empty.Value);
        Assert.Null(empty.DisplayText);

        Assert.Equal(60_000m, page.Cells.Single(c => c.RowId == "LINE85" && c.Role == "daf").Value);
        Assert.Equal(104_083_000m, page.Cells.Single(c => c.RowId == "UGS_INV" && c.Role == "daf").Value);   // above 2^24: exact in DECIMAL
    }

    [Fact]
    public void TVP_rows_carry_the_bare_column_role_that_fits_CHAR_4_and_no_padding()
    {
        var page = Parse(Ops.Template);
        var rows = page.Cells.Select(c => c.ToTvpRow(E)).ToList();

        Assert.Equal(new[] { "daf", "dbf", "dbf1", "dbf2", "dof" }, rows.Select(r => (string)r[2]!).Distinct().OrderBy(x => x, StringComparer.Ordinal));
        Assert.All(rows, r =>
        {
            var role = (string)r[2]!;
            Assert.True(role.Length <= 4, role);
            Assert.Equal(role.Trim(), role);
            Assert.Equal(E, r[0]);
            var display = (string?)r[5];
            if (display is not null) Assert.Equal(display.Trim(' ', ' ', '\t', '\r', '\n'), display);
        });
        // GroupAttr is kept AS PUBLISHED, five leading spaces included: the seed carries them, so no drift is warned.
        Assert.Equal("     Balancing", SoCalGasDescriptors.FindRow("customer_imbalance")!.GroupAttr);
        Assert.Empty(page.Warnings);
    }

    [Fact]
    public void A_padded_groupType_attribute_is_not_trimmed_the_page_is_refused_as_a_layout_change()
    {
        // CHAR(4) pads 'daf' to 'daf ' only inside SQL (compared there with '=', which ignores trailing spaces).
        // On the page the role is matched exactly, like every other machine attribute.
        var html = Ops.Template.Replace("groupType=\"daf\" realValue=\"60000\"", "groupType=\"daf \" realValue=\"60000\"", StringComparison.Ordinal);
        var ex = Assert.Throws<SoCalGasFormatException>(() => Parse(html));
        Assert.Contains("row LINE85 value cell 1 has groupType", ex.Message);
        Assert.Contains("expected 'daf' (layout change)", ex.Message);
    }

    [Theory]
    [InlineData("2026-12-15", "12/15/2026 08:19 PM PCT", "2026-12-15T22:19:00-06:00")]
    [InlineData("2026-11-01", "11/01/2026 08:20 PM PCT", "2026-11-01T22:20:00-06:00")]   // §3.1 vector, fall-back day (PST by evening)
    [InlineData("2026-06-01", "06/01/2026 08:17 PM PCT", "2026-06-01T22:17:00-05:00")]   // §3.1 vector (PDT)
    [InlineData("2026-03-08", "03/09/2026 09:07 AM PCT", "2026-03-09T11:07:00-05:00")]   // the one next-morning republish
    [InlineData("2024-03-10", "03/10/2024 08:19 PM PCT", "2024-03-10T22:19:00-05:00")]   // spring-forward day
    [InlineData("2023-11-01", "11/01/2023 08:16 PM PCT", "2023-11-01T22:16:00-05:00")]
    public void The_Last_updated_stamp_is_a_Pacific_wall_clock_converted_to_Central(string page, string text, string central)
    {
        var e = Kit.D(page);
        var stamp = Parse(Kit.OpsHtml(Kit.OpsFile(e)), e).LastUpdated;

        Assert.Equal(text, stamp.Text);
        Assert.Null(stamp.Warning);
        var expected = DateTimeOffset.Parse(central, Kit.Inv);
        Assert.True(expected.EqualsExact(stamp.Central!.Value), $"{stamp.Central:O}");
    }

    [Theory]
    [InlineData("03/08/2026 02:30 AM PCT", "spring-forward gap")]
    [InlineData("11/01/2026 01:30 AM PCT", "fall-back hour")]
    [InlineData("12/15/2026 20:19 PCT", "is not 'MM/dd/yyyy hh:mm AM PCT'")]
    [InlineData("12/15/2026 08:19 PM PST", "is not 'MM/dd/yyyy hh:mm AM PCT'")]
    [InlineData("03/08/2006 08:19 PM PCT", "outside the US 2007 rule table")]
    public void A_bad_stamp_never_fails_the_page_it_keeps_its_text_and_warns(string text, string says)
    {
        var html = Ops.Template.Replace("Last updated: 12/15/2026 08:19 PM PCT", "Last updated: " + text, StringComparison.Ordinal);
        var page = Parse(html);

        Assert.Equal(text, page.LastUpdated.Text);
        Assert.Contains(page.Warnings, w => w.Message.Contains(says, StringComparison.Ordinal));
        if (says == "fall-back hour")
            Assert.NotNull(page.LastUpdated.Central);   // ambiguous resolves (earlier instant), with a warning
        else
            Assert.Null(page.LastUpdated.Central);
        Assert.Equal(140, page.Cells.Count);
    }

    [Fact]
    public void A_missing_stamp_is_a_warning_not_a_failure()
    {
        var html = Ops.Template.Replace("Last updated: 12/15/2026 08:19 PM PCT", "Updated", StringComparison.Ordinal);
        var page = Parse(html);
        Assert.Null(page.LastUpdated.Text);
        Assert.Contains(page.Warnings, w => w.Message.Contains("stamp not found"));
    }

    // ---- classification: every outcome is HTTP 200 ---------------------------------------------------------

    [Fact]
    public void The_saved_msg_pages_and_error_pages_classify_by_their_body()
    {
        var notPublished = DailyOpsParser.Classify(SoCalGasHttp.Decode(Res.Response(Kit.Fixture("ops/msg6006_2026-12-17.html"), "ISO-8859-1"), SoCalGasDescriptors.DailyOperations));
        Assert.Equal(DailyOpsPageKind.NotPublished, notPublished.Kind);
        Assert.Contains("[msg:6006]", notPublished.Message);
        Assert.Contains("no data available", notPublished.Message);

        var floor = DailyOpsParser.Classify(Encoding.UTF8.GetString(Kit.Fixture("ops/msg24526_2015-01-01.html")));
        Assert.Equal(DailyOpsPageKind.BeforeFloor, floor.Kind);
        Assert.Equal(Kit.D("2023-11-01"), floor.FloorDate);
        Assert.Contains("cannot be earlier than 11/01/2023", floor.Message);

        foreach (var malformed in new[] { "ops/msg6007_abc.html", "ops/msg6007_13-45-2026.html" })
            Assert.Equal(DailyOpsPageKind.Malformed, DailyOpsParser.Classify(Encoding.UTF8.GetString(Kit.Fixture(malformed))).Kind);

        var index = DailyOpsParser.Classify(Encoding.UTF8.GetString(Kit.Fixture("ops/archive_index.html")));
        Assert.Equal(DailyOpsPageKind.Unknown, index.Kind);   // no table and no known msg code
        Assert.Null(index.Message);

        Assert.Equal(DailyOpsPageKind.Data, DailyOpsParser.Classify(Ops.Template).Kind);
        Assert.Equal(DailyOpsPageKind.Unknown, DailyOpsParser.Classify("<html><body>Error [msg:9999] something</body></html>").Kind);
        Assert.Equal(DailyOpsPageKind.Unknown, DailyOpsParser.Classify(string.Empty).Kind);
    }

    [Fact]
    public void A_floor_page_without_a_parsable_date_is_still_before_floor_with_no_date()
    {
        var c = DailyOpsParser.Classify("<div>Estimate Date cannot be earlier than 13/45/2023 [msg:24526]</div>");
        Assert.Equal(DailyOpsPageKind.BeforeFloor, c.Kind);
        Assert.Null(c.FloorDate);
    }

    // ---- decoding by the body's own charset ----------------------------------------------------------------

    [Fact]
    public void Each_body_is_decoded_by_its_declared_charset()
    {
        var bytes = Kit.Fixture(Kit.OpsFile(E));

        var utf8 = Parse(SoCalGasHttp.Decode(Res.Response(bytes, "UTF-8"), SoCalGasDescriptors.DailyOperations));
        Assert.Empty(utf8.Warnings);   // "(° F)" matches the seed

        var wrong = Parse(SoCalGasHttp.Decode(Res.Response(bytes, "ISO-8859-1"), SoCalGasDescriptors.DailyOperations));
        Assert.Contains(wrong.Warnings, w => w.Message.Contains("cwa_temp: label drift"));   // the charset is not cosmetic

        // No declared charset: the page's usual one (UTF-8 for Daily Operations, ISO-8859-4 for the ledger).
        Assert.Empty(Parse(SoCalGasHttp.Decode(Res.Response(bytes, null), SoCalGasDescriptors.DailyOperations)).Warnings);
        Assert.Equal("°", SoCalGasHttp.Decode(Res.Response(new byte[] { 0xB0 }, null), SoCalGasDescriptors.Maintenance));
        Assert.Equal("°", SoCalGasHttp.Decode(Res.Response(new byte[] { 0xB0 }, "ISO-8859-4"), SoCalGasDescriptors.Maintenance));
        Assert.Equal("°", SoCalGasHttp.Decode(Res.Response(new byte[] { 0xB0 }, "\"ISO-8859-1\""), SoCalGasDescriptors.DailyOperations));
        Assert.Equal("ok", SoCalGasHttp.Decode(Res.Response(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'o', (byte)'k' }, "utf-8"), SoCalGasDescriptors.DailyOperations));

        var ex = Assert.Throws<SoCalGasUnitException>(() => SoCalGasHttp.Decode(Res.Response(bytes, "x-no-such-charset"), SoCalGasDescriptors.DailyOperations));
        Assert.Contains("unknown response charset", ex.Message);
    }

    // ---- layout checks: everything is validated before anything is staged ---------------------------------

    [Fact]
    public void A_hiddenEstimateDate_other_than_the_requested_page_fails_as_a_clamp()
    {
        var ex = Assert.Throws<SoCalGasFormatException>(() => Parse(Ops.Template, E.AddDays(1)));
        Assert.Contains("hiddenEstimateDate is 2026-12-15 but 2026-12-16 was requested", ex.Message);

        var noHidden = Ops.Template.Replace("name=\"hiddenEstimateDate\"", "name=\"somethingElse\"", StringComparison.Ordinal);
        Assert.Contains("no hiddenEstimateDate", Assert.Throws<SoCalGasFormatException>(() => Parse(noHidden)).Message);
    }

    [Theory]
    [InlineData("header date", "header column 2 is dated '12/16/2026', expected 12/15/2026")]
    [InlineData("sixth column", "6 value cell(s), not 5")]
    [InlineData("missing seed row", "seed row(s) missing from the page: LINE85")]
    [InlineData("non numeric", "is not a number")]
    [InlineData("four decimals", "more than 3 decimals")]
    [InlineData("cell id", "expected 'LINE85_daf'")]
    [InlineData("role order", "expected 'daf'")]
    [InlineData("duplicate row", "appears twice")]
    [InlineData("no table", "ledger_table not found")]
    [InlineData("long display", "longer than 32")]
    public void A_layout_change_fails_the_page(string change, string says)
    {
        var html = Ops.Template;
        html = change switch
        {
            "header date" => html.Replace("Estimate (Dth)<br>12/15/2026", "Estimate (Dth)<br>12/16/2026", StringComparison.Ordinal),
            "sixth column" => html.Replace("id=\"LINE85_dbf2\"", "id=\"LINE85_dbf3\" groupType=\"dbf3\" realValue=\"1\"></td><td id=\"LINE85_dbf2\"", StringComparison.Ordinal),
            "missing seed row" => Ops.RemoveRow(html, "LINE85"),
            "non numeric" => Ops.SetRealValue(html, "LINE85", "daf", "6O000"),
            "four decimals" => Ops.SetRealValue(html, "LINE85", "daf", "1.2345"),
            "cell id" => html.Replace("id=\"LINE85_daf\"", "id=\"LINE85_actual\"", StringComparison.Ordinal),
            "role order" => html.Replace("groupType=\"daf\" realValue=\"60000\"", "groupType=\"dof\" realValue=\"60000\"", StringComparison.Ordinal),
            "duplicate row" => Ops.DuplicateRowAs(html, "LINE85", "LINE85"),
            "no table" => html.Replace("id=\"ledger_table\"", "id=\"other_table\"", StringComparison.Ordinal),
            _ => html.Replace("&nbsp;5,221,331&nbsp;", "&nbsp;" + new string('9', 40) + "&nbsp;", StringComparison.Ordinal)
        };

        var ex = Assert.Throws<SoCalGasFormatException>(() => Parse(html));
        Assert.Contains(says, ex.Message);
    }

    [Theory]
    [InlineData("1.234", "1.234")]
    [InlineData("-279000", "-279000")]
    [InlineData("0", "0")]
    [InlineData(" 42 ", "42")]
    [InlineData("1234567890123456", "1234567890123456")]
    public void RealValue_accepts_invariant_numbers_with_at_most_3_decimals(string raw, string expected)
    {
        var page = Parse(Ops.SetRealValue(Ops.Template, "LINE85", "daf", raw));
        Assert.Equal(decimal.Parse(expected, Kit.Inv), page.Cells.Single(c => c.RowId == "LINE85" && c.Role == "daf").Value);
    }

    [Fact]
    public void An_unknown_vendor_row_is_stored_and_named_not_failed()
    {
        var page = Parse(Ops.DuplicateRowAs(Ops.Template, "LINE85", "NEW_POINT"));
        Assert.Equal(new[] { "NEW_POINT" }, page.UnknownRowIds);
        Assert.Equal(145, page.Cells.Count);
        Assert.Equal(5, page.Cells.Count(c => c.RowId == "NEW_POINT"));
    }

    [Fact]
    public void Label_section_and_header_label_drift_is_cosmetic_warned_and_never_hashed()
    {
        var original = Parse(Ops.Template);
        var html = Ops.Template
            .Replace("&nbsp;CP - Line 85&nbsp;", "&nbsp;CP - Line 85 (renamed)&nbsp;", StringComparison.Ordinal)
            .Replace("Actual (Dth)<br>", "Actuals (Dth)<br>", StringComparison.Ordinal);
        var page = Parse(html);

        Assert.Contains(page.Warnings, w => w.Message.Contains("row LINE85: label drift 'CP - Line 85 (renamed)'"));
        Assert.Contains(page.Warnings, w => w.Message.Contains("header column 1 label drift 'Actuals (Dth)'"));
        Assert.Equal(original.ContentHash, page.ContentHash);
        Assert.Equal(140, page.Cells.Count);
    }

    // ---- the content hash: a version is a change of values ------------------------------------------------

    [Fact]
    public void The_hash_is_stable_and_order_independent()
    {
        var a = Parse(Ops.Template);
        var b = Parse(Ops.Template);
        Assert.Equal(a.ContentHash, b.ContentHash);

        var shuffled = a.Cells.Reverse().ToList();
        Assert.Equal(a.ContentHash, DailyOpsParser.ContentHash(shuffled));
    }

    [Fact]
    public void Only_the_Actual_cell_of_Cumulative_Customer_Imbalance_changing_is_a_new_version()
    {
        // §12: no column is final at first read, not even Actual (daf); the hash covers every column.
        var before = Parse(Ops.Template);
        var after = Parse(Ops.SetRealValue(Ops.Template, "cumulative_customer_imbalance", "daf", "5221332"));
        Assert.NotEqual(before.ContentHash, after.ContentHash);
        Assert.Single(before.Cells.Zip(after.Cells).Where(p => p.First.Value != p.Second.Value));
    }

    [Fact]
    public void Display_text_is_not_hashed_but_NULL_and_zero_are_different_values()
    {
        var baseline = Parse(Ops.Template).ContentHash;
        var displayOnly = Ops.Template.Replace("&nbsp;5,221,331&nbsp;", "&nbsp;5.221.331&nbsp;", StringComparison.Ordinal);
        Assert.Equal(baseline, Parse(displayOnly).ContentHash);

        var nullCell = Parse(Ops.Template).ContentHash;
        var zeroCell = Parse(Ops.SetRealValue(Ops.Template, "cumulative_customer_imbalance", "dof", "0")).ContentHash;
        Assert.NotEqual(nullCell, zeroCell);
    }

    [Theory]
    [InlineData("60000", "60000.000")]
    [InlineData("1.5", "1.500")]
    [InlineData("0", "-0")]
    [InlineData("0", "0.000")]
    public void The_hash_is_scale_free_so_a_trailing_zero_is_not_a_version(string a, string b)
    {
        Assert.Equal(
            Parse(Ops.SetRealValue(Ops.Template, "LINE85", "daf", a)).ContentHash,
            Parse(Ops.SetRealValue(Ops.Template, "LINE85", "daf", b)).ContentHash);
        Assert.Equal("0", DailyOpsParser.Canonical(-0m));
        Assert.Equal("1.5", DailyOpsParser.Canonical(1.500m));
    }

    [Fact]
    public void The_morning_and_the_final_page_of_12_16_are_two_versions_60_cells_apart()
    {
        var day = Kit.D("2026-12-16");
        var morning = Parse(Kit.OpsHtml("ops/morning_2026-12-16.html.gz"), day);
        var final = Parse(Kit.OpsHtml("ops/final_2026-12-16.html.gz"), day);

        Assert.Equal("12/16/2026 07:46 AM PCT", morning.LastUpdated.Text);
        Assert.Equal("12/16/2026 08:19 PM PCT", final.LastUpdated.Text);
        Assert.NotEqual(morning.ContentHash, final.ContentHash);

        // §13a item 10: 60 of the 140 cells changed between the two reads; the final Actual imbalance is 5,175,326.
        Assert.Equal(60, morning.Cells.Zip(final.Cells).Count(p => p.First.Value != p.Second.Value));
        Assert.Equal(5_175_326m, final.Cells.Single(c => c.RowId == "cumulative_customer_imbalance" && c.Role == "daf").Value);
        Assert.NotEqual(5_175_326m, morning.Cells.Single(c => c.RowId == "cumulative_customer_imbalance" && c.Role == "daf").Value);
    }

    // ---- the reader: the status matrix of §4.1 over the real HTTP stack --------------------------------------

    private static async Task<(Rig Rig, SoCalGasUnitOutcome? Outcome, Exception? Error)> Read(
        SoCalGasUnitKind kind, Func<HttpResponseMessage> answer, DateTime? page = null)
    {
        var rig = new Rig();
        var e = page ?? E;
        rig.Http.Route(Urls.Ops(e), answer);
        try
        {
            var outcome = await rig.OpsReader().ReadAsync(Rig.OpsUnit(kind, e), rig.Run(Noon1215), Ct);
            return (rig, outcome, null);
        }
        catch (Exception ex)
        {
            return (rig, null, ex);
        }
    }

    [Fact]
    public async Task A_data_page_is_staged_once_as_140_rows_and_applied_once_with_its_scope()
    {
        var (rig, outcome, error) = await Read(SoCalGasUnitKind.OpsLive, () => Res.OpsPage(E));
        Assert.Null(error);

        var session = rig.Writers.Ops.Session;
        Assert.Equal(140, session.StagedRows);
        Assert.Equal(1, session.StageCalls);
        Assert.Equal(1, session.ApplyCalls);
        Assert.All(session.Rows, r => Assert.Equal(6, r.Length));
        Assert.Equal(new[] { "@EstimateDate", "@SeenAt", "@SeenBy", "@ContentHash", "@LastUpdatedText", "@LastUpdatedAt" },
            session.ApplyRequest!.ScopeParameters.Select(p => p.Name));
        Assert.Equal(E, session.Parameter("@EstimateDate"));
        Assert.Equal("L", session.Parameter("@SeenBy"));
        Assert.Equal(32, ((byte[])session.Parameter("@ContentHash")!).Length);
        Assert.Equal("12/15/2026 08:19 PM PCT", session.Parameter("@LastUpdatedText"));
        Assert.True(new DateTimeOffset(2026, 12, 15, 22, 19, 0, TimeSpan.FromHours(-6)).EqualsExact((DateTimeOffset)session.Parameter("@LastUpdatedAt")!));
        var seenAt = (DateTimeOffset)session.Parameter("@SeenAt")!;
        Assert.Equal(0, seenAt.Ticks % TimeSpan.TicksPerSecond);              // DATETIMEOFFSET(0)
        Assert.Contains(seenAt.Offset, new[] { TimeSpan.FromHours(-6), TimeSpan.FromHours(-5) });   // Central
        Assert.Equal(0m, session.ApplyRequest.MaxDeleteFraction);
        Assert.False(session.ApplyRequest.ShrinkExempt);
        Assert.Contains("NEW VERSION", outcome!.Note);
        Assert.False(outcome.NotYet);
        Assert.Equal(1, rig.Http.Count(Urls.Ops(E)));
    }

    [Fact]
    public async Task Msg_6006_on_the_live_page_is_a_0_row_success_with_nothing_staged()
    {
        var (rig, outcome, error) = await Read(SoCalGasUnitKind.OpsLive, Res.NotPublished);
        Assert.Null(error);
        Assert.True(outcome!.NotYet);
        Assert.Contains("not yet published", outcome.Note);
        Assert.Empty(rig.Writers.Writers.Values.SelectMany(w => w.Sessions));
        Assert.Equal(0, outcome.Applied.Changed);
    }

    [Theory]
    [InlineData("OpsHot")]
    [InlineData("OpsSettled")]
    [InlineData("OpsFill")]
    public async Task Msg_6006_on_a_past_page_fails_it(string kind)
    {
        var (_, _, error) = await Read(Enum.Parse<SoCalGasUnitKind>(kind), Res.NotPublished);
        Assert.IsType<SoCalGasUnitException>(error);
        Assert.Contains("for a PAST page", error!.Message);
    }

    [Fact]
    public async Task Msg_24526_on_a_fill_page_is_a_0_row_success_the_page_is_lost_to_arm()
    {
        var (rig, outcome, error) = await Read(SoCalGasUnitKind.OpsFill, Res.BeforeFloor);
        Assert.Null(error);
        Assert.True(outcome!.NotYet);
        Assert.Contains("below the vendor floor", outcome.Note);
        Assert.Contains(rig.Log.At(Microsoft.Extensions.Logging.LogLevel.Warning), w => w.Contains("below the vendor floor (2023-11-01)"));
        Assert.Empty(rig.Writers.Writers.Values.SelectMany(w => w.Sessions));
    }

    [Theory]
    [InlineData("OpsLive")]
    [InlineData("OpsHot")]
    [InlineData("OpsSettled")]
    public async Task Msg_24526_inside_the_normal_window_fails_loudly(string kind)
    {
        var (_, _, error) = await Read(Enum.Parse<SoCalGasUnitKind>(kind), Res.BeforeFloor);
        Assert.IsType<SoCalGasUnitException>(error);
        Assert.Contains("moved past DaysBack", error!.Message);
        Assert.Contains("2023-11-01", error.Message);
    }

    [Theory]
    [InlineData("msg6007", "msg:6007")]
    [InlineData("index", "without table#ledger_table and without a known [msg:] code")]
    [InlineData("clamp", "a clamp or drift")]
    public async Task Malformed_unknown_and_clamped_200s_fail_once_without_retry_and_stage_nothing(string body, string says)
    {
        Func<HttpResponseMessage> answer = body switch
        {
            "msg6007" => Res.Malformed,
            "index" => () => Res.Html(Kit.Fixture("ops/archive_index.html")),
            _ => () => Res.OpsPage(Ops.For(E.AddDays(-1)))   // the vendor served another day
        };
        var (rig, _, error) = await Read(SoCalGasUnitKind.OpsLive, answer);

        Assert.IsType<SoCalGasUnitException>(error);
        Assert.Contains(says, error!.Message);
        Assert.Equal(1, rig.Http.Count(Urls.Ops(E)));
        Assert.Empty(rig.Writers.Writers.Values.SelectMany(w => w.Sessions));
    }

    [Fact]
    public async Task The_request_always_names_the_page_and_never_the_lagging_no_date_page()
    {
        var (rig, _, _) = await Read(SoCalGasUnitKind.OpsLive, () => Res.OpsPage(E));
        Assert.Equal("https://www.socalgas-envoy.com/Public/ViewExternalDailyOperations.getDailyOperation?estimateDate=12/15/2026", Assert.Single(rig.Http.Requests));
    }

    [Fact]
    public async Task Versions_are_stored_only_when_the_content_changes_and_A_B_A_is_three_versions()
    {
        var rig = new Rig();
        var a = Ops.Template;
        var b = Ops.SetRealValue(a, "cumulative_customer_imbalance", "daf", "5183612");
        rig.Http.Route(Urls.Ops(E), () => Res.OpsPage(a), () => Res.OpsPage(a), () => Res.OpsPage(b), () => Res.OpsPage(b), () => Res.OpsPage(a));
        var reader = rig.OpsReader();
        var run = rig.Run(Noon1215);

        var changes = new List<int>();
        for (var i = 0; i < 5; i++)
            changes.Add((await reader.ReadAsync(Rig.OpsUnit(SoCalGasUnitKind.OpsLive, E), run, Ct)).Applied.Changed);

        Assert.Equal(new[] { 140, 0, 140, 0, 140 }, changes);   // a healthy re-read reports 0
        Assert.Equal(3, rig.Versions.Pages[E].Count);
        Assert.Equal(rig.Versions.Pages[E][0].Hash, rig.Versions.Pages[E][2].Hash);
    }

    [Theory]
    [InlineData(302, "Redirects are not followed (Location: https://www.socalgas-envoy.com/login)")]
    [InlineData(404, "deterministic, not retried")]
    [InlineData(500, "deterministic, not retried")]
    public async Task A_non_200_final_status_fails_the_unit_once(int status, string says)
    {
        var (rig, _, error) = await Read(SoCalGasUnitKind.OpsLive,
            () => Res.Status(status, "<html>no</html>", location: status == 302 ? "https://www.socalgas-envoy.com/login" : null));
        Assert.IsType<SoCalGasUnitException>(error);
        Assert.Contains(says, error!.Message);
        Assert.Equal(1, rig.Http.Count(Urls.Ops(E)));
    }

    [Theory]
    [InlineData(403, false)]
    [InlineData(429, false)]
    [InlineData(401, false)]
    [InlineData(407, false)]
    [InlineData(503, true)]
    public async Task A_refusal_of_the_client_stops_the_run_and_is_never_retried(int status, bool retryAfter)
    {
        var (rig, _, error) = await Read(SoCalGasUnitKind.OpsLive, () => Res.Status(status, "blocked", retryAfter));
        Assert.IsType<SoCalGasRunStopException>(error);
        Assert.Equal(1, rig.Http.Count(Urls.Ops(E)));
    }

    [Theory]
    [InlineData(408)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task A_transient_status_is_retried_RetryCount_times_then_fails_only_the_unit(int status)
    {
        var (rig, _, error) = await Read(SoCalGasUnitKind.OpsLive, () => Res.Status(status, "busy"));
        Assert.IsType<SoCalGasUnitException>(error);
        Assert.IsNotType<SoCalGasRunStopException>(error);
        Assert.Contains("Transient; the next run retries", error!.Message);
        Assert.Equal(4, rig.Http.Count(Urls.Ops(E)));
    }

    [Fact]
    public async Task A_transient_answer_then_the_page_succeeds_within_the_retry_policy()
    {
        var (rig, outcome, error) = await Read(SoCalGasUnitKind.OpsLive, () => Res.Status(502, "gateway"));
        Assert.NotNull(error);

        rig.Http.Reroute(Urls.Ops(E), () => Res.Status(503, "busy"), () => Res.OpsPage(E));
        outcome = await rig.OpsReader().ReadAsync(Rig.OpsUnit(SoCalGasUnitKind.OpsLive, E), rig.Run(Noon1215), Ct);
        Assert.Equal(140, outcome.Applied.Inserted);
    }

    [Fact]
    public async Task A_body_over_the_1_MB_cap_is_aborted_once_and_not_retried()
    {
        var big = Ops.Template + new string(' ', 1024 * 1024);
        var (rig, _, error) = await Read(SoCalGasUnitKind.OpsLive, () => Res.OpsPage(big));
        Assert.IsType<SoCalGasUnitException>(error);
        Assert.Contains("MaxResponseBytes", error!.Message);
        Assert.Equal(1, rig.Http.Count(Urls.Ops(E)));
        Assert.Empty(rig.Writers.Writers.Values.SelectMany(w => w.Sessions));
    }

    [Fact]
    public async Task A_body_dropped_mid_copy_is_retried_as_a_transport_fault()
    {
        var bytes = Ops.Bytes(Ops.Template);
        var (rig, _, error) = await Read(SoCalGasUnitKind.OpsLive,
            () => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new DroppingContent(bytes[..1000]) });
        Assert.IsType<SoCalGasUnitException>(error);
        Assert.Contains("could not be read completely", error!.Message);
        Assert.Equal(4, rig.Http.Count(Urls.Ops(E)));
    }

    [Fact]
    public async Task An_apply_refusal_discards_the_stage_and_an_older_read_is_named()
    {
        var rig = new Rig();
        rig.Writers.Configure = w => w.Apply = (_, _) => throw SqlErrors.Make(51605, "OLDER READ - page 2026-12-15 was last seen at ...");
        rig.Http.Route(Urls.Ops(E), () => Res.OpsPage(E));

        var error = await Record.ExceptionAsync(() => rig.OpsReader().ReadAsync(Rig.OpsUnit(SoCalGasUnitKind.OpsLive, E), rig.Run(Noon1215), Ct));

        Assert.IsType<SoCalGasUnitException>(error);
        Assert.Contains("OLDER READ refused (51605)", error!.Message);
        Assert.True(rig.Writers.Ops.Session.Discarded);
    }

    [Fact]
    public async Task A_classified_apply_refusal_becomes_an_actionable_unit_failure()
    {
        var rig = new Rig();
        rig.Writers.Configure = w => w.Apply = (_, _) =>
            throw new StagedScopeApplyException(w.Table.Name, StagedScopeFailureKind.OutOfScope, 51602, "a seed row is missing", new Exception());
        rig.Http.Route(Urls.Ops(E), () => Res.OpsPage(E));

        var error = await Record.ExceptionAsync(() => rig.OpsReader().ReadAsync(Rig.OpsUnit(SoCalGasUnitKind.OpsLive, E), rig.Run(Noon1215), Ct));

        Assert.Contains("the apply refused the staged scope (OutOfScope, 51602)", error!.Message);
        Assert.True(rig.Writers.Ops.Session.Discarded);
    }
}
