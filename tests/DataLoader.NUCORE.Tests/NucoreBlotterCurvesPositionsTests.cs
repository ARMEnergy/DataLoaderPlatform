using System.Net;
using System.Text;
using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.NUCORE.Tests;

/// <summary>
/// CurveScalars, RtHourlyPositions and TradeBlotterView (added 2026-12-08): their request
/// shapes, the two enumeration behaviours they introduced (a vendor-derived forward horizon
/// and an always-hot window), and the guard on the nested properties that are not stored.
/// </summary>
public class NucoreBlotterCurvesPositionsTests
{
    // ------------------------------------------------------------------- the harness

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> _respond;
        public List<string> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, (HttpStatusCode, string)> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            var (status, body) = _respond(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private static NucoreSettings Settings() => new()
    {
        BaseUrl = "https://example.invalid",
        ApiKey = "test",
        ConnectionString = "Server=.;Database=NUCORE;Integrated Security=true",
        PageSize = 20_000,
        BatchSize = 1000,
        MaxPagesPerUnit = 20,
        StartDate = "2026-10-01",
        SettledAfterDays = 3,
        SkipWeekends = true
    };

    private static LoaderRunContext Context() => new()
    {
        RunId = Guid.NewGuid(),
        StartedAtUtc = DateTime.UtcNow,
        CancellationToken = CancellationToken.None
    };

    private static NucoreSourceReader Reader(
        NucoreEndpoint endpoint, Func<HttpRequestMessage, (HttpStatusCode, string)> respond, out StubHandler handler)
    {
        handler = new StubHandler(respond);
        return new NucoreSourceReader(endpoint, new HttpClient(handler), Settings(), NullLogger.Instance);
    }

    private static NucoreWorkUnit DateUnit(NucoreEndpoint endpoint, DateTime date) =>
        new() { Endpoint = endpoint, Date = date, IsHot = true, ResumeKey = "k" };

    private static string Envelope(string rows, int total) =>
        $$"""{"success":true,"recordsReturned":{{total}},"totalRecords":{{total}},"pageSize":20000,"page":1,"totalPages":1,"data":[{{rows}}]}""";

    /// <summary>A synthetic trade in the exact shape of the vendor's TradeBlotterDto.</summary>
    private static string TradeRow(string tradeDate, string nestedOverride = "")
    {
        var nested = """
            "significantNewTradeViolations":[],"tradeAnomalyAlerts":[],"positionDetails":[],
            "tradeAttributeValues":[],"doddFrankAttributes":null
            """;
        if (nestedOverride.Length > 0) nested = nestedOverride;

        return $$"""
        {"tradeId":101,"tradeStatus":"Baseline","parentTradeId":101,"intercompanyTradeFlag":"Deal",
         "whatIfFlag":false,"extTradeId":"X1","clearingAccount":"ACC1","cIleId":1,"ileLegalName":"Entity LLC",
         "ileShortName":"ENT","cCounterpartyId":2,"cpartyLegalName":"Counterparty LLC","cpartyShortName":"CP",
         "startDate":"2027-01-01T00:00:00","endDate":"2027-01-31T00:00:00","tradeDate":"{{tradeDate}}",
         "apuTraderId":3,"trader":"Trader","ccContactId":4,"cprtyContact":"Contact","direction":"Sale",
         "itInstrumentTypeId":22,"instrumentType":"Power Swap","comments":null,"internalNotes":null,
         "instrumentSubType":"Power Swap","finPhysFlag":"Financial","crtContractId":null,"contractName":null,
         "tbTradeBookId":2,"tradeBook":"Book","sStrategyId":null,"strategy":null,"tsTradeSourceId":2,
         "tradeSource":"ICE","icon":"","serviceLevel":null,"powerTradeType":null,"energySource":null,
         "isRenewableSource":false,"receivedFlag":false,"powerMarketArea":"HUB","product":"5x16",
         "pricing":"1 MW @ 36.2","ttlActualQuantity":-320,"ttlAmount":141.6,"floatingPrice":"Index",
         "productCode":"ERN","ttlPnl":141.6,"percOfMkt":-0.01,"oneMonthQuantity":-320,"tradeTenor":31,
         "tradeTerm":62,"tradeLeadTime":32,"waPrice":36.2,"mktPrice":35.7575,"quantity":1,
         "significantNewTradeAlert":false,"tradeAnomalyAlert":false,
         {{nested}},
         "createdBy":1,"createdAt":"2026-12-01T14:55:26.276597+00:00","modifiedBy":1,
         "modifiedAt":"2026-12-01T14:55:26.276597+00:00","originalModifiedAt":"0001-01-01T00:00:00+00:00",
         "recordState":0,"guid":"00000000-0000-0000-0000-000000000000","id":0,"entityName":"TradeBlotterDto"}
        """;
    }

    private static List<NucoreRow> Rows() => new();

    private static Func<IReadOnlyList<NucoreRow>, CancellationToken, Task<int>> Collect(List<NucoreRow> sink) =>
        (batch, _) => { sink.AddRange(batch); return Task.FromResult(batch.Count); };

    // ------------------------------------------------------------------ request URLs

    [Theory]
    [InlineData("CurveScalars",      "/Integration/api/risk/CurveScalars/Get",      "SystemDate=2026-12-07", null)]
    [InlineData("RtHourlyPositions", "/Integration/api/risk/RtHourlyPositions/Get", "FlowDateFrom=2026-12-07", "FlowDateTo=2026-12-07")]
    [InlineData("TradeBlotterView",  "/Integration/api/risk/TradeBlotterView/Get",  "TradeDateFrom=2026-12-07", "TradeDateTo=2026-12-07")]
    public void EachEndpointAsksForExactlyOneDay(string name, string path, string first, string? second)
    {
        var endpoint = NucoreDescriptors.Find(name)!;
        var reader = new NucoreSourceReader(endpoint, new HttpClient(), Settings(), NullLogger.Instance);
        var uri = reader.BuildRequestUri(DateUnit(endpoint, new DateTime(2026, 12, 7)), 1);

        Assert.Contains(path, uri);
        Assert.Contains(first, uri);
        if (second is not null) Assert.Contains(second, uri);
        Assert.Contains("SortFields=", uri);
    }

    [Fact]
    public void TheHorizonProbeAsksForOneRowNewestFirst()
    {
        var endpoint = NucoreDescriptors.Find("RtHourlyPositions")!;
        var reader = new NucoreSourceReader(endpoint, new HttpClient(), Settings(), NullLogger.Instance);
        var uri = reader.BuildHorizonProbeUri(new DateTime(2026, 12, 8));

        Assert.Contains("pageSize=1", uri);
        Assert.Contains("FlowDateFrom=2026-12-08", uri);
        Assert.Contains("FlowDateTo=2099-12-31", uri);
        Assert.Contains("SortFields=-flowDate", uri);
    }

    [Fact]
    public async Task TheHorizonProbeReturnsTheVendorsLatestDate()
    {
        var endpoint = NucoreDescriptors.Find("RtHourlyPositions")!;
        var reader = Reader(endpoint, _ =>
            (HttpStatusCode.OK, Envelope("""{"flowDate":"2030-02-28T00:00:00"}""", 1)), out _);

        Assert.Equal(new DateTime(2030, 2, 28), await reader.ProbeLatestDateAsync(new DateTime(2026, 12, 8), CancellationToken.None));
    }

    [Fact]
    public async Task AnEmptyHorizonProbeMeansNothingAfterToday()
    {
        var endpoint = NucoreDescriptors.Find("RtHourlyPositions")!;
        var reader = Reader(endpoint, _ => (HttpStatusCode.OK, Envelope(string.Empty, 0)), out _);

        Assert.Null(await reader.ProbeLatestDateAsync(new DateTime(2026, 12, 8), CancellationToken.None));
    }

    [Fact]
    public async Task AFailedHorizonProbeThrowsRatherThanGuessing()
    {
        var endpoint = NucoreDescriptors.Find("RtHourlyPositions")!;
        var reader = Reader(endpoint, _ => (HttpStatusCode.GatewayTimeout, string.Empty), out _);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => reader.ProbeLatestDateAsync(new DateTime(2026, 12, 8), CancellationToken.None));
    }

    // ------------------------------------------------------------------ enumeration

    /// <summary>
    /// The window runs to the vendor's latest flow date - years ahead - and every one of
    /// those future dates is hot, because positions on them change as trades are booked.
    /// </summary>
    [Fact]
    public async Task RtHourlyPositionsRunsToTheVendorHorizonWithEveryFutureDateHot()
    {
        var endpoint = NucoreDescriptors.Find("RtHourlyPositions")!;
        var settings = Settings();
        settings.StartDate = NucoreTime.FormatDate(NucoreTime.Today().AddDays(-30));
        var horizon = NucoreTime.Today().AddDays(400);

        var units = await new NucoreWorkUnitProvider(endpoint, settings, NullLogger.Instance)
            .GetWorkUnitsAsync(Context(), horizon);

        Assert.Equal(horizon, units.Max(u => u.Date!.Value));
        Assert.All(units.Where(u => u.Date!.Value > NucoreTime.Today()), u => Assert.True(u.IsHot));

        // Power flows on weekends; the global skip must not apply.
        Assert.Contains(units, u => u.Date!.Value.DayOfWeek == DayOfWeek.Saturday);

        // Past flow dates still settle - after the 10-day floor, not the global 3.
        Assert.True(units.Single(u => u.Date == NucoreTime.Today().AddDays(-9)).IsHot);
        Assert.False(units.Single(u => u.Date == NucoreTime.Today().AddDays(-20)).IsHot);
    }

    [Fact]
    public async Task AHorizonNeverOverridesAnExplicitRunWindow()
    {
        var endpoint = NucoreDescriptors.Find("RtHourlyPositions")!;
        var context = new LoaderRunContext
        {
            RunId = Guid.NewGuid(),
            StartedAtUtc = DateTime.UtcNow,
            DateFrom = new DateTime(2026, 9, 1),
            DateTo = new DateTime(2026, 9, 3),
            CancellationToken = CancellationToken.None
        };

        var units = await new NucoreWorkUnitProvider(endpoint, Settings(), NullLogger.Instance)
            .GetWorkUnitsAsync(context, new DateTime(2030, 2, 28));

        Assert.Equal(3, units.Count);
        Assert.Equal(new DateTime(2026, 9, 3), units.Max(u => u.Date!.Value));
    }

    /// <summary>
    /// TradeBlotterView rows are current state, so even a trade date two years old is re-read
    /// on every run - a settled one would freeze that trade's P&amp;L and status for good.
    /// </summary>
    [Fact]
    public async Task EveryTradeBlotterDateIsHotHoweverOld()
    {
        var endpoint = NucoreDescriptors.Find("TradeBlotterView")!;
        var settings = Settings();
        settings.StartDate = "2025-01-01";

        var units = await new NucoreWorkUnitProvider(endpoint, settings, NullLogger.Instance)
            .GetWorkUnitsAsync(Context());

        Assert.Equal(new DateTime(2025, 1, 1), units.Min(u => u.Date!.Value));
        Assert.All(units, u => Assert.True(u.IsHot));
        Assert.All(units, u => Assert.Contains(";run=", u.Key));
        // 41 of 9,914 trades have a weekend trade date.
        Assert.Contains(units, u => u.Date!.Value.DayOfWeek == DayOfWeek.Sunday);
    }

    [Fact]
    public async Task CurveScalarsSettlesAndSkipsWeekendsLikeTheOtherDailySnapshots()
    {
        var endpoint = NucoreDescriptors.Find("CurveScalars")!;
        var settings = Settings();
        settings.StartDate = NucoreTime.FormatDate(NucoreTime.Today().AddDays(-30));

        var units = await new NucoreWorkUnitProvider(endpoint, settings, NullLogger.Instance)
            .GetWorkUnitsAsync(Context());

        Assert.DoesNotContain(units, u => u.Date!.Value.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
        Assert.Contains(units, u => !u.IsHot);
        Assert.All(units, u => Assert.True(u.Date!.Value <= NucoreTime.Today()));
    }

    // ------------------------------------------------------ unmodelled nested properties

    [Fact]
    public async Task ATradeWithEmptyNestedCollectionsLoads()
    {
        var endpoint = NucoreDescriptors.Find("TradeBlotterView")!;
        var rows = Rows();
        var reader = Reader(endpoint, _ => (HttpStatusCode.OK, Envelope(TradeRow("2026-12-01T00:00:00"), 1)), out _);

        var result = await reader.ReadAsync(DateUnit(endpoint, new DateTime(2026, 12, 1)), null, Collect(rows), CancellationToken.None);

        Assert.Equal(1, result.RowsRead);
        Assert.Equal(0, result.RowsDropped);
    }

    [Theory]
    [InlineData("""
        "significantNewTradeViolations":[],"tradeAnomalyAlerts":[{"alert":"x"}],"positionDetails":[],
        "tradeAttributeValues":[],"doddFrankAttributes":null
        """, "tradeAnomalyAlerts")]
    [InlineData("""
        "significantNewTradeViolations":[],"tradeAnomalyAlerts":[],"positionDetails":[],
        "tradeAttributeValues":[],"doddFrankAttributes":{"uti":"U1","executionDate":null,"eventDate":null}
        """, "doddFrankAttributes")]
    public async Task APopulatedUnmodelledPropertyFailsTheUnitInsteadOfBeingDropped(string nested, string expected)
    {
        var endpoint = NucoreDescriptors.Find("TradeBlotterView")!;
        var rows = Rows();
        var reader = Reader(endpoint, _ =>
            (HttpStatusCode.OK, Envelope(TradeRow("2026-12-01T00:00:00", nested), 1)), out _);

        var ex = await Assert.ThrowsAsync<NucoreContractException>(() =>
            reader.ReadAsync(DateUnit(endpoint, new DateTime(2026, 12, 1)), null, Collect(rows), CancellationToken.None));

        Assert.Contains(expected, ex.Message);
        Assert.Empty(rows);
    }

    /// <summary>
    /// tradeId repeats in the vendor's data (byte-identical copies), so a ReplaceByDate unit
    /// must store every copy rather than trip a key guard.
    /// </summary>
    [Fact]
    public async Task RepeatedTradeIdsAreStoredAsTheVendorSendsThem()
    {
        var endpoint = NucoreDescriptors.Find("TradeBlotterView")!;
        var rows = Rows();
        var row = TradeRow("2026-12-01T00:00:00");
        var reader = Reader(endpoint, _ => (HttpStatusCode.OK, Envelope($"{row},{row},{row}", 3)), out _);

        var result = await reader.ReadAsync(DateUnit(endpoint, new DateTime(2026, 12, 1)), null, Collect(rows), CancellationToken.None);

        Assert.Equal(3, result.RowsRead);
        Assert.Equal(3, rows.Count);
    }
}
