using System.Data.SqlTypes;
using System.Globalization;
using System.Text.Json;

namespace DataLoader.GridStatusIO;

/// <summary>One converted row: values in the registry's (= the TVP's) column order.</summary>
internal sealed class GridStatusIORow
{
    public GridStatusIORow(object[] values) => Values = values;

    /// <summary>One value per registry column, <see cref="DBNull.Value"/> for NULL.</summary>
    public object[] Values { get; }
}

/// <summary>
/// The vendor's answer is structurally wrong — a value that cannot be stored faithfully, a
/// repeated key, a row outside the window, an unknown field. Always fails the unit; none of
/// these may drop or alter a row silently. Messages never carry the API key.
/// </summary>
internal sealed class GridStatusIOContractException : Exception
{
    public GridStatusIOContractException(string message) : base(message) { }
}

/// <summary>
/// Converts one JSON row into registry-ordered values (docs/design/GridStatusIO.md §4.4–4.5).
/// </summary>
internal sealed class GridStatusIORowBuilder
{
    private static readonly DateTime SqlDateTimeMin = new(1753, 1, 1);

    private readonly GridStatusIOTable _table;
    private readonly Dictionary<string, int> _byJsonName;
    private readonly int _reportDateIndex;
    private readonly int[] _keyIndexes;

    public GridStatusIORowBuilder(GridStatusIOTable table)
    {
        _table = table;
        _byJsonName = new Dictionary<string, int>(StringComparer.Ordinal);
        _reportDateIndex = -1;

        for (var i = 0; i < table.Columns.Length; i++)
        {
            var c = table.Columns[i];
            if (c.Source == GridStatusIOColumnSource.ReportDate) _reportDateIndex = i;
            else if (c.JsonName is not null) _byJsonName[c.JsonName] = i;
        }

        _keyIndexes = Enumerable.Range(0, table.Columns.Length).Where(i => table.Columns[i].IsKey).ToArray();
        TimeColumnIndex = Array.FindIndex(table.Columns, c => c.SqlName == table.TimeColumn);
    }

    /// <summary>Index of the dataset's time-index column.</summary>
    public int TimeColumnIndex { get; }

    /// <summary>Indexes of the primary-key columns, in registry order.</summary>
    public IReadOnlyList<int> KeyIndexes => _keyIndexes;

    /// <summary>
    /// Converts <paramref name="element"/>.
    /// </summary>
    /// <param name="reportDay">The unit's Central report day (stamps <c>ReportDate</c>).</param>
    /// <param name="failOnUnknown">Throw on a field the registry does not know.</param>
    /// <param name="unknownFields">Collects unknown field names when they are tolerated.</param>
    /// <param name="where">Location for error messages, e.g. "page 2 row 17".</param>
    public GridStatusIORow Build(
        JsonElement element, DateTime reportDay, bool failOnUnknown, ISet<string> unknownFields, string where,
        bool[]? present = null)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Fail(where, $"row is a JSON {element.ValueKind}, not an object");

        var values = new object[_table.Columns.Length];
        Array.Fill(values, DBNull.Value);

        foreach (var property in element.EnumerateObject())
        {
            if (!_byJsonName.TryGetValue(property.Name, out var index))
            {
                if (failOnUnknown)
                    throw Fail(where,
                        $"unknown field '{property.Name}' is not in the generated registry. The vendor " +
                        "added a column; re-run scripts\\Generate-GridStatusIOArmSchema.ps1 (or set " +
                        "FailOnUnknownColumns=false to tolerate it temporarily)");
                unknownFields.Add(property.Name);
                continue;
            }

            values[index] = Convert(_table.Columns[index], property.Value, where);
            if (present is not null) present[index] = true;   // present, even if JSON null
        }

        if (_reportDateIndex >= 0)
            values[_reportDateIndex] = GridStatusIOTime.ReportDateValue(reportDay);

        foreach (var k in _keyIndexes)
            if (values[k] is DBNull)
                throw Fail(where, $"key column '{_table.Columns[k].SqlName}' is null or missing");

        return new GridStatusIORow(values);
    }

    /// <summary>
    /// A comparable token of a row's primary key, normalised the way SQL Server will compare it.
    ///
    /// <para>
    /// ⚠ Two keys distinct in C# but EQUAL in SQL, landing in different merge batches, would let
    /// the second MERGE silently overwrite the first. The database collation is
    /// <c>SQL_Latin1_General_CP1_CI_AS</c> (case-insensitive; trailing spaces ignored by
    /// <c>=</c>) and <c>DATETIME</c> rounds to 1/300 s, so strings are upper-cased and
    /// right-trimmed of spaces, DATETIME values are rounded through <see cref="SqlDateTime"/>,
    /// and DATE values compared as dates.
    /// </para>
    /// </summary>
    public string KeyToken(GridStatusIORow row) =>
        string.Join("\u001F", _keyIndexes.Select(i => SqlComparable(_table.Columns[i], row.Values[i])));

    internal static string SqlComparable(GridStatusIOColumn column, object value) => value switch
    {
        DBNull => "<null>",
        string s => s.TrimEnd(' ').ToUpperInvariant(),
        DateTime dt when column.SqlType == GridStatusIOSqlType.Date => Format(dt.Date),
        DateTime dt => Format(new SqlDateTime(dt).Value),
        _ => Format(value)
    };

    internal static string Format(object value) => value switch
    {
        DBNull => "<null>",
        DateTime dt => dt.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    private object Convert(GridStatusIOColumn column, JsonElement value, string where)
    {
        if (value.ValueKind == JsonValueKind.Null) return DBNull.Value;

        if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            throw Fail(where, $"'{column.SqlName}' is a JSON {value.ValueKind}; a scalar was expected");

        return column.SqlType switch
        {
            GridStatusIOSqlType.DateTime => ToDateTime(column, value, where),
            GridStatusIOSqlType.Date     => ToDate(column, value, where),
            GridStatusIOSqlType.Float    => ToDouble(column, value, where),
            GridStatusIOSqlType.Varchar  => ToVarchar(column, value, where),
            GridStatusIOSqlType.Int      => ToInteger(column, value, where, int.MinValue, int.MaxValue, v => (int)v),
            GridStatusIOSqlType.SmallInt => ToInteger(column, value, where, short.MinValue, short.MaxValue, v => (short)v),
            GridStatusIOSqlType.TinyInt  => ToInteger(column, value, where, byte.MinValue, byte.MaxValue, v => (byte)v),
            _ => throw Fail(where, $"'{column.SqlName}' has unsupported type {column.SqlType}")
        };
    }

    private static bool IsBlank(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString());

    private DateTimeOffset ParseOffset(GridStatusIOColumn column, JsonElement value, string where)
    {
        if (value.ValueKind != JsonValueKind.String)
            throw Fail(where, $"'{column.SqlName}' is a JSON {value.ValueKind}; an ISO date/time string was expected");

        var text = value.GetString()!;
        try
        {
            // AssumeUniversal: a value with no offset is UTC, never machine-local time.
            return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        }
        catch (FormatException)
        {
            throw Fail(where, $"'{column.SqlName}' value '{Snip(text)}' is not a date/time");
        }
    }

    private object ToDateTime(GridStatusIOColumn column, JsonElement value, string where)
    {
        if (IsBlank(value)) return DBNull.Value;
        var dto = ParseOffset(column, value, where);

        // *_local: the market wall clock with the offset dropped (what dbo stored).
        // Everything else: the UTC instant.
        var stored = column.IsLocalWallClock
            ? DateTime.SpecifyKind(dto.DateTime, DateTimeKind.Unspecified)
            : DateTime.SpecifyKind(dto.UtcDateTime, DateTimeKind.Unspecified);

        if (stored < SqlDateTimeMin)
            throw Fail(where, $"'{column.SqlName}' value {stored:yyyy-MM-dd} is before DATETIME's 1753-01-01 floor");

        return stored;
    }

    private object ToDate(GridStatusIOColumn column, JsonElement value, string where)
    {
        if (IsBlank(value)) return DBNull.Value;
        return DateTime.SpecifyKind(ParseOffset(column, value, where).Date, DateTimeKind.Unspecified);
    }

    private object ToDouble(GridStatusIOColumn column, JsonElement value, string where)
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
                    throw Fail(where, $"'{column.SqlName}' value '{Snip(text)}' is not a number");
                break;
            default:
                throw Fail(where, $"'{column.SqlName}' is a JSON {value.ValueKind}; a number was expected");
        }

        // SQL FLOAT has no NaN/Infinity; the TVP would reject the whole batch.
        if (!double.IsFinite(result))
            throw Fail(where, $"'{column.SqlName}' value {result} is not finite");

        return result;
    }

    private object ToVarchar(GridStatusIOColumn column, JsonElement value, string where)
    {
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            // Numbers keep the vendor's own invariant rendering (GetRawText), never a
            // culture-formatted double.
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True   => "true",
            JsonValueKind.False  => "false",
            _ => throw Fail(where, $"'{column.SqlName}' is a JSON {value.ValueKind}; a string was expected")
        };

        if (column.Length > 0 && text.Length > column.Length)
            throw Fail(where,
                $"'{column.SqlName}' is {text.Length} characters, over its VARCHAR({column.Length}); " +
                "it would be truncated. Widen the column via the generator");

        return text;
    }

    private object ToInteger(GridStatusIOColumn column, JsonElement value, string where,
        long min, long max, Func<long, object> narrow)
    {
        long result;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                if (!value.TryGetInt64(out result))
                {
                    // 2026.0 is an integer; 2026.5 is not.
                    var d = value.GetDouble();
                    if (Math.Floor(d) != d || d < long.MinValue || d > long.MaxValue)
                        throw Fail(where, $"'{column.SqlName}' value {value.GetRawText()} is not an integer");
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
                        throw Fail(where, $"'{column.SqlName}' value '{Snip(text)}' is not an integer");
                    result = (long)d;
                }
                break;
            default:
                throw Fail(where, $"'{column.SqlName}' is a JSON {value.ValueKind}; an integer was expected");
        }

        if (result < min || result > max)
            throw Fail(where,
                $"'{column.SqlName}' value {result} is outside the {column.SqlTypeText} range [{min}, {max}]");

        return narrow(result);
    }

    private GridStatusIOContractException Fail(string where, string message) =>
        new($"{_table.Dataset} {where}: {message}.");

    private static string Snip(string text) => text.Length <= 60 ? text : text[..60] + "…";
}
