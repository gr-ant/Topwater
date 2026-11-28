// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Topwater;

/// <summary>
/// Converts documents (docx, xlsx, pptx, html, csv/tsv, json, md/txt) to Markdown, in-process and with no dependencies.
/// </summary>
/// <remarks>
/// <para>
/// PDF is not converted: that needs a native parser, so a host that wants it attaches the real program
/// (<c>shell.RegisterHostCommand("pdftotext")</c>).
/// </para>
/// <para>
/// Malformed input throws <see cref="ShellException"/>, never any other exception. This class mirrors
/// python/src/topwater/convert.py.
/// </para>
/// </remarks>
public static class MarkdownConverter
{
    /// <summary>
    /// Gets or sets the most bytes read out of one archive in total, as a guard against zip bombs.
    /// </summary>
    public static long MaxUncompressedBytes { get; set; } = 100L * 1024 * 1024;
    /// <summary>
    /// The most entries an archive may have. An OOXML package has a few hundred parts, and <see cref="ZipArchive"/> builds an
    /// object for every entry.
    /// </summary>
    private const int MaxZipEntries = 10_000;
    /// <summary>
    /// The deepest XML nesting accepted. Real documents nest a few dozen elements deep.
    /// </summary>
    private const int MaxXmlDepth = 256;
    private const string Supported = ".docx, .xlsx, .pptx, .html, .htm, .csv, .tsv, .json, .md, .txt";

    private static readonly XNamespace s_w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace s_s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace s_a = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace s_p = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace s_r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private static readonly Dictionary<string, Func<byte[], string>> s_converters = new()
    {
        [".docx"] = d => Docx(new Package(d)), [".xlsx"] = d => Xlsx(new Package(d)), [".pptx"] = d => Pptx(new Package(d)),
        [".html"] = Html, [".pdf"] = Pdf, [".csv"] = d => Delimited(d, ','), [".tsv"] = d => Delimited(d, '\t'), [".json"] = Json,
        [".md"] = Encoding.UTF8.GetString, [".txt"] = Encoding.UTF8.GetString,
    };

    /// <summary>
    /// Converts a document to Markdown.
    /// </summary>
    /// <remarks>
    /// The format comes from the file name's extension, falling back to the data's magic bytes.
    /// </remarks>
    /// <param name="data">The document's bytes.</param>
    /// <param name="fileName">The document's file name, whose extension selects the format.</param>
    /// <returns>The document as Markdown.</returns>
    /// <exception cref="ShellException">The format is not supported, or the document is malformed or too large.</exception>
    public static string ToMarkdown(byte[] data, string fileName)
    {
        var ext = Path.GetExtension(fileName.ToLowerInvariant());
        var fmt = ext switch { ".htm" or ".xhtml" => ".html", ".markdown" => ".md", _ => ext };
        if (!s_converters.ContainsKey(fmt))
        {
            fmt = Sniff(data) ?? throw new ShellException(CommandSpec.Message("to-markdown", "unsupportedFormat", ("format", ext.Length > 0 ? ext : fileName), ("supported", Supported)));
        }

        try { return s_converters[fmt](data); }
        catch (Exception e) when (e is not ShellException) // Corrupt zip, XML or encoding: report it, never crash the host.
        {
            throw new ShellException(CommandSpec.Message("to-markdown", "invalidFile", ("format", fmt[1..]), ("detail", e.Message)));
        }
    }

    /// <summary>
    /// Describes common binary formats the way <c>file</c> does.
    /// </summary>
    /// <param name="data">The bytes to identify.</param>
    /// <returns>The description, or <see langword="null"/> when <paramref name="data"/> is not one of the known formats.</returns>
    public static string? FileType(byte[] data)
    {
        if (StartsWith(data, "%PDF-"))
        {
            return $"PDF document, version {Encoding.Latin1.GetString(data, 5, Math.Min(3, data.Length - 5))}";
        }

        if (StartsWith(data, "\x89PNG\r\n\x1a\n") && data.Length >= 29)
        {
            var kind = data[25] switch { 0 => " grayscale", 2 => "/color RGB", 3 => " colormap", 4 => " gray+alpha", 6 => "/color RGBA", _ => "" };
            return $"PNG image data, {BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16))} x {BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20))}, " +
                   $"{data[24]}-bit{kind}, {(data[28] != 0 ? "interlaced" : "non-interlaced")}";
        }
        if (StartsWith(data, "\xff\xd8\xff"))
        {
            return "JPEG image data";
        }

        if (StartsWith(data, "SQLite format 3\0"))
        {
            return "SQLite 3.x database";
        }

        if (StartsWith(data, "\x1f\x8b"))
        {
            return "gzip compressed data";
        }

        if (StartsWith(data, "PK\x03\x04") || StartsWith(data, "PK\x05\x06"))
        {
            return Sniff(data) switch { ".docx" => "Microsoft Word 2007+", ".xlsx" => "Microsoft Excel 2007+", ".pptx" => "Microsoft PowerPoint 2007+", _ => "Zip archive data" };
        }

        return null;
    }

    private static ZipArchive OpenZip(byte[] data)
    {
        var s = new MemoryStream(data);
        if (ShellSnapshot.ZipEntryCount(s, MaxZipEntries) > MaxZipEntries)
        {
            throw new InvalidDataException(CommandSpec.Message("to-markdown", "tooManyEntries", ("limit", MaxZipEntries.ToString())));
        }

        return new ZipArchive(s);
    }

    private static bool StartsWith(byte[] data, string latin1) => data.AsSpan().StartsWith(Encoding.Latin1.GetBytes(latin1));

    private static string? Sniff(byte[] data)
    {
        if (StartsWith(data, "%PDF-"))
        {
            return ".pdf";
        }

        if (StartsWith(data, "PK"))
        {
            HashSet<string> names;
            try { using var zip = OpenZip(data); names = zip.Entries.Select(e => e.FullName).ToHashSet(); }
            catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException) { return null; }
            foreach (var (part, fmt) in new[] { ("word/document.xml", ".docx"), ("xl/workbook.xml", ".xlsx"), ("ppt/presentation.xml", ".pptx") })
            {
                if (names.Contains(part))
                {
                    return fmt;
                }
            }

            return null;
        }
        var head = Encoding.Latin1.GetString(data, 0, Math.Min(1024, data.Length)).TrimStart().ToLowerInvariant();
        if (head.StartsWith("<!doctype html") || head.StartsWith("<html"))
        {
            return ".html";
        }

        if (head.StartsWith('{') || head.StartsWith('['))
        {
            try { using var _ = JsonDocument.Parse(data); return ".json"; }
            catch (JsonException) { }
        }
        return null;
    }

    // ---------- shared helpers ----------

    /// <summary>
    /// Reads a zip (an OOXML package) with a cap on the total uncompressed bytes, allowing no DTDs or entities in XML parts.
    /// </summary>
    private sealed class Package(byte[] data)
    {
        private readonly ZipArchive _zip = OpenZip(data);
        private long _budget = MaxUncompressedBytes;

        public byte[]? Read(string name)
        {
            if (name.Length == 0 || this._zip.GetEntry(name) is not { } entry)
            {
                return null;
            }

            using var s = entry.Open();
            var buf = new MemoryStream();
            var chunk = new byte[81920];
            int n;
            while ((n = s.Read(chunk, 0, chunk.Length)) > 0)
            {
                buf.Write(chunk, 0, n);
                if (buf.Length > this._budget)
                {
                    throw new ShellException(CommandSpec.Message("to-markdown", "archiveTooLarge", ("megabytes", (MaxUncompressedBytes / (1024 * 1024)).ToString())));
                }
            }
            this._budget -= buf.Length;
            return buf.ToArray();
        }

        public XElement? Xml(string name)
        {
            var bytes = this.Read(name);
            if (bytes == null)
            {
                return null;
            }

            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            try
            {
                // XDocument.Load is quadratic in nesting depth and can't be cancelled, so a plain read checks the depth first.
                using (var probe = XmlReader.Create(new MemoryStream(bytes), settings))
                {
                    while (probe.Read())
                    {
                        if (probe.Depth > MaxXmlDepth)
                        {
                            throw new ShellException(CommandSpec.Message("to-markdown", "tooDeep", ("name", name), ("limit", MaxXmlDepth.ToString())));
                        }
                    }
                }

                using var reader = XmlReader.Create(new MemoryStream(bytes), settings);
                return XDocument.Load(reader).Root;
            }
            catch (XmlException e) when (e.Message.Contains("DTD")) { throw new ShellException(CommandSpec.Message("to-markdown", "dtdNotAllowed", ("name", name))); }
        }

        /// <summary>
        /// Maps each relationship id of a part to its absolute part name, or to its external URL.
        /// </summary>
        public Dictionary<string, string> Rels(string part)
        {
            int slash = part.LastIndexOf('/');
            string dir = slash < 0 ? "" : part[..slash], name = part[(slash + 1)..];
            var result = new Dictionary<string, string>();
            if (this.Xml((dir.Length > 0 ? dir + "/" : "") + "_rels/" + name + ".rels") is not { } root)
            {
                return result;
            }

            foreach (var r in root.Elements())
            {
                var target = (string?)r.Attribute("Target") ?? "";
                if ((string?)r.Attribute("TargetMode") != "External")
                {
                    target = target.StartsWith('/') ? target[1..] : NormPath(dir.Length > 0 ? dir + "/" + target : target);
                }

                result[(string?)r.Attribute("Id") ?? ""] = target;
            }
            return result;
        }

        private static string NormPath(string path)
        {
            var stack = new List<string>();
            foreach (var seg in path.Split('/'))
            {
                if (seg is "" or ".")
                {
                    continue;
                }

                if (seg == "..")
                {
                    if (stack.Count > 0)
                    {
                        stack.RemoveAt(stack.Count - 1);
                    }
                }
                else
                {
                    stack.Add(seg);
                }
            }
            return string.Join('/', stack);
        }
    }

    private static string Squash(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// Renders a pipe table whose first row is the header.
    /// </summary>
    private static string Table(List<List<string>> rows)
    {
        var cells = rows.Select(r => r.Select(c => Squash(c).Replace("|", "\\|")).ToList()).ToList();
        int width = cells.Count == 0 ? 0 : cells.Max(r => r.Count);
        if (width == 0)
        {
            return "";
        }

        var lines = cells.Select(r => "| " + string.Join(" | ", r.Concat(Enumerable.Repeat("", width - r.Count))) + " |").ToList();
        lines.Insert(1, "|" + string.Concat(Enumerable.Repeat(" --- |", width)));
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Wraps text in an emphasis marker, keeping the surrounding whitespace outside it.
    /// </summary>
    private static string Wrap(string text, string marker)
    {
        var core = text.Trim();
        if (core.Length == 0)
        {
            return text;
        }

        int start = text.Length - text.TrimStart().Length;
        return text[..start] + marker + core + marker + text[(start + core.Length)..];
    }

    /// <summary>
    /// Joins blocks, each a pair of Markdown text and a list id (or <see langword="null"/>).
    /// </summary>
    /// <remarks>
    /// Consecutive items of one list stay tight; everything else is separated by a blank line.
    /// </remarks>
    private static string JoinBlocks(List<(string Text, string? List)> blocks)
    {
        var kept = blocks.Where(b => b.Text.Length > 0).ToList();
        if (kept.Count == 0)
        {
            return "";
        }

        var sb = new StringBuilder();
        for (int i = 0; i < kept.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(kept[i].List != null && kept[i].List == kept[i - 1].List ? "\n" : "\n\n");
            }

            sb.Append(kept[i].Text);
        }
        return sb.ToString().Trim('\n') + "\n";
    }

    private static int Level(string? s) => int.TryParse(s, out var n) && n >= 0 ? Math.Min(n, 8) : 0;

    // ---------- docx ----------

    private static string Docx(Package pkg)
    {
        var doc = pkg.Xml("word/document.xml") ?? throw new ShellException(CommandSpec.Message("to-markdown", "partMissing", ("format", "docx"), ("part", "word/document.xml")));
        var rels = pkg.Rels("word/document.xml");
        var styles = new Dictionary<string, (string Name, (string NumId, string Ilvl)? Num)>();
        foreach (var s in pkg.Xml("word/styles.xml")?.Elements(s_w + "style") ?? [])
        {
            var num = s.Element(s_w + "pPr")?.Element(s_w + "numPr");
            styles[(string?)s.Attribute(s_w + "styleId") ?? ""] = (((string?)s.Element(s_w + "name")?.Attribute(s_w + "val") ?? "").ToLowerInvariant(),
                num == null ? null : (Val(num, "numId", "0"), Val(num, "ilvl", "0")));
        }
        var formats = new Dictionary<(string, string), string>(); // Maps (numId, ilvl) to numFmt.
        if (pkg.Xml("word/numbering.xml") is { } numbering)
        {
            var abstracts = new Dictionary<string, XElement>();
            foreach (var a in numbering.Elements(s_w + "abstractNum"))
            {
                abstracts[(string?)a.Attribute(s_w + "abstractNumId") ?? ""] = a;
            }

            foreach (var n in numbering.Elements(s_w + "num"))
            {
                if (abstracts.TryGetValue(Val(n, "abstractNumId", ""), out var a))
                {
                    foreach (var lvl in a.Elements(s_w + "lvl"))
                    {
                        formats[((string?)n.Attribute(s_w + "numId") ?? "", (string?)lvl.Attribute(s_w + "ilvl") ?? "")] = Val(lvl, "numFmt", "bullet");
                    }
                }
            }
        }

        var counters = new Dictionary<string, int[]>();
        var blocks = new List<(string, string?)>();
        foreach (var el in FlattenSdt(doc.Element(s_w + "body")?.Elements() ?? []))
        {
            if (el.Name == s_w + "tbl")
            {
                blocks.Add((Table(el.Descendants(s_w + "tr").Select(tr => tr.Descendants(s_w + "tc").Select(tc => DocxCell(tc, rels)).ToList()).ToList()), null));
                continue;
            }
            if (el.Name != s_w + "p")
            {
                continue;
            }

            var text = DocxInline(el, rels, 0).Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var styleId = Val(el.Element(s_w + "pPr"), "pStyle", "");
            var (styleName, styleNum) = styles.GetValueOrDefault(styleId, ("", null));
            var label = (styleId + " " + styleName).ToLowerInvariant();
            var heading = Regex.Match(label, @"heading\s*([1-6])");
            if (heading.Success || (Regex.IsMatch(label, @"\btitle\b") && !label.Contains("subtitle")))
            {
                blocks.Add((new string('#', heading.Success ? int.Parse(heading.Groups[1].Value) : 1) + " " + Squash(text), null));
                continue;
            }
            var numPr = el.Element(s_w + "pPr")?.Element(s_w + "numPr");
            var (numId, level) = numPr != null ? (Val(numPr, "numId", "0"), Val(numPr, "ilvl", "0")) : styleNum ?? ("0", "0");
            if (numId == "0" && (styleName.Contains("list bullet") || styleName.Contains("list number")))
            {
                numId = styleName.Contains("list number") ? "list number" : "list bullet";
            }

            if (numId == "0") { blocks.Add((text, null)); continue; }
            int ilvl = Level(level);
            var fmt = formats.GetValueOrDefault((numId, ilvl.ToString()), numId == "list number" ? "decimal" : "bullet");
            if (!counters.TryGetValue(numId, out var c))
            {
                counters[numId] = c = new int[9];
            }

            c[ilvl]++;
            for (int k = ilvl + 1; k < 9; k++)
            {
                c[k] = 0;
            }

            var marker = fmt is "bullet" or "none" ? "-" : $"{c[ilvl]}.";
            blocks.Add((Indent(ilvl) + marker + " " + text.Replace("\n", "\n" + Indent(ilvl + 1)), "list " + numId));
        }
        return JoinBlocks(blocks);
    }

    private static string Indent(int level) => new(' ', 3 * level);

    /// <summary>
    /// Gets the <c>w:val</c> of a child element of <paramref name="el"/>, as in <c>&lt;w:pStyle w:val="Heading1"/&gt;</c>.
    /// </summary>
    private static string Val(XElement? el, string child, string fallback) =>
        el?.Element(s_w + child) is { } c ? (string?)c.Attribute(s_w + "val") ?? fallback : fallback;

    /// <summary>
    /// Expands content controls (<c>w:sdt</c>) into their block content, keeping the document order.
    /// </summary>
    private static List<XElement> FlattenSdt(IEnumerable<XElement> elements)
    {
        var result = new List<XElement>();
        var stack = new Stack<XElement>(elements.Reverse());
        while (stack.Count > 0)
        {
            var el = stack.Pop();
            var content = el.Name == s_w + "sdt" ? el.Element(s_w + "sdtContent") : null;
            if (content != null)
            {
                foreach (var c in content.Elements().Reverse())
                {
                    stack.Push(c);
                }
            }
            else
            {
                result.Add(el);
            }
        }
        return result;
    }

    private static string DocxCell(XElement tc, Dictionary<string, string> rels) => string.Join(' ', tc.Descendants(s_w + "p").Select(p => DocxInline(p, rels, 0)));

    private static string DocxInline(XElement container, Dictionary<string, string> rels, int depth)
    {
        var segments = new List<(string Text, bool? Bold, bool? Italic)>(); // Links and the like are rendered beforehand, with null formatting.
        void Add(string text, bool? b, bool? i)
        {
            if (segments.Count > 0 && b != null && segments[^1].Bold == b && segments[^1].Italic == i)
            {
                segments[^1] = (segments[^1].Text + text, b, i);
            }
            else
            {
                segments.Add((text, b, i));
            }
        }
        foreach (var el in container.Elements())
        {
            if (el.Name == s_w + "r")
            {
                var rpr = el.Element(s_w + "rPr");
                bool b = On(rpr, "b"), i = On(rpr, "i");
                foreach (var t in el.Elements())
                {
                    if (t.Name == s_w + "t")
                    {
                        Add(t.Value, b, i);
                    }
                    else if (t.Name == s_w + "tab")
                    {
                        Add("\t", b, i);
                    }
                    else if (t.Name == s_w + "br" || t.Name == s_w + "cr")
                    {
                        Add("\n", b, i);
                    }
                }
            }
            else if (el.Name == s_w + "hyperlink" && depth < 32)
            {
                var text = DocxInline(el, rels, depth + 1);
                var id = (string?)el.Attribute(s_r + "id");
                var anchor = (string?)el.Attribute(s_w + "anchor");
                var url = id != null ? rels.GetValueOrDefault(id, "") : anchor != null ? "#" + anchor : "";
                Add(url.Length > 0 && text.Trim().Length > 0 ? $"[{text}]({url})" : text, null, null);
            }
            else if ((el.Name == s_w + "ins" || el.Name == s_w + "smartTag" || el.Name == s_w + "fldSimple" || el.Name == s_w + "customXml") && depth < 32)
            {
                Add(DocxInline(el, rels, depth + 1), null, null);
            }
            else if (el.Name == s_w + "sdt" && depth < 32 && el.Element(s_w + "sdtContent") is { } content)
            {
                Add(DocxInline(content, rels, depth + 1), null, null);
            }
        }
        var sb = new StringBuilder();
        foreach (var (text, b, i) in segments)
        {
            var t = i == true ? Wrap(text, "*") : text;
            sb.Append(b == true ? Wrap(t, "**") : t);
        }
        return sb.ToString();
    }

    private static bool On(XElement? rpr, string prop) =>
        rpr?.Element(s_w + prop) is { } el && ((string?)el.Attribute(s_w + "val") ?? "true").ToLowerInvariant() is not ("0" or "false" or "off" or "none");

    // ---------- xlsx ----------

    private const long MaxSheetCells = 5_000_000;

    private static string Xlsx(Package pkg)
    {
        var wb = pkg.Xml("xl/workbook.xml") ?? throw new ShellException(CommandSpec.Message("to-markdown", "partMissing", ("format", "xlsx"), ("part", "xl/workbook.xml")));
        var rels = pkg.Rels("xl/workbook.xml");
        var shared = new List<string>();
        foreach (var si in pkg.Xml("xl/sharedStrings.xml")?.Elements() ?? [])
        {
            var phonetic = si.Descendants(s_s + "rPh").SelectMany(r => r.Descendants(s_s + "t")).ToHashSet();
            shared.Add(string.Concat(si.Descendants(s_s + "t").Where(t => !phonetic.Contains(t)).Select(t => t.Value)));
        }
        var parts = new List<string>();
        foreach (var sheet in wb.Descendants(s_s + "sheet"))
        {
            var root = pkg.Xml(rels.GetValueOrDefault((string?)sheet.Attribute(s_r + "id") ?? "", ""));
            var rows = new List<Dictionary<int, string>>();
            foreach (var row in root?.Descendants(s_s + "row") ?? [])
            {
                var cells = new Dictionary<int, string>();
                int col = -1;
                foreach (var c in row.Elements(s_s + "c"))
                {
                    col++;
                    var m = Regex.Match((string?)c.Attribute("r") ?? "", "^([A-Z]+)");
                    if (m.Success && m.Length > 3)
                    {
                        continue; // The cell is past Excel's last column.
                    }

                    if (m.Success)
                    {
                        col = m.Value.Aggregate(0, (n, ch) => n * 26 + ch - 64) - 1;
                    }

                    var value = XlsxValue(c, shared);
                    if (value.Length > 0)
                    {
                        cells[col] = value;
                    }
                }
                if (cells.Count > 0)
                {
                    rows.Add(cells);
                }
            }
            int first = rows.Count == 0 ? 0 : rows.Min(r => r.Keys.Min()), last = rows.Count == 0 ? -1 : rows.Max(r => r.Keys.Max());
            if ((long)(last - first + 1) * rows.Count > MaxSheetCells)
            {
                throw new ShellException(CommandSpec.Message("to-markdown", "sheetTooLarge", ("name", (string?)sheet.Attribute("name") ?? "")));
            }

            var table = Table(rows.Select(r => Enumerable.Range(first, last - first + 1).Select(k => r.GetValueOrDefault(k, "")).ToList()).ToList());
            parts.Add($"## {(string?)sheet.Attribute("name") ?? ""}" + (table.Length > 0 ? "\n\n" + table : ""));
        }
        return parts.Count > 0 ? string.Join("\n\n", parts) + "\n" : "";
    }

    private static string XlsxValue(XElement c, List<string> shared)
    {
        var t = (string?)c.Attribute("t") ?? "n";
        var v = c.Element(s_s + "v")?.Value;
        if (t == "inlineStr")
        {
            return string.Concat(c.Descendants(s_s + "t").Select(x => x.Value));
        }

        if (v == null)
        {
            return c.Element(s_s + "f") is { Value.Length: > 0 } f ? "=" + f.Value : ""; // A formula without a cached value.
        }

        if (t == "s")
        {
            return int.TryParse(v, out var i) && i >= 0 && i < shared.Count ? shared[i] : "";
        }

        if (t == "b")
        {
            return v == "1" ? "TRUE" : "FALSE";
        }

        return v;
    }

    // ---------- pptx ----------

    private static string Pptx(Package pkg)
    {
        var pres = pkg.Xml("ppt/presentation.xml") ?? throw new ShellException(CommandSpec.Message("to-markdown", "partMissing", ("format", "pptx"), ("part", "ppt/presentation.xml")));
        var rels = pkg.Rels("ppt/presentation.xml");
        var parts = new List<string>();
        int n = 0;
        foreach (var sld in pres.Descendants(s_p + "sldId"))
        {
            n++;
            var name = rels.GetValueOrDefault((string?)sld.Attribute(s_r + "id") ?? "", "");
            if (pkg.Xml(name) is not { } slide)
            {
                continue;
            }

            var (title, blocks) = PptxShapes(slide, notes: false);
            var output = new List<string> { $"## {title ?? $"Slide {n}"}" };
            if (blocks.Count > 0)
            {
                output.Add(JoinBlocks(blocks).TrimEnd('\n'));
            }

            var notesPart = pkg.Rels(name).Values.FirstOrDefault(t => t.EndsWith(".xml") && t.Contains("notesSlide"));
            if (notesPart != null && pkg.Xml(notesPart) is { } notes)
            {
                var (_, noteBlocks) = PptxShapes(notes, notes: true);
                if (noteBlocks.Count > 0)
                {
                    output.Add("### Notes\n\n" + JoinBlocks(noteBlocks).TrimEnd('\n'));
                }
            }
            parts.Add(string.Join("\n\n", output));
        }
        return parts.Count > 0 ? string.Join("\n\n", parts) + "\n" : "";
    }

    /// <summary>
    /// Gets the title text (or <see langword="null"/>) and the blocks of a slide or a notes page, skipping slide numbers,
    /// footers and dates.
    /// </summary>
    private static (string? Title, List<(string, string?)> Blocks) PptxShapes(XElement slide, bool notes)
    {
        string? title = null;
        var blocks = new List<(string, string?)>();
        foreach (var el in slide.DescendantsAndSelf())
        {
            if (el.Name == s_a + "tbl")
            {
                blocks.Add((Table(el.Descendants(s_a + "tr").Select(tr => tr.Descendants(s_a + "tc")
                    .Select(tc => string.Join(' ', tc.Descendants(s_a + "p").Select(PptxText))).ToList()).ToList()), null));
                continue;
            }
            if (el.Name != s_p + "sp")
            {
                continue;
            }

            var ph = el.Element(s_p + "nvSpPr")?.Element(s_p + "nvPr")?.Element(s_p + "ph");
            var kind = ph == null ? null : (string?)ph.Attribute("type") ?? "body";
            var body = el.Element(s_p + "txBody");
            if (body == null || kind is "sldNum" or "ftr" or "dt" or "hdr" or "sldImg")
            {
                continue;
            }

            var paras = body.Elements(s_a + "p").Select(p => (P: p, Text: PptxText(p))).ToList();
            if (kind is "title" or "ctrTitle" && title == null && !notes)
            {
                title = Squash(string.Join(' ', paras.Select(p => p.Text)));
                continue;
            }
            foreach (var (p, text) in paras)
            {
                if (text.Trim().Length == 0)
                {
                    continue;
                }

                var ppr = p.Element(s_a + "pPr");
                int level = Level((string?)ppr?.Attribute("lvl"));
                bool explicitBullet = ppr?.Element(s_a + "buChar") != null || ppr?.Element(s_a + "buAutoNum") != null;
                bool off = ppr?.Element(s_a + "buNone") != null;
                bool bullet = !notes && !off && (explicitBullet || kind is "body" or "obj");
                blocks.Add(bullet ? (Indent(level) + "- " + text, "bullet") : (text, null));
            }
        }
        return (title, blocks);
    }

    private static string PptxText(XElement p) => string.Concat(p.Elements().Select(el =>
        el.Name == s_a + "r" || el.Name == s_a + "fld" ? el.Element(s_a + "t")?.Value ?? "" : el.Name == s_a + "br" ? "\n" : ""));

    // ---------- html ----------

    private static readonly Regex s_htmlToken = new(@"<!--.*?-->|<![^>]*>|<\?[^>]*>|</?([A-Za-z][A-Za-z0-9:-]*)((?:[^>""']|""[^""]*""|'[^']*')*)>|[^<]+|<",
        RegexOptions.Singleline | RegexOptions.NonBacktracking);
    private static readonly Regex s_htmlAttr = new(@"([^\s=/>""']+)(?:\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>""']+)))?", RegexOptions.NonBacktracking);

    private static string Html(byte[] data)
    {
        var text = Encoding.UTF8.GetString(data);
        var h = new HtmlState();
        int pos = 0;
        while (pos < text.Length)
        {
            var m = s_htmlToken.Match(text, pos);
            if (!m.Success)
            {
                break;
            }

            pos = m.Index + m.Length;
            if (m.Groups[1].Success)
            {
                var tag = m.Groups[1].Value.ToLowerInvariant();
                if (m.Value.StartsWith("</")) { h.End(tag); continue; }
                var attrs = new Dictionary<string, string>();
                foreach (Match a in s_htmlAttr.Matches(m.Groups[2].Value))
                {
                    attrs[a.Groups[1].Value.ToLowerInvariant()] = WebUtility.HtmlDecode(a.Groups[2].Success ? a.Groups[2].Value : a.Groups[3].Success ? a.Groups[3].Value : a.Groups[4].Value);
                }

                h.Start(tag, attrs);
                if (m.Groups[2].Value.TrimEnd().EndsWith('/'))
                {
                    h.End(tag);
                }
                else if (tag is "script" or "style") // Raw text: skip to the closing tag.
                {
                    int close = text.IndexOf("</" + tag, pos, StringComparison.OrdinalIgnoreCase);
                    pos = close < 0 ? text.Length : close;
                }
            }
            else if (!m.Value.StartsWith("<!") && !m.Value.StartsWith("<?") || m.Value == "<")
            {
                h.Data(WebUtility.HtmlDecode(m.Value));
            }
        }
        if (h.PreBuf != null)
        {
            h.End("pre");
        }

        if (h.TableRows != null) { h.TableDepth = 0; h.End("table"); }
        h.Flush();
        return JoinBlocks(h.Blocks);
    }

    /// <summary>
    /// Streams tags into Markdown without recursion, so deeply nested input can't overflow the stack.
    /// </summary>
    private sealed class HtmlState
    {
        private static readonly HashSet<string> s_skip = ["script", "style", "noscript", "template", "head", "nav", "svg", "iframe"];
        private static readonly HashSet<string> s_block = ["p", "div", "section", "article", "main", "header", "footer", "aside", "blockquote", "figure", "figcaption",
            "dl", "dt", "dd", "address", "form", "fieldset", "details", "summary", "body", "html", "tr", "table", "caption"];
        private static readonly HashSet<string> s_inline = ["a", "strong", "b", "em", "i", "code"];
        private const char Br = '\0'; // A placeholder for <br> that survives whitespace collapsing.

        public readonly List<(string, string?)> Blocks = [];
        private List<string> _buf = [];
        private List<(string Tag, int Pos, string Href)> _inline = [];
        private readonly List<(string Tag, int Count)> _lists = [];
        private int _listId; // Numbers the top-level lists so two adjacent lists don't run together.
        private string? _prefix; // The list marker waiting for the current <li>'s first text.
        private int _skip;
        public List<string>? PreBuf;
        public List<List<string>>? TableRows;
        public int TableDepth;

        public void Flush(int heading = 0)
        {
            var text = Regex.Replace(string.Concat(this._buf), @"[ \t\r\n\f\v]+", " ").Trim(' ');
            text = string.Join('\n', text.Split(Br).Select(l => l.Trim())).Trim('\n');
            this._buf = [];
            if (text.Length == 0)
            {
                return;
            }

            if (heading > 0)
            {
                this.Blocks.Add((new string('#', heading) + " " + Squash(text), null));
            }
            else if (this._lists.Count > 0)
            {
                var indent = Indent(this._lists.Count);
                var first = this._prefix;
                this._prefix = null;
                this.Blocks.Add(((first ?? indent) + text.Replace("\n", "\n" + indent), this._listId.ToString()));
            }
            else
            {
                this.Blocks.Add((text, null));
            }
        }

        private static string Image(Dictionary<string, string> a) => $"![{a.GetValueOrDefault("alt", "")}]({a.GetValueOrDefault("src", "")})";

        public void Start(string tag, Dictionary<string, string> a)
        {
            if (s_skip.Contains(tag)) { this._skip++; return; }
            if (this._skip > 0)
            {
                return;
            }

            if (this.PreBuf != null) { if (tag == "br") { this.PreBuf.Add("\n"); } return; }
            if (this.TableRows != null)
            {
                if (tag == "table")
                {
                    this.TableDepth++;
                }
                else if (this.TableDepth == 0 && tag == "tr")
                {
                    this.TableRows.Add([]);
                }
                else if (this.TableDepth == 0 && tag is "td" or "th") { this._buf = []; this._inline = []; }
                else if (tag == "br")
                {
                    this._buf.Add(" ");
                }
                else if (tag == "img")
                {
                    this._buf.Add(Image(a));
                }
                else if (s_inline.Contains(tag))
                {
                    this._inline.Add((tag, this._buf.Count, a.GetValueOrDefault("href", "")));
                }

                return;
            }
            if (tag is "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "pre" or "table" or "hr" || s_block.Contains(tag))
            {
                this.Flush();
            }

            if (tag == "pre")
            {
                this.PreBuf = [];
            }
            else if (tag == "table")
            {
                this.TableRows = [];
            }
            else if (tag == "hr")
            {
                this.Blocks.Add(("---", null));
            }
            else if (tag is "ul" or "ol")
            {
                this.Flush();
                if (this._lists.Count == 0)
                {
                    this._listId++;
                }

                var start = a.GetValueOrDefault("start", "");
                this._lists.Add((tag, start.Length > 0 && start.All(char.IsAsciiDigit) && int.TryParse(start, out var s) ? s - 1 : 0));
            }
            else if (tag == "li")
            {
                this.Flush();
                if (this._lists.Count > 0)
                {
                    var (kind, count) = this._lists[^1];
                    this._lists[^1] = (kind, ++count);
                    this._prefix = Indent(this._lists.Count - 1) + (kind == "ul" ? "-" : $"{count}.") + " ";
                }
            }
            else if (tag == "br")
            {
                this._buf.Add(Br.ToString());
            }
            else if (tag == "img")
            {
                this._buf.Add(Image(a));
            }
            else if (s_inline.Contains(tag))
            {
                this._inline.Add((tag, this._buf.Count, a.GetValueOrDefault("href", "")));
            }
        }

        public void End(string tag)
        {
            if (s_skip.Contains(tag)) { this._skip = Math.Max(0, this._skip - 1); return; }
            if (this._skip > 0)
            {
                return;
            }

            if (this.PreBuf != null)
            {
                if (tag == "pre")
                {
                    var code = string.Concat(this.PreBuf).Trim('\n');
                    this.PreBuf = null;
                    this.Blocks.Add(("```\n" + code + "\n```", null));
                }
                return;
            }
            if (this.TableRows != null)
            {
                if (tag == "table" && this.TableDepth > 0)
                {
                    this.TableDepth--;
                }
                else if (tag == "table")
                {
                    var rows = this.TableRows.Where(r => r.Count > 0).ToList();
                    this.TableRows = null;
                    if (rows.Count > 0)
                    {
                        this.Blocks.Add((Table(rows), null));
                    }
                }
                else if (this.TableDepth == 0 && tag is "td" or "th")
                {
                    if (this.TableRows.Count == 0)
                    {
                        this.TableRows.Add([]);
                    }

                    this.TableRows[^1].Add(string.Concat(this._buf));
                    this._buf = [];
                }
                if (tag is "table" or "tr" or "td" or "th")
                {
                    return;
                }
            }
            if (this.TableRows == null && tag is "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
            {
                this.Flush(tag[1] - '0');
            }
            else if (this.TableRows == null && tag is "ul" or "ol")
            {
                this.Flush();
                if (this._lists.Count > 0)
                {
                    this._lists.RemoveAt(this._lists.Count - 1);
                }
            }
            else if (this.TableRows == null && (tag == "li" || s_block.Contains(tag)))
            {
                this.Flush();
            }
            else
            {
                for (int k = this._inline.Count - 1; k >= 0; k--)
                {
                    var (open, pos, href) = this._inline[k];
                    if (open != tag)
                    {
                        continue;
                    }

                    this._inline.RemoveRange(k, this._inline.Count - k);
                    pos = Math.Min(pos, this._buf.Count);
                    var text = string.Concat(this._buf.Skip(pos));
                    var wrapped = tag switch
                    {
                        "a" => href.Length > 0 && text.Trim().Length > 0 && !href.StartsWith("javascript:") ? $"[{text.Trim()}]({href})" : text,
                        "code" => text.Trim().Length > 0 ? $"`{text}`" : text,
                        _ => Wrap(text, tag is "strong" or "b" ? "**" : "*"),
                    };
                    this._buf.RemoveRange(pos, this._buf.Count - pos);
                    this._buf.Add(wrapped);
                    break;
                }
            }
        }

        public void Data(string data)
        {
            if (this._skip > 0)
            {
                return;
            }

            (this.PreBuf ?? this._buf).Add(data);
        }
    }

    // ---------- plain formats ----------

    private static string Delimited(byte[] data, char delimiter)
    {
        var text = Encoding.UTF8.GetString(data).TrimStart('﻿');
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false, atStart = true, any = false;
        void EndField() { row.Add(field.ToString()); field.Clear(); atStart = true; }
        void EndRow() { if (any) { EndField(); rows.Add(row); } row = []; field.Clear(); any = false; atStart = true; }
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c != '"')
                {
                    field.Append(c);
                }
                else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else
                {
                    quoted = false;
                }

                continue;
            }
            if (c == '"' && atStart) { quoted = true; atStart = false; any = true; }
            else if (c == delimiter) { EndField(); any = true; }
            else if (c is '\n' or '\r') { if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') { i++; } EndRow(); }
            else { field.Append(c); atStart = false; any = true; }
        }
        EndRow();
        return rows.Count > 0 ? Table(rows) + "\n" : "";
    }

    private static string Json(byte[] data)
    {
        try
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(data).TrimStart('﻿'));
            var opts = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            return "```json\n" + JsonSerializer.Serialize(doc.RootElement, opts) + "\n```\n";
        }
        catch (JsonException e) { throw new ShellException(CommandSpec.Message("to-markdown", "invalidFile", ("format", "json"), ("detail", e.Message))); }
    }

    // There is no in-process PDF parser, and running a native one on agent-supplied bytes would reach the host.
    private static string Pdf(byte[] data) => throw new ShellException(
        "PDF is not supported by to-markdown; if a `pdftotext` program is listed in `help`, run: pdftotext -layout FILE.pdf -");
}
