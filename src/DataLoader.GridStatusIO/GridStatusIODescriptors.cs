namespace DataLoader.GridStatusIO;

/// <summary>How a dataset is cut into work units. See docs/design/GridStatusIO.md §4.1.</summary>
internal enum GridStatusIOMode
{
    /// <summary>One Central day per unit, <c>today−DaysBack … today+LastDayOffset</c>.</summary>
    DailyIntervals,

    /// <summary>
    /// Scheduled: ONE "recent" unit over the last <c>RecentHours</c> closed UTC hours (minus
    /// <c>LagHours</c>), read every run for freshness, PLUS a daily correction pass of
    /// Central-day units over <c>today−DaysBack … yesterday</c>, keyed exactly like
    /// DailyIntervals. An explicit run window builds day units only.
    /// </summary>
    HourlyIntervals,

    /// <summary>
    /// A day-ahead market: delivery day D is read once per slot in
    /// <c>DayAheadSlotsCentral</c> (Central hours on D−1), plus the daily correction pass unless
    /// <c>NoCorrections</c>. An explicit run window builds day units only.
    /// </summary>
    DayAhead,

    /// <summary>One unit per report day (today, Central) over a fixed window around it.</summary>
    DailySnapshot
}

/// <summary>
/// One dataset's hand-written descriptor: how it is scheduled and filtered. Its columns come
/// from the GENERATED <see cref="GridStatusIOColumns"/> registry via <see cref="Table"/>.
/// </summary>
internal sealed class GridStatusIODataset
{
    public required GridStatusIOTable Table { get; init; }
    public required GridStatusIOMode Mode { get; init; }

    /// <summary>Dataset id = arm table name = descriptor name.</summary>
    public string Name => Table.Dataset;

    // ------------------------------- DailyIntervals + HourlyIntervals correction pass
    public int LastDayOffset { get; init; }

    /// <summary>
    /// Per-dataset floor on the setting <c>DaysBack</c>. Null uses the setting. The larger of
    /// the two wins, so the operator lever can only widen the window.
    /// </summary>
    public int? MinDaysBack { get; init; }

    /// <summary>
    /// Per-dataset floor on the setting <c>SettledAfterDays</c>. Null uses the setting. The
    /// larger of the two wins, so the operator lever can only widen the hot window.
    /// </summary>
    public int? MinSettledAfterDays { get; init; }

    // ---------------------------------------------------------- HourlyIntervals
    /// <summary>Newest closed hours the recent unit leaves out (vendor publishes late).</summary>
    public int LagHours { get; init; }

    // ----------------------------------------------------------------- DayAhead
    /// <summary>
    /// Central hours on D−1 at which delivery day D is read, ascending. The last slot must
    /// return rows (when <see cref="ExpectsRows"/>); earlier ones may be empty.
    /// </summary>
    public IReadOnlyList<int> DayAheadSlotsCentral { get; init; } = Array.Empty<int>();

    /// <summary>
    /// The day-ahead market's own time zone: a delivery-day unit spans
    /// <c>[D 00:00, D+1 00:00)</c> in THIS zone. A Central window on CAISO (Pacific) would hold
    /// D−1's last 2 hours, so the last slot's "must have rows" check would pass on them even
    /// when D was not published yet — and with no correction pass D would be lost.
    /// </summary>
    public TimeZoneInfo MarketTimeZone { get; init; } = GridStatusIOTime.Central;

    /// <summary>
    /// Skip the daily correction pass (no re-read of past days). Only for a dataset whose
    /// volume makes the re-read unaffordable against the key's monthly row cap.
    /// </summary>
    public bool NoCorrections { get; init; }

    // ------------------------------------------------------------ DailySnapshot
    public int WindowStartDays { get; init; }
    public int WindowEndDays { get; init; }

    /// <summary>
    /// Assert every row's <see cref="GridStatusIOTable.TimeColumn"/> lies in the requested
    /// window. Off only for the EIA inventory datasets, whose <c>period</c> is a month start
    /// and legitimately precedes the window start.
    /// </summary>
    public bool CheckTimeWindow { get; init; } = true;

    /// <summary>
    /// Extra query parameters as name/value pairs (filters, <c>publish_time=latest</c>). The
    /// reader URL-encodes both halves; legacy appended raw strings containing spaces.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> Parameters { get; init; } =
        Array.Empty<KeyValuePair<string, string>>();

    /// <summary>
    /// The dataset always publishes rows for a past window. When true, a SETTLED interval unit
    /// or any snapshot unit that reads zero rows FAILS rather than being recorded done forever —
    /// otherwise a vendor ingestion outage (200 with <c>data: []</c>) would lose that window
    /// permanently. Hot interval units may legitimately be empty (ingestion lag) and are re-read
    /// anyway. False only for the EIA inventory datasets, whose 180-day window can be empty.
    /// </summary>
    public bool ExpectsRows { get; init; } = true;

    /// <summary>Default for <c>DatasetEnabled</c>; the setting overrides it.</summary>
    public bool EnabledByDefault { get; init; } = true;
}

/// <summary>
/// The 44 dataset descriptors, seeded once from <c>dbo.API_Info</c> (2026-11-19) and copied
/// exactly from docs/design/GridStatusIO.md §6.
/// </summary>
internal static class GridStatusIODescriptors
{
    private static KeyValuePair<string, string> P(string name, string value) => new(name, value);

    private static IReadOnlyList<KeyValuePair<string, string>> Filter(string column, string value, string? op = null)
    {
        var list = new List<KeyValuePair<string, string>>
        {
            P("filter_column", column),
            P("filter_value", value)
        };
        if (op is not null) list.Add(P("filter_operator", op));
        return list;
    }

    private static readonly IReadOnlyList<KeyValuePair<string, string>> LatestOnly =
        new[] { P("publish_time", "latest") };

    private static GridStatusIODataset Daily(GridStatusIOTable t, int? daysBack = null, int? settled = null,
        IReadOnlyList<KeyValuePair<string, string>>? parameters = null) => new()
    {
        Table = t,
        Mode = GridStatusIOMode.DailyIntervals,
        MinDaysBack = daysBack,
        LastDayOffset = -1,
        MinSettledAfterDays = settled,
        Parameters = parameters ?? Array.Empty<KeyValuePair<string, string>>()
    };

    private static GridStatusIODataset Hourly(GridStatusIOTable t, int lagHours = 0,
        IReadOnlyList<KeyValuePair<string, string>>? parameters = null) => new()
    {
        Table = t,
        Mode = GridStatusIOMode.HourlyIntervals,
        LagHours = lagHours,
        LastDayOffset = -1,
        Parameters = parameters ?? Array.Empty<KeyValuePair<string, string>>()
    };

    /// <summary>
    /// Day-ahead slots, Central, on D−1. ERCOT's DAM posts ~13:30 and CAISO's ~15:00 Central;
    /// 14:00 catches ERCOT, 18:00 is the must-have-rows slot for both (owner decision
    /// 2026-12-01: "read DA twice a day").
    /// </summary>
    private static readonly int[] DayAheadSlots = { 14, 18 };

    private static GridStatusIODataset DayAhead(GridStatusIOTable t, TimeZoneInfo market, bool noCorrections = false,
        IReadOnlyList<KeyValuePair<string, string>>? parameters = null) => new()
    {
        Table = t,
        Mode = GridStatusIOMode.DayAhead,
        DayAheadSlotsCentral = DayAheadSlots,
        MarketTimeZone = market,
        NoCorrections = noCorrections,
        LastDayOffset = -1,
        Parameters = parameters ?? Array.Empty<KeyValuePair<string, string>>()
    };

    private static GridStatusIODataset Snapshot(GridStatusIOTable t, int start, int end,
        IReadOnlyList<KeyValuePair<string, string>>? parameters = null,
        bool checkWindow = true, bool enabled = true, bool expectsRows = true) => new()
    {
        Table = t,
        Mode = GridStatusIOMode.DailySnapshot,
        WindowStartDays = start,
        WindowEndDays = end,
        CheckTimeWindow = checkWindow,
        ExpectsRows = expectsRows,
        Parameters = parameters ?? Array.Empty<KeyValuePair<string, string>>(),
        EnabledByDefault = enabled
    };

    public static IReadOnlyList<GridStatusIODataset> All { get; } = new[]
    {
        // ---- DailyIntervals: settings DaysBack/SettledAfterDays (10/10), LastDayOffset −1 -
        Daily(GridStatusIOColumns.SppFuelMixDetailed),
        Daily(GridStatusIOColumns.PjmFuelMix),
        Daily(GridStatusIOColumns.MisoFuelMix),
        Daily(GridStatusIOColumns.ErcotFuelMix),
        Daily(GridStatusIOColumns.CaisoFuelMix),
        Daily(GridStatusIOColumns.CaisoLoad),
        Daily(GridStatusIOColumns.MisoLoad),
        Daily(GridStatusIOColumns.PjmLoad),
        Daily(GridStatusIOColumns.SppLoad),
        Daily(GridStatusIOColumns.MisoZonalLoadHourly),
        Daily(GridStatusIOColumns.PjmLmpDayAheadHourly,
            parameters: Filter("location_type", "ZONE,HUB", "in")),
        Daily(GridStatusIOColumns.MisoLmpDayAheadHourly,
            parameters: Filter("location_type", "Hub")),
        Daily(GridStatusIOColumns.AesoDailyAveragePoolPrice),

        // ---- DailyIntervals: AESO floors 12/13 (legacy re-read 12 days; 13 = one request) -
        Daily(GridStatusIOColumns.AesoFuelMix, daysBack: 12, settled: 13),
        Daily(GridStatusIOColumns.AesoInterchange, daysBack: 12, settled: 13),
        Daily(GridStatusIOColumns.AesoSupplyAndDemand, daysBack: 12, settled: 13),
        Daily(GridStatusIOColumns.AesoLoad, daysBack: 12, settled: 13),

        // ---- HourlyIntervals: one recent unit per run + daily correction pass ------------
        Hourly(GridStatusIOColumns.ErcotSppRealTime15Min,
            parameters: Filter("location_type", "Resource Node", "!=")),
        Hourly(GridStatusIOColumns.ErcotLmpBySettlementPoint,
            parameters: Filter("location", "HB_NORTH,HB_HOUSTON,HB_SOUTH,HB_WEST,PLN_ALL", "in")),
        Hourly(GridStatusIOColumns.NyisoStandardizedHourly, lagHours: 1),

        // ---- DayAhead: read D at 14:00 and 18:00 Central on D−1 -------------------------
        DayAhead(GridStatusIOColumns.ErcotSppDayAheadHourly, GridStatusIOTime.Central,
            parameters: Filter("location_type", "Resource Node", "!=")),
        // ⚠ No correction pass: 188k rows/day, so a 10-day re-read is ~56M rows/month, over the
        // key's 50M cap on its own (owner decision 2026-12-01: read each day once).
        DayAhead(GridStatusIOColumns.CaisoLmpDayAheadHourly, GridStatusIOTime.Pacific, noCorrections: true,
            parameters: Filter("location_type", "Trading Hub,Node", "in")),

        // ---- DailySnapshot −1 … +7, publish_time=latest ---------------------------------
        Snapshot(GridStatusIOColumns.CaisoLoadForecast, -1, 7, LatestOnly),
        Snapshot(GridStatusIOColumns.ErcotLoadByForecastZone, -1, 7, LatestOnly),
        Snapshot(GridStatusIOColumns.ErcotLoadForecastByForecastZone, -1, 7, LatestOnly),
        Snapshot(GridStatusIOColumns.MisoLoadForecast, -1, 7, LatestOnly),
        Snapshot(GridStatusIOColumns.PjmLoadForecast, -1, 7, LatestOnly),
        Snapshot(GridStatusIOColumns.SppLoadForecast, -1, 7, LatestOnly),
        Snapshot(GridStatusIOColumns.PjmSolarForecastHourly, -1, 7, LatestOnly),
        Snapshot(GridStatusIOColumns.PjmWindForecastHourly, -1, 7, LatestOnly),
        Snapshot(GridStatusIOColumns.ErcotSolarActualAndForecastByGeoRegionHourly, -1, 7, LatestOnly),
        Snapshot(GridStatusIOColumns.ErcotWindActualAndForecastByGeoRegionHourly, -1, 7, LatestOnly),
        Snapshot(GridStatusIOColumns.MisoSolarForecastHourly, -1, 7, LatestOnly),
        Snapshot(GridStatusIOColumns.MisoWindForecastHourly, -1, 7, LatestOnly),
        Snapshot(GridStatusIOColumns.SppSolarAndWindForecastMidTerm, -1, 7, LatestOnly),

        // ---- DailySnapshot −1 … +7, all vintages ----------------------------------------
        Snapshot(GridStatusIOColumns.PjmLoadForecastHourly, -1, 7),
        Snapshot(GridStatusIOColumns.CaisoLoadForecast7Day, -1, 7),

        // ---- DailySnapshot AESO ----------------------------------------------------------
        Snapshot(GridStatusIOColumns.AesoLoadForecast, -12, 15),
        // Inactive in legacy since 2026-10-21.
        Snapshot(GridStatusIOColumns.AesoSolarForecast7Day, -12, 7, enabled: false),
        Snapshot(GridStatusIOColumns.AesoWindForecast7Day, -12, 7, enabled: false),

        // ---- DailySnapshot EIA: −180 … +1, `period` is a month start → no window check ---
        Snapshot(GridStatusIOColumns.EiaMonthlyGeneratorInventoryRetired, -180, 1, checkWindow: false, expectsRows: false),
        Snapshot(GridStatusIOColumns.EiaMonthlyGeneratorInventoryPlanned, -180, 1, checkWindow: false, expectsRows: false),
        Snapshot(GridStatusIOColumns.EiaMonthlyGeneratorInventoryOperating, -180, 1, checkWindow: false, expectsRows: false),
        Snapshot(GridStatusIOColumns.EiaMonthlyGeneratorInventoryCanceledOrPostponed, -180, 1, checkWindow: false, expectsRows: false),
    };

    public static GridStatusIODataset? Find(string name) =>
        All.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Fails at startup if the descriptors and the generated registry disagree, or the
    /// registry is internally inconsistent. Each of these would otherwise surface mid-run as
    /// a failing MERGE, a silently missing dataset, or a TVP shifted by one column.
    /// </summary>
    public static void Validate()
    {
        var problems = new List<string>();

        var names = All.Select(d => d.Name).ToList();
        foreach (var dup in names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add($"dataset '{dup.Key}' has {dup.Count()} descriptors");

        foreach (var table in GridStatusIOColumns.All)
            if (!names.Contains(table.Dataset, StringComparer.OrdinalIgnoreCase))
                problems.Add($"registry table '{table.Dataset}' has no descriptor");

        foreach (var d in All)
        {
            if (!GridStatusIOColumns.All.Contains(d.Table))
                problems.Add($"descriptor '{d.Name}' points at a table outside the generated registry");

            var t = d.Table;
            if (!t.Columns.Any(c => c.IsKey))
                problems.Add($"{t.Dataset}: no key column");

            var time = t.Columns.FirstOrDefault(c => c.SqlName == t.TimeColumn);
            if (time is null)
                problems.Add($"{t.Dataset}: TimeColumn '{t.TimeColumn}' is not a registry column");
            else if (time.SqlType is not (GridStatusIOSqlType.DateTime or GridStatusIOSqlType.Date))
                problems.Add($"{t.Dataset}: TimeColumn '{t.TimeColumn}' is not a date/time column");

            var reportDates = t.Columns.Count(c => c.Source == GridStatusIOColumnSource.ReportDate);
            if (t.HasReportDate != (reportDates == 1))
                problems.Add($"{t.Dataset}: HasReportDate={t.HasReportDate} but {reportDates} ReportDate column(s)");

            foreach (var c in t.Columns)
            {
                if (c.Source == GridStatusIOColumnSource.Json && string.IsNullOrEmpty(c.JsonName))
                    problems.Add($"{t.Dataset}.{c.SqlName}: JSON column without a JsonName");
                if (c.Source == GridStatusIOColumnSource.ReportDate && c.IsKey)
                    problems.Add($"{t.Dataset}.{c.SqlName}: ReportDate must not be a key");
                if (c.SqlType == GridStatusIOSqlType.Varchar && c.Length <= 0)
                    problems.Add($"{t.Dataset}.{c.SqlName}: VARCHAR without a length");
            }

            foreach (var dup in t.Columns.Where(c => c.JsonName is not null)
                         .GroupBy(c => c.JsonName!, StringComparer.Ordinal).Where(g => g.Count() > 1))
                problems.Add($"{t.Dataset}: JSON field '{dup.Key}' maps to {dup.Count()} columns");

            if (d.Mode == GridStatusIOMode.DayAhead &&
                (d.DayAheadSlotsCentral.Count == 0 || d.DayAheadSlotsCentral.Any(h => h is < 0 or > 23) ||
                 d.DayAheadSlotsCentral.Distinct().Count() != d.DayAheadSlotsCentral.Count))
                problems.Add($"{d.Name}: DayAhead needs distinct slot hours in 0..23");

            if (d.Mode == GridStatusIOMode.DailySnapshot && d.WindowEndDays <= d.WindowStartDays)
                problems.Add($"{d.Name}: snapshot window [{d.WindowStartDays}, {d.WindowEndDays}) is empty");
        }

        if (problems.Count > 0)
            throw new InvalidOperationException(
                "GridStatusIO descriptor registry is inconsistent: " + string.Join("; ", problems));
    }
}
