using System.Data;
using System.Text;
using System.Text.Json;
using Xunit;

namespace DataLoader.Eurostat.Tests;

/// <summary>
/// JSON-stat decoding (design §3.3, §3.5 checks 1-8, §7.3; API §3): pass 1 in any root order, pass 2 over a
/// sparse <c>value</c>, the <c>status</c> map, status-only cells, codes vs labels, periods and every
/// field limit. Uses the saved live bodies where a real shape matters.
/// </summary>
public class EurostatDecodingTests
{
    /// <summary>Pass 1 + layout + pass 2, exactly as the reader runs them (batch size configurable).</summary>
    private static (EurostatReleaseLayout Layout, List<object?[]> Rows, EurostatRowBuilder Builder) Decode(
        EurostatDatasetDescriptor dataset, ReadOnlyMemory<byte> body, EurostatProbeResult probe, int batch = 1000)
    {
        var layout = EurostatReleaseLayout.Create(dataset, JsonStatDecoder.ReadStructure(body), probe);
        var builder = new EurostatRowBuilder(layout);
        var cursor = new JsonStatCellReader(body);
        var cells = new JsonStatCell[batch];
        var rows = new List<object?[]>();
        int n;
        while ((n = cursor.Read(cells)) > 0)
            for (var i = 0; i < n; i++) rows.Add(builder.BuildValued(cells[i]));
        rows.AddRange(builder.BuildStatusOnly());
        return (layout, rows, builder);
    }

    private static (EurostatReleaseLayout Layout, List<object?[]> Rows, EurostatRowBuilder Builder) Decode(JsonStat body, int batch = 1000) =>
        Decode(body.Dataset, Encoding.UTF8.GetBytes(body.Build()), body.Probe(), batch);

    private static EurostatUnitException Refused(JsonStat body, EurostatProbeResult? probe = null) =>
        Assert.Throws<EurostatUnitException>(() => Decode(body.Dataset, Encoding.UTF8.GetBytes(body.Build()), probe ?? body.Probe()));

    private static object?[] Row(string freq, string unit, string indic, string geo, DateTime period, decimal? value) =>
        new object?[] { freq, unit, indic, geo, period, value, null, null };

    // ---- the real nrg_chdd_m body: 34,224 values, row-major with time fastest -----------------------

    [Fact]
    public void Real_chdd_body_decodes_row_major_with_time_fastest()
    {
        var body = TestSupport.Fixture("full_nrg_chdd_m.json");
        var probe = EurostatDataflowParser.Parse("nrg_chdd_m", TestSupport.Fixture("dataflow/nrg_chdd_m.xml"));
        var (layout, rows, builder) = Decode(EurostatDescriptors.ChddM, body, probe);

        Assert.Equal(new long[] { 1, 1, 2, 31, 552 }, layout.Sizes);
        Assert.Equal(new long[] { 34224, 34224, 17112, 552, 1 }, layout.Multipliers);
        Assert.Equal(34_224, builder.ValuedRows);
        Assert.Equal(0, builder.StatusOnlyRows);
        Assert.Equal(new DateTime(1980, 1, 1), layout.PeriodOldest);
        Assert.Equal(new DateTime(2025, 12, 1), layout.PeriodLatest);

        // The flat indices 0, 551, 552, 17112, 28152 and 34223, decoded by hand from the fixture's index maps.
        var byKey = rows.ToDictionary(r => $"{r[2]}|{r[3]}|{(DateTime)r[4]!:yyyy-MM}");
        Assert.Equal(635.11m, byKey["HDD|EU27_2020|1980-01"][5]);                 // 0
        Assert.Equal(437.61m, byKey["HDD|EU27_2020|2025-12"][5]);                 // 551: last period of the first series
        Assert.Equal(549.47m, byKey["HDD|BE|1980-01"][5]);                        // 552: the next geo
        Assert.Equal(0.00m, byKey["CDD|EU27_2020|1980-01"][5]);                   // 17112: the next indic_nrg
        Assert.Equal(0.00m, byKey["CDD|AT|1980-01"][5]);                          // 28152 (the body's FIRST entry)
        Assert.Equal(0.00m, byKey["CDD|UK|2025-12"][5]);                          // 34223: the last cell
        Assert.All(rows, r => Assert.Equal("M", r[0]));
        Assert.All(rows, r => Assert.Equal("NR", r[1]));
        Assert.Equal(34_224, byKey.Count);                                         // one row per natural key
    }

    [Fact]
    public void Real_values_keep_their_json_text_scale_and_never_pass_through_double()
    {
        var body = TestSupport.Fixture("full_nrg_chdd_m.json");
        var probe = EurostatDataflowParser.Parse("nrg_chdd_m", TestSupport.Fixture("dataflow/nrg_chdd_m.xml"));
        var rows = Decode(EurostatDescriptors.ChddM, body, probe).Rows;

        Assert.All(rows, r => Assert.Equal(2, ((decimal)r[5]!).Scale));   // chdd publishes 2 decimals, zeros included
    }

    [Fact]
    public void Batching_never_changes_the_cells()
    {
        var body = TestSupport.Fixture("full_nrg_chdd_m.json");
        var probe = EurostatDataflowParser.Parse("nrg_chdd_m", TestSupport.Fixture("dataflow/nrg_chdd_m.xml"));
        static string Render(object?[] r) => string.Join("|", r.Select(v => v is DateTime d ? d.ToString("yyyy-MM") : v?.ToString() ?? "null"));

        var whole = Decode(EurostatDescriptors.ChddM, body, probe, batch: 50_000).Rows.Select(Render).ToList();
        var odd = Decode(EurostatDescriptors.ChddM, body, probe, batch: 7).Rows.Select(Render).ToList();

        Assert.Equal(whole, odd);
    }

    [Fact]
    public void Real_chdd_codes_carry_labels_positions_and_never_time()
    {
        var body = TestSupport.Fixture("full_nrg_chdd_m.json");
        var probe = EurostatDataflowParser.Parse("nrg_chdd_m", TestSupport.Fixture("dataflow/nrg_chdd_m.xml"));
        var layout = Decode(EurostatDescriptors.ChddM, body, probe).Layout;

        var codes = layout.CodesTable.Rows.Cast<DataRow>()
            .ToDictionary(r => $"{r["DimensionId"]}|{r["Code"]}", r => ((string)r["LabelEn"], (int)r["Position"]));
        Assert.Equal(35, codes.Count);
        Assert.Equal(("Monthly", 0), codes["freq|M"]);
        Assert.Equal(("Heating degree days", 0), codes["indic_nrg|HDD"]);
        Assert.Equal(("Cooling degree days", 1), codes["indic_nrg|CDD"]);
        Assert.Equal(("European Union - 27 countries (from 2020)", 0), codes["geo|EU27_2020"]);
        Assert.Equal(("United Kingdom", 30), codes["geo|UK"]);
        Assert.DoesNotContain(codes.Keys, k => k.StartsWith("time|", StringComparison.Ordinal));
        Assert.Equal(0, layout.StatusLabelsTable.Rows.Count);   // chdd has no extension.status
        Assert.Equal("Cooling and heating degree days by country - monthly data", layout.Title);
        Assert.Equal("27.0", layout.DsdVersion);
    }

    // ---- the real nrg_cb_gasm slice: flags and status-only cells -----------------------------------------

    [Fact]
    public void Real_cb_gasm_flags_split_and_status_only_cells_become_rows_with_a_null_value()
    {
        var bytes = TestSupport.Fixture("fallback/nrg_cb_gasm.json");
        var probe = EurostatDataflowParser.ParseFallback("nrg_cb_gasm", bytes, out _);
        var (layout, rows, builder) = Decode(EurostatDescriptors.CbGasm, bytes, probe);

        Assert.Equal(265, builder.ValuedRows);
        Assert.Equal(6, builder.StatusOnlyRows);   // flat 22, 63 (|C) and 919, 960, 1001, 1042 (m): in status, absent from value
        Assert.Equal(271, rows.Count);

        static string Key(object?[] r) => $"{r[1]}|{r[3]}|{r[4]}";
        var byKey = rows.ToDictionary(Key);
        var nov = new DateTime(2026, 11, 1);

        // 833 -> DL / MIO_M3 / IT, 7.365, "e"
        Assert.Equal(new object?[] { "M", "DL", "G3000", "MIO_M3", "IT", nov, 7.365m, "e", null }, byKey["DL|MIO_M3|IT"]);
        // 22 -> IPRD / MIO_M3 / PL, confidential: no value, no flag, ConfStatus C
        Assert.Equal(new object?[] { "M", "IPRD", "G3000", "MIO_M3", "PL", nov, null, null, "C" }, byKey["IPRD|MIO_M3|PL"]);
        // 1001 -> FLARE / MIO_M3 / LU, "m": no value, flag m
        Assert.Equal(new object?[] { "M", "FLARE", "G3000", "MIO_M3", "LU", nov, null, "m", null }, byKey["FLARE|MIO_M3|LU"]);

        var statusLabels = layout.StatusLabelsTable.Rows.Cast<DataRow>().ToDictionary(r => (string)r["Status"], r => (string)r["LabelEn"]);
        Assert.Equal("|confidential", statusLabels["|C"]);
        Assert.Equal("missing value; data cannot exist", statusLabels["m"]);
    }

    // ---- synthetic shapes ------------------------------------------------------------------------------

    [Fact]
    public void Root_properties_decode_in_any_order()
    {
        static string Render(object?[] r) => string.Join("|", r.Select(v => v?.ToString() ?? "null"));
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Status[1] = "p";
        body.Values.Remove(2);
        body.Status[2] = "m";
        var first = Decode(body).Rows.Select(Render).ToList();

        body.RootOrder = new[] { "extension", "dimension", "status", "size", "id", "value", "updated", "class", "label", "source", "version" };
        var reordered = Decode(body).Rows.Select(Render).ToList();

        Assert.Equal(first, reordered);
        Assert.Equal(4, first.Count);
    }

    [Fact]
    public void Array_forms_of_value_status_and_index_decode_like_the_object_forms()
    {
        static string Render(object?[] r) => string.Join("|", r.Select(v => v?.ToString() ?? "null"));
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Values.Remove(1);
        body.Status[1] = "|C";
        body.Status[3] = "bp";
        var objectForm = Decode(body).Rows.Select(Render).OrderBy(x => x).ToList();

        body.ValueAsArray = true;
        body.StatusAsArray = true;
        body.IndexAsArray = true;
        var arrayForm = Decode(body).Rows.Select(Render).OrderBy(x => x).ToList();

        Assert.Equal(objectForm, arrayForm);
    }

    [Fact]
    public void Status_only_cells_follow_the_valued_cells_in_flat_index_order()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);   // 4 cells: AT/2026-01, AT/2026-02, BE/2026-01, BE/2026-02
        body.Values.Remove(0);
        body.Values.Remove(2);
        body.Status[2] = "m";
        body.Status[0] = "|C";
        var rows = Decode(body).Rows;

        static string Cell(object?[] r) => $"{r[3]} {(DateTime)r[4]!:yyyy-MM}";
        Assert.Equal(new[] { "AT 2026-02", "BE 2026-02" }, rows.Take(2).Select(Cell).OrderBy(x => x));
        Assert.All(rows.Take(2), r => Assert.NotNull(r[5]));
        Assert.Equal(new[] { "AT 2026-01", "BE 2026-01" }, rows.Skip(2).Select(Cell));   // flat 0 then 2
        Assert.All(rows.Skip(2), r => Assert.Null(r[5]));
    }

    [Fact]
    public void A_single_category_dimension_may_omit_its_index()
    {
        var json = new JsonStat(EurostatDescriptors.CbPem).Build()
            .Replace("\"index\":{\"M\":0},", string.Empty);
        Assert.DoesNotContain("\"M\":0", json);
        var probe = new JsonStat(EurostatDescriptors.CbPem).Probe();

        var rows = Decode(EurostatDescriptors.CbPem, Encoding.UTF8.GetBytes(json), probe).Rows;
        Assert.All(rows, r => Assert.Equal("M", r[0]));
    }

    [Theory]
    [InlineData("bp", "bp", null)]
    [InlineData("p", "p", null)]
    [InlineData("|C", null, "C")]
    [InlineData("p|C", "p", "C")]
    [InlineData("e|", "e", null)]
    [InlineData("", null, null)]
    [InlineData("abcdefghij", "abcdefghij", null)]   // 10: the widest flag accepted
    [InlineData("|ABCD", null, "ABCD")]              // 4: the widest confidentiality status accepted
    public void Status_strings_split_at_the_first_bar(string status, string? flag, string? conf)
    {
        Assert.Equal((flag, conf), EurostatReleaseLayout.SplitStatus(status, s => s));
    }

    [Theory]
    [InlineData("a|b|c")]
    [InlineData("abcdefghijk")]
    [InlineData("|ABCDE")]
    public void Status_strings_that_do_not_fit_fail(string status)
    {
        Assert.Throws<EurostatUnitException>(() => EurostatReleaseLayout.SplitStatus(status, s => s));
    }

    [Theory]
    [InlineData("2026-01", 2026, 1)]
    [InlineData("1980-12", 1980, 12)]
    [InlineData("2026-13", 0, 0)]
    [InlineData("2026-00", 0, 0)]
    [InlineData("2026M01", 0, 0)]
    [InlineData("2026-Q1", 0, 0)]
    [InlineData("2026-1", 0, 0)]
    [InlineData("2026", 0, 0)]
    [InlineData(" 2026-01", 0, 0)]
    [InlineData("0000-01", 0, 0)]
    public void Periods_are_YYYY_MM_only_and_map_to_the_first_of_the_month(string code, int year, int month)
    {
        var ok = EurostatTime.TryParsePeriod(code, out var period);
        Assert.Equal(year != 0, ok);
        if (ok) Assert.Equal(new DateTime(year, month, 1), period);
    }

    [Fact]
    public void A_non_monthly_time_code_fails_before_staging()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Codes["time"] = new List<string> { "2026-01", "2026Q1" };
        Assert.Contains("is not YYYY-MM", Refused(body).Message);
    }

    [Fact]
    public void A_repeated_period_fails()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Codes["time"] = new List<string> { "2026-01", "2026-01" };
        Assert.ThrowsAny<Exception>(() => Decode(body));
    }

    [Fact]
    public void A_gap_in_the_months_is_a_warning_not_a_failure()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Codes["time"] = new List<string> { "2026-01", "2026-04" };
        var layout = Decode(body).Layout;
        Assert.Contains(layout.Warnings, w => w.Contains("gaps"));
    }

    [Fact]
    public void Period_bounds_that_disagree_with_the_annotations_are_a_warning_only()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.ExtraAnnotations.Clear();
        var json = body.Build().Replace("{\"type\":\"OBS_PERIOD_OVERALL_LATEST\",\"title\":\"2026-02\"}",
            "{\"type\":\"OBS_PERIOD_OVERALL_LATEST\",\"title\":\"2026-03\"}");
        var layout = Decode(EurostatDescriptors.CbPem, Encoding.UTF8.GetBytes(json), body.Probe()).Layout;
        Assert.Contains(layout.Warnings, w => w.Contains("annotations say"));
    }

    // ---- check 2/3: structure ---------------------------------------------------------------------------

    [Fact]
    public void A_reordered_dimension_list_is_a_DSD_change_and_fails()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Ids = new List<string> { "freq", "unit", "siec", "geo", "time" };
        Assert.Contains("DSD change", Refused(body).Message);
    }

    [Fact]
    public void An_added_dimension_fails()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Ids = new List<string> { "freq", "siec", "unit", "geo", "partner", "time" };
        body.Codes["partner"] = new List<string> { "NO" };
        body.Dense();
        Assert.Contains("DSD change", Refused(body).Message);
    }

    [Fact]
    public void A_size_that_disagrees_with_the_categories_fails()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.SizeOverride = new Dictionary<string, long> { ["geo"] = 3 };
        Assert.Contains("categories but size", Refused(body).Message);
    }

    [Fact]
    public void A_category_index_that_is_not_a_bijection_fails()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        var json = body.Build().Replace("{\"AT\":0,\"BE\":1}", "{\"AT\":0,\"BE\":0}");
        Assert.Throws<EurostatUnitException>(() => Decode(EurostatDescriptors.CbPem, Encoding.UTF8.GetBytes(json), body.Probe()));

        json = body.Build().Replace("{\"AT\":0,\"BE\":1}", "{\"AT\":0,\"BE\":2}");
        Assert.Throws<EurostatUnitException>(() => Decode(EurostatDescriptors.CbPem, Encoding.UTF8.GetBytes(json), body.Probe()));
    }

    [Fact]
    public void A_foreign_dataset_body_fails()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem) { ExtensionId = "NRG_CB_GASM" };
        Assert.Contains("not 'nrg_cb_pem'", Refused(body).Message);
    }

    [Fact]
    public void A_body_that_is_not_a_dataset_fails()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem) { Class = "collection" };
        Assert.Contains("not a JSON-stat dataset", Refused(body).Message);
    }

    [Fact]
    public void A_duplicate_root_property_is_a_format_error_not_a_maintenance_page()
    {
        var json = "{\"class\":\"dataset\",\"class\":\"dataset\"}";
        Assert.Throws<JsonStatFormatException>(() => JsonStatDecoder.ReadStructure(Encoding.UTF8.GetBytes(json)));
        Assert.ThrowsAny<JsonException>(() => JsonStatDecoder.ReadStructure(Encoding.UTF8.GetBytes("{\"class\":\"data")));
    }

    [Fact]
    public void A_duplicated_annotation_in_the_payload_fails()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.ExtraAnnotations.Add("{\"type\":\"OBS_COUNT\",\"title\":\"4\"}");
        Assert.Contains("appears more than once", Refused(body).Message);
    }

    [Fact]
    public void A_freq_code_outside_the_allowed_set_fails()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Codes["freq"] = new List<string> { "Q" };
        Assert.Contains("freq code 'Q'", Refused(body).Message);
    }

    // ---- check 7: field limits ----------------------------------------------------------------------------

    [Theory]
    [InlineData("A T")]
    [InlineData("AT.1")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTU")]   // 21 characters
    [InlineData("É")]
    public void A_code_outside_the_SDMX_id_charset_or_over_20_characters_fails(string code)
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Codes["geo"] = new List<string> { "AT", code };
        Assert.Contains("is not an SDMX id", Refused(body).Message);
    }

    [Fact]
    public void Codes_of_20_characters_and_the_SDMX_punctuation_are_accepted()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Codes["geo"] = new List<string> { "ABCDEFGHIJKLMNOPQRST", "A_B-C@D$E" };
        Assert.Equal(4, Decode(body).Rows.Count);
    }

    [Fact]
    public void Codes_that_collide_case_insensitively_fail()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Codes["geo"] = new List<string> { "at", "AT" };
        Assert.Contains("case-insensitively", Refused(body).Message);
    }

    [Fact]
    public void A_label_over_150_characters_fails_and_150_passes()
    {
        var ok = new JsonStat(EurostatDescriptors.CbPem);
        ok.LabelOverrides["geo"] = new Dictionary<string, string> { ["AT"] = new string('x', 150) };
        Assert.Equal(4, Decode(ok).Rows.Count);

        var tooLong = new JsonStat(EurostatDescriptors.CbPem);
        tooLong.LabelOverrides["geo"] = new Dictionary<string, string> { ["AT"] = new string('x', 151) };
        Assert.Contains("151-character label", Refused(tooLong).Message);
    }

    [Fact]
    public void A_code_without_an_EN_label_fails()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.LabelOverrides["unit"] = new Dictionary<string, string> { ["MIO_M3"] = " " };
        Assert.Contains("has no EN label", Refused(body).Message);
    }

    [Theory]
    [InlineData("2430669.659", true)]            // the largest |v| measured (API §10)
    [InlineData("-12.5", true)]                  // negatives occur
    [InlineData("0.123456", true)]               // 6 decimals
    [InlineData("0.1000000", true)]              // trailing zeros past 6 dp lose nothing
    [InlineData("9999999999999.999999", true)]   // DECIMAL(19,6) max
    [InlineData("0.1234567", false)]             // 7 significant decimals would be rounded
    [InlineData("10000000000000", false)]        // 14 integer digits
    [InlineData("\"12\"", false)]                // a string is not a number
    public void Values_must_fit_DECIMAL_19_6_exactly(string jsonNumber, bool fits)
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Values[0] = jsonNumber;
        if (fits)
        {
            var rows = Decode(body).Rows;
            Assert.Contains(rows, r => (decimal?)r[5] == decimal.Parse(jsonNumber, System.Globalization.CultureInfo.InvariantCulture));
        }
        else
        {
            Assert.ThrowsAny<Exception>(() => Decode(body));
        }
    }

    [Fact]
    public void A_flat_index_outside_the_cube_or_repeated_fails()
    {
        var outside = new JsonStat(EurostatDescriptors.CbPem);
        outside.Values[4] = "1";   // the cube has 4 cells: 0..3
        Assert.Contains("outside the cube", Assert.Throws<EurostatUnitException>(() => Decode(outside)).Message);

        var json = new JsonStat(EurostatDescriptors.CbPem).Build().Replace("\"0\":1.5", "\"0\":1.5,\"0\":9");
        var probe = new JsonStat(EurostatDescriptors.CbPem).Probe();
        var ex = Assert.Throws<EurostatUnitException>(() => Decode(EurostatDescriptors.CbPem, Encoding.UTF8.GetBytes(json), probe));
        Assert.Contains("appears twice", ex.Message);

        var status = new JsonStat(EurostatDescriptors.CbPem);
        status.Status[9] = "p";
        Assert.Contains("outside the cube", Refused(status).Message);
    }

    [Fact]
    public void A_status_only_cell_with_an_empty_status_fails()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.Values.Remove(0);
        body.Status[0] = "";
        Assert.Contains("is empty and the cell has no value", Assert.Throws<EurostatUnitException>(() => Decode(body)).Message);
    }

    [Fact]
    public void An_overlong_title_is_truncated_and_an_overlong_dsd_version_dropped_with_warnings()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem) { Title = new string('t', 450), DsdVersion = new string('9', 21) };
        var layout = Decode(body).Layout;
        Assert.Equal(EurostatReleaseLayout.MaxTitleLength, layout.Title!.Length);
        Assert.Null(layout.DsdVersion);
        Assert.Equal(2, layout.Warnings.Count(w => w.Contains("title") || w.Contains("DSD version")));
    }

    [Fact]
    public void A_status_label_over_its_column_fails()
    {
        var body = new JsonStat(EurostatDescriptors.CbPem);
        body.StatusLabels["p"] = new string('x', EurostatReleaseLayout.MaxStatusLabelLength + 1);
        Assert.Contains("status 'p'", Refused(body).Message);
    }
}
