namespace ICompare.Core.Diff;

public enum WhitespaceMode
{
    /// <summary>Every whitespace character matters.</summary>
    Exact,

    /// <summary>Whitespace at the end of a line is ignored.</summary>
    IgnoreTrailing,

    /// <summary>Any run of whitespace equals any other run, and trailing whitespace is ignored.</summary>
    IgnoreAmount,

    /// <summary>All whitespace is ignored.</summary>
    IgnoreAll,
}

/// <summary>Which differences count when two lines are compared.</summary>
public sealed record CompareOptions
{
    public static CompareOptions Default { get; } = new();

    public bool IgnoreCase { get; init; }

    public WhitespaceMode Whitespace { get; init; }

    public bool IgnoreLineEndings { get; init; } = true;

    /// <summary>What does not count. Differences in it are still found. Null if every difference counts.</summary>
    public UnimportantText? Unimportant { get; init; }

    /// <summary>True if line text must match character for character.</summary>
    internal bool ComparesTextExactly => !IgnoreCase && Whitespace == WhitespaceMode.Exact;
}
