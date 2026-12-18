using System.Text.RegularExpressions;
using Xunit;

namespace DataLoader.PGE.Tests;

/// <summary>
/// The archive TSV (design §7.3) on every saved probe body (2010, 2014, 2015–2026, DST weeks, 61-day ranges, the empty
/// beyond-horizon body), the token grammar, the storage section sequence, and the placeholder rules (§5.4) for actuals
/// AND forecasts, including the 12/16 verification bodies.
/// </summary>
public class PgeArchiveParserTests
{
    private static readonly PgeEndpoint Storage = PgeDescriptors.Storage;
    private static readonly PgeEndpoint Supply = PgeDescriptors.SupplyDemand;

    public static TheoryData<string> DataBodies
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var f in Directory.GetFiles(Kit.FixturePath("raw"), "*.txt").Concat(Directory.GetFiles(Kit.FixturePath("verify"), "*.txt")).OrderBy(x => x))
            {
                var text = File.ReadAllText(f);
                if (text.Length == 0 || text.StartsWith("<", StringComparison.Ordinal)) continue;   // the 0-byte and 301 bodies
                data.Add(Path.GetRelativePath(Kit.FixturePath(""), f).Replace('\\', '/'));
            }
            return data;
        }
    }

    private static PgeEndpoint EndpointOf(string file) => Path.GetFileName(file).StartsWith("stor", StringComparison.Ordinal) ? Storage : Supply;

    private static PgeArchive Parse(string text, PgeEndpoint? e = null) => PgeArchiveParser.Parse(text, e ?? Storage);

    // ---- every saved body ---------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(DataBodies))]
    public void Every_saved_archive_body_parses_against_the_seed(string file)
    {
        var e = EndpointOf(file);
        var archive = PgeArchiveParser.Parse(Kit.Text(file), e);
        var rows = PgeDescriptors.RowsOf(e).Count;

        Assert.Equal(archive.Dates.Count * rows, archive.Cells.Count);
        Assert.Equal(archive.Dates.OrderByDescending(d => d), archive.Dates);
        Assert.Equal(archive.Dates.Count, archive.Dates.Distinct().Count());
        for (var i = 1; i < archive.Dates.Count; i++)
            Assert.Equal(archive.Dates[i - 1].AddDays(-1), archive.Dates[i]);   // contiguous, newest first
        Assert.All(archive.Cells, c => Assert.False(c.IsPlaceholder));          // the parser never flags; the row builder does
        Assert.All(archive.Cells.Where(c => c.Value is null), c => Assert.Equal("N/A", c.RawToken));
        Assert.All(archive.Cells.Where(c => c.Value is null), c => Assert.Contains(c.RowOrdinal, new byte[] { 15, 16 }));
        Assert.All(archive.Cells, c => Assert.True(c.RawToken.Length <= PgeDescriptors.RawTokenMaxLength));
    }

    [Fact]
    public void The_beyond_horizon_body_has_an_empty_date_line_and_value_less_labels()
    {
        foreach (var f in new[] { "raw/stor_start_date_2026-12-21_end_date_2026-12-20.txt", "raw/stor_start_date_2026-12-25_end_date_2026-12-25.txt" })
        {
            var a = Parse(Kit.Text(f));
            Assert.True(a.IsEmpty);
            Assert.Empty(a.Cells);
        }
        Assert.True(Parse(Kit.Text("raw/supp_start_date_2026-12-21_end_date_2026-12-20.txt"), Supply).IsEmpty);
    }

    [Fact]
    public void Tokens_are_parsed_as_published_commas_minus_zero_decimals_and_N_A()
    {
        var stor = Parse(Kit.Text(Body.StorageVerify));
        var wg = stor.Cells.Single(c => c.GasDay == Kit.D("2026-12-16") && c.RowOrdinal == 14);
        Assert.Equal((38_147m, "38,147"), (wg.Value!.Value, wg.RawToken));
        var imb = stor.Cells.Single(c => c.GasDay == Kit.D("2026-12-15") && c.RowOrdinal == 13);
        Assert.Equal((1_308m, "1,308"), (imb.Value!.Value, imb.RawToken));

        var sd = Parse(Kit.Text(Body.SupplyVerify), Supply);
        Assert.Contains(sd.Cells, c => c.RowOrdinal == 4 && c.Value is { Scale: 1 });   // Composite Temperature, one decimal
        var minusZero = sd.Cells.First(c => c.RawToken == "-0");
        Assert.Equal(0m, minusZero.Value);
        Assert.Equal("0", minusZero.Value!.Value.ToString(Kit.Inv));   // never "-0"

        var old = Parse(Kit.Text("verify/stor_2014-12_31d.txt"));
        Assert.Equal(31, old.Dates.Count);
        Assert.All(old.Cells.Where(c => c.RowOrdinal is 15 or 16), c => Assert.Equal(("N/A", (decimal?)null), (c.RawToken, c.Value)));

        var plain = Parse(Kit.Text("raw/stor_start_date_2026-12-14.txt")).Cells.Single(c => c.GasDay == Kit.D("2026-12-15") && c.RowOrdinal == 2);
        Assert.Equal((215m, "215"), (plain.Value!.Value, plain.RawToken));
    }

    [Theory]
    [InlineData(4, "40038", 40038)]
    [InlineData(4, "1,309", 1309)]
    [InlineData(4, "-1,309", -1309)]
    [InlineData(4, "1,309,000", 1309000)]
    [InlineData(4, "-0", 0)]
    [InlineData(4, "48.3", 48.3)]          // temperature: the only decimal row
    [InlineData(4, "48.3125", 48.3125)]
    [InlineData(31, "-218", -218)]
    public void The_token_grammar_accepts(int ordinal, string token, double expected)
    {
        var e = Supply;
        var body = Body.For(e, Kit.D("2026-12-10"), Kit.D("2026-12-10"), (_, s) => s.Ordinal == ordinal ? token : Body.DefaultToken(Kit.D("2026-12-10"), s));
        var cell = PgeArchiveParser.Parse(body, e).Cells.Single(c => c.RowOrdinal == ordinal);
        Assert.Equal((decimal)expected, cell.Value);
        Assert.Equal(token, cell.RawToken);
    }

    [Theory]
    [InlineData("supplydemand", 5, "48.3", "decimal '48.3' on an integer row")]
    [InlineData("supplydemand", 4, "48.31255", "more than 4 decimals")]
    [InlineData("supplydemand", 5, "1,30", "outside the grammar")]
    [InlineData("supplydemand", 5, "1.309,5", "outside the grammar")]
    [InlineData("supplydemand", 5, "1 309", "outside the grammar")]
    [InlineData("supplydemand", 5, "+5", "outside the grammar")]
    [InlineData("supplydemand", 5, "abc", "outside the grammar")]
    [InlineData("supplydemand", 5, "n/a", "outside the grammar")]
    [InlineData("supplydemand", 5, "N/A", "N/A on a row that does not allow it")]
    [InlineData("storage", 14, "N/A", "N/A on a row that does not allow it")]
    [InlineData("storage", 13, "N/A", "N/A on a row that does not allow it")]
    [InlineData("supplydemand", 5, "12345678901234567", "longer than 16")]
    public void The_token_grammar_refuses(string endpoint, int ordinal, string token, string says)
    {
        var e = PgeDescriptors.Find(endpoint)!;
        var day = Kit.D("2026-12-10");
        var body = Body.For(e, day, day, (_, s) => s.Ordinal == ordinal ? token : Body.DefaultToken(day, s));
        var ex = Assert.Throws<PgeFormatException>(() => PgeArchiveParser.Parse(body, e));
        Assert.Contains(says, ex.Message);
    }

    [Fact]
    public void An_empty_token_inside_a_dated_body_fails()
    {
        var day = Kit.D("2026-12-10");
        var body = Body.For(Supply, day, day.AddDays(1), (d, s) => s.Ordinal == 7 && d == day ? "" : Body.DefaultToken(d, s));
        var ex = Assert.Throws<PgeFormatException>(() => PgeArchiveParser.Parse(body, Supply));
        Assert.Contains("outside the grammar", ex.Message);
    }

    [Fact]
    public void N_A_is_allowed_on_Base_and_Total_only()
    {
        var day = Kit.D("2026-08-20");
        var body = Body.For(Storage, day, day, (_, s) => s.Ordinal is 15 or 16 ? "N/A" : Body.DefaultToken(day, s));
        var a = Parse(body);
        Assert.Equal(new byte[] { 15, 16 }, a.Cells.Where(c => c.Value is null).Select(c => c.RowOrdinal));
    }

    // ---- shape -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("section order", "section header 'Withdrawal' where 'Injection' before row 1 was expected")]
    [InlineData("missing section", "is not under section 'Withdrawal'")]
    [InlineData("label", "is labelled 'Pipeline Balancing Withdrawal', expected 'Pipeline Balancing Injection'")]
    [InlineData("missing row", "15 data line(s), expected 16")]
    [InlineData("extra row", "more than 16 data lines")]
    [InlineData("value count", "holds 1 value(s) for 2 date(s)")]
    [InlineData("ascending dates", "not strictly descending")]
    [InlineData("bad date", "is not M/d/yyyy")]
    [InlineData("iso date", "is not M/d/yyyy")]
    public void A_storage_layout_change_fails(string change, string says)
    {
        var from = Kit.D("2026-12-09");
        var to = Kit.D("2026-12-10");
        var body = Body.For(Storage, from, to);
        var lines = body.Split('\n').ToList();
        body = change switch
        {
            "section order" => body.Replace("Injection\n", "Withdrawal\n", StringComparison.Ordinal),
            "missing section" => string.Join("\n", lines.Where(l => l != "Withdrawal")),
            "label" => Regex.Replace(body, "(?s)(Withdrawal\n.*?)Pipeline Balancing Injection", "$1Pipeline Balancing Withdrawal"),
            "missing row" => Regex.Replace(body, "PG&E Total Gas in Storage\t[^\n]*\n", ""),
            "extra row" => body.TrimEnd('\n') + "\nPG&E Extra Gas\t1\t2\t\n",
            "value count" => new Regex("^(Wild Goose\t[^\t\n]*\t)[^\t\n]*\t", RegexOptions.Multiline).Replace(body, "$1", 1),
            "ascending dates" => "12/9/2026\t12/10/2026\t\n" + string.Join("\n", lines.Skip(1)),
            "bad date" => "12/10/2026\t13/9/2026\t\n" + string.Join("\n", lines.Skip(1)),
            _ => "2026-12-10\t2026-12-09\t\n" + string.Join("\n", lines.Skip(1))
        };

        var ex = Assert.Throws<PgeFormatException>(() => Parse(body));
        Assert.Contains(says, ex.Message);
    }

    [Theory]
    [InlineData("header line", "S&D has no section header lines")]
    [InlineData("label", "is labelled 'Total System Demand', expected 'TOTAL SYSTEM DEMAND'")]
    [InlineData("missing row", "30 data line(s), expected 31")]
    public void A_supply_and_demand_layout_change_fails(string change, string says)
    {
        var day = Kit.D("2026-12-10");
        var body = Body.For(Supply, day, day);
        body = change switch
        {
            "header line" => body.Replace("On System Demand\t", "Demand\nOn System Demand\t", StringComparison.Ordinal),
            "label" => body.Replace("TOTAL SYSTEM DEMAND\t", "Total System Demand\t", StringComparison.Ordinal),
            _ => Regex.Replace(body, "TOTAL CUSTOMER IMBALANCE\t[^\n]*\n", "")
        };

        var ex = Assert.Throws<PgeFormatException>(() => PgeArchiveParser.Parse(body, Supply));
        Assert.Contains(says, ex.Message);
    }

    [Fact]
    public void A_storage_body_read_as_supply_and_demand_fails_and_vice_versa()
    {
        Assert.Throws<PgeFormatException>(() => PgeArchiveParser.Parse(Kit.Text(Body.StorageVerify), Supply));
        Assert.Throws<PgeFormatException>(() => PgeArchiveParser.Parse(Kit.Text(Body.SupplyVerify), Storage));
    }

    [Fact]
    public void CRLF_line_ends_and_trailing_blank_lines_are_tolerated()
    {
        var day = Kit.D("2026-12-10");
        var lf = Body.For(Storage, day, day);
        var crlf = lf.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n\r\n";
        Assert.Equal(Parse(lf).Cells, Parse(crlf).Cells);
        Assert.Throws<PgeFormatException>(() => Parse(string.Empty));
    }

    // ---- placeholders (§5.4) -------------------------------------------------------------------------------

    private static IReadOnlyList<PgeCell> Forecast(string text, PgeEndpoint e) => PgeRowBuilder.Forecast(e, PgeArchiveParser.Parse(text, e));
    private static IReadOnlyList<PgeCell> Actuals(string text, PgeEndpoint e) => PgeRowBuilder.Actuals(e, PgeArchiveParser.Parse(text, e));

    [Fact]
    public void On_the_12_16_verification_forecast_Imbalance_Working_and_Total_zeros_are_placeholders_and_Base_is_not()
    {
        // T..T+3 of the 21:07 PT read (12/19..12/16): the plan carries no inventory for D+1..D+3 and no Imbalance at all.
        var cells = Forecast(Body.KeepNewest(Kit.Text(Body.StorageVerify), 4), Storage);
        var flagged = cells.Where(c => c.IsPlaceholder).ToList();

        Assert.Equal(64, cells.Count);
        Assert.Equal(10, flagged.Count);
        Assert.Equal(4, flagged.Count(c => c.RowOrdinal == 13));                                    // Imbalance, every day
        Assert.Equal(new[] { "2026-12-17", "2026-12-18", "2026-12-19" }.Select(Kit.D),
            flagged.Where(c => c.RowOrdinal == 14).Select(c => c.GasDay).OrderBy(d => d));            // Working, D+1..D+3
        Assert.Equal(3, flagged.Count(c => c.RowOrdinal == 16));                                    // Total, D+1..D+3
        Assert.All(flagged, c => Assert.Equal(0m, c.Value));                                        // stored as published
        Assert.DoesNotContain(flagged, c => c.RowOrdinal == 15);                                    // Base is never a placeholder
        Assert.False(cells.Single(c => c.RowOrdinal == 14 && c.GasDay == Kit.D("2026-12-16")).IsPlaceholder);   // D's 38,147 is real
        Assert.DoesNotContain(flagged, c => c.RowOrdinal <= 12);                                    // flows: zeros are real (Lodi 0)
    }

    [Fact]
    public void The_same_rule_holds_on_the_4_column_forecast_captured_at_13_39_PT()
    {
        var cells = Forecast(Kit.Text("raw/stor_start_date_2026-12-19_end_date_2026-12-16.txt"), Storage);
        Assert.Equal(10, cells.Count(c => c.IsPlaceholder));
        Assert.Equal(38_163m, cells.Single(c => c.RowOrdinal == 14 && c.GasDay == Kit.D("2026-12-16")).Value);
    }

    [Fact]
    public void No_supply_and_demand_forecast_cell_is_ever_a_placeholder()
    {
        var cells = Forecast(Body.KeepNewest(Kit.Text(Body.SupplyVerify), 4), Supply);
        Assert.Equal(124, cells.Count);
        Assert.Contains(cells, c => c.Value == 0m);   // Wild Goose Storage demand 0, -0 supplies: real zeros
        Assert.DoesNotContain(cells, c => c.IsPlaceholder);
    }

    [Fact]
    public void Actual_storage_Working_0_flags_Working_and_Total_and_nothing_else()
    {
        // Read as actuals, the verification body's 12/17..12/19 columns have Working 0 (not yet published).
        var cells = Actuals(Kit.Text(Body.StorageVerify), Storage);
        var flagged = cells.Where(c => c.IsPlaceholder).ToList();
        Assert.Equal(6, flagged.Count);
        Assert.All(flagged, c => Assert.Contains(c.RowOrdinal, new byte[] { 14, 16 }));
        Assert.All(flagged, c => Assert.True(c.GasDay >= Kit.D("2026-12-17")));
        Assert.DoesNotContain(cells, c => c.RowOrdinal == 13 && c.IsPlaceholder);   // actual Imbalance 0 is a real zero
    }

    [Fact]
    public void An_actual_storage_column_zero_except_Base_is_wholly_unpublished()
    {
        var day = Kit.D("2026-12-12");
        var body = Body.For(Storage, day.AddDays(-1), day, (d, s) => d == day && s.Ordinal != 15 ? "0" : Body.DefaultToken(d, s));
        var cells = Actuals(body, Storage);

        Assert.All(cells.Where(c => c.GasDay == day), c => Assert.True(c.IsPlaceholder));      // all 16 cells, Base included
        Assert.All(cells.Where(c => c.GasDay != day), c => Assert.False(c.IsPlaceholder));
    }

    [Fact]
    public void The_2026_08_23_shape_an_all_zero_supply_and_demand_column_is_wholly_unpublished()
    {
        var day = Kit.D("2026-08-23");
        var body = Body.For(Supply, day.AddDays(-1), day.AddDays(1), (d, s) => d == day ? (s.Ordinal % 2 == 0 ? "-0" : "0") : Body.DefaultToken(d, s));
        var cells = Actuals(body, Supply);

        Assert.Equal(31, cells.Count(c => c.IsPlaceholder));
        Assert.All(cells.Where(c => c.IsPlaceholder), c => Assert.Equal(day, c.GasDay));

        var oneReal = Body.For(Supply, day, day, (_, s) => s.Ordinal == 4 ? "48.3" : "0");
        Assert.DoesNotContain(Actuals(oneReal, Supply), c => c.IsPlaceholder);   // one real value: every other 0 is real
    }

    [Fact]
    public void The_2010_storage_days_with_Working_0_flag_Working_and_the_N_A_Total()
    {
        var cells = Actuals(Kit.Text("verify/stor_2010-01-01_03.txt"), Storage);
        var flagged = cells.Where(c => c.IsPlaceholder).ToList();
        Assert.Equal(6, flagged.Count);
        Assert.Equal(new byte[] { 14, 16 }, flagged.Select(c => c.RowOrdinal).Distinct().OrderBy(o => o));
        Assert.All(flagged.Where(c => c.RowOrdinal == 16), c => Assert.Equal(("N/A", (decimal?)null), (c.RawToken, c.Value)));
    }

    [Fact]
    public void Real_supply_and_demand_actuals_from_2010_and_2014_have_no_placeholder()
    {
        Assert.DoesNotContain(Actuals(Kit.Text("verify/sd_2010-01-01_03.txt"), Supply), c => c.IsPlaceholder);
        Assert.DoesNotContain(Actuals(Kit.Text("verify/sd_2014-12_31d.txt"), Supply), c => c.IsPlaceholder);
        Assert.DoesNotContain(Actuals(Kit.Text("verify/stor_2014-12_31d.txt"), Storage), c => c.IsPlaceholder);
    }

    // ---- the forecast content hash (§7.3) ------------------------------------------------------------------

    [Fact]
    public void The_hash_covers_published_values_including_placeholder_zeros_but_not_the_flag_or_the_token_form()
    {
        var day = Kit.D("2026-12-16");
        var text = Body.KeepNewest(Kit.Text(Body.StorageVerify), 4);
        var cells = Forecast(text, Storage);
        var hash = PgeRowBuilder.ContentHash(cells);

        Assert.Equal(32, hash.Length);
        Assert.Equal(hash, PgeRowBuilder.ContentHash(cells.Reverse()));                                  // order independent
        Assert.Equal(hash, PgeRowBuilder.ContentHash(cells.Select(c => c with { IsPlaceholder = !c.IsPlaceholder })));   // flag not hashed
        Assert.Equal(hash, PgeRowBuilder.ContentHash(cells.Select(c => c with { RawToken = "x" })));    // "1,309" and "1309" are one value

        // A placeholder becoming a real value (Working on D+1) is a new version.
        var filled = cells.Select(c => c.RowOrdinal == 14 && c.GasDay == day.AddDays(1) ? c with { Value = 38_000m, IsPlaceholder = false } : c);
        Assert.NotEqual(hash, PgeRowBuilder.ContentHash(filled));

        // NULL (N/A) and 0 are different values; 48.3 and 48.30 are one.
        Assert.NotEqual(PgeRowBuilder.ContentHash(new[] { new PgeCell(day, 15, null, "N/A", false) }),
                        PgeRowBuilder.ContentHash(new[] { new PgeCell(day, 15, 0m, "0", false) }));
        Assert.Equal(PgeRowBuilder.ContentHash(new[] { new PgeCell(day, 4, 48.3m, "48.3", false) }),
                     PgeRowBuilder.ContentHash(new[] { new PgeCell(day, 4, 48.30m, "48.30", false) }));
    }

    [Fact]
    public void TVP_rows_carry_endpoint_issue_day_and_the_flag()
    {
        var c = new PgeCell(Kit.D("2026-12-17"), 14, 0m, "0", true);
        Assert.Equal(new object?[] { "storage", Kit.D("2026-12-17"), (byte)14, 0m, "0", true }, c.ToActualRow("storage"));
        Assert.Equal(new object?[] { "storage", Kit.D("2026-12-16"), Kit.D("2026-12-17"), (byte)14, 0m, "0", true }, c.ToForecastRow("storage", Kit.D("2026-12-16")));
    }
}
