using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DataLoader.Hyperion;

/// <summary>One converted row: values in the registry's (= the TVP's) column order.</summary>
internal sealed class HyperionRow
{
    public HyperionRow(object[] values) => Values = values;

    /// <summary>One value per registry column, <see cref="DBNull.Value"/> for NULL.</summary>
    public object[] Values { get; }
}

/// <summary>
/// The vendor's answer is structurally wrong — a value that cannot be stored faithfully, a
/// repeated key, a row outside the window, an unknown field, a paging inconsistency. Always
/// fails the unit; none of these may drop or alter a row silently. Never carries the key.
/// </summary>
internal sealed class HyperionContractException : Exception
{
    public HyperionContractException(string message) : base(message) { }
}

/// <summary>Converts one JSON row into registry-ordered values (docs/design/Hyperion.md).</summary>
internal sealed class HyperionRowBuilder
{
    private static readonly DateTime SqlDateTimeMin = new(1753, 1, 1);

    private readonly HyperionTable _table;
    private readonly Dictionary<string, int> _byField;
    private readonly int[] _keyIndexes;

    public HyperionRowBuilder(HyperionTable table)
    {
        _table = table;
        _byField = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < table.Columns.Length; i++) _byField[table.Columns[i].Field] = i;
        _keyIndexes = Enumerable.Range(0, table.Columns.Length).Where(i => table.Columns[i].IsKey).ToArray();
        WindowIndex = table.WindowField is null ? -1 : _byField[table.WindowField];
        VintageIndex = _byField.TryGetValue(HyperionVintage.Field, out var v) ? v : -1;
    }

    /// <summary>Index of the window field, or −1.</summary>
    public int WindowIndex { get; }

    /// <summary>Index of <c>forecast_run_date</c>, or −1.</summary>
    public int VintageIndex { get; }

    /// <summary>Indexes of the key columns, in registry order.</summary>
    public IReadOnlyList<int> KeyIndexes => _keyIndexes;

    /// <summary>Converts <paramref name="element"/>.</summary>
    /// <param name="failOnUnknown">Throw on a field the registry does not know.</param>
    /// <param name="unknownFields">Collects unknown field names when they are tolerated.</param>
    /// <param name="where">Location for error messages, e.g. "page 2 row 17".</param>
    /// <param name="present">Marks which registry columns the row carried (even as JSON null).</param>
    public HyperionRow Build(JsonElement element, bool failOnUnknown, ISet<string> unknownFields, string where,
        bool[]? present = null)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Fail(where, $"row is a JSON {element.ValueKind}, not an object");

        var values = new object[_table.Columns.Length];
        Array.Fill(values, DBNull.Value);

        foreach (var property in element.EnumerateObject())
        {
            if (!_byField.TryGetValue(property.Name, out var index))
            {
                if (failOnUnknown)
                    throw Fail(where,
                        $"unknown field '{property.Name}' is not in the generated registry. The vendor added a " +
                        "field; re-run scripts\\Generate-HyperionArmSchema.ps1 (or set FailOnUnknownColumns=false " +
                        "to tolerate it temporarily)");
                unknownFields.Add(property.Name);
                continue;
            }

            values[index] = Convert(_table.Columns[index], property.Value, where);
            if (present is not null) present[index] = true;
        }

        for (var i = 0; i < values.Length; i++)
            if (values[i] is DBNull && _table.Columns[i].NullAs is { } substitute)
                values[i] = substitute;

        foreach (var k in _keyIndexes)
            if (values[k] is DBNull)
                throw Fail(where, $"key field '{_table.Columns[k].Field}' is null or missing");

        return new HyperionRow(values);
    }

    /// <summary>
    /// A comparable token of a row's key, normalised the way SQL Server compares it.
    /// ⚠ Two keys distinct in C# but EQUAL in SQL would collide in the TVP's primary key, or —
    /// across merge batches — let the second MERGE overwrite the first. The collation is
    /// <c>SQL_Latin1_General_CP1_CI_AS</c> (case-insensitive; trailing spaces ignored by
    /// <c>=</c>), and dims names resolve to ids under the same rule.
    /// </summary>
    public string KeyToken(HyperionRow row) =>
        string.Join("\u001F", _keyIndexes.Select(i => SqlComparable(_table.Columns[i], row.Values[i])));

    internal static string SqlComparable(HyperionColumn column, object value) => value switch
    {
        DBNull => "<null>",
        string s => s.TrimEnd(' ').ToUpperInvariant(),
        DateTime dt when column.SqlType == HyperionSqlType.Date => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    private object Convert(HyperionColumn column, JsonElement value, string where)
    {
        if (value.ValueKind == JsonValueKind.Null || IsNanMarker(value)) return DBNull.Value;

        if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            throw Fail(where, $"'{column.Field}' is a JSON {value.ValueKind}; a scalar was expected");

        return column.SqlType switch
        {
            HyperionSqlType.Date     => ToDate(column, value, where),
            HyperionSqlType.DateTime => ToDateTime(column, value, where),
            HyperionSqlType.Float    => ToDouble(column, value, where),
            HyperionSqlType.Varchar  => ToVarchar(column, value, where),
            HyperionSqlType.BigInt   => ToInteger(column, value, where, long.MinValue, long.MaxValue, v => v),
            HyperionSqlType.Int      => ToInteger(column, value, where, int.MinValue, int.MaxValue, v => (int)v),
            HyperionSqlType.SmallInt => ToInteger(column, value, where, short.MinValue, short.MaxValue, v => (short)v),
            _ => throw Fail(where, $"'{column.Field}' has unsupported type {column.SqlType}")
        };
    }

    /// <summary>
    /// ⚠ The vendor serialises a pandas missing value as the STRING <c>"nan"</c> rather than JSON
    /// null (live 2026-12-03: productionbywell rows without a survey location carry
    /// <c>section</c>, <c>range</c> and <c>township</c> all <c>"nan"</c> - 13 of 10,000 on a 2026-06
    /// page). The legacy data holds NULL for these (no <c>dims.Range</c>/<c>dims.Township</c>
    /// member is 'nan'; 760k dbo rows have NULL Range/Section), so it is NULL for every column
    /// type: a number column would otherwise fail the unit, and a name column would store the
    /// literal 'nan'. Whole value only, case-insensitive; a key field that arrives as "nan" is
    /// still a NULL key and fails the unit.
    /// </summary>
    internal static bool IsNanMarker(JsonElement value) =>
        value.ValueKind == JsonValueKind.String &&
        string.Equals(value.GetString()!.Trim(), "nan", StringComparison.OrdinalIgnoreCase);

    private static bool IsBlank(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString());

    private DateTime ParseDate(HyperionColumn column, JsonElement value, string where)
    {
        if (value.ValueKind != JsonValueKind.String)
            throw Fail(where, $"'{column.Field}' is a JSON {value.ValueKind}; a date string was expected");

        var text = value.GetString()!;
        // The vendor sends plain dates ("2026-11-20"). A timestamp is accepted and must not shift
        // a day, so its date is read in the value's OWN offset (dto.DateTime), never converted.
        if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto.DateTime;
        throw Fail(where, $"'{column.Field}' value '{Snip(text)}' is not a date");
    }

    private object ToDate(HyperionColumn column, JsonElement value, string where)
    {
        if (IsBlank(value)) return DBNull.Value;
        var d = ParseDate(column, value, where).Date;
        if (d < SqlDateTimeMin)
            throw Fail(where, $"'{column.Field}' value {d:yyyy-MM-dd} is before 1753-01-01");
        return DateTime.SpecifyKind(d, DateTimeKind.Unspecified);
    }

    private object ToDateTime(HyperionColumn column, JsonElement value, string where)
    {
        if (IsBlank(value)) return DBNull.Value;
        var d = ParseDate(column, value, where);
        if (d < SqlDateTimeMin)
            throw Fail(where, $"'{column.Field}' value {d:yyyy-MM-dd} is before DATETIME's 1753-01-01 floor");
        return DateTime.SpecifyKind(d, DateTimeKind.Unspecified);
    }

    private object ToDouble(HyperionColumn column, JsonElement value, string where)
    {
        double result;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                result = value.GetDouble();
                break;
            case JsonValueKind.String:
                if (IsBlank(value)) return DBNull.Value;
                var text = value.GetString()!;
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out result))
                    throw Fail(where, $"'{column.Field}' value '{Snip(text)}' is not a number");
                break;
            default:
                throw Fail(where, $"'{column.Field}' is a JSON {value.ValueKind}; a number was expected");
        }

        if (!double.IsFinite(result))
            throw Fail(where, $"'{column.Field}' value {result} is not finite");

        return result;
    }

    private object ToVarchar(HyperionColumn column, JsonElement value, string where)
    {
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True   => "true",
            JsonValueKind.False  => "false",
            _ => throw Fail(where, $"'{column.Field}' is a JSON {value.ValueKind}; a string was expected")
        };

        // ⚠ VARCHAR under SQL_Latin1_General_CP1 stores code page 1252. Any other character is
        // silently replaced ('?' or a best fit), which can make two names distinct here equal in
        // SQL - a TVP key collision or a mangled dims name. Refuse instead.
        if (!RoundTripsCp1252(text))
            throw Fail(where, $"'{column.Field}' value '{Snip(text)}' has characters VARCHAR (code page 1252) cannot store");

        if (column.Length > 0 && text.Length > column.Length)
            throw Fail(where,
                $"'{column.Field}' is {text.Length} characters, over its VARCHAR({column.Length}); it would be " +
                "truncated (name columns are VARCHAR(150), as dims.*.Name was)");

        return text;
    }

    private object ToInteger(HyperionColumn column, JsonElement value, string where,
        long min, long max, Func<long, object> narrow)
    {
        long result;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                if (!value.TryGetInt64(out result))
                {
                    // 2026.0 is an integer; 2026.5 is not (the legacy CAST(... AS INT) failed on it too).
                    var d = value.GetDouble();
                    if (Math.Floor(d) != d || d < long.MinValue || d > long.MaxValue)
                        throw Fail(where, $"'{column.Field}' value {value.GetRawText()} is not an integer");
                    result = (long)d;
                }
                break;
            case JsonValueKind.String:
                if (IsBlank(value)) return DBNull.Value;
                var text = value.GetString()!;
                if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
                {
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ||
                        Math.Floor(d) != d || d < long.MinValue || d > long.MaxValue)
                        throw Fail(where, $"'{column.Field}' value '{Snip(text)}' is not an integer");
                    result = (long)d;
                }
                break;
            default:
                throw Fail(where, $"'{column.Field}' is a JSON {value.ValueKind}; an integer was expected");
        }

        if (result < min || result > max)
            throw Fail(where, $"'{column.Field}' value {result} is outside the {column.SqlTypeText} range [{min}, {max}]");

        return narrow(result);
    }

    private static readonly Encoding Cp1252 = CreateCp1252();

    private static Encoding CreateCp1252()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    internal static bool RoundTripsCp1252(string text)
    {
        if (text.All(ch => ch < 0x80)) return true;   // plain ASCII always round-trips
        try
        {
            return Cp1252.GetString(Cp1252.GetBytes(text)) == text;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private HyperionContractException Fail(string where, string message) =>
        new($"{_table.Endpoint} {where}: {message}.");

    private static string Snip(string text) => text.Length <= 60 ? text : text[..60] + "…";
}
