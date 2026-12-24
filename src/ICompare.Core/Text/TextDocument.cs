using System.Collections.Immutable;
using ICompare.Core.Editing;

namespace ICompare.Core.Text;

/// <summary>A run of consecutive lines taken from one source.</summary>
/// <param name="AdoptEnding">Write these lines with the document's own line ending instead of their original one.</param>
internal readonly record struct LinePiece(TextSource Source, int FirstLine, int Count, bool AdoptEnding);

/// <summary>Lines of a document to replace, and the lines of another document to put in their place.</summary>
internal readonly record struct LineEdit(int Start, int Count, TextDocument From, int FromStart, int FromCount);

/// <summary>
/// An editable view of a file, stored as runs of lines from the original files. Instances never change:
/// an edit returns a new document that shares all file data with the old one, which makes undo free.
/// </summary>
public sealed class TextDocument
{
    private readonly ImmutableArray<LinePiece> _pieces;
    private readonly bool _isSlice;
    private readonly int[] _firstLines; // _firstLines[p] = number of the first line of piece p.

    public TextDocument(TextSource source, LineEnding endingIfUnknown = LineEnding.CrLf)
        : this(source, [new LinePiece(source, 0, source.LineCount, false)],
            source.Lines.DominantEnding is var ending && ending != LineEnding.None ? ending : endingIfUnknown)
    {
    }

    private TextDocument(TextSource primary, ImmutableArray<LinePiece> pieces, LineEnding defaultEnding, bool isSlice = false)
    {
        Primary = primary;
        _isSlice = isSlice;
        DefaultEnding = defaultEnding;
        _pieces = pieces;
        _firstLines = new int[pieces.Length];
        long line = 0;
        for (int i = 0; i < pieces.Length; i++)
        {
            _firstLines[i] = (int)line;
            line += pieces[i].Count;
            if (line > int.MaxValue) throw new NotSupportedException("The document has too many lines.");
        }

        LineCount = (int)line;
    }

    /// <summary>The file this document was opened from. It decides the encoding and line ending.</summary>
    public TextSource Primary { get; }

    /// <summary>The terminator used for lines that do not bring their own.</summary>
    public LineEnding DefaultEnding { get; }

    public int LineCount { get; }

    internal ImmutableArray<LinePiece> Pieces => _pieces;

    /// <summary>True if the document is exactly the file it was opened from.</summary>
    public bool IsOriginal =>
        !_isSlice && _pieces.Length == 1 && ReferenceEquals(_pieces[0].Source, Primary)
        && _pieces[0].FirstLine == 0 && _pieces[0].Count == Primary.LineCount;

    /// <summary>False if a file that this document takes lines from was modified in place.</summary>
    public bool IsIntact => _pieces.Select(piece => piece.Source).Distinct().All(source => source.Bytes.IsIntact);

    /// <summary>Decodes one line, reading at most <paramref name="maxBytes"/> bytes.</summary>
    public string GetLineText(int line, int maxBytes = int.MaxValue)
    {
        var (piece, sourceLine) = Locate(line);
        return piece.Source.GetLineText(sourceLine, maxBytes);
    }

    /// <summary>The terminator the line is saved with.</summary>
    public LineEnding GetEnding(int line)
    {
        var (piece, sourceLine) = Locate(line);
        return ResolveEnding(line, piece, piece.Source.Lines.GetBounds(sourceLine).Ending);
    }

    /// <summary>The line's length in bytes, without its terminator.</summary>
    public long GetLineLength(int line)
    {
        var (piece, sourceLine) = Locate(line);
        return piece.Source.Lines.GetBounds(sourceLine).Length;
    }

    /// <summary>
    /// Replaces <paramref name="count"/> lines with lines copied from another document.
    /// </summary>
    /// <param name="adoptEndings">Convert copied lines to this document's line ending, unless it mixes several.</param>
    public TextDocument ReplaceLines(
        int start, int count, TextDocument from, int fromStart, int fromCount, bool adoptEndings)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((long)start + count, LineCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((long)fromStart + fromCount, from.LineCount);

        var pieces = ImmutableArray.CreateBuilder<LinePiece>(_pieces.Length + 2);
        AddRange(pieces, this, 0, start, false);
        AddRange(pieces, from, fromStart, fromCount, adoptEndings && !Primary.Lines.HasMixedEndings);
        AddRange(pieces, this, start + count, LineCount - start - count, false);
        if (pieces.Count == 0) throw new InvalidOperationException("A document must keep at least one line.");
        return new TextDocument(Primary, pieces.ToImmutable(), DefaultEnding);
    }

    /// <summary>
    /// Replaces the text between two positions. Untouched lines keep their line endings; new lines get the
    /// document's own.
    /// </summary>
    /// <param name="lineCount">How many lines now stand in place of the lines from start to end.</param>
    internal TextDocument ReplaceText(TextPosition start, TextPosition end, string text, out int lineCount, out TextPosition newEnd)
    {
        string before = GetLineText(start.Line)[..start.Column];
        string after = GetLineText(end.Line)[end.Column..];
        string[] lines = SplitLines(text);
        lineCount = lines.Length;
        newEnd = lines.Length == 1
            ? new TextPosition(start.Line, start.Column + text.Length)
            : new TextPosition(start.Line + lines.Length - 1, lines[^1].Length);

        var typed = CreateLines(before + string.Join(EndingText(DefaultEnding), lines) + after + EndingText(GetEnding(end.Line)));
        return ReplaceLines(start.Line, end.Line - start.Line + 1, typed, 0, lines.Length, adoptEndings: false);
    }

    /// <summary>Makes a document of new text, to take lines for this one from.</summary>
    internal TextDocument CreateLines(string text)
    {
        // Using the file's own encoding keeps later comparisons fast. Characters it lacks are kept as UTF-8
        // until the document is saved, when the user can choose another encoding.
        var format = new TextFormat(Primary.Format.Encoding, false);
        if (!format.CanEncode(text)) format = TextFormat.Utf8;
        return new TextDocument(TextSource.FromBytes(format.Encoding.GetBytes(text), format), DefaultEnding);
    }

    /// <summary>A part of the document, for comparing it on its own.</summary>
    internal TextDocument Slice(int start, int count)
    {
        var pieces = ImmutableArray.CreateBuilder<LinePiece>();
        AddRange(pieces, this, start, count, false);
        return new TextDocument(Primary, pieces.ToImmutable(), DefaultEnding, isSlice: start + count < LineCount || _isSlice);
    }

    /// <remarks>string.ReplaceLineEndings would also remove form feeds and Unicode separators.</remarks>
    internal static string[] SplitLines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    internal static string EndingText(LineEnding ending) => ending switch
    {
        LineEnding.Lf => "\n",
        LineEnding.CrLf => "\r\n",
        LineEnding.Cr => "\r",
        _ => "",
    };

    /// <summary>Applies several replacements at once. They must be in ascending order and must not overlap.</summary>
    internal TextDocument ReplaceLines(IEnumerable<LineEdit> edits, bool adoptEndings)
    {
        bool adopt = adoptEndings && !Primary.Lines.HasMixedEndings;
        var pieces = ImmutableArray.CreateBuilder<LinePiece>();
        int position = 0;
        foreach (var (start, count, from, fromStart, fromCount) in edits)
        {
            AddRange(pieces, this, position, start - position, false);
            AddRange(pieces, from, fromStart, fromCount, adopt);
            position = start + count;
        }

        AddRange(pieces, this, position, LineCount - position, false);
        return new TextDocument(Primary, pieces.ToImmutable(), DefaultEnding);
    }

    /// <summary>The terminator a line is saved with. Only the last line of the document has none.</summary>
    internal LineEnding ResolveEnding(int line, in LinePiece piece, LineEnding original) =>
        line == LineCount - 1 && !_isSlice ? LineEnding.None
        : piece.AdoptEnding || original == LineEnding.None ? DefaultEnding
        : original;

    internal int GetPieceFirstLine(int piece) => _firstLines[piece];

    internal int FindPiece(int line)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(line);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(line, LineCount);
        int index = Array.BinarySearch(_firstLines, line);
        return index >= 0 ? index : ~index - 1;
    }

    private (LinePiece Piece, int SourceLine) Locate(int line)
    {
        int index = FindPiece(line);
        var piece = _pieces[index];
        return (piece, piece.FirstLine + line - _firstLines[index]);
    }

    private static void AddRange(
        ImmutableArray<LinePiece>.Builder target, TextDocument from, int start, int count, bool adoptEndings)
    {
        if (count == 0) return;
        for (int index = from.FindPiece(start); count > 0; index++)
        {
            var piece = from._pieces[index];
            int skip = start - from._firstLines[index];
            int take = Math.Min(count, piece.Count - skip);
            var added = new LinePiece(piece.Source, piece.FirstLine + skip, take, piece.AdoptEnding || adoptEndings);

            // Joining neighbours again keeps the list short after an edit is reversed.
            if (target.Count > 0 && target[^1] is var last && ReferenceEquals(last.Source, added.Source)
                && last.AdoptEnding == added.AdoptEnding && last.FirstLine + last.Count == added.FirstLine)
            {
                target[^1] = last with { Count = last.Count + take };
            }
            else
            {
                target.Add(added);
            }

            start += take;
            count -= take;
        }
    }
}
