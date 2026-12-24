using System.Text.RegularExpressions;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>
/// Minimal T-SQL slicing, enough to pull a <c>CREATE TYPE</c> / <c>CREATE TABLE</c> body or one procedure out
/// of a script. Deliberately not a real parser. Copied from the MISO/PJM suites with one change: table-level
/// <c>PRIMARY KEY (…)</c> / <c>CONSTRAINT …</c> lines are skipped in TVP bodies too, because both Vaisala
/// TVP types carry their table's key (design §2.3).
/// </summary>
internal static class TvpParser
{
    internal readonly record struct Column(string Name, string SqlType, bool NotNull);

    public static IReadOnlyList<Column> Parse(string sql, string typeName)
    {
        var header = new Regex($@"CREATE\s+TYPE\s+{Regex.Escape(typeName)}\s+AS\s+TABLE\s*\(", RegexOptions.IgnoreCase);
        var match = header.Match(sql);
        if (!match.Success) return Array.Empty<Column>();
        return Columns(ReadBalanced(sql, match.Index + match.Length - 1));
    }

    /// <summary>The column list of the type's table-level <c>PRIMARY KEY (…)</c>, or empty.</summary>
    public static IReadOnlyList<string> TypePrimaryKey(string sql, string typeName)
    {
        var header = new Regex($@"CREATE\s+TYPE\s+{Regex.Escape(typeName)}\s+AS\s+TABLE\s*\(", RegexOptions.IgnoreCase);
        var match = header.Match(sql);
        if (!match.Success) return Array.Empty<string>();
        var body = ReadBalanced(sql, match.Index + match.Length - 1);
        var pk = Regex.Match(body, @"PRIMARY\s+KEY\s*(?:CLUSTERED|NONCLUSTERED)?\s*\((?<cols>[^)]*)\)", RegexOptions.IgnoreCase);
        return pk.Success ? pk.Groups["cols"].Value.Split(',').Select(c => c.Trim()).ToList() : Array.Empty<string>();
    }

    public static IReadOnlyList<string> DeclaredTypeNames(string sql) =>
        Regex.Matches(sql, @"CREATE\s+TYPE\s+([A-Za-z0-9_\.\[\]]+)\s+AS\s+TABLE", RegexOptions.IgnoreCase)
             .Select(m => m.Groups[1].Value.Replace("[", string.Empty).Replace("]", string.Empty))
             .ToList();

    /// <summary>Columns of a <c>CREATE TABLE</c> body, in declaration order (constraint lines skipped).</summary>
    public static IReadOnlyList<Column> ParseTable(string sql, string tableName)
    {
        var normalized = Regex.Escape(tableName).Replace(@"\.", @"\]?\s*\.\s*\[?");
        var header = new Regex($@"CREATE\s+TABLE\s+\[?{normalized}\]?\s*\(", RegexOptions.IgnoreCase);
        var match = header.Match(sql);
        if (!match.Success) throw new InvalidOperationException($"No CREATE TABLE found for {tableName}.");
        return Columns(ReadBalanced(sql, match.Index + match.Length - 1));
    }

    /// <summary>Text of one procedure, from its CREATE to the next one (or end of file).</summary>
    public static string ProcedureBody(string sql, string procName)
    {
        var header = new Regex($@"CREATE\s+OR\s+ALTER\s+PROCEDURE\s+{Regex.Escape(procName)}\b", RegexOptions.IgnoreCase);
        var match = header.Match(sql);
        if (!match.Success) throw new InvalidOperationException($"No procedure found named {procName}.");
        var next = Regex.Match(sql[(match.Index + match.Length)..], @"CREATE\s+OR\s+ALTER\s+PROCEDURE\s+", RegexOptions.IgnoreCase);
        var length = next.Success ? next.Index : sql.Length - match.Index - match.Length;
        return sql.Substring(match.Index, match.Length + length);
    }

    /// <summary>Removes <c>--</c> line comments and <c>/* */</c> blocks.</summary>
    public static string StripComments(string sql)
    {
        var withoutBlocks = Regex.Replace(sql, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        return Regex.Replace(withoutBlocks, @"--[^\r\n]*", " ");
    }

    private static IReadOnlyList<Column> Columns(string body) =>
        SplitTopLevel(body)
            .Select(StripComments)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Where(d => !Regex.IsMatch(d.TrimStart(), @"^(CONSTRAINT|PRIMARY\s+KEY|UNIQUE|INDEX|CHECK)\b", RegexOptions.IgnoreCase))
            .Select(ParseColumn)
            .ToList();

    private static string ReadBalanced(string sql, int openIndex)
    {
        var depth = 0;
        for (var i = openIndex; i < sql.Length; i++)
        {
            if (sql[i] == '(') depth++;
            else if (sql[i] == ')')
            {
                depth--;
                if (depth == 0) return sql[(openIndex + 1)..i];
            }
        }
        throw new InvalidOperationException("Unbalanced parentheses in body.");
    }

    private static IEnumerable<string> SplitTopLevel(string body)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '(') depth++;
            else if (body[i] == ')') depth--;
            else if (body[i] == ',' && depth == 0)
            {
                yield return body[start..i];
                start = i + 1;
            }
        }
        if (start < body.Length) yield return body[start..];
    }

    private static Column ParseColumn(string declaration)
    {
        var text = StripComments(declaration).Trim();
        var notNull = Regex.IsMatch(text, @"\bNOT\s+NULL\b", RegexOptions.IgnoreCase);
        // Drop an inline CONSTRAINT … DEFAULT (…) tail (the audit columns carry one) before reading the type.
        text = Regex.Replace(text, @"\bCONSTRAINT\b.*$", string.Empty, RegexOptions.IgnoreCase | RegexOptions.Singleline).Trim();
        text = Regex.Replace(text, @"\b(NOT\s+)?NULL\b", string.Empty, RegexOptions.IgnoreCase).Trim();
        var match = Regex.Match(text, @"^\[?(?<name>[A-Za-z0-9_]+)\]?\s+(?<type>.+)$", RegexOptions.Singleline);
        if (!match.Success) throw new InvalidOperationException($"Could not parse column declaration: '{declaration}'.");
        return new Column(match.Groups["name"].Value.Trim(), Regex.Replace(match.Groups["type"].Value, @"\s+", " ").Trim(), notNull);
    }
}
