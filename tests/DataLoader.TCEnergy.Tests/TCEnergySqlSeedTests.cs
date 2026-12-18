using System.Text.RegularExpressions;
using Xunit;

namespace DataLoader.TCEnergy.Tests;

/// <summary>
/// The reference seeds in <c>sql/TCEnergy/001</c> that the applies check staged rows against, and the
/// DOP apply's preconditions mirrored on the rows the C# actually stages (design §3.3, §7.4, §8.1, §12
/// "Signs"). A drift between the C# catalog and a seed would otherwise surface only as a 51602 on the
/// server.
/// </summary>
public class TCEnergySqlSeedTests
{
    private static string Database => SqlScript.Read("001_CreateTCEnergyDatabase.sql");

    private static string MergeValues(string table)
    {
        var m = Regex.Match(SqlScript.StripComments(Database),
            $@"MERGE\s+INTO\s+{Regex.Escape(table)}\s+AS\s+t\s+USING\s*\(\s*VALUES\s*(?<v>.*?)\)\s*AS\s+s\s*\(", RegexOptions.Singleline);
        Assert.True(m.Success, $"no MERGE seed for {table}");
        return m.Groups["v"].Value;
    }

    private sealed record FieldSeed(string Field, bool IsRequired, bool InEightProrated, string? MakoCategory, string? GpMmcfLabel, int? GpMmcfScale, int SortOrder);

    private static IReadOnlyList<FieldSeed> Fields() =>
        Regex.Matches(MergeValues("arm.GdsrField"),
                @"\('(?<f>\w+)',\s*'[^']*',\s*[01],\s*(?<req>[01]),\s*(?<ep>[01]),\s*(?<mako>NULL|'[^']*'),\s*(?<label>NULL|'[^']*'),\s*(?<scale>NULL|[01]),\s*(?:NULL|'\d{8}'),\s*(?<sort>\d+)\)")
            .Select(m => new FieldSeed(
                m.Groups["f"].Value,
                m.Groups["req"].Value == "1",
                m.Groups["ep"].Value == "1",
                Text(m.Groups["mako"].Value),
                Text(m.Groups["label"].Value),
                m.Groups["scale"].Value == "NULL" ? null : int.Parse(m.Groups["scale"].Value),
                int.Parse(m.Groups["sort"].Value)))
            .ToList();

    private static string? Text(string sql) => sql == "NULL" ? null : sql[1..^1];

    private static IReadOnlyDictionary<(string Source, string Field), int?> Signs() =>
        Regex.Matches(MergeValues("arm.GdsrFieldSign"), @"\('(?<s>Json|Html)',\s*'(?<f>\w+)',\s*(?<v>-1|1|NULL)\)")
            .ToDictionary(m => (m.Groups["s"].Value, m.Groups["f"].Value),
                m => m.Groups["v"].Value == "NULL" ? (int?)null : int.Parse(m.Groups["v"].Value));

    // ---- arm.GdsrField = the C# catalog --------------------------------------------------------------

    [Fact]
    public void The_GdsrField_seed_is_the_C_sharp_catalog_in_order_and_every_field_is_required()
    {
        var seed = Fields().OrderBy(f => f.SortOrder).ToList();

        Assert.Equal(TCEnergyEndpoints.GdsrFields.Select(f => f.Field), seed.Select(f => f.Field));
        Assert.Equal(TCEnergyEndpoints.GdsrFields.Select(f => f.InEightProrated), seed.Select(f => f.InEightProrated));
        Assert.Equal(Enumerable.Range(1, 24), seed.Select(f => f.SortOrder));
        Assert.All(seed, f => Assert.True(f.IsRequired, $"{f.Field}: the C# always stages it, so the apply may require it"));
    }

    [Fact]
    public void The_GdsrField_seed_maps_to_the_verified_Mako_strings()
    {
        var seed = Fields();

        // §13a item 1: the 23 PascalCase #16 categories (linepackChange has none).
        Assert.Equal(new[]
            {
                "AlbertaBorder", "EmpressBorder", "EndDayLinepack", "FieldReceipts", "GordondaleBorder", "GroundBirchEast",
                "Intraprovincial", "LinepackRateOfChange", "LinepackTarget", "McneilBorder", "NetStorage", "OtherBorders",
                "StorageDeliveries", "StorageReceipts", "ToleranceMax", "ToleranceMin", "TotalDeliveries", "TotalExportDeliveries",
                "TotalOBAAccount", "TotalReceipts", "TotalSDAccount", "TotalStorageIntraprovincial", "WillowValley"
            },
            seed.Where(f => f.MakoCategory is not null).Select(f => f.MakoCategory!).OrderBy(x => x, StringComparer.Ordinal));
        Assert.Null(seed.Single(f => f.Field == "linepackChange").MakoCategory);

        // §13a item 1: the 21 #23 VolumeSummary labels, verbatim; SD/OBA in TJ (scale 1), the rest MMcf (scale 0).
        Assert.Equal(new[]
            {
                "***NGTL Field Receipts", "**Total Net Storage", "*OTHER BORDERS", "ALBERTA-B.C. BDR", "EMPRESS BORDER", "End of Day Linepack",
                "GORDONDALE BORDER", "GROUNDBIRCH EAST", "Intraprovincial", "Linepack Change (Last 24 hours)", "Linepack Rate of Change",
                "Linepack Target", "MCNEILL BORDER", "Total NGTL Deliveries", "Total NGTL Receipts", "Total OBA Account (TJ)",
                "Total SD Account (TJ)", "Total Storage + Intraprovincial", "Total Storage Deliveries", "Total Storage Receipts",
                "WILLOW VALLEY INTERCONNECT"
            },
            seed.Where(f => f.GpMmcfLabel is not null).Select(f => f.GpMmcfLabel!).OrderBy(x => x, StringComparer.Ordinal));
        Assert.All(seed.Where(f => f.GpMmcfLabel is not null),
            f => Assert.Equal(f.Field is "totalSDAccount" or "totalOBAAccount" ? 1 : 0, f.GpMmcfScale));
        Assert.Equal(new[] { "toleranceMax", "toleranceMin", "totalExportDeliveries" },
            seed.Where(f => f.GpMmcfLabel is null).Select(f => f.Field).OrderBy(x => x, StringComparer.Ordinal));   // TC7: never in #23
    }

    // ---- arm.GdsrFieldSign (§3.3) -------------------------------------------------------------------------

    [Fact]
    public void Every_field_has_a_Json_factor_and_every_HTML_labelled_field_an_Html_factor()
    {
        var signs = Signs();
        var fields = Fields();

        Assert.Equal(fields.Select(f => f.Field).OrderBy(x => x), signs.Keys.Where(k => k.Source == "Json").Select(k => k.Field).OrderBy(x => x));
        Assert.Equal(fields.Where(f => f.GpMmcfLabel is not null).Select(f => f.Field).OrderBy(x => x),
            signs.Keys.Where(k => k.Source == "Html").Select(k => k.Field).OrderBy(x => x));
    }

    [Theory]
    [InlineData("empressBorder", -1, -1)]
    [InlineData("mcneilBorder", -1, -1)]
    [InlineData("albertaBorder", -1, -1)]
    [InlineData("otherBorders", -1, -1)]
    [InlineData("intraprovincial", -1, -1)]
    [InlineData("totalStorageIntraprovincial", -1, -1)]
    [InlineData("totalDeliveries", -1, -1)]
    [InlineData("storageDeliveries", -1, -1)]
    [InlineData("groundBirchEast", -1, -1)]
    [InlineData("gordondaleBorder", -1, -1)]
    [InlineData("netStorage", -1, -1)]
    [InlineData("storageReceipts", 1, -1)]          // flips in the HTML, not in the JSON (§13a item 2)
    [InlineData("fieldReceipts", 1, 1)]
    [InlineData("totalReceipts", 1, 1)]
    [InlineData("endDayLinepack", 1, 1)]
    [InlineData("linepackTarget", 1, 1)]
    [InlineData("linepackChange", 1, 1)]
    [InlineData("linepackRateOfChange", 1, 1)]
    [InlineData("willowValley", null, null)]        // TC11: cannot classify
    [InlineData("totalSDAccount", null, null)]
    [InlineData("totalOBAAccount", null, null)]
    public void The_sign_factors_are_the_design_table(string field, int? json, int? html)
    {
        var signs = Signs();
        Assert.Equal(json, signs[("Json", field)]);
        Assert.Equal(html, signs[("Html", field)]);
    }

    [Fact]
    public void The_JSON_only_fields_have_their_factor_and_no_HTML_row()
    {
        var signs = Signs();
        Assert.Equal(-1, signs[("Json", "totalExportDeliveries")]);
        Assert.Equal(1, signs[("Json", "toleranceMin")]);
        Assert.Equal(1, signs[("Json", "toleranceMax")]);
        Assert.False(signs.ContainsKey(("Html", "totalExportDeliveries")));
    }

    [Fact]
    public void The_old_era_Json_to_Html_conversion_negates_storageReceipts_only_and_each_flip_list_has_12_entries()
    {
        var signs = Signs();
        var negated = signs.Keys.Where(k => k.Source == "Json")
            .Where(k => signs.TryGetValue(("Html", k.Field), out var h) && signs[k] is { } j && h is { } hv && j * hv == -1)
            .Select(k => k.Field);
        Assert.Equal(new[] { "storageReceipts" }, negated);

        Assert.Equal(12, signs.Count(kv => kv.Key.Source == "Json" && kv.Value == -1));
        Assert.Equal(12, signs.Count(kv => kv.Key.Source == "Html" && kv.Value == -1));
    }

    // ---- arm.DopArea = the C# areas ---------------------------------------------------------------------

    [Fact]
    public void The_DopArea_seed_is_the_C_sharp_area_list_and_neda_displays_as_OSDA()
    {
        var seed = Regex.Matches(MergeValues("arm.DopArea"), @"\('(?<a>\w+)',\s*'(?<label>[^']*)',\s*'(?<mako>\w+)',\s*(?<sort>\d+)\)")
            .OrderBy(m => int.Parse(m.Groups["sort"].Value))
            .ToList();

        Assert.Equal(TCEnergyEndpoints.DopAreas.Select(a => a.Area), seed.Select(m => m.Groups["a"].Value));
        Assert.Equal("OSDA", seed.Single(m => m.Groups["a"].Value == "neda").Groups["label"].Value);
        Assert.Equal("Neda", seed.Single(m => m.Groups["a"].Value == "neda").Groups["mako"].Value);   // Mako keeps the Neda* columns (L24-4)
        Assert.Contains("Metric NOT IN ('CGD', 'CGDFT', 'CGDIT', 'NGD')", SqlScript.ProcedureBody(SqlScript.Procedures, "arm.usp_Apply_DopValue"));
        Assert.Equal(new[] { "CGD", "CGDFT", "CGDIT", "NGD" }, TCEnergyEndpoints.DopMetrics);
    }

    // ---- the DOP apply's preconditions, on the rows the C# stages ----------------------------------------

    [Fact]
    public void The_staged_history_file_meets_the_H_preconditions_of_usp_Apply_DopValue()
    {
        var body = SqlScript.ProcedureBody(SqlScript.Procedures, "arm.usp_Apply_DopValue");
        Assert.Matches(@"GROUP BY s\.ScheduledDate, s\.HistoryOrdinal\s+HAVING COUNT\(\*\) <> 24\s+OR COUNT\(DISTINCT s\.ContentHash\) <> 1", body);

        var file = DopParser.ParseHistory(Kit.Fixture(Res.HistoryFile), Kit.D("2026-12-16"));
        var rows = file.Versions.SelectMany(v => v.ToTvpRows()).ToList();

        // Every (ScheduledDate, HistoryOrdinal) file row is 24 values of one content hash, ordinal >= 1, inside the window.
        Assert.All(rows.GroupBy(r => ((DateTime)r[0]!, (short)r[2]!)), g =>
        {
            Assert.Equal(24, g.Count());
            Assert.Single(g.Select(r => Convert.ToHexString((byte[])r[1]!)).Distinct());
            Assert.True(g.Key.Item2 >= 1);
        });
        Assert.All(rows, r => Assert.InRange((DateTime)r[0]!, file.WindowFrom, file.WindowTo));

        // One content hash never carries two canonical texts for one (area, metric).
        Assert.All(rows.GroupBy(r => ((DateTime)r[0]!, Convert.ToHexString((byte[])r[1]!), (string)r[3]!, (string)r[4]!)),
            g => Assert.Single(g.Select(r => (string)r[6]!).Distinct(StringComparer.Ordinal)));

        // A repeated identical content (2026-12-14 twice; 2026-06-01 respaced) is still one (date, hash) group.
        Assert.Equal(48, rows.Count(r => (DateTime)r[0]! == Kit.D("2026-12-14")));
        Assert.Single(rows.Where(r => (DateTime)r[0]! == Kit.D("2026-12-14")).Select(r => Convert.ToHexString((byte[])r[1]!)).Distinct());
    }

    [Fact]
    public void The_staged_JSON_meets_the_J_preconditions_of_usp_Apply_DopValue()
    {
        var stage = SqlScript.ProcedureBody(SqlScript.Procedures, "arm.usp_Stage_DopValue");
        Assert.Contains("ISNULL(r.HistoryOrdinal, 0)", stage);   // the JSON's NULL ordinal is stored as 0 ...
        var apply = SqlScript.ProcedureBody(SqlScript.Procedures, "arm.usp_Apply_DopValue");
        Assert.Contains("s.HistoryOrdinal <> 0", apply);          // ... which is what the J check requires

        var v = DopParser.ParseJson(Kit.Fixture("dop/dop_norn.json"), Kit.D("2026-12-16"), out _, out _);
        var rows = v.ToTvpRows().ToList();
        Assert.Equal(24, rows.Count);
        Assert.All(rows, r => Assert.Null(r[2]));
        Assert.Single(rows.Select(r => Convert.ToHexString((byte[])r[1]!)).Distinct());
        Assert.All(rows, r => Assert.Equal(v.ScheduledDate, r[0]));
        Assert.Equal(TCEnergyEndpoints.DopCells.Select(c => (c.Area.Area, c.Metric)), rows.Select(r => ((string)r[3]!, (string)r[4]!)));
    }
}
