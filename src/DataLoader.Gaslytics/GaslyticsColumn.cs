using System.Globalization;
using System.Text.RegularExpressions;

namespace DataLoader.Gaslytics;

/// <summary>
/// The value shapes the three endpoints use. Drives BOTH the JSON-to-CLR conversion in
/// <see cref="GaslyticsRowBuilder"/> and the TVP column type in the stage writer, so the two cannot
/// disagree about what a column holds.
/// </summary>
internal enum GaslyticsColumnKind
{
    /// <summary><c>NVARCHAR(n)</c>: a JSON string, stored AS PUBLISHED (<c>""</c> stays <c>''</c>).</summary>
    String,

    /// <summary><c>DATE</c>: a JSON <c>yyyy-MM-ddT00:00:00</c>. Any other time of day fails the unit.</summary>
    Date,

    /// <summary>
    /// <c>DATETIMEOFFSET(3)</c>: a vendor UTC instant with no zone marker and 0-6 fractional
    /// digits (<c>lastModifiedDate</c>, API §4), converted to US Central and rounded to the
    /// millisecond.
    /// </summary>
    UtcInstant,

    /// <summary><c>DATETIME2(3)</c>: a wall-clock value stored as published (<c>componentCreateDate</c>; zone unverified).</summary>
    WallClock,

    /// <summary><c>INT</c>.</summary>
    Int32,

    /// <summary><c>BIGINT</c>.</summary>
    Int64,

    /// <summary><c>DECIMAL(p,s)</c>, parsed from the JSON text as decimal (never via double).</summary>
    Decimal,

    /// <summary><c>BIT</c>: JSON <c>true</c>/<c>false</c>.</summary>
    Boolean
}

/// <summary>
/// One column of one endpoint, in TVP order. This one record drives the JSON property the row
/// builder reads, the conversion, and the TVP <c>DataTable</c> column (name, order, CLR type),
/// so those cannot drift; a contract test compares it with <c>sql/Gaslytics/002</c>.
/// </summary>
/// <param name="Name">TVP / table column name.</param>
/// <param name="JsonName">The vendor's JSON field (camelCase).</param>
/// <param name="Kind">Conversion and CLR type.</param>
/// <param name="SqlType">The exact SQL type text in 002, e.g. <c>NVARCHAR(16)</c>, <c>DECIMAL(19,6)</c>.</param>
/// <param name="IsKey">Part of the natural key: NOT NULL in the TVP, and a NULL fails the unit.</param>
internal sealed partial record GaslyticsColumn(
    string Name, string JsonName, GaslyticsColumnKind Kind, string SqlType, bool IsKey)
{
    public bool Nullable => !IsKey;

    public Type ClrType => Kind switch
    {
        GaslyticsColumnKind.String => typeof(string),
        GaslyticsColumnKind.Date => typeof(DateTime),
        GaslyticsColumnKind.UtcInstant => typeof(DateTimeOffset),
        GaslyticsColumnKind.WallClock => typeof(DateTime),
        GaslyticsColumnKind.Int32 => typeof(int),
        GaslyticsColumnKind.Int64 => typeof(long),
        GaslyticsColumnKind.Decimal => typeof(decimal),
        GaslyticsColumnKind.Boolean => typeof(bool),
        _ => throw new NotSupportedException($"Unmapped column kind {Kind}")
    };

    /// <summary>Declared length of an <c>NVARCHAR(n)</c>, else null.</summary>
    public int? MaxLength
    {
        get
        {
            var m = NVarCharPattern().Match(SqlType);
            return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        }
    }

    /// <summary>Declared precision of a <c>DECIMAL(p,s)</c>, else 0.</summary>
    public int Precision => DecimalShape().p;

    /// <summary>Declared scale of a <c>DECIMAL(p,s)</c>, else 0.</summary>
    public int Scale => DecimalShape().s;

    private (int p, int s) DecimalShape()
    {
        var m = DecimalPattern().Match(SqlType);
        return m.Success
            ? (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))
            : (0, 0);
    }

    [GeneratedRegex(@"^NVARCHAR\((\d+)\)$")]
    private static partial Regex NVarCharPattern();

    [GeneratedRegex(@"^DECIMAL\((\d+),(\d+)\)$")]
    private static partial Regex DecimalPattern();

    // ---- factories, so the descriptor lists read like the CREATE TYPE ------------------------

    public static GaslyticsColumn Str(string name, string json, int length, bool key = false) =>
        new(name, json, GaslyticsColumnKind.String, $"NVARCHAR({length})", key);

    public static GaslyticsColumn Date(string name, string json, bool key = false) =>
        new(name, json, GaslyticsColumnKind.Date, "DATE", key);

    public static GaslyticsColumn Instant(string name, string json) =>
        new(name, json, GaslyticsColumnKind.UtcInstant, "DATETIMEOFFSET(3)", false);

    public static GaslyticsColumn Wall(string name, string json) =>
        new(name, json, GaslyticsColumnKind.WallClock, "DATETIME2(3)", false);

    public static GaslyticsColumn Int(string name, string json, bool key = false) =>
        new(name, json, GaslyticsColumnKind.Int32, "INT", key);

    public static GaslyticsColumn Big(string name, string json) =>
        new(name, json, GaslyticsColumnKind.Int64, "BIGINT", false);

    public static GaslyticsColumn Dec(string name, string json, int precision, int scale) =>
        new(name, json, GaslyticsColumnKind.Decimal, $"DECIMAL({precision},{scale})", false);

    public static GaslyticsColumn Bit(string name, string json) =>
        new(name, json, GaslyticsColumnKind.Boolean, "BIT", false);
}
