using DataLoader.Core.Sinks;

namespace DataLoader.ERCOT;

/// <summary>
/// One TVP column as <c>sql/ERCOT/002_CreateERCOTTvpTypes.sql</c> declares it: name, SQL type and
/// nullability. The CLR type the writer's DataTable uses is derived from the SQL type, so the descriptor
/// cannot drift from itself; a test parses 002 and pins NAME + ORDER + TYPE + NOT NULL.
/// </summary>
internal sealed record ErcotColumn(string Name, string SqlType, bool Nullable)
{
    public Type ClrType => ClrFor(SqlType);

    /// <summary>The width of a VARCHAR/CHAR column, else null.</summary>
    public int? MaxLength
    {
        get
        {
            var t = SqlType.Replace(" ", string.Empty).ToUpperInvariant();
            if (!t.StartsWith("VARCHAR(", StringComparison.Ordinal) && !t.StartsWith("CHAR(", StringComparison.Ordinal)) return null;
            var open = t.IndexOf('(');
            return int.Parse(t[(open + 1)..^1], System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    public static Type ClrFor(string sqlType)
    {
        var t = sqlType.Replace(" ", string.Empty).ToUpperInvariant();
        if (t.StartsWith("VARCHAR", StringComparison.Ordinal) || t.StartsWith("CHAR", StringComparison.Ordinal)) return typeof(string);
        if (t.StartsWith("DECIMAL", StringComparison.Ordinal)) return typeof(decimal);
        if (t.StartsWith("DATETIMEOFFSET", StringComparison.Ordinal)) return typeof(DateTimeOffset);
        if (t.StartsWith("DATETIME2", StringComparison.Ordinal)) return typeof(DateTime);
        return t switch
        {
            "DATE" => typeof(DateTime),
            "TINYINT" => typeof(byte),
            "BIT" => typeof(bool),
            "BIGINT" => typeof(long),
            "INT" => typeof(int),
            _ => throw new NotSupportedException($"No CLR mapping for SQL type {sqlType}.")
        };
    }
}

/// <summary>
/// The thirteen staged-scope tables (design §8, P1). Every column list is in TVP order: a TVP binds BY
/// POSITION, so this order IS the contract with <c>sql/ERCOT/002</c>.
/// </summary>
internal static class ErcotTables
{
    private const string Dec196 = "DECIMAL(19,6)";
    private const string Price = "DECIMAL(12,2)";
    private const string Dto = "DATETIMEOFFSET(0)";
    private const string Wall = "DATETIME2(0)";

    private static ErcotColumn K(string name, string type) => new(name, type, false);
    private static ErcotColumn N(string name, string type) => new(name, type, true);

    public static IReadOnlyList<ErcotColumn> ActualSystemLoadColumns { get; } = new[]
    {
        K("OperatingDay", "DATE"), K("HourEnding", "TINYINT"), K("DSTFlag", "BIT"), K("HourEndingAt", Dto),
        N("North", Dec196), N("South", Dec196), N("West", Dec196), N("Houston", Dec196), N("Total", Dec196),
        K("Source", "CHAR(1)"), N("ArchiveDocId", "BIGINT")
    };

    public static IReadOnlyList<ErcotColumn> LoadForecastWeatherZoneColumns { get; } = new[]
    {
        K("PostedWall", Wall), K("PostedRepeatFlag", "BIT"), K("DeliveryDate", "DATE"), K("HourEnding", "TINYINT"),
        K("DSTFlag", "BIT"), K("Model", "VARCHAR(8)"), K("PostedAt", Dto),
        K("Coast", Dec196), K("East", Dec196), K("FarWest", Dec196), K("North", Dec196), K("NorthCentral", Dec196),
        K("SouthCentral", Dec196), K("Southern", Dec196), K("West", Dec196), K("SystemTotal", Dec196),
        K("InUseFlag", "BIT"), K("Source", "CHAR(1)"), N("ArchiveDocId", "BIGINT")
    };

    public static IReadOnlyList<ErcotColumn> LoadForecastStudyAreaColumns { get; } = new[]
    {
        K("PostedWall", Wall), K("PostedRepeatFlag", "BIT"), K("DeliveryDate", "DATE"), K("HourEnding", "TINYINT"),
        K("DSTFlag", "BIT"), K("Model", "VARCHAR(8)"), K("PostedAt", Dto), K("Valley", Dec196),
        K("Source", "CHAR(1)"), N("ArchiveDocId", "BIGINT")
    };

    /// <summary>WPP value columns, API order (6 regions × Gen/COPHSL/STWPF/WGRPP, then HSLSystemWide).</summary>
    public static IReadOnlyList<string> WindValueColumns { get; } = Regional(
        new[] { "SystemWide", "Panhandle", "Coastal", "South", "West", "North" }, "STWPF", "WGRPP");

    /// <summary>Solar value columns, API order (7 regions × Gen/COPHSL/STPPF/PVGRPP, then HSLSystemWide).</summary>
    public static IReadOnlyList<string> SolarValueColumns { get; } = Regional(
        new[] { "SystemWide", "CenterWest", "NorthWest", "FarWest", "FarEast", "SouthEast", "CenterEast" }, "STPPF", "PVGRPP");

    public static IReadOnlyList<ErcotColumn> WindPowerForecastColumns { get; } = RegionalTable(WindValueColumns);

    public static IReadOnlyList<ErcotColumn> SolarPowerForecastColumns { get; } = RegionalTable(SolarValueColumns);

    public static IReadOnlyList<ErcotColumn> DamSettlementPointPriceColumns { get; } = new[]
    {
        K("DeliveryDate", "DATE"), K("HourEnding", "TINYINT"), K("DSTFlag", "BIT"), K("SettlementPoint", "VARCHAR(50)"), K("Price", Price)
    };

    public static IReadOnlyList<ErcotColumn> DamHourlyLmpColumns { get; } = new[]
    {
        K("DeliveryDate", "DATE"), K("HourEnding", "TINYINT"), K("DSTFlag", "BIT"), K("BusName", "VARCHAR(150)"), K("Lmp", Price)
    };

    public static IReadOnlyList<ErcotColumn> ScedLmpColumns { get; } = new[]
    {
        K("ScedTimestamp", Wall), K("RepeatHourFlag", "BIT"), K("SettlementPoint", "VARCHAR(50)"), K("Lmp", Price)
    };

    public static IReadOnlyList<ErcotColumn> RtmHubZonePriceColumns { get; } = new[]
    {
        K("DeliveryDate", "DATE"), K("DeliveryHour", "TINYINT"), K("DeliveryInterval", "TINYINT"), K("RepeatedHourFlag", "BIT"),
        K("SettlementPointName", "VARCHAR(50)"), K("SettlementPointType", "VARCHAR(10)"), K("Price", Price)
    };

    public static IReadOnlyList<ErcotColumn> DamHubZonePriceColumns { get; } = new[]
    {
        K("DeliveryDate", "DATE"), K("HourEnding", "TINYINT"), K("RepeatedHourFlag", "BIT"), K("SettlementPoint", "VARCHAR(50)"), K("Price", Price)
    };

    public static IReadOnlyList<ErcotColumn> FuelMixColumns { get; } = new[]
    {
        K("GenDateTime", Dto), K("Fuel", "VARCHAR(40)"), K("Gen", Dec196)
    };

    public static IReadOnlyList<ErcotColumn> PriceCorrectionColumns { get; } = new[]
    {
        K("Endpoint", "VARCHAR(40)"), K("DeliveryDate", "DATE"), K("DeliveryHour", "TINYINT"), K("DeliveryInterval", "TINYINT"),
        K("DSTFlag", "BIT"), K("PointName", "VARCHAR(150)"), K("PointType", "VARCHAR(10)"), K("PriceCorrectionWall", Wall),
        K("PriceOriginal", Price), K("PriceCorrected", Price), N("PriceCorrectionAt", Dto)
    };

    public static IReadOnlyList<ErcotColumn> ScedPriceCorrectionColumns { get; } = new[]
    {
        K("ScedTimestamp", Wall), K("RepeatHourFlag", "BIT"), K("SettlementPoint", "VARCHAR(50)"), K("PriceCorrectionWall", Wall),
        K("LmpOriginal", Price), K("LmpCorrected", Price), N("PriceCorrectionAt", Dto)
    };

    public static StagedScopeTable ActualSystemLoad { get; } = Table("ActualSystemLoad", ActualSystemLoadColumns);
    public static StagedScopeTable LoadForecastWeatherZone { get; } = Table("LoadForecastWeatherZone", LoadForecastWeatherZoneColumns);
    public static StagedScopeTable LoadForecastStudyArea { get; } = Table("LoadForecastStudyArea", LoadForecastStudyAreaColumns);
    public static StagedScopeTable WindPowerForecast { get; } = Table("WindPowerForecast", WindPowerForecastColumns);
    public static StagedScopeTable SolarPowerForecast { get; } = Table("SolarPowerForecast", SolarPowerForecastColumns);
    public static StagedScopeTable DamSettlementPointPrice { get; } = Table("DamSettlementPointPrice", DamSettlementPointPriceColumns);
    public static StagedScopeTable DamHourlyLmp { get; } = Table("DamHourlyLmp", DamHourlyLmpColumns);
    public static StagedScopeTable ScedLmp { get; } = Table("ScedLmp", ScedLmpColumns);
    public static StagedScopeTable RtmHubZonePrice { get; } = Table("RtmHubZonePrice", RtmHubZonePriceColumns);
    public static StagedScopeTable DamHubZonePrice { get; } = Table("DamHubZonePrice", DamHubZonePriceColumns);
    public static StagedScopeTable FuelMix { get; } = Table("FuelMix", FuelMixColumns);
    public static StagedScopeTable PriceCorrection { get; } = Table("PriceCorrection", PriceCorrectionColumns);
    public static StagedScopeTable ScedPriceCorrection { get; } = Table("ScedPriceCorrection", ScedPriceCorrectionColumns);

    /// <summary>All thirteen, in 002's order.</summary>
    public static IReadOnlyList<StagedScopeTable> All { get; } = new[]
    {
        ActualSystemLoad, LoadForecastWeatherZone, LoadForecastStudyArea, WindPowerForecast, SolarPowerForecast,
        DamSettlementPointPrice, DamHourlyLmp, ScedLmp, RtmHubZonePrice, DamHubZonePrice, FuelMix, PriceCorrection,
        ScedPriceCorrection
    };

    private static readonly Dictionary<string, IReadOnlyList<ErcotColumn>> ColumnsByTable = new(StringComparer.Ordinal)
    {
        ["arm.ActualSystemLoad"] = ActualSystemLoadColumns,
        ["arm.LoadForecastWeatherZone"] = LoadForecastWeatherZoneColumns,
        ["arm.LoadForecastStudyArea"] = LoadForecastStudyAreaColumns,
        ["arm.WindPowerForecast"] = WindPowerForecastColumns,
        ["arm.SolarPowerForecast"] = SolarPowerForecastColumns,
        ["arm.DamSettlementPointPrice"] = DamSettlementPointPriceColumns,
        ["arm.DamHourlyLmp"] = DamHourlyLmpColumns,
        ["arm.ScedLmp"] = ScedLmpColumns,
        ["arm.RtmHubZonePrice"] = RtmHubZonePriceColumns,
        ["arm.DamHubZonePrice"] = DamHubZonePriceColumns,
        ["arm.FuelMix"] = FuelMixColumns,
        ["arm.PriceCorrection"] = PriceCorrectionColumns,
        ["arm.ScedPriceCorrection"] = ScedPriceCorrectionColumns
    };

    /// <summary>The descriptor columns of a staged table (with SQL type and nullability).</summary>
    public static IReadOnlyList<ErcotColumn> ColumnsOf(StagedScopeTable table) => ColumnsByTable[table.Name];

    private static StagedScopeTable Table(string name, IReadOnlyList<ErcotColumn> columns) => new()
    {
        Name = $"arm.{name}",
        StageProcedure = $"arm.usp_Stage_{name}",
        ApplyProcedure = $"arm.usp_Apply_{name}",
        DiscardProcedure = $"arm.usp_Discard_{name}Stage",
        TableValuedParameterType = $"arm.{name}_Type",
        Columns = columns.Select(c => new StagedScopeColumn(c.Name, c.ClrType)).ToArray()
    };

    private static IReadOnlyList<string> Regional(string[] regions, string forecast, string potential)
    {
        var list = new List<string>();
        foreach (var r in regions)
        {
            list.Add($"Gen{r}");
            list.Add($"COPHSL{r}");
            list.Add($"{forecast}{r}");
            list.Add($"{potential}{r}");
        }

        list.Add("HSLSystemWide");
        return list;
    }

    private static IReadOnlyList<ErcotColumn> RegionalTable(IReadOnlyList<string> values)
    {
        var list = new List<ErcotColumn>
        {
            K("PostedWall", Wall), K("PostedRepeatFlag", "BIT"), K("DeliveryDate", "DATE"), K("HourEnding", "TINYINT"),
            K("DSTFlag", "BIT"), K("PostedAt", Dto)
        };
        list.AddRange(values.Select(v => N(v, Dec196)));
        list.Add(K("Source", "CHAR(1)"));
        list.Add(N("ArchiveDocId", "BIGINT"));
        return list;
    }
}
