using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.GridStatusIO.Tests;

/// <summary>
/// Test-gate additions: behaviours of docs/design/GridStatusIO.md §4-§5 that the original suite
/// proved only on the happy path or not at all — log-surface secrecy, ReportDate placement,
/// reader-to-TVP value types for all 44 tables, provider-built units through the empty-read
/// matrix, request bounds on DST days, the per-attempt header timeout, and the budget as an
/// upper bound on a real worst case.
/// </summary>
public class GridStatusIOGateTests
{
    private const string SecretKey = "gsk_GATE_0a1b2c3d4e5f6789";

    private static GridStatusIOSettings Settings() => new()
    {
        BaseUrl = "https://example.invalid/v1",
        ApiKey = SecretKey,
        RequestDelayMs = 0,
        RetryCount = 3,
        RetryDelayMs = 1,
        HttpTimeoutSeconds = 30,
        FailOnUnknownColumns = true,
        MaxPages = 50
    };

    private static DateTime Utc(int y, int m, int d, int h = 0, int min = 0) => new(y, m, d, h, min, 0, DateTimeKind.Utc);

    private static string Envelope(bool hasNext, params string[] rows) =>
        "{\"status_code\":200,\"data\":[" + string.Join(",", rows) + "]," +
        "\"meta\":{\"page\":1,\"limit\":null,\"page_size\":100000,\"hasNextPage\":" + (hasNext ? "true" : "false") +
        ",\"cursor\":null},\"dataset_metadata\":{}}";

    /// <summary>Every registry JSON field with a type-appropriate default; C# null OMITS a field.</summary>
    private static string FullRow(string dataset, params (string Field, string? Json)[] overrides)
    {
        var map = overrides.ToDictionary(o => o.Field, o => o.Json);
        var parts = new List<string>();
        foreach (var c in GridStatusIODescriptors.Find(dataset)!.Table.Columns.Where(c => c.JsonName is not null))
        {
            var json = map.TryGetValue(c.JsonName!, out var o) ? o : c.SqlType switch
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

    private static GridStatusIOWorkUnit Unit(string dataset, DateTime start, DateTime end, bool hot = true,
        DateTime? reportDay = null) => new()
    {
        Dataset = GridStatusIODescriptors.Find(dataset)!,
        StartUtc = start,
        EndUtc = end,
        ReportDay = reportDay ?? new DateTime(2026, 11, 19),
        IsHot = hot,
        ResumeKey = "k",
        Label = "gate"
    };

    private static GridStatusIOWorkUnit Wide(string dataset, bool hot = true) =>
        Unit(dataset, Utc(2000, 1, 1), Utc(2100, 1, 1), hot);

    private static GridStatusIOSourceReader Reader(
        string dataset, GridStatusIOSettings settings, HttpMessageHandler transport,
        bool withRetryPolicy = false, ILogger? logger = null)
    {
        var log = logger ?? NullLogger.Instance;
        HttpMessageHandler handler = transport;
        if (withRetryPolicy)
            handler = new PolicyHttpMessageHandler(
                GridStatusIOHttp.Build(settings.RetryCount, settings.RetryDelayMs, settings.HttpTimeoutSeconds, log, settings.ApiKey))
            { InnerHandler = transport };

        return new GridStatusIOSourceReader(
            GridStatusIODescriptors.Find(dataset)!, new HttpClient(handler), settings,
            new GridStatusIORequestThrottle(settings.RequestDelayMs, TimeProvider.System), log);
    }

    private static StubHandler Answer(Func<int, (HttpStatusCode, string)> respond) =>
        new((_, n) => respond(n));

    private static int Col(string dataset, string column) =>
        Array.FindIndex(GridStatusIODescriptors.Find(dataset)!.Table.Columns, c => c.SqlName == column);

    // ===================================================================== 🔒 log surface

    /// <summary>Records every formatted message AND exception text that reaches a logger.</summary>
    private sealed class CapturingLogger : ILogger
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;   // Debug included: the URI line too
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex,
            Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add($"{level}: {formatter(state, ex)} {ex}");
        }
    }

    /// <summary>A transport that throws or answers per call number.</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<int, CancellationToken, Task<HttpResponseMessage>> _script;
        public int Calls;
        public ScriptedHandler(Func<int, CancellationToken, Task<HttpResponseMessage>> script) => _script = script;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            _script(Interlocked.Increment(ref Calls), ct);
    }

    private sealed class ThrowingContent : HttpContent
    {
        private readonly Exception _ex;
        public ThrowingContent(Exception ex) => _ex = ex;
        protected override Task SerializeToStreamAsync(Stream s, TransportContext? c) => throw _ex;
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromException<Stream>(_ex);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Fact]
    public async Task TheApiKeyNeverReachesALogLineOnAnyRetryOrFailurePath()
    {
        var log = new CapturingLogger();
        var good = Envelope(false, FullRow("aeso_load", ("interval_start_utc", "\"2026-11-18T07:00:00+00:00\""),
            ("brand_new_field", "1")));

        // Every path that logs: Polly retry on a transport exception (key-shaped text), Polly retry on
        // a 503 whose body echoes the key, the reader's body-level retry on an IOException quoting the
        // key, a truncated body, then the unknown-field warning and the debug URI line on success.
        var transport = new ScriptedHandler((n, _) => Task.FromResult(n switch
        {
            1 => throw new HttpRequestException($"connect failed; x-api-key: {SecretKey}"),
            2 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                 { Content = new StringContent($"{{\"detail\":\"busy, key {SecretKey}\"}}") },
            3 => new HttpResponseMessage(HttpStatusCode.OK)
                 { Content = new ThrowingContent(new IOException($"reset while sending x-api-key={SecretKey}")) },
            4 => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(good[..30]) },
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(good) }
        }));

        var settings = Settings();
        settings.FailOnUnknownColumns = false;
        var rows = await Reader("aeso_load", settings, transport, withRetryPolicy: true, logger: log)
            .ReadAsync(Wide("aeso_load"), CancellationToken.None);

        Assert.Single(rows);
        Assert.True(log.Lines.Count >= 4, $"expected the retry paths to log; got {log.Lines.Count} line(s)");
        Assert.All(log.Lines, l => Assert.DoesNotContain(SecretKey, l));
        // The configuration pass logs too and must not quote the key.
        GridStatusIOModule.WarnAboutConfiguration(settings, log);
        Assert.All(log.Lines, l => Assert.DoesNotContain(SecretKey, l));
    }

    /// <summary>
    /// FINDING (test gate, 2026-11-19): GridStatusIOHttp.Build's onRetry (GridStatusIOHttp.cs:37)
    /// redacts with ErrorTextRedactor only — it never receives the configured key, so a BARE key
    /// (no "x-api-key:"/"api_key=" prefix) in a transport exception message is logged verbatim.
    /// The reader's own paths use GridStatusIOHttp.Redact(text, ApiKey) and are safe. Low
    /// likelihood (.NET transport messages do not quote headers), but inconsistent with
    /// "🔒 Never in a log line". Un-skip once Build takes the key and uses Redact(…, apiKey).
    /// </summary>
    [Fact]
    public async Task APollyRetryNeverLogsABareKeyFromATransportException()
    {
        var log = new CapturingLogger();
        var good = Envelope(false, FullRow("aeso_load"));
        var transport = new ScriptedHandler((n, _) => Task.FromResult(n == 1
            ? throw new HttpRequestException($"connect failed {SecretKey}")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(good) }));

        Assert.Single(await Reader("aeso_load", Settings(), transport, withRetryPolicy: true, logger: log)
            .ReadAsync(Wide("aeso_load"), CancellationToken.None));
        Assert.All(log.Lines, l => Assert.DoesNotContain(SecretKey, l));
    }

    [Fact]
    public async Task A400NeverRetriesAndNeverLogsTheKeyEvenWhenTheVendorEchoesIt()
    {
        var log = new CapturingLogger();
        var transport = Answer(_ => (HttpStatusCode.BadRequest, $"{{\"detail\":\"Invalid API key {SecretKey}\"}}"));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Reader("aeso_load", Settings(), transport, withRetryPolicy: true, logger: log)
                .ReadAsync(Wide("aeso_load"), CancellationToken.None));

        Assert.Single(transport.Requests);
        Assert.DoesNotContain(SecretKey, ex.ToString());
        Assert.All(log.Lines, l => Assert.DoesNotContain(SecretKey, l));
        Assert.DoesNotContain(log.Lines, l => l.Contains("retry", StringComparison.OrdinalIgnoreCase));
    }

    // ================================================== 400 is never an empty read

    [Theory]
    [InlineData("aeso_load", true)]                                   // hot interval: empty would be OK
    [InlineData("eia_monthly_generator_inventory_operating", false)]  // ExpectsRows=false: empty would be OK
    public async Task A400FailsEvenWhereAnEmpty200WouldSucceed(string dataset, bool hot)
    {
        var transport = Answer(_ => (HttpStatusCode.BadRequest, "{\"detail\":\"Invalid API key.\"}"));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Reader(dataset, Settings(), transport, withRetryPolicy: true).ReadAsync(Wide(dataset, hot), CancellationToken.None));
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task ARedirectWithoutAPolicyIsStillAFailureNotAnEmptyRead()
    {
        // The 3xx guard is the reader's own, not a side effect of Polly or of the module wiring.
        var transport = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Found));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Reader("aeso_load", Settings(), transport).ReadAsync(Wide("aeso_load"), CancellationToken.None));
        Assert.Single(transport.Requests);
    }

    // ======================================= provider-built units through the empty matrix

    private static List<GridStatusIOWorkUnit> ProviderUnits(string dataset, DateTime nowUtc) =>
        new GridStatusIOWorkUnitProvider(GridStatusIODescriptors.Find(dataset)!, new GridStatusIOSettings(),
            new FixedClock(nowUtc), NullLogger.Instance).Build(TestContext.Run());

    [Theory]
    [InlineData("pjm_load")]                       // DailyIntervals
    [InlineData("ercot_spp_real_time_15_min")]     // HourlyIntervals
    [InlineData("caiso_lmp_day_ahead_hourly")]     // DayAhead
    public async Task OnRealUnitsTheReaderHonoursEachUnitsEmptyRule(string dataset)
    {
        // 2026-11-20 00:00 UTC = 18:00 CST: every DayAhead slot exists.
        var units = ProviderUnits(dataset, Utc(2026, 11, 20, 0));
        Assert.Contains(units, u => u.EmptyFails == true);

        foreach (var unit in units)
        {
            var reader = Reader(dataset, Settings(), Answer(_ => (HttpStatusCode.OK, Envelope(false))));
            if (unit.EmptyFails == true)
                await Assert.ThrowsAsync<GridStatusIOContractException>(() => reader.ReadAsync(unit, CancellationToken.None));
            else
                Assert.Empty(await reader.ReadAsync(unit, CancellationToken.None));
        }
    }

    [Fact]
    public async Task AnEmptyMultiDayHotCorrectionSpanFails()
    {
        // The hot span covers 9 past days; all empty is a vendor outage, never ingestion lag.
        var hot = ProviderUnits("pjm_load", Utc(2026, 11, 19, 18)).Single(u => u.IsHot);
        await Assert.ThrowsAsync<GridStatusIOContractException>(() =>
            Reader("pjm_load", Settings(), Answer(_ => (HttpStatusCode.OK, Envelope(false))))
                .ReadAsync(hot, CancellationToken.None));
    }

    [Fact]
    public async Task OnARealSnapshotUnitAnEmptyReadFails()
    {
        var unit = Assert.Single(ProviderUnits("pjm_load_forecast", Utc(2026, 11, 19, 18)));
        await Assert.ThrowsAsync<GridStatusIOContractException>(() =>
            Reader("pjm_load_forecast", Settings(), Answer(_ => (HttpStatusCode.OK, Envelope(false))))
                .ReadAsync(unit, CancellationToken.None));
    }

    // ======================================================= paging edge cases

    [Fact]
    public async Task EveryPageIsReadUntilTheFlagSaysStopAndNoRowIsDropped()
    {
        string Row(int h) => FullRow("aeso_load", ("interval_start_utc", $"\"2026-11-18T{h:00}:00:00+00:00\""));
        var transport = Answer(n => n switch
        {
            1 => (HttpStatusCode.OK, Envelope(true, Row(1), Row(2))),
            2 => (HttpStatusCode.OK, Envelope(true, Row(3))),
            _ => (HttpStatusCode.OK, Envelope(false, Row(4), Row(5)))
        });

        var rows = await Reader("aeso_load", Settings(), transport).ReadAsync(Wide("aeso_load"), CancellationToken.None);

        Assert.Equal(5, rows.Count);
        Assert.Equal(new[] { "1", "2", "3" }, transport.Requests.Select(u => TestContext.Query(u, "page")));
    }

    [Fact]
    public async Task AKeyRepeatedOnALaterNonAdjacentPageFailsAndNothingIsReturned()
    {
        string Row(int h) => FullRow("aeso_load", ("interval_start_utc", $"\"2026-11-18T{h:00}:00:00+00:00\""));
        var transport = Answer(n => n switch
        {
            1 => (HttpStatusCode.OK, Envelope(true, Row(1))),
            2 => (HttpStatusCode.OK, Envelope(true, Row(2))),
            _ => (HttpStatusCode.OK, Envelope(false, Row(1)))
        });

        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(() =>
            Reader("aeso_load", Settings(), transport).ReadAsync(Wide("aeso_load"), CancellationToken.None));
        Assert.Contains("page 3", ex.Message);
        Assert.Contains("already returned", ex.Message);
    }

    [Theory]
    [InlineData("{\"status_code\":200,\"meta\":{\"hasNextPage\":false}}")]
    [InlineData("{\"status_code\":200,\"data\":{},\"meta\":{\"hasNextPage\":false}}")]
    [InlineData("{\"status_code\":200,\"data\":[],\"meta\":{\"hasNextPage\":\"false\"}}")]
    [InlineData("[]")]
    public async Task AMalformedEnvelopeIsNotAnEmptyRead(string body)
    {
        // A hot unit (where a real empty read succeeds) — so passing here would mean the
        // malformed body was silently read as "no data".
        await Assert.ThrowsAsync<GridStatusIOContractException>(() =>
            Reader("aeso_load", Settings(), Answer(_ => (HttpStatusCode.OK, body)))
                .ReadAsync(Wide("aeso_load", hot: true), CancellationToken.None));
    }

    // ============================================== request bounds on DST days (end exclusive)

    [Theory]
    [InlineData(2026, 3, 8, "2026-03-08T06:00:00Z", "2026-03-09T05:00:00Z")]
    [InlineData(2026, 11, 1, "2026-11-01T05:00:00Z", "2026-11-02T06:00:00Z")]
    public void TheRequestForADstDayCarriesTheExactExclusiveUtcBounds(int y, int m, int d, string start, string end)
    {
        var day = new DateTime(y, m, d);
        var unit = Assert.Single(new GridStatusIOWorkUnitProvider(GridStatusIODescriptors.Find("pjm_load")!,
            new GridStatusIOSettings { BackfillFrom = day, BackfillTo = day },
            new FixedClock(Utc(2026, 11, 19, 10)), NullLogger.Instance)   // 04:00 CST: no scheduled daily units
            .Build(TestContext.Run()));

        var uri = new Uri(Reader("pjm_load", Settings(), Answer(_ => default)).BuildRequestUri(unit, 1));
        Assert.Equal(start, TestContext.Query(uri, "start_time"));
        Assert.Equal(end, TestContext.Query(uri, "end_time"));   // next Central midnight, not 23:59:59
    }

    [Fact]
    public async Task OnTheFallBackDayTheLastIntervalIsInsideAndTheNextMidnightIsOutside()
    {
        // 2026-11-01 is 25h: [05:00Z, next 06:00Z). 05:00Z on 11-02 would be inside under a
        // fixed −5 offset's END but is the 25th hour here; 06:00Z must be rejected (exclusive).
        var unit = Unit("aeso_load", Utc(2026, 11, 1, 5), Utc(2026, 11, 2, 6), hot: false);
        string Row(DateTime t) => FullRow("aeso_load", ("interval_start_utc", $"\"{t:yyyy-MM-dd'T'HH:mm:ss}+00:00\""));

        var inside = await Reader("aeso_load", Settings(),
                Answer(_ => (HttpStatusCode.OK, Envelope(false, Row(Utc(2026, 11, 1, 5)), Row(Utc(2026, 11, 2, 5))))))
            .ReadAsync(unit, CancellationToken.None);
        Assert.Equal(2, inside.Count);

        await Assert.ThrowsAsync<GridStatusIOContractException>(() =>
            Reader("aeso_load", Settings(), Answer(_ => (HttpStatusCode.OK, Envelope(false, Row(Utc(2026, 11, 2, 6))))))
                .ReadAsync(unit, CancellationToken.None));
    }

    // =========================================================== _local vs _utc

    [Fact]
    public void ExactlyTheLocalColumnsAreStoredAsWallClock()
    {
        foreach (var t in GridStatusIOColumns.All)
            foreach (var c in t.Columns.Where(c => c.SqlType == GridStatusIOSqlType.DateTime))
            {
                Assert.Equal(c.SqlName.EndsWith("_local", StringComparison.Ordinal), c.IsLocalWallClock);
                if (c.SqlName.EndsWith("_utc", StringComparison.Ordinal))
                    Assert.False(c.IsLocalWallClock, $"{t.Dataset}.{c.SqlName}");
            }

        // Every table that has a time index in UTC keys on it (never on a wall clock that repeats).
        foreach (var t in GridStatusIOColumns.All)
            Assert.DoesNotContain(t.Columns, c => c.IsKey && c.IsLocalWallClock);
    }

    [Fact]
    public async Task TheRepeatedFallBackHourKeepsBothRowsWithOneWallClockAndTwoInstants()
    {
        // 01:00 CDT (06:00Z) and 01:00 CST (07:00Z) share the wall clock 01:00.
        var a = FullRow("pjm_load", ("interval_start_local", "\"2026-11-01T01:00:00-05:00\""),
            ("interval_start_utc", "\"2026-11-01T06:00:00+00:00\""));
        var b = FullRow("pjm_load", ("interval_start_local", "\"2026-11-01T01:00:00-06:00\""),
            ("interval_start_utc", "\"2026-11-01T07:00:00+00:00\""));

        var rows = await Reader("pjm_load", Settings(), Answer(_ => (HttpStatusCode.OK, Envelope(false, a, b))))
            .ReadAsync(Unit("pjm_load", Utc(2026, 11, 1, 5), Utc(2026, 11, 2, 6)), CancellationToken.None);

        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(new DateTime(2026, 11, 1, 1, 0, 0), r.Values[Col("pjm_load", "interval_start_local")]));
        Assert.Equal(Utc(2026, 11, 1, 6), rows[0].Values[Col("pjm_load", "interval_start_utc")]);
        Assert.Equal(Utc(2026, 11, 1, 7), rows[1].Values[Col("pjm_load", "interval_start_utc")]);
    }

    [Fact]
    public async Task AnOffsetlessLocalValueIsStoredAsWrittenAndAnOffsetlessUtcValueIsUtc()
    {
        // Pins AssumeUniversal for both column kinds: under AssumeLocal on a non-UTC host the
        // _utc value would shift by the machine offset; the _local value must never shift.
        var row = FullRow("pjm_load", ("interval_start_local", "\"2026-11-18T01:00:00\""),
            ("interval_start_utc", "\"2026-11-18T07:00:00\""));
        var r = Assert.Single(await Reader("pjm_load", Settings(), Answer(_ => (HttpStatusCode.OK, Envelope(false, row))))
            .ReadAsync(Wide("pjm_load"), CancellationToken.None));

        Assert.Equal(new DateTime(2026, 11, 18, 1, 0, 0), r.Values[Col("pjm_load", "interval_start_local")]);
        Assert.Equal(new DateTime(2026, 11, 18, 7, 0, 0), r.Values[Col("pjm_load", "interval_start_utc")]);
        Assert.Equal(DateTimeKind.Unspecified, ((DateTime)r.Values[Col("pjm_load", "interval_start_utc")]).Kind);
    }

    // =================================================================== ReportDate

    [Fact]
    public void ReportDateIsOnExactlyTheEighteenForecastTablesAndNowhereElse()
    {
        var withReportDate = GridStatusIODescriptors.All.Where(d => d.Table.HasReportDate).ToList();
        Assert.Equal(18, withReportDate.Count);
        Assert.All(withReportDate, d =>
        {
            Assert.Equal(GridStatusIOMode.DailySnapshot, d.Mode);
            Assert.False(d.Name.StartsWith("eia_", StringComparison.Ordinal), d.Name);
        });

        foreach (var t in GridStatusIOColumns.All)
        {
            var rd = t.Columns.Where(c => c.SqlName == "ReportDate").ToList();
            if (!t.HasReportDate)
            {
                Assert.Empty(rd);
                Assert.DoesNotContain(t.Columns, c => c.Source == GridStatusIOColumnSource.ReportDate);
                continue;
            }

            var c = Assert.Single(rd);
            Assert.Equal(GridStatusIOColumnSource.ReportDate, c.Source);
            Assert.Null(c.JsonName);                       // never from the vendor
            Assert.False(c.IsKey);                         // a vintage is keyed by the vendor's key
            Assert.Equal(GridStatusIOSqlType.DateTime, c.SqlType);
            Assert.Equal("ReportDate", t.Columns[^1].SqlName);
        }

        // ercot_load_by_forecast_zone has no publish column but still gets ReportDate (§5).
        Assert.True(GridStatusIODescriptors.Find("ercot_load_by_forecast_zone")!.Table.HasReportDate);
    }

    [Fact]
    public async Task EveryForecastRowCarriesTheUnitsCentralReportDayAtFiveAndActualsRowsCarryNone()
    {
        var reportDay = new DateTime(2026, 11, 19);
        foreach (var d in GridStatusIODescriptors.All)
        {
            var r = Assert.Single(await Reader(d.Name, Settings(), Answer(_ => (HttpStatusCode.OK, Envelope(false, FullRow(d.Name)))))
                .ReadAsync(Unit(d.Name, Utc(2000, 1, 1), Utc(2100, 1, 1), reportDay: reportDay), CancellationToken.None));

            var idx = Col(d.Name, "ReportDate");
            if (d.Table.HasReportDate)
                Assert.Equal(new DateTime(2026, 11, 19, 5, 0, 0), r.Values[idx]);
            else
                Assert.Equal(-1, idx);
        }
    }

    [Fact]
    public void TheSnapshotReportDayIsTheCentralDateNotTheUtcDate()
    {
        // 2026-11-20 03:30 UTC is 2026-11-19 21:30 CST: the report day is the 19th.
        var unit = Assert.Single(ProviderUnits("caiso_load_forecast", Utc(2026, 11, 20, 3, 30)));
        Assert.Equal(new DateTime(2026, 11, 19), unit.ReportDay);
        Assert.Equal("caiso_load_forecast;report=2026-11-19", unit.Key);
        Assert.Equal(new DateTime(2026, 11, 19, 5, 0, 0), GridStatusIOTime.ReportDateValue(unit.ReportDay));
    }

    [Fact]
    public async Task AVendorFieldNamedReportDateCannotOverrideTheLoaderValue()
    {
        var row = FullRow("caiso_load_forecast", ("ReportDate", "\"1999-01-01T00:00:00+00:00\""));
        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(() =>
            Reader("caiso_load_forecast", Settings(), Answer(_ => (HttpStatusCode.OK, Envelope(false, row))))
                .ReadAsync(Wide("caiso_load_forecast"), CancellationToken.None));
        Assert.Contains("unknown field 'ReportDate'", ex.Message);
    }

    // ============================================ reader → sink DataTable, all 44 tables

    private sealed class ProbeSink : GridStatusIOTableSink
    {
        public ProbeSink(GridStatusIOTable t) : base(t, "Server=none", NullLogger.Instance) { }
        public System.Data.DataTable Build(IReadOnlyList<GridStatusIORow> rows) => BuildTable(rows);
    }

    [Fact]
    public async Task EveryValueTheReaderProducesHasExactlyTheSinkColumnsClrTypeForAll44Tables()
    {
        // The contract tests prove DataTable == 002 by name/order/type; this proves the VALUES
        // the row builder emits fit that DataTable without a silent conversion (e.g. a long
        // into a TINYINT column, or a DateTimeOffset into DATETIME).
        foreach (var d in GridStatusIODescriptors.All)
        {
            var rows = await Reader(d.Name, Settings(), Answer(_ => (HttpStatusCode.OK, Envelope(false, FullRow(d.Name)))))
                .ReadAsync(Wide(d.Name), CancellationToken.None);

            var dt = new ProbeSink(d.Table).Build(rows);
            Assert.Single(dt.Rows.Cast<System.Data.DataRow>());

            for (var i = 0; i < d.Table.Columns.Length; i++)
            {
                var v = rows[0].Values[i];
                Assert.False(v is DBNull, $"{d.Name}.{d.Table.Columns[i].SqlName} is NULL on a full row");
                Assert.True(v.GetType() == dt.Columns[i].DataType,
                    $"{d.Name}.{d.Table.Columns[i].SqlName}: value {v.GetType().Name}, DataTable {dt.Columns[i].DataType.Name}");
            }
        }
    }

    // ============================================================= value guards

    [Theory]
    [InlineData("\"NaN\"")]
    [InlineData("\"Infinity\"")]
    [InlineData("\"-Infinity\"")]
    public async Task ANonFiniteFloatFailsTheUnit(string value)
    {
        var row = FullRow("aeso_load", ("load", value));
        await Assert.ThrowsAsync<GridStatusIOContractException>(() =>
            Reader("aeso_load", Settings(), Answer(_ => (HttpStatusCode.OK, Envelope(false, row))))
                .ReadAsync(Wide("aeso_load"), CancellationToken.None));
    }

    [Fact]
    public async Task ADateTimeBeforeSqlDatetimeFloorFailsTheUnit()
    {
        var row = FullRow("aeso_load", ("interval_end_utc", "\"1700-01-01T00:00:00+00:00\""));
        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(() =>
            Reader("aeso_load", Settings(), Answer(_ => (HttpStatusCode.OK, Envelope(false, row))))
                .ReadAsync(Wide("aeso_load"), CancellationToken.None));
        Assert.Contains("1753", ex.Message);
    }

    [Fact]
    public async Task ANonKeyColumnAbsentFromEveryRowOfPageTwoFailsEvenIfPageOneHadIt()
    {
        var p1 = FullRow("aeso_load", ("interval_start_utc", "\"2026-11-18T07:00:00+00:00\""));
        var p2 = FullRow("aeso_load", ("interval_start_utc", "\"2026-11-18T08:00:00+00:00\""), ("load", null));
        var ex = await Assert.ThrowsAsync<GridStatusIOContractException>(() =>
            Reader("aeso_load", Settings(), Answer(n => (HttpStatusCode.OK, n == 1 ? Envelope(true, p1) : Envelope(false, p2))))
                .ReadAsync(Wide("aeso_load"), CancellationToken.None));
        Assert.Contains("page 2", ex.Message);
        Assert.Contains("load", ex.Message);
    }

    // ===================================================== timeouts and the budget

    [Fact]
    public async Task AHungHeaderAttemptTimesOutPerAttemptAndIsRetried()
    {
        var settings = Settings();
        settings.HttpTimeoutSeconds = 1;
        var good = Envelope(false, FullRow("aeso_load"));
        var transport = new ScriptedHandler(async (n, ct) =>
        {
            if (n == 1) await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(good) };
        });

        var sw = Stopwatch.StartNew();
        Assert.Single(await Reader("aeso_load", settings, transport, withRetryPolicy: true)
            .ReadAsync(Wide("aeso_load"), CancellationToken.None));
        Assert.Equal(2, transport.Calls);
        Assert.InRange(sw.Elapsed.TotalSeconds, 0.9, 20);
    }

    [Fact]
    public async Task TheWorstCaseFormulaIsAnUpperBoundOnARealAllLayersFailingPage()
    {
        // Odd calls hang until the per-attempt timeout (Polly retries them); even calls return
        // headers and then STALL the body (the reader's page loop retries them). Every layer
        // spends its full budget, and the unit must still fail inside WorstCaseSeconds.
        var settings = Settings();
        settings.HttpTimeoutSeconds = 1;
        settings.RetryCount = 1;
        settings.RetryDelayMs = 100;
        settings.RequestDelayMs = 0;

        var transport = new ScriptedHandler(async (n, ct) =>
        {
            if (n % 2 == 1) await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new BrokenContent("{\"data\":[", stall: true) };
        });

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<GridStatusIOContractException>(() =>
            Reader("aeso_load", settings, transport, withRetryPolicy: true).ReadAsync(Wide("aeso_load"), CancellationToken.None));
        sw.Stop();

        Assert.Equal(4, transport.Calls);   // 2 page attempts x (1 hung + 1 stalled)
        Assert.True(sw.Elapsed.TotalSeconds < GridStatusIOHttp.WorstCaseSeconds(settings),
            $"took {sw.Elapsed.TotalSeconds:N1}s but WorstCaseSeconds says {GridStatusIOHttp.WorstCaseSeconds(settings):N1}s");
        Assert.True(sw.Elapsed.TotalSeconds >= 4, "every layer should have spent its budget");
    }

    [Fact]
    public void TheWarningFiresExactlyWhenTheBudgetIsSmallerThanTheWorstCase()
    {
        var s = new GridStatusIOSettings { ApiKey = SecretKey, ConnectionString = "Server=x" };
        var worst = GridStatusIOHttp.WorstCaseSeconds(s);

        bool Warns(int budget)
        {
            s.WorkUnitTimeoutSeconds = budget;
            var log = new CapturingLogger();
            GridStatusIOModule.WarnAboutConfiguration(s, log);
            return log.Lines.Any(l => l.Contains("timeout budgets are inconsistent", StringComparison.Ordinal));
        }

        Assert.True(Warns((int)Math.Floor(worst)));
        Assert.False(Warns((int)Math.Ceiling(worst) + 1));
    }
}
