using System.Globalization;
using System.Text;
using ICompare.Core.Binary;
using ICompare.Core.Diff;
using ICompare.Core.Folders;
using ICompare.Core.Tables;

namespace ICompare.Core.Reports;

/// <summary>Writes down what the tabs show. Everything is also said with a character, for those who print without colours.</summary>
public static class ReportTables
{
    private const string Different = "≠", LeftOnly = "−", RightOnly = "+";

    /// <summary>Explains the characters between the sides.</summary>
    private const string Legend = $"{Different} different   {LeftOnly} only on the left   {RightOnly} only on the right";

    private const string FolderLegend = $"{Legend}   = the same   ≈ the same text   ! could not be read   ○ ignored   … not compared";

    /// <summary>Columns of a table can have texts of any length.</summary>
    private const int MaxCellLength = 40;

    /// <summary>How many rows are looked at to find out how wide the columns should be.</summary>
    private const int MeasuredRows = 2000;

    private const string Date = "g";

    /// <param name="showsAll">False to leave out what is equal, except for a few lines around each difference.</param>
    public static ReportTable Create(TextCompareSession session, bool showsAll)
    {
        session = session.CreateSnapshot(showsAll);
        var (rows, loader) = (session.Rows, new DisplayRows(session));
        int digits = Math.Max(session.Left.LineCount, session.Right.LineCount).ToString(CultureInfo.InvariantCulture).Length;
        return new ReportTable(
            [
                new ReportColumn("Line", Math.Max(digits, 3), IsRight: true), new ReportColumn("Left", null), new ReportColumn("", 1),
                new ReportColumn("Line", Math.Max(digits, 3), IsRight: true, StartsSide: true), new ReportColumn("Right", null),
            ],
            ReportRows.Create(rows.RowCount, CreateRow, "lines"), IsCode: !session.HasDocuments, HasNames: false, Legend: Legend);

        ReportRow CreateRow(long index)
        {
            var row = rows[index];
            if (row.Kind == RowKind.Hidden) return ReportRow.CreateNote(DescribeHidden(row.HiddenLines, "line", rows.HidesDifferences(index)));
            var display = loader[index];
            var tone = display.IsUnimportant ? ReportTone.Unimportant : GetTone(row.Kind);
            return new ReportRow([GetNumber(row.LeftLine), GetText(display.Left, tone), GetSign(row.Kind, display.IsUnimportant), GetNumber(row.RightLine), GetText(display.Right, tone)]);
        }

        static ReportCell GetText(DisplayLine? line, ReportTone tone) => line is null ? Gap : new ReportCell(
            line.Text, tone,
            [
                .. line.Highlights.Select(span => new ReportMark(span, tone == ReportTone.None ? ReportTone.Changed : tone)),
                .. line.PaleHighlights.Select(span => new ReportMark(span, ReportTone.Unimportant)),
            ]);
    }

    /// <param name="showsAll">False to leave out rows that are equal.</param>
    public static ReportTable Create(TableCompareSession session, bool showsAll)
    {
        session = session.CreateSnapshot(showsAll);
        var columns = session.Diff.Columns;
        int[] lengths = [.. session.GetLongestCells().Select((cell, i) => Math.Max(cell.Length, GetName(columns[i]).Length))];
        var rows = ReportRows.Create(session.Rows.RowCount, CreateRow, "rows");

        // A changed cell shows both values, so it is longer than each of them.
        foreach (var row in rows.Take(MeasuredRows).Where(row => !row.IsWide))
        {
            for (int i = 0; i < lengths.Length; i++) lengths[i] = Math.Max(lengths[i], row.Cells[i + 3].Text.Length);
        }

        return new ReportTable(
            [
                new ReportColumn("", 1), new ReportColumn("Left", 5, IsRight: true), new ReportColumn("Right", 5, IsRight: true),
                .. columns.Select((column, i) => new ReportColumn(GetName(column), Math.Clamp(lengths[i], 3, MaxCellLength))),
            ],
            rows, IsCode: false, HasNames: true, FixedColumns: 3, Legend);

        ReportRow CreateRow(long index)
        {
            var row = session.GetRow(index);
            if (row.Kind == RowKind.Hidden) return ReportRow.CreateNote(DescribeHidden(row.HiddenRows, "row", false));
            var tone = GetTone(row.Kind);
            var cells = new List<ReportCell> { GetSign(row.Kind, false), GetNumber(row.LeftRow), GetNumber(row.RightRow) };
            for (int i = 0; i < columns.Length; i++)
            {
                string? left = row.Left[i], right = row.Right[i];
                if (row.Kind == RowKind.Changed && row.IsDifferent[i]) cells.Add(CreateChange(Show(left), Show(right)));
                else cells.Add(new ReportCell(Clean(left ?? right ?? ""), row.Kind == RowKind.Changed ? ReportTone.None : tone));
            }

            return new ReportRow(cells);
        }

        static ReportCell CreateChange(string left, string right) => new(
            $"{left} → {right}", ReportTone.Changed,
            [new ReportMark(new TextSpan(0, left.Length), ReportTone.LeftOnly), new ReportMark(new TextSpan(left.Length + 3, right.Length), ReportTone.RightOnly)]);

        static string Show(string? value) => string.IsNullOrEmpty(value) ? "(empty)" : Clean(value);

        static string GetName(TableColumn column) => column switch
        {
            { Right: < 0 } => $"{column.Name} (only left)",
            { Left: < 0 } => $"{column.Name} (only right)",
            { IsIgnored: true } => $"{column.Name} (ignored)",
            _ => column.Name,
        };
    }

    /// <param name="showsAll">False to leave out what is equal, except for a few bytes around each difference.</param>
    public static ReportTable Create(BinaryCompareSession session, bool showsAll)
    {
        session = session.CreateSnapshot(showsAll);
        int digits = Math.Max(4, Math.Max(session.GetLength(CompareSide.Left), session.GetLength(CompareSide.Right)).ToString("X", CultureInfo.InvariantCulture).Length);
        const int Bytes = BinaryCompareSession.DefaultBytesPerRow;
        return new ReportTable(
            [
                new ReportColumn("Offset", digits, IsRight: true), new ReportColumn("Left", Bytes * 3 - 1), new ReportColumn("", Bytes), new ReportColumn("", 1),
                new ReportColumn("Offset", digits, IsRight: true, StartsSide: true), new ReportColumn("Right", Bytes * 3 - 1), new ReportColumn("", Bytes),
            ],
            ReportRows.Create(session.Rows.RowCount, CreateRow, "rows"), IsCode: true, HasNames: false, Legend: Legend);

        ReportRow CreateRow(long index)
        {
            var row = session.GetRow(index);
            if (row.HiddenBytes > 0) return ReportRow.CreateNote(DescribeHidden(row.HiddenBytes, "byte", false));
            bool isDifferent = row.IsDifference.Contains(true);
            return new ReportRow(
            [
                .. CreateSide(row, CompareSide.Left),
                !isDifferent ? new ReportCell("")
                    : !row.HasBytes(CompareSide.Right) ? new ReportCell(LeftOnly, ReportTone.LeftOnly, IsBold: true)
                    : !row.HasBytes(CompareSide.Left) ? new ReportCell(RightOnly, ReportTone.RightOnly, IsBold: true)
                    : new ReportCell(Different, ReportTone.Changed, IsBold: true),
                .. CreateSide(row, CompareSide.Right),
            ]);
        }

        IEnumerable<ReportCell> CreateSide(ByteRow row, CompareSide side)
        {
            if (!row.HasBytes(side)) return [new ReportCell("", ReportTone.Gap), Gap, Gap];
            short[] bytes = row.GetBytes(side), others = row.GetBytes(side == CompareSide.Left ? CompareSide.Right : CompareSide.Left);
            var (numbers, characters) = (new StringBuilder(), new StringBuilder());
            var (numberMarks, characterMarks) = (new List<ReportMark>(), new List<ReportMark>());
            for (int i = 0; i < bytes.Length; i++)
            {
                if (i > 0) numbers.Append(' ');
                if (row.IsDifference[i] && bytes[i] != ByteRow.NoByte)
                {
                    var tone = others[i] != ByteRow.NoByte ? ReportTone.Changed : side == CompareSide.Left ? ReportTone.LeftOnly : ReportTone.RightOnly;
                    Add(numberMarks, numbers.Length, 2, 1, tone);
                    Add(characterMarks, i, 1, 0, tone);
                }

                numbers.Append(bytes[i] switch { ByteRow.NoByte => "  ", ByteRow.Unreadable => "??", var value => value.ToString("X2", CultureInfo.InvariantCulture) });
                characters.Append(GetCharacter(bytes[i]));
            }

            return
            [
                new ReportCell(row.GetOffset(side).ToString($"X{digits}", CultureInfo.InvariantCulture), ReportTone.Quiet),
                new ReportCell(numbers.ToString().TrimEnd(), Marks: numberMarks), new ReportCell(characters.ToString().TrimEnd(), Marks: characterMarks),
            ];
        }

        // Neighbours become one mark, also over the space between them.
        static void Add(List<ReportMark> marks, int start, int length, int space, ReportTone tone)
        {
            if (marks is [.., var last] && last.Tone == tone && last.Span.End + space == start) marks[^1] = new ReportMark(new TextSpan(last.Span.Start, start + length - last.Span.Start), tone);
            else marks.Add(new ReportMark(new TextSpan(start, length), tone));
        }
    }

    /// <summary>
    /// Lists everything in all folders, also in those that are closed on the screen. All rows are made at once, so that the
    /// folders can change afterwards.
    /// </summary>
    /// <param name="versions">Only needed if the files are sorted by something that is written in them.</param>
    public static ReportTable Create(FolderCompareSession session, ItemFilter filter, FolderSort sort, FileVersions? versions = null)
    {
        var rows = FolderBrowser.List(session, filter, sort, versions);
        return new ReportTable(
            [
                new ReportColumn("Left", null), new ReportColumn("Size", 10, IsRight: true), new ReportColumn("Modified", 18), new ReportColumn("", 1),
                new ReportColumn("Right", null, StartsSide: true), new ReportColumn("Size", 10, IsRight: true), new ReportColumn("Modified", 18),
            ],
            [.. ReportRows.Create(rows.Count, index => CreateRow(rows[(int)index]), "files and folders")], IsCode: false, HasNames: true, Legend: FolderLegend);

        ReportRow CreateRow(FolderRow row)
        {
            var (item, depth) = row;
            bool isFolder = item is FolderNode;
            var (sign, tone) = item.Status switch
            {
                ItemStatus.Same => (item.IsSameText ? "≈" : "=", ReportTone.None),
                ItemStatus.Pending => ("…", ReportTone.None),
                ItemStatus.Ignored => ("○", ReportTone.Quiet),
                ItemStatus.LeftOnly => (LeftOnly, ReportTone.LeftOnly),
                ItemStatus.RightOnly => (RightOnly, ReportTone.RightOnly),
                ItemStatus.Unreadable => ("!", ReportTone.LeftOnly),
                _ => (Different, ReportTone.Changed),
            };

            // A folder is not different itself, only something in it.
            var rowTone = isFolder && tone == ReportTone.Changed ? ReportTone.None : tone;
            var newer = item.Status switch { ItemStatus.LeftNewer => CompareSide.Left, ItemStatus.RightNewer => CompareSide.Right, _ => (CompareSide?)null };
            return new ReportRow(
            [
                .. CreateSide(CompareSide.Left),
                new ReportCell(sign, tone == ReportTone.None ? ReportTone.Quiet : tone, IsBold: tone != ReportTone.None),
                .. CreateSide(CompareSide.Right),
            ]);

            IEnumerable<ReportCell> CreateSide(CompareSide side)
            {
                if (item.GetName(side) is not { } name) return [Gap, Gap, Gap];
                var details = item.GetDetails(side);
                string problem = item.Problem is { } text ? $"   ({text})" : "";
                return
                [
                    new ReportCell(Clean(name) + (isFolder ? "\\" : "") + problem, rowTone, Depth: depth, IsBold: isFolder),
                    new ReportCell(isFolder && item.GetSize(side) == 0 ? "" : SizeText.Format(item.GetSize(side)), rowTone),
                    new ReportCell(details.HasDate && !isFolder ? details.ModifiedUtc.ToLocalTime().ToString(Date, CultureInfo.CurrentCulture) : "", rowTone, IsBold: newer == side && !isFolder),
                ];
            }
        }
    }

    private static ReportCell Gap { get; } = new("", ReportTone.Gap);

    private static ReportCell GetNumber(int line) => line < 0 ? Gap : new ReportCell((line + 1).ToString(CultureInfo.InvariantCulture), ReportTone.Quiet);

    private static ReportCell GetSign(RowKind kind, bool isUnimportant) =>
        new(kind switch { RowKind.LeftOnly => LeftOnly, RowKind.RightOnly => RightOnly, RowKind.Changed => Different, _ => "" }, isUnimportant ? ReportTone.Unimportant : GetTone(kind), IsBold: true);

    private static ReportTone GetTone(RowKind kind) => kind switch
    {
        RowKind.LeftOnly => ReportTone.LeftOnly,
        RowKind.RightOnly => ReportTone.RightOnly,
        RowKind.Changed => ReportTone.Changed,
        _ => ReportTone.None,
    };

    private static string DescribeHidden(long count, string noun, bool hidesDifferences) =>
        $"{count:N0} {(hidesDifferences ? "equal or unimportant" : "equal")} {noun}{(count == 1 ? "" : "s")}";

    /// <summary>Makes characters visible that no font has, such as line breaks in a cell.</summary>
    private static string Clean(string text) =>
        text.AsSpan().IndexOfAnyInRange('\0', '\x1F') < 0 ? text : string.Create(text.Length, text, (output, source) =>
        {
            for (int i = 0; i < output.Length; i++) output[i] = source[i] switch { '\t' => ' ', '\n' => '↵', < ' ' => (char)('\u2400' + source[i]), var c => c };
        });

    private static char GetCharacter(short value) => value switch
    {
        ByteRow.NoByte => ' ',
        ByteRow.Unreadable => '?',
        >= 0x20 and < 0x7F => (char)value,
        _ => '·',
    };
}
