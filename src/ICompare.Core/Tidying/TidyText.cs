using ICompare.Core.Editing;

namespace ICompare.Core.Tidying;

/// <summary>How to tidy up a file.</summary>
/// <param name="SortsNames">Puts the names in JSON objects and the attributes of tags in alphabetical order, because their order means nothing.</param>
public sealed record TidyOptions(bool SortsNames = false)
{
    public static TidyOptions Default { get; } = new();
}

/// <summary>The contents of a file in a layout that does not depend on how it was written.</summary>
public sealed class TidyText
{
    private readonly int[] _lines;
    private readonly int[] _columns;

    internal TidyText(ReadOnlyMemory<byte> text, int[] lines, int[] columns) => (Text, _lines, _columns) = (text, lines, columns);

    /// <summary>UTF-8 with "\n" at the end of every line but the last one.</summary>
    public ReadOnlyMemory<byte> Text { get; }

    /// <summary>Where a line comes from in the file.</summary>
    public TextPosition GetSource(int line) => line < _lines.Length ? new TextPosition(_lines[line], _columns[line]) : default;

    /// <summary>The line that has what is at a place in the file.</summary>
    public int FindLine(TextPosition source)
    {
        // The lines are not in the same order as in the file if names were sorted.
        int found = 0;
        TextPosition nearest = default;
        for (int line = 0; line < _lines.Length; line++)
        {
            var position = new TextPosition(_lines[line], _columns[line]);
            if (position.CompareTo(source) <= 0 && position.CompareTo(nearest) > 0) (found, nearest) = (line, position);
        }

        return found;
    }
}
