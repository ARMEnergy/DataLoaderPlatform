using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DataLoader.SoCalGas;

/// <summary>A number token of the object-literal grammar, kept as its source text.</summary>
internal sealed record JsNumber(string Raw);

/// <summary>An object of the object-literal grammar: members in source order, keys unique.</summary>
internal sealed class JsObject
{
    private readonly Dictionary<string, object> _members = new(StringComparer.Ordinal);

    public List<string> Keys { get; } = new();

    public object? this[string key] => _members.GetValueOrDefault(key);

    public bool Add(string key, object value)
    {
        if (!_members.TryAdd(key, value)) return false;
        Keys.Add(key);
        return true;
    }
}

/// <summary>
/// A STRICT tokenizer for the grammar of the ledger's <c>maintData.capacity['N']={…};</c> script blocks
/// (design §7.3): objects with bare-identifier or single-quoted keys, arrays, single-quoted strings with
/// JavaScript escapes decoded (tabs, <c>\n</c> and trailing spaces kept), integer/decimal numbers, and the
/// trailing commas the vendor emits. Anything else (double-quoted strings, comments, expressions, a raw line
/// break inside a string, an unknown escape, a duplicate key) throws <see cref="SoCalGasFormatException"/>.
/// </summary>
internal static class MaintDataParser
{
    private static readonly Regex BlockStart = new(@"maintData\.capacity\[\s*'(\d+)'\s*\]\s*=", RegexOptions.CultureInvariant);

    /// <summary>Every <c>maintData.capacity['N']=</c> block of the page, by point number. A repeated point fails.</summary>
    public static Dictionary<int, JsObject> ParseBlocks(string html)
    {
        var blocks = new Dictionary<int, JsObject>();
        foreach (Match m in BlockStart.Matches(html))
        {
            var point = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var pos = m.Index + m.Length;
            object value;
            try
            {
                value = ParseValue(html, ref pos);
            }
            catch (SoCalGasFormatException ex)
            {
                throw new SoCalGasFormatException($"maintData block for point {point}: {ex.Message}");
            }

            if (value is not JsObject obj)
                throw new SoCalGasFormatException($"maintData block for point {point} is not an object");

            SkipWhitespace(html, ref pos);
            if (pos >= html.Length || html[pos] != ';')
                throw new SoCalGasFormatException($"maintData block for point {point} is not terminated by ';'");

            if (!blocks.TryAdd(point, obj))
                throw new SoCalGasFormatException($"maintData holds point {point} twice");
        }

        return blocks;
    }

    /// <summary>Parses one value at <paramref name="pos"/> (after leading whitespace) and advances past it.</summary>
    public static object ParseValue(string s, ref int pos)
    {
        SkipWhitespace(s, ref pos);
        if (pos >= s.Length) throw Fail(s, pos, "unexpected end of script");

        return s[pos] switch
        {
            '{' => ParseObject(s, ref pos),
            '[' => ParseArray(s, ref pos),
            '\'' => ParseString(s, ref pos),
            '-' or (>= '0' and <= '9') => ParseNumber(s, ref pos),
            _ => throw Fail(s, pos, $"unexpected character '{s[pos]}'")
        };
    }

    private static JsObject ParseObject(string s, ref int pos)
    {
        var obj = new JsObject();
        pos++; // {
        while (true)
        {
            SkipWhitespace(s, ref pos);
            if (pos >= s.Length) throw Fail(s, pos, "unterminated object");
            if (s[pos] == '}') { pos++; return obj; }

            string key;
            if (s[pos] == '\'') key = ParseString(s, ref pos);
            else if (IsIdentStart(s[pos])) key = ParseIdentifier(s, ref pos);
            else throw Fail(s, pos, $"unexpected character '{s[pos]}' where a key was expected");

            SkipWhitespace(s, ref pos);
            if (pos >= s.Length || s[pos] != ':') throw Fail(s, pos, $"':' expected after key '{key}'");
            pos++;

            var value = ParseValue(s, ref pos);
            if (!obj.Add(key, value)) throw Fail(s, pos, $"duplicate key '{key}'");

            SkipWhitespace(s, ref pos);
            if (pos >= s.Length) throw Fail(s, pos, "unterminated object");
            if (s[pos] == ',') { pos++; continue; }
            if (s[pos] == '}') { pos++; return obj; }
            throw Fail(s, pos, $"',' or '}}' expected, found '{s[pos]}'");
        }
    }

    private static List<object> ParseArray(string s, ref int pos)
    {
        var list = new List<object>();
        pos++; // [
        while (true)
        {
            SkipWhitespace(s, ref pos);
            if (pos >= s.Length) throw Fail(s, pos, "unterminated array");
            if (s[pos] == ']') { pos++; return list; }

            list.Add(ParseValue(s, ref pos));

            SkipWhitespace(s, ref pos);
            if (pos >= s.Length) throw Fail(s, pos, "unterminated array");
            if (s[pos] == ',') { pos++; continue; }
            if (s[pos] == ']') { pos++; return list; }
            throw Fail(s, pos, $"',' or ']' expected, found '{s[pos]}'");
        }
    }

    private static string ParseString(string s, ref int pos)
    {
        var sb = new StringBuilder();
        pos++; // opening quote
        while (true)
        {
            if (pos >= s.Length) throw Fail(s, pos, "unterminated string");
            var c = s[pos++];
            if (c == '\'') return sb.ToString();
            if (c is '\r' or '\n') throw Fail(s, pos, "raw line break inside a string");
            if (c != '\\') { sb.Append(c); continue; }

            if (pos >= s.Length) throw Fail(s, pos, "unterminated escape");
            var e = s[pos++];
            switch (e)
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'v': sb.Append('\v'); break;
                case '0': sb.Append('\0'); break;
                case '\'': sb.Append('\''); break;
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'x': sb.Append(Hex(s, ref pos, 2)); break;
                case 'u': sb.Append(Hex(s, ref pos, 4)); break;
                default: throw Fail(s, pos, $"unknown escape '\\{e}'");
            }
        }
    }

    private static char Hex(string s, ref int pos, int digits)
    {
        if (pos + digits > s.Length ||
            !int.TryParse(s.AsSpan(pos, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
            throw Fail(s, pos, "bad hexadecimal escape");
        pos += digits;
        return (char)code;
    }

    private static JsNumber ParseNumber(string s, ref int pos)
    {
        var start = pos;
        if (s[pos] == '-') pos++;
        var digits = pos;
        while (pos < s.Length && char.IsAsciiDigit(s[pos])) pos++;
        if (pos == digits) throw Fail(s, pos, "a number has no digits");
        if (pos < s.Length && s[pos] == '.')
        {
            pos++;
            var frac = pos;
            while (pos < s.Length && char.IsAsciiDigit(s[pos])) pos++;
            if (pos == frac) throw Fail(s, pos, "a number has no digits after '.'");
        }

        return new JsNumber(s[start..pos]);
    }

    private static string ParseIdentifier(string s, ref int pos)
    {
        var start = pos;
        pos++;
        while (pos < s.Length && (char.IsAsciiLetterOrDigit(s[pos]) || s[pos] is '_' or '$')) pos++;
        return s[start..pos];
    }

    private static bool IsIdentStart(char c) => char.IsAsciiLetter(c) || c is '_' or '$';

    private static void SkipWhitespace(string s, ref int pos)
    {
        while (pos < s.Length && s[pos] is ' ' or '\t' or '\r' or '\n') pos++;
    }

    private static SoCalGasFormatException Fail(string s, int pos, string what)
    {
        var line = 1;
        for (var i = 0; i < Math.Min(pos, s.Length); i++)
            if (s[i] == '\n') line++;
        return new SoCalGasFormatException($"{what} (script grammar, line {line})");
    }
}
