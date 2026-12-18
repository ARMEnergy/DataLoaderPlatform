using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;

namespace DataLoader.Eurostat;

/// <summary>
/// The body is well-formed JSON but not the JSON-stat shape this loader can decode (a type, a form
/// or a property it cannot read). Deterministic: the unit fails and is NOT re-requested in the run.
/// Malformed JSON surfaces as <see cref="JsonException"/> instead, which the reader treats as a
/// maintenance page (re-requested, then a run stop).
/// </summary>
internal sealed class JsonStatFormatException : Exception
{
    public JsonStatFormatException(string message) : base(message) { }
}

/// <summary>One <c>extension.annotation[]</c> entry: <c>{type, title}</c> or <c>{type, date}</c>.</summary>
internal sealed record JsonStatAnnotation(string Type, string? Title, string? Date);

/// <summary>One dimension as published, before validation: its category index and labels.</summary>
internal sealed class JsonStatDimension
{
    public required string Id { get; init; }

    /// <summary>(code, position) pairs from <c>category.index</c> (object form), or position order (array form).</summary>
    public required IReadOnlyList<KeyValuePair<string, long>> Index { get; init; }

    /// <summary><c>category.label</c>: code → text.</summary>
    public required IReadOnlyDictionary<string, string?> Labels { get; init; }
}

/// <summary>Everything pass 1 reads: every root property except the cells in <c>value</c> (design §7.3).</summary>
internal sealed class JsonStatStructure
{
    public string? Class { get; set; }
    public string? Label { get; set; }
    public string? Updated { get; set; }
    public IReadOnlyList<string>? Ids { get; set; }
    public IReadOnlyList<long>? Sizes { get; set; }
    public Dictionary<string, JsonStatDimension> Dimensions { get; } = new(StringComparer.Ordinal);

    /// <summary>The FIRST annotation of each type; see <see cref="DuplicateAnnotationTypes"/>.</summary>
    public Dictionary<string, JsonStatAnnotation> Annotations { get; set; } = new(StringComparer.Ordinal);

    public List<string> DuplicateAnnotationTypes { get; } = new();

    /// <summary><c>extension.id</c>: the upper-case dataflow id (<c>NRG_CB_GASM</c>).</summary>
    public string? DatasetId { get; set; }

    /// <summary><c>extension.datastructure.version</c> (<c>211.0</c>).</summary>
    public string? DsdVersion { get; set; }

    /// <summary><c>extension.status.label</c>: status string → text.</summary>
    public Dictionary<string, string> StatusLabels { get; } = new(StringComparer.Ordinal);

    /// <summary>Root <c>status</c>: flat index → status string. A few thousand entries.</summary>
    public Dictionary<long, string> Status { get; } = new();

    /// <summary>Set when <c>status</c> has a form this loader does not decode (e.g. one string for every cell).</summary>
    public string? StatusProblem { get; set; }

    public bool HasValue { get; set; }
    public JsonTokenType ValueToken { get; set; }

    /// <summary>A root <c>error</c> (an error delivered under HTTP 200).</summary>
    public EurostatVendorError? Error { get; set; }
}

/// <summary>One cell from <c>value</c>: its flat index and its value, parsed as <c>decimal</c> from the JSON text.</summary>
internal readonly record struct JsonStatCell(long Index, decimal Value);

/// <summary>
/// JSON-stat 2.0 decoding in two <see cref="Utf8JsonReader"/> passes over the buffered body (design
/// §3.3, §7.3). Pass 1 (<see cref="ReadStructure"/>) reads the root properties in ANY order and skips
/// <c>value</c>; pass 2 (<see cref="JsonStatCellReader"/>) streams <c>value</c> in batches. Memory is
/// one body plus one batch; the ~2.7M cells of ti/te are never all materialised.
/// </summary>
internal static class JsonStatDecoder
{
    private static readonly JsonReaderOptions Options = new() { MaxDepth = 64, CommentHandling = JsonCommentHandling.Disallow };

    internal static JsonReaderOptions ReaderOptions => Options;

    /// <summary>Pass 1. Throws <see cref="JsonException"/> on malformed JSON, <see cref="JsonStatFormatException"/> on an unreadable shape.</summary>
    public static JsonStatStructure ReadStructure(ReadOnlyMemory<byte> body)
    {
        var reader = new Utf8JsonReader(EurostatHttp.TrimBom(body).Span, Options);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("The body's root is not a JSON object.");

        var structure = new JsonStatStructure();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        while (true)
        {
            if (!reader.Read()) throw new JsonException("The body ended inside the root object.");
            if (reader.TokenType == JsonTokenType.EndObject) break;

            var name = reader.GetString()!;
            if (!reader.Read()) throw new JsonException($"The body ended at root property '{name}'.");
            if (!seen.Add(name)) throw new JsonStatFormatException($"root property '{name}' appears twice");

            switch (name)
            {
                case "class":
                    structure.Class = ReadString(ref reader, name);
                    break;
                case "label":
                    structure.Label = ReadString(ref reader, name);
                    break;
                case "updated":
                    structure.Updated = ReadString(ref reader, name);
                    break;
                case "id":
                    structure.Ids = ReadStringArray(ref reader, name);
                    break;
                case "size":
                    structure.Sizes = ReadLongArray(ref reader, name);
                    break;
                case "value":
                    structure.HasValue = true;
                    structure.ValueToken = reader.TokenType;
                    reader.Skip();
                    break;
                case "status":
                    ReadStatus(ref reader, structure);
                    break;
                case "dimension":
                    using (var doc = JsonDocument.ParseValue(ref reader))
                        ReadDimensions(doc.RootElement, structure);
                    break;
                case "extension":
                    using (var doc = JsonDocument.ParseValue(ref reader))
                        ReadExtension(doc.RootElement, structure);
                    break;
                case "error":
                    using (var doc = JsonDocument.ParseValue(ref reader))
                        structure.Error = EurostatHttp.ReadError(doc.RootElement);
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        // Anything but whitespace after the root object is malformed (Read throws on it).
        if (reader.Read()) throw new JsonException("Content follows the root object.");
        return structure;
    }

    /// <summary>
    /// <c>extension.annotation[]</c> by type (first occurrence wins). Shared with the fallback probe.
    /// <paramref name="duplicates"/> receives the read types that occur more than once.
    /// </summary>
    public static Dictionary<string, JsonStatAnnotation> ReadAnnotations(JsonElement extension, ICollection<string>? duplicates = null)
    {
        var result = new Dictionary<string, JsonStatAnnotation>(StringComparer.Ordinal);
        if (extension.ValueKind != JsonValueKind.Object ||
            !extension.TryGetProperty("annotation", out var annotations) || annotations.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var entry in annotations.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var type = StringProperty(entry, "type");
            if (type is null) continue;

            var annotation = new JsonStatAnnotation(type, StringProperty(entry, "title"), StringProperty(entry, "date"));
            if (!result.TryAdd(type, annotation) && EurostatDataflowParser.ReadTypes.Contains(type))
                duplicates?.Add(type);
        }

        return result;
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? ReadString(ref Utf8JsonReader reader, string name) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.Null => null,
        _ => throw new JsonStatFormatException($"root '{name}' is a {reader.TokenType}, not a string")
    };

    private static List<string> ReadStringArray(ref Utf8JsonReader reader, string name)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonStatFormatException($"root '{name}' is a {reader.TokenType}, not an array");

        var list = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonStatFormatException($"root '{name}' holds a {reader.TokenType}, not a string");
            list.Add(reader.GetString()!);
        }
        return list;
    }

    private static List<long> ReadLongArray(ref Utf8JsonReader reader, string name)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonStatFormatException($"root '{name}' is a {reader.TokenType}, not an array");

        var list = new List<long>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var n))
                throw new JsonStatFormatException($"root '{name}' holds a value that is not an integer");
            list.Add(n);
        }
        return list;
    }

    /// <summary>Root <c>status</c>: object (index → string) or array (by position). One string for all cells is not decoded.</summary>
    private static void ReadStatus(ref Utf8JsonReader reader, JsonStatStructure structure)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return;

            case JsonTokenType.StartObject:
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var index = ReadIndexProperty(ref reader, "status");
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Null) continue;
                    if (reader.TokenType != JsonTokenType.String)
                        throw new JsonStatFormatException($"status[{index}] is a {reader.TokenType}, not a string");
                    if (!structure.Status.TryAdd(index, reader.GetString()!))
                        throw new JsonStatFormatException($"status[{index}] appears twice");
                }
                return;

            case JsonTokenType.StartArray:
                long position = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType == JsonTokenType.String)
                        structure.Status[position] = reader.GetString()!;
                    else if (reader.TokenType != JsonTokenType.Null)
                        throw new JsonStatFormatException($"status[{position}] is a {reader.TokenType}, not a string");
                    position++;
                }
                return;

            default:
                structure.StatusProblem = $"root 'status' is a {reader.TokenType}; only the object and array forms are decoded";
                reader.Skip();
                return;
        }
    }

    /// <summary>A flat index written as a property name (<c>"194432"</c>).</summary>
    internal static long ReadIndexProperty(ref Utf8JsonReader reader, string what)
    {
        if (reader.TokenType != JsonTokenType.PropertyName)
            throw new JsonStatFormatException($"'{what}' holds a {reader.TokenType} where a flat index was expected");

        long index;
        if (reader.ValueIsEscaped)
        {
            var text = reader.GetString();
            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out index))
                throw new JsonStatFormatException($"'{what}' has a key '{EurostatHttp.Quote(text)}' that is not a flat index");
        }
        else if (!Utf8Parser.TryParse(reader.ValueSpan, out index, out var consumed) || consumed != reader.ValueSpan.Length)
        {
            throw new JsonStatFormatException($"'{what}' has a key '{EurostatHttp.Quote(reader.GetString())}' that is not a flat index");
        }

        if (index < 0) throw new JsonStatFormatException($"'{what}' has a negative flat index {index}");
        return index;
    }

    private static void ReadDimensions(JsonElement dimensions, JsonStatStructure structure)
    {
        if (dimensions.ValueKind != JsonValueKind.Object)
            throw new JsonStatFormatException("root 'dimension' is not an object");

        foreach (var dimension in dimensions.EnumerateObject())
        {
            if (dimension.Value.ValueKind != JsonValueKind.Object ||
                !dimension.Value.TryGetProperty("category", out var category) || category.ValueKind != JsonValueKind.Object)
                throw new JsonStatFormatException($"dimension '{dimension.Name}' has no 'category' object");

            var labels = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (category.TryGetProperty("label", out var labelElement))
            {
                if (labelElement.ValueKind != JsonValueKind.Object)
                    throw new JsonStatFormatException($"dimension '{dimension.Name}': category.label is not an object");
                foreach (var label in labelElement.EnumerateObject())
                    labels[label.Name] = label.Value.ValueKind == JsonValueKind.String ? label.Value.GetString() : null;
            }

            var index = new List<KeyValuePair<string, long>>();
            if (category.TryGetProperty("index", out var indexElement))
            {
                switch (indexElement.ValueKind)
                {
                    case JsonValueKind.Object:
                        foreach (var entry in indexElement.EnumerateObject())
                        {
                            if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetInt64(out var position))
                                throw new JsonStatFormatException(
                                    $"dimension '{dimension.Name}': category.index['{entry.Name}'] is not an integer");
                            index.Add(KeyValuePair.Create(entry.Name, position));
                        }
                        break;

                    case JsonValueKind.Array:
                        long p = 0;
                        foreach (var entry in indexElement.EnumerateArray())
                        {
                            if (entry.ValueKind != JsonValueKind.String)
                                throw new JsonStatFormatException(
                                    $"dimension '{dimension.Name}': category.index[{p}] is not a string");
                            index.Add(KeyValuePair.Create(entry.GetString()!, p++));
                        }
                        break;

                    default:
                        throw new JsonStatFormatException($"dimension '{dimension.Name}': category.index is neither an object nor an array");
                }
            }
            else if (labels.Count == 1)
            {
                // JSON-stat allows omitting the index of a single-category dimension.
                index.Add(KeyValuePair.Create(labels.Keys.First(), 0L));
            }
            else
            {
                throw new JsonStatFormatException($"dimension '{dimension.Name}' has no category.index");
            }

            structure.Dimensions[dimension.Name] = new JsonStatDimension { Id = dimension.Name, Index = index, Labels = labels };
        }
    }

    private static void ReadExtension(JsonElement extension, JsonStatStructure structure)
    {
        if (extension.ValueKind != JsonValueKind.Object) return;

        structure.DatasetId = StringProperty(extension, "id");

        if (extension.TryGetProperty("datastructure", out var dsd) && dsd.ValueKind == JsonValueKind.Object)
            structure.DsdVersion = StringProperty(dsd, "version");

        structure.Annotations = ReadAnnotations(extension, structure.DuplicateAnnotationTypes);

        if (extension.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object &&
            status.TryGetProperty("label", out var labels) && labels.ValueKind == JsonValueKind.Object)
        {
            foreach (var label in labels.EnumerateObject())
                if (label.Value.ValueKind == JsonValueKind.String)
                    structure.StatusLabels[label.Name] = label.Value.GetString()!;
        }
    }
}

/// <summary>
/// Pass 2 (design §7.3): streams the cells of <c>value</c> in batches. The reader's state is saved
/// between batches, so the caller can await a stage call between them (a <see cref="Utf8JsonReader"/>
/// cannot live across an <c>await</c>).
///
/// <para><c>value</c> may be an object (<c>"flatIndex": number</c>, what Eurostat sends) or an array
/// (position = flat index). A <c>null</c> is an absent cell in either form: no row from <c>value</c>,
/// and a status-only row if <c>status</c> has an entry for it. Values are read with
/// <see cref="Utf8JsonReader.TryGetDecimal"/> from the JSON text, never through <c>double</c>.</para>
/// </summary>
internal sealed class JsonStatCellReader
{
    private readonly ReadOnlyMemory<byte> _body;
    private readonly bool _isArray;
    private JsonReaderState _state;
    private int _offset;
    private long _nextArrayIndex;
    private bool _done;

    public JsonStatCellReader(ReadOnlyMemory<byte> body)
    {
        _body = EurostatHttp.TrimBom(body);
        var reader = new Utf8JsonReader(_body.Span, JsonStatDecoder.ReaderOptions);

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("The body's root is not a JSON object.");

        while (true)
        {
            if (!reader.Read()) throw new JsonException("The body ended inside the root object.");
            if (reader.TokenType == JsonTokenType.EndObject)
                throw new JsonStatFormatException("the body has no 'value'");

            var isValue = reader.ValueTextEquals("value"u8);
            if (!reader.Read()) throw new JsonException("The body ended at a root property.");

            if (!isValue)
            {
                reader.Skip();
                continue;
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    _isArray = false;
                    break;
                case JsonTokenType.StartArray:
                    _isArray = true;
                    break;
                case JsonTokenType.Null:
                    _done = true;
                    break;
                default:
                    throw new JsonStatFormatException($"'value' is a {reader.TokenType}, neither an object nor an array");
            }
            break;
        }

        _state = reader.CurrentState;
        _offset = (int)reader.BytesConsumed;
    }

    /// <summary>Fills <paramref name="buffer"/> with the next cells; returns how many. 0 means <c>value</c> is exhausted.</summary>
    public int Read(Span<JsonStatCell> buffer)
    {
        if (_done || buffer.IsEmpty) return 0;

        var reader = new Utf8JsonReader(_body.Span[_offset..], isFinalBlock: true, _state);
        var n = 0;

        while (n < buffer.Length)
        {
            if (!reader.Read()) throw new JsonException("The body ended inside 'value'.");
            if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
            {
                _done = true;
                break;
            }

            long index;
            if (_isArray)
            {
                index = _nextArrayIndex++;
            }
            else
            {
                index = JsonStatDecoder.ReadIndexProperty(ref reader, "value");
                if (!reader.Read()) throw new JsonException("The body ended inside 'value'.");
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.Null:
                    continue;

                case JsonTokenType.Number:
                    if (!reader.TryGetDecimal(out var value))
                        throw new JsonStatFormatException(
                            $"value[{index}] = {EurostatHttp.Quote(System.Text.Encoding.UTF8.GetString(reader.ValueSpan))} does not fit a decimal");
                    buffer[n++] = new JsonStatCell(index, value);
                    break;

                default:
                    throw new JsonStatFormatException($"value[{index}] is a {reader.TokenType}, not a number");
            }
        }

        _offset += (int)reader.BytesConsumed;
        _state = reader.CurrentState;
        return n;
    }
}
