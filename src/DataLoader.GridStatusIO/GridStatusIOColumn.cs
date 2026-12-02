namespace DataLoader.GridStatusIO;

/// <summary>SQL type of one registry column. Mirrors the types the generator emits into 001/002.</summary>
internal enum GridStatusIOSqlType
{
    /// <summary><c>DATETIME</c>.</summary>
    DateTime,

    /// <summary><c>DATE</c>.</summary>
    Date,

    /// <summary><c>FLOAT</c>.</summary>
    Float,

    /// <summary><c>VARCHAR(n)</c>; the length is <see cref="GridStatusIOColumn.Length"/>.</summary>
    Varchar,

    /// <summary><c>INT</c>.</summary>
    Int,

    /// <summary><c>SMALLINT</c>.</summary>
    SmallInt,

    /// <summary><c>TINYINT</c> (0..255).</summary>
    TinyInt
}

/// <summary>Where a column's value comes from.</summary>
internal enum GridStatusIOColumnSource
{
    /// <summary>A field of the vendor's JSON row (<see cref="GridStatusIOColumn.JsonName"/>).</summary>
    Json,

    /// <summary>
    /// Loader-derived: the unit's report day (Central) at 05:00, as a <c>DATETIME</c> meaning
    /// UTC. See docs/design/GridStatusIO.md §5.
    /// </summary>
    ReportDate
}

/// <summary>
/// One column of a GridStatusIO table, as emitted by
/// <c>scripts\Generate-GridStatusIOArmSchema.ps1</c>. The order of a table's columns IS the
/// TVP column order (a TVP binds by position).
/// </summary>
/// <param name="SqlName">Column name in the arm table and its TVP.</param>
/// <param name="JsonName">
/// Field name in the vendor's JSON row; differs from <paramref name="SqlName"/> where the
/// vendor uses dots (<c>load.capitl</c> → <c>load_capitl</c>). Null for loader-derived columns.
/// </param>
/// <param name="SqlType">SQL type.</param>
/// <param name="Length">VARCHAR length; 0 for every other type.</param>
/// <param name="IsKey">True when the column is part of the table's primary key.</param>
/// <param name="Source">Where the value comes from.</param>
internal sealed record GridStatusIOColumn(
    string SqlName,
    string? JsonName,
    GridStatusIOSqlType SqlType,
    int Length,
    bool IsKey,
    GridStatusIOColumnSource Source)
{
    /// <summary>CLR type of the DataTable column the sink builds for this column.</summary>
    public Type ClrType => SqlType switch
    {
        GridStatusIOSqlType.DateTime => typeof(DateTime),
        GridStatusIOSqlType.Date     => typeof(DateTime),
        GridStatusIOSqlType.Float    => typeof(double),
        GridStatusIOSqlType.Varchar  => typeof(string),
        GridStatusIOSqlType.Int      => typeof(int),
        GridStatusIOSqlType.SmallInt => typeof(short),
        GridStatusIOSqlType.TinyInt  => typeof(byte),
        _ => throw new InvalidOperationException($"Unknown SQL type {SqlType}.")
    };

    /// <summary>The T-SQL type text exactly as 002 declares it (used by the contract tests).</summary>
    public string SqlTypeText => SqlType switch
    {
        GridStatusIOSqlType.DateTime => "DATETIME",
        GridStatusIOSqlType.Date     => "DATE",
        GridStatusIOSqlType.Float    => "FLOAT",
        GridStatusIOSqlType.Varchar  => $"VARCHAR({Length})",
        GridStatusIOSqlType.Int      => "INT",
        GridStatusIOSqlType.SmallInt => "SMALLINT",
        GridStatusIOSqlType.TinyInt  => "TINYINT",
        _ => throw new InvalidOperationException($"Unknown SQL type {SqlType}.")
    };

    /// <summary>
    /// True for a column that stores the market's WALL CLOCK (offset dropped) rather than
    /// UTC. The vendor's <c>*_local</c> columns carry an ISO offset; dbo stored the clock
    /// reading and arm does the same.
    /// </summary>
    public bool IsLocalWallClock => SqlName.EndsWith("_local", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One arm table (= one vendor dataset) in the generated registry.</summary>
/// <param name="Dataset">Vendor dataset id, which is also the arm table name.</param>
/// <param name="TimeColumn">The vendor's <c>time_index_column</c> (SQL name).</param>
/// <param name="PublishTimeColumn">The vendor's <c>publish_time_column</c>, if any.</param>
/// <param name="HasReportDate">True for the forecast tables that carry <c>ReportDate</c>.</param>
/// <param name="Columns">TVP columns in TVP order.</param>
internal sealed record GridStatusIOTable(
    string Dataset,
    string TimeColumn,
    string? PublishTimeColumn,
    bool HasReportDate,
    GridStatusIOColumn[] Columns)
{
    /// <summary><c>arm.&lt;dataset&gt;_Type</c>.</summary>
    public string TvpType => $"arm.{Dataset}_Type";

    /// <summary><c>arm.usp_Merge_&lt;dataset&gt;</c>.</summary>
    public string MergeProc => $"arm.usp_Merge_{Dataset}";

    /// <summary><c>arm.&lt;dataset&gt;</c>.</summary>
    public string TableName => $"arm.{Dataset}";
}
