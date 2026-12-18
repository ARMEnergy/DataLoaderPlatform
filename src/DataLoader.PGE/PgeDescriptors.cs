using DataLoader.Core.Sinks;

namespace DataLoader.PGE;

/// <summary>The actual-side placeholder rule of a row (<c>arm.PgeRow.ActualPlaceholderRule</c>, design §5.4).</summary>
internal enum PgeActualPlaceholderRule
{
    None,

    /// <summary>Storage row 14: <c>Working = 0</c> means Working AND Total are unpublished.</summary>
    StorageWorking,

    /// <summary>Storage row 16: flagged together with Working.</summary>
    StorageTotal
}

/// <summary>One archive endpoint: its config/key name (= <c>arm.PgeRow.Endpoint</c>), path and descriptor floors.</summary>
/// <param name="MinSettledAfterDays">Floor (design §5.3): storage 10 (revisions after D+2 observed), S&amp;D 2 (final by D+2).</param>
/// <param name="HasSectionHeaders">Storage carries section header lines (no tab); S&amp;D sections are positional.</param>
internal sealed record PgeEndpoint(string Name, string Path, int MinDaysBack, int MinSettledAfterDays, bool HasSectionHeaders);

/// <summary>A row of <c>arm.PgeRow</c> (seeded by <c>sql/PGE/001</c>): position, section, the vendor's label and the rules.</summary>
internal sealed record PgeRowSeed(
    string Endpoint,
    byte Ordinal,
    string Section,
    string Label,
    bool AllowsDecimal,
    bool AllowsNA,
    PgeActualPlaceholderRule ActualRule,
    bool ForecastZeroIsPlaceholder);

/// <summary>
/// Every vendor contract of the loader in one place: the two archive endpoints, the 47-row seed (16 + 31) with
/// its sections, grammar, <c>N/A</c> and placeholder rules, and the two staged-scope tables whose TVP column
/// lists ARE the SQL contract (<c>sql/PGE/002</c>: NAME + ORDER + TYPE; a TVP binds by position).
/// </summary>
internal static class PgeDescriptors
{
    public const string StorageName = "storage";
    public const string SupplyDemandName = "supplydemand";

    public static readonly PgeEndpoint Storage = new(StorageName, "bin/pipeline/storageactivityarchive", 10, 10, true);
    public static readonly PgeEndpoint SupplyDemand = new(SupplyDemandName, "bin/pipeline/supplydemandarchive", 2, 2, false);

    /// <summary>Both endpoints, in run order.</summary>
    public static IReadOnlyList<PgeEndpoint> All { get; } = new[] { Storage, SupplyDemand };

    public static PgeEndpoint? Find(string? name) =>
        All.FirstOrDefault(e => string.Equals(e.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Storage's section header lines, in order, and the first data ordinal under each.</summary>
    public static IReadOnlyList<(string Section, byte FirstOrdinal)> StorageSections { get; } = new (string, byte)[]
    {
        ("Injection", 1), ("Withdrawal", 7), ("Balancing Gas", 13), ("Inventory", 14)
    };

    /// <summary>Storage row 15: <c>PG&amp;E Base Gas in Storage</c> (never a placeholder by itself).</summary>
    public const byte StorageBaseOrdinal = 15;

    private const PgeActualPlaceholderRule None = PgeActualPlaceholderRule.None;

    /// <summary>The 47 rows by position, exactly as <c>sql/PGE/001</c> seeds them.</summary>
    public static IReadOnlyList<PgeRowSeed> Rows { get; } = new PgeRowSeed[]
    {
        new(StorageName, 1, "Injection", "PG&E Core and Market Center", false, false, None, false),
        new(StorageName, 2, "Injection", "Wild Goose", false, false, None, false),
        new(StorageName, 3, "Injection", "Lodi", false, false, None, false),
        new(StorageName, 4, "Injection", "Gill Ranch", false, false, None, false),
        new(StorageName, 5, "Injection", "Central Valley", false, false, None, false),
        new(StorageName, 6, "Injection", "Pipeline Balancing Injection", false, false, None, false),
        new(StorageName, 7, "Withdrawal", "PG&E Core and Market Center", false, false, None, false),
        new(StorageName, 8, "Withdrawal", "Wild Goose", false, false, None, false),
        new(StorageName, 9, "Withdrawal", "Lodi", false, false, None, false),
        new(StorageName, 10, "Withdrawal", "Gill Ranch", false, false, None, false),
        new(StorageName, 11, "Withdrawal", "Central Valley", false, false, None, false),
        new(StorageName, 12, "Withdrawal", "Pipeline Balancing Injection", false, false, None, false), // sic: the vendor's label
        new(StorageName, 13, "Balancing Gas", "Imbalance Gas in Storage", false, false, None, true),
        new(StorageName, 14, "Inventory", "PG&E Working Gas in Storage", false, false, PgeActualPlaceholderRule.StorageWorking, true),
        new(StorageName, 15, "Inventory", "PG&E Base Gas in Storage", false, true, None, false),
        new(StorageName, 16, "Inventory", "PG&E Total Gas in Storage", false, true, PgeActualPlaceholderRule.StorageTotal, true),

        new(SupplyDemandName, 1, "Inventory", "Beginning Inventory", false, false, None, false),
        new(SupplyDemandName, 2, "Inventory", "Ending Inventory", false, false, None, false),
        new(SupplyDemandName, 3, "Inventory", "Inventory Change", false, false, None, false),
        new(SupplyDemandName, 4, "Temperature", "Composite Temperature", true, false, None, false),
        new(SupplyDemandName, 5, "Demand", "On System Demand", false, false, None, false),
        new(SupplyDemandName, 6, "Demand", "SoCal Gas (KRS)", false, false, None, false),
        new(SupplyDemandName, 7, "Demand", "Southwest Gas", false, false, None, false),
        new(SupplyDemandName, 8, "Demand", "Kern River GT - HDL", false, false, None, false),
        new(SupplyDemandName, 9, "Demand", "Transmission Shrinkage", false, false, None, false),
        new(SupplyDemandName, 10, "Demand", "PG&E Storage", false, false, None, false),
        new(SupplyDemandName, 11, "Demand", "Wild Goose Storage", false, false, None, false),
        new(SupplyDemandName, 12, "Demand", "Central Valley Storage", false, false, None, false),
        new(SupplyDemandName, 13, "Demand", "Lodi Storage", false, false, None, false),
        new(SupplyDemandName, 14, "Demand", "Gill Ranch Storage", false, false, None, false),
        new(SupplyDemandName, 15, "Demand", "TOTAL SYSTEM DEMAND", false, false, None, false),
        new(SupplyDemandName, 16, "Supply", "Gas Transmission Northwest", false, false, None, false),
        new(SupplyDemandName, 17, "Supply", "Ruby", false, false, None, false),
        new(SupplyDemandName, 18, "Supply", "California Production", false, false, None, false),
        new(SupplyDemandName, 19, "Supply", "SoCal Gas (KRS)", false, false, None, false),
        new(SupplyDemandName, 20, "Supply", "Kern River GT - HDL", false, false, None, false),
        new(SupplyDemandName, 21, "Supply", "Kern River GT Daggett", false, false, None, false),
        new(SupplyDemandName, 22, "Supply", "Southern Trails", false, false, None, false),
        new(SupplyDemandName, 23, "Supply", "El Paso Natural Gas", false, false, None, false),
        new(SupplyDemandName, 24, "Supply", "Transwestern", false, false, None, false),
        new(SupplyDemandName, 25, "Supply", "PG&E Storage", false, false, None, false),
        new(SupplyDemandName, 26, "Supply", "Wild Goose Storage", false, false, None, false),
        new(SupplyDemandName, 27, "Supply", "Central Valley Storage", false, false, None, false),
        new(SupplyDemandName, 28, "Supply", "Lodi Storage", false, false, None, false),
        new(SupplyDemandName, 29, "Supply", "Gill Ranch Storage", false, false, None, false),
        new(SupplyDemandName, 30, "Supply", "TOTAL SYSTEM SUPPLY", false, false, None, false),
        new(SupplyDemandName, 31, "Total", "TOTAL CUSTOMER IMBALANCE", false, false, None, false)
    };

    /// <summary>The seed rows of one endpoint, by ordinal.</summary>
    public static IReadOnlyList<PgeRowSeed> RowsOf(PgeEndpoint endpoint) =>
        Rows.Where(r => r.Endpoint == endpoint.Name).OrderBy(r => r.Ordinal).ToList();

    /// <summary><c>Value DECIMAL(19,4)</c>: scale ≤ 4.</summary>
    public const int ValueScale = 4;

    /// <summary><c>RawToken VARCHAR(16)</c>.</summary>
    public const int RawTokenMaxLength = 16;

    /// <summary>The <c>N/A</c> token (Base and Total gas for gas days ≤ 2026-08-24).</summary>
    public const string NotAvailableToken = "N/A";

    /// <summary>The forecast read: T..T+3 (four gas days; the apply requires exactly four).</summary>
    public const int ForecastDays = 3;

    /// <summary>The largest actual range in one apply (<c>arm.usp_Apply_ActualValue</c> allows 366; audit parts are 61).</summary>
    public const int MaxActualDays = 366;

    // ---- staged-scope tables (P1; the TVP contract of sql/PGE/002) --------------------------------

    /// <summary><c>arm.ActualValue_Type (Endpoint, GasDay, RowOrdinal, Value, RawToken, IsPlaceholder)</c>.</summary>
    public static StagedScopeTable ActualTable { get; } = new()
    {
        Name = "arm.ActualValue",
        StageProcedure = "arm.usp_Stage_ActualValue",
        ApplyProcedure = "arm.usp_Apply_ActualValue",
        DiscardProcedure = "arm.usp_Discard_ActualValueStage",
        TableValuedParameterType = "arm.ActualValue_Type",
        Columns = new StagedScopeColumn[]
        {
            new("Endpoint", typeof(string)),
            new("GasDay", typeof(DateTime)),
            new("RowOrdinal", typeof(byte)),
            new("Value", typeof(decimal)),
            new("RawToken", typeof(string)),
            new("IsPlaceholder", typeof(bool))
        }
    };

    /// <summary><c>arm.ForecastValue_Type (Endpoint, IssueDate, GasDay, RowOrdinal, Value, RawToken, IsPlaceholder)</c>.</summary>
    public static StagedScopeTable ForecastTable { get; } = new()
    {
        Name = "arm.ForecastValue",
        StageProcedure = "arm.usp_Stage_ForecastValue",
        ApplyProcedure = "arm.usp_Apply_ForecastValue",
        DiscardProcedure = "arm.usp_Discard_ForecastValueStage",
        TableValuedParameterType = "arm.ForecastValue_Type",
        Columns = new StagedScopeColumn[]
        {
            new("Endpoint", typeof(string)),
            new("IssueDate", typeof(DateTime)),
            new("GasDay", typeof(DateTime)),
            new("RowOrdinal", typeof(byte)),
            new("Value", typeof(decimal)),
            new("RawToken", typeof(string)),
            new("IsPlaceholder", typeof(bool))
        }
    };

    /// <summary>Fails at startup if a descriptor is internally inconsistent.</summary>
    public static void Validate()
    {
        ActualTable.Validate();
        ForecastTable.Validate();

        foreach (var (endpoint, count) in new[] { (Storage, 16), (SupplyDemand, 31) })
        {
            var rows = RowsOf(endpoint);
            if (rows.Count != count || rows.Select((r, i) => r.Ordinal == i + 1).Any(ok => !ok))
                throw new InvalidOperationException($"PGE: the {endpoint.Name} seed must be ordinals 1..{count}.");
        }

        if (Rows.Count(r => r.AllowsDecimal) != 1 || Rows.Count(r => r.AllowsNA) != 2 || Rows.Count(r => r.ForecastZeroIsPlaceholder) != 3)
            throw new InvalidOperationException("PGE: the seed's decimal / N/A / forecast-placeholder rows drifted from sql/PGE/001.");
        if (StorageSections.Count != 4 || StorageSections[0].FirstOrdinal != 1)
            throw new InvalidOperationException("PGE: the storage section layout must be Injection, Withdrawal, Balancing Gas, Inventory.");
    }
}
