using System.Text;
using System.Text.Json;

namespace DataLoader.ERCOT;

/// <summary>One JSON array element of a data row: its token kind and its raw text (numbers keep their text).</summary>
internal readonly record struct ErcotCell(JsonTokenType Kind, string? Text)
{
    public bool IsNull => Kind == JsonTokenType.Null;

    public override string ToString() => Kind switch
    {
        JsonTokenType.Null => "null",
        JsonTokenType.True => "true",
        JsonTokenType.False => "false",
        _ => Text ?? string.Empty
    };
}

/// <summary>One <c>fields[]</c> entry as served.</summary>
internal sealed record ErcotServedField(string Name, string DataType, bool HasRange);

/// <summary>The body is not the data-endpoint envelope (truncated, not JSON, wrong order): transient or contract.</summary>
internal sealed class ErcotEnvelopeException : Exception
{
    public ErcotEnvelopeException(string message, bool transient) : base(message) => Transient = transient;

    /// <summary>True for an empty / non-JSON body (retried); false for a contract fault.</summary>
    public bool Transient { get; }
}

/// <summary>
/// The data-endpoint envelope read by a <see cref="Utf8JsonReader"/> (design §7.2): <c>_meta</c> and
/// <c>fields</c> are parsed up front, then the <c>data</c> rows are streamed in batches with no DOM, so
/// memory is the (already buffered) body plus one batch. <c>data</c> before <c>fields</c> (or before
/// <c>_meta</c>) fails: it was never observed (§13a item 22) and the rows could not be mapped by name.
/// Rows are positional arrays in <c>fields[]</c> order (API §1.4); callers map them BY NAME.
/// </summary>
internal sealed class ErcotEnvelope
{
    private readonly byte[] _body;
    private JsonReaderState _state;
    private int _offset;
    private bool _ended;

    private ErcotEnvelope(byte[] body) => _body = body;

    public long TotalRecords { get; private set; } = -1;
    public long PageSize { get; private set; } = -1;
    public long TotalPages { get; private set; } = -1;
    public long CurrentPage { get; private set; } = -1;

    /// <summary><c>_meta.query.parameters</c>: name → echoed value text (strings unquoted, others raw).</summary>
    public IReadOnlyDictionary<string, string> Parameters { get; private set; } = new Dictionary<string, string>();

    public IReadOnlyList<ErcotServedField> Fields { get; private set; } = Array.Empty<ErcotServedField>();

    /// <summary>Rows streamed so far.</summary>
    public long RowsRead { get; private set; }

    public bool Ended => _ended;

    public static ErcotEnvelope Open(byte[] body)
    {
        if (body.Length == 0 || body.AsSpan().Trim(" \t\r\n"u8).Length == 0)
            throw new ErcotEnvelopeException("an empty body", transient: true);

        var envelope = new ErcotEnvelope(body);
        try
        {
            envelope.ReadHeader();
        }
        catch (JsonException ex)
        {
            throw new ErcotEnvelopeException($"a body that is not the JSON envelope ({ex.Message})", transient: true);
        }

        return envelope;
    }

    private void ReadHeader()
    {
        var reader = new Utf8JsonReader(_body, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new ErcotEnvelopeException("a body that is not a JSON object", transient: true);

        var sawMeta = false;
        var sawFields = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new ErcotEnvelopeException("a malformed envelope", transient: false);

            var name = reader.GetString();
            switch (name)
            {
                case "_meta":
                    ReadMeta(ref reader);
                    sawMeta = true;
                    break;
                case "fields":
                    Fields = ReadFields(ref reader);
                    sawFields = true;
                    break;
                case "data":
                    if (!sawMeta || !sawFields)
                        throw new ErcotEnvelopeException(
                            "'data' precedes '_meta' or 'fields' in the envelope; rows cannot be mapped by name (§7.2)", transient: false);
                    if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                        throw new ErcotEnvelopeException("'data' is not an array", transient: false);
                    _state = reader.CurrentState;
                    _offset = (int)reader.BytesConsumed;
                    return;
                default:
                    reader.Skip();
                    break;
            }
        }

        throw new ErcotEnvelopeException("the envelope has no 'data' array", transient: false);
    }

    private void ReadMeta(ref Utf8JsonReader reader)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new ErcotEnvelopeException("'_meta' is not an object", transient: false);

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            reader.Read();
            switch (name)
            {
                case "totalRecords": TotalRecords = reader.TokenType == JsonTokenType.Number ? reader.GetInt64() : -1; break;
                case "pageSize": PageSize = reader.TokenType == JsonTokenType.Number ? reader.GetInt64() : -1; break;
                case "totalPages": TotalPages = reader.TokenType == JsonTokenType.Number ? reader.GetInt64() : -1; break;
                case "currentPage": CurrentPage = reader.TokenType == JsonTokenType.Number ? reader.GetInt64() : -1; break;
                case "query" when reader.TokenType == JsonTokenType.StartObject:
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        var q = reader.GetString();
                        reader.Read();
                        if (q == "parameters" && reader.TokenType == JsonTokenType.StartObject)
                        {
                            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
                            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                            {
                                var key = reader.GetString()!;
                                reader.Read();
                                parameters[key] = reader.TokenType switch
                                {
                                    JsonTokenType.String => reader.GetString() ?? string.Empty,
                                    JsonTokenType.Number => Encoding.UTF8.GetString(reader.ValueSpan),
                                    JsonTokenType.True => "true",
                                    JsonTokenType.False => "false",
                                    JsonTokenType.Null => "null",
                                    _ => SkipAndMark(ref reader)
                                };
                            }

                            Parameters = parameters;
                        }
                        else
                        {
                            reader.Skip();
                        }
                    }

                    break;
                default:
                    reader.Skip();
                    break;
            }
        }
    }

    private static string SkipAndMark(ref Utf8JsonReader reader)
    {
        reader.Skip();
        return "(structured)";
    }

    private static IReadOnlyList<ErcotServedField> ReadFields(ref Utf8JsonReader reader)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw new ErcotEnvelopeException("'fields' is not an array", transient: false);

        var list = new List<ErcotServedField>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new ErcotEnvelopeException("a 'fields' entry is not an object", transient: false);

            string? name = null, type = null;
            var hasRange = false;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var p = reader.GetString();
                reader.Read();
                switch (p)
                {
                    case "name" when reader.TokenType == JsonTokenType.String: name = reader.GetString(); break;
                    case "dataType" when reader.TokenType == JsonTokenType.String: type = reader.GetString(); break;
                    case "hasRange": hasRange = reader.TokenType == JsonTokenType.True; break;
                    default: reader.Skip(); break;
                }
            }

            if (string.IsNullOrEmpty(name))
                throw new ErcotEnvelopeException("a 'fields' entry has no name", transient: false);
            list.Add(new ErcotServedField(name, type ?? string.Empty, hasRange));
        }

        return list;
    }

    /// <summary>
    /// Streams up to <paramref name="max"/> rows into <paramref name="into"/> (cleared first); returns
    /// the count, 0 once the array has ended. Each row must have exactly one cell per field.
    /// </summary>
    public int ReadRows(int max, List<ErcotCell[]> into)
    {
        into.Clear();
        if (_ended) return 0;

        var width = Fields.Count;
        var reader = new Utf8JsonReader(_body.AsSpan(_offset), isFinalBlock: true, _state);
        try
        {
            while (into.Count < max && reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    _ended = true;
                    break;
                }

                if (reader.TokenType != JsonTokenType.StartArray)
                    throw new ErcotEnvelopeException("a 'data' row is not an array", transient: false);

                var cells = new ErcotCell[width];
                var i = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (i >= width)
                        throw new ErcotEnvelopeException($"a 'data' row has more than the {width} cells 'fields' declares", transient: false);
                    cells[i++] = reader.TokenType switch
                    {
                        JsonTokenType.String => new ErcotCell(JsonTokenType.String, reader.GetString()),
                        JsonTokenType.Number => new ErcotCell(JsonTokenType.Number, Encoding.UTF8.GetString(reader.ValueSpan)),
                        JsonTokenType.True => new ErcotCell(JsonTokenType.True, null),
                        JsonTokenType.False => new ErcotCell(JsonTokenType.False, null),
                        JsonTokenType.Null => new ErcotCell(JsonTokenType.Null, null),
                        _ => throw new ErcotEnvelopeException("a 'data' cell is not a primitive", transient: false)
                    };
                }

                if (i != width)
                    throw new ErcotEnvelopeException($"a 'data' row has {i} cells but 'fields' declares {width}", transient: false);
                into.Add(cells);
            }
        }
        catch (JsonException ex)
        {
            // Mid-stream: rows are already staged, so nothing re-requests it here. The unit fails (its stage
            // is discarded) and the next run retries it; only an empty or non-JSON body at Open() is
            // re-requested in place.
            throw new ErcotEnvelopeException($"the 'data' array is truncated or malformed ({ex.Message})", transient: false);
        }

        _state = reader.CurrentState;
        _offset += (int)reader.BytesConsumed;
        RowsRead += into.Count;
        return into.Count;
    }
}

/// <summary>Maps a row's cells BY NAME (§7.2, D9): <c>fields[]</c> order is never assumed.</summary>
internal sealed class ErcotRowMap
{
    private readonly Dictionary<string, int> _index;

    public ErcotRowMap(IReadOnlyList<ErcotServedField> fields)
    {
        _index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < fields.Count; i++) _index[fields[i].Name] = i;
    }

    public int this[string name] =>
        _index.TryGetValue(name, out var i) ? i : throw new ErcotUnitException($"field '{name}' is not in the response's fields[].");

    public bool Has(string name) => _index.ContainsKey(name);

    /// <summary>
    /// A cell's text (a JSON string or number), or null for a JSON null. A JSON true/false where a text or
    /// number is expected is a contract change and throws (it must never become a silent NULL, §7.3).
    /// </summary>
    public static string? Text(ErcotCell[] row, int i) => row[i].Kind switch
    {
        JsonTokenType.Null => null,
        JsonTokenType.True or JsonTokenType.False =>
            throw new ErcotParseException($"a JSON {row[i]} where a text or number was expected (cell {i})."),
        _ => row[i].Text
    };

    public static bool Bool(ErcotCell[] row, int i, string what) =>
        row[i].Kind switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            _ => throw new ErcotParseException($"{what}: '{row[i]}' is not a JSON boolean.")
        };
}
