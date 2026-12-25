using System.Globalization;
using System.Text;
using ICompare.Core.Diff;
using ICompare.Core.Text;

namespace ICompare.Core.Editing;

/// <summary>
/// Moves the cursor and edits text in a session. It knows nothing about drawing, so all of it can be tested
/// without a window.
/// </summary>
public sealed class TextEditor
{
    /// <summary>Files up to this size can be typed in. Differences can be copied in files of any size.</summary>
    public const long MaxFileSize = 100 * 1024 * 1024;

    private const long MaxCopiedBytes = 64 * 1024 * 1024;
    private const int SpacesPerTab = 4;

    private int? _preferredColumn;

    public TextEditor(ITextSession session)
    {
        Session = session;
        session.Changed += (_, _) => SetRow(session.Rows.GetRow(Side, Selection.Caret.Line));
    }

    /// <summary>Raised when the cursor, the selection or the current row changed.</summary>
    public event EventHandler? Moved;

    /// <summary>Raised with an explanation when an edit is not possible.</summary>
    public event EventHandler<string>? Refused;

    public ITextSession Session { get; }

    public TextSelection Selection => Session.Selection;

    public CompareSide Side => Selection.Side;

    /// <summary>The current row. It can be a gap, and then the cursor is in the closest line above.</summary>
    public long Row { get; private set; }

    /// <summary>
    /// How the view breaks lines into parts, or null if it does not. The cursor moves up and down by what is on screen.
    /// </summary>
    public RowLayout? Layout { get; set; }

    /// <summary>Blocks edits while a long operation runs.</summary>
    public bool IsLocked { get; set; }

    private TextDocument Document => Session.GetDocument(Side);

    /// <summary>
    /// Goes to the start of a row, on the current side if it has a line there. The cursor stays in the result of
    /// a merge in any case, because that is the text to work on.
    /// </summary>
    public void GoToRow(long row)
    {
        var target = Session.Rows[row];
        var side = Side;
        if (side != CompareSide.Result && target.GetLine(side) < 0)
        {
            foreach (var other in Session.Sides)
            {
                if (target.GetLine(other) < 0) continue;
                side = other;
                break;
            }
        }

        SetCaret(side, row, 0, extend: false);
    }

    /// <summary>Puts the cursor where the user clicked.</summary>
    /// <param name="index">Character in the line. Ignored for rows without a line.</param>
    public void SetCaret(CompareSide side, long row, int index, bool extend)
    {
        _preferredColumn = null;
        long lineRow = Session.Rows.FindRowWithLine(side, row, -1);
        bool isBelow = lineRow >= 0;
        if (!isBelow) lineRow = Session.Rows.FindRowWithLine(side, row, 1);

        TextPosition caret;
        if (lineRow < 0)
        {
            caret = default; // Every line of this side is hidden.
        }
        else
        {
            int line = Session.Rows[lineRow].GetLine(side);
            string text = GetText(side, line);
            caret = new TextPosition(line, lineRow == row ? Snap(text, index) : isBelow ? text.Length : 0);
        }

        MoveTo(side, caret, extend && side == Side, row);
    }

    public void MoveHorizontally(int direction, bool byWord, bool extend)
    {
        _preferredColumn = null;
        if (!Selection.IsEmpty && !extend && !byWord)
        {
            MoveTo(direction < 0 ? Selection.Start : Selection.End, false);
            return;
        }

        MoveTo(GetNeighbour(Selection.Caret, direction, byWord, visibleOnly: true) ?? Selection.Caret, extend);
    }

    /// <summary>Where the current row is on screen, or the part of it with the cursor.</summary>
    public long GetPosition(RowLayout layout)
    {
        var caret = Selection.Caret;
        return layout.Rows.GetRow(Side, caret.Line) == Row ? layout.GetPosition(Side, caret.Line, caret.Column) : layout.GetStart(Row);
    }

    /// <param name="rows">How many rows on screen to go down, or up if it is negative.</param>
    public void MoveVertically(long rows, bool extend)
    {
        var layout = Layout is { } shown && ReferenceEquals(shown.Rows, Session.Rows) ? shown : new RowLayout(Session);
        long current = GetPosition(layout), target = Math.Clamp(current + rows, 0, layout.Count - 1);
        int direction = Math.Sign(rows);
        long found = layout.FindText(Side, target, direction);

        // A long jump that ends in a gap at the edge of the file stops at the last line before it.
        if (found < 0) found = layout.FindText(Side, target, -direction);
        if (found < 0 || (found - current) * direction < 0) return;

        if (_preferredColumn is not { } column)
        {
            var from = Display(Selection.Caret.Line);
            int start = from.ToColumn(Selection.Caret.Column);
            column = start - from.GetParts(layout.Width)[from.FindPart(start, layout.Width)].Start;
        }

        var (row, index) = layout[found];
        int line = layout.Rows[row].GetLine(Side);
        var display = Display(line);
        var parts = display.GetParts(layout.Width);

        // The place after the last character of a part is already the start of the next one.
        int last = index == parts.Count - 1 ? parts[index].Length : parts[index].Length - 1;
        MoveTo(new TextPosition(line, Snap(GetText(Side, line), display.ToIndex(parts[index].Start + Math.Min(column, last)))), extend);
        _preferredColumn = column;
    }

    /// <summary>Goes to the first visible character, or to the start of the line if it is already there.</summary>
    public void MoveToLineStart(bool extend)
    {
        _preferredColumn = null;
        string text = GetText(Side, Selection.Caret.Line);
        int indentation = text.Length - text.AsSpan().TrimStart().Length;
        MoveTo(Selection.Caret with { Column = Selection.Caret.Column == indentation ? 0 : indentation }, extend);
    }

    public void MoveToLineEnd(bool extend)
    {
        _preferredColumn = null;
        MoveTo(Selection.Caret with { Column = GetText(Side, Selection.Caret.Line).Length }, extend);
    }

    public void MoveToDocumentStart(bool extend)
    {
        long row = Session.Rows.FindRowWithLine(Side, 0, 1);
        if (row >= 0) MoveTo(new TextPosition(Session.Rows[row].GetLine(Side), 0), extend);
    }

    public void MoveToDocumentEnd(bool extend)
    {
        long row = Session.Rows.FindRowWithLine(Side, Session.Rows.RowCount - 1, -1);
        if (row < 0) return;
        int line = Session.Rows[row].GetLine(Side);
        MoveTo(new TextPosition(line, GetText(Side, line).Length), extend);
    }

    public void SelectAll()
    {
        int last = Document.LineCount - 1;
        Session.Selection = new TextSelection(Side, default, new TextPosition(last, GetText(Side, last).Length));
        EndMove(Row);
    }

    public void SelectWord()
    {
        var (line, column) = Selection.Caret;
        string text = GetText(Side, line);
        if (text.Length == 0) return;
        int start = Math.Min(column, text.Length - 1), end = start;
        var kind = GetKind(text[start]);
        while (start > 0 && GetKind(text[start - 1]) == kind) start--;
        while (end < text.Length && GetKind(text[end]) == kind) end++;
        Select(Side, line, start, end - start);
    }

    public void SelectLine()
    {
        int line = Selection.Caret.Line;
        var end = line + 1 < Document.LineCount ? new TextPosition(line + 1, 0) : new TextPosition(line, GetText(Side, line).Length);
        Session.Selection = new TextSelection(Side, new TextPosition(line, 0), end);
        EndMove(Session.Rows.GetRow(Side, line));
    }

    /// <summary>Goes to the start of a line, or to the last line if there are not that many.</summary>
    public void GoToLine(CompareSide side, int line) => GoTo(side, new TextPosition(line, 0));

    /// <summary>Moves the cursor to a place, or to the closest one that there is.</summary>
    public void GoTo(CompareSide side, TextPosition place)
    {
        _preferredColumn = null;
        int line = Math.Clamp(place.Line, 0, Session.GetDocument(side).LineCount - 1);
        Select(side, line, Math.Clamp(place.Column, 0, Session.GetDocument(side).GetLineText(line).Length), 0);
    }

    /// <summary>Selects a part of a line, and shows the line if it is hidden.</summary>
    public void Select(CompareSide side, int line, int start, int length)
    {
        Session.Reveal(side, line);
        Session.Selection = new TextSelection(side, new TextPosition(line, start), new TextPosition(line, start + length));
        EndMove(Session.Rows.GetRow(side, line));
    }

    /// <summary>The selected text, or the whole current line if nothing is selected. Null if it is too large.</summary>
    public string? GetSelectedText()
    {
        if (Selection.IsEmpty) return Document.GetLineText(Selection.Caret.Line) + Environment.NewLine;

        var (start, end) = (Selection.Start, Selection.End);
        var text = new StringBuilder();
        long bytes = 0;
        for (int line = start.Line; line <= end.Line; line++)
        {
            bytes += Document.GetLineLength(line);
            if (bytes > MaxCopiedBytes) return null;
            string content = Document.GetLineText(line);
            int from = line == start.Line ? start.Column : 0;
            int to = line == end.Line ? end.Column : content.Length;
            text.Append(content, from, to - from);
            if (line < end.Line) text.Append(Environment.NewLine);
        }

        return text.ToString();
    }

    /// <summary>Inserts typed characters.</summary>
    public void Type(string text)
    {
        // Starting another word also starts another undo step.
        var (line, column) = Selection.Start;
        if (Selection.IsEmpty && column > 0 && text.Length > 0 && !char.IsWhiteSpace(text[0])
            && GetText(Side, line) is var current && column <= current.Length && char.IsWhiteSpace(current[column - 1]))
        {
            Session.EndEditGroup();
        }

        Replace(Selection, text, EditKind.Typing);
    }

    /// <summary>Inserts any text as one undo step.</summary>
    public void Paste(string text) => Replace(Selection, text, EditKind.Other);

    /// <summary>Starts a new line with the same indentation as the current one.</summary>
    public void InsertNewLine()
    {
        var start = Selection.Start;
        string text = GetText(Side, start.Line);
        var before = text.AsSpan(0, Math.Min(start.Column, text.Length));
        var indentation = before[..(before.Length - before.TrimStart().Length)];
        Replace(Selection, $"\n{indentation}", EditKind.Other);
    }

    /// <summary>Inserts a tab or spaces, whichever the lines above use.</summary>
    public void InsertTab()
    {
        var start = Selection.Start;
        for (int line = start.Line; line >= Math.Max(0, start.Line - 200); line--)
        {
            string text = GetText(Side, line);
            if (text.StartsWith('\t'))
            {
                Replace(Selection, "\t", EditKind.Typing);
                return;
            }

            if (text.StartsWith("  ", StringComparison.Ordinal)) break;
        }

        int column = Display(start.Line).ToColumn(start.Column);
        Replace(Selection, new string(' ', SpacesPerTab - column % SpacesPerTab), EditKind.Typing);
    }

    /// <summary>Deletes the selection, or the character or word before (-1) or after (1) the cursor.</summary>
    public void Delete(int direction, bool byWord)
    {
        var range = Selection;
        var kind = EditKind.Other;
        if (range.IsEmpty)
        {
            if (GetNeighbour(range.Caret, direction, byWord, visibleOnly: false) is not { } other) return;
            range = range with { Anchor = other };
            kind = direction < 0 ? EditKind.DeletingBackward : EditKind.DeletingForward;
        }

        Replace(range, "", kind);
    }

    private void Replace(TextSelection range, string text, EditKind kind)
    {
        if (GetObstacle(range, text) is { } reason)
        {
            if (reason.Length > 0) Refused?.Invoke(this, reason);
            return;
        }

        _preferredColumn = null;
        try
        {
            Session.ReplaceText(range, text, kind);
        }
        catch (IOException e)
        {
            // Large files are read when needed, and the drive can be gone by then.
            Refused?.Invoke(this, e.Message);
        }
    }

    /// <summary>Why nothing on a side can be edited, or null if it can. Empty if there is nothing to explain.</summary>
    public string? GetObstacle(CompareSide side) =>
        IsLocked ? ""
        : Session.GetObstacle(side) is { } obstacle ? obstacle
        : Session.GetDocument(side).Primary.Bytes.Length > MaxFileSize ? "Files over 100 MB cannot be typed in. You can still copy differences."
        : null;

    /// <summary>Why the range cannot be edited, or null if it can. Empty if there is nothing to explain.</summary>
    private string? GetObstacle(TextSelection range, string text)
    {
        if (GetObstacle(range.Side) is { } obstacle) return obstacle;

        // Replacing whole lines does not touch the line that the range ends in front of.
        var (first, last) = (range.Start.Line, range.End.Line);
        if (last > first && range.Start.Column == 0 && range.End.Column == 0 && (text.Length == 0 || text.EndsWith('\n'))) last--;

        if (Document.GetLineLength(first) > DisplayRows.MaxLineBytes || Document.GetLineLength(last) > DisplayRows.MaxLineBytes)
        {
            return "This line is too long to be edited here.";
        }

        return Session.Rows.IsAnyHidden(range.Side, first, last)
            ? "This would change lines that are hidden. Show all lines first."
            : null;
    }

    private TextPosition? GetNeighbour(TextPosition position, int direction, bool byWord, bool visibleOnly)
    {
        string text = GetText(Side, position.Line);
        int column = Math.Min(position.Column, text.Length);
        if (direction < 0)
        {
            if (column > 0) return position with { Column = byWord ? PreviousWord(text, column) : PreviousCharacter(text, column) };
            int? line = GetNextLine(position.Line, -1, visibleOnly);
            return line is null ? null : new TextPosition(line.Value, GetText(Side, line.Value).Length);
        }

        if (column < text.Length) return position with { Column = byWord ? NextWord(text, column) : NextCharacter(text, column) };
        int? next = GetNextLine(position.Line, 1, visibleOnly);
        return next is null ? null : new TextPosition(next.Value, 0);
    }

    private int? GetNextLine(int line, int direction, bool visibleOnly)
    {
        if (!visibleOnly) return line + direction >= 0 && line + direction < Document.LineCount ? line + direction : null;
        long row = Session.Rows.FindRowWithLine(Side, Session.Rows.GetRow(Side, line) + direction, direction);
        return row < 0 ? null : Session.Rows[row].GetLine(Side);
    }

    private void MoveTo(TextPosition caret, bool extend) => MoveTo(Side, caret, extend, Session.Rows.GetRow(Side, caret.Line));

    private void MoveTo(CompareSide side, TextPosition caret, bool extend, long row)
    {
        Session.Selection = new TextSelection(side, extend ? Selection.Anchor : caret, caret);
        EndMove(row);
    }

    private void EndMove(long row)
    {
        Session.EndEditGroup();
        SetRow(row);
    }

    private void SetRow(long row)
    {
        Row = row;
        Moved?.Invoke(this, EventArgs.Empty);
    }

    private DisplayLine Display(int line) => DisplayRows.LoadLine(Session, Side, line);

    /// <summary>The part of a line that is shown. The cursor cannot go further than that.</summary>
    private string GetText(CompareSide side, int line)
    {
        try
        {
            return Session.GetDocument(side).GetLineText(line, DisplayRows.MaxLineBytes);
        }
        catch (IOException)
        {
            return "";
        }
    }

    // Emoji and accented letters can consist of several chars, which the cursor must not separate.
    private static int NextCharacter(string text, int index) => index + StringInfo.GetNextTextElementLength(text.AsSpan(index));

    private static int PreviousCharacter(string text, int index)
    {
        int position = 0;
        while (NextCharacter(text, position) is var next && next < index) position = next;
        return position;
    }

    private static int Snap(string text, int index)
    {
        index = Math.Clamp(index, 0, text.Length);
        return index == 0 || index == text.Length || NextCharacter(text, PreviousCharacter(text, index)) == index
            ? index
            : PreviousCharacter(text, index);
    }

    private static int NextWord(string text, int index)
    {
        int kind = GetKind(text[index]);
        while (index < text.Length && GetKind(text[index]) == kind) index++;
        while (index < text.Length && GetKind(text[index]) == 0) index++;
        return index;
    }

    private static int PreviousWord(string text, int index)
    {
        while (index > 0 && GetKind(text[index - 1]) == 0) index--;
        if (index == 0) return 0;
        int kind = GetKind(text[index - 1]);
        while (index > 0 && GetKind(text[index - 1]) == kind) index--;
        return index;
    }

    /// <summary>0 for whitespace, 1 for word characters, 2 for everything else.</summary>
    private static int GetKind(char c)
    {
        if (char.IsWhiteSpace(c)) return 0;
        if (char.IsLetterOrDigit(c) || c == '_' || char.IsSurrogate(c)) return 1;

        // Accents and joiners belong to the letter before them.
        return char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark or UnicodeCategory.Format ? 1 : 2;
    }
}
