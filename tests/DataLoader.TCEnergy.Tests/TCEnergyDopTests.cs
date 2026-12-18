using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DataLoader.Core.Sinks;
using Xunit;

namespace DataLoader.TCEnergy.Tests;

/// <summary>
/// DOP (design §5.3, §5.4, §7.3; API §5): the value grammar on every published example, canonical text and
/// the SHA-256 content hash, the JSON and the vendor history file (real captures), Last-Modified keying, the
/// conditional GET and both readers.
/// </summary>
public class TCEnergyDopTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Today = Kit.D("2026-12-16");
    private static readonly DateTime Start = new(2026, 12, 16, 11, 5, 0);

    private static byte[] DopBody => Kit.Fixture("dop/dop_norn.json");
    private static byte[] HistoryBody => Kit.Fixture(Res.HistoryFile);

    private static DopCell Read(string raw, string metric = "CGD") => DopValueGrammar.Read("usjr", metric, raw, "usjr" + metric, out _);

    private static byte[] Sha(IEnumerable<string> texts) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001F', texts)));

    private static string JsonWith(Action<JsonObject> edit)
    {
        var root = JsonNode.Parse(DopBody)!.AsObject();
        edit(root);
        return root.ToJsonString();
    }

    private static DopVersionPayload ParseJson(string json, DateTime? today = null) =>
        DopParser.ParseJson(Encoding.UTF8.GetBytes(json), today ?? Today, out _, out _);

    // ---- the grammar (API §5.2, §13a item 11) --------------------------------------------------------

    [Theory]
    [InlineData(" ", "", null, true)]
    [InlineData("", "", null, true)]
    [InlineData("                                                  ", "", null, true)]   // a run of 50 spaces
    [InlineData("\u00A0", "", null, true)]                                             // NBSP (88 cells in the history)
    [InlineData("Unrestricted", "Unrestricted", null, true)]
    [InlineData("UNRESTRICTED", "UNRESTRICTED", null, true)]
    [InlineData(" 289", "289", "289", false)]
    [InlineData("75  ", "75", "75", false)]
    [InlineData("12.5", "12.5", "12.5", false)]
    [InlineData(" 331 (100% FT-R, 0% IT-R starting @ 17:00)", "331 (100% FT-R, 0% IT-R starting @ 17:00)", "331", false)]
    [InlineData("130 (NEDA)", "130 (NEDA)", "130", false)]
    [InlineData("91 (NEDA 0%IT)", "91 (NEDA 0%IT)", "91", false)]
    [InlineData("75 (13:00)", "75 (13:00)", "75", false)]
    [InlineData("64 (Partial FT-D - Alberta B.C. and Alberta-Montana Borders)", "64 (Partial FT-D - Alberta B.C. and Alberta-Montana Borders)", "64", false)]
    [InlineData("326 (6.2% IT-D D/S of Berland C/S)", "326 (6.2% IT-D D/S of Berland C/S)", "326", false)]
    [InlineData("132 (unrestricted for ID1)", "132 (unrestricted for ID1)", "132", false)]   // NOT unrestricted
    [InlineData("80 (100%FT 0%IT)", "80 (100%FT 0%IT)", "80", false)]
    [InlineData("70 (after ID1)", "70 (after ID1)", "70", false)]
    [InlineData("79 (until ID1)", "79 (until ID1)", "79", false)]
    [InlineData("Firm Only", "Firm Only", null, false)]
    [InlineData(" Firm Only", "Firm Only", null, false)]
    [InlineData("Firm only", "Firm only", null, false)]
    [InlineData("partial FT", "partial FT", null, false)]
    [InlineData("0% IT", "0% IT", null, false)]
    [InlineData("  a \u00A0 b  ", "a b", null, false)]
    public void CGD_and_NGD_values_follow_the_grammar(string raw, string canonical, string? value, bool unrestricted)
    {
        foreach (var metric in new[] { "CGD", "NGD" })
        {
            var cell = DopValueGrammar.Read("wgat", metric, raw, "wgat" + metric, out var unparsedPercent);
            Assert.Equal(raw, cell.RawText);   // as published
            Assert.Equal(canonical, cell.CanonicalText);
            Assert.Equal(value is null ? null : decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture), cell.Value);
            Assert.Equal(unrestricted, cell.IsUnrestricted);
            Assert.False(unparsedPercent);
            Assert.Equal(("wgat", metric), (cell.Area, cell.Metric));
        }
    }

    [Theory]
    [InlineData("40.1", "40.1", false, false)]
    [InlineData("100", "100", false, false)]
    [InlineData("0", "0", false, false)]
    [InlineData(" ", null, true, false)]          // blank: NULL and unrestricted (defensive; never seen)
    [InlineData("abc", null, false, true)]        // text: NULL, raw kept, reported
    [InlineData("100 (x)", null, false, true)]    // a percent is the WHOLE text when numeric
    public void FT_and_IT_percents_are_the_whole_text_when_numeric(string raw, string? value, bool unrestricted, bool unparsed)
    {
        foreach (var metric in new[] { "CGDFT", "CGDIT" })
        {
            var cell = DopValueGrammar.Read("egat", metric, raw, "egat" + metric, out var unparsedPercent);
            Assert.Equal(value is null ? null : decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture), cell.Value);
            Assert.Equal(unrestricted, cell.IsUnrestricted);
            Assert.Equal(unparsed, unparsedPercent);
            Assert.Equal(raw, cell.RawText);
        }
    }

    [Fact]
    public void Over_long_text_and_an_overflowing_number_fail_naming_the_column()
    {
        var tooLong = Assert.Throws<TCEnergyFormatException>(() => DopValueGrammar.Read("usjr", "CGD", new string('7', 201), "usjrCGD", out _));
        Assert.Contains("usjrCGD", tooLong.Message);
        Assert.Contains("NVARCHAR(200)", tooLong.Message);
        Assert.Equal(200, Read(new string(' ', 200)).RawText.Length);

        var overflow = Assert.Throws<TCEnergyFormatException>(() => Read("1000000000 (x)"));
        Assert.Contains("DECIMAL(12,3)", overflow.Message);
        Assert.Equal(999999999.999m, Read("999999999.999").Value);
    }

    // ---- the content hash ----------------------------------------------------------------------------

    [Fact]
    public void The_hash_is_SHA256_over_the_24_canonical_texts_in_descriptor_order_joined_by_U001F()
    {
        var v = DopParser.ParseJson(DopBody, Today, out _, out _);
        Assert.Equal(TCEnergyEndpoints.DopCells.Select(c => (c.Area.Area, c.Metric)), v.Cells.Select(c => (c.Area, c.Metric)));
        Assert.Equal(Sha(v.Cells.Select(c => c.CanonicalText)), v.ContentHash);
        Assert.Equal('\u001F', DopValueGrammar.HashSeparator);

        // The separator keeps neighbours apart, and order matters.
        Assert.NotEqual(DopValueGrammar.ContentHash(new[] { "1", "23" }), DopValueGrammar.ContentHash(new[] { "12", "3" }));
        Assert.NotEqual(DopValueGrammar.ContentHash(new[] { "a", "b" }), DopValueGrammar.ContentHash(new[] { "b", "a" }));
        Assert.NotEqual(DopValueGrammar.ContentHash(new[] { "a", "b" }), DopValueGrammar.ContentHash(new[] { "a b" }));
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("\u00A0")]
    [InlineData("")]
    [InlineData(" \u00A0 ")]
    public void A_republication_that_only_changes_blank_runs_hashes_the_same(string blank)
    {
        var original = ParseJson(Encoding.UTF8.GetString(DopBody));
        var respaced = ParseJson(JsonWith(r => { r["usjrCGD"] = blank; r["egatNGD"] = blank; }));

        Assert.Equal(original.ContentHash, respaced.ContentHash);
        Assert.NotEqual(original.Cells.Single(c => c.Area == "usjr" && c.Metric == "CGD").RawText,
            respaced.Cells.Single(c => c.Area == "usjr" && c.Metric == "CGD").RawText);
    }

    [Fact]
    public void A_change_of_content_is_a_new_hash()
    {
        var original = ParseJson(Encoding.UTF8.GetString(DopBody));
        Assert.NotEqual(original.ContentHash, ParseJson(JsonWith(r => r["usjrCGD"] = "Firm Only")).ContentHash);
        Assert.NotEqual(original.ContentHash, ParseJson(JsonWith(r => r["egatCGDIT"] = "40.1")).ContentHash);
        // Swapping two areas' values is a different plan even though the multiset of texts is the same.
        var a = ParseJson(JsonWith(r => { r["usjrCGD"] = "1"; r["egatCGD"] = "2"; }));
        var b = ParseJson(JsonWith(r => { r["usjrCGD"] = "2"; r["egatCGD"] = "1"; }));
        Assert.NotEqual(a.ContentHash, b.ContentHash);
    }

    [Fact]
    public void The_JSON_and_the_history_file_hash_the_same_content_alike()
    {
        // The JSON captured 2026-12-16 and the file's 2026-12-15 row are the same all-blank plan (§13a item 10a).
        var json = DopParser.ParseJson(DopBody, Today, out _, out _);
        var file = DopParser.ParseHistory(HistoryBody, Today);
        var last = file.Versions.Last(v => v.ScheduledDate == Kit.D("2026-12-15"));

        Assert.Equal(json.Cells.Select(c => c.CanonicalText), last.Cells.Select(c => c.CanonicalText));
        Assert.Equal(json.Cells.Select(c => c.RawText), last.Cells.Select(c => c.RawText));
        Assert.Equal(json.ContentHash, last.ContentHash);
    }

    [Fact]
    public void The_vendors_whitespace_only_republication_of_2026_06_01_is_one_version()
    {
        var day = DopParser.ParseHistory(HistoryBody, Today).Versions.Where(v => v.ScheduledDate == Kit.D("2026-06-01")).ToList();

        Assert.Equal(2, day.Count);
        Assert.NotEqual(day[0].Cells.Select(c => c.RawText), day[1].Cells.Select(c => c.RawText));
        Assert.Equal(day[0].ContentHash, day[1].ContentHash);
        Assert.Equal(new short?[] { 1, 2 }, day.Select(v => v.HistoryOrdinal));
    }

    [Fact]
    public void The_dash_fields_are_kept_and_excluded_from_the_hash()
    {
        var plain = ParseJson(Encoding.UTF8.GetString(DopBody));
        var dashed = ParseJson(JsonWith(r => { r["dashGasDay"] = "Dec 16"; r["dashMessage"] = "Maintenance at Didsbury"; }));

        Assert.Equal(plain.ContentHash, dashed.ContentHash);
        Assert.Equal("Dec 16", dashed.DashGasDay);
        Assert.Equal("Maintenance at Didsbury", dashed.DashMessage);
        Assert.Null(plain.DashGasDay);
        Assert.Null(plain.DashMessage);
    }

    // ---- the JSON (§4.2) -------------------------------------------------------------------------------

    [Fact]
    public void The_captured_JSON_is_24_unrestricted_or_100_percent_cells_with_a_NULL_ordinal()
    {
        var v = DopParser.ParseJson(DopBody, Today, out var unknown, out var unparsed);

        Assert.Equal(Kit.D("2026-12-16"), v.ScheduledDate);
        Assert.Empty(unknown);
        Assert.Equal(0, unparsed);
        Assert.Null(v.HistoryOrdinal);
        foreach (var c in v.Cells)
        {
            if (TCEnergyEndpoints.IsPercentMetric(c.Metric))
                Assert.True(c.Value == 100m && !c.IsUnrestricted, $"{c.Area}{c.Metric}");
            else
                Assert.True(c.Value is null && c.IsUnrestricted && c.RawText == " " && c.CanonicalText == "", $"{c.Area}{c.Metric}");
        }

        var rows = v.ToTvpRows().ToList();
        Assert.Equal(24, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal(9, r.Length);
            Assert.Equal(v.ScheduledDate, r[0]);
            Assert.Same(v.ContentHash, r[1]);
            Assert.Null(r[2]);   // HistoryOrdinal: NULL for JSON
        });
        Assert.Equal(new object?[] { v.ScheduledDate, v.ContentHash, null, "neda", "CGDFT", "100", "100", 100m, false }, rows[17]);
    }

    [Theory]
    [InlineData("2026-12-23", true)]    // scheduledDate = today − 7
    [InlineData("2026-12-24", false)]
    [InlineData("2026-12-15", true)]    // scheduledDate = today + 1
    [InlineData("2026-12-14", false)]
    public void The_scheduled_date_must_lie_in_today_minus_7_to_today_plus_1(string today, bool accepted)
    {
        if (accepted)
            Assert.Equal(Kit.D("2026-12-16"), DopParser.ParseJson(DopBody, Kit.D(today), out _, out _).ScheduledDate);
        else
            Assert.Contains("outside", Assert.Throws<TCEnergyFormatException>(() => DopParser.ParseJson(DopBody, Kit.D(today), out _, out _)).Message);
    }

    [Fact]
    public void JSON_drift_fails_and_extra_keys_are_reported()
    {
        TCEnergyFormatException Refused(string json) => Assert.Throws<TCEnergyFormatException>(() => ParseJson(json));

        Assert.Contains("'usjrNGD' is missing", Refused(JsonWith(r => r.Remove("usjrNGD"))).Message);
        Assert.Contains("'egatCGDFT' is Number", Refused(JsonWith(r => r["egatCGDFT"] = 100)).Message);
        Assert.Contains("'wgatCGD' is Null", Refused(JsonWith(r => r["wgatCGD"] = null)).Message);
        Assert.Contains("scheduledDate is missing", Refused(JsonWith(r => r.Remove("scheduledDate"))).Message);
        Assert.Contains("is not yyyy-MM-dd", Refused(JsonWith(r => r["scheduledDate"] = "12/16/2026")).Message);
        Assert.Contains("NVARCHAR(1000)", Refused(JsonWith(r => r["dashMessage"] = new string('m', 1001))).Message);
        Assert.Contains("not a JSON object", Refused("[]").Message);
        Assert.Contains("not valid JSON", Refused("{\"scheduledDate\":").Message);

        DopParser.ParseJson(Encoding.UTF8.GetBytes(JsonWith(r => { r["osdaCGD"] = " "; r["rn"] = 3; })), Today, out var unknown, out _);
        Assert.Equal(new[] { "osdaCGD", "rn" }, unknown);
    }

    // ---- the history file (§4.3, §13a items 10, 11) ----------------------------------------------------

    [Fact]
    public void The_history_file_is_2711_versions_from_2019_10_24_with_ordinals_per_date_in_file_order()
    {
        var file = DopParser.ParseHistory(HistoryBody, Today);

        Assert.Equal(2711, file.Versions.Count);
        Assert.Equal((Kit.D("2019-10-24"), Kit.D("2026-12-15")), (file.WindowFrom, file.WindowTo));
        Assert.Equal(0, file.UnparsedPercents);

        var byDate = file.Versions.GroupBy(v => v.ScheduledDate).ToList();
        Assert.Equal(95, byDate.Count(g => g.Count() > 1));
        Assert.All(byDate, g => Assert.Equal(Enumerable.Range(1, g.Count()).Select(i => (short?)(short)i), g.Select(v => v.HistoryOrdinal)));
        Assert.Equal((short?)14, file.Versions.Max(v => v.HistoryOrdinal));
        Assert.Equal(Kit.D("2026-10-29"), file.Versions.Single(v => v.HistoryOrdinal == 14).ScheduledDate);

        // Republications with different text: 14 by raw text, 13 by content (2026-06-01 is whitespace only).
        Assert.Equal(14, byDate.Count(g => g.Select(v => string.Join('\u001F', v.Cells.Select(c => c.RawText))).Distinct().Count() > 1));
        Assert.Equal(13, byDate.Count(g => g.Select(v => Convert.ToHexString(v.ContentHash)).Distinct().Count() > 1));

        Assert.All(file.Versions.SelectMany(v => v.ToTvpRows()), r => Assert.IsType<short>(r[2]));
    }

    [Fact]
    public void The_history_file_misses_35_calendar_dates_including_two_the_JSON_served()
    {
        var file = DopParser.ParseHistory(HistoryBody, Today);
        var present = file.Versions.Select(v => v.ScheduledDate).ToHashSet();
        var missing = new List<DateTime>();
        for (var d = file.WindowFrom; d <= file.WindowTo; d = d.AddDays(1))
            if (!present.Contains(d)) missing.Add(d);

        Assert.Equal(35, missing.Count);
        Assert.Equal(new[] { (2020, 2), (2022, 1), (2025, 1), (2026, 31) },
            missing.GroupBy(d => d.Year).Select(g => (g.Key, g.Count())).OrderBy(x => x.Key));
        Assert.Contains(Kit.D("2026-12-12"), missing);
        Assert.Contains(Kit.D("2026-12-13"), missing);
    }

    [Fact]
    public void A_row_out_of_date_order_is_accepted_and_ordinals_still_count_within_each_date()
    {
        var versions = DopParser.ParseHistory(HistoryBody, Today).Versions.ToList();
        var i = versions.FindIndex(v => v.ScheduledDate == Kit.D("2025-02-02"));

        Assert.Equal(Kit.D("2025-02-03"), versions[i - 1].ScheduledDate);   // the vendor's out-of-order row
        Assert.Equal(Kit.D("2025-02-03"), versions[i + 1].ScheduledDate);
        Assert.Equal((short)1, versions[i].HistoryOrdinal);
        Assert.Equal((short?)(versions[i - 1].HistoryOrdinal + 1), versions[i + 1].HistoryOrdinal);
    }

    [Fact]
    public void The_history_files_text_values_parse_per_the_grammar()
    {
        var cells = DopParser.ParseHistory(HistoryBody, Today).Versions.SelectMany(v => v.Cells).ToList();

        // NBSP occurs only in OSDA (neda) NGD, 88 cells, and reads as unrestricted.
        var nbsp = cells.Where(c => c.RawText.Contains('\u00A0')).ToList();
        Assert.Equal(88, nbsp.Count);
        Assert.All(nbsp, c => Assert.True(c.Area == "neda" && c.Metric == "NGD" && c.IsUnrestricted && c.CanonicalText == ""));

        // Foothills SK CGD/NGD are blank on every row.
        Assert.All(cells.Where(c => c.Area == "foothillsSk" && c.Metric is "CGD" or "NGD"), c => Assert.True(c.IsUnrestricted && c.Value is null));

        // Percents are always numeric (539 non-integers), never blank or text.
        var percents = cells.Where(c => TCEnergyEndpoints.IsPercentMetric(c.Metric)).ToList();
        Assert.All(percents, c => Assert.NotNull(c.Value));
        Assert.Equal(539, percents.Count(c => c.RawText.Contains('.')));

        // Free text: "Firm Only" (any case) is NULL and NOT unrestricted; annotations keep their number.
        var firm = cells.Where(c => c.CanonicalText.Equals("Firm Only", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(142, firm.Count);
        Assert.All(firm, c => Assert.True(c.Value is null && !c.IsUnrestricted));
        Assert.Equal(331m, Assert.Single(cells.Where(c => c.CanonicalText == "331 (100% FT-R, 0% IT-R starting @ 17:00)").Select(c => c.Value).Distinct()));
        Assert.Equal(132m, cells.First(c => c.CanonicalText == "132 (unrestricted for ID1)").Value);
        Assert.False(cells.First(c => c.CanonicalText == "132 (unrestricted for ID1)").IsUnrestricted);
        Assert.Single(cells, c => c.CanonicalText == "Unrestricted" && c.IsUnrestricted && c.Value is null);
        Assert.All(cells.Where(c => c.CanonicalText == "0% IT"), c => Assert.True(c.Value is null && !c.IsUnrestricted));

        // Every other non-blank CGD/NGD cell carries a number.
        Assert.All(cells.Where(c => !TCEnergyEndpoints.IsPercentMetric(c.Metric) && !c.IsUnrestricted
                                     && c.CanonicalText is not ("0% IT" or "partial FT") && !c.CanonicalText.StartsWith("Firm", StringComparison.OrdinalIgnoreCase)),
            c => Assert.NotNull(c.Value));

        Assert.Equal(62, cells.Max(c => c.RawText.Length));
        Assert.Equal(60, cells.Max(c => c.CanonicalText.Length));
    }

    [Fact]
    public void A_republication_with_new_content_is_a_second_version_of_its_date()
    {
        var day = DopParser.ParseHistory(HistoryBody, Today).Versions.Where(v => v.ScheduledDate == Kit.D("2025-12-16")).ToList();

        Assert.Equal(2, day.Count);
        Assert.NotEqual(day[0].ContentHash, day[1].ContentHash);
        var usjr = day.Select(v => v.Cells.Single(c => c.Area == "usjr" && c.Metric == "CGD")).ToList();
        Assert.True(usjr[0].IsUnrestricted);
        Assert.Equal(" Firm Only", usjr[1].RawText);
        Assert.False(usjr[1].IsUnrestricted);
    }

    [Fact]
    public void Both_the_unquoted_header_of_today_and_a_quoted_one_are_accepted()
    {
        var text = Encoding.UTF8.GetString(HistoryBody);
        Assert.StartsWith("\uFEFFDate,EGAT Current Gas Day E6M3,", text, StringComparison.Ordinal);   // BOM, unquoted header (§13a item 10e)

        var eol = text.IndexOf("\r\n", StringComparison.Ordinal);
        var quoted = "\uFEFF" + string.Join(",", text[1..eol].Split(',').Select(h => $"\"{h}\"")) + text[eol..];

        var a = DopParser.ParseHistory(HistoryBody, Today);
        var b = DopParser.ParseHistory(Encoding.UTF8.GetBytes(quoted), Today);
        Assert.Equal(a.Versions.Select(v => Convert.ToHexString(v.ContentHash)), b.Versions.Select(v => Convert.ToHexString(v.ContentHash)));
        Assert.Contains("Foorhills BC Current Gas Day E6M3", TCEnergyEndpoints.DopHistoryHeader);   // the vendor's typo, verbatim
    }

    [Theory]
    [InlineData("typo fixed")]
    [InlineData("column missing")]
    [InlineData("short record")]
    [InlineData("bad date")]
    [InlineData("us date")]
    [InlineData("header only")]
    [InlineData("empty")]
    [InlineData("stray quote")]
    [InlineData("not utf8")]
    public void A_malformed_history_file_is_refused_with_nothing_applied(string problem)
    {
        var text = Encoding.UTF8.GetString(HistoryBody);
        var eol = text.IndexOf("\r\n", StringComparison.Ordinal);
        byte[] body = problem switch
        {
            "typo fixed" => Encoding.UTF8.GetBytes(text.Replace("Foorhills BC", "Foothills BC")),
            "column missing" => Encoding.UTF8.GetBytes(text.Replace(",USJR Next Gas Day E6M3", "")),
            "short record" => Encoding.UTF8.GetBytes(text.Replace("\"2026-12-15\",\" \",", "\"2026-12-15\",")),
            "bad date" => Encoding.UTF8.GetBytes(text.Replace("\"2026-12-15\"", "\"2026-13-15\"")),
            "us date" => Encoding.UTF8.GetBytes(text.Replace("\"2026-12-15\"", "\"12/15/2026\"")),
            "header only" => Encoding.UTF8.GetBytes(text[..(eol + 2)]),
            "empty" => Array.Empty<byte>(),
            "stray quote" => Encoding.UTF8.GetBytes(text.Replace("\"2026-12-15\",\" \"", "\"2026-12-15\",x\"y")),
            _ => HistoryBody.Concat(new byte[] { 0xC3, 0x28 }).ToArray()
        };

        Assert.Throws<TCEnergyFormatException>(() => DopParser.ParseHistory(body, Today));
    }

    [Fact]
    public void A_stale_history_file_is_refused()
    {
        Assert.Equal(Kit.D("2026-12-15"), DopParser.ParseHistory(HistoryBody, Kit.D("2026-12-22")).WindowTo);   // newest = today − 7
        var ex = Assert.Throws<TCEnergyFormatException>(() => DopParser.ParseHistory(HistoryBody, Kit.D("2026-12-23")));
        Assert.Contains("STALE", ex.Message);
    }

    [Fact]
    public void Rfc4180_reads_quotes_escapes_embedded_breaks_and_trailing_empties()
    {
        var recs = Rfc4180.Parse("a,\"b,c\",\"d\"\"e\"\r\n\"x\ny\",2,\r\n");
        Assert.Equal(2, recs.Count);
        Assert.Equal(new[] { "a", "b,c", "d\"e" }, recs[0]);
        Assert.Equal(new[] { "x\ny", "2", "" }, recs[1]);
        Assert.Equal(new[] { "1", "" }, Assert.Single(Rfc4180.Parse("1,\"\"")));
        Assert.Throws<TCEnergyFormatException>(() => Rfc4180.Parse("\"open"));
        Assert.Throws<TCEnergyFormatException>(() => Rfc4180.Parse("\"a\"b,c"));
    }

    // ---- Last-Modified keying (R1, §5.3) --------------------------------------------------------------

    [Fact]
    public void The_DOP_key_is_the_publications_Last_Modified_as_a_UTC_token()
    {
        var header = Kit.Meta("dop/dop_norn.json")["Last-Modified"];
        Assert.Equal("Wed, 16 Dec 2026 14:25:29 GMT", header);
        var lm = DateTimeOffset.Parse(header, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal("dop;lm=20261216142529", TCEnergyWorkUnitProvider.DopKey(lm, Kit.RunId));
        Assert.Equal("dop;lm=20261216142529", TCEnergyWorkUnitProvider.DopKey(lm.ToOffset(TimeSpan.FromHours(-6)), Kit.RunId));
        Assert.Equal("dop;lm=none;run=11111111222233334444555555555555", TCEnergyWorkUnitProvider.DopKey(null, Kit.RunId));
        Assert.Equal("dop;fetch-failed;run=11111111222233334444555555555555", TCEnergyWorkUnitProvider.DopFetchFailedKey(Kit.RunId));
    }

    [Fact]
    public void Each_probe_outcome_builds_its_unit_or_none()
    {
        var fetched = new DopProbeResult(DopProbeOutcome.Fetched, new TCEnergyResponse(200, DopBody, "application/json", Res.DopETag, Res.DopLastModified), null, null);
        var noLm = fetched with { Response = fetched.Response! with { LastModified = null } };
        var failed = new DopProbeResult(DopProbeOutcome.Failed, null, "HTTP 503", Res.DopETag);

        Assert.Null(TCEnergyWorkUnitProvider.BuildDop(new DopProbeResult(DopProbeOutcome.NotModified, null, null, Res.DopETag), Kit.RunId));

        var a = TCEnergyWorkUnitProvider.BuildDop(fetched, Kit.RunId)!;
        Assert.Equal((TCEnergyUnitKind.Dop, "dop;lm=20261216142529"), (a.Kind, a.Key));
        Assert.Same(fetched, a.Probe);

        Assert.Equal("dop;lm=none;run=11111111222233334444555555555555", TCEnergyWorkUnitProvider.BuildDop(noLm, Kit.RunId)!.Key);

        var f = TCEnergyWorkUnitProvider.BuildDop(failed, Kit.RunId)!;
        Assert.Equal((TCEnergyUnitKind.DopFetchFailed, "dop;fetch-failed;run=11111111222233334444555555555555"), (f.Kind, f.Key));
    }

    // ---- the conditional GET (DopProbe) --------------------------------------------------------------

    [Fact]
    public async Task Without_an_ETag_in_arm_the_GET_is_unconditional()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Dop, () => Res.Dop());

        var probe = await rig.Probe().ProbeAsync(Ct);

        Assert.Equal(DopProbeOutcome.Fetched, probe.Outcome);
        Assert.Null(Assert.Single(rig.Http.Sent).IfNoneMatch);
        Assert.Equal(Res.DopETag, probe.Response!.ETag);
        Assert.Equal(Res.DopLastModified, probe.Response.LastModified);
        Assert.Equal(DopBody, probe.Response.Body.ToArray());
        Assert.Equal(1, rig.Etags.Reads);
    }

    [Fact]
    public async Task With_arms_ETag_the_GET_is_conditional_and_a_304_builds_no_unit()
    {
        var rig = new Rig();
        rig.Etags.ETag = Res.DopETag;
        rig.Http.Route(Urls.Dop, Res.NotModified);

        var probe = await rig.Probe().ProbeAsync(Ct);

        Assert.Equal(DopProbeOutcome.NotModified, probe.Outcome);
        Assert.Equal(Res.DopETag, Assert.Single(rig.Http.Sent).IfNoneMatch);
        Assert.Null(TCEnergyWorkUnitProvider.BuildDop(probe, Kit.RunId));
    }

    [Theory]
    [InlineData(503, 4, false, false)]
    [InlineData(500, 1, false, false)]
    [InlineData(401, 1, true, false)]
    [InlineData(429, 1, true, false)]
    [InlineData(404, 1, false, true)]
    public async Task A_failed_probe_becomes_a_fetch_failed_unit_or_a_stop(int status, int requests, bool runStop, bool endpointStop)
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Dop, () => Res.Text(status, "no"));

        var probe = await rig.Probe().ProbeAsync(Ct);

        Assert.Equal(DopProbeOutcome.Failed, probe.Outcome);
        Assert.Equal(requests, rig.Http.Requests.Count);
        Assert.Equal((runStop, endpointStop), (probe.IsRunStop, probe.IsEndpointStop));
        Assert.Contains($"HTTP {status}", probe.Error);
        Assert.Equal(TCEnergyUnitKind.DopFetchFailed, TCEnergyWorkUnitProvider.BuildDop(probe, Kit.RunId)!.Kind);
    }

    [Fact]
    public async Task A_transport_failure_of_the_probe_is_a_fetch_failed_unit()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Dop, () => throw new HttpRequestException("connection reset"));

        var probe = await rig.Probe().ProbeAsync(Ct);

        Assert.Equal(DopProbeOutcome.Failed, probe.Outcome);
        Assert.Contains("connection reset", probe.Error);
        Assert.Equal(4, rig.Http.Requests.Count);
    }

    // ---- the readers ---------------------------------------------------------------------------------

    private static async Task<(Rig Rig, TCEnergyUnitOutcome Outcome)> ReadJson(Func<HttpResponseMessage> answer, Action<FakeScopeWriter>? configure = null)
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Dop, answer);
        var probe = await rig.Probe().ProbeAsync(Ct);
        var reader = rig.Dop();
        configure?.Invoke(rig.Writers.Dop);
        var outcome = await reader.ReadJsonAsync(TCEnergyWorkUnitProvider.BuildDop(probe, Kit.RunId)!, rig.Run(Start), Ct);
        return (rig, outcome);
    }

    [Fact]
    public async Task The_JSON_unit_stages_the_held_body_once_and_applies_with_the_publication_headers()
    {
        var (rig, outcome) = await ReadJson(() => Res.Dop());

        Assert.Single(rig.Http.Requests);   // the probe's GET only: the unit uses the held body
        var s = rig.Writers.Dop.Session;
        Assert.Equal(new[] { 24 }, s.BatchSizes);
        Assert.Equal("J", s.Parameter("@Source"));
        Assert.Equal(Kit.D("2026-12-16"), s.Parameter("@ScheduledDate"));
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 8, 25, 29, TimeSpan.FromHours(-6)), s.Parameter("@PublishedAt"));   // Central
        Assert.Equal(Res.DopETag, s.Parameter("@ETag"));   // quotes kept, verbatim
        Assert.Null(s.Parameter("@DashGasDay"));
        Assert.Null(s.Parameter("@DashMessage"));
        Assert.Equal(0m, s.ApplyRequest!.MaxDeleteFraction);
        Assert.All(s.Rows, r => Assert.Null(r[2]));
        Assert.Contains("a NEW version", outcome.Note);
    }

    [Fact]
    public async Task A_known_version_reports_timestamps_only()
    {
        var (_, outcome) = await ReadJson(() => Res.Dop(), w => w.Apply = (_, _) => new StagedScopeApplyResult(0, 1, 0));
        Assert.Contains("a known version (timestamps only)", outcome.Note);
        Assert.Equal(1, outcome.Applied.Changed);
    }

    [Fact]
    public async Task A_publication_without_Last_Modified_applies_a_NULL_PublishedAt()
    {
        var (rig, _) = await ReadJson(() => Res.Dop(noLastModified: true));
        Assert.Null(rig.Writers.Dop.Session.Parameter("@PublishedAt"));
    }

    [Fact]
    public async Task A_non_JSON_200_or_a_stale_plan_fails_with_nothing_staged()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Dop, () => Res.Dop(Encoding.UTF8.GetBytes("<html>maintenance</html>")));
        var probe = await rig.Probe().ProbeAsync(Ct);
        var reader = rig.Dop();
        var html = await Assert.ThrowsAsync<TCEnergyUnitException>(() =>
            reader.ReadJsonAsync(TCEnergyWorkUnitProvider.BuildDop(probe, Kit.RunId)!, rig.Run(Start), Ct));
        Assert.Contains("not JSON", html.Message);
        Assert.Empty(rig.Writers.Dop.Sessions);

        var stale = await Assert.ThrowsAsync<TCEnergyUnitException>(() =>
            reader.ReadJsonAsync(TCEnergyWorkUnitProvider.BuildDop(probe with { Response = probe.Response! with { Body = DopBody } }, Kit.RunId)!,
                rig.Run(new DateTime(2026, 12, 30, 9, 5, 0)), Ct));
        Assert.Contains("Nothing was applied (drift)", stale.Message);
        Assert.Empty(rig.Writers.Dop.Sessions);
    }

    [Fact]
    public async Task An_ETag_longer_than_VARCHAR_100_fails_instead_of_truncating()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Dop, () => Res.Dop(etag: "\"" + new string('e', 120) + "\""));
        var probe = await rig.Probe().ProbeAsync(Ct);
        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() =>
            rig.Dop().ReadJsonAsync(TCEnergyWorkUnitProvider.BuildDop(probe, Kit.RunId)!, rig.Run(Start), Ct));
        Assert.Contains("VARCHAR(100)", ex.Message);
    }

    [Fact]
    public async Task The_history_unit_stages_every_row_in_batches_and_applies_once_with_the_files_window()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.DopHistory, () => Res.History());

        var outcome = await rig.Dop().ReadHistoryAsync(Rig.Unit(TCEnergyEndpoints.DopHistory, TCEnergyUnitKind.DopHistory), rig.Run(Start), Ct);

        var s = rig.Writers.Dop.Session;
        Assert.Equal(new[] { 10_000, 10_000, 10_000, 10_000, 10_000, 10_000, 5_064 }, s.BatchSizes);   // 2,711 x 24 = 65,064
        Assert.Equal(1, s.ApplyCalls);
        Assert.Equal("H", s.Parameter("@Source"));
        Assert.Equal(Kit.D("2019-10-24"), s.Parameter("@WindowFrom"));
        Assert.Equal(Kit.D("2026-12-15"), s.Parameter("@WindowTo"));
        Assert.Equal(0m, s.ApplyRequest!.MaxDeleteFraction);   // never deletes
        Assert.Equal(65_064, outcome.RowsStaged);
        Assert.All(s.Rows, r => Assert.IsType<short>(r[2]));
        Assert.Contains($"{2711:N0} row(s)", outcome.Note);   // the note formats in the current culture
    }

    [Fact]
    public async Task The_history_unit_fails_on_a_status_or_a_malformed_file_with_nothing_staged()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.DopHistory, () => Res.Text(404, "gone"));
        await Assert.ThrowsAsync<TCEnergyEndpointStopException>(() =>
            rig.Dop().ReadHistoryAsync(Rig.Unit(TCEnergyEndpoints.DopHistory, TCEnergyUnitKind.DopHistory), rig.Run(Start), Ct));

        var rig2 = new Rig();
        rig2.Http.Route(Urls.DopHistory, () => Res.History(Encoding.UTF8.GetBytes("Date,Something\r\n\"2026-12-15\",\"1\"\r\n")));
        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() =>
            rig2.Dop().ReadHistoryAsync(Rig.Unit(TCEnergyEndpoints.DopHistory, TCEnergyUnitKind.DopHistory), rig2.Run(Start), Ct));
        Assert.Contains("Nothing was applied", ex.Message);
        Assert.Empty(rig2.Writers.Dop.Sessions);
    }
}
