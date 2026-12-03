namespace DataLoader.Hyperion;

/// <summary>How an endpoint is cut into work units. See docs/design/Hyperion.md §4.</summary>
internal enum HyperionMode
{
    /// <summary>
    /// One unit per scheduled run in Central hours <c>EarliestHourCentral … IntradayLastHourCentral</c>,
    /// over <c>[today−IntradayDaysBack, today]</c> (DailyProduction: the legacy hourly run).
    /// </summary>
    Intraday,

    /// <summary>One unit per Central day over <c>[today−DaysBack, today]</c> (floors per endpoint).</summary>
    DailyWindow,

    /// <summary>One unit per Central day, no dates in the request (LongTermForecast).</summary>
    Snapshot,

    /// <summary>
    /// One unit per Central day for the current forecast month, with the vintage rule
    /// (ShortTermForecast, design §4).
    /// </summary>
    ForecastMonth,

    /// <summary>One unit per production month; the hot months are re-read once a week (ProductionByWell).</summary>
    ProductionMonths
}

/// <summary>
/// One endpoint's hand-written descriptor: how it is scheduled. Its columns come from the
/// GENERATED <see cref="HyperionColumns"/> registry via <see cref="Table"/>.
/// </summary>
internal sealed class HyperionEndpoint
{
    public required HyperionTable Table { get; init; }
    public required HyperionMode Mode { get; init; }

    /// <summary>Vendor endpoint name (lower case), used in keys, settings and logs.</summary>
    public string Name => Table.Endpoint;

    /// <summary>
    /// Floor on the setting <c>DaysBack</c> for a <see cref="HyperionMode.DailyWindow"/>
    /// endpoint. The larger of the two wins, so the operator lever can only widen the window.
    /// </summary>
    public int? MinDaysBack { get; init; }

    /// <summary>Whether the endpoint runs when <c>EndpointEnabled</c> does not mention it.</summary>
    public bool EnabledByDefault { get; init; } = true;

    /// <summary>Whether a backfill run window applies to this endpoint.</summary>
    public bool SupportsBackfill => Mode is HyperionMode.DailyWindow or HyperionMode.Intraday or HyperionMode.ProductionMonths;
}

/// <summary>The ten active endpoints (the legacy <c>dbo.API_Info</c> rows with <c>IsActive = 1</c>).</summary>
internal static class HyperionDescriptors
{
    public static readonly IReadOnlyList<HyperionEndpoint> All = new[]
    {
        new HyperionEndpoint { Table = HyperionColumns.DailyProduction, Mode = HyperionMode.Intraday },

        // Published ~2 days late (2026-12-02: data through 11-30).
        new HyperionEndpoint { Table = HyperionColumns.DailyFrackedFeet, Mode = HyperionMode.DailyWindow },
        new HyperionEndpoint { Table = HyperionColumns.Rigs, Mode = HyperionMode.DailyWindow },
        new HyperionEndpoint { Table = HyperionColumns.FracCrews, Mode = HyperionMode.DailyWindow },

        // ~15 days late (2026-12-02: through 11-16 plus a partial 11-17).
        new HyperionEndpoint { Table = HyperionColumns.DucsByOperator, Mode = HyperionMode.DailyWindow, MinDaysBack = 30 },

        // Windowed on start_date; end_date arrives days later.
        new HyperionEndpoint { Table = HyperionColumns.Completions, Mode = HyperionMode.DailyWindow, MinDaysBack = 60 },

        // Windowed on spud_date; completion_date / production_first_date arrive months later.
        // ~7 rows per spud day, so a year is 1-2 pages.
        new HyperionEndpoint { Table = HyperionColumns.Wells, Mode = HyperionMode.DailyWindow, MinDaysBack = 365 },

        new HyperionEndpoint { Table = HyperionColumns.LongTermForecast, Mode = HyperionMode.Snapshot },
        new HyperionEndpoint { Table = HyperionColumns.ShortTermForecast, Mode = HyperionMode.ForecastMonth },
        new HyperionEndpoint { Table = HyperionColumns.ProductionByWell, Mode = HyperionMode.ProductionMonths },
    };

    public static HyperionEndpoint? Find(string name) =>
        All.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(e.Table.Table, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Fails at startup if the hand-written descriptors and the generated registry disagree:
    /// every registry table needs exactly one descriptor, and the modes that put a date window
    /// in the request need a window field to check rows against.
    /// </summary>
    public static void Validate()
    {
        var byTable = All.GroupBy(e => e.Table.Table, StringComparer.OrdinalIgnoreCase).ToList();
        var dup = byTable.FirstOrDefault(g => g.Count() > 1);
        if (dup is not null)
            throw new InvalidOperationException($"Hyperion: table {dup.Key} has {dup.Count()} descriptors.");

        foreach (var table in HyperionColumns.All)
            if (!All.Any(e => ReferenceEquals(e.Table, table)))
                throw new InvalidOperationException($"Hyperion: generated table {table.Table} has no descriptor.");

        foreach (var e in All)
        {
            if (e.Mode != HyperionMode.Snapshot && e.Table.WindowField is null)
                throw new InvalidOperationException($"Hyperion: {e.Name} ({e.Mode}) needs a window field.");
            if (e.Table.WindowField is not null &&
                !e.Table.Columns.Any(c => c.Field == e.Table.WindowField &&
                                          c.SqlType is HyperionSqlType.Date or HyperionSqlType.DateTime))
                throw new InvalidOperationException($"Hyperion: {e.Name} window field {e.Table.WindowField} is not a date column.");
            if (e.Mode == HyperionMode.ForecastMonth && !e.Table.Columns.Any(c => c.Field == HyperionVintage.Field))
                throw new InvalidOperationException($"Hyperion: {e.Name} has no {HyperionVintage.Field} column.");
        }
    }
}

/// <summary>Names the ShortTermForecast vintage rule depends on.</summary>
internal static class HyperionVintage
{
    /// <summary>The vintage field in the vendor row.</summary>
    public const string Field = "forecast_run_date";
}
