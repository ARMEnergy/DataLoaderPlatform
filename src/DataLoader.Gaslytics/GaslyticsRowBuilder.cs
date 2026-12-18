using System.Globalization;
using System.Text.Json;

namespace DataLoader.Gaslytics;

/// <summary>
/// Converts one JSON result object into a TVP row (<c>object?[]</c> in descriptor order), per
/// design §6.4. Any value it cannot represent exactly FAILS THE UNIT, naming the column (legacy
/// D8: one long value used to fail a whole bulk copy without saying which).
///
/// <list type="bullet">
///   <item><b>Missing field</b>: fails. <b>Unknown new field</b>: reported by
///     <see cref="UnknownProperties"/> (the reader warns once per run per endpoint).</item>
///   <item><b>Strings are stored as published</b>: <c>""</c> stays <c>''</c>, <c>null</c> stays
///     NULL, nothing is trimmed (that is what Mako holds; normalising would rewrite every such
///     row on the first merge). Over-length fails.</item>
///   <item><b>Numbers</b> come from the JSON text as <see cref="decimal"/>, never via
///     <see cref="double"/>. More significant fractional digits than the column's scale fails,
///     as does integer overflow. Trailing zeros are not significant.</item>
///   <item><b>Dates</b> (<c>flowDate</c>, <c>forecastDate</c>): only <c>T00:00:00</c>.</item>
///   <item><b><c>lastModifiedDate</c></b>: UTC with 0–6 fractional digits, stored as Central
///     <c>DATETIMEOFFSET(3)</c>. <b><c>componentCreateDate</c></b>: as published, <c>DATETIME2(3)</c>.</item>
///   <item><b>A NULL key value</b> fails the unit (§4.6); <c>locationTypeCode ""</c> is a real key.</item>
/// </list>
/// </summary>
internal sealed class GaslyticsRowBuilder
{
    private static readonly string[] DateTimeFormats =
    {
        "yyyy-MM-dd'T'HH:mm:ss",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        "yyyy-MM-dd"
    };

    private readonly GaslyticsEndpoint _endpoint;
    private readonly HashSet<string> _known;

    public GaslyticsRowBuilder(GaslyticsEndpoint endpoint)
    {
        _endpoint = endpoint;
        _known = endpoint.Columns.Select(c => c.JsonName).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Builds one row, or throws <see cref="GaslyticsRowException"/> naming the column.</summary>
    public object?[] Build(JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object)
            throw new GaslyticsRowException("(row)", $"a result is a JSON {source.ValueKind}, not an object");

        var columns = _endpoint.Columns;
        var values = new object?[columns.Count];

        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            if (!source.TryGetProperty(column.JsonName, out var element))
                throw new GaslyticsRowException(column, "field missing from the response");

            values[i] = Convert(element, column);
        }

        return values;
    }

    /// <summary>JSON fields this endpoint does not model (a new vendor field). Never fails the unit.</summary>
    public IReadOnlyList<string> UnknownProperties(JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object) return Array.Empty<string>();

        List<string>? unknown = null;
        foreach (var property in source.EnumerateObject())
            if (!_known.Contains(property.Name))
                (unknown ??= new List<string>()).Add(property.Name);
        return (IReadOnlyList<string>?)unknown ?? Array.Empty<string>();
    }

    /// <summary>Converts one JSON value to its column's CLR value (null for SQL NULL).</summary>
    internal static object? Convert(JsonElement element, GaslyticsColumn column)
    {
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            if (column.IsKey)
                throw new GaslyticsRowException(column, "NULL in a key column");
            return null;
        }

        switch (column.Kind)
        {
            case GaslyticsColumnKind.String:
                {
                    if (element.ValueKind != JsonValueKind.String)
                        throw new GaslyticsRowException(column, $"expected a string, got {Describe(element)}");

                    var text = element.GetString()!;
                    if (column.MaxLength is { } max && text.Length > max)
                        throw new GaslyticsRowException(column,
                            $"value of {text.Length} characters exceeds {column.SqlType}: '{Shorten(text)}'");
                    return text;
                }

            case GaslyticsColumnKind.Date:
                {
                    var parsed = ParseDateTime(element, column);
                    if (parsed.TimeOfDay != TimeSpan.Zero)
                        throw new GaslyticsRowException(column,
                            $"expected a date at T00:00:00, got '{element.GetString()}'");
                    return parsed.Date;
                }

            case GaslyticsColumnKind.UtcInstant:
                return GaslyticsTime.UtcToCentralOffset(ParseDateTime(element, column));

            case GaslyticsColumnKind.WallClock:
                return GaslyticsTime.RoundToMillisecond(ParseDateTime(element, column));

            case GaslyticsColumnKind.Int32:
                if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var i32)) return i32;
                throw new GaslyticsRowException(column, $"not an INT: {Describe(element)}");

            case GaslyticsColumnKind.Int64:
                if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var i64)) return i64;
                throw new GaslyticsRowException(column, $"not a BIGINT: {Describe(element)}");

            case GaslyticsColumnKind.Boolean:
                if (element.ValueKind is JsonValueKind.True or JsonValueKind.False) return element.GetBoolean();
                throw new GaslyticsRowException(column, $"not a BIT: {Describe(element)}");

            case GaslyticsColumnKind.Decimal:
                {
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetDecimal(out var d))
                        throw new GaslyticsRowException(column, $"not a DECIMAL: {Describe(element)}");

                    // Trailing zeros carry no information; strip them before judging the scale.
                    d = Normalize(d);
                    if (d.Scale > column.Scale)
                        throw new GaslyticsRowException(column,
                            $"{element.GetRawText()} has {d.Scale} fractional digits; {column.SqlType} holds {column.Scale}");

                    if (Math.Abs(decimal.Truncate(d)) >= Pow10(column.Precision - column.Scale))
                        throw new GaslyticsRowException(column, $"{element.GetRawText()} overflows {column.SqlType}");

                    return d;
                }

            default:
                throw new GaslyticsRowException(column, $"unmapped column kind {column.Kind}");
        }
    }

    private static DateTime ParseDateTime(JsonElement element, GaslyticsColumn column)
    {
        if (element.ValueKind != JsonValueKind.String)
            throw new GaslyticsRowException(column, $"expected a date-time string, got {Describe(element)}");

        var text = element.GetString()!;
        // DateTimeStyles.None: Kind stays Unspecified and the wall-clock value is exactly as written.
        if (!DateTime.TryParseExact(text, DateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
            throw new GaslyticsRowException(column, $"unparseable date-time '{Shorten(text)}'");
        return value;
    }

    /// <summary>The same value with trailing fractional zeros removed (<c>99.6880</c> → <c>99.688</c>).</summary>
    internal static decimal Normalize(decimal value) => value / 1.000000000000000000000000000000000m;

    private static decimal Pow10(int exponent)
    {
        var result = 1m;
        for (var i = 0; i < exponent; i++) result *= 10m;
        return result;
    }

    private static string Describe(JsonElement element) => $"{element.ValueKind} {Shorten(element.GetRawText())}";

    private static string Shorten(string text) => text.Length <= 40 ? text : text[..40] + "...";
}

/// <summary>A value that cannot be stored exactly; fails the unit and names the column.</summary>
internal sealed class GaslyticsRowException : GaslyticsUnitException
{
    public GaslyticsRowException(GaslyticsColumn column, string reason)
        : this($"{column.Name} ({column.JsonName})", reason) { }

    public GaslyticsRowException(string column, string reason) : base($"{column}: {reason}")
    {
        Column = column;
        Reason = reason;
    }

    public string Column { get; }
    public string Reason { get; }
}
