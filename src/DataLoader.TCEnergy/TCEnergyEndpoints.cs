using DataLoader.Core.Sinks;

namespace DataLoader.TCEnergy;

/// <summary>The four feeds (design §5).</summary>
internal enum TCEnergyEndpointKind
{
    /// <summary>Legacy #16 (and #23 by derivation): <c>gdsr?date=D</c>, one gas day per request.</summary>
    Gdsr,

    /// <summary>Legacy #24: the DOP dashboard JSON, current state only.</summary>
    Dop,

    /// <summary>The vendor's DOP history file <c>ngtldash.csv</c> (TC4, TC5).</summary>
    DopHistory,

    /// <summary>Legacy #25: the capability / historical flow chart CSV, a rolling window.</summary>
    Chart
}

/// <summary>Which host (and so which named HttpClient) serves a feed.</summary>
internal enum TCEnergyHost
{
    /// <summary>API Gateway behind CloudFront (<c>AwsBaseUrl</c>).</summary>
    Aws,

    /// <summary>IIS behind an F5 edge (<c>WebBaseUrl</c>).</summary>
    Web
}

/// <summary>One feed: its name (config and keys), host, path and default body cap.</summary>
internal sealed record TCEnergyEndpoint(
    string Name, TCEnergyEndpointKind Kind, TCEnergyHost Host, string Path, long DefaultMaxResponseBytes);

/// <summary>A GDSR vendor field (design §8.1; the <c>arm.GdsrField</c> seed in <c>sql/TCEnergy/001</c>).</summary>
/// <param name="Field">The vendor's key (the TVP's <c>Field</c>).</param>
/// <param name="InEightProrated">True for the 15 keys the <c>eight</c>/<c>prorated</c> blocks carry.</param>
/// <param name="IsPseudo">True for <c>linepackChange</c>: read from <c>data.linepackChange</c>, not from <c>volume</c>.</param>
internal sealed record GdsrField(string Field, bool InEightProrated, bool IsPseudo = false);

/// <summary>A DOP area (<c>arm.DopArea</c>): the JSON key prefix and the history file's column label.</summary>
internal sealed record DopArea(string Area, string HistoryLabel);

/// <summary>The kind of a chart CSV column, which decides its parse and its TVP type.</summary>
internal enum ChartColumnKind
{
    GasDay,

    /// <summary><c>DECIMAL(19,3)</c>: flows/capabilities (10³m³/d) and FT-D (TJ/d).</summary>
    Decimal19,

    /// <summary><c>DECIMAL(9,3)</c>: assumed heat value (GJ/10³m³).</summary>
    Decimal9,

    /// <summary><c>NVARCHAR(500)</c>, stored as published.</summary>
    Description
}

/// <summary>One chart CSV column: its verbatim header, its TVP column and its kind (API §6.1).</summary>
internal sealed record ChartColumn(string Header, string TvpColumn, ChartColumnKind Kind);

/// <summary>
/// Every vendor contract of the loader in one place: endpoints, the GDSR field catalog, the DOP
/// areas and metrics, the chart CSV layout, and the three staged-scope tables whose TVP column lists
/// ARE the SQL contract (<c>sql/TCEnergy/002</c>: NAME + ORDER + TYPE; a TVP binds by position).
/// </summary>
internal static class TCEnergyEndpoints
{
    /// <summary>The first gas day the GDSR JSON serves (API §3.6).</summary>
    public static readonly DateTime GdsrVendorHistoryStart = new(2021, 9, 10);

    public static readonly TCEnergyEndpoint Gdsr = new("gdsr", TCEnergyEndpointKind.Gdsr, TCEnergyHost.Aws, "gdsr", 256 * 1024);

    public static readonly TCEnergyEndpoint Dop = new(
        "dop", TCEnergyEndpointKind.Dop, TCEnergyHost.Web, "alberta/dashboard/ngtl-dop-dashboard.json", 64 * 1024);

    public static readonly TCEnergyEndpoint DopHistory = new(
        "dop-history", TCEnergyEndpointKind.DopHistory, TCEnergyHost.Web, "alberta/dashboard/ngtldash.csv", 20 * 1024 * 1024);

    public static readonly TCEnergyEndpoint Chart = new(
        "chart", TCEnergyEndpointKind.Chart, TCEnergyHost.Aws, "chart/csv", 5 * 1024 * 1024);

    /// <summary>All four, in RUN order (design §5.7): DOP → GDSR → chart → DOP history.</summary>
    public static IReadOnlyList<TCEnergyEndpoint> All { get; } = new[] { Dop, Gdsr, Chart, DopHistory };

    public static TCEnergyEndpoint? Find(string? name) =>
        All.FirstOrDefault(e => string.Equals(e.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    // ---- GDSR (§7.3) -----------------------------------------------------------------------------

    /// <summary>The pseudo-field stored as a 24th row: <c>data.linepackChange</c> in the Volume column.</summary>
    public const string LinepackChangeField = "linepackChange";

    /// <summary>
    /// The 23 <c>volume</c> keys in the vendor's order (= <c>arm.GdsrField.SortOrder</c>), then the
    /// pseudo-field. All 24 are <c>IsRequired</c> in the seed; the 8 with <c>InEightProrated = false</c>
    /// are ABSENT from <c>eight</c>/<c>prorated</c> and stay NULL, never 0 (L16-2).
    /// </summary>
    public static IReadOnlyList<GdsrField> GdsrFields { get; } = new GdsrField[]
    {
        new("fieldReceipts", false),
        new("groundBirchEast", true),
        new("gordondaleBorder", true),
        new("totalReceipts", true),
        new("storageReceipts", true),
        new("storageDeliveries", true),
        new("netStorage", true),
        new("endDayLinepack", false),
        new("linepackRateOfChange", false),
        new("linepackTarget", false),
        new("empressBorder", true),
        new("mcneilBorder", true),
        new("albertaBorder", true),
        new("willowValley", true),
        new("otherBorders", true),
        new("totalExportDeliveries", true),
        new("intraprovincial", true),
        new("totalStorageIntraprovincial", true),
        new("totalDeliveries", true),
        new("totalSDAccount", false),
        new("totalOBAAccount", false),
        new("toleranceMin", false),
        new("toleranceMax", false),
        new(LinepackChangeField, false, IsPseudo: true)
    };

    /// <summary>The scalar keys of <c>data</c> plus its blocks; any other key is warned about once per run.</summary>
    public static IReadOnlyList<string> GdsrDataKeys { get; } = new[]
    {
        "gasDay", "asofDay", "toleranceLastChanged", "linepackChange", "volume", "eight", "prorated", "difference"
    };

    /// <summary>The TVP's DECIMAL(19,6): scale 6, at most 13 integer digits.</summary>
    public const int GdsrScale = 6;

    public const int GdsrPrecision = 19;

    /// <summary><c>arm.GdsrValue.Field VARCHAR(40)</c>.</summary>
    public const int GdsrFieldMaxLength = 40;

    /// <summary><c>@AsOfText</c> / <c>@ToleranceLastChangedText VARCHAR(32)</c>.</summary>
    public const int GdsrStampTextMaxLength = 32;

    // ---- DOP (§7.3, §8.2) --------------------------------------------------------------------------

    /// <summary>The six areas in the vendor's order. <c>neda</c> is displayed as OSDA (L24-4).</summary>
    public static IReadOnlyList<DopArea> DopAreas { get; } = new DopArea[]
    {
        new("egat", "EGAT"),
        new("foothillsSk", "Foothills SK"),
        new("wgat", "WGAT"),
        new("foothillsBc", "Foorhills BC"), // sic: the vendor's typo, verbatim
        new("neda", "OSDA"),
        new("usjr", "USJR")
    };

    /// <summary>The four metrics in the vendor's order. CGD/NGD carry E6M3 values; CGDFT/CGDIT carry percents.</summary>
    public static IReadOnlyList<string> DopMetrics { get; } = new[] { "CGD", "CGDFT", "CGDIT", "NGD" };

    /// <summary>The history file's column suffix for each metric, in <see cref="DopMetrics"/> order.</summary>
    private static readonly string[] DopHistorySuffixes =
    {
        "Current Gas Day E6M3", "Current Gas Day FT**", "Current Gas Day IT**", "Next Gas Day E6M3"
    };

    /// <summary>True for the percent metrics (FT/IT), whose value is the whole canonical text when numeric.</summary>
    public static bool IsPercentMetric(string metric) => metric is "CGDFT" or "CGDIT";

    /// <summary>
    /// The 24 (area, metric) pairs in DESCRIPTOR order: the JSON key order, the history file's column
    /// order, and the order the content hash joins the canonical texts in.
    /// </summary>
    public static IReadOnlyList<(DopArea Area, string Metric)> DopCells { get; } =
        DopAreas.SelectMany(a => DopMetrics.Select(m => (a, m))).ToArray();

    /// <summary>The JSON key of a cell: area + metric (<c>egatCGD</c>, <c>foothillsSkCGDFT</c>, <c>nedaNGD</c>).</summary>
    public static string DopJsonKey(DopArea area, string metric) => area.Area + metric;

    /// <summary>The DOP JSON's date key.</summary>
    public const string DopScheduledDateKey = "scheduledDate";

    /// <summary>Optional keys read by the vendor's page JS; stored when present (absent today).</summary>
    public const string DopDashGasDayKey = "dashGasDay";

    public const string DopDashMessageKey = "dashMessage";

    /// <summary>The history file's 25 header names, verbatim (including <c>Foorhills BC</c>).</summary>
    public static IReadOnlyList<string> DopHistoryHeader { get; } =
        new[] { "Date" }
            .Concat(DopAreas.SelectMany(a => DopHistorySuffixes.Select(s => $"{a.HistoryLabel} {s}")))
            .ToArray();

    /// <summary>A DOP JSON <c>scheduledDate</c> must lie in [today − 7, today + 1] (design §4.2).</summary>
    public const int DopScheduledDateMaxAgeDays = 7;

    public const int DopScheduledDateMaxLeadDays = 1;

    /// <summary>The history file's newest date must be ≥ today − 7, or the file is stale (design §4.3).</summary>
    public const int DopHistoryMaxStaleDays = 7;

    /// <summary><c>arm.DopValue.Value DECIMAL(12,3)</c>.</summary>
    public const int DopScale = 3;

    public const int DopPrecision = 12;

    /// <summary><c>RawText</c> / <c>CanonicalText NVARCHAR(200)</c>.</summary>
    public const int DopTextMaxLength = 200;

    /// <summary><c>@ETag VARCHAR(100)</c>, <c>@DashGasDay NVARCHAR(50)</c>, <c>@DashMessage NVARCHAR(1000)</c>.</summary>
    public const int DopETagMaxLength = 100;

    public const int DopDashGasDayMaxLength = 50;
    public const int DopDashMessageMaxLength = 1000;

    // ---- Chart (§7.3, API §6.1) --------------------------------------------------------------------

    /// <summary>The 27 columns in CSV order = the TVP's order (Gas Day, then the 26 vendor columns).</summary>
    public static IReadOnlyList<ChartColumn> ChartColumns { get; } = new ChartColumn[]
    {
        new("Gas Day", "GasDay", ChartColumnKind.GasDay),
        new("USJR Actual Flow (10^3m^3/d)", "UsjrActualFlow", ChartColumnKind.Decimal19),
        new("USJR Base Capability (10^3m^3/d)", "UsjrBaseCapability", ChartColumnKind.Decimal19),
        new("USJR Outage Capability (10^3m^3/d)", "UsjrOutageCapability", ChartColumnKind.Decimal19),
        new("USJR Impact (10^3m^3/d)", "UsjrImpact", ChartColumnKind.Decimal19),
        new("USJR Outage Description", "UsjrOutageDescription", ChartColumnKind.Description),
        new("USJR Assumed Heat Value (GJ/10^3m^3)", "UsjrAssumedHeatValue", ChartColumnKind.Decimal9),
        new("AB/BC FT-D (TJ/d)", "AbBcFtD", ChartColumnKind.Decimal19),
        new("AB/BC Actual Flow (10^3m^3/d)", "AbBcActualFlow", ChartColumnKind.Decimal19),
        new("AB/BC Base Capability (10^3m^3/d)", "AbBcBaseCapability", ChartColumnKind.Decimal19),
        new("AB/BC Outage Capability (10^3m^3/d)", "AbBcOutageCapability", ChartColumnKind.Decimal19),
        new("AB/BC Impact (10^3m^3/d)", "AbBcImpact", ChartColumnKind.Decimal19),
        new("AB/BC Outage Description", "AbBcOutageDescription", ChartColumnKind.Description),
        new("AB/BC Assumed Heat Value (GJ/10^3m^3)", "AbBcAssumedHeatValue", ChartColumnKind.Decimal9),
        new("EGAT FT-D (TJ/d)", "EgatFtD", ChartColumnKind.Decimal19),
        new("EGAT Actual Flow (10^3m^3/d)", "EgatActualFlow", ChartColumnKind.Decimal19),
        new("EGAT Base Capability (10^3m^3/d)", "EgatBaseCapability", ChartColumnKind.Decimal19),
        new("EGAT Outage Capability (10^3m^3/d)", "EgatOutageCapability", ChartColumnKind.Decimal19),
        new("EGAT Impact (10^3m^3/d)", "EgatImpact", ChartColumnKind.Decimal19),
        new("EGAT Outage Description", "EgatOutageDescription", ChartColumnKind.Description),
        new("EGAT Assumed Heat Value (GJ/10^3m^3)", "EgatAssumedHeatValue", ChartColumnKind.Decimal9),
        new("OSDA Actual Flow (10^3m^3/d)", "OsdaActualFlow", ChartColumnKind.Decimal19),
        new("OSDA Base Capability (10^3m^3/d)", "OsdaBaseCapability", ChartColumnKind.Decimal19),
        new("OSDA Outage Capability (10^3m^3/d)", "OsdaOutageCapability", ChartColumnKind.Decimal19),
        new("OSDA Impact (10^3m^3/d)", "OsdaImpact", ChartColumnKind.Decimal19),
        new("OSDA Outage Description", "OsdaOutageDescription", ChartColumnKind.Description),
        new("OSDA Assumed Heat Value (GJ/10^3m^3)", "OsdaAssumedHeatValue", ChartColumnKind.Decimal9)
    };

    /// <summary>Chart decimals are scale 3; <c>DECIMAL(19,3)</c> and <c>DECIMAL(9,3)</c>.</summary>
    public const int ChartScale = 3;

    /// <summary>Descriptions are <c>NVARCHAR(500)</c>.</summary>
    public const int ChartDescriptionMaxLength = 500;

    public static int PrecisionOf(ChartColumnKind kind) => kind == ChartColumnKind.Decimal9 ? 9 : 19;

    // ---- staged-scope tables (P1; the TVP contract of sql/TCEnergy/002) ------------------------------

    public static StagedScopeTable GdsrTable { get; } = new()
    {
        Name = "arm.GdsrValue",
        StageProcedure = "arm.usp_Stage_GdsrValue",
        ApplyProcedure = "arm.usp_Apply_GdsrValue",
        DiscardProcedure = "arm.usp_Discard_GdsrValueStage",
        TableValuedParameterType = "arm.GdsrValue_Type",
        Columns = new StagedScopeColumn[]
        {
            new("GasDay", typeof(DateTime)),
            new("Field", typeof(string)),
            new("Volume", typeof(decimal)),
            new("Prorated", typeof(decimal)),
            new("Eight", typeof(decimal)),
            new("VolumeDifference", typeof(decimal)),
            new("ProratedDifference", typeof(decimal)),
            new("EightDifference", typeof(decimal))
        }
    };

    public static StagedScopeTable DopTable { get; } = new()
    {
        Name = "arm.DopValue",
        StageProcedure = "arm.usp_Stage_DopValue",
        ApplyProcedure = "arm.usp_Apply_DopValue",
        DiscardProcedure = "arm.usp_Discard_DopValueStage",
        TableValuedParameterType = "arm.DopValue_Type",
        Columns = new StagedScopeColumn[]
        {
            new("ScheduledDate", typeof(DateTime)),
            new("ContentHash", typeof(byte[])),
            new("HistoryOrdinal", typeof(short)),
            new("Area", typeof(string)),
            new("Metric", typeof(string)),
            new("RawText", typeof(string)),
            new("CanonicalText", typeof(string)),
            new("Value", typeof(decimal)),
            new("IsUnrestricted", typeof(bool))
        }
    };

    public static StagedScopeTable ChartTable { get; } = new()
    {
        Name = "arm.ChartDay",
        StageProcedure = "arm.usp_Stage_ChartDay",
        ApplyProcedure = "arm.usp_Apply_ChartDay",
        DiscardProcedure = "arm.usp_Discard_ChartDayStage",
        TableValuedParameterType = "arm.ChartDay_Type",
        Columns = ChartColumns
            .Select(c => new StagedScopeColumn(c.TvpColumn, c.Kind switch
            {
                ChartColumnKind.GasDay => typeof(DateTime),
                ChartColumnKind.Description => typeof(string),
                _ => typeof(decimal)
            }))
            .ToArray()
    };

    /// <summary>The staged-scope table an endpoint writes (the DOP JSON and its history file share one).</summary>
    public static StagedScopeTable TableFor(TCEnergyEndpoint endpoint) => endpoint.Kind switch
    {
        TCEnergyEndpointKind.Gdsr => GdsrTable,
        TCEnergyEndpointKind.Dop or TCEnergyEndpointKind.DopHistory => DopTable,
        TCEnergyEndpointKind.Chart => ChartTable,
        _ => throw new ArgumentOutOfRangeException(nameof(endpoint))
    };

    /// <summary>Fails at startup if a descriptor is internally inconsistent.</summary>
    public static void Validate()
    {
        GdsrTable.Validate();
        DopTable.Validate();
        ChartTable.Validate();

        if (GdsrFields.Count != 24 || GdsrFields.Count(f => f.IsPseudo) != 1 || GdsrFields.Count(f => f.InEightProrated) != 15)
            throw new InvalidOperationException("TCEnergy: the GDSR catalog must be 23 volume keys (15 in eight/prorated) + linepackChange.");
        if (GdsrFields.Select(f => f.Field).Distinct(StringComparer.Ordinal).Count() != GdsrFields.Count)
            throw new InvalidOperationException("TCEnergy: duplicate GDSR field.");
        if (DopCells.Count != 24 || DopHistoryHeader.Count != 25)
            throw new InvalidOperationException("TCEnergy: the DOP layout must be 6 areas x 4 metrics (25 history columns).");
        if (ChartColumns.Count != 27 || ChartColumns[0].Kind != ChartColumnKind.GasDay)
            throw new InvalidOperationException("TCEnergy: the chart layout must be Gas Day + 26 vendor columns.");
        if (All.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != All.Count)
            throw new InvalidOperationException("TCEnergy: duplicate endpoint name.");
    }
}
