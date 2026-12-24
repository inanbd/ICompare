using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using ICompare.Core.Archives;

namespace ICompare.Core.Documents;

/// <summary>
/// Reads the text of Word files since 2007, as it looks when all tracked changes are accepted. Only text counts,
/// and not how it looks.
/// </summary>
internal sealed class WordFile
{
    // Text files can be larger, but not what is held in memory.
    private const long MaxCharacters = 1L << 30;

    /// <summary>Damaged files can have elements that are nested without end.</summary>
    private const int MaxDepth = 300;

    private readonly ZipArchive _package;
    private readonly bool _withNumbers;
    private readonly string _path;
    private readonly Dictionary<string, (string Type, string Target)> _parts;
    private readonly XNamespace _w;
    private readonly WordNumbers? _numbers;
    private readonly Dictionary<(string Kind, string Id), XElement> _notes = [];
    private int _footnotes, _endnotes;

    private WordFile(ZipArchive package, bool withNumbers)
    {
        _package = package;
        _withNumbers = withNumbers;
        _path = ReadRelations("").Values.FirstOrDefault(part => part.Type == "officeDocument").Target
            ?? throw new InvalidDataException("There is no text in the file.");
        _parts = ReadRelations(_path);
        using var reader = OpenPart(_path);
        reader.MoveToContent();
        _w = reader.NamespaceURI;
        if (withNumbers) _numbers = new WordNumbers(_w, ReadPart("numbering"), ReadPart("styles"));
        ReadNotes("footnote");
        ReadNotes("endnote");
    }

    /// <summary>True if the names of the files in a ZIP archive are those of a Word file.</summary>
    public static bool Is(IEnumerable<string> names) =>
        names.Any(name => name.StartsWith("word/document", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));

    /// <param name="withNumbers">Include the numbers of lists and footnotes, which Word counts by itself.</param>
    public static ParagraphList Read(Stream file, bool withNumbers, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        using var package = new ZipArchive(file);
        return new WordFile(package, withNumbers).Read(progress, cancellationToken);
    }

    /// <summary>The value of a property that is either on or off.</summary>
    internal static bool IsOn(XElement property) => property.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "val")?.Value is not ("0" or "false" or "off");

    /// <summary>True for fields that are different on every page, or when there are more pages.</summary>
    internal static bool IsPageNumber(string? code) =>
        code?.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()?.ToUpperInvariant()
            is "PAGE" or "NUMPAGES" or "SECTIONPAGES";

    private ParagraphList Read(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var output = new ParagraphList();
        var text = new Story(this, output, "");
        var sections = new List<XElement>();
        long size = Math.Max(1, FindPart(_path)!.Length);
        using var stream = FindPart(_path)!.Open();
        using var counter = new CountingStream(stream);
        using var reader = CreateReader(counter);

        // The body can be large, so only one paragraph or table of it is in memory at a time.
        reader.MoveToContent();
        if (!reader.ReadToDescendant("body", _w.NamespaceName)) throw new InvalidDataException("There is no text in the file.");
        bool isInside = reader.Read();
        while (isInside && !reader.EOF && reader.NodeType != XmlNodeType.EndElement)
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                isInside = reader.Read();
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(Math.Min(1, (double)counter.Count / size));
            var block = (XElement)XNode.ReadFrom(reader);
            sections.AddRange(block.DescendantsAndSelf(_w + "sectPr"));
            text.AddBlock(block, 0);
        }

        text.End();
        output.AddMargins(ReadMargins(sections));
        return output;
    }

    /// <summary>The lines of the headers and footers that are in use.</summary>
    private List<string> ReadMargins(List<XElement> sections)
    {
        bool hasEvenPages = ReadPart("settings")?.Element(_w + "evenAndOddHeaders") is { } setting && IsOn(setting);
        var lines = new List<string>();
        foreach (string kind in (ReadOnlySpan<string>)["header", "footer"])
        {
            var read = new HashSet<string>();
            foreach (var section in sections)
            {
                bool hasFirstPage = section.Element(_w + "titlePg") is { } title && IsOn(title);
                foreach (var reference in section.Elements(_w + $"{kind}Reference"))
                {
                    string? type = reference.Attribute(_w + "type")?.Value;
                    if ((type == "first" && !hasFirstPage) || (type == "even" && !hasEvenPages)) continue;
                    string? id = reference.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "id")?.Value;
                    if (id is null || !_parts.TryGetValue(id, out var part) || !read.Add(part.Target)) continue;
                    var story = new ParagraphList();
                    var text = new Story(this, story, "");
                    foreach (var block in LoadPart(part.Target)?.Elements() ?? []) text.AddBlock(block, 0);
                    text.End();
                    lines.AddRange(story.Lines);
                }
            }
        }

        return lines;
    }

    private void ReadNotes(string kind)
    {
        foreach (var note in ReadPart($"{kind}s")?.Elements(_w + kind) ?? [])
        {
            // Others are lines between the text and the notes.
            if (note.Attribute(_w + "id")?.Value is { } id && note.Attribute(_w + "type")?.Value is null or "normal") _notes[(kind, id)] = note;
        }
    }

    /// <summary>What a part of the file refers to, by its identifiers.</summary>
    private Dictionary<string, (string Type, string Target)> ReadRelations(string part)
    {
        int slash = part.LastIndexOf('/') + 1;
        var relations = new Dictionary<string, (string, string)>();
        foreach (var relation in LoadPart($"{part[..slash]}_rels/{part[slash..]}.rels")?.Elements() ?? [])
        {
            if (relation.Attribute("Id")?.Value is not { } id || relation.Attribute("Target")?.Value is not { } target) continue;
            if (relation.Attribute("TargetMode")?.Value == "External") continue;
            string type = relation.Attribute("Type")?.Value ?? "";
            relations[id] = (type[(type.LastIndexOf('/') + 1)..], Combine(part[..slash], target));
        }

        return relations;

        static string Combine(string folder, string target)
        {
            var names = new List<string>();
            foreach (string name in (target.StartsWith('/') ? target : folder + target).Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (name == ".." && names.Count > 0) names.RemoveAt(names.Count - 1);
                else if (name is not ("." or "..")) names.Add(name);
            }

            return string.Join('/', names);
        }
    }

    private XElement? ReadPart(string type) => _parts.Values.FirstOrDefault(part => part.Type == type).Target is { } path ? LoadPart(path) : null;

    private XElement? LoadPart(string path)
    {
        if (FindPart(path) is null) return null;
        using var reader = OpenPart(path);
        return XElement.Load(reader, LoadOptions.PreserveWhitespace);
    }

    private XmlReader OpenPart(string path) =>
        CreateReader(FindPart(path)?.Open() ?? throw new InvalidDataException($"A part of the file is missing: {path}"));

    // Some programs write names with other slashes or in upper case.
    private ZipArchiveEntry? FindPart(string path) =>
        _package.GetEntry(path) ?? _package.Entries.FirstOrDefault(entry => entry.FullName.Replace('\\', '/').TrimStart('/').Equals(path, StringComparison.OrdinalIgnoreCase));

    private static XmlReader CreateReader(Stream stream) => XmlReader.Create(stream, new XmlReaderSettings
    {
        CheckCharacters = false,
        CloseInput = true,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        MaxCharactersInDocument = MaxCharacters,
    });

    /// <summary>Knows how much of a file has been read.</summary>
    private sealed class CountingStream(Stream stream) : ReadStream
    {
        public long Count { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            int count = stream.Read(buffer);
            Count += count;
            return count;
        }
    }

    /// <summary>Text that belongs together, such as the body, a header, a footnote or a cell.</summary>
    /// <param name="numberOfNote">For footnotes, the number that they start with.</param>
    private sealed class Story(WordFile file, ParagraphList output, string numberOfNote)
    {
        private sealed class Field
        {
            public StringBuilder Code { get; } = new();
            public bool IsInResult { get; set; }
            public bool IsHidden { get; set; }
        }

        private readonly XNamespace _w = file._w;
        private readonly StringBuilder _line = new();
        private readonly List<(string Number, XElement Note)> _notes = [];

        /// <summary>What was found inside a paragraph, but has paragraphs of its own.</summary>
        private readonly ParagraphList _boxes = new();

        // Fields can begin in one paragraph and end in another, like a table of contents.
        private readonly Stack<Field> _fields = [];

        /// <summary>Must be called after the last block.</summary>
        public void End()
        {
            EndLine();
            AddNotes();
        }

        public void AddBlock(XElement block, int depth)
        {
            if (depth > MaxDepth) throw new InvalidDataException("The file is nested too deeply.");
            if (block.Name.Namespace != _w && block.Name.LocalName is not ("AlternateContent" or "oMathPara")) return;
            switch (block.Name.LocalName)
            {
                case "p":
                    AddParagraph(block, depth);
                    break;

                case "tbl":
                    EndLine();
                    foreach (var row in GetRows(block, depth)) AddRow(row, depth);
                    AddNotes();
                    break;

                case "AlternateContent":
                    foreach (var child in GetPreferred(block)) AddBlock(child, depth + 1);
                    break;

                case "oMathPara":
                    AddContent(block, depth + 1);
                    EndLine();
                    break;

                case "sdt" or "sdtContent" or "customXml" or "ins" or "moveTo":
                    foreach (var child in block.Elements()) AddBlock(child, depth + 1);
                    break;
            }
        }

        private void AddParagraph(XElement paragraph, int depth)
        {
            var properties = paragraph.Element(_w + "pPr");
            var mark = properties?.Element(_w + "rPr");
            bool isJoined = mark is not null && (mark.Element(_w + "del") ?? mark.Element(_w + "moveFrom")) is not null;

            // A paragraph that is gone does not count, but one that was joined with the next one does.
            int start = _line.Length;
            foreach (var child in paragraph.Elements()) AddContent(child, depth + 1);
            if (isJoined) return;

            string number = file._numbers?.Next(properties) ?? "";
            if (number.Length > 0 && _line.Length > start) _line.Insert(start, number + " ");
            EndLine();
            AddNotes();
        }

        private void AddContent(XElement element, int depth)
        {
            if (depth > MaxDepth) throw new InvalidDataException("The file is nested too deeply.");
            string name = element.Name.LocalName;
            if (element.Name.Namespace != _w)
            {
                // Formulas, and drawings that can have text in them.
                if (name == "AlternateContent") foreach (var child in GetPreferred(element)) AddContent(child, depth + 1);
                else if (name == "t") Append(element.Value);
                else if (name == "den") AddFormulaPart("/");
                else if (name == "sup") AddFormulaPart("^");
                else if (name == "sub") AddFormulaPart("_");
                else if (!name.EndsWith("Pr", StringComparison.Ordinal)) foreach (var child in element.Elements()) AddContent(child, depth + 1);
                return;
            }

            switch (name)
            {
                case "r":
                    if (element.Element(_w + "rPr")?.Element(_w + "vanish") is not { } hidden || !IsOn(hidden)) goto default;
                    foreach (var field in element.Elements(_w + "fldChar")) AddContent(field, depth + 1);
                    break;

                case "t":
                    Append(element.Value);
                    break;

                case "tab" or "ptab":
                    Append("\t");
                    break;

                case "cr":
                case "br" when element.Attribute(_w + "type")?.Value is null or "textWrapping":
                    if (IsVisible) EndLine();
                    break;

                case "noBreakHyphen":
                    Append("-");
                    break;

                case "sym":
                    Append(ReadSymbol(element.Attribute(_w + "char")?.Value));
                    break;

                case "footnoteReference":
                    AddNote("footnote", element, () => (++file._footnotes).ToString(CultureInfo.InvariantCulture));
                    break;

                case "endnoteReference":
                    AddNote("endnote", element, () => WordNumbers.Format(++file._endnotes, "lowerRoman"));
                    break;

                case "footnoteRef" or "endnoteRef":
                    if (numberOfNote.Length > 0) Append(numberOfNote + " ");
                    break;

                case "fldChar":
                    AddFieldMark(element);
                    break;

                case "instrText":
                    if (_fields.TryPeek(out var current) && !current.IsInResult) current.Code.Append(element.Value);
                    break;

                case "fldSimple":
                    if (IsPageNumber(element.Attribute(_w + "instr")?.Value)) Append("#");
                    else goto default;
                    break;

                case "txbxContent":
                    var box = new Story(file, _boxes, "");
                    foreach (var block in element.Elements()) box.AddBlock(block, depth + 1);
                    box.End();
                    break;

                // What was deleted, properties, and the pronunciation above the text.
                case "del" or "moveFrom" or "delText" or "delInstrText" or "rt" or "br" or "softHyphen":
                    break;

                case "sectPr" or "pPr" or "rPr" or "sdtPr" or "sdtEndPr" or "smartTagPr" or "customXmlPr" or "rubyPr" or "ffData":
                    break;

                default:
                    foreach (var child in element.Elements()) AddContent(child, depth + 1);
                    break;
            }

            void AddFormulaPart(string sign)
            {
                Append(sign);
                foreach (var child in element.Elements()) AddContent(child, depth + 1);
            }
        }

        /// <summary>False inside of the code of a field.</summary>
        private bool IsVisible => _fields.All(open => open is { IsInResult: true, IsHidden: false });

        private void Append(string text)
        {
            if (_fields.Count == 0 || IsVisible) _line.Append(text);
        }

        private void AddFieldMark(XElement element)
        {
            switch (element.Attribute(_w + "fldCharType")?.Value)
            {
                case "begin":
                    // Boxes to tick have no text of their own.
                    if (element.Element(_w + "ffData")?.Element(_w + "checkBox") is { } box)
                    {
                        Append((box.Element(_w + "checked") ?? box.Element(_w + "default")) is { } state && IsOn(state) ? "☒" : "☐");
                    }

                    _fields.Push(new Field());
                    break;

                case "separate" when _fields.TryPeek(out var field):
                    field.IsInResult = true;
                    if (!IsPageNumber(field.Code.ToString())) break;
                    Append("#");
                    field.IsHidden = true;
                    break;

                case "end":
                    _fields.TryPop(out _);
                    break;
            }
        }

        private void AddNote(string kind, XElement reference, Func<string> count)
        {
            if (!IsVisible) return;
            bool hasOwnMark = reference.Attribute(_w + "customMarkFollows")?.Value is not (null or "0" or "false" or "off");
            string number = hasOwnMark || !file._withNumbers ? "" : count();
            Append(number);
            if (reference.Attribute(_w + "id")?.Value is { } id && file._notes.Remove((kind, id), out var note)) _notes.Add((number, note));
        }

        private void AddNotes()
        {
            output.AddRange(_boxes);
            _boxes.Clear();
            foreach (var (number, note) in _notes)
            {
                var story = new Story(file, output, number);
                foreach (var block in note.Elements()) story.AddBlock(block, 0);
                story.End();
            }

            _notes.Clear();
        }

        private void EndLine()
        {
            output.Add(_line.ToString());
            _line.Clear();
        }

        private IEnumerable<XElement> GetRows(XElement table, int depth)
        {
            if (depth > MaxDepth) throw new InvalidDataException("The file is nested too deeply.");
            foreach (var child in table.Elements())
            {
                if (child.Name == _w + "tr")
                {
                    if (child.Element(_w + "trPr")?.Element(_w + "del") is null) yield return child;
                }
                else if (child.Name.LocalName is "sdt" or "sdtContent" or "customXml" or "ins" or "moveTo")
                {
                    foreach (var row in GetRows(child, depth + 1)) yield return row;
                }
            }
        }

        private IEnumerable<XElement> GetCells(XElement row, int depth)
        {
            if (depth > MaxDepth) throw new InvalidDataException("The file is nested too deeply.");
            foreach (var child in row.Elements())
            {
                if (child.Name == _w + "tc") yield return child;
                else if (child.Name.LocalName is "sdt" or "sdtContent" or "customXml") foreach (var cell in GetCells(child, depth + 1)) yield return cell;
            }
        }

        private void AddRow(XElement row, int depth)
        {
            var cells = new List<ParagraphList>();
            foreach (var cell in GetCells(row, depth))
            {
                var content = new ParagraphList();
                var story = new Story(file, content, "");
                foreach (var block in cell.Elements()) story.AddBlock(block, depth + 1);
                story.EndLine();

                // Notes come after the row, so that they do not tear it apart.
                content.AddRange(story._boxes);
                _notes.AddRange(story._notes);
                cells.Add(content);
            }

            // Cells with more than one paragraph are read one after the other, like columns.
            if (cells.All(cell => cell.Lines.Count <= 1)) output.AddRow(cells.Select(cell => cell.Lines.FirstOrDefault() ?? ""));
            else cells.ForEach(output.AddRange);
        }

        /// <summary>Word writes new things twice, the second time in a way that old versions understand.</summary>
        private static IEnumerable<XElement> GetPreferred(XElement alternatives) =>
            (alternatives.Elements().FirstOrDefault(element => element.Name.LocalName == "Choice") ?? alternatives.Elements().FirstOrDefault())?.Elements() ?? [];

        /// <summary>Characters of fonts with signs instead of letters. Only the common ones can be shown.</summary>
        private static string ReadSymbol(string? code)
        {
            if (!int.TryParse(code, NumberStyles.HexNumber, null, out int number) || number is <= 0 or > 0xFFFF) return "";
            return (number | 0xF000) switch
            {
                0xF0B7 or 0xF0A7 => "•",
                0xF0E0 => "→",
                0xF0DF => "←",
                0xF0FC => "✓",
                0xF0FB => "✗",
                0xF0FE or 0xF078 => "☒",
                0xF0A8 or 0xF06F => "☐",
                _ => ((char)number).ToString(),
            };
        }
    }
}
