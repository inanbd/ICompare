using ICompare.Core.Diff;
using ICompare.Core.Tidying;

namespace ICompare.Core.Folders;

public enum ContentMethod
{
    /// <summary>Finds every difference.</summary>
    Bytes,

    /// <summary>By CRC-32. Archives store it, so that files in them do not have to be unpacked.</summary>
    Checksum,

    /// <summary>Files with the same text are the same, whatever their encoding and line endings. Other files have to be equal byte by byte.</summary>
    Text,
}

/// <summary>How to compare files that the user has selected for it.</summary>
public sealed record ContentOptions
{
    public ContentMethod Method { get; init; }

    /// <summary>Only for text.</summary>
    public WhitespaceMode Whitespace { get; init; }

    /// <summary>Only for text.</summary>
    public bool IgnoreCase { get; init; }

    /// <summary>What does not count. Only for text. Null if everything does.</summary>
    public UnimportantText? Unimportant { get; init; }

    /// <summary>How to tidy up JSON, XML, CSS and HTML files before. Only for text. Null to compare them as they are.</summary>
    public TidyOptions? Tidy { get; init; }
}

/// <summary>What came out of comparing the contents of files.</summary>
/// <param name="Same">Equal byte by byte.</param>
/// <param name="SameText">Files that only the rules for text make the same.</param>
public sealed record ContentSummary(int Same, int SameText, int Different, int Unreadable)
{
    public int Total => Same + SameText + Different + Unreadable;
}
