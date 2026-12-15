using System.IO.Compression;
using System.Text;

namespace Alfred.Functions.Tests.Support;

// Builds real (minimal) OpenDocument / Office Open XML zip packages in memory
internal static class OfficeDocs
{
    public const string OdfNamespaces =
        "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" " +
        "xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" " +
        "xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\" " +
        "xmlns:draw=\"urn:oasis:names:tc:opendocument:xmlns:drawing:1.0\" " +
        "xmlns:presentation=\"urn:oasis:names:tc:opendocument:xmlns:presentation:1.0\" " +
        "xmlns:dc=\"http://purl.org/dc/elements/1.1/\"";

    public const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    public const string DrawingNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
    public const string PresentationNs = "http://schemas.openxmlformats.org/presentationml/2006/main";

    public static byte[] Zip(params (string Name, string Content)[] parts)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in parts)
            {
                var entry = zip.CreateEntry(name);
                using var stream = entry.Open();
                var bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }

    // A text document: body is the inner XML of <office:text>
    public static byte[] Odt(string textBody) => Zip(
        ("mimetype", "application/vnd.oasis.opendocument.text"),
        ("content.xml",
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><office:document-content {OdfNamespaces}><office:body><office:text>{textBody}</office:text></office:body></office:document-content>"));

    // A presentation: body is the inner XML of <office:presentation>
    public static byte[] Odp(string presentationBody) => Zip(
        ("mimetype", "application/vnd.oasis.opendocument.presentation"),
        ("content.xml",
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><office:document-content {OdfNamespaces}><office:body><office:presentation>{presentationBody}</office:presentation></office:body></office:document-content>"));

    // body is the inner XML of <w:body>
    public static byte[] Docx(string body) => Zip(
        ("[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>"),
        ("word/document.xml", $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document xmlns:w=\"{WordNs}\"><w:body>{body}</w:body></w:document>"));

    // One slide part: paragraphs are inner XML of a single <p:txBody>
    public static string Slide(string paragraphs) =>
        $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><p:sld xmlns:p=\"{PresentationNs}\" xmlns:a=\"{DrawingNs}\"><p:cSld><p:spTree><p:sp><p:txBody>{paragraphs}</p:txBody></p:sp></p:spTree></p:cSld></p:sld>";
}
