using DataLoader.Core.Sinks;

namespace DataLoader.ERCOT;

internal enum ErcotReportKind
{
    Asl,
    Forecast,
    DamSpp,
    DamLmp,
    Sced,
    RtmHubZone,
    DamHubZone,
    FuelMix,
    Corrections
}

/// <summary>Which host a report talks to. Only <see cref="Api"/> is behind the circuit breaker (§4.2).</summary>
internal enum ErcotTransport
{
    Api,
    Mis,
    Dashboard
}

/// <summary>The three <c>hourEnding</c> forms (API §1.7). The wrong form fails the unit (§7.3).</summary>
internal enum ErcotHourFormat
{
    /// <summary><c>"01:00"</c>…<c>"24:00"</c> (NP6-346, NP4-190, NP4-183; the ASL and DAM annual archive/XLSX).</summary>
    TwoDigit,

    /// <summary><c>"1:00"</c>…<c>"24:00"</c> (NP3-565/566).</summary>
    OneDigit,

    /// <summary>An integer 1…24 (NP4-742/745's API, the correction endpoints, the RTM annual file).</summary>
    Integer,

    /// <summary>
    /// A zero-padded two-digit integer <c>"01"</c>…<c>"24"</c>: the NP4-742/745 ARCHIVE CSVs (seen on the first
    /// live repair, 2026-12-18; every MIS/archive WPP and solar file writes <c>HOUR_ENDING</c> this way, while
    /// their API serves a plain integer).
    /// </summary>
    PaddedInteger
}

/// <summary>One expected entry of the data endpoint's <c>fields[]</c> (API §1.4).</summary>
internal sealed record ErcotField(string Name, string DataType);

/// <summary>One forecast value: its API field name, its archive CSV header, and its arm column.</summary>
/// <remarks>
/// <paramref name="Nullable"/> is per VALUE (§7.3): the only legitimate NULLs are WPP/solar `gen*` and
/// `HSLSystemWide` (the future hours); any other NULL fails the unit.
/// </remarks>
internal sealed record ForecastValue(string ApiName, string ArchiveHeader, string Column, bool Nullable = false);

/// <summary>The forecast-specific parts of a descriptor (§5.3, §5.9).</summary>
internal sealed class ForecastSpec
{
    public required ErcotHourFormat ApiHourFormat { get; init; }
    public required ErcotHourFormat ArchiveHourFormat { get; init; }
    public required IReadOnlyList<ForecastValue> Values { get; init; }

    /// <summary>LF postings carry 8 / 4 models; WPP/solar have no model.</summary>
    public int ExpectedModels { get; init; }

    public bool HasInUseFlag { get; init; }

    /// <summary>The fall-back day has a 25th label (HE 2 Y). False only for LFSA (API §4.3).</summary>
    public required bool FallBackRepeat { get; init; }

    /// <summary>True for WPP/solar: completeness is the rolling 215/216/217-label window (§5.9).</summary>
    public required bool RollingWindow { get; init; }

    /// <summary>The minute a posting nominally lands (HH:30 LF, ~HH:55 WPP/solar), for "overdue" (§5.3.1).</summary>
    public required int NominalMinute { get; init; }

    public required string ArchiveDateHeader { get; init; }
    public required string ArchiveHourHeader { get; init; }
    public string? ArchiveModelHeader { get; init; }
    public string? ArchiveInUseHeader { get; init; }
    public string ArchiveDstHeader { get; init; } = "DSTFlag";

    /// <summary>The exact archive CSV header set (§5.3.4, §13a item 4): every column, in file order.</summary>
    public IReadOnlyList<string> ArchiveHeaders
    {
        get
        {
            var list = new List<string> { ArchiveDateHeader, ArchiveHourHeader };
            list.AddRange(Values.Select(v => v.ArchiveHeader));
            if (ArchiveModelHeader is not null) list.Add(ArchiveModelHeader);
            if (ArchiveInUseHeader is not null) list.Add(ArchiveInUseHeader);
            list.Add(ArchiveDstHeader);
            return list;
        }
    }
}

/// <summary>
/// One ERCOT report (design §7.1 <c>ErcotReports</c>): its EMIL, path, the <c>fields[]</c> it must
/// return, the filter it is windowed on, its hour-ending form, the spring label it does NOT publish, its
/// arm table and its fill defaults.
/// </summary>
internal sealed class ErcotReport
{
    /// <summary>The <c>EnabledReports</c> name, also the resume-key prefix.</summary>
    public required string Name { get; init; }

    public required ErcotReportKind Kind { get; init; }
    public required ErcotTransport Transport { get; init; }

    /// <summary>The EMIL id (<c>NP6-346-CD</c>), upper case as the archive's <c>product.emilId</c> echoes it.</summary>
    public string Emil { get; init; } = string.Empty;

    /// <summary>Data-endpoint path under <c>ApiBaseUrl</c>, e.g. <c>np6-346-cd/act_sys_load_by_fzn</c>.</summary>
    public string ApiPath { get; init; } = string.Empty;

    /// <summary>The range filter a unit is windowed on (<c>operatingDay</c>, <c>postedDatetime</c>, ...).</summary>
    public string FilterField { get; init; } = string.Empty;

    /// <summary><c>DATE</c> or <c>DATETIME</c>: decides the bound format (§3.5).</summary>
    public string FilterDataType { get; init; } = "DATE";

    public IReadOnlyList<ErcotField> Fields { get; init; } = Array.Empty<ErcotField>();

    public ErcotHourFormat HourFormat { get; init; } = ErcotHourFormat.TwoDigit;

    /// <summary>The spring-forward label the product does NOT publish: 3, or 2 for solar (§3.2).</summary>
    public int SpringAbsentHour { get; init; } = 3;

    public StagedScopeTable? Table { get; init; }

    public ForecastSpec? Forecast { get; init; }

    /// <summary>MIS reportTypeId (annual files) and the <c>FriendlyName</c> prefix.</summary>
    public int ReportTypeId { get; init; }

    public string MisPrefix { get; init; } = string.Empty;

    public DateTime DefaultFillFrom { get; init; } = DateTime.MinValue;
    public int DefaultFillMax { get; init; }

    /// <summary>The archive repair's CSV header (ASL only; forecasts use <see cref="ForecastSpec"/>).</summary>
    public IReadOnlyList<string> ArchiveHeaders { get; init; } = Array.Empty<string>();

    public override string ToString() => Name;
}

/// <summary>Which arm table a correction endpoint lands in (§8.6): RTM <c>splmp</c> has no delivery date.</summary>
internal enum ErcotCorrectionShape
{
    DamSpp,
    DamEblmp,
    RtmSpp,
    RtmSplmp
}

/// <summary>One price-correction data endpoint (§5.8, ER5).</summary>
internal sealed class ErcotCorrectionEndpoint
{
    /// <summary>The report name, also <c>@Endpoint</c> and the key's <c>ep=</c> token; equals the SQL validator's list.</summary>
    public required string Name { get; init; }

    public required string Emil { get; init; }
    public required ErcotCorrectionShape Shape { get; init; }
    public required IReadOnlyList<ErcotField> Fields { get; init; }

    /// <summary>The first correction month the API serves (DAM 2011-04, RTM 2012-04; §13a item 9).</summary>
    public required DateTime FirstMonth { get; init; }

    /// <summary>
    /// True when <c>priceCorrectionTime</c> is range-filterable (confirmed for both <c>_spp</c>; assumed for
    /// <c>_eblmp</c>/<c>_splmp</c>, which the field-set check verifies on the first read). False switches
    /// the endpoint to the delivery-date fallback window of <c>CorrectionsFallbackDaysBack</c> (§5.8).
    /// </summary>
    public required bool CorrectionTimeRange { get; init; }

    public string ApiPath => $"{Emil.ToLowerInvariant()}/{Name}";

    public StagedScopeTable Table => Shape == ErcotCorrectionShape.RtmSplmp ? ErcotTables.ScedPriceCorrection : ErcotTables.PriceCorrection;

    public override string ToString() => Name;
}

internal static class ErcotCorrectionEndpoints
{
    private static ErcotField F(string n, string t) => new(n, t);

    public static ErcotCorrectionEndpoint DamSpp { get; } = new()
    {
        Name = "dam_price_corrections_spp", Emil = "NP4-196-M", Shape = ErcotCorrectionShape.DamSpp,
        FirstMonth = new DateTime(2011, 4, 1), CorrectionTimeRange = true,
        Fields = new[]
        {
            F("deliveryDate", "DATE"), F("deliveryHour", "INTEGER"), F("settlementPoint", "STRING"), F("SPPOriginal", "DOUBLE"),
            F("SPPCorrected", "DOUBLE"), F("priceCorrectionTime", "DATETIME"), F("DSTFlag", "BOOLEAN")
        }
    };

    /// <summary>
    /// API field names observed on the first live run (2026-12-18). The bus field is <c>electricalBus</c>,
    /// not the MIS CSV's <c>ElectricBusName</c> that the design guessed from during the 2026-12-17 outage.
    /// </summary>
    public static ErcotCorrectionEndpoint DamEblmp { get; } = new()
    {
        Name = "dam_price_corrections_eblmp", Emil = "NP4-196-M", Shape = ErcotCorrectionShape.DamEblmp,
        FirstMonth = new DateTime(2011, 4, 1), CorrectionTimeRange = true,
        Fields = new[]
        {
            F("deliveryDate", "DATE"), F("deliveryHour", "INTEGER"), F("electricalBus", "STRING"), F("LMPOriginal", "DOUBLE"),
            F("LMPCorrected", "DOUBLE"), F("priceCorrectionTime", "DATETIME"), F("DSTFlag", "BOOLEAN")
        }
    };

    public static ErcotCorrectionEndpoint RtmSpp { get; } = new()
    {
        Name = "rtm_price_corrections_spp", Emil = "NP4-197-M", Shape = ErcotCorrectionShape.RtmSpp,
        FirstMonth = new DateTime(2012, 4, 1), CorrectionTimeRange = true,
        Fields = new[]
        {
            F("deliveryDate", "DATE"), F("deliveryHour", "INTEGER"), F("deliveryInterval", "INTEGER"), F("settlementPointName", "STRING"),
            F("settlementPointType", "STRING"), F("SPPOriginal", "DOUBLE"), F("SPPCorrected", "DOUBLE"),
            F("priceCorrectionTime", "DATETIME"), F("DSTFlag", "BOOLEAN")
        }
    };

    /// <summary>
    /// No delivery date (keyed on the SCED run). API field names observed on the first live run (2026-12-18):
    /// the point is <c>settlementPointName</c>, not the MIS CSV's <c>SettlementPoint</c> the design guessed from.
    /// </summary>
    public static ErcotCorrectionEndpoint RtmSplmp { get; } = new()
    {
        Name = "rtm_price_corrections_splmp", Emil = "NP4-197-M", Shape = ErcotCorrectionShape.RtmSplmp,
        FirstMonth = new DateTime(2012, 4, 1), CorrectionTimeRange = true,
        Fields = new[]
        {
            F("SCEDTimestamp", "DATETIME"), F("settlementPointName", "STRING"), F("LMPOriginal", "DOUBLE"), F("LMPCorrected", "DOUBLE"),
            F("priceCorrectionTime", "DATETIME"), F("DSTFlag", "BOOLEAN")
        }
    };

    public static IReadOnlyList<ErcotCorrectionEndpoint> All { get; } = new[] { DamSpp, DamEblmp, RtmSpp, RtmSplmp };

    public static ErcotCorrectionEndpoint? Find(string? name) =>
        All.FirstOrDefault(e => string.Equals(e.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>The twelve reports (design §5, §11.1).</summary>
internal static class ErcotReports
{
    private static ErcotField F(string n, string t) => new(n, t);

    private static readonly DateTime ApiStart = new(2023, 12, 11);

    public static ErcotReport Asl { get; } = new()
    {
        Name = "asl", Kind = ErcotReportKind.Asl, Transport = ErcotTransport.Api, Emil = "NP6-346-CD",
        ApiPath = "np6-346-cd/act_sys_load_by_fzn", FilterField = "operatingDay", FilterDataType = "DATE",
        HourFormat = ErcotHourFormat.TwoDigit, SpringAbsentHour = 3, Table = ErcotTables.ActualSystemLoad,
        DefaultFillFrom = ApiStart, DefaultFillMax = 40,
        Fields = new[]
        {
            F("operatingDay", "DATE"), F("hourEnding", "STRING"), F("north", "DOUBLE"), F("south", "DOUBLE"), F("west", "DOUBLE"),
            F("houston", "DOUBLE"), F("total", "DOUBLE"), F("DSTFlag", "BOOLEAN")
        },
        ArchiveHeaders = new[] { "OperDay", "HourEnding", "NORTH", "SOUTH", "WEST", "HOUSTON", "TOTAL", "DSTFlag" }
    };

    public static ErcotReport LfWeatherZone { get; } = new()
    {
        Name = "lf-weather-zone", Kind = ErcotReportKind.Forecast, Transport = ErcotTransport.Api, Emil = "NP3-565-CD",
        ApiPath = "np3-565-cd/lf_by_model_weather_zone", FilterField = "postedDatetime", FilterDataType = "DATETIME",
        HourFormat = ErcotHourFormat.OneDigit, SpringAbsentHour = 3, Table = ErcotTables.LoadForecastWeatherZone,
        DefaultFillFrom = ApiStart, DefaultFillMax = 40,
        Fields = new[]
        {
            F("postedDatetime", "DATETIME"), F("deliveryDate", "DATE"), F("hourEnding", "STRING"), F("coast", "DOUBLE"),
            F("east", "DOUBLE"), F("farWest", "DOUBLE"), F("north", "DOUBLE"), F("northCentral", "DOUBLE"),
            F("southCentral", "DOUBLE"), F("southern", "DOUBLE"), F("west", "DOUBLE"), F("systemTotal", "DOUBLE"),
            F("model", "STRING"), F("inUseFlag", "BOOLEAN"), F("DSTFlag", "BOOLEAN")
        },
        Forecast = new ForecastSpec
        {
            ApiHourFormat = ErcotHourFormat.OneDigit, ArchiveHourFormat = ErcotHourFormat.OneDigit,
            ExpectedModels = 8, HasInUseFlag = true, FallBackRepeat = true, RollingWindow = false, NominalMinute = 30,
            ArchiveDateHeader = "DeliveryDate", ArchiveHourHeader = "HourEnding", ArchiveModelHeader = "Model",
            ArchiveInUseHeader = "InUseFlag",
            Values = new[]
            {
                new ForecastValue("coast", "Coast", "Coast"), new ForecastValue("east", "East", "East"),
                new ForecastValue("farWest", "FarWest", "FarWest"), new ForecastValue("north", "North", "North"),
                new ForecastValue("northCentral", "NorthCentral", "NorthCentral"),
                new ForecastValue("southCentral", "SouthCentral", "SouthCentral"),
                new ForecastValue("southern", "Southern", "Southern"), new ForecastValue("west", "West", "West"),
                new ForecastValue("systemTotal", "SystemTotal", "SystemTotal")
            }
        }
    };

    public static ErcotReport LfStudyArea { get; } = new()
    {
        Name = "lf-study-area", Kind = ErcotReportKind.Forecast, Transport = ErcotTransport.Api, Emil = "NP3-566-CD",
        ApiPath = "np3-566-cd/lf_by_model_study_area", FilterField = "postedDatetime", FilterDataType = "DATETIME",
        HourFormat = ErcotHourFormat.OneDigit, SpringAbsentHour = 3, Table = ErcotTables.LoadForecastStudyArea,
        DefaultFillFrom = ApiStart, DefaultFillMax = 40,
        Fields = new[]
        {
            F("postedDatetime", "DATETIME"), F("deliveryDate", "DATE"), F("hourEnding", "STRING"), F("valley", "DOUBLE"),
            F("model", "STRING"), F("DSTFlag", "BOOLEAN")
        },
        Forecast = new ForecastSpec
        {
            ApiHourFormat = ErcotHourFormat.OneDigit, ArchiveHourFormat = ErcotHourFormat.OneDigit,
            ExpectedModels = 4, HasInUseFlag = false, FallBackRepeat = false, RollingWindow = false, NominalMinute = 30,
            ArchiveDateHeader = "DeliveryDate", ArchiveHourHeader = "HourEnding", ArchiveModelHeader = "Model",
            Values = new[] { new ForecastValue("valley", "Valley", "Valley") }
        }
    };

    public static ErcotReport Wpp { get; } = new()
    {
        Name = "wpp", Kind = ErcotReportKind.Forecast, Transport = ErcotTransport.Api, Emil = "NP4-742-CD",
        ApiPath = "np4-742-cd/wpp_hrly_actual_fcast_geo", FilterField = "postedDatetime", FilterDataType = "DATETIME",
        HourFormat = ErcotHourFormat.Integer, SpringAbsentHour = 3, Table = ErcotTables.WindPowerForecast,
        DefaultFillFrom = ApiStart, DefaultFillMax = 40,
        Fields = RegionalFields(ErcotTables.WindValueColumns),
        Forecast = new ForecastSpec
        {
            ApiHourFormat = ErcotHourFormat.Integer, ArchiveHourFormat = ErcotHourFormat.PaddedInteger,
            FallBackRepeat = true, RollingWindow = true, NominalMinute = 55,
            ArchiveDateHeader = "DELIVERY_DATE", ArchiveHourHeader = "HOUR_ENDING",
            Values = RegionalValues(ErcotTables.WindValueColumns, upperRegion: true)
        }
    };

    public static ErcotReport Solar { get; } = new()
    {
        Name = "solar", Kind = ErcotReportKind.Forecast, Transport = ErcotTransport.Api, Emil = "NP4-745-CD",
        ApiPath = "np4-745-cd/spp_hrly_actual_fcast_geo", FilterField = "postedDatetime", FilterDataType = "DATETIME",
        HourFormat = ErcotHourFormat.Integer, SpringAbsentHour = 2, Table = ErcotTables.SolarPowerForecast,
        DefaultFillFrom = ApiStart, DefaultFillMax = 40,
        Fields = RegionalFields(ErcotTables.SolarValueColumns),
        Forecast = new ForecastSpec
        {
            ApiHourFormat = ErcotHourFormat.Integer, ArchiveHourFormat = ErcotHourFormat.PaddedInteger,
            FallBackRepeat = true, RollingWindow = true, NominalMinute = 55,
            ArchiveDateHeader = "DELIVERY_DATE", ArchiveHourHeader = "HOUR_ENDING",
            Values = RegionalValues(ErcotTables.SolarValueColumns, upperRegion: false)
        }
    };

    public static ErcotReport DamSpp { get; } = new()
    {
        Name = "dam-spp", Kind = ErcotReportKind.DamSpp, Transport = ErcotTransport.Api, Emil = "NP4-190-CD",
        ApiPath = "np4-190-cd/dam_stlmnt_pnt_prices", FilterField = "deliveryDate", FilterDataType = "DATE",
        HourFormat = ErcotHourFormat.TwoDigit, SpringAbsentHour = 3, Table = ErcotTables.DamSettlementPointPrice,
        DefaultFillFrom = new DateTime(2023, 12, 13), DefaultFillMax = 40,
        Fields = new[]
        {
            F("deliveryDate", "DATE"), F("hourEnding", "STRING"), F("settlementPoint", "STRING"),
            F("settlementPointPrice", "DOUBLE"), F("DSTFlag", "BOOLEAN")
        }
    };

    public static ErcotReport DamLmp { get; } = new()
    {
        Name = "dam-lmp", Kind = ErcotReportKind.DamLmp, Transport = ErcotTransport.Api, Emil = "NP4-183-CD",
        ApiPath = "np4-183-cd/dam_hourly_lmp", FilterField = "deliveryDate", FilterDataType = "DATE",
        HourFormat = ErcotHourFormat.TwoDigit, SpringAbsentHour = 3, Table = ErcotTables.DamHourlyLmp,
        // ER2: Mako's own first day, not the API start (~262M rows otherwise).
        DefaultFillFrom = new DateTime(2025, 6, 18), DefaultFillMax = 4,
        Fields = new[]
        {
            F("deliveryDate", "DATE"), F("hourEnding", "STRING"), F("busName", "STRING"), F("LMP", "DOUBLE"), F("DSTFlag", "BOOLEAN")
        }
    };

    public static ErcotReport Sced { get; } = new()
    {
        Name = "sced", Kind = ErcotReportKind.Sced, Transport = ErcotTransport.Api, Emil = "NP6-788-CD",
        ApiPath = "np6-788-cd/lmp_node_zone_hub", FilterField = "SCEDTimestamp", FilterDataType = "DATETIME",
        Table = ErcotTables.ScedLmp,
        // ER2 as revised in §13a item 20: Mako's first full day.
        DefaultFillFrom = new DateTime(2025, 8, 1), DefaultFillMax = 4,
        Fields = new[] { F("SCEDTimestamp", "DATETIME"), F("repeatHourFlag", "BOOLEAN"), F("settlementPoint", "STRING"), F("LMP", "DOUBLE") }
    };

    public static ErcotReport RtmHubZone { get; } = new()
    {
        Name = "rtm-hubzone", Kind = ErcotReportKind.RtmHubZone, Transport = ErcotTransport.Mis, Emil = "NP6-785-ER",
        ReportTypeId = 13061, MisPrefix = "RTMLZHBSPP", SpringAbsentHour = 3, HourFormat = ErcotHourFormat.Integer,
        Table = ErcotTables.RtmHubZonePrice
    };

    public static ErcotReport DamHubZone { get; } = new()
    {
        Name = "dam-hubzone", Kind = ErcotReportKind.DamHubZone, Transport = ErcotTransport.Mis, Emil = "NP4-180-ER",
        ReportTypeId = 13060, MisPrefix = "DAMLZHBSPP", SpringAbsentHour = 3, HourFormat = ErcotHourFormat.TwoDigit,
        Table = ErcotTables.DamHubZonePrice
    };

    public static ErcotReport FuelMix { get; } = new()
    {
        Name = "fuelmix", Kind = ErcotReportKind.FuelMix, Transport = ErcotTransport.Dashboard, Table = ErcotTables.FuelMix
    };

    public static ErcotReport Corrections { get; } = new()
    {
        Name = "corrections", Kind = ErcotReportKind.Corrections, Transport = ErcotTransport.Api,
        // Per endpoint: ErcotCorrectionEndpoint.FirstMonth (a FillFrom entry acts as a floor over it).
        DefaultFillFrom = new DateTime(2011, 4, 1), DefaultFillMax = 24
    };

    /// <summary>Every report, in enumeration order.</summary>
    public static IReadOnlyList<ErcotReport> All { get; } = new[]
    {
        DamSpp, DamLmp, Sced, LfWeatherZone, LfStudyArea, Wpp, Solar, FuelMix, Asl, RtmHubZone, DamHubZone, Corrections
    };

    public static IReadOnlyList<ErcotReport> Forecasts { get; } = new[] { LfWeatherZone, LfStudyArea, Wpp, Solar };

    public static ErcotReport? Find(string? name) =>
        All.FirstOrDefault(r => string.Equals(r.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Fails startup if a descriptor is internally inconsistent (a column a builder cannot fill).</summary>
    public static void Validate()
    {
        foreach (var table in ErcotTables.All) table.Validate();

        foreach (var r in Forecasts)
        {
            var spec = r.Forecast ?? throw new InvalidOperationException($"{r.Name}: no forecast spec.");
            var columns = ErcotTables.ColumnsOf(r.Table!).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var v in spec.Values)
            {
                if (!columns.Contains(v.Column))
                    throw new InvalidOperationException($"{r.Name}: value column {v.Column} is not in {r.Table!.TableValuedParameterType}.");
                if (r.Fields.All(f => f.Name != v.ApiName))
                    throw new InvalidOperationException($"{r.Name}: value {v.ApiName} is not an expected API field.");
            }

            if (spec.ArchiveHeaders.Distinct(StringComparer.Ordinal).Count() != spec.ArchiveHeaders.Count)
                throw new InvalidOperationException($"{r.Name}: duplicate archive header.");
        }
    }

    private static IReadOnlyList<ErcotField> RegionalFields(IReadOnlyList<string> columns)
    {
        var list = new List<ErcotField> { F("postedDatetime", "DATETIME"), F("deliveryDate", "DATE"), F("hourEnding", "INTEGER") };
        list.AddRange(columns.Select(c => F(ApiName(c), "DOUBLE")));
        list.Add(F("DSTFlag", "BOOLEAN"));
        return list;
    }

    /// <summary><c>GenSystemWide</c> → <c>genSystemWide</c>; the acronym-led names keep their case.</summary>
    private static string ApiName(string column) =>
        column.StartsWith("Gen", StringComparison.Ordinal) ? "gen" + column[3..] : column;

    /// <summary>
    /// The archive CSV headers (§13a item 4): NP4-742 is upper snake case (<c>GEN_PANHANDLE</c>), while
    /// NP4-745's region suffixes keep their mixed case (<c>GEN_CenterWest</c>); the system-wide columns are
    /// <c>SYSTEM_WIDE_GEN</c>/<c>COP_HSL_SYSTEM_WIDE</c>/... and <c>SYSTEM_WIDE_HSL</c> in both.
    /// </summary>
    private static IReadOnlyList<ForecastValue> RegionalValues(IReadOnlyList<string> columns, bool upperRegion)
    {
        var list = new List<ForecastValue>();
        foreach (var c in columns)
        {
            string header;
            if (c == "HSLSystemWide") header = "SYSTEM_WIDE_HSL";
            else if (c == "GenSystemWide") header = "SYSTEM_WIDE_GEN";
            else
            {
                var (measure, region) = Split(c);
                var regionText = region == "SystemWide" ? "SYSTEM_WIDE" : upperRegion ? region.ToUpperInvariant() : region;
                var measureText = measure switch
                {
                    "Gen" => "GEN",
                    "COPHSL" => "COP_HSL",
                    _ => measure
                };
                header = $"{measureText}_{regionText}";
            }

            // The actuals (gen*) and the actual HSL are NULL for the 168 future hours (API §4.4); nothing else is.
            list.Add(new ForecastValue(ApiName(c), header, c, Nullable: c.StartsWith("Gen", StringComparison.Ordinal) || c == "HSLSystemWide"));
        }

        return list;
    }

    private static (string Measure, string Region) Split(string column)
    {
        foreach (var m in new[] { "COPHSL", "PVGRPP", "STWPF", "WGRPP", "STPPF", "Gen" })
            if (column.StartsWith(m, StringComparison.Ordinal))
                return (m, column[m.Length..]);
        throw new InvalidOperationException($"Unknown value column {column}.");
    }
}
