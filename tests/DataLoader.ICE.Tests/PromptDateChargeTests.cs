using System.Net;
using System.Text;
using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.ICE.Tests;

/// <summary>
/// The public ICE Clear Europe prompt date charge snapshot (feed <c>PromptDateCharge</c>,
/// table <c>arm.PromptDateCharge</c>). The write REPLACES a whole ReportDate, so the
/// reader must either return every row of the file correctly or fail. These tests pin
/// both halves.
/// </summary>
public sealed class PromptDateChargeTests
{
    private const string Url = "https://www.ice.com/publicdocs/clear_europe/irmParameters/prompt_date_charge.csv";
    private static readonly DateOnly ReportDate = new(2026, 12, 15);
    private static IceTableDescriptor Table => IceDescriptors.PromptDateChargeTable;

    /// <summary>The live header line, leading spaces and all (no BOM; tests add it where it matters).</summary>
    private const string Header =
        "Effective Date,Exch Code,Logical Commodity,Outright Charge, Previous Outright Charge, Spread Charge, " +
        "Previous Spread Charge,Long or Short,Description, Margin Units, Currency,Asset Class,Sector";

    private const string BrnTier1 =
        "11/03/2025,I,BRN,0,0,712,712,Long and Short Positions,Charges will be held from 2 days before Last Trade Date " +
        "until 2 days after Last Trade Date,Lots,USD,Oil,Oil";

    private const string BrnTier2 =
        "11/03/2025,I,BRN,0,0,2053,2053,Long and Short Positions,Charges will be held from 1 day before Last Trade Date " +
        "until  Last Trade Date,Lots,USD,Oil,Oil";

    private const string Cri =
        "10/08/2026,I,CRI,158,115,158,115,Long and Short Positions,Charges will be held from 5 days before Last Trade Date " +
        "until 1 day before Last Trade Date,Lots,USD,Gas,Gas";

    private static byte[] File(params string[] lines) =>
        Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n")).ToArray();

    private static List<IceRow> Parse(byte[] content) =>
        IcePromptDateChargeReader.Parse(content, ReportDate, Url, NullLogger.Instance);

    // ---------------------------------------------------------------- the real file

    /// <summary>
    /// The whole file as downloaded on 2026-12-15, byte for byte: every row loads,
    /// none is dropped, and the BOM does not hide the first header.
    /// </summary>
    [Fact]
    public void The_live_file_loads_every_row()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Samples", "prompt_date_charge_2026-12-15.csv");
        var bytes = System.IO.File.ReadAllBytes(path);
        Assert.Equal(0xEF, bytes[0]);   // the fixture really carries the BOM

        var rows = Parse(bytes);

        Assert.Equal(141, rows.Count);
        Assert.All(rows, r => Assert.Equal(ReportDate.ToDateTime(TimeOnly.MinValue), r.Value(Table, "ReportDate")));
        Assert.All(rows, r => Assert.IsType<DateTime>(r.Value(Table, "EffectiveDate")));
        Assert.Equal(137, rows.Count(r => (DateTime)r.Value(Table, "EffectiveDate") == new DateTime(2026, 8, 10)));
        Assert.Equal(4, rows.Count(r => (DateTime)r.Value(Table, "EffectiveDate") == new DateTime(2025, 3, 11)));
        Assert.All(rows, r => Assert.Equal(Table.Columns.Count, r.Values.Length));
    }

    // ---------------------------------------------------------------- mapping

    [Fact]
    public void Maps_every_column_by_trimmed_header_name()
    {
        var row = Assert.Single(Parse(File(Header, Cri)));

        Assert.Equal(new DateTime(2026, 12, 15), row.Value(Table, "ReportDate"));
        Assert.Equal(new DateTime(2026, 8, 10), row.Value(Table, "EffectiveDate"));
        Assert.Equal("I", row.Value(Table, "ExchCode"));
        Assert.Equal("CRI", row.Value(Table, "LogicalCommodity"));
        Assert.Equal(158m, row.Value(Table, "OutrightCharge"));
        Assert.Equal(115m, row.Value(Table, "PreviousOutrightCharge"));     // header " Previous Outright Charge"
        Assert.Equal(158m, row.Value(Table, "SpreadCharge"));
        Assert.Equal(115m, row.Value(Table, "PreviousSpreadCharge"));
        Assert.Equal("Long and Short Positions", row.Value(Table, "LongOrShort"));
        Assert.StartsWith("Charges will be held from 5 days", (string)row.Value(Table, "Description"));
        Assert.Equal("Lots", row.Value(Table, "MarginUnits"));
        Assert.Equal("USD", row.Value(Table, "Currency"));
        Assert.Equal("Gas", row.Value(Table, "AssetClass"));
        Assert.Equal("Gas", row.Value(Table, "Sector"));
        Assert.Equal(Url, row.Value(Table, "SourcePath"));
    }

    /// <summary>
    /// <c>10/08/2026</c> is 10 August (ICE Clear Europe is UK, and the file was
    /// last modified on 7 August), not 8 October. The month-first list the other
    /// feeds use would read it the wrong way without any error.
    /// </summary>
    [Fact]
    public void Effective_date_is_day_first()
    {
        var rows = Parse(File(Header, Cri, BrnTier1));

        Assert.Equal(new DateTime(2026, 8, 10), rows[0].Value(Table, "EffectiveDate"));
        Assert.Equal(new DateTime(2025, 3, 11), rows[1].Value(Table, "EffectiveDate"));
    }

    /// <summary>A date that only makes sense month first is refused, not swapped.</summary>
    [Fact]
    public void A_month_first_date_fails_rather_than_loading_a_wrong_date()
    {
        var ex = Assert.Throws<InvalidDataException>(() => Parse(File(Header, Cri.Replace("10/08/2026", "08/31/2026"))));
        Assert.Contains("EffectiveDate", ex.Message);
    }

    /// <summary>BRN's two charge tiers share (ExchCode, LogicalCommodity) and must both load.</summary>
    [Fact]
    public void Rows_sharing_exch_code_and_commodity_both_load()
    {
        var rows = Parse(File(Header, BrnTier1, BrnTier2));

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { 712m, 2053m }, rows.Select(r => (decimal)r.Value(Table, "SpreadCharge")));
    }

    [Fact]
    public void An_extra_column_ICE_adds_is_ignored()
    {
        var rows = Parse(File(Header + ",New Column", Cri + ",whatever"));
        Assert.Equal("CRI", Assert.Single(rows).Value(Table, "LogicalCommodity"));
    }

    // ---------------------------------------------------------------- refusals

    [Fact]
    public void An_html_page_is_refused()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            Parse(Encoding.UTF8.GetBytes("<!DOCTYPE html><html><body>Access denied</body></html>")));
        Assert.Contains("header 'Effective Date' not found", ex.Message);
    }

    /// <summary>An unquoted comma inside a value would shift every later column.</summary>
    [Fact]
    public void A_row_with_the_wrong_number_of_fields_is_refused()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            Parse(File(Header, Cri.Replace("1 day before", "1 day, before"))));
        Assert.Contains("14 field(s), header has 13", ex.Message);
    }

    [Fact]
    public void A_non_numeric_charge_fails_the_whole_file()
    {
        var ex = Assert.Throws<InvalidDataException>(() => Parse(File(Header, BrnTier1, Cri.Replace(",158,115,", ",n/a,115,"))));
        Assert.Contains("OutrightCharge 'n/a'", ex.Message);
        Assert.Contains("nothing written", ex.Message);
    }

    [Fact]
    public void A_blank_required_value_fails_the_whole_file()
    {
        var ex = Assert.Throws<InvalidDataException>(() => Parse(File(Header, Cri.Replace(",I,CRI,", ",I,,"))));
        Assert.Contains("LogicalCommodity is blank", ex.Message);
    }

    [Fact]
    public void A_value_too_long_for_its_column_fails_rather_than_truncating_in_SQL()
    {
        var ex = Assert.Throws<InvalidDataException>(() => Parse(File(Header, Cri.Replace(",I,CRI,", ",I,ABCDEFGHIJKLMNOPQRSTUVWXYZ,"))));
        Assert.Contains("LogicalCommodity is 26 chars", ex.Message);
    }

    /// <summary>A renamed OPTIONAL column must fail the file, not blank that column on every row.</summary>
    [Fact]
    public void A_missing_optional_header_is_refused()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            Parse(File(Header.Replace(" Spread Charge,", " Spread Margin,"), Cri)));
        Assert.Contains("'Spread Charge' not found", ex.Message);
    }

    /// <summary>A file cut off on a line boundary parses cleanly; the row floor refuses it.</summary>
    [Fact]
    public void A_file_below_the_row_floor_is_refused()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            IcePromptDateChargeReader.Parse(File(Header, Cri, BrnTier1), ReportDate, Url, NullLogger.Instance, minRows: 100));
        Assert.Contains("only 2 row(s)", ex.Message);

        Assert.Equal(100, new IceSettings().PromptDateChargeMinRows);
    }

    /// <summary>A Windows-1252 byte must fail, not land as '?' in SQL.</summary>
    [Fact]
    public void Invalid_utf8_is_refused()
    {
        var bytes = File(Header, Cri.Replace("USD", "GBP_")).ToList();
        bytes[bytes.IndexOf((byte)'_')] = 0xA3;   // '£' in Windows-1252, invalid alone in UTF-8

        var ex = Assert.Throws<InvalidDataException>(() => Parse(bytes.ToArray()));
        Assert.Contains("not valid UTF-8", ex.Message);
    }

    /// <summary>Replacing a day with nothing would wipe it; a header-only file is refused.</summary>
    [Fact]
    public void A_header_only_file_is_refused()
    {
        var ex = Assert.Throws<InvalidDataException>(() => Parse(File(Header)));
        Assert.Contains("no data rows", ex.Message);
    }

    // ---------------------------------------------------------------- unit and key

    private static LoaderRunContext Context(DateTime startedAtUtc, Guid? runId = null) => new()
    {
        RunId = runId ?? Guid.Parse("11111111-2222-3333-4444-555555555555"),
        StartedAtUtc = startedAtUtc,
        CancellationToken = CancellationToken.None
    };

    /// <summary>ReportDate is the CENTRAL date: 03:00 UTC on the 16th is still the 15th in Chicago.</summary>
    [Fact]
    public async Task One_unit_per_run_dated_in_US_Central()
    {
        var units = await new IcePromptDateChargeUnitProvider()
            .GetWorkUnitsAsync(Context(new DateTime(2026, 12, 16, 3, 0, 0, DateTimeKind.Utc)));

        var unit = Assert.Single(units);
        Assert.Equal(new DateOnly(2026, 12, 15), unit.ReportDate);
        Assert.Equal("ice:PromptDateCharge:2026-12-15", unit.Key);
    }

    /// <summary>
    /// AT MOST ONCE PER DAY: every ICE run of one Central day (15:05 through 21:30)
    /// produces the SAME key, so core.LoadLog skips the feed once one run has loaded it.
    /// </summary>
    [Fact]
    public async Task Every_run_on_one_Central_day_gets_the_same_key()
    {
        var provider = new IcePromptDateChargeUnitProvider();
        var first = new DateTime(2026, 12, 15, 21, 5, 0, DateTimeKind.Utc);   // 15:05 Central
        var last = new DateTime(2026, 12, 16, 3, 30, 0, DateTimeKind.Utc);    // 21:30 Central, next day in UTC

        var a = (await provider.GetWorkUnitsAsync(Context(first, Guid.NewGuid())))[0];
        var b = (await provider.GetWorkUnitsAsync(Context(last, Guid.NewGuid())))[0];

        Assert.Equal(new DateOnly(2026, 12, 15), b.ReportDate);
        Assert.Equal(a.Key, b.Key);
    }

    /// <summary>The next Central day is a new key (and a new ReportDate), so it loads once again.</summary>
    [Fact]
    public async Task The_next_Central_day_gets_a_new_key_and_ReportDate()
    {
        var provider = new IcePromptDateChargeUnitProvider();
        var today = (await provider.GetWorkUnitsAsync(Context(new DateTime(2026, 12, 15, 21, 5, 0, DateTimeKind.Utc))))[0];
        var tomorrow = (await provider.GetWorkUnitsAsync(Context(new DateTime(2026, 12, 16, 21, 5, 0, DateTimeKind.Utc))))[0];

        Assert.Equal(today.ReportDate.AddDays(1), tomorrow.ReportDate);
        Assert.NotEqual(today.Key, tomorrow.Key);
    }

    /// <summary>
    /// Tomorrow cannot overwrite today. Every row a load writes carries ONLY that load's
    /// ReportDate, and the proc deletes only the ReportDates in its batch (pinned by
    /// IceTvpContractTests.Snapshot_procedure_replaces_only_the_batch_report_dates_atomically).
    /// So tomorrow's batch can only delete tomorrow's rows. That holds even when the file
    /// carries rows whose EffectiveDate is in the future.
    /// </summary>
    [Fact]
    public void A_load_writes_only_its_own_ReportDate()
    {
        var tomorrow = ReportDate.AddDays(1);
        var future = Cri.Replace("10/08/2026", "16/12/2026");   // effective tomorrow

        var rows = IcePromptDateChargeReader.Parse(File(Header, Cri, future, BrnTier1), tomorrow, Url, NullLogger.Instance);

        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal(tomorrow.ToDateTime(TimeOnly.MinValue), r.Value(Table, "ReportDate")));
        Assert.Equal(new DateTime(2026, 12, 16), rows[1].Value(Table, "EffectiveDate"));
    }

    /// <summary>UK in, US out: the DATE stored is 10 August 2026, which a US display writes 08/10/2026.</summary>
    [Fact]
    public void Effective_date_converts_from_UK_order_to_the_US_date()
    {
        var row = Assert.Single(Parse(File(Header, Cri)));
        var stored = (DateTime)row.Value(Table, "EffectiveDate");

        Assert.Equal("08/10/2026", stored.ToString("MM/dd/yyyy", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("8/10/2026", stored.ToString("d", System.Globalization.CultureInfo.GetCultureInfo("en-US")));
    }

    // ---------------------------------------------------------------- reader end to end

    private static (IcePromptDateChargeReader Reader, FakeFileLog Log, CapturingHandler Http) Reader(
        HttpStatusCode status, byte[] body)
    {
        var http = new CapturingHandler(status, body);
        var log = new FakeFileLog();
        return (new IcePromptDateChargeReader(new HttpClient(http), log, Url, NullLogger.Instance), log, http);
    }

    private static IcePromptDateChargeUnit Unit() => new() { ReportDate = ReportDate };

    [Fact]
    public async Task A_good_download_returns_rows_logs_success_and_sends_no_cookie()
    {
        var (reader, log, http) = Reader(HttpStatusCode.OK, File(Header, Cri, BrnTier1));

        var rows = await reader.ReadAsync(Unit(), CancellationToken.None);

        Assert.Equal(2, rows.Count);
        var request = Assert.Single(http.Requests);
        Assert.Equal(Url, request.RequestUri!.ToString());
        Assert.False(request.Headers.Contains("Cookie"));   // the SSO token never goes to www.ice.com

        var entry = Assert.Single(log.Calls);
        Assert.Equal("Success", entry.Status);
        Assert.Equal(2, entry.RowCount);
        Assert.Equal(IceDescriptors.PromptDateChargeFeedId, entry.File.FeedId);
        Assert.Equal(ReportDate, entry.File.TradeDate);
        Assert.Equal("arm.PromptDateCharge", entry.File.TargetTable);
    }

    [Fact]
    public async Task An_http_error_fails_the_unit_and_logs_Failed()
    {
        var (reader, log, _) = Reader(HttpStatusCode.NotFound, Array.Empty<byte>());

        await Assert.ThrowsAsync<HttpRequestException>(() => reader.ReadAsync(Unit(), CancellationToken.None));
        Assert.Equal("Failed", Assert.Single(log.Calls).Status);
    }

    [Fact]
    public async Task A_bad_body_fails_the_unit_and_logs_Malformed()
    {
        var (reader, log, _) = Reader(HttpStatusCode.OK, File(Header));

        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(Unit(), CancellationToken.None));
        Assert.Equal("Malformed", Assert.Single(log.Calls).Status);
    }

    // ---------------------------------------------------------------- settings

    [Fact]
    public void Default_url_is_the_public_ICE_Clear_Europe_file()
    {
        Assert.Equal(Url, new IceSettings().PromptDateChargeUrl);
    }

    [Fact]
    public void The_feed_id_is_known_but_not_a_dated_feed()
    {
        Assert.True(IceDescriptors.IsKnownFeedId("promptdatecharge"));
        Assert.Null(IceDescriptors.Find("PromptDateCharge"));
        Assert.False(IceDescriptors.IsKnownFeedId("NoSuchFeed"));
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly byte[] _body;

        public CapturingHandler(HttpStatusCode status, byte[] body)
        {
            _status = status;
            _body = body;
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(_status) { Content = new ByteArrayContent(_body) });
        }
    }
}
