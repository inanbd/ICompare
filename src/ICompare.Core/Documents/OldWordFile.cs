using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ICompare.Core.Text;

namespace ICompare.Core.Documents;

/// <summary>
/// Reads the text of Word files in the format of 1997 to 2003, as it looks when all tracked changes are accepted.
/// Everything is in one long text, and tables say where its parts are and which characters are hidden.
/// </summary>
internal sealed class OldWordFile
{
    private const char CellEnd = '\a';
    private const int PageSize = 512;

    // Where things are in the header.
    private const int TextLength = 0x4C;
    private const int NoteReferences = 0xAA;
    private const int NoteTexts = 0xB2;
    private const int HeaderTexts = 0xF2;
    private const int CharacterPages = 0xFA;
    private const int ParagraphPages = 0x102;
    private const int Pieces = 0x1A2;
    private const int EndnoteReferences = 0x20A;
    private const int EndnoteTexts = 0x212;

    private readonly byte[] _document;
    private readonly byte[] _table;
    private readonly bool _withNumbers;

    /// <summary>The whole text. Deleted and hidden characters are zero.</summary>
    private readonly char[] _text;

    /// <summary>For each character, if its paragraph is in a table, and if it ends a row. Cells end with the same character.</summary>
    private readonly Place[] _places;

    private readonly Dictionary<int, (int Start, int End, string Number)> _notes = [];

    [Flags]
    private enum Place : byte
    {
        Text = 0,
        Table = 1,
        RowEnd = 2,
    }

    private OldWordFile(byte[] file, bool withNumbers)
    {
        var container = new CompoundFile(file);
        if (container.Read("EncryptedPackage") is not null) throw new PasswordException();
        _document = container.Read("WordDocument") ?? throw new InvalidDataException("There is no text in the file.");
        if (_document.Length < 0x200 || ReadUInt16(_document, 0) != 0xA5EC) throw new InvalidDataException("The header is wrong.");
        if (ReadUInt16(_document, 2) < 0xC1) throw new NotSupportedException("The file is from Word 95 or older. Save it with a newer version first.");
        int flags = ReadUInt16(_document, 0x0A);
        if ((flags & 0x100) != 0) throw new PasswordException();
        _table = container.Read((flags & 0x200) != 0 ? "1Table" : "0Table") ?? throw new InvalidDataException("A part of the file is missing.");
        _withNumbers = withNumbers;
        (_text, _places) = ReadText();
    }

    /// <exception cref="PasswordException">The file needs a password.</exception>
    public static ParagraphList Read(byte[] file, bool withNumbers) => new OldWordFile(file, withNumbers).Read();

    private ParagraphList Read()
    {
        // The parts follow each other: text, footnotes, headers, macros, comments, endnotes, text boxes.
        var starts = new int[9];
        for (int i = 0; i < 8; i++) starts[i + 1] = checked(starts[i] + Math.Max(0, ReadInt32(_document, TextLength + 4 * i)));
        ReadNotes(NoteReferences, NoteTexts, starts[1], number => number.ToString(CultureInfo.InvariantCulture));
        ReadNotes(EndnoteReferences, EndnoteTexts, starts[5], number => WordNumbers.Format(number, "lowerRoman"));

        var output = new ParagraphList();
        AddText(output, starts[0], starts[1], "");
        AddText(output, starts[6], starts[7], "");

        // The first six are lines between the text and the notes.
        var margins = new ParagraphList();
        var headers = ReadPositions(HeaderTexts, 0);
        for (int i = 6; i + 1 < headers.Count; i++) AddText(margins, starts[2] + headers[i], starts[2] + headers[i + 1], "");
        output.AddMargins(margins.Lines);
        return output;
    }

    private void ReadNotes(int references, int texts, int start, Func<int, string> format)
    {
        var positions = ReadPositions(references, 2);
        var ranges = ReadPositions(texts, 0);
        for (int i = 0; i + 1 < Math.Min(positions.Count, ranges.Count); i++)
        {
            _notes[positions[i]] = (start + ranges[i], start + ranges[i + 1], _withNumbers ? format(i + 1) : "");
        }
    }

    /// <summary>Adds the paragraphs and tables of a part of the text.</summary>
    /// <param name="noteNumber">What a footnote starts with.</param>
    private void AddText(ParagraphList output, int start, int end, string noteNumber)
    {
        var line = new StringBuilder();
        var cells = new List<List<string>> { new() };
        var fields = new Stack<(StringBuilder Code, bool IsInResult, bool IsHidden)>();
        var notes = new List<(int Start, int End, string Number)>();
        for (int i = Math.Max(0, start); i < Math.Min(end, _text.Length); i++)
        {
            char c = _text[i];
            switch (c)
            {
                // The code of a field, then its result.
                case '\x13':
                    fields.Push((new StringBuilder(), false, false));
                    break;

                case '\x14' when fields.TryPop(out var field):
                    bool isPageNumber = WordFile.IsPageNumber(field.Code.ToString());
                    if (isPageNumber && fields.All(open => open.IsInResult)) line.Append('#');
                    fields.Push((field.Code, true, isPageNumber));
                    break;

                case '\x15':
                    fields.TryPop(out _);
                    break;

                case CellEnd when _places[i] == Place.RowEnd:
                    EndRow();
                    break;

                case CellEnd:
                    EndLine();
                    cells.Add([]);
                    break;

                case '\r' or '\v' or '\f' or '\x0E':
                    EndLine();
                    if (_places[i] == Place.Text) EndRow();
                    break;

                case '\x02' when fields.All(field => field is { IsInResult: true, IsHidden: false }):
                    if (_notes.Remove(i, out var note))
                    {
                        line.Append(note.Number);
                        notes.Add(note);
                    }
                    else if (noteNumber.Length > 0)
                    {
                        line.Append(noteNumber).Append(' ');
                    }

                    break;

                case '\x1E':
                    Append('-');
                    break;

                // Pictures, optional hyphens and the like.
                case < ' ' and not '\t':
                    break;

                default:
                    Append(c);
                    break;
            }
        }

        EndLine();
        EndRow();

        void Append(char c)
        {
            if (fields.Count == 0 || fields.All(field => field is { IsInResult: true, IsHidden: false })) line.Append(c);
            else if (fields.TryPeek(out var field) && !field.IsInResult) field.Code.Append(c);
        }

        void EndLine()
        {
            string text = line.ToString();
            line.Clear();
            if (!string.IsNullOrWhiteSpace(text)) cells[^1].Add(text);
        }

        // Outside of tables, every paragraph is a row of its own.
        void EndRow()
        {
            // Cells with more than one paragraph are read one after the other, like columns.
            if (cells.All(cell => cell.Count <= 1)) output.AddRow(cells.Select(cell => cell.FirstOrDefault() ?? ""));
            else foreach (string text in cells.SelectMany(cell => cell)) output.Add(text);
            cells.Clear();
            cells.Add([]);

            var found = notes.ToList();
            notes.Clear();
            foreach (var note in found) AddText(output, note.Start, note.End, note.Number);
        }
    }

    private (char[] Text, Place[] Places) ReadText()
    {
        var (offset, length) = ReadLocation(Pieces);
        int end = checked(offset + length);

        // Changes that apply to a piece come first. They do not matter for the text.
        while (offset < end && _table[offset] == 1) offset += 3 + ReadUInt16(_table, offset + 1);
        if (offset + 5 > end || _table[offset] != 2) throw new InvalidDataException("The text is damaged.");
        int size = ReadInt32(_table, offset + 1), count = (size - 4) / 12;
        offset += 5;
        if (count < 0 || offset + size > end) throw new InvalidDataException("The text is damaged.");

        var text = new char[Math.Max(0, ReadInt32(_table, offset + 4 * count))];
        var hidden = ReadHiddenRanges();
        var places = new Place[text.Length];
        var tables = ReadParagraphs(0x2416);
        var rowEnds = ReadParagraphs(0x2417);
        for (int i = 0; i < count; i++)
        {
            int first = ReadInt32(_table, offset + 4 * i), next = ReadInt32(_table, offset + 4 * (i + 1));
            uint location = (uint)ReadInt32(_table, offset + 4 * (count + 1) + 8 * i + 2);
            bool isCompressed = (location & 0x40000000) != 0;
            int width = isCompressed ? 1 : 2, position = (int)(location & 0x3FFFFFFF) / (isCompressed ? 2 : 1);
            if (first < 0 || next < first || next > text.Length || position + (long)(next - first) * width > _document.Length) throw new InvalidDataException("The text is damaged.");
            var bytes = _document.AsSpan(position, (next - first) * width);
            (isCompressed ? TextFormat.Windows1252.Encoding : Encoding.Unicode).GetChars(bytes, text.AsSpan(first));

            foreach (var (from, to) in Overlap(hidden, position, position + bytes.Length)) text.AsSpan(first + (from - position) / width, (to - from) / width).Clear();
            foreach (var (from, to) in Overlap(tables, position, position + bytes.Length)) places.AsSpan(first + (from - position) / width, (to - from) / width).Fill(Place.Table);
            foreach (var (from, to) in Overlap(rowEnds, position, position + bytes.Length)) places.AsSpan(first + (from - position) / width, (to - from) / width).Fill(Place.RowEnd);
        }

        return (text, places);
    }

    private static IEnumerable<(int Start, int End)> Overlap(List<(int Start, int End)> ranges, int start, int end)
    {
        int low = 0, high = ranges.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (ranges[middle].End <= start) low = middle + 1;
            else high = middle;
        }

        for (; low < ranges.Count && ranges[low].Start < end; low++) yield return (Math.Max(start, ranges[low].Start), Math.Min(end, ranges[low].End));
    }

    /// <summary>The bytes of characters that were deleted or are hidden.</summary>
    private List<(int Start, int End)> ReadHiddenRanges() => ReadPages(CharacterPages, 1, (page, entry) =>
    {
        const int deleted = 0x0800, vanish = 0x083C;
        int offset = page[entry] * 2;
        return offset > 0 && page.Slice(offset + 1, page[offset]) is var properties && (IsOn(properties, deleted) || IsOn(properties, vanish));
    });

    /// <summary>The bytes of paragraphs with a property.</summary>
    private List<(int Start, int End)> ReadParagraphs(int property) => ReadPages(ParagraphPages, 13, (page, entry) =>
    {
        int offset = page[entry] * 2;
        if (offset == 0) return false;
        int size = page[offset] == 0 ? page[++offset] * 2 : page[offset] * 2 - 1;

        // The first two bytes are the style.
        return size > 2 && IsOn(page.Slice(offset + 3, size - 2), property);
    });

    private delegate bool PageCheck(ReadOnlySpan<byte> page, int entry);

    /// <summary>Goes through pages that list ranges of bytes and their properties.</summary>
    /// <param name="entrySize">The size of the entries that say where the properties are.</param>
    private List<(int Start, int End)> ReadPages(int header, int entrySize, PageCheck check)
    {
        var ranges = new List<(int Start, int End)>();
        var (offset, length) = ReadLocation(header);
        int count = (length - 4) / 8;
        for (int i = 0; i < count; i++)
        {
            long start = (ReadInt32(_table, offset + 4 * (count + 1) + 4 * i) & 0x3FFFFF) * (long)PageSize;
            if (start + PageSize > _document.Length) continue;
            var page = _document.AsSpan((int)start, PageSize);
            int entries = page[PageSize - 1];
            if (4 * (entries + 1) + entrySize * entries >= PageSize) continue;
            for (int entry = 0; entry < entries; entry++)
            {
                try
                {
                    if (check(page, 4 * (entries + 1) + entrySize * entry)) ranges.Add((ReadInt32(page, 4 * entry), ReadInt32(page, 4 * (entry + 1))));
                }
                catch (ArgumentOutOfRangeException)
                {
                    // The text can still be read if a property is damaged.
                }
            }
        }

        ranges.Sort();
        return ranges;
    }

    private static bool IsOn(ReadOnlySpan<byte> properties, int property)
    {
        while (properties.Length >= 3)
        {
            int code = ReadUInt16(properties, 0);
            if (code == property) return (properties[2] & 1) != 0;
            int size = (code >> 13) switch
            {
                0 or 1 => 1,
                2 or 4 or 5 => 2,
                3 => 4,
                7 => 3,
                _ => code == 0xD608 ? ReadUInt16(properties, 2) + 1 : properties[2] + 1,
            };
            if (properties.Length <= 2 + size) return false;
            properties = properties[(2 + size)..];
        }

        return false;
    }

    /// <summary>Reads a list of positions in the text.</summary>
    /// <param name="dataSize">How many bytes there are for each position besides it.</param>
    private List<int> ReadPositions(int header, int dataSize)
    {
        var (offset, length) = ReadLocation(header);
        var positions = new List<int>();
        for (int i = 0; i < (length + dataSize) / (4 + dataSize); i++) positions.Add(ReadInt32(_table, offset + 4 * i));
        return positions;
    }

    private (int Offset, int Length) ReadLocation(int header)
    {
        int offset = ReadInt32(_document, header), length = ReadInt32(_document, header + 4);
        return length <= 0 || offset < 0 || offset + (long)length > _table.Length ? (0, 0) : (offset, length);
    }

    private static int ReadInt32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);

    private static int ReadUInt16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
}
