using System.IO.Compression;
using System.Xml;

namespace DataLoader.ERCOT;

/// <summary>One XLSX cell: its text and whether it was a STRING cell (shared, inline or formula string).</summary>
internal readonly record struct XlsxCell(string? Value, bool IsText)
{
    public bool IsEmpty => string.IsNullOrEmpty(Value);
}

/// <summary>
/// One worksheet row: its sheet, its 1-based row number, its cells padded to the requested width, and
/// whether a NON-EMPTY cell lay beyond that width (an appended column must not be silently dropped).
/// </summary>
internal sealed record XlsxRow(string Sheet, int RowNumber, XlsxCell[] Cells, bool HasCellsBeyondWidth = false);

/// <summary>
/// Streaming OOXML worksheet reader (design §5.6, §7.1): the workbook's sheets in workbook order, each
/// read with an <see cref="XmlReader"/> over its zip entry, so a 22 MB sheet never becomes a DOM (ICE's
/// <c>IceXlsx</c> loads one). The <c>IceXlsx</c> rules carry over:
/// <list type="bullet">
///   <item><b>Sparse cells.</b> A row omits a blank cell entirely; every cell is placed by its <c>r</c>
///     reference (<c>E2</c> → index 4), never by document order.</item>
///   <item><b>Shared strings.</b> Most text (all dates, flags, names) is an index into
///     <c>xl/sharedStrings.xml</c>; rich-text runs are concatenated.</item>
///   <item><b>No guessing.</b> A numeric cell is returned as its raw text; an Excel serial date is never
///     interpreted (the caller refuses it).</item>
/// </list>
/// </summary>
internal sealed class ErcotXlsxReader : IDisposable
{
    private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";

    private readonly ZipArchive _zip;
    private readonly List<string> _shared;

    public ErcotXlsxReader(Stream xlsx)
    {
        _zip = new ZipArchive(xlsx, ZipArchiveMode.Read, leaveOpen: false);
        _shared = ReadSharedStrings();
        Sheets = ReadSheets();
    }

    /// <summary>The worksheets in workbook order: name and zip entry path.</summary>
    public IReadOnlyList<(string Name, string Path)> Sheets { get; }

    public IEnumerable<XlsxRow> ReadRows(string sheetName, int width)
    {
        var path = Sheets.FirstOrDefault(s => s.Name == sheetName).Path
                   ?? throw new InvalidDataException($"The workbook has no sheet '{sheetName}'.");
        var entry = FindEntry(path) ?? throw new InvalidDataException($"Sheet '{sheetName}' points at a missing part {path}.");

        using var stream = entry.Open();
        using var xml = XmlReader.Create(stream, new XmlReaderSettings { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Prohibit });

        while (xml.Read())
        {
            if (xml.NodeType != XmlNodeType.Element || xml.LocalName != "row" || xml.NamespaceURI != MainNs) continue;

            var rowNumber = int.TryParse(xml.GetAttribute("r"), out var rn) ? rn : 0;
            var cells = new XlsxCell[width];
            if (xml.IsEmptyElement)
            {
                yield return new XlsxRow(sheetName, rowNumber, cells);
                continue;
            }

            var depth = xml.Depth;
            var beyond = false;
            while (xml.Read() && !(xml.NodeType == XmlNodeType.EndElement && xml.Depth == depth))
            {
                if (xml.NodeType != XmlNodeType.Element || xml.LocalName != "c") continue;

                var reference = xml.GetAttribute("r");
                var type = xml.GetAttribute("t");
                var (value, isText) = ReadCell(xml, type);
                var col = ColumnIndex(reference);
                if (col >= 0 && col < width)
                    cells[col] = new XlsxCell(value, isText);
                else if (!string.IsNullOrEmpty(value))
                    beyond = true;
            }

            yield return new XlsxRow(sheetName, rowNumber, cells, beyond);
        }
    }

    private (string? Value, bool IsText) ReadCell(XmlReader xml, string? type)
    {
        if (xml.IsEmptyElement) return (null, false);

        string? v = null;
        string? inline = null;
        var depth = xml.Depth;
        while (xml.Read() && !(xml.NodeType == XmlNodeType.EndElement && xml.Depth == depth))
        {
            if (xml.NodeType != XmlNodeType.Element) continue;
            if (xml.LocalName == "v") v = xml.ReadElementContentAsString();
            else if (xml.LocalName == "is") inline = ReadRichText(xml);
            if (xml.NodeType == XmlNodeType.EndElement && xml.Depth == depth) break;
        }

        return type switch
        {
            "s" => (int.TryParse(v, out var i) && i >= 0 && i < _shared.Count ? _shared[i] : throw new InvalidDataException($"Shared string index '{v}' is out of range."), true),
            "inlineStr" => (inline, true),
            "str" => (v, true),
            "b" => (v, false),
            _ => (v, false)
        };
    }

    /// <summary>Concatenated <c>t</c> text of an <c>si</c>/<c>is</c> element (rich-text runs included); leaves the reader on its end.</summary>
    private static string ReadRichText(XmlReader xml)
    {
        if (xml.IsEmptyElement) return string.Empty;
        var depth = xml.Depth;
        var sb = new System.Text.StringBuilder();
        while (xml.Read() && !(xml.NodeType == XmlNodeType.EndElement && xml.Depth == depth))
        {
            if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "t")
            {
                sb.Append(xml.ReadElementContentAsString());
                if (xml.NodeType == XmlNodeType.EndElement && xml.Depth == depth) break;
            }
        }

        return sb.ToString();
    }

    /// <summary><c>E12</c> → 4. -1 for a missing or malformed reference.</summary>
    public static int ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return -1;
        var col = 0;
        var i = 0;
        for (; i < reference.Length && char.IsAsciiLetter(reference[i]); i++)
            col = col * 26 + (char.ToUpperInvariant(reference[i]) - 'A' + 1);
        return i == 0 ? -1 : col - 1;
    }

    private List<string> ReadSharedStrings()
    {
        var list = new List<string>();
        var entry = FindEntry("xl/sharedStrings.xml");
        if (entry is null) return list;

        using var stream = entry.Open();
        using var xml = XmlReader.Create(stream, new XmlReaderSettings { IgnoreWhitespace = false, DtdProcessing = DtdProcessing.Prohibit });
        while (xml.Read())
            if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "si")
                list.Add(ReadRichText(xml));
        return list;
    }

    private IReadOnlyList<(string Name, string Path)> ReadSheets()
    {
        var rels = new Dictionary<string, string>(StringComparer.Ordinal);
        var relEntry = FindEntry("xl/_rels/workbook.xml.rels") ?? throw new InvalidDataException("The workbook has no xl/_rels/workbook.xml.rels.");
        using (var stream = relEntry.Open())
        using (var xml = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }))
        {
            while (xml.Read())
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "Relationship" && xml.NamespaceURI == PackageRelNs)
                {
                    var id = xml.GetAttribute("Id");
                    var target = xml.GetAttribute("Target");
                    if (id is not null && target is not null) rels[id] = target;
                }
        }

        var sheets = new List<(string, string)>();
        var wb = FindEntry("xl/workbook.xml") ?? throw new InvalidDataException("The workbook has no xl/workbook.xml.");
        using (var stream = wb.Open())
        using (var xml = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }))
        {
            while (xml.Read())
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "sheet" && xml.NamespaceURI == MainNs)
                {
                    var name = xml.GetAttribute("name") ?? string.Empty;
                    var rid = xml.GetAttribute("id", RelNs);
                    if (rid is null || !rels.TryGetValue(rid, out var target))
                        throw new InvalidDataException($"Sheet '{name}' has no relationship target.");
                    var path = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
                    sheets.Add((name, path));
                }
        }

        return sheets;
    }

    private ZipArchiveEntry? FindEntry(string path) =>
        _zip.GetEntry(path) ?? _zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, path, StringComparison.OrdinalIgnoreCase));

    public void Dispose() => _zip.Dispose();
}
