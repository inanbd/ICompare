using System.IO;
using System.IO.Compression;

namespace ICompare.Core.Tests.Documents;

/// <summary>Creates Word files for tests. The tests of the app use it too.</summary>
internal static class WordWriter
{
    private const string Main = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Package = "http://schemas.openxmlformats.org/package/2006";
    private const string Content = "application/vnd.openxmlformats-officedocument.wordprocessingml";

    /// <summary>Writes a file with simple paragraphs.</summary>
    public static void WriteText(string path, params string[] paragraphs) => Write(path, string.Concat(paragraphs.Select(P)));

    public static string P(string text) => $"<w:p>{R(text)}</w:p>";

    public static string R(string text) => $"<w:r><w:t xml:space=\"preserve\">{text}</w:t></w:r>";

    /// <summary>A paragraph that belongs to list 1.</summary>
    public static string Item(string text, int level = 0) => $"<w:p><w:pPr><w:numPr><w:ilvl w:val=\"{level}\"/><w:numId w:val=\"1\"/></w:numPr></w:pPr>{R(text)}</w:p>";

    /// <summary>Writes the smallest file that Word opens.</summary>
    /// <param name="body">What is inside of w:body.</param>
    /// <param name="parts">Other parts by their type, such as "footnotes", with the content of their root element.</param>
    public static void Write(string path, string body, params (string Type, string Content)[] parts)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        Add("[Content_Types].xml",
            $"""<Types xmlns="{Package}/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/word/document.xml" ContentType="{Content}.document.main+xml"/>{string.Concat(parts.Select(part => $"<Override PartName=\"/word/{part.Type}.xml\" ContentType=\"{Content}.{part.Type}+xml\"/>"))}</Types>""");
        Add("_rels/.rels", $"""<Relationships xmlns="{Package}/relationships"><Relationship Id="rId1" Type="{Office}/officeDocument" Target="word/document.xml"/></Relationships>""");
        Add("word/_rels/document.xml.rels",
            $"""<Relationships xmlns="{Package}/relationships">{string.Concat(parts.Select(part => $"<Relationship Id=\"{part.Type}\" Type=\"{Office}/{part.Type}\" Target=\"{part.Type}.xml\"/>"))}</Relationships>""");
        Add("word/document.xml", $"""<w:document xmlns:w="{Main}" xmlns:r="{Office}"><w:body>{body}</w:body></w:document>""");
        foreach (var (type, content) in parts)
        {
            string root = type switch { "header" => "hdr", "footer" => "ftr", _ => type };
            Add($"word/{type}.xml", $"""<w:{root} xmlns:w="{Main}">{content}</w:{root}>""");
        }

        void Add(string name, string text)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(text);
        }
    }
}
