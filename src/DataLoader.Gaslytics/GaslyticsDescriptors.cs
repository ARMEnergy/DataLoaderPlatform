using DataLoader.Core.Sinks;
using static DataLoader.Gaslytics.GaslyticsColumn;

namespace DataLoader.Gaslytics;

internal enum GaslyticsEndpointKind
{
    DemandForecast,
    PipelineFlows,
    MarketBalances
}

/// <summary>
/// One endpoint: its path, its columns in TVP order, and the stage/apply/discard contract of its
/// <c>arm</c> table. Everything the reader, the row builder and the writer need comes from here.
/// </summary>
internal sealed class GaslyticsEndpoint
{
    private readonly Dictionary<string, int> _index;

    public GaslyticsEndpoint(GaslyticsEndpointKind kind, string name, string table, IReadOnlyList<GaslyticsColumn> columns)
    {
        Kind = kind;
        Name = name;
        Table = table;
        Columns = columns;
        _index = columns.Select((c, i) => (c.Name, i)).ToDictionary(t => t.Name, t => t.i, StringComparer.Ordinal);
        KeyIndexes = columns.Select((c, i) => (c, i)).Where(t => t.c.IsKey).Select(t => t.i).ToArray();

        StagedTable = new StagedScopeTable
        {
            Name = $"arm.{table}",
            StageProcedure = $"arm.usp_Stage_{table}",
            ApplyProcedure = $"arm.usp_Apply_{table}",
            DiscardProcedure = $"arm.usp_Discard_{table}Stage",
            TableValuedParameterType = $"arm.{table}_Type",
            Columns = columns.Select(c => new StagedScopeColumn(c.Name, c.ClrType)).ToArray()
        };
    }

    public GaslyticsEndpointKind Kind { get; }

    /// <summary>The URL path segment and the name used in config, keys and logs.</summary>
    public string Name { get; }

    /// <summary>The <c>arm</c> table name without schema, e.g. <c>PipelineFlows</c>.</summary>
    public string Table { get; }

    public IReadOnlyList<GaslyticsColumn> Columns { get; }

    /// <summary>Positions of the natural-key columns (they lead the TVP, in PK order).</summary>
    public IReadOnlyList<int> KeyIndexes { get; }

    public StagedScopeTable StagedTable { get; }

    /// <summary>Position of a column by name; throws if the endpoint has no such column.</summary>
    public int IndexOf(string column) =>
        _index.TryGetValue(column, out var i)
            ? i
            : throw new InvalidOperationException($"Gaslytics {Name}: no column '{column}'.");

    /// <summary>Position of a column by name, or -1.</summary>
    public int TryIndexOf(string column) => _index.TryGetValue(column, out var i) ? i : -1;
}

/// <summary>
/// The three endpoints, their columns (exactly <c>sql/Gaslytics/002</c>: NAME + ORDER + TYPE),
/// sort strings and per-unit ceilings. ⚠ The column lists ARE the TVP contract: a TVP binds by
/// position, so a reorder here silently shifts every value into the wrong column. Change 002,
/// 003 and this file in one pass (design §7.4).
/// </summary>
internal static class GaslyticsDescriptors
{
    public const string ForecastName = "modeled-demand-forecast";
    public const string FlowsName = "pipeline-flows";
    public const string BalancesName = "market-balances-data";

    public const string Daily = "Daily";

    /// <summary>Pipeline-flows aggregate frequencies, each discovered by one <c>GroupBy=flowDate</c> (§4.1).</summary>
    public static readonly IReadOnlyList<string> FlowAggregateFrequencies = new[] { "Weekly", "Monthly", "Seasonal", "Annual" };

    // ---- sorts (API §2.4, design §12a: every one verified accepted) ---------------------------

    /// <summary>Single-date flows unit: the full G2 key minus the (constant) flowDate.</summary>
    public const string FlowsSingleDateSort =
        "dateFrequency:asc,nominationCycle:asc,pipelineId:asc,componentPointId:asc,locationTypeCode:asc";

    /// <summary>Multi-date flows unit (THR warm, Far future): verified 2026-12-16 (§12a).</summary>
    public const string FlowsMultiDateSort = "flowDate:asc," + FlowsSingleDateSort;

    /// <summary>Balances: covers the key within one frequency if geographyPov ↔ geographyPovId is 1:1 (§12 item 3).</summary>
    public const string BalancesSort = "flowDate:asc,geographyPov:asc,concept:asc,category:asc,rowOrderRanking:asc";

    /// <summary>Forecast: verified 2026-12-16 (§12a); with one vintage, covers the key.</summary>
    public const string ForecastSort = "flowDate:asc,modelId:asc,pointOfView:asc";

    // ---- page-1 row ceilings (§6.2): ~2x the largest observed, far below the unfiltered totals --

    public const int CeilingFlowsDay = 200_000;
    public const int CeilingFlowsAggregate = 100_000;
    public const int CeilingFlowsThrPerDay = 2_000;
    public const int CeilingFlowsFuture = 200_000;
    public const int CeilingBalancesPerDay = 5_000;
    public const int CeilingForecast = 20_000;

    // ---- arm.DemandForecast_Type: 21 columns ---------------------------------------------------

    public static readonly GaslyticsEndpoint DemandForecast = new(
        GaslyticsEndpointKind.DemandForecast, ForecastName, "DemandForecast", new[]
        {
            Date("ForecastDate", "forecastDate", key: true),
            Date("FlowDate", "flowDate", key: true),
            Int("ModelId", "modelId", key: true),
            Instant("LastModifiedAt", "lastModifiedDate"),
            Str("DateFrequency", "dateFrequency", 16),
            Str("DateFrequencyDesc", "dateFrequencyDesc", 50),
            Str("ModelType", "modelType", 60),
            Int("ModelTypeId", "modelTypeId"),
            Str("MarketType", "marketType", 60),
            Int("MarketTypeId", "marketTypeId"),
            Str("FunctionType", "functionType", 50),
            Int("FunctionTypeId", "functionTypeId"),
            Str("PointOfView", "pointOfView", 60),
            Str("Domain", "domain", 60),
            Int("DomainId", "domainId"),
            Str("Region", "region", 60),
            Int("RegionId", "regionId"),
            Str("Subregion", "subregion", 60),
            Int("SubregionId", "subregionId"),
            Str("Uom", "uom", 12),
            Dec("Volume", "volume", 19, 6)
        });

    // ---- arm.PipelineFlows_Type: 50 columns ----------------------------------------------------

    public static readonly GaslyticsEndpoint PipelineFlows = new(
        GaslyticsEndpointKind.PipelineFlows, FlowsName, "PipelineFlows", new[]
        {
            Date("FlowDate", "flowDate", key: true),
            Str("DateFrequency", "dateFrequency", 16, key: true),
            Str("NominationCycle", "nominationCycle", 4, key: true),
            Int("PipelineId", "pipelineId", key: true),
            Str("ComponentPointId", "componentPointId", 20, key: true),
            Str("LocationTypeCode", "locationTypeCode", 8, key: true),
            Instant("LastModifiedAt", "lastModifiedDate"),
            Str("DateFrequencyDesc", "dateFrequencyDesc", 150),
            Int("LegacyPointLogicPointId", "legacyPointLogicPointId"),
            Str("LegacyPointLogicLciId", "legacyPointLogicLciId", 30),
            Int("LegacyBentekPointId", "legacyBentekPointId"),
            Wall("ComponentCreateDate", "componentCreateDate"),
            Big("PipelineOperatorId", "pipelineOperatorId"),
            Str("PipelineOperatorName", "pipelineOperatorName", 100),
            Str("PipelineName", "pipelineName", 120),
            Str("PointName", "pointName", 150),
            Str("MeterTypePrimary", "meterTypePrimary", 50),
            Int("MeterTypeIdPrimary", "meterTypeIdPrimary"),
            Int("MeterTypeIdSecondary", "meterTypeIdSecondary"),
            Str("MeterTypeSecondary", "meterTypeSecondary", 80),
            Str("LocationDescription", "locationDescription", 50),
            Int("LocationTypeId", "locationTypeId"),
            Str("FlowDirection", "flowDirection", 100),
            Str("FlowDirectionCode", "flowDirectionCode", 8),
            Int("FlowDirectionId", "flowDirectionId"),
            Str("Zone", "zone", 60),
            Int("CompanyId", "companyId"),
            Str("ConnectingParty", "connectingParty", 150),
            Int("LocProp", "locProp"),
            Bit("PointIsActive", "pointIsActive"),
            Str("Domain", "domain", 50),
            Int("DomainId", "domainId"),
            Int("RegionId", "regionId"),
            Str("Region", "region", 50),
            Int("SubregionId", "subregionId"),
            Str("Subregion", "subregion", 50),
            Int("StateId", "stateId"),
            Str("State", "state", 50),
            Int("CountyId", "countyId"),
            Str("County", "county", 80),
            Str("ProducingArea", "producingArea", 60),
            Int("ProducingAreaId", "producingAreaId"),
            // ⚠ DECIMAL(12,9) per 002 (the SQL contract); design §7.1 says DECIMAL(9,6).
            Dec("Latitude", "latitude", 12, 9),
            Dec("Longitude", "longitude", 12, 9),
            Dec("DesignCapacity", "designCapacity", 19, 6),
            Str("Uom", "uom", 12),
            Dec("OperationalCapacity", "operationalCapacity", 19, 6),
            Dec("ScheduledVolume", "scheduledVolume", 19, 6),
            Dec("Utilization", "utilization", 28, 12),
            Bit("BestAvailable", "bestAvailable")
        });

    // ---- arm.MarketBalances_Type: 19 columns ---------------------------------------------------

    public static readonly GaslyticsEndpoint MarketBalances = new(
        GaslyticsEndpointKind.MarketBalances, BalancesName, "MarketBalances", new[]
        {
            Date("FlowDate", "flowDate", key: true),
            Str("DateFrequency", "dateFrequency", 16, key: true),
            Int("GeographyPovId", "geographyPovId", key: true),
            Str("Concept", "concept", 30, key: true),
            Str("Category", "category", 80, key: true),
            Int("RowOrderRanking", "rowOrderRanking", key: true),
            Instant("LastModifiedAt", "lastModifiedDate"),
            Str("DateFrequencyDesc", "dateFrequencyDesc", 150),
            Str("Domain", "domain", 50),
            Int("DomainId", "domainId"),
            Str("Region", "region", 50),
            Int("RegionId", "regionId"),
            Str("Subregion", "subregion", 50),
            Int("SubregionId", "subregionId"),
            Str("GeographyType", "geographyType", 30),
            Str("GeographyPov", "geographyPov", 50),
            Str("ModelId", "modelId", 80),
            Str("Uom", "uom", 12),
            Dec("Value", "value", 19, 6)
        });

    /// <summary>All endpoints, in RUN order (§4.5): the forecast, whose loss is permanent, never waits.</summary>
    public static readonly IReadOnlyList<GaslyticsEndpoint> All = new[] { DemandForecast, PipelineFlows, MarketBalances };

    public static GaslyticsEndpoint? Find(string? name) =>
        All.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Fails at startup if a descriptor is internally inconsistent (a key/nullability or naming slip
    /// would otherwise surface as a failing apply or silently shifted columns).
    /// </summary>
    public static void Validate()
    {
        var expected = new Dictionary<GaslyticsEndpointKind, (int Columns, int Keys)>
        {
            [GaslyticsEndpointKind.DemandForecast] = (21, 3),
            [GaslyticsEndpointKind.PipelineFlows] = (50, 6),
            [GaslyticsEndpointKind.MarketBalances] = (19, 6)
        };

        foreach (var endpoint in All)
        {
            endpoint.StagedTable.Validate();

            var (columns, keys) = expected[endpoint.Kind];
            if (endpoint.Columns.Count != columns)
                throw new InvalidOperationException(
                    $"Gaslytics {endpoint.Name}: {endpoint.Columns.Count} columns, expected {columns} (sql/Gaslytics/002).");
            if (endpoint.KeyIndexes.Count != keys)
                throw new InvalidOperationException(
                    $"Gaslytics {endpoint.Name}: {endpoint.KeyIndexes.Count} key columns, expected {keys}.");

            // Key columns lead the TVP, in PK order (002's contract comment).
            for (var i = 0; i < keys; i++)
                if (!endpoint.Columns[i].IsKey)
                    throw new InvalidOperationException(
                        $"Gaslytics {endpoint.Name}: key columns must come first; column {i} '{endpoint.Columns[i].Name}' is not a key.");

            var json = new HashSet<string>(StringComparer.Ordinal);
            foreach (var column in endpoint.Columns)
            {
                if (!json.Add(column.JsonName))
                    throw new InvalidOperationException($"Gaslytics {endpoint.Name}: duplicate JSON field '{column.JsonName}'.");
                if (column.Kind == GaslyticsColumnKind.String && column.MaxLength is null)
                    throw new InvalidOperationException($"Gaslytics {endpoint.Name}.{column.Name}: string without a length.");
                if (column.Kind == GaslyticsColumnKind.Decimal && column.Precision == 0)
                    throw new InvalidOperationException($"Gaslytics {endpoint.Name}.{column.Name}: decimal without precision.");
            }

            // The scope assertion (P2) needs these by name.
            endpoint.IndexOf("FlowDate");
            if (endpoint.Kind == GaslyticsEndpointKind.DemandForecast)
                endpoint.IndexOf("ForecastDate");
            else
                endpoint.IndexOf("DateFrequency");
            if (endpoint.Kind == GaslyticsEndpointKind.PipelineFlows)
                endpoint.IndexOf("LocationTypeCode");
        }
    }
}
