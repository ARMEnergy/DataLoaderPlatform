namespace DataLoader.Misc.Vaisala;

/// <summary>How a loader authenticates (design §1, API doc §1).</summary>
public enum VaisalaAuthKind
{
    /// <summary>3TIER: HTTP Basic <c>ApiUser:ApiKey</c>.</summary>
    Basic,

    /// <summary>Xweather: header <c>X-API-TOKEN: ApiToken</c>.</summary>
    ApiToken,
}

/// <summary>Which listing field addresses a project in the URL (API doc §2).</summary>
public enum VaisalaProjectAddressing
{
    /// <summary>3TIER: the listing <c>name</c>, CASE-SENSITIVE (<c>aktina solar</c> answers 404).</summary>
    ByName,

    /// <summary>Xweather: the listing <c>id</c> (UUID); a name answers 400 <c>must match format "uuid"</c>.</summary>
    ById,
}

/// <summary>How a variable's values are typed in SQL (design §2).</summary>
public enum VaisalaValueKind
{
    /// <summary><c>FLOAT NULL</c> (a .NET <see cref="double"/>).</summary>
    Float,

    /// <summary><c>TINYINT NULL</c>: an integer category 0…255 (<c>precipitation_type</c>).</summary>
    Category,
}

/// <summary>
/// One vendor variable: API name, target column, the unit string asserted on every run (API doc §7).
/// <paramref name="IsQuantile"/> marks a probabilistic series (3TIER <c>power_P5</c>…<c>power_P95</c>). It is the
/// only kind of series allowed to differ between two vendor copies of one run (design §5.2 rule 5).
/// </summary>
public sealed record VaisalaVariable(
    string ApiName, string Column, string Unit, VaisalaValueKind Kind = VaisalaValueKind.Float, bool IsQuantile = false);

/// <summary>
/// Everything that differs between the two loaders (design §1). The reader, client, row, work units
/// and sink base are shared; each loader is one descriptor plus its settings class.
/// <see cref="Variables"/> is in TVP column order (design §2.1 / §2.2), and requests list the offered
/// subset in this same order (design §4).
/// </summary>
public sealed class VaisalaApiDescriptor
{
    /// <summary>The one variable every project's source must offer (design §5.1).</summary>
    public const string MandatoryVariable = "power";

    public required string LoaderId { get; init; }
    public required string DefaultBaseUrl { get; init; }

    /// <summary>The forecast source, fixed in code (not config): renaming it is a vendor change that must fail loudly.</summary>
    public required string Source { get; init; }

    public required VaisalaAuthKind Auth { get; init; }
    public required VaisalaProjectAddressing Addressing { get; init; }
    public required IReadOnlyList<VaisalaVariable> Variables { get; init; }
    public required string Table { get; init; }
    public required string TvpType { get; init; }
    public required string StoredProcedure { get; init; }

    /// <summary>The variable named <paramref name="apiName"/> (ordinal: the vendor's names are case-sensitive), or null.</summary>
    public VaisalaVariable? Variable(string apiName) => Variables.FirstOrDefault(v => string.Equals(v.ApiName, apiName, StringComparison.Ordinal));

    /// <summary>Index of <paramref name="apiName"/> in <see cref="Variables"/>, or −1.</summary>
    public int IndexOf(string apiName)
    {
        for (var i = 0; i < Variables.Count; i++)
            if (string.Equals(Variables[i].ApiName, apiName, StringComparison.Ordinal)) return i;
        return -1;
    }
}

/// <summary>The two loaders (design §1). Units are the vendor's own strings, compared ordinally (design §5.2).</summary>
public static class VaisalaApis
{
    public const string ThreeTierId = "Vaisala3Tier";
    public const string XweatherId = "VaisalaXweather";

    private const string Mw = "MW";

    /// <summary><c>vaisala.Forecast_3TIER_Blend</c>: 14 variables (API doc §7).</summary>
    public static VaisalaApiDescriptor ThreeTier { get; } = new()
    {
        LoaderId = ThreeTierId,
        DefaultBaseUrl = "https://energy.vaisala.com/api/v2",
        Source = "3TIER Blend",
        Auth = VaisalaAuthKind.Basic,
        Addressing = VaisalaProjectAddressing.ByName,
        Table = "vaisala.Forecast_3TIER_Blend",
        TvpType = "vaisala.Forecast3TierBlendType",
        StoredProcedure = "vaisala.usp_MergeForecast3TierBlend",
        Variables = new VaisalaVariable[]
        {
            new("power", "PowerMW", Mw),
            new("power_P5", "PowerP5MW", Mw, IsQuantile: true),
            new("power_P10", "PowerP10MW", Mw, IsQuantile: true),
            new("power_P50", "PowerP50MW", Mw, IsQuantile: true),
            new("power_P90", "PowerP90MW", Mw, IsQuantile: true),
            new("power_P95", "PowerP95MW", Mw, IsQuantile: true),
            new("power_capacity", "PowerCapacityMW", Mw),
            new("relative_power", "RelativePower", "fraction"),
            new("global_tilted_irradiance", "GlobalTiltedIrradianceWm2", "W m-2"),
            new("air_temperature", "AirTemperatureC", "C"),
            new("air_pressure", "AirPressurePa", "Pa"),
            new("wind_speed", "WindSpeedMps", "m s-1"),
            new("wind_direction", "WindDirectionDeg", "deg"),
            new("precipitation", "PrecipitationM", "m"),
        },
    };

    /// <summary><c>vaisala.Forecast_xweather</c>: 9 variables (API doc §7).</summary>
    public static VaisalaApiDescriptor Xweather { get; } = new()
    {
        LoaderId = XweatherId,
        DefaultBaseUrl = "https://api.weatherdesk.xweather.com/services/renewables/v2",
        Source = "XWEATHER",
        Auth = VaisalaAuthKind.ApiToken,
        Addressing = VaisalaProjectAddressing.ById,
        Table = "vaisala.Forecast_xweather",
        TvpType = "vaisala.ForecastXweatherType",
        StoredProcedure = "vaisala.usp_MergeForecastXweather",
        Variables = new VaisalaVariable[]
        {
            new("power", "PowerMW", Mw),
            new("power_capacity", "PowerCapacityMW", Mw),
            new("relative_power", "RelativePower", "fraction"),
            new("air_temperature", "AirTemperatureC", "C"),
            new("air_pressure", "AirPressurePa", "Pa"),
            new("wind_speed", "WindSpeedMps", "m s-1"),
            new("wind_direction", "WindDirectionDeg", "deg"),
            new("precipitation", "PrecipitationM", "m"),
            new("precipitation_type", "PrecipitationType", "categorical", VaisalaValueKind.Category),
        },
    };
}
