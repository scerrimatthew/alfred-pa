using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Alfred.Functions.Services.Pdf;

/// <summary>
/// Plain text from office documents teachers attach on the MySchool portal — the daily
/// Literacy notes are LibreOffice .odt files. OpenDocument (.odt/.odp) and Office Open XML
/// (.docx/.pptx) are zip archives of XML, so no extra library is needed: read the content
/// part(s), one line per paragraph. Unreadable or unsupported input gives an empty string.
/// </summary>
public static class OfficeDocumentTextExtractor
{
    // Extensions this extractor reads (with the dot; matched case-insensitively)
    public static readonly IReadOnlySet<string> SupportedExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".odt", ".odp", ".docx", ".pptx" };

    // Budgets against zip bombs (a tiny, highly compressed file can declare gigabytes of XML) and
    // runaway output. A content part bigger than MaxPartBytes (uncompressed) is skipped; reading
    // stops once the parts read add up to MaxTotalBytes or MaxParts slides; the text returned is
    // cut at MaxOutputChars — plenty for a class note, and safe to hand to the summarizer.
    // (.NET enforces an entry's declared length while reading, so the declared sizes are real.)
    internal const long MaxPartBytes = 8 * 1024 * 1024;
    internal const long MaxTotalBytes = 16 * 1024 * 1024;
    internal const int MaxParts = 200;
    internal const int MaxOutputChars = 50_000;
    // Real documents nest a few dozen elements deep; a part deeper than this is hostile (deep
    // nesting overflows the stack in the recursive text walk — uncatchable, it kills the worker —
    // and makes the per-element ancestor checks slow), so it's skipped without being parsed
    internal const int MaxElementDepth = 128;
    internal const string TruncationMarker = "\n[…document truncated]";

    private const string OdfTextNs = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string DrawingNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string OdfOfficeNs = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";

    private const string MarkupCompatibilityNs = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    private static readonly System.Text.RegularExpressions.Regex WhitespaceRun = new(@"\s+", System.Text.RegularExpressions.RegexOptions.Compiled);

    // Nested in a text:p/text:h without a text:note in between
    private static bool IsInlineInOdfParagraph(XmlNode node)
    {
        for (var parent = node.ParentNode; parent is XmlElement e; parent = e.ParentNode)
        {
            if (e.NamespaceURI != OdfTextNs) continue;
            if (e.LocalName == "note") return false;
            if (e.LocalName is "p" or "h") return true;
        }
        return false;
    }

    private static XmlReaderSettings SafeReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxPartBytes,
    };

    // A streaming pre-pass (no DOM, no recursion): true when any element nests deeper than MaxElementDepth
    private static bool ExceedsMaxDepth(MemoryStream buffer)
    {
        buffer.Position = 0;
        using var reader = XmlReader.Create(buffer, SafeReaderSettings());
        while (reader.Read())
        {
            if (reader.Depth > MaxElementDepth) return true;
        }
        return false;
    }

    private static bool HasAncestor(XmlNode node, string ns, params string[] localNames)
    {
        for (var parent = node.ParentNode; parent is XmlElement e; parent = e.ParentNode)
        {
            if (e.NamespaceURI == ns && localNames.Contains(e.LocalName)) return true;
        }
        return false;
    }

    public static bool IsSupported(string extension) => SupportedExtensions.Contains(extension);

    public static string ExtractText(byte[] bytes, string extension)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var text = extension.ToLowerInvariant() switch
            {
                ".odt" or ".odp" => ReadParts(zip, ["content.xml"], OdfParagraphs),
                ".docx" => ReadParts(zip, ["word/document.xml"], WordParagraphs),
                ".pptx" => ReadParts(zip, SlideParts(zip), SlideParagraphs),
                _ => string.Empty,
            };
            return text.Trim();
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException or IOException)
        {
            return string.Empty;
        }
    }

    // Slides by their file number: ppt/slides/slide1.xml, slide2.xml, … (numeric, not alphabetical).
    // That's authoring order; a deck reordered later may read in a different order than it shows
    private static List<string> SlideParts(ZipArchive zip) =>
        zip.Entries
            .Select(e => e.FullName)
            .Where(n => n.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase)
                && n.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                && !n.Contains("/_rels/", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => int.TryParse(n["ppt/slides/slide".Length..^".xml".Length], out var i) ? i : int.MaxValue)
            .ThenBy(n => n, StringComparer.Ordinal)
            .ToList();

    private static string ReadParts(ZipArchive zip, IEnumerable<string> partNames, Func<XmlDocument, IEnumerable<(string Text, bool Cut)>> paragraphs)
    {
        var output = new StringBuilder();
        long bytesRead = 0;
        var partsRead = 0;
        foreach (var name in partNames)
        {
            var entry = zip.GetEntry(name);
            if (entry is null || entry.Length > MaxPartBytes) continue;
            if (partsRead >= MaxParts || bytesRead + entry.Length > MaxTotalBytes) break;
            bytesRead += entry.Length;
            partsRead++;

            // Buffer the part (at most MaxPartBytes) so it can be depth-checked before it's parsed
            using var buffer = new MemoryStream();
            using (var stream = entry.Open()) stream.CopyTo(buffer);
            if (ExceedsMaxDepth(buffer)) continue;
            buffer.Position = 0;

            // Whitespace-only text nodes matter: LibreOffice puts the space between two differently
            // formatted words in its own node, and dropping it glues the words together
            var xml = new XmlDocument { XmlResolver = null, PreserveWhitespace = true };
            using var reader = XmlReader.Create(buffer, SafeReaderSettings());
            xml.Load(reader);
            foreach (var (line, cut) in paragraphs(xml))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (output.Length > 0) output.Append('\n');
                output.Append(line);
                // A paragraph whose walk stopped at the budget was cut, even if trimming its
                // trailing whitespace brought it back under — say so either way
                if (output.Length > MaxOutputChars || cut)
                {
                    return output.ToString(0, Math.Min(output.Length, MaxOutputChars)).TrimEnd() + TruncationMarker;
                }
            }
        }
        return output.ToString();
    }

    // ODF: text:p and text:h are paragraphs/headings (list items and table cells contain them too)
    private static IEnumerable<(string Text, bool Cut)> OdfParagraphs(XmlDocument xml)
    {
        foreach (XmlElement p in xml.GetElementsByTagName("*"))
        {
            if (p.NamespaceURI != OdfTextNs || (p.LocalName != "p" && p.LocalName != "h")) continue;
            // A paragraph inside another (a text box or frame anchored in it) is read inline with
            // its parent, so it isn't repeated as a line of its own — except footnote bodies,
            // which the inline read skips and so stay lines of their own
            if (IsInlineInOdfParagraph(p)) continue;
            // Tracked changes hold deleted text (and change metadata) — not live content;
            // comments are the teacher's annotations, not the note
            if (HasAncestor(p, OdfTextNs, "tracked-changes") || HasAncestor(p, OdfOfficeNs, "annotation")) continue;
            var sb = new StringBuilder();
            var endsWithCollapsedSpace = false;
            AppendOdf(p, sb, ref endsWithCollapsedSpace);
            yield return (sb.ToString().Trim(), sb.Length > MaxOutputChars);
        }
    }

    // endsWithCollapsedSpace: the text so far ends in a space that came from collapsed text
    // (not text:s), so a following text node's leading whitespace is part of the same run
    private static void AppendOdf(XmlNode node, StringBuilder sb, ref bool endsWithCollapsedSpace)
    {
        foreach (XmlNode child in node.ChildNodes)
        {
            // No single paragraph grows past the output budget, whatever its shape
            if (sb.Length > MaxOutputChars) return;

            if (child is XmlText or XmlWhitespace or XmlSignificantWhitespace)
            {
                // ODF collapses whitespace in text (newlines/indentation included) to one space,
                // across element boundaries too; only text:s, text:tab and text:line-break add more
                var text = WhitespaceRun.Replace(child.Value ?? "", " ");
                if (endsWithCollapsedSpace && text.StartsWith(' ')) text = text[1..];
                if (text.Length == 0) continue;
                sb.Append(text);
                endsWithCollapsedSpace = text.EndsWith(' ');
            }
            else if (child is XmlElement e && e.NamespaceURI == OdfTextNs)
            {
                switch (e.LocalName)
                {
                    case "s":
                        var count = int.TryParse(e.GetAttribute("c", OdfTextNs), out var c) ? Math.Clamp(c, 1, 100) : 1;
                        sb.Append(' ', count);
                        endsWithCollapsedSpace = false;
                        break;
                    case "tab": sb.Append('\t'); endsWithCollapsedSpace = false; break;
                    case "line-break": sb.Append('\n'); endsWithCollapsedSpace = false; break;
                    // Footnote/endnote bodies are extra paragraphs, not inline text; tracked
                    // changes hold deleted text
                    case "note" or "tracked-changes": break;
                    default: AppendOdf(e, sb, ref endsWithCollapsedSpace); break;
                }
            }
            else if (child is XmlElement other)
            {
                // Comments (office:annotation, with their author/date) aren't part of the note
                if (other.NamespaceURI == OdfOfficeNs && other.LocalName is "annotation" or "annotation-end") continue;
                AppendOdf(other, sb, ref endsWithCollapsedSpace);
            }
        }
    }

    // One pass over the paragraph's subtree (depth ≤ MaxElementDepth, so recursion is bounded),
    // appending each text node exactly once — only text directly inside a w:t/a:t counts, so a
    // w:t nested in a w:t can't multiply its text the way InnerText-per-element did. Stops once
    // the paragraph alone passes MaxOutputChars.
    private static void AppendRuns(XmlNode node, StringBuilder sb, string tNs, string tName,
        (string Name, string Ns)? tab, (string Name, string Ns)? lineBreak)
    {
        foreach (XmlNode child in node.ChildNodes)
        {
            if (sb.Length > MaxOutputChars) return;

            if (child is XmlText or XmlWhitespace or XmlSignificantWhitespace)
            {
                if (child.ParentNode is XmlElement parent && parent.LocalName == tName && parent.NamespaceURI == tNs)
                {
                    sb.Append(child.Value);
                }
            }
            else if (child is XmlElement e)
            {
                // mc:AlternateContent carries the same content twice (Choice + Fallback): read the Choice only
                if (e.LocalName == "Fallback" && e.NamespaceURI == MarkupCompatibilityNs) continue;

                // (w:tabs/w:tab in paragraph properties are tab-stop definitions, not tabs)
                if (tab is { } t && e.LocalName == t.Name && e.NamespaceURI == t.Ns && e.ParentNode?.LocalName != "tabs") sb.Append('\t');
                else if (lineBreak is { } b && e.LocalName == b.Name && e.NamespaceURI == b.Ns) sb.Append('\n');

                AppendRuns(e, sb, tNs, tName, tab, lineBreak);
            }
        }
    }

    // Word: w:p paragraphs made of w:t runs, with w:tab / w:br
    private static IEnumerable<(string Text, bool Cut)> WordParagraphs(XmlDocument xml) =>
        ParagraphsOf(xml, WordNs, "p", WordNs, "t", tab: ("tab", WordNs), lineBreak: ("br", WordNs));

    // PowerPoint: a:p paragraphs of a:t runs, with a:br
    private static IEnumerable<(string Text, bool Cut)> SlideParagraphs(XmlDocument xml) =>
        ParagraphsOf(xml, DrawingNs, "p", DrawingNs, "t", tab: null, lineBreak: ("br", DrawingNs));

    private static IEnumerable<(string Text, bool Cut)> ParagraphsOf(XmlDocument xml, string pNs, string pName, string tNs, string tName,
        (string Name, string Ns)? tab, (string Name, string Ns)? lineBreak)
    {
        foreach (XmlElement p in xml.GetElementsByTagName(pName, pNs))
        {
            // A paragraph inside another (text-box content) is read inline with its parent
            if (HasAncestor(p, pNs, pName)) continue;

            var sb = new StringBuilder();
            AppendRuns(p, sb, tNs, tName, tab, lineBreak);
            yield return (sb.ToString().Trim(), sb.Length > MaxOutputChars);
        }
    }
}
