namespace ICompare.Core.Documents;

public enum DocumentFormat
{
    /// <summary>A Word file since 2007, such as .docx.</summary>
    Word,

    /// <summary>A Word file from before 2007, or in its format: .doc.</summary>
    OldWord,

    Pdf,
}

/// <summary>The text of a Word or PDF file.</summary>
/// <param name="Text">UTF-8 with one line for every paragraph, or row of a table. The cells of a row have tabs between them.</param>
/// <param name="PageCount">Zero if the format does not know its pages.</param>
/// <param name="EmptyPageCount">How many pages have no text. They are usually scanned.</param>
public sealed record DocumentText(DocumentFormat Format, ReadOnlyMemory<byte> Text, int PageCount = 0, int EmptyPageCount = 0);
