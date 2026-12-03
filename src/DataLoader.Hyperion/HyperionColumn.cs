namespace DataLoader.Hyperion;

/// <summary>SQL type of one TVP column. Mirrors the types the generator emits into 002.</summary>
internal enum HyperionSqlType
{
    /// <summary><c>DATE</c>.</summary>
    Date,

    /// <summary><c>DATETIME</c>.</summary>
    DateTime,

    /// <summary><c>FLOAT</c>.</summary>
    Float,

    /// <summary><c>VARCHAR(n)</c>; the length is <see cref="HyperionColumn.Length"/>.</summary>
    Varchar,

    /// <summary><c>BIGINT</c> (the well <c>api</c> number).</summary>
    BigInt,

    /// <summary><c>INT</c>.</summary>
    Int,

    /// <summary><c>SMALLINT</c>.</summary>
    SmallInt
}

/// <summary>
/// One column of a Hyperion arm table and its TVP, as emitted by
/// <c>scripts\Generate-HyperionArmSchema.ps1</c>. arm is denormalised: where dbo stores an id
/// into <c>dims</c> (CountyId), arm stores the vendor's name (County). The order of a table's
/// columns IS the TVP column order (a TVP binds by position).
/// </summary>
/// <param name="SqlName">arm and TVP column name (for a former dbo id, the name the dbo view exposes).</param>
/// <param name="Field">The vendor's JSON field that feeds it.</param>
/// <param name="SqlType">SQL type.</param>
/// <param name="Length">VARCHAR length; 0 for every other type.</param>
/// <param name="IsKey">True when the column is part of the table's key (TVP primary key).</param>
/// <param name="NullAs">
/// The value a JSON NULL is stored as, or null to store NULL. Only DucsByOperator's
/// <c>operator_name</c> has one: the legacy proc mapped it to the <c>dims.Operator</c> member
/// <c>'N/A'</c> (Id 0), and it is part of the key.
/// </param>
internal sealed record HyperionColumn(
    string SqlName,
    string Field,
    HyperionSqlType SqlType,
    int Length,
    bool IsKey,
    string? NullAs)
{
    /// <summary>CLR type of the DataTable column the sink builds for this column.</summary>
    public Type ClrType => SqlType switch
    {
        HyperionSqlType.Date     => typeof(DateTime),
        HyperionSqlType.DateTime => typeof(DateTime),
        HyperionSqlType.Float    => typeof(double),
        HyperionSqlType.Varchar  => typeof(string),
        HyperionSqlType.BigInt   => typeof(long),
        HyperionSqlType.Int      => typeof(int),
        HyperionSqlType.SmallInt => typeof(short),
        _ => throw new InvalidOperationException($"Unknown SQL type {SqlType}.")
    };

    /// <summary>The T-SQL type text exactly as 002 declares it (used by the contract tests).</summary>
    public string SqlTypeText => SqlType switch
    {
        HyperionSqlType.Date     => "DATE",
        HyperionSqlType.DateTime => "DATETIME",
        HyperionSqlType.Float    => "FLOAT",
        HyperionSqlType.Varchar  => $"VARCHAR({Length})",
        HyperionSqlType.BigInt   => "BIGINT",
        HyperionSqlType.Int      => "INT",
        HyperionSqlType.SmallInt => "SMALLINT",
        _ => throw new InvalidOperationException($"Unknown SQL type {SqlType}.")
    };
}

/// <summary>One arm table (= one vendor endpoint) in the generated registry.</summary>
/// <param name="Table">arm (and dbo) table name.</param>
/// <param name="Endpoint">Vendor endpoint, the last path segment of the request URL.</param>
/// <param name="WindowField">
/// The field the request's <c>start_date</c>/<c>end_date</c> filter on; every row's value is
/// checked against the window. Null for an endpoint that takes no dates (longtermforecast).
/// </param>
/// <param name="Columns">TVP columns in TVP order.</param>
internal sealed record HyperionTable(
    string Table,
    string Endpoint,
    string? WindowField,
    HyperionColumn[] Columns)
{
    /// <summary><c>arm.&lt;Table&gt;_Type</c>.</summary>
    public string TvpType => $"arm.{Table}_Type";

    /// <summary><c>arm.usp_Merge_&lt;Table&gt;</c>.</summary>
    public string MergeProc => $"arm.usp_Merge_{Table}";

    /// <summary><c>arm.&lt;Table&gt;</c>.</summary>
    public string TableName => $"arm.{Table}";
}
