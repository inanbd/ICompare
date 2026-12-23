using ICompare.Core.Text;

namespace ICompare.Core.Editing;

/// <summary>A place between two characters. Both numbers start at zero.</summary>
public readonly record struct TextPosition(int Line, int Column) : IComparable<TextPosition>
{
    public int CompareTo(TextPosition other) => (Line, Column).CompareTo((other.Line, other.Column));

    public static bool operator <(TextPosition left, TextPosition right) => left.CompareTo(right) < 0;
    public static bool operator >(TextPosition left, TextPosition right) => left.CompareTo(right) > 0;
    public static bool operator <=(TextPosition left, TextPosition right) => left.CompareTo(right) <= 0;
    public static bool operator >=(TextPosition left, TextPosition right) => left.CompareTo(right) >= 0;
}

/// <summary>The cursor and what is selected. The selection reaches from the anchor to the caret, in either direction.</summary>
public readonly record struct TextSelection(CompareSide Side, TextPosition Anchor, TextPosition Caret)
{
    public TextSelection(CompareSide side, TextPosition caret)
        : this(side, caret, caret)
    {
    }

    public TextPosition Start => Anchor <= Caret ? Anchor : Caret;

    public TextPosition End => Anchor <= Caret ? Caret : Anchor;

    public bool IsEmpty => Anchor == Caret;

    /// <summary>The same selection, moved to places that exist in the document.</summary>
    internal TextSelection ClampTo(TextDocument document)
    {
        return this with { Anchor = Clamp(Anchor), Caret = Clamp(Caret) };

        TextPosition Clamp(TextPosition position)
        {
            int line = Math.Min(position.Line, document.LineCount - 1);
            if (position.Column == 0) return new TextPosition(line, 0);
            try
            {
                return new TextPosition(line, Math.Min(position.Column, document.GetLineText(line, DisplayRows.MaxLineBytes).Length));
            }
            catch (IOException)
            {
                return new TextPosition(line, 0);
            }
        }
    }
}
