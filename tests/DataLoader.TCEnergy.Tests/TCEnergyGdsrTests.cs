using System.Text;
using System.Text.Json.Nodes;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DataLoader.TCEnergy.Tests;

/// <summary>
/// GDSR JSON (design §4.1, §7.3; API §3): parsing every captured body, the silent-clamp guard, the 24-row
/// shape with the 8 absent fields NULL, decimal rounding half away from zero with a named overflow, the
/// Alberta stamps, and the reader's status matrix through the REAL retry policy.
/// </summary>
public class TCEnergyGdsrTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Start = new(2026, 12, 16, 11, 5, 0);   // today 2026-12-16; fresh = 12-15
    private static readonly DateTime Fresh = Kit.D("2026-12-15");
    private static readonly DateTime Hot = Kit.D("2026-12-14");

    private static readonly string[] NotInBlocks =
    {
        "fieldReceipts", "endDayLinepack", "linepackRateOfChange", "linepackTarget", "totalSDAccount", "totalOBAAccount",
        "toleranceMin", "toleranceMax"
    };

    private static GdsrDayPayload Parse(string json, DateTime day) => GdsrRowBuilder.Parse(Encoding.UTF8.GetBytes(json), day);

    private static string Mutate(Action<JsonObject> edit, DateTime? day = null)
    {
        var root = JsonNode.Parse(day is null ? GdsrJson.Template : GdsrJson.For(day.Value))!.AsObject();
        edit(root);
        return root.ToJsonString();
    }

    private static JsonObject Data(JsonObject root) => root["data"]!.AsObject();

    private static TCEnergyFormatException Refused(string json, DateTime day) =>
        Assert.Throws<TCEnergyFormatException>(() => Parse(json, day));

    // ---- every captured body ---------------------------------------------------------------------------

    public static TheoryData<string, DateTime> Captured200()
    {
        var data = new TheoryData<string, DateTime>();
        foreach (var f in Kit.GdsrFixtures().Where(f => f.Status == 200)) data.Add(f.File, f.Day);
        return data;
    }

    [Fact]
    public void The_capture_covers_both_sign_eras_the_DST_days_and_the_error_shapes()
    {
        var all = Kit.GdsrFixtures().ToList();
        var ok = all.Where(f => f.Status == 200).Select(f => f.Day).ToList();
        Assert.Equal(23, ok.Count);
        Assert.Contains(Kit.D("2021-09-10"), ok);   // the first gas day served
        Assert.Contains(ok, d => d < Kit.D("2021-11-15"));
        Assert.Contains(Kit.D("2026-03-08"), ok);
        Assert.Contains(Kit.D("2026-11-01"), ok);
        Assert.Contains(Kit.D("2023-06-01"), ok);   // L23-8: served (§13a item 6)
        Assert.Contains(all, f => f.Status == 500);
        Assert.Contains(all, f => f.Status == 502 && f.Day == Kit.D("2021-09-09"));   // the day before history
    }

    [Theory]
    [MemberData(nameof(Captured200))]
    public void Every_captured_200_parses_to_24_rows_in_catalog_order_with_the_absent_fields_NULL(string file, DateTime day)
    {
        var p = GdsrRowBuilder.Parse(Kit.Fixture(file), day);

        Assert.Equal(24, p.Rows.Count);
        Assert.Empty(p.UnknownFields);
        Assert.Equal(TCEnergyEndpoints.GdsrFields.Select(f => f.Field), p.Rows.Select(r => r.Field));
        Assert.All(p.Rows, r => Assert.Equal(day, r.GasDay));
        Assert.All(p.Rows, r => Assert.NotNull(r.Volume));
        Assert.Equal(GdsrRowBuilder.ExpectedGasDayText(day), $"{day:yyyy-MM-dd} 08:00:00");

        foreach (var row in p.Rows)
        {
            if (row.Field == "linepackChange")
            {
                Assert.Equal(new decimal?[] { null, null, null, null, null }, new[] { row.Prorated, row.Eight, row.VolumeDifference, row.ProratedDifference, row.EightDifference });
                continue;
            }

            Assert.NotNull(row.VolumeDifference);
            var blank = NotInBlocks.Contains(row.Field);
            foreach (var v in new[] { row.Prorated, row.Eight, row.ProratedDifference, row.EightDifference })
                Assert.True(blank ? v is null : v is not null, $"{file} {row.Field}: {(blank ? "absent, must be NULL (never 0)" : "must be present")}");
        }

        Assert.All(p.Rows.SelectMany(r => new[] { r.Volume, r.Prorated, r.Eight, r.VolumeDifference, r.ProratedDifference, r.EightDifference }),
            v => Assert.True(v is null || decimal.Round(v.Value, 6) == v.Value));
        Assert.Equal(DateTimeKind.Unspecified, p.AsOf.DateTime.Kind);
        Assert.Equal(0, p.AsOf.Millisecond);   // DATETIMEOFFSET(0): truncated; the text keeps the microseconds
    }

    [Fact]
    public void The_2026_12_15_body_reads_exactly_as_published()
    {
        var p = GdsrRowBuilder.Parse(Kit.Fixture(GdsrJson.TemplateFile), Fresh);
        GdsrRow R(string f) => p.Rows.Single(r => r.Field == f);

        Assert.Equal(394437.9m, R("fieldReceipts").Volume);
        Assert.Equal(12426.5m, R("linepackChange").Volume);
        Assert.Equal(4772.1m, R("groundBirchEast").Eight);
        Assert.Equal(5502.2m, R("groundBirchEast").Prorated);
        Assert.Equal(138.84m, R("totalSDAccount").Volume);
        Assert.Equal(95.028m, R("totalOBAAccount").Volume);
        Assert.Equal(-1.0m, R("toleranceMin").Volume);
        Assert.Equal(473.1m, R("totalExportDeliveries").EightDifference);        // 473.1000000000058: float noise
        Assert.Equal(-2137.9m, R("totalExportDeliveries").ProratedDifference);   // -2137.9000000000233

        Assert.Equal("2026-12-16 10:02:20.257000", p.AsOfText);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 10, 2, 20, TimeSpan.FromHours(-6)), p.AsOf);   // ABT = CST
        Assert.Equal("2026-11-13 08:00:00", p.ToleranceLastChangedText);
        Assert.Equal(new DateTimeOffset(2026, 11, 13, 8, 0, 0, TimeSpan.FromHours(-6)), p.ToleranceLastChanged);
        Assert.Empty(p.Warnings);

        Assert.Equal(new object?[] { Fresh, "groundBirchEast", 7494.8m, 5502.2m, 4772.1m, 1503.6m, -165.4m, 5.8m }, R("groundBirchEast").ToTvpRow());
    }

    [Fact]
    public void The_2023_06_01_body_fills_the_legacy_gap_and_rounds_its_noise()
    {
        var p = GdsrRowBuilder.Parse(Kit.Fixture("gdsr/gdsr_2023-06-01.json"), Kit.D("2023-06-01"));
        Assert.Equal("2023-06-02 10:03:14.867000", p.AsOfText);
        Assert.Equal(new DateTimeOffset(2023, 6, 2, 11, 3, 14, TimeSpan.FromHours(-5)), p.AsOf);   // MDT 10:03 = CDT 11:03
        Assert.Equal(361.1m, p.Rows.Single(r => r.Field == "linepackChange").Volume);
        Assert.Equal(658.7m, p.Rows.Single(r => r.Field == "totalExportDeliveries").VolumeDifference);   // 658.7000000000116
    }

    [Fact]
    public void The_late_2026_11_01_report_is_stamped_in_permanent_Alberta_time()
    {
        var p = GdsrRowBuilder.Parse(Kit.Fixture("gdsr/gdsr_2026-11-01.json"), Kit.D("2026-11-01"));
        Assert.StartsWith("2026-11-02 16:44:14", p.AsOfText);
        Assert.Equal(new DateTime(2026, 11, 2, 22, 44, 14), p.AsOf.UtcDateTime);
        Assert.Equal(TimeSpan.FromHours(-6), p.AsOf.Offset);
    }

    [Fact]
    public void Two_reads_a_second_apart_are_byte_identical_and_parse_identically()
    {
        var a = Kit.Fixture("gdsr/gdsr_2026-12-10_a.json");
        var b = Kit.Fixture("gdsr/gdsr_2026-12-10_b.json");
        Assert.Equal(a, b);   // no CloudFront caching variance (§13a item 13)
        var pa = GdsrRowBuilder.Parse(a, Kit.D("2026-12-10"));
        var pb = GdsrRowBuilder.Parse(b, Kit.D("2026-12-10"));
        Assert.Equal(pa.Rows.Select(r => r.ToTvpRow()), pb.Rows.Select(r => r.ToTvpRow()));
    }

    // ---- the clamp (API §3.4) -------------------------------------------------------------------------

    [Fact]
    public void A_body_for_another_gas_day_is_the_silent_clamp_and_is_refused()
    {
        // gdsr_nodate.json: the request WITHOUT a date, answered 200 with the latest day (2026-12-15).
        var nodate = Kit.Fixture("gdsr/gdsr_nodate.json");
        var ex = Assert.Throws<TCEnergyFormatException>(() => GdsrRowBuilder.Parse(nodate, Kit.D("2026-12-01")));
        Assert.Contains("SILENT CLAMP", ex.Message);
        Assert.Contains("2026-12-01", ex.Message);
        Assert.Contains("2026-12-15 08:00:00", ex.Message);

        Assert.Equal(24, GdsrRowBuilder.Parse(nodate, Kit.D("2026-12-15")).Rows.Count);   // the same body for the day it IS
    }

    [Theory]
    [MemberData(nameof(Captured200))]
    public void Every_captured_body_is_refused_for_the_neighbouring_days(string file, DateTime day)
    {
        foreach (var other in new[] { day.AddDays(1), day.AddDays(-1) })
            Assert.Contains("SILENT CLAMP", Assert.Throws<TCEnergyFormatException>(() => GdsrRowBuilder.Parse(Kit.Fixture(file), other)).Message);
    }

    [Theory]
    [InlineData("2026-12-15 00:00:00")]
    [InlineData("2026-12-15T08:00:00")]
    [InlineData("2026-12-15")]
    [InlineData("2026-12-15 08:00:00.000")]
    public void The_echo_must_be_exactly_D_08_00_00(string echoed)
    {
        var json = Mutate(r => Data(r)["gasDay"] = echoed);
        Assert.Contains("SILENT CLAMP", Refused(json, Fresh).Message);
    }

    // ---- drift and truncation ---------------------------------------------------------------------------

    [Fact]
    public void Drift_and_truncation_fail_naming_what_is_wrong()
    {
        Assert.Contains("not 'Success'", Refused(Mutate(r => r["message"] = "Partial"), Fresh).Message);
        Assert.Contains("no 'data'", Refused(Mutate(r => r.Remove("data")), Fresh).Message);
        Assert.Contains("data.volume.fieldReceipts is missing", Refused(Mutate(r => Data(r)["volume"]!.AsObject().Remove("fieldReceipts")), Fresh).Message);
        Assert.Contains("data.eight.groundBirchEast is missing", Refused(Mutate(r => Data(r)["eight"]!.AsObject().Remove("groundBirchEast")), Fresh).Message);
        Assert.Contains("data.difference.prorated.netStorage is missing",
            Refused(Mutate(r => Data(r)["difference"]!["prorated"]!.AsObject().Remove("netStorage")), Fresh).Message);
        Assert.Contains("data.linepackChange is missing", Refused(Mutate(r => Data(r).Remove("linepackChange")), Fresh).Message);
        Assert.Contains("data.volume.totalReceipts is String", Refused(Mutate(r => Data(r)["volume"]!["totalReceipts"] = "464369.1"), Fresh).Message);
        Assert.Contains("data.prorated.netStorage is Null", Refused(Mutate(r => Data(r)["prorated"]!["netStorage"] = null), Fresh).Message);
        Assert.Contains("data.difference is missing", Refused(Mutate(r => Data(r).Remove("difference")), Fresh).Message);
        Assert.Contains("data.asofDay is missing", Refused(Mutate(r => Data(r).Remove("asofDay")), Fresh).Message);
        Assert.Contains("collides", Refused(Mutate(r => Data(r)["volume"]!["linepackChange"] = 1.5m), Fresh).Message);
        Assert.Contains("not valid JSON", Refused(GdsrJson.Template[..1500], Fresh).Message);
        Assert.Contains("not a JSON object", Refused("[1,2,3]", Fresh).Message);
    }

    [Fact]
    public void An_unknown_vendor_field_is_stored_as_an_extra_row_and_reported()
    {
        var json = Mutate(r =>
        {
            Data(r)["volume"]!["newBorder"] = -12.5m;
            Data(r)["eight"]!["newBorder"] = -3m;
            Data(r)["difference"]!["volume"]!["newBorder"] = 0.25m;
        });

        var p = Parse(json, Fresh);

        Assert.Equal(25, p.Rows.Count);
        Assert.Equal(new[] { "newBorder" }, p.UnknownFields);
        var extra = p.Rows[^1];
        Assert.Equal(("newBorder", -12.5m, (decimal?)null, -3m, 0.25m), (extra.Field, extra.Volume!.Value, extra.Prorated, extra.Eight!.Value, extra.VolumeDifference!.Value));
        Assert.Null(extra.EightDifference);
    }

    [Fact]
    public void An_unknown_field_name_longer_than_VARCHAR_40_fails_rather_than_truncating()
    {
        var json = Mutate(r => Data(r)["volume"]![new string('x', 41)] = 1m);
        Assert.Contains("VARCHAR(40)", Refused(json, Fresh).Message);
    }

    [Fact]
    public void Unexpected_but_harmless_shapes_warn_without_failing()
    {
        var p = Parse(Mutate(r =>
        {
            Data(r)["dashNote"] = "x";
            Data(r)["eight"]!["fieldReceipts"] = 1m;   // never in eight before
        }), Fresh);

        Assert.Contains(p.Warnings, w => w.Contains("unknown key data.dashNote"));
        Assert.Contains(p.Warnings, w => w.Contains("'fieldReceipts' now appears in eight/prorated"));
        Assert.Equal(1m, p.Rows.Single(r => r.Field == "fieldReceipts").Eight);
    }

    // ---- numbers (§7.3) ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("0.0000005", "0.000001")]
    [InlineData("-0.0000005", "-0.000001")]
    [InlineData("0.0000015", "0.000002")]     // half-even would give 0.000002 too; the next row separates them
    [InlineData("0.0000025", "0.000003")]     // half AWAY from zero, not banker's 0.000002
    [InlineData("-0.0000025", "-0.000003")]
    [InlineData("0.00000049", "0")]
    [InlineData("473.1000000000058", "473.1")]
    [InlineData("1.5e3", "1500")]
    [InlineData("-1E-05", "-0.00001")]
    [InlineData("9999999999999.999999", "9999999999999.999999")]
    public void GDSR_numbers_are_decimals_rounded_half_away_from_zero_to_scale_6(string raw, string expected)
    {
        var json = GdsrJson.Template.Replace("\"fieldReceipts\": 394437.9", $"\"fieldReceipts\": {raw}");
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            Parse(json, Fresh).Rows.Single(r => r.Field == "fieldReceipts").Volume);
    }

    [Theory]
    [InlineData("10000000000000")]
    [InlineData("-10000000000000.0")]
    [InlineData("9999999999999.9999995")]   // rounds up into a 14th integer digit
    [InlineData("1e20")]
    public void An_integer_digit_overflow_fails_naming_the_column(string raw)
    {
        var json = GdsrJson.Template.Replace("\"fieldReceipts\": 394437.9", $"\"fieldReceipts\": {raw}");
        var ex = Refused(json, Fresh);
        Assert.Contains("data.volume.fieldReceipts", ex.Message);
        Assert.Contains("DECIMAL(19,6)", ex.Message);
    }

    [Theory]
    [InlineData("2.5", 0, "3")]
    [InlineData("-2.5", 0, "-3")]
    [InlineData("0.0005", 3, "0.001")]
    [InlineData("-0.0005", 3, "-0.001")]
    [InlineData("387000", 3, "387000")]
    [InlineData("387000.0", 3, "387000")]
    public void TCEnergyNumbers_rounds_half_away_from_zero(string raw, int scale, string expected)
    {
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), TCEnergyNumbers.Parse(raw, 19, scale, "c"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("1,000")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("0x10")]
    [InlineData("1e400")]
    [InlineData(null)]
    public void TCEnergyNumbers_refuses_anything_but_a_plain_invariant_number(string? raw)
    {
        var ex = Assert.Throws<TCEnergyFormatException>(() => TCEnergyNumbers.Parse(raw, 19, 6, "TheColumn"));
        Assert.StartsWith("TheColumn:", ex.Message);
    }

    [Fact]
    public void A_value_that_rounds_past_the_precision_fails_naming_the_column_and_type()
    {
        var ex = Assert.Throws<TCEnergyFormatException>(() => TCEnergyNumbers.Parse("999999.9995", 9, 3, "UsjrAssumedHeatValue"));
        Assert.Contains("UsjrAssumedHeatValue", ex.Message);
        Assert.Contains("DECIMAL(9,3)", ex.Message);
        Assert.Equal(999999.999m, TCEnergyNumbers.Parse("999999.9994", 9, 3, "c"));
    }

    // ---- the stamps ------------------------------------------------------------------------------------

    [Fact]
    public void Stamps_outside_the_Alberta_rule_table_fail_naming_the_field()
    {
        Assert.Contains("data.asofDay", Refused(Mutate(r => Data(r)["asofDay"] = "2026-03-08 02:30:00"), Fresh).Message);
        Assert.Contains("spring-forward gap", Refused(Mutate(r => Data(r)["asofDay"] = "2025-03-09 02:15:00.100000"), Fresh).Message);
        Assert.Contains("data.toleranceLastChanged", Refused(Mutate(r => Data(r)["toleranceLastChanged"] = "2006-11-13 08:00:00"), Fresh).Message);
        Assert.Contains("is not 'yyyy-MM-dd HH:mm:ss", Refused(Mutate(r => Data(r)["asofDay"] = "2026/12/16 10:02:20"), Fresh).Message);
        Assert.Contains("VARCHAR(32)", Refused(Mutate(r => Data(r)["asofDay"] = "2026-12-16 10:02:20.257000000000000000"), Fresh).Message);
    }

    [Fact]
    public void Odd_but_valid_stamps_warn()
    {
        var late = Parse(GdsrJson.For(Hot, asOf: "2026-12-18 10:00:00"), Hot);   // D+4
        Assert.Contains(late.Warnings, w => w.Contains("outside [D+1, D+3]"));
        Assert.Empty(Parse(GdsrJson.For(Hot, asOf: "2026-12-17 10:00:00"), Hot).Warnings);   // D+3

        var fallBack = Parse(Mutate(r => Data(r)["toleranceLastChanged"] = "2025-11-02 01:30:00"), Fresh);
        Assert.Contains(fallBack.Warnings, w => w.Contains("fall-back hour"));
        Assert.Equal(new DateTime(2025, 11, 2, 7, 30, 0), fallBack.ToleranceLastChanged.UtcDateTime);
    }

    // ---- the reader: status matrix (§4.1) through the real retry policy ------------------------------

    private static (Rig Rig, Task<TCEnergyUnitOutcome> Read) ReadDay(TCEnergyUnitKind kind, DateTime day, params Func<HttpResponseMessage>[] answers)
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Gdsr(day), answers);
        return (rig, rig.Gdsr().ReadAsync(Rig.GdsrUnit(kind, day), rig.Run(Start), Ct));
    }

    [Fact]
    public async Task A_healthy_day_stages_24_rows_once_and_applies_with_the_header_as_scope_parameters()
    {
        var (rig, read) = ReadDay(TCEnergyUnitKind.GdsrHot, Hot, () => Res.Gdsr(Hot));
        var outcome = await read;

        Assert.Equal(new[] { Urls.Gdsr(Hot) }, rig.Http.Requests);
        var s = rig.Writers.Gdsr.Session;
        Assert.Equal(new[] { 24 }, s.BatchSizes);
        Assert.Equal(1, s.ApplyCalls);
        Assert.False(outcome.NotYet);
        Assert.Equal(24, outcome.Applied.Inserted);
        Assert.Equal(Hot, s.Parameter("@GasDay"));
        Assert.Equal("2026-12-15 10:02:20.257000", s.Parameter("@AsOfText"));
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 10, 2, 20, TimeSpan.FromHours(-6)), s.Parameter("@AsOf"));
        Assert.Equal("2026-11-13 08:00:00", s.Parameter("@ToleranceLastChangedText"));
        Assert.Equal(0.1m, s.ApplyRequest!.MaxDeleteFraction);
        Assert.False(s.ApplyRequest.ShrinkExempt);
        Assert.All(s.Rows, r => Assert.Equal(Hot, r[0]));
    }

    [Fact]
    public async Task Fresh_day_500_not_enough_data_is_a_0_row_success_with_nothing_staged()
    {
        var (rig, read) = ReadDay(TCEnergyUnitKind.GdsrFresh, Fresh, Res.NotEnoughData);
        var outcome = await read;

        Assert.True(outcome.NotYet);
        Assert.Equal(0, outcome.Applied.Changed);
        Assert.Contains("not yet published", outcome.Note);
        Assert.Single(rig.Http.Requests);       // 500 is never retried
        Assert.Empty(rig.Writers.Gdsr.Sessions);
    }

    [Theory]
    [InlineData("GdsrHot")]
    [InlineData("GdsrSettled")]
    [InlineData("GdsrFill")]
    public async Task The_same_500_on_an_older_day_fails_and_alerts(string kind)
    {
        var (rig, read) = ReadDay(Enum.Parse<TCEnergyUnitKind>(kind), Hot, Res.NotEnoughData);

        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() => read);
        Assert.Contains("HTTP 500", ex.Message);
        Assert.Contains("today − 2", ex.Message);
        Assert.Single(rig.Http.Requests);
        Assert.Empty(rig.Writers.Gdsr.Sessions);
    }

    [Fact]
    public async Task A_fresh_day_500_without_the_not_enough_data_text_fails()
    {
        var (rig, read) = ReadDay(TCEnergyUnitKind.GdsrFresh, Fresh, () => Res.Json(500, "{\"message\": \"Internal server error\"}"));
        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() => read);
        Assert.Contains("without the \"not enough data\" text", ex.Message);
        Assert.Single(rig.Http.Requests);
    }

    [Fact]
    public async Task Fresh_day_502_is_not_yet_and_is_asked_exactly_once()
    {
        var (rig, read) = ReadDay(TCEnergyUnitKind.GdsrFresh, Fresh, Res.Gdsr502);
        var outcome = await read;

        Assert.True(outcome.NotYet);
        Assert.Contains("502", outcome.Note);
        Assert.Equal(1, rig.Http.Count(Urls.Gdsr(Fresh)));   // NoRetryOn502: no four attempts on "not yet"
        Assert.Empty(rig.Writers.Gdsr.Sessions);
    }

    [Theory]
    [InlineData("GdsrHot")]
    [InlineData("GdsrSettled")]
    [InlineData("GdsrFill")]
    public async Task A_502_on_any_other_day_is_still_retried_then_fails(string kind)
    {
        var (rig, read) = ReadDay(Enum.Parse<TCEnergyUnitKind>(kind), Hot, Res.Gdsr502);
        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() => read);

        Assert.Equal(4, rig.Http.Count(Urls.Gdsr(Hot)));   // first attempt + RetryCount 3
        Assert.Contains("HTTP 502 after the retry policy", ex.Message);
    }

    [Fact]
    public async Task A_502_that_recovers_inside_the_policy_loads_the_day()
    {
        var (rig, read) = ReadDay(TCEnergyUnitKind.GdsrHot, Hot, Res.Gdsr502, Res.Gdsr502, () => Res.Gdsr(Hot));
        var outcome = await read;
        Assert.Equal(3, rig.Http.Count(Urls.Gdsr(Hot)));
        Assert.Equal(24, outcome.Applied.Inserted);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task Gateway_and_timeout_statuses_are_retried_RetryCount_times(int status)
    {
        var (rig, read) = ReadDay(TCEnergyUnitKind.GdsrFresh, Fresh, () => Res.Text(status, "busy"));
        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() => read);
        Assert.Equal(4, rig.Http.Requests.Count);
        Assert.Contains("Transient", ex.Message);
        Assert.IsNotType<TCEnergyRunStopException>(ex);
    }

    [Fact]
    public async Task A_transport_fault_is_retried_then_fails_the_unit_with_its_cause()
    {
        var (rig, read) = ReadDay(TCEnergyUnitKind.GdsrHot, Hot, () => throw new HttpRequestException("No such host is known."));
        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() => read);
        Assert.Equal(4, rig.Http.Requests.Count);
        Assert.Contains("No such host is known", ex.Message);
        Assert.Contains("3 retr(ies)", ex.Message);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(407)]
    [InlineData(429)]
    public async Task A_refusal_of_the_client_stops_the_run_and_is_never_retried(int status)
    {
        var (rig, read) = ReadDay(TCEnergyUnitKind.GdsrHot, Hot, () => Res.Text(status, "denied"));
        var ex = await Assert.ThrowsAsync<TCEnergyRunStopException>(() => read);
        Assert.Single(rig.Http.Requests);
        Assert.Contains($"HTTP {status}", ex.Message);
    }

    [Fact]
    public async Task A_404_stops_the_endpoint()
    {
        var (rig, read) = ReadDay(TCEnergyUnitKind.GdsrHot, Hot, () => Res.Text(404, "Not Found"));
        await Assert.ThrowsAsync<TCEnergyEndpointStopException>(() => read);
        Assert.Single(rig.Http.Requests);
    }

    [Fact]
    public async Task A_400_and_a_redirect_fail_without_retry_or_stop()
    {
        var (rig, read) = ReadDay(TCEnergyUnitKind.GdsrHot, Hot, () => Res.Text(400, "bad"));
        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() => read);
        Assert.Equal(typeof(TCEnergyUnitException), ex.GetType());
        Assert.Contains("Deterministic", ex.Message);
        Assert.Single(rig.Http.Requests);

        var redirect = Res.Text(302, "");
        redirect.Headers.Location = new Uri("https://login.example/");
        var (rig2, read2) = ReadDay(TCEnergyUnitKind.GdsrHot, Hot, () => redirect);
        var ex2 = await Assert.ThrowsAsync<TCEnergyUnitException>(() => read2);
        Assert.Contains("Redirects are not followed", ex2.Message);
        Assert.Contains("login.example", ex2.Message);
        Assert.Single(rig2.Http.Requests);
    }

    [Theory]
    [InlineData("html")]
    [InlineData("empty")]
    [InlineData("whitespace")]
    public async Task A_200_that_is_not_JSON_fails_with_nothing_staged(string shape)
    {
        Func<HttpResponseMessage> answer = shape switch
        {
            "html" => () => Res.Html(),
            "empty" => () => Res.Text(200, ""),
            _ => () => Res.Text(200, "   \r\n")
        };
        var (rig, read) = ReadDay(TCEnergyUnitKind.GdsrFresh, Fresh, answer);

        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() => read);
        Assert.Contains("not JSON", ex.Message);
        Assert.Single(rig.Http.Requests);
        Assert.Empty(rig.Writers.Gdsr.Sessions);
    }

    [Fact]
    public async Task A_clamped_200_fails_the_unit_with_nothing_staged_and_no_retry()
    {
        var (rig, read) = ReadDay(TCEnergyUnitKind.GdsrHot, Hot, () => Res.Bytes(200, Kit.Fixture("gdsr/gdsr_nodate.json")));
        var ex = await Assert.ThrowsAsync<TCEnergyUnitException>(() => read);
        Assert.Contains("SILENT CLAMP", ex.Message);
        Assert.Contains("Nothing was applied", ex.Message);
        Assert.Single(rig.Http.Requests);
        Assert.Empty(rig.Writers.Gdsr.Sessions);
    }

    [Fact]
    public async Task An_unknown_field_is_warned_once_per_run_however_many_days_carry_it()
    {
        var rig = new Rig();
        var run = rig.Run(Start);
        var days = new[] { Kit.D("2026-12-14"), Kit.D("2026-12-13") };
        foreach (var d in days)
            rig.Http.Route(Urls.Gdsr(d), () => Res.Json(200, GdsrJson.For(d).Replace("\"fieldReceipts\": 394437.9", "\"fieldReceipts\": 394437.9, \"newBorder\": 1.0")));
        var reader = rig.Gdsr();

        foreach (var d in days)
            await reader.ReadAsync(Rig.GdsrUnit(TCEnergyUnitKind.GdsrHot, d), run, Ct);

        Assert.Single(rig.Log.At(LogLevel.Warning), w => w.Contains("unknown vendor field 'newBorder'"));
        Assert.All(rig.Writers.Gdsr.Sessions, s => Assert.Equal(25, s.StagedRows));
    }

    // ---- apply refusals ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_guard_trip_keeps_the_stage_and_an_older_version_discards_it()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Gdsr(Hot), () => Res.Gdsr(Hot));
        var reader = rig.Gdsr();
        rig.Writers.Gdsr.Apply = (_, _) => throw new StagedScopeApplyException("arm.GdsrValue", StagedScopeFailureKind.ShrinkGuard, 51603,
            "would tombstone 3 of 25", SqlErrors.Make(51603, "would tombstone 3 of 25"));

        var guard = await Assert.ThrowsAsync<TCEnergyUnitException>(() => reader.ReadAsync(Rig.GdsrUnit(TCEnergyUnitKind.GdsrHot, Hot), rig.Run(Start), Ct));
        Assert.Contains("GUARD TRIPPED (51603)", guard.Message);
        Assert.False(rig.Writers.Gdsr.Session.Discarded);

        rig.Writers.Gdsr.Apply = (_, _) => throw SqlErrors.Make(51605, "older version");
        var older = await Assert.ThrowsAsync<TCEnergyUnitException>(() => reader.ReadAsync(Rig.GdsrUnit(TCEnergyUnitKind.GdsrHot, Hot), rig.Run(Start), Ct));
        Assert.Contains("OLDER VERSION refused (51605)", older.Message);
        Assert.True(rig.Writers.Gdsr.Sessions[1].Discarded);
    }

    // ---- the non-200 captures --------------------------------------------------------------------------

    [Fact]
    public void Only_the_captured_500_carries_the_not_enough_data_text()
    {
        foreach (var (file, _, status) in Kit.GdsrFixtures().Where(f => f.Status != 200))
            Assert.Equal(status == 500, GdsrReader.IsNotEnoughData(Kit.Fixture(file)));

        Assert.True(GdsrReader.IsNotEnoughData(Encoding.UTF8.GetBytes("{\"message\": \"There isn’t enough data\"}")));   // typographic apostrophe
        Assert.False(GdsrReader.IsNotEnoughData(ReadOnlyMemory<byte>.Empty));
    }
}
