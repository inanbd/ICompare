using ICompare.Core.Editing;

namespace ICompare.Core.Checking;

/// <summary>A mistake that makes a file unusable, or that makes it mean something else.</summary>
/// <param name="Position">Where to look for it. A mistake can also become visible only later.</param>
public sealed record TextProblem(TextPosition Position, string Message);

/// <summary>Collects mistakes. After many of them, there is no use in finding more.</summary>
internal sealed class ProblemList
{
    public const int MaxCount = 100;

    private readonly List<TextProblem> _problems = [];

    public bool IsFull => _problems.Count >= MaxCount;

    public int Count => _problems.Count;

    public void Add(TextPosition position, string message)
    {
        if (!IsFull) _problems.Add(new TextProblem(position, message));
    }

    /// <summary>All of them, from top to bottom.</summary>
    public IReadOnlyList<TextProblem> ToSorted() => [.. _problems.OrderBy(problem => problem.Position)];
}

/// <summary>A text as a whole, for languages that cannot be read line by line.</summary>
internal sealed class WholeText
{
    private readonly List<int> _lineStarts = [0];

    public WholeText(string text)
    {
        Text = text;
        for (int i = text.IndexOf('\n'); i >= 0; i = text.IndexOf('\n', i + 1)) _lineStarts.Add(i + 1);
    }

    public string Text { get; }

    public TextPosition GetPosition(int index)
    {
        int line = _lineStarts.BinarySearch(index);
        if (line < 0) line = ~line - 1;
        return new TextPosition(line, index - _lineStarts[line]);
    }

    /// <summary>The number of a line, as people count them.</summary>
    public int GetLineNumber(int index) => GetPosition(index).Line + 1;
}
