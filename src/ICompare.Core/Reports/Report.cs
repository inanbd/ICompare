using ICompare.Core.Diff;

namespace ICompare.Core.Reports;

/// <summary>What a comparison found, for somebody who does not have the program. It can be written in several formats.</summary>
/// <param name="Title">What was compared, in a few words.</param>
/// <param name="Kind">Such as "Comparison of two text files".</param>
/// <param name="Summary">What came out of it.</param>
/// <param name="Notes">What was ignored, left out, and the like.</param>
public sealed record Report(string Title, string Kind, string Summary, DateTime Created, ReportSource Left, ReportSource Right, IReadOnlyList<string> Notes, IReadOnlyList<ReportPart> Parts)
{
    /// <summary>More rows than this would not help anybody, and no browser could show them.</summary>
    public const int MaxRows = 50_000;

    /// <summary>What to say about where a report comes from.</summary>
    public string Origin => $"Made with ICompare on {Created:d} at {Created:t}";
}

/// <summary>One of the two files or folders.</summary>
/// <param name="Details">Its size, date and the like. One line for each.</param>
public sealed record ReportSource(string Path, IReadOnlyList<string> Details);

public abstract record ReportPart;

/// <param name="Data">A PNG or JPEG file.</param>
public sealed record ReportPicture(string Caption, byte[] Data, int Width, int Height) : ReportPart
{
    public string MediaType => Data is [0xFF, 0xD8, ..] ? "image/jpeg" : "image/png";
}

/// <param name="Rows">They can be made only when they are needed.</param>
/// <param name="IsCode">True for a font in which all characters have the same width.</param>
/// <param name="HasNames">True if the names of the columns are worth a row.</param>
/// <param name="FixedColumns">How many columns at the start have to be repeated if the others need more than one page.</param>
/// <param name="Legend">What the characters in the table mean.</param>
public sealed record ReportTable(IReadOnlyList<ReportColumn> Columns, IReadOnlyList<ReportRow> Rows, bool IsCode, bool HasNames, int FixedColumns = 0, string Legend = "") : ReportPart;

/// <param name="Length">How many characters the column should have room for, or null to share what the others leave.</param>
/// <param name="IsRight">True to align numbers at the right.</param>
/// <param name="StartsSide">True if this is the first column of the right side, so that a line belongs before it.</param>
public sealed record ReportColumn(string Name, int? Length, bool IsRight = false, bool StartsSide = false);

/// <param name="IsWide">True if a single cell takes up the whole row.</param>
public sealed record ReportRow(IReadOnlyList<ReportCell> Cells, bool IsWide = false)
{
    /// <summary>A row that says something about what is not there.</summary>
    public static ReportRow CreateNote(string text) => new([new ReportCell(text, ReportTone.Note)], IsWide: true);
}

/// <param name="Tone">What the whole cell is about.</param>
/// <param name="Marks">Parts of the text that stand out, in ascending order.</param>
/// <param name="Depth">How far the text is moved to the right.</param>
public sealed record ReportCell(string Text, ReportTone Tone = ReportTone.None, IReadOnlyList<ReportMark>? Marks = null, int Depth = 0, bool IsBold = false)
{
    public IReadOnlyList<ReportMark> Marks { get; init; } = Marks ?? [];

    /// <summary>Divides the text at the marks. Everything in between has no tone.</summary>
    public IEnumerable<(string Text, ReportTone Tone)> Split()
    {
        int position = 0;
        foreach (var (span, tone) in Marks.OrderBy(mark => mark.Span.Start))
        {
            int start = Math.Clamp(span.Start, position, Text.Length), end = Math.Clamp(span.End, start, Text.Length);
            if (start == end) continue;
            if (start > position) yield return (Text[position..start], ReportTone.None);
            yield return (Text[start..end], tone);
            position = end;
        }

        if (position < Text.Length || position == 0) yield return (Text[position..], ReportTone.None);
    }
}

public readonly record struct ReportMark(TextSpan Span, ReportTone Tone);

/// <summary>Every format has a colour for each.</summary>
public enum ReportTone
{
    None,

    /// <summary>Less important than the rest, such as the number of a line.</summary>
    Quiet,

    /// <summary>Something is missing here that the other side has.</summary>
    Gap,
    Changed,
    LeftOnly,
    RightOnly,

    /// <summary>Different, but it does not count.</summary>
    Unimportant,

    /// <summary>Text that is about the report.</summary>
    Note,
}

/// <summary>Makes rows when they are asked for, because all of them together can need a lot of memory.</summary>
internal sealed class ReportRows(int count, Func<int, ReportRow> create) : IReadOnlyList<ReportRow>
{
    public int Count => count;

    public ReportRow this[int index] => create(index);

    /// <summary>Takes as many rows as a report can have, and says how many are missing.</summary>
    public static ReportRows Create(long count, Func<long, ReportRow> create, string noun)
    {
        if (count <= Report.MaxRows) return new ReportRows((int)count, index => create(index));
        string end = $"There are {count - Report.MaxRows:N0} more {noun}. They are not in this report.";
        return new ReportRows(Report.MaxRows + 1, index => index < Report.MaxRows ? create(index) : ReportRow.CreateNote(end));
    }

    public IEnumerator<ReportRow> GetEnumerator()
    {
        for (int i = 0; i < count; i++) yield return create(i);
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
