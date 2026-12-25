using System.Text.RegularExpressions;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Text;

namespace ICompare.Core;

/// <summary>One of the documents that are shown next to each other.</summary>
public enum CompareSide
{
    Left,
    Right,

    /// <summary>What both sides of a merge started from.</summary>
    Base,

    /// <summary>The outcome of a merge.</summary>
    Result,
}

/// <summary>
/// Documents that are shown next to each other, with one cursor for all of them. A comparison has two, and a
/// merge has four.
/// </summary>
public interface ITextSession
{
    /// <summary>Raised when the text, the differences or the rows changed.</summary>
    event EventHandler? Changed;

    /// <summary>The documents, starting with the one that matters most.</summary>
    IReadOnlyList<CompareSide> Sides { get; }

    RowMap Rows { get; }

    /// <summary>True if tabs separate the cells of a table, instead of only moving the text after them.</summary>
    bool HasCells => false;

    /// <summary>The cursor. Undo and redo restore it, so it belongs to the session and not to the view.</summary>
    TextSelection Selection { get; set; }

    TextDocument GetDocument(CompareSide side);

    /// <summary>Where a document belongs. Empty if nobody said it yet.</summary>
    string GetPath(CompareSide side);

    /// <summary>Why a side cannot be edited, or null if it can.</summary>
    string? GetObstacle(CompareSide side);

    /// <summary>Replaces a range of text and puts the cursor behind it. An empty range inserts.</summary>
    /// <param name="kind">Edits of the same kind that directly follow each other are undone together.</param>
    void ReplaceText(TextSelection range, string text, EditKind kind = EditKind.Other);

    /// <summary>Replaces everything that a search finds on a side, as one step for undo.</summary>
    /// <exception cref="ArgumentException">The regular expression is not valid.</exception>
    /// <exception cref="RegexMatchTimeoutException">The regular expression is too slow.</exception>
    Task<ReplaceResult> ReplaceAllAsync(
        CompareSide side, SearchQuery query, string replacement, IProgress<double>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>Makes the next edit a separate undo step. Call it when the user moves the cursor.</summary>
    void EndEditGroup();

    /// <summary>Shows a hidden line and some lines around it.</summary>
    void Reveal(CompareSide side, int line);

    /// <summary>Which characters to highlight in the lines of a row. A text is null if the side has no line there.</summary>
    (IReadOnlyList<TextSpan> Left, IReadOnlyList<TextSpan> Base, IReadOnlyList<TextSpan> Right) FindHighlights(
        in DiffRow row, string? left, string? middle, string? right);

    /// <summary>True if a row differs only in something that does not count.</summary>
    /// <exception cref="IOException">A file cannot be read.</exception>
    bool IsUnimportant(in DiffRow row) => false;

    /// <summary>Which characters in a line of a row do not count, in ascending order.</summary>
    /// <exception cref="IOException">A file cannot be read.</exception>
    IReadOnlyList<TextSpan> FindUnimportant(in DiffRow row, CompareSide side, string text) => [];
}
