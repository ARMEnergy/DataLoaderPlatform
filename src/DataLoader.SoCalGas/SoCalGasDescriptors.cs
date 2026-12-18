using System.Text;
using DataLoader.Core.Sinks;

namespace DataLoader.SoCalGas;

/// <summary>The two Envoy pages (design §2).</summary>
internal enum SoCalGasEndpointKind
{
    /// <summary><c>ViewExternalDailyOperations.getDailyOperation?estimateDate=E</c>: one page per gas day.</summary>
    DailyOperations,

    /// <summary><c>ViewExternalSystemMaintenance.getMaintenanceImpactLedger?fromDate=F&amp;toDate=L</c>.</summary>
    Maintenance
}

/// <summary>One page: its config name, path, default body cap and the charset used only when the response declares none.</summary>
internal sealed record SoCalGasEndpoint(
    string Name, SoCalGasEndpointKind Kind, string Path, long DefaultMaxResponseBytes, string FallbackCharset);

/// <summary>A Daily Operations row (<c>arm.DailyOpsRow</c>, seeded by <c>sql/SoCalGas/001</c>).</summary>
/// <param name="GroupAttr">The value cells' <c>td@group</c> as published (five leading spaces on the Balancing rows).</param>
internal sealed record DailyOpsRowSeed(string RowId, string Label, string Section, string GroupAttr, byte SortOrder);

/// <summary>A Daily Operations column (<c>arm.ColumnRole</c>): its <c>td@groupType</c>, day offset and header label.</summary>
internal sealed record DailyOpsRole(string Role, int DayOffset, string HeaderLabel);

/// <summary>A maintenance ledger point (<c>arm.MaintenancePoint</c>): header points (1, 25) carry no values.</summary>
internal sealed record MaintenancePointSeed(byte PointNo, string Label, bool IsHeader);

/// <summary>
/// Every vendor contract of the loader in one place: the two pages, the 28 Daily Operations rows, the five
/// column roles, the 27 ledger points, and the two staged-scope tables whose TVP column lists ARE the SQL
/// contract (<c>sql/SoCalGas/002</c>: NAME + ORDER + TYPE; a TVP binds by position).
/// </summary>
internal static class SoCalGasDescriptors
{
    public static readonly SoCalGasEndpoint DailyOperations = new(
        "daily-operations", SoCalGasEndpointKind.DailyOperations,
        "Public/ViewExternalDailyOperations.getDailyOperation", 1024 * 1024, "utf-8");

    public static readonly SoCalGasEndpoint Maintenance = new(
        "maintenance", SoCalGasEndpointKind.Maintenance,
        "Public/ViewExternalSystemMaintenance.getMaintenanceImpactLedger", 8 * 1024 * 1024, "iso-8859-4");

    /// <summary>Both pages, in run order (design §5.6): the live page first.</summary>
    public static IReadOnlyList<SoCalGasEndpoint> All { get; } = new[] { DailyOperations, Maintenance };

    public static SoCalGasEndpoint? Find(string? name) =>
        All.FirstOrDefault(e => string.Equals(e.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    // ---- Daily Operations (§7.3, API §1.4–§1.5) --------------------------------------------------

    /// <summary>The five columns, in page order: E−1 (Actual), E (Estimate), E+1..E+3 (Forecast).</summary>
    public static IReadOnlyList<DailyOpsRole> Roles { get; } = new DailyOpsRole[]
    {
        new("daf", -1, "Actual (Dth)"),
        new("dof", 0, "Estimate (Dth)"),
        new("dbf", 1, "Forecast (Dth)"),
        new("dbf1", 2, "Forecast (Dth)"),
        new("dbf2", 3, "Forecast (Dth)")
    };

    private const string Balancing5 = "     Balancing";

    /// <summary>The 28 rows in seed <c>SortOrder</c> (the page's order); <c>RowId</c> is the label cell's <c>td@id</c>.</summary>
    public static IReadOnlyList<DailyOpsRowSeed> Rows { get; } = new DailyOpsRowSeed[]
    {
        new("LINE85", "CP - Line 85", "Receipts", "receipts", 1),
        new("COASTAL", "CP - North Coastal", "Receipts", "receipts", 2),
        new("CPNORTH", "CP - North Desert", "Receipts", "receipts", 3),
        new("OTHERS", "CP - Others", "Receipts", "receipts", 4),
        new("CPSOUTH", "CP - South Desert", "Receipts", "receipts", 5),
        new("CPWR", "CP - Wheeler Ridge", "Receipts", "receipts", 6),
        new("S_EPEHR", "El Paso - Ehrenberg", "Receipts", "receipts", 7),
        new("S_EPTOP", "El Paso - Topock", "Receipts", "receipts", 8),
        new("S_OXYR", "Elk Hills - Wheeler Ridge", "Receipts", "receipts", 9),
        new("S_KMKJ", "Kern River/Mojave - Kramer Junction", "Receipts", "receipts", 10),
        new("S_KMWR", "Kern River/Mojave - Wheeler Ridge", "Receipts", "receipts", 11),
        new("S_NBPBLY", "North Baja - Blythe", "Receipts", "receipts", 12),
        new("S_pge", "PG & E - Wheeler Ridge", "Receipts", "receipts", 13),
        new("S_TGNOTAY", "TGN - Otay Mesa", "Receipts", "receipts", 14),
        new("S_TWNND", "Transwestern - North Needles", "Receipts", "receipts", 15),
        new("S_TWTOP", "Transwestern - Topock", "Receipts", "receipts", 16),
        new("TOT_RECPTS", "Total Receipts", "Receipts", "receipts", 17),
        new("tsso", "System Sendout", "Deliveries", "deliveries", 18),
        new("total_deliveries", "Total Deliveries", "Deliveries", "deliveries", 19),
        new("Tot_inj_wd", "Net Injections(Withdrawals)", "Deliveries", "netinjections", 20),
        new("max_nc", "Injection Capacity", "Deliveries", "injectionCapacity", 21),
        new("max_wc", "Withdrawal Capacity", "Deliveries", "injectionCapacity", 22),
        new("UGS_INV", "Ending Storage Balance (MCF)", "Deliveries", "storage_activity", 23),
        new("customer_imbalance", "Total Daily Customer Imbalance", "Balancing", Balancing5, 24),
        new("cumulative_customer_imbalance", "Cumulative Customer Imbalance", "Balancing", Balancing5, 25),
        new("strg_wdr_bal", "Storage Injection for Customer Balancing(Withdrawal)", "Balancing", Balancing5, 26),
        new("txn_fuel_use", "Transmission Fuel Use", "Balancing", "txnFuelUse", 27),
        new("cwa_temp", "Composite Weighted Average Temperature (° F)", "Balancing", "compWgtAvTemp", 28)
    };

    private static readonly Dictionary<string, DailyOpsRowSeed> RowsById =
        Rows.ToDictionary(r => r.RowId, StringComparer.Ordinal);

    /// <summary>The seed row with this exact (case-sensitive) <c>RowId</c>, or null for an unknown vendor row.</summary>
    public static DailyOpsRowSeed? FindRow(string rowId) => RowsById.GetValueOrDefault(rowId);

    /// <summary><c>arm.DailyOpsValue.RowId VARCHAR(40)</c>.</summary>
    public const int RowIdMaxLength = 40;

    /// <summary><c>DisplayText NVARCHAR(32)</c>.</summary>
    public const int DisplayTextMaxLength = 32;

    /// <summary><c>Value DECIMAL(19,3)</c>: scale 3, at most 16 integer digits.</summary>
    public const int ValueScale = 3;

    public const int ValuePrecision = 19;

    /// <summary><c>@LastUpdatedText</c> / <c>@LastPublishedText VARCHAR(40)</c>.</summary>
    public const int StampTextMaxLength = 40;

    /// <summary>Cells per page: 28 rows × 5 roles (more only if the vendor adds a row).</summary>
    public static int SeedCellCount => Rows.Count * Roles.Count;

    /// <summary>
    /// The 14 seed cells the vendor leaves blank on EVERY page (API §1.5): Injection/Withdrawal Capacity's Actual,
    /// and the three customer-balancing rows' Estimate and Forecasts. A value there is accepted; a blank anywhere
    /// else is not (see <see cref="PublishedSeedCellCount"/>).
    /// </summary>
    public static IReadOnlySet<(string RowId, string Role)> StructuralBlankCells { get; } =
        new HashSet<(string, string)>(
            new[] { ("max_nc", "daf"), ("max_wc", "daf") }
                .Concat(new[] { "customer_imbalance", "cumulative_customer_imbalance", "strg_wdr_bal" }
                    .SelectMany(r => new[] { "dof", "dbf", "dbf1", "dbf2" }.Select(role => (r, role)))));

    /// <summary>
    /// The seed cells that carry a value on every page: 140 − 14 = 126. All 45 saved pages (11/2023 → 12/2026, the
    /// 07:46 AM intra-day read and the six DST days included) and the legacy's record count on current pages hold
    /// exactly these 126. A page with a blank among them is not stored: as page E's latest version it would make the
    /// source-1 mirror (<c>NOT MATCHED BY SOURCE → DELETE</c>) remove those cells' Mako rows, adopted ones included.
    /// </summary>
    public static int PublishedSeedCellCount => SeedCellCount - StructuralBlankCells.Count;

    // ---- Maintenance ledger (§7.3, API §2.4) ------------------------------------------------------

    /// <summary>The 27 points in page order; <c>PointNo</c> is the <c>showReductionDetailsPanel</c> argument.</summary>
    public static IReadOnlyList<MaintenancePointSeed> Points { get; } = new MaintenancePointSeed[]
    {
        new(1, "Total L.85, N.Coastal, & Other CA Production", true),
        new(2, "CP-Line 85", false),
        new(3, "CP-North Coastal", false),
        new(4, "CP-Other", false),
        new(5, "Southern Zone", false),
        new(6, "Blythe Sub Zone", false),
        new(7, "EP-Ehrenberg", false),
        new(8, "NBP-Blythe", false),
        new(9, "TGN-Otay Mesa", false),
        new(10, "CP-South Desert", false),
        new(11, "Northern Zone", false),
        new(12, "Needles/Topock - Area Zone", false),
        new(13, "Topock Sub Zone", false),
        new(14, "EP-Topock", false),
        new(15, "TW-Topock", false),
        new(16, "TW-Needles", false),
        new(17, "KR/MP - Kramer Junction", false),
        new(18, "CP-North Desert", false),
        new(19, "Wheeler Ridge Zone", false),
        new(20, "KR/MP - Wheeler Ridge", false),
        new(21, "North - Wheeler Ridge", false),
        new(22, "PGE-Wheeler Ridge", false),
        new(23, "EH-Wheeler Ridge", false),
        new(24, "CP-Wheeler Ridge", false),
        new(25, "Storage", true),
        new(26, "Storage - INJ", false),
        new(27, "Storage - WTH", false)
    };

    /// <summary>The only points where the Available-0 clamp has been seen (§13a item 12): elsewhere it is warned about.</summary>
    public static IReadOnlySet<byte> ClampExpectedPoints { get; } = new HashSet<byte> { 26, 27 };

    /// <summary>The ledger's largest range in one request (design §4.2): beyond it the vendor's shapes are untested.</summary>
    public const int MaxLedgerDays = 122;

    /// <summary><c>arm.LedgerEvent.EventId VARCHAR(10)</c>.</summary>
    public const int EventIdMaxLength = 10;

    /// <summary><c>Description NVARCHAR(2000)</c>.</summary>
    public const int DescriptionMaxLength = 2000;

    /// <summary><c>arm.LedgerCapacity.EventCount TINYINT</c> (the apply refuses more than 255 events a cell).</summary>
    public const int MaxEventsPerCell = 255;

    // ---- staged-scope tables (P1; the TVP contract of sql/SoCalGas/002) -----------------------------

    /// <summary><c>arm.DailyOpsValue_Type (EstimateDate, RowId, ColumnRole, ColumnDate, Value, DisplayText)</c>.</summary>
    public static StagedScopeTable DailyOpsTable { get; } = new()
    {
        Name = "arm.DailyOpsValue",
        StageProcedure = "arm.usp_Stage_DailyOpsValue",
        ApplyProcedure = "arm.usp_Apply_DailyOpsValue",
        DiscardProcedure = "arm.usp_Discard_DailyOpsValueStage",
        TableValuedParameterType = "arm.DailyOpsValue_Type",
        Columns = new StagedScopeColumn[]
        {
            new("EstimateDate", typeof(DateTime)),
            new("RowId", typeof(string)),
            new("ColumnRole", typeof(string)),
            new("ColumnDate", typeof(DateTime)),
            new("Value", typeof(decimal)),
            new("DisplayText", typeof(string))
        }
    };

    /// <summary>
    /// <c>arm.LedgerCell_Type (Kind, FlowDate, PointNo, EventId, FirmCapacity, AvailableFirmCapacity,
    /// CapacityReduction, EventReduction, Description)</c>: capacity cells (<c>C</c>) and events (<c>E</c>) in
    /// ONE TVP, so a read applies in one transaction.
    /// </summary>
    public static StagedScopeTable LedgerTable { get; } = new()
    {
        Name = "arm.LedgerCell",
        StageProcedure = "arm.usp_Stage_LedgerCell",
        ApplyProcedure = "arm.usp_Apply_LedgerCell",
        DiscardProcedure = "arm.usp_Discard_LedgerCellStage",
        TableValuedParameterType = "arm.LedgerCell_Type",
        Columns = new StagedScopeColumn[]
        {
            new("Kind", typeof(string)),
            new("FlowDate", typeof(DateTime)),
            new("PointNo", typeof(byte)),
            new("EventId", typeof(string)),
            new("FirmCapacity", typeof(decimal)),
            new("AvailableFirmCapacity", typeof(decimal)),
            new("CapacityReduction", typeof(decimal)),
            new("EventReduction", typeof(decimal)),
            new("Description", typeof(string))
        }
    };

    /// <summary>Registers the code pages (ISO-8859-4 for the ledger); idempotent.</summary>
    public static void RegisterEncodings() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Fails at startup if a descriptor is internally inconsistent.</summary>
    public static void Validate()
    {
        DailyOpsTable.Validate();
        LedgerTable.Validate();

        if (Rows.Count != 28 || Rows.Select(r => r.RowId).Distinct(StringComparer.Ordinal).Count() != 28)
            throw new InvalidOperationException("SoCalGas: the Daily Operations seed must be 28 distinct rows.");
        if (Rows.Select((r, i) => r.SortOrder == i + 1).Any(ok => !ok))
            throw new InvalidOperationException("SoCalGas: Daily Operations SortOrder must be 1..28 in list order.");
        if (Rows.Any(r => r.RowId.Length > RowIdMaxLength))
            throw new InvalidOperationException("SoCalGas: a seed RowId exceeds VARCHAR(40).");
        if (StructuralBlankCells.Count != 14 ||
            StructuralBlankCells.Any(c => FindRow(c.RowId) is null || Roles.All(r => r.Role != c.Role)) ||
            PublishedSeedCellCount != 126)
            throw new InvalidOperationException("SoCalGas: the 14 structural blank cells must be seed cells, leaving 126 published ones.");
        if (Roles.Count != 5 || Roles.Select(r => r.DayOffset).SequenceEqual(new[] { -1, 0, 1, 2, 3 }) is false)
            throw new InvalidOperationException("SoCalGas: the five column roles must be daf, dof, dbf, dbf1, dbf2 = E-1..E+3.");
        if (Points.Count != 27 || Points.Select((p, i) => p.PointNo == i + 1).Any(ok => !ok))
            throw new InvalidOperationException("SoCalGas: the ledger seed must be points 1..27 in order.");
        if (Points.Count(p => p.IsHeader) != 2)
            throw new InvalidOperationException("SoCalGas: the ledger seed must have exactly two header points (1, 25).");
    }
}
