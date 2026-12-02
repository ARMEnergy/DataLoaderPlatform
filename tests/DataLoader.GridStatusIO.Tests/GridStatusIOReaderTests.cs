using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.GridStatusIO.Tests;

/// <summary>
/// The reader against a stubbed transport: paging, the status matrix (§4.3), validation (§4.4)
/// and parsing (§4.5). Nothing here touches the network.
/// </summary>
public class GridStatusIOReaderTests
{
    private const string SecretKey = "gsk_TEST_9f8e7d6c5b4a3210";

    private static GridStatusIOSettings Settings(bool failOnUnknown = true, int maxPages = 50) => new()
    {
        BaseUrl = "https://example.invalid/v1",
        ApiKey = SecretKey,
        RequestDelayMs = 0,
        RetryCount = 3,
        RetryDelayMs = 1,
        HttpTimeoutSeconds = 30,
        FailOnUnknownColumns = failOnUnknown,
        MaxPages = maxPages
    };

    private static DateTime Utc(int y, int m, int d, int h = 0) => new(y, m, d, h, 0, 0, DateTimeKind.Utc);

    /// <summary>A Central-day unit for 2026-11-18 (CST): [06:00Z, next 06:00Z).</summary>
    private static GridStatusIOWorkUnit Unit(string dataset, DateTime? start = null, DateTime? end = null) => new()
    {
        Dataset = GridStatusIODescriptors.Find(dataset)!,
        StartUtc = start ?? Utc(2026, 11, 18, 6),
        EndUtc = end ?? Utc(2026, 11, 19, 6),
        ReportDay = new DateTime(2026, 11, 19),
        IsHot = true,
        ResumeKey = "k",
        Label = "test"
    };

    private static string Envelope(bool hasNext, params string[] rows) =>
        "{\"status_code\":200,\"data\":[" + string.Join(",", rows) + "]," +
        "\"meta\":{\"page\":1,\"limit\":null,\"page_size\":100000,\"hasNextPage\":" + (hasNext ? "true" : "false") +
        ",\"cursor\":null},\"dataset_metadata\":{}}";

    /// <summary>An aeso_load row starting at <paramref name="utcHour"/>:00 UTC on 2026-11-18.</summary>
    private static string LoadRow(int utcHour, string extra = "")
    {
        var start = new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero).AddHours(utcHour);
        var end = start.AddHours(1);
        var mst = TimeSpan.FromHours(-7);
        string Iso(DateTimeOffset v) => v.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);

        return $"{{\"interval_start_local\":\"{Iso(start.ToOffset(mst))}\"," +
               $"\"interval_start_utc\":\"{Iso(start)}\"," +
               $"\"interval_end_local\":\"{Iso(end.ToOffset(mst))}\"," +
               $"\"interval_end_utc\":\"{Iso(end)}\"," +
               $"\"load\":9876.5{extra}}}";
    }

    /// <summary>
    /// A row carrying EVERY registry JSON field with a type-appropriate default. Overrides are raw
    /// JSON values keyed by JSON field name; an override of C# null OMITS the field.
    /// </summary>
    private static string FullRow(string dataset, params (string Field, string? Json)[] overrides)
    {
        var map = overrides.ToDictionary(o => o.Field, o => o.Json);
        var parts = new List<string>();
        foreach (var c in GridStatusIODescriptors.Find(dataset)!.Table.Columns.Where(c => c.JsonName is not null))
        {
            string? json = map.TryGetValue(c.JsonName!, out var o) ? o : c.SqlType switch
            {
                GridStatusIOSqlType.DateTime => c.IsLocalWallClock ? "\"2026-11-18T00:00:00-07:00\"" : "\"2026-11-18T07:00:00+00:00\"",
                GridStatusIOSqlType.Date => "\"2026-05-01\"",
                GridStatusIOSqlType.Float => "1.5",
                GridStatusIOSqlType.Varchar => "\"x\"",
                _ => "1"
            };
            if (json is not null) parts.Add($"\"{c.JsonName}\":{json}");
        }
        foreach (var extra in map.Where(kv => kv.Value is not null &&
                     !GridStatusIODescriptors.Find(dataset)!.Table.Columns.Any(c => c.JsonName == kv.Key)))
            parts.Add($"\"{extra.Key}\":{extra.Value}");
        return "{" + string.Join(",", parts) + "}";
    }

    private static (GridStatusIOSourceReader Reader, StubHandler Handler) Build(
        string dataset, GridStatusIOSettings settings,
        Func<HttpRequestMessage, int, (HttpStatusCode, string)> respond, bool withRetryPolicy = false)
    {
        var stub = new StubHandler(respond);
        HttpMessageHandler handler = stub;
        if (withRetryPolicy)
            handler = new PolicyHttpMessageHandler(
                GridStatusIOHttp.Build(settings.RetryCount, settings.RetryDelayMs, settings.HttpTimeoutSeconds,
                    NullLogger.Instance)) { InnerHandler = stub };

        var reader = new GridStatusIOSourceReader(
            GridStatusIODescriptors.Find(dataset)!, new HttpClient(handler), settings,
            new GridStatusIORequestThrottle(settings.RequestDelayMs, TimeProvider.System), NullLogger.Instance);
        return (reader, stub);
    }

    private static int Col(string dataset, string column) =>
        Array.FindIndex(GridStatusIODescriptors.Find(dataset)!.Table.Columns, c => c.SqlName == column);

    // ------------------------------------------------------------------------ paging

    [Fact]
    public async Task PagesUntilHasNextPageIsFalseAndSendsTheDocumentedRequest()
    {
        var (reader, handler) = Build("aeso_load", Settings(), (req, n) => n switch
        {
            1 => (HttpStatusCode.OK, Envelope(true, LoadRow(7), LoadRow(8))),
            _ => (HttpStatusCode.OK, Envelope(false, LoadRow(9)))
        });

        var rows = await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None);

        Assert.Equal(3, rows.Count);
        Assert.Equal(2, handler.Requests.Count);

        var first = handler.Requests[0];
        Assert.Equal("/v1/datasets/aeso_load/query", first.AbsolutePath);
        Assert.Equal("2026-11-18T06:00:00Z", TestContext.Query(first, "start_time"));
        Assert.Equal("2026-11-19T06:00:00Z", TestContext.Query(first, "end_time"));
        Assert.Equal("market", TestContext.Query(first, "timezone"));
        Assert.Equal("100000", TestContext.Query(first, "page_size"));
        Assert.Equal("1", TestContext.Query(first, "page"));
        Assert.Equal("2", TestContext.Query(handler.Requests[1], "page"));

        // 🔒 The key travels as the x-api-key HEADER, never in the URL.
        Assert.All(handler.ApiKeyHeaders, h => Assert.Equal(SecretKey, h));
        Assert.All(handler.Requests, u => Assert.DoesNotContain(SecretKey, u.ToString()));
        Assert.All(handler.Requests, u => Assert.Equal(string.Empty, TestContext.Query(u, "api_key")));
    }

    [Fact]
    public async Task PageSizeIsClampedToTheVendorMaximum()
    {
        var settings = Settings();
        settings.PageSize = 500_000;
        var (reader, handler) = Build("aeso_load", settings, (_, _) => (HttpStatusCode.OK, Envelope(false)));

        await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None);

        Assert.Equal("100000", TestContext.Query(handler.Requests[0], "page_size"));
    }

    [Fact]
    public async Task AKeyRepeatedAcrossPagesFailsTheUnit()
    {
        var (reader, _) = Build("aeso_load", Settings(), (_, n) => n switch
        {
            1 => (HttpStatusCode.OK, Envelope(true, LoadRow(7), LoadRow(8))),
            _ => (HttpStatusCode.OK, Envelope(false, LoadRow(8)))
        });

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Contains("interval_start_utc", ex.Message);
        Assert.Contains("page 2", ex.Message);
    }

    [Fact]
    public async Task AKeyRepeatedWithinAPageFailsTheUnit()
    {
        var (reader, _) = Build("aeso_load", Settings(),
            (_, _) => (HttpStatusCode.OK, Envelope(false, LoadRow(7), LoadRow(7))));

        await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
    }

    [Fact]
    public async Task MoreThanMaxPagesFailsTheUnit()
    {
        var hour = 6;
        var (reader, handler) = Build("aeso_load", Settings(maxPages: 2),
            (_, _) => (HttpStatusCode.OK, Envelope(true, LoadRow(++hour))));

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Contains("MaxPages", ex.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task AMissingHasNextPageFlagFailsRatherThanAssumingTheEnd()
    {
        var (reader, _) = Build("aeso_load", Settings(),
            (_, _) => (HttpStatusCode.OK, "{\"status_code\":200,\"data\":[" + LoadRow(7) + "]}"));

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Contains("hasNextPage", ex.Message);
    }

    [Fact]
    public async Task HasNextPageOnAnEmptyPageFails()
    {
        var (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(true)));
        await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
    }

    // ----------------------------------------------------------------- status matrix

    [Fact]
    public async Task AnEmpty200IsALegitimateEmptyRead()
    {
        var (reader, handler) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false)));

        var rows = await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None);

        Assert.Empty(rows);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Http400FailsWithoutRetryAndNeverQuotesTheKey()
    {
        // GridStatus answers an INVALID key with 400; assume the worst — that it echoes the key.
        var (reader, handler) = Build("aeso_load", Settings(),
            (_, _) => (HttpStatusCode.BadRequest, $"{{\"detail\":\"Invalid API key. Got {SecretKey}\"}}"),
            withRetryPolicy: true);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));

        Assert.Single(handler.Requests);                       // never retried
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Contains("400", ex.Message);
        Assert.Contains("Invalid API key", ex.Message);
        Assert.DoesNotContain(SecretKey, ex.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task DeterministicClientErrorsAreNotRetried(HttpStatusCode status)
    {
        var (reader, handler) = Build("aeso_load", Settings(),
            (_, _) => (status, "{\"detail\":\"no\"}"), withRetryPolicy: true);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Single(handler.Requests);
        Assert.Equal(status, ex.StatusCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task TransientStatusesAreRetried(HttpStatusCode status)
    {
        var (reader, handler) = Build("aeso_load", Settings(), (_, n) => n == 1
            ? (status, "{\"detail\":\"busy\"}")
            : (HttpStatusCode.OK, Envelope(false, LoadRow(7))), withRetryPolicy: true);

        var rows = await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None);

        Assert.Single(rows);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ExhaustedRetriesFailTheUnitWithoutTheKey()
    {
        var (reader, handler) = Build("aeso_load", Settings(),
            (_, _) => (HttpStatusCode.ServiceUnavailable, $"upstream said x-api-key: {SecretKey}"),
            withRetryPolicy: true);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Equal(4, handler.Requests.Count); // 1 + RetryCount 3
        Assert.Contains("503", ex.Message);
        Assert.DoesNotContain(SecretKey, ex.ToString());
    }

    [Fact]
    public async Task AnEnvelopeStatusCodeOtherThan200Fails()
    {
        var (reader, _) = Build("aeso_load", Settings(),
            (_, _) => (HttpStatusCode.OK, Envelope(false).Replace("\"status_code\":200", "\"status_code\":500")));
        await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
    }

    // -------------------------------------------------------------------- validation

    [Fact]
    public async Task ARowOutsideTheRequestedWindowFailsTheUnit()
    {
        // 06:00Z is the inclusive start; 05:00Z precedes it (a vendor that ignored the window).
        var (reader, _) = Build("aeso_load", Settings(),
            (_, _) => (HttpStatusCode.OK, Envelope(false, LoadRow(7), LoadRow(5))));

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Contains("outside the requested window", ex.Message);
    }

    [Fact]
    public async Task TheWindowEndIsExclusive()
    {
        // Unit [07:00Z, 08:00Z): a row AT 08:00Z belongs to the next unit.
        var (reader, _) = Build("aeso_load", Settings(),
            (_, _) => (HttpStatusCode.OK, Envelope(false, LoadRow(7), LoadRow(8))));

        await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load", Utc(2026, 11, 18, 7), Utc(2026, 11, 18, 8)), CancellationToken.None));
    }

    [Fact]
    public async Task TheWindowCheckIsSkippedForEiaWhosePeriodPrecedesTheWindow()
    {
        var row = FullRow("eia_monthly_generator_inventory_operating",
            ("gs_entity_id", "\"E1\""), ("period", "\"2026-05-01\""), ("entity_id", "7"),
            ("operating_month", "4"), ("operating_year", "2001"));
        var (reader, _) = Build("eia_monthly_generator_inventory_operating", Settings(),
            (_, _) => (HttpStatusCode.OK, Envelope(false, row)));

        var rows = await reader.ReadAsync(
            Unit("eia_monthly_generator_inventory_operating", Utc(2026, 5, 23, 5), Utc(2026, 11, 20, 6)),
            CancellationToken.None);

        var r = Assert.Single(rows);
        Assert.Equal(new DateTime(2026, 5, 1), r.Values[Col("eia_monthly_generator_inventory_operating", "period")]);
        Assert.Equal((byte)4, r.Values[Col("eia_monthly_generator_inventory_operating", "operating_month")]);
        Assert.Equal((short)2001, r.Values[Col("eia_monthly_generator_inventory_operating", "operating_year")]);
        Assert.Equal(7, r.Values[Col("eia_monthly_generator_inventory_operating", "entity_id")]);
    }

    [Fact]
    public async Task AnUnknownFieldFailsTheUnitNamingIt()
    {
        var (reader, _) = Build("aeso_load", Settings(),
            (_, _) => (HttpStatusCode.OK, Envelope(false, LoadRow(7, ",\"brand_new_column\":1"))));

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Contains("brand_new_column", ex.Message);
    }

    [Fact]
    public async Task AnUnknownFieldIsToleratedWhenTheFlagIsOff()
    {
        var (reader, _) = Build("aeso_load", Settings(failOnUnknown: false),
            (_, _) => (HttpStatusCode.OK, Envelope(false, LoadRow(7, ",\"brand_new_column\":1"))));

        var rows = await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None);
        Assert.Single(rows);
    }

    [Fact]
    public async Task ANullKeyFailsTheUnit()
    {
        var row = LoadRow(7).Replace("\"interval_start_utc\":\"2026-11-18T07:00:00+00:00\"", "\"interval_start_utc\":null");
        var (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, row)));

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Contains("interval_start_utc", ex.Message);
    }

    [Fact]
    public async Task AMissingKeyFailsButANonKeyColumnMissingFromOneRowIsNull()
    {
        var noKey = FullRow("aeso_load", ("interval_start_utc", null));
        var (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, noKey)));
        await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));

        // `load` absent from ONE row while another row on the page carries it: NULL for that row.
        var noLoad = FullRow("aeso_load", ("interval_start_utc", "\"2026-11-18T08:00:00+00:00\""), ("load", null));
        (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, LoadRow(7), noLoad)));
        var rows = await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None);
        Assert.Equal(DBNull.Value, rows[1].Values[Col("aeso_load", "load")]);
        Assert.Equal(9876.5, rows[0].Values[Col("aeso_load", "load")]);
    }

    [Fact]
    public async Task ANonKeyColumnAbsentFromEveryRowOfAPageFailsTheUnit()
    {
        // The merge's EXCEPT update would otherwise overwrite every stored `load` with NULL.
        var a = FullRow("aeso_load", ("interval_start_utc", "\"2026-11-18T07:00:00+00:00\""), ("load", null));
        var b = FullRow("aeso_load", ("interval_start_utc", "\"2026-11-18T08:00:00+00:00\""), ("load", null));
        var (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, a, b)));

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Contains("load", ex.Message);
        Assert.Contains("absent from all 2 row(s)", ex.Message);
    }

    [Fact]
    public async Task AColumnPresentAsJsonNullOnEveryRowIsNotAbsent()
    {
        // Explicit null is the vendor saying "no value" — a legitimate NULL, not a dropped field.
        var a = LoadRow(7).Replace("\"load\":9876.5", "\"load\":null");
        var (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, a)));
        Assert.Single(await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
    }

    [Fact]
    public async Task EveryNonKeyColumnOfEveryDatasetIsCheckedForPresence()
    {
        foreach (var d in GridStatusIODescriptors.All)
        {
            var column = d.Table.Columns.FirstOrDefault(c => !c.IsKey && c.Source == GridStatusIOColumnSource.Json);
            if (column is null) continue;
            var row = FullRow(d.Name, (column.JsonName!, null));
            var (reader, _) = Build(d.Name, Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, row)));

            var unit = Unit(d.Name);
            var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(() => reader.ReadAsync(
                new GridStatusIOWorkUnit
                {
                    Dataset = d, StartUtc = Utc(2000, 1, 1), EndUtc = Utc(2100, 1, 1),
                    ReportDay = unit.ReportDay, IsHot = true, ResumeKey = "k", Label = "all"
                }, CancellationToken.None));
            Assert.Contains(column.JsonName!, ex.Message);
        }
    }

    [Fact]
    public async Task AVarcharLongerThanItsColumnFailsRatherThanTruncating()
    {
        var row = FullRow("pjm_lmp_day_ahead_hourly", ("location", "\"PJM-RTO\""),
            ("location_short_name", $"\"{new string('x', 51)}\""));
        var (reader, _) = Build("pjm_lmp_day_ahead_hourly", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, row)));

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("pjm_lmp_day_ahead_hourly"), CancellationToken.None));
        Assert.Contains("VARCHAR(50)", ex.Message);
    }

    [Fact]
    public async Task AVarcharAtExactlyItsLengthIsAccepted()
    {
        var row = FullRow("pjm_lmp_day_ahead_hourly", ("location", "\"PJM-RTO\""),
            ("location_short_name", $"\"{new string('x', 50)}\""), ("location_id", "\"51217\""));
        var (reader, _) = Build("pjm_lmp_day_ahead_hourly", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, row)));

        var r = Assert.Single(await reader.ReadAsync(Unit("pjm_lmp_day_ahead_hourly"), CancellationToken.None));
        Assert.Equal(51217, r.Values[Col("pjm_lmp_day_ahead_hourly", "location_id")]);
    }

    [Theory]
    [InlineData("operating_month", "256")]   // TINYINT
    [InlineData("operating_month", "-1")]
    [InlineData("operating_year", "40000")]  // SMALLINT
    [InlineData("entity_id", "3000000000")]  // INT
    [InlineData("entity_id", "1.5")]         // not an integer
    public async Task IntegerColumnsAreRangeChecked(string column, string value)
    {
        var row = FullRow("eia_monthly_generator_inventory_operating", (column, value));
        var (reader, _) = Build("eia_monthly_generator_inventory_operating", Settings(),
            (_, _) => (HttpStatusCode.OK, Envelope(false, row)));

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("eia_monthly_generator_inventory_operating"), CancellationToken.None));
        Assert.Contains(column, ex.Message);
    }

    // ----------------------------------------------------------------------- parsing

    [Fact]
    public async Task LocalColumnsStoreTheWallClockAndUtcColumnsTheInstant()
    {
        // interval_end_utc is given with a non-UTC offset on purpose: it must still land as UTC.
        var row = "{\"interval_start_local\":\"2026-11-18T00:00:00-07:00\"," +
                  "\"interval_start_utc\":\"2026-11-18T07:00:00+00:00\"," +
                  "\"interval_end_local\":\"2026-11-18T01:00:00-07:00\"," +
                  "\"interval_end_utc\":\"2026-11-18T02:00:00-06:00\",\"load\":\"12.25\"}";
        var (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, row)));

        var r = Assert.Single(await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));

        Assert.Equal(new DateTime(2026, 11, 18, 0, 0, 0), r.Values[Col("aeso_load", "interval_start_local")]);
        Assert.Equal(new DateTime(2026, 11, 18, 7, 0, 0), r.Values[Col("aeso_load", "interval_start_utc")]);
        Assert.Equal(new DateTime(2026, 11, 18, 1, 0, 0), r.Values[Col("aeso_load", "interval_end_local")]);
        Assert.Equal(new DateTime(2026, 11, 18, 8, 0, 0), r.Values[Col("aeso_load", "interval_end_utc")]);
        Assert.Equal(12.25, r.Values[Col("aeso_load", "load")]);    // numeric string
    }

    [Fact]
    public async Task AnOffsetlessTimestampIsUtcNeverMachineLocal()
    {
        var row = FullRow("aeso_load", ("interval_start_utc", "\"2026-11-18T07:00:00\""));
        var (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, row)));

        var r = Assert.Single(await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Equal(new DateTime(2026, 11, 18, 7, 0, 0), r.Values[Col("aeso_load", "interval_start_utc")]);
    }

    [Fact]
    public async Task DottedNyisoFieldsMapToUnderscoredColumns()
    {
        var row = FullRow("nyiso_standardized_hourly",
            ("interval_start_local", "\"2026-11-18T12:00:00-05:00\""), ("interval_start_utc", "\"2026-11-18T17:00:00+00:00\""),
            ("load.capitl", "1234.5"), ("load_forecast.load_forecast", "20000"));
        var (reader, _) = Build("nyiso_standardized_hourly", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, row)));

        var r = Assert.Single(await reader.ReadAsync(
            Unit("nyiso_standardized_hourly", Utc(2026, 11, 18, 17), Utc(2026, 11, 18, 18)), CancellationToken.None));

        Assert.Equal(1234.5, r.Values[Col("nyiso_standardized_hourly", "load_capitl")]);
        Assert.Equal(20000d, r.Values[Col("nyiso_standardized_hourly", "load_forecast_load_forecast")]);
    }

    [Fact]
    public async Task AnUnderscoredSpellingOfADottedFieldIsUnknown()
    {
        // The registry maps the vendor's DOTTED name; an underscored one is a different field.
        var row = FullRow("nyiso_standardized_hourly",
            ("interval_start_utc", "\"2026-11-18T17:00:00+00:00\""), ("load_capitl", "1"));
        var (reader, _) = Build("nyiso_standardized_hourly", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, row)));

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(() => reader.ReadAsync(
            Unit("nyiso_standardized_hourly", Utc(2026, 11, 18, 17), Utc(2026, 11, 18, 18)), CancellationToken.None));
        Assert.Contains("unknown field 'load_capitl'", ex.Message);
    }

    [Fact]
    public async Task ForecastRowsCarryTheReportDayAtFiveAm()
    {
        var row = FullRow("ercot_load_by_forecast_zone", ("interval_start_utc", "\"2026-11-20T06:00:00+00:00\""));
        var (reader, _) = Build("ercot_load_by_forecast_zone", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, row)));

        var r = Assert.Single(await reader.ReadAsync(
            Unit("ercot_load_by_forecast_zone", Utc(2026, 11, 18, 6), Utc(2026, 11, 26, 6)), CancellationToken.None));

        Assert.Equal(new DateTime(2026, 11, 19, 5, 0, 0), r.Values[Col("ercot_load_by_forecast_zone", "ReportDate")]);
    }

    [Fact]
    public async Task ANonNumericFloatFailsAndJsonNullIsDbNull()
    {
        var bad = LoadRow(7).Replace("\"load\":9876.5", "\"load\":\"n/a\"");
        var (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, bad)));
        await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));

        var nul = LoadRow(7).Replace("\"load\":9876.5", "\"load\":null");
        (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, nul)));
        var r = Assert.Single(await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Equal(DBNull.Value, r.Values[Col("aeso_load", "load")]);
    }

    // ------------------------------------------------------------- request shaping

    [Fact]
    public async Task FiltersAreSentAsUrlEncodedNameValuePairs()
    {
        var (reader, handler) = Build("ercot_spp_real_time_15_min", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false)));

        await reader.ReadAsync(Unit("ercot_spp_real_time_15_min", Utc(2026, 11, 18, 7), Utc(2026, 11, 18, 8)),
            CancellationToken.None);

        var uri = handler.Requests[0];
        Assert.Equal("location_type", TestContext.Query(uri, "filter_column"));
        Assert.Equal("Resource Node", TestContext.Query(uri, "filter_value"));
        Assert.Equal("!=", TestContext.Query(uri, "filter_operator"));
        Assert.Contains("filter_value=Resource%20Node", uri.OriginalString);
        Assert.DoesNotContain(" ", uri.OriginalString);
    }

    [Theory]
    [InlineData("pjm_lmp_day_ahead_hourly", "location_type", "ZONE,HUB", "in")]
    [InlineData("miso_lmp_day_ahead_hourly", "location_type", "Hub", "")]
    [InlineData("ercot_lmp_by_settlement_point", "location", "HB_NORTH,HB_HOUSTON,HB_SOUTH,HB_WEST,PLN_ALL", "in")]
    [InlineData("caiso_lmp_day_ahead_hourly", "location_type", "Trading Hub,Node", "in")]
    public void DescriptorFiltersAreCopiedExactlyFromTheDesign(string dataset, string column, string value, string op)
    {
        var p = GridStatusIODescriptors.Find(dataset)!.Parameters.ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal(column, p["filter_column"]);
        Assert.Equal(value, p["filter_value"]);
        if (op.Length == 0) Assert.False(p.ContainsKey("filter_operator"));
        else Assert.Equal(op, p["filter_operator"]);
    }

    [Fact]
    public void LatestOnlyForecastsAskForPublishTimeLatestAndAllVintageOnesDoNot()
    {
        Assert.Contains(GridStatusIODescriptors.Find("caiso_load_forecast")!.Parameters,
            kv => kv.Key == "publish_time" && kv.Value == "latest");
        Assert.Empty(GridStatusIODescriptors.Find("pjm_load_forecast_hourly")!.Parameters);
        Assert.Empty(GridStatusIODescriptors.Find("aeso_load_forecast")!.Parameters);
    }

    [Fact]
    public async Task RequestsAreSpacedByRequestDelayMs()
    {
        var settings = Settings();
        settings.RequestDelayMs = 150;
        var (reader, _) = Build("aeso_load", settings, (_, n) => n == 1
            ? (HttpStatusCode.OK, Envelope(true, LoadRow(7)))
            : (HttpStatusCode.OK, Envelope(false, LoadRow(8))));

        var sw = Stopwatch.StartNew();
        await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None);
        Assert.True(sw.ElapsedMilliseconds >= 120, $"two requests took only {sw.ElapsedMilliseconds}ms");
    }

    // ------------------------------------------------------------ empty-read matrix

    private static GridStatusIOWorkUnit WithHot(GridStatusIOWorkUnit u, bool hot) => new()
    {
        Dataset = u.Dataset, StartUtc = u.StartUtc, EndUtc = u.EndUtc, ReportDay = u.ReportDay,
        IsHot = hot, ResumeKey = u.ResumeKey, Label = u.Label
    };

    [Fact]
    public async Task AnEmptySettledIntervalUnitFailsSoTheWindowIsNotLostForever()
    {
        var (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false)));
        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(WithHot(Unit("aeso_load"), hot: false), CancellationToken.None));
        Assert.Contains("expected rows for a past window", ex.Message);
        Assert.Contains("vendor returned none", ex.Message);
    }

    [Fact]
    public async Task AnEmptyHotIntervalUnitSucceeds()
    {
        var (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false)));
        Assert.Empty(await reader.ReadAsync(WithHot(Unit("aeso_load"), hot: true), CancellationToken.None));
    }

    [Fact]
    public async Task AnEmptySnapshotFailsEvenThoughItsKeyIsPerDay()
    {
        var (reader, _) = Build("caiso_load_forecast", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false)));
        await Assert.ThrowsAsync<GridStatusIOContractException>(() => reader.ReadAsync(
            WithHot(Unit("caiso_load_forecast"), hot: true), CancellationToken.None));
        await Assert.ThrowsAsync<GridStatusIOContractException>(() => reader.ReadAsync(
            WithHot(Unit("caiso_load_forecast"), hot: false), CancellationToken.None));
    }

    [Theory]
    [InlineData("eia_monthly_generator_inventory_retired")]
    [InlineData("eia_monthly_generator_inventory_planned")]
    [InlineData("eia_monthly_generator_inventory_operating")]
    [InlineData("eia_monthly_generator_inventory_canceled_or_postponed")]
    public async Task AnEmptyEiaSnapshotSucceeds(string dataset)
    {
        Assert.False(GridStatusIODescriptors.Find(dataset)!.ExpectsRows);
        var (reader, _) = Build(dataset, Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false)));
        Assert.Empty(await reader.ReadAsync(WithHot(Unit(dataset), hot: false), CancellationToken.None));
    }

    [Fact]
    public void OnlyTheFourEiaDatasetsMayBeEmpty() =>
        Assert.Equal(
            GridStatusIODescriptors.All.Where(d => d.Name.StartsWith("eia_", StringComparison.Ordinal)).Select(d => d.Name),
            GridStatusIODescriptors.All.Where(d => !d.ExpectsRows).Select(d => d.Name));

    // --------------------------------------------------------------------- redirects

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task ARedirectFailsTheUnitUnretriedAndNamesItWithoutTheQueryString(HttpStatusCode status)
    {
        var settings = Settings();
        var stub = new StubHandler((_, _) =>
        {
            var r = new HttpResponseMessage(status);
            r.Headers.Location = new Uri($"https://elsewhere.example/login?next=x&api_key={SecretKey}");
            return r;
        });
        var handler = new PolicyHttpMessageHandler(GridStatusIOHttp.Build(
            settings.RetryCount, settings.RetryDelayMs, settings.HttpTimeoutSeconds, NullLogger.Instance)) { InnerHandler = stub };
        var reader = new GridStatusIOSourceReader(GridStatusIODescriptors.Find("aeso_load")!, new HttpClient(handler),
            settings, new GridStatusIORequestThrottle(0, TimeProvider.System), NullLogger.Instance);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));

        Assert.Single(stub.Requests);
        Assert.Contains("redirect", ex.Message);
        Assert.Contains("https://elsewhere.example/login", ex.Message);
        Assert.DoesNotContain("next=", ex.Message);
        Assert.DoesNotContain(SecretKey, ex.ToString());
    }

    [Fact]
    public void TheRegisteredClientNeverFollowsRedirects()
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(RepoPaths.AppSettings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<DataLoader.Core.Configuration.ISeeDbParamStore>(new NoParams());
        new GridStatusIOModule().RegisterServices(services, configuration);

        using var sp = services.BuildServiceProvider();
        var factory = sp.GetRequiredService<IHttpMessageHandlerFactory>();

        HttpMessageHandler? h = factory.CreateHandler(GridStatusIOModule.HttpClientName);
        while (h is DelegatingHandler d) h = d.InnerHandler;

        var primary = Assert.IsType<HttpClientHandler>(h);
        Assert.False(primary.AllowAutoRedirect);
    }

    private sealed class NoParams : DataLoader.Core.Configuration.ISeeDbParamStore
    {
        public string? GetParam(string loaderName, string paramName) => "k";
    }

    // ------------------------------------------------------------ body-level retries

    [Fact]
    public async Task ATruncatedBodyIsRetriedAndThenSucceeds()
    {
        var good = Envelope(false, LoadRow(7));
        var (reader, handler) = Build("aeso_load", Settings(), (_, n) => n == 1
            ? (HttpStatusCode.OK, good[..(good.Length / 2)])
            : (HttpStatusCode.OK, good));

        Assert.Single(await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ABodyTruncatedEveryTimeFailsAfterTheRetries()
    {
        var good = Envelope(false, LoadRow(7));
        var (reader, handler) = Build("aeso_load", Settings(),
            (_, _) => (HttpStatusCode.OK, good[..(good.Length / 2)]));

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Equal(4, handler.Requests.Count); // 1 + RetryCount 3
        Assert.Contains("gave up after 4 attempt(s)", ex.Message);
    }

    [Fact]
    public async Task AnIOExceptionMidBodyIsRetried()
    {
        var good = Envelope(false, LoadRow(7));
        var stub = new StubHandler((_, n) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = n == 1 ? new BrokenContent(good[..20]) : new StringContent(good)
        });
        var reader = new GridStatusIOSourceReader(GridStatusIODescriptors.Find("aeso_load")!, new HttpClient(stub),
            Settings(), new GridStatusIORequestThrottle(0, TimeProvider.System), NullLogger.Instance);

        Assert.Single(await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task AStalledBodyIsBoundedByHttpTimeoutSecondsAndRetried()
    {
        var settings = Settings();
        settings.HttpTimeoutSeconds = 1;
        settings.RetryCount = 1;
        var good = Envelope(false, LoadRow(7));
        var stub = new StubHandler((_, n) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = n == 1 ? new BrokenContent(good[..20], stall: true) : new StringContent(good)
        });
        var reader = new GridStatusIOSourceReader(GridStatusIODescriptors.Find("aeso_load")!, new HttpClient(stub),
            settings, new GridStatusIORequestThrottle(0, TimeProvider.System), NullLogger.Instance);

        var sw = Stopwatch.StartNew();
        Assert.Single(await reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
        Assert.Equal(2, stub.Requests.Count);
        Assert.InRange(sw.Elapsed.TotalSeconds, 0.9, 20);
    }

    [Fact]
    public async Task ARunCancellationDuringTheBodyIsNotRetried()
    {
        using var cts = new CancellationTokenSource();
        var good = Envelope(false, LoadRow(7));
        var stub = new StubHandler((_, _) =>
        {
            cts.CancelAfter(50);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new BrokenContent(good[..20], stall: true) };
        });
        var reader = new GridStatusIOSourceReader(GridStatusIODescriptors.Find("aeso_load")!, new HttpClient(stub),
            Settings(), new GridStatusIORequestThrottle(0, TimeProvider.System), NullLogger.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(Unit("aeso_load"), cts.Token));
        Assert.Single(stub.Requests);
    }

    // -------------------------------------------------- SQL-equivalent key comparison

    [Fact]
    public async Task KeysThatDifferOnlyInCaseOrTrailingSpacesAreDuplicatesAsInSql()
    {
        var a = FullRow("pjm_lmp_day_ahead_hourly", ("location", "\"Hub_A\""));
        var b = FullRow("pjm_lmp_day_ahead_hourly", ("location", "\"HUB_A \""));
        var (reader, _) = Build("pjm_lmp_day_ahead_hourly", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, a, b)));

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("pjm_lmp_day_ahead_hourly"), CancellationToken.None));
        Assert.Contains("already returned", ex.Message);
    }

    [Fact]
    public async Task KeysThatDifferBelowDatetimePrecisionAreDuplicatesAsInSql()
    {
        var a = FullRow("aeso_load", ("interval_start_utc", "\"2026-11-18T10:00:00.0001+00:00\""));
        var b = FullRow("aeso_load", ("interval_start_utc", "\"2026-11-18T10:00:00.0002+00:00\""));
        var (reader, _) = Build("aeso_load", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, a, b)));

        await Assert.ThrowsAsync<GridStatusIOContractException>(
            () => reader.ReadAsync(Unit("aeso_load"), CancellationToken.None));
    }

    [Fact]
    public async Task KeysThatSqlTellsApartStayDistinct()
    {
        var a = FullRow("pjm_lmp_day_ahead_hourly", ("location", "\"HUB_A\""));
        var b = FullRow("pjm_lmp_day_ahead_hourly", ("location", "\" HUB_A\""));   // leading space counts
        var c = FullRow("pjm_lmp_day_ahead_hourly", ("location", "\"HUB_A\""),
            ("interval_start_utc", "\"2026-11-18T07:00:00.010+00:00\""));          // 10 ms apart
        var (reader, _) = Build("pjm_lmp_day_ahead_hourly", Settings(), (_, _) => (HttpStatusCode.OK, Envelope(false, a, b, c)));

        Assert.Equal(3, (await reader.ReadAsync(Unit("pjm_lmp_day_ahead_hourly"), CancellationToken.None)).Count);
    }

    // ------------------------------------------------------------------- redaction

    [Fact]
    public void RedactionRemovesTheLiteralKeyAndKeyShapedText()
    {
        var text = $"failed: {SecretKey} / x-api-key: {SecretKey} / https://h/q?api_key={SecretKey}";
        var redacted = GridStatusIOHttp.Redact(text, SecretKey);
        Assert.DoesNotContain(SecretKey, redacted);
        Assert.Contains("failed", redacted);
    }
}
