using System.Text.Json;
using Xunit;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// Row building (design §6.4): JSON to typed TVP values in descriptor order. Anything that cannot
/// be stored exactly fails the unit and names the column (legacy D8).
/// </summary>
public class GaslyticsRowBuilderTests
{
    private static readonly GaslyticsEndpoint Flows = GaslyticsDescriptors.PipelineFlows;

    private static object?[] Build(GaslyticsEndpoint endpoint, IDictionary<string, object?> overrides)
    {
        var json = JsonSerializer.Serialize(Vendor.Row(endpoint, overrides));
        using var doc = JsonDocument.Parse(json);
        return new GaslyticsRowBuilder(endpoint).Build(doc.RootElement);
    }

    /// <summary>Builds from raw JSON text for one field, so number formats reach the parser verbatim.</summary>
    private static object? BuildRaw(GaslyticsEndpoint endpoint, string jsonField, string rawValue)
    {
        var row = Vendor.Row(endpoint);
        row.Remove(jsonField);
        var json = JsonSerializer.Serialize(row);
        json = json[..^1] + $",\"{jsonField}\":{rawValue}}}";
        using var doc = JsonDocument.Parse(json);
        var values = new GaslyticsRowBuilder(endpoint).Build(doc.RootElement);
        return values[endpoint.Columns.ToList().FindIndex(c => c.JsonName == jsonField)];
    }

    private static object? Value(object?[] row, string column) => row[Flows.IndexOf(column)];

    private static GaslyticsRowException Fails(GaslyticsEndpoint endpoint, string jsonField, string rawValue) =>
        Assert.Throws<GaslyticsRowException>(() => BuildRaw(endpoint, jsonField, rawValue));

    [Theory]
    [InlineData("pipeline-flows")]
    [InlineData("market-balances-data")]
    [InlineData("modeled-demand-forecast")]
    public void AFullRowBuildsInDescriptorOrderWithTheDescriptorsClrTypes(string name)
    {
        var endpoint = GaslyticsDescriptors.Find(name)!;
        var row = Build(endpoint, new Dictionary<string, object?>());

        Assert.Equal(endpoint.Columns.Count, row.Length);
        for (var i = 0; i < row.Length; i++)
            Assert.IsType(endpoint.Columns[i].ClrType, row[i]);
    }

    // ---- lastModifiedDate: UTC, no zone marker, 0-6 fractional digits -> Central DATETIMEOFFSET(3) --

    [Theory]
    [InlineData("\"2026-12-09T06:02:32\"", "2026-12-09T00:02:32.000-06:00")]          // 0 digits, CST
    [InlineData("\"2026-12-16T10:50:32.983162\"", "2026-12-16T04:50:32.983-06:00")]   // 6 digits, rounded down
    [InlineData("\"2026-12-16T12:16:36.359721\"", "2026-12-16T06:16:36.360-06:00")]   // 6 digits, rounded up
    [InlineData("\"2026-12-16T12:16:36.1235\"", "2026-12-16T06:16:36.124-06:00")]     // half away from zero
    [InlineData("\"2026-12-16T12:16:59.9996\"", "2026-12-16T06:17:00.000-06:00")]     // rounds across the second
    [InlineData("\"2026-07-01T12:00:00\"", "2026-07-01T07:00:00.000-05:00")]          // CDT
    [InlineData("\"2026-12-09T06:02:32Z\"", "2026-12-09T00:02:32.000-06:00")]         // an explicit Z reads the same
    public void LastModifiedDateIsUtcConvertedToCentralAndRoundedToTheMillisecond(string raw, string expected)
    {
        var value = Assert.IsType<DateTimeOffset>(BuildRaw(Flows, "lastModifiedDate", raw));
        var want = DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(want, value);
        Assert.Equal(want.Offset, value.Offset);
        Assert.Equal(want.DateTime, value.DateTime);
    }

    /// <summary>
    /// 2026-11-01: 06:30 and 07:30 UTC both read 01:30 Central. The offset keeps them apart, which is
    /// why the column is DATETIMEOFFSET rather than a Central DATETIME.
    /// </summary>
    [Fact]
    public void TheRepeatedFallBackHourStaysUnambiguous()
    {
        var first = Assert.IsType<DateTimeOffset>(BuildRaw(Flows, "lastModifiedDate", "\"2026-11-01T06:30:00\""));
        var second = Assert.IsType<DateTimeOffset>(BuildRaw(Flows, "lastModifiedDate", "\"2026-11-01T07:30:00\""));

        Assert.Equal(new DateTime(2026, 11, 1, 1, 30, 0), first.DateTime);
        Assert.Equal(new DateTime(2026, 11, 1, 1, 30, 0), second.DateTime);
        Assert.Equal(TimeSpan.FromHours(-5), first.Offset);
        Assert.Equal(TimeSpan.FromHours(-6), second.Offset);
        Assert.Equal(TimeSpan.FromHours(1), second - first);
    }

    [Fact]
    public void TheSpringForwardGapIsCrossedCorrectly()
    {
        var before = Assert.IsType<DateTimeOffset>(BuildRaw(Flows, "lastModifiedDate", "\"2026-03-08T07:59:00\""));
        var after = Assert.IsType<DateTimeOffset>(BuildRaw(Flows, "lastModifiedDate", "\"2026-03-08T08:00:00\""));

        Assert.Equal(new DateTime(2026, 3, 8, 1, 59, 0), before.DateTime);
        Assert.Equal(TimeSpan.FromHours(-6), before.Offset);
        Assert.Equal(new DateTime(2026, 3, 8, 3, 0, 0), after.DateTime);
        Assert.Equal(TimeSpan.FromHours(-5), after.Offset);
        Assert.Equal(TimeSpan.FromMinutes(1), after - before);
    }

    [Fact]
    public void ComponentCreateDateIsStoredAsPublishedWithoutAZoneConversion()
    {
        var value = Assert.IsType<DateTime>(BuildRaw(Flows, "componentCreateDate", "\"2023-05-23T18:18:48.069\""));
        Assert.Equal(new DateTime(2023, 5, 23, 18, 18, 48, 69), value);
        Assert.Equal(DateTimeKind.Unspecified, value.Kind);
    }

    [Fact]
    public void FlowDateMustBeMidnight()
    {
        Assert.Equal(new DateTime(2026, 12, 9), BuildRaw(Flows, "flowDate", "\"2026-12-09T00:00:00\""));
        var ex = Fails(Flows, "flowDate", "\"2026-12-09T06:00:00\"");
        Assert.Contains("FlowDate", ex.Message);
        Assert.Contains("T00:00:00", ex.Message);

        Assert.Contains("ForecastDate", Fails(GaslyticsDescriptors.DemandForecast, "forecastDate", "\"2026-12-16T10:50:32\"").Message);
        Assert.Contains("unparseable", Fails(Flows, "lastModifiedDate", "\"16/12/2026 10:50\"").Message);
        Assert.Contains("expected a date-time string", Fails(Flows, "flowDate", "20261209").Message);
    }

    // ---- numbers: from the JSON text as decimal, never via double --------------------------------

    [Theory]
    [InlineData("utilization", "0.000892900", "0.0008929")]
    [InlineData("utilization", "0.1", "0.1")]
    [InlineData("scheduledVolume", "99.688", "99.688")]
    [InlineData("scheduledVolume", "-1234.567", "-1234.567")]
    [InlineData("scheduledVolume", "1.500000000", "1.5")]        // trailing zeros carry no information
    [InlineData("latitude", "34.595299", "34.595299")]
    [InlineData("longitude", "-100.206861", "-100.206861")]
    [InlineData("designCapacity", "450", "450")]
    [InlineData("designCapacity", "9999999999999.999999", "9999999999999.999999")] // DECIMAL(19,6) max
    public void DecimalsAreExact(string field, string raw, string expected)
    {
        var value = Assert.IsType<decimal>(BuildRaw(Flows, field, raw));
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), value);
    }

    [Theory]
    [InlineData("scheduledVolume", "1.1234567", "7 fractional digits")]     // DECIMAL(19,6)
    [InlineData("utilization", "0.30000000000000004", "17 fractional digits")] // double noise is refused, not rounded
    [InlineData("volume", "4364.3500001", "7 fractional digits")]
    public void MoreFractionalDigitsThanTheScaleFailsTheUnit(string field, string raw, string reason)
    {
        var endpoint = field == "volume" ? GaslyticsDescriptors.DemandForecast : Flows;
        var ex = Fails(endpoint, field, raw);
        Assert.Contains(reason, ex.Message);
        Assert.Contains($"({field})", ex.Message);
    }

    [Theory]
    [InlineData("designCapacity", "10000000000000")]   // 14 integer digits > DECIMAL(19,6)'s 13
    [InlineData("latitude", "1000.5")]                 // DECIMAL(12,9): 3 integer digits
    public void IntegerPartOverflowFailsTheUnit(string field, string raw) =>
        Assert.Contains("overflows", Fails(Flows, field, raw).Message);

    [Theory]
    [InlineData("pipelineId", "2147483648", "not an INT")]
    [InlineData("pipelineId", "1.5", "not an INT")]
    [InlineData("pipelineId", "\"12\"", "not an INT")]
    [InlineData("pipelineOperatorId", "\"100000105721\"", "not a BIGINT")]
    [InlineData("scheduledVolume", "\"99.688\"", "not a DECIMAL")]
    [InlineData("pointIsActive", "1", "not a BIT")]
    [InlineData("pointName", "42", "expected a string")]
    public void AWrongJsonTypeFailsTheUnitNamingTheColumn(string field, string raw, string reason)
    {
        var ex = Fails(Flows, field, raw);
        Assert.Contains(reason, ex.Message);
        Assert.Contains($"({field})", ex.Message);
    }

    [Fact]
    public void IntegersBigIntsAndBitsConvert()
    {
        Assert.Equal(2147483647, BuildRaw(Flows, "pipelineId", "2147483647"));
        Assert.Equal(100000105721L, BuildRaw(Flows, "pipelineOperatorId", "100000105721"));
        Assert.Equal(false, BuildRaw(Flows, "bestAvailable", "false"));
        Assert.Equal(316001, BuildRaw(GaslyticsDescriptors.DemandForecast, "modelId", "316001"));
        Assert.Equal("MID_31_0000_0000_0000_0000_0000_D",
            BuildRaw(GaslyticsDescriptors.MarketBalances, "modelId", "\"MID_31_0000_0000_0000_0000_0000_D\""));
    }

    // ---- strings and nulls -------------------------------------------------------------------------

    [Fact]
    public void StringsAreStoredAsPublished()
    {
        var row = Build(Flows, new Dictionary<string, object?>
        {
            ["locationTypeCode"] = "",       // a real key value on 2-6 rows a day (API §6.4)
            ["region"] = "",
            ["zone"] = null,
            ["pointName"] = "  OAK CREEK - CALPORTLAND ",
            ["nominationCycle"] = "I3"
        });

        Assert.Equal(string.Empty, Value(row, "LocationTypeCode"));
        Assert.Equal(string.Empty, Value(row, "Region"));
        Assert.Null(Value(row, "Zone"));
        Assert.Equal("  OAK CREEK - CALPORTLAND ", Value(row, "PointName"));
    }

    [Fact]
    public void AnOverLengthStringFailsNamingTheColumn()
    {
        Assert.Equal("I3XY", Build(Flows, new Dictionary<string, object?> { ["nominationCycle"] = "I3XY" })[Flows.IndexOf("NominationCycle")]);

        var ex = Assert.Throws<GaslyticsRowException>(() =>
            Build(Flows, new Dictionary<string, object?> { ["nominationCycle"] = "I3XYZ" }));
        Assert.Contains("NominationCycle (nominationCycle)", ex.Message);
        Assert.Contains("NVARCHAR(4)", ex.Message);
    }

    [Fact]
    public void NullsAreKeptForNonKeyColumnsAndFailTheUnitForKeyColumns()
    {
        var row = Build(Flows, new Dictionary<string, object?>
        {
            ["latitude"] = null, ["pipelineOperatorId"] = null, ["componentCreateDate"] = null,
            ["legacyPointLogicPointId"] = null, ["pointIsActive"] = null, ["lastModifiedDate"] = null
        });
        Assert.Null(Value(row, "Latitude"));
        Assert.Null(Value(row, "PipelineOperatorId"));
        Assert.Null(Value(row, "ComponentCreateDate"));
        Assert.Null(Value(row, "LegacyPointLogicPointId"));
        Assert.Null(Value(row, "PointIsActive"));
        Assert.Null(Value(row, "LastModifiedAt"));

        foreach (var key in new[] { "flowDate", "dateFrequency", "nominationCycle", "pipelineId", "componentPointId", "locationTypeCode" })
        {
            var ex = Assert.Throws<GaslyticsRowException>(() => Build(Flows, new Dictionary<string, object?> { [key] = null }));
            Assert.Contains("NULL in a key column", ex.Message);
            Assert.Contains($"({key})", ex.Message);
        }
    }

    [Fact]
    public void AMissingFieldFailsAndAnUnknownFieldIsOnlyReported()
    {
        var missing = Vendor.Row(Flows);
        missing.Remove("scheduledVolume");
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(missing)))
        {
            var ex = Assert.Throws<GaslyticsRowException>(() => new GaslyticsRowBuilder(Flows).Build(doc.RootElement));
            Assert.Contains("ScheduledVolume (scheduledVolume): field missing", ex.Message);
        }

        var extra = Vendor.Row(Flows, new Dictionary<string, object?> { ["newVendorField"] = 1, ["another"] = "x" });
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(extra)))
        {
            var builder = new GaslyticsRowBuilder(Flows);
            Assert.Equal(Flows.Columns.Count, builder.Build(doc.RootElement).Length);
            Assert.Equal(new[] { "newVendorField", "another" }, builder.UnknownProperties(doc.RootElement));
        }
    }

    [Fact]
    public void ANonObjectResultFails()
    {
        using var doc = JsonDocument.Parse("[1,2]");
        Assert.Throws<GaslyticsRowException>(() => new GaslyticsRowBuilder(Flows).Build(doc.RootElement));
    }
}
