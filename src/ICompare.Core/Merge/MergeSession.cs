using System.Collections.Immutable;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Text;

namespace ICompare.Core.Merge;

/// <summary>The file is not text, so it cannot be merged line by line.</summary>
public sealed class NotTextException(string path) : IOException($"'{path}' is not a text file.")
{
    public string Path { get; } = path;
}

/// <summary>
/// Two versions of a file, the base that both started from, and the merged result. Only the result can be
/// edited. Methods must be called from one thread at a time; opening and saving work in the background.
/// </summary>
public sealed class MergeSession : ITextSession, IDisposable
{
    private static readonly CompareSide[] AllSides = [CompareSide.Result, CompareSide.Base, CompareSide.Left, CompareSide.Right];

    private const int MaxUndoSteps = 1000;
    private const int MinUndoSteps = 20;
    private const int MaxStoredHunks = 10_000_000;

    /// <summary>Lines shown around each change when equal lines are hidden.</summary>
    private const int ContextLines = 3;

    /// <summary>Up to this size, an edited part is checked for being the same as before.</summary>
    private const int MaxCheckedLines = 100;

    private sealed record State(TextDocument Result, ImmutableArray<MergeHunk> Hunks);

    private readonly List<(State State, TextSelection Selection)> _undo = [];
    private readonly List<(State State, TextSelection Selection)> _redo = [];
    private readonly TextSource[] _sources;
    private readonly string[] _paths;
    private readonly FileStamp?[] _inputStamps;
    private State _state;
    private int[] _resultStarts = [];
    private TextDocument _saved;
    private FileStamp? _stamp;
    private (EditKind Kind, TextPosition Caret)? _lastEdit;
    private bool _showsOnlyDifferences;

    private MergeSession(
        TextSource[] sources, string[] paths, string? outputPath, TextDocument[] documents, State state)
    {
        _sources = sources;
        _paths = paths;
        _inputStamps = [.. sources.Select(source => (source.Bytes as FileByteSource)?.Stamp)];
        (Left, Right, Base) = (documents[0], documents[1], documents[2]);
        Format = state.Result.Primary.Format;
        OutputPath = outputPath;
        _stamp = outputPath is null ? null : FileStamp.Read(outputPath);
        _saved = state.Result;
        _state = state;
        Selection = new TextSelection(CompareSide.Result, default);
        Rows = Update();
    }

    /// <summary>Raised after an edit, undo, redo or save, and when other rows are shown.</summary>
    public event EventHandler? Changed;

    public TextDocument Left { get; }
    public TextDocument Right { get; }
    public TextDocument Base { get; }
    public TextDocument Result => _state.Result;

    /// <summary>Every place where the inputs or the result differ, in order.</summary>
    public ImmutableArray<MergeHunk> Hunks => _state.Hunks;

    /// <summary>The number of conflicts, whether they are decided or not.</summary>
    public int ConflictCount { get; private set; }

    /// <summary>The number of conflicts that still have to be decided.</summary>
    public int OpenCount { get; private set; }

    public RowMap Rows { get; private set; }

    public IReadOnlyList<CompareSide> Sides => AllSides;

    public TextSelection Selection { get; set; }

    /// <summary>The file to save to, or null if the user has not chosen one yet.</summary>
    public string? OutputPath { get; private set; }

    /// <summary>The encoding the result is saved in.</summary>
    public TextFormat Format { get; private set; }

    /// <summary>True if the user changed the result and did not save it.</summary>
    public bool IsModified => !ReferenceEquals(Result, _saved);

    /// <summary>True once the result was saved with every conflict decided.</summary>
    public bool IsMerged { get; private set; }

    /// <summary>True if another program changed or deleted the output file since it was opened or saved here.</summary>
    public bool IsChangedOnDisk => OutputPath is not null && FileStamp.Read(OutputPath) != _stamp;

    /// <summary>True if another program changed or deleted one of the inputs since they were opened.</summary>
    public bool AreInputsChangedOnDisk =>
        _paths.Zip(_inputStamps).Any(input => !NoFile.Is(input.First) && !IsOutput(input.First) && FileStamp.Read(input.First) != input.Second);

    /// <summary>Hides equal lines that are not near a change.</summary>
    public bool ShowsOnlyDifferences
    {
        get => _showsOnlyDifferences;
        set
        {
            if (_showsOnlyDifferences == value) return;
            _showsOnlyDifferences = value;
            Rows = CreateRows(Selection);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <param name="basePath">The common ancestor. Without one (<see cref="NoFile"/>), every difference is a conflict.</param>
    /// <param name="outputPath">Where to save the result. The file may exist already, and is not read.</param>
    /// <exception cref="NotTextException">One of the files is not text.</exception>
    public static async Task<MergeSession> OpenAsync(
        string leftPath, string basePath, string rightPath, string? outputPath,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        string[] paths = [leftPath, rightPath, basePath];
        var sources = new List<TextSource>();
        try
        {
            foreach (string path in paths)
            {
                double start = sources.Count * 0.1;
                sources.Add(await TextSource.OpenAsync(path, null, progress.Part(start, start + 0.1), cancellationToken).ConfigureAwait(false));

                // Merging the lines of a picture or a program would silently destroy it.
                if (sources[^1].LooksBinary) throw new NotTextException(path);
            }

            // A file without any line break follows the others.
            var ending = sources.Select(source => source.Lines.DominantEnding).FirstOrDefault(found => found != LineEnding.None, LineEnding.CrLf);
            var documents = sources.Select(source => new TextDocument(source, ending)).ToArray();
            var state = await Task.Run(() =>
            {
                var hunks = TextMerger.Merge(documents[2], documents[0], documents[1], progress.Part(0.3, 1), cancellationToken);
                return new State(CreateResult(documents[0], documents[1], documents[2], hunks), hunks);
            }, cancellationToken).ConfigureAwait(false);
            return new MergeSession([.. sources], paths, outputPath, documents, state);
        }
        catch
        {
            foreach (var source in sources) source.Dispose();
            throw;
        }
    }

    public TextDocument GetDocument(CompareSide side) => side switch
    {
        CompareSide.Left => Left,
        CompareSide.Right => Right,
        CompareSide.Base => Base,
        _ => Result,
    };

    /// <summary>The path of one of the inputs.</summary>
    public string GetPath(CompareSide side) => _paths[(int)side];

    public string? GetObstacle(CompareSide side) => side == CompareSide.Result ? null : "Only the result below can be edited.";

    /// <summary>Where a hunk is in the result.</summary>
    public LineRange GetResultRange(int hunk) => new(_resultStarts[hunk], Hunks[hunk].ResultCount);

    /// <summary>The next conflict to decide, starting after a hunk and going on at the other end. -1 if there is none.</summary>
    /// <param name="hunk">The hunk to start from, or -1 for the beginning.</param>
    public int FindOpen(int hunk, int direction)
    {
        int count = Hunks.Length;
        if (OpenCount == 0) return -1;
        if (hunk < 0) hunk = direction > 0 ? -1 : count;
        for (int i = 1; i <= count; i++)
        {
            int index = ((hunk + i * direction) % count + count) % count;
            if (Hunks[index].IsOpen) return index;
        }

        return -1;
    }

    /// <summary>
    /// Decides what the result contains for one hunk. If neither side changed anything there, this only removes
    /// what the user typed, and then the hunk is gone.
    /// </summary>
    public void Take(int hunk, MergeChoice choice) => Take([hunk], choice);

    /// <summary>Decides all conflicts that are still open in the same way.</summary>
    public void TakeForOpen(MergeChoice choice)
    {
        if (OpenCount > 0) Take([.. Enumerable.Range(0, Hunks.Length).Where(index => Hunks[index].IsOpen)], choice);
    }

    public void ReplaceText(TextSelection range, string text, EditKind kind = EditKind.Other)
    {
        var (start, end) = (range.Start, range.End);
        if (start == end && text.Length == 0) return;
        if (GetObstacle(range.Side) is { } obstacle) throw new InvalidOperationException(obstacle);

        var edited = Result.ReplaceText(start, end, text, out int newCount, out var caret);
        int first = start.Line, oldCount = end.Line - start.Line + 1;

        // A line that only got a neighbour, for example with the Enter key at its end, did not change.
        if (HaveSameText(Result, first, edited, first))
        {
            first++;
            oldCount--;
            newCount--;
        }

        if (oldCount > 0 && newCount > 0 && HaveSameText(Result, first + oldCount - 1, edited, first + newCount - 1))
        {
            oldCount--;
            newCount--;
        }

        var hunks = oldCount == 0 && newCount == 0 ? Hunks : UpdateHunks(edited, first, oldCount, newCount);
        bool continues = kind != EditKind.Other && _redo.Count == 0 && _undo.Count > 0 && _lastEdit is { } last
            && last.Kind == kind && (last.Caret == start || last.Caret == end);
        if (!continues) PushUndo();
        Selection = new TextSelection(CompareSide.Result, caret);
        _lastEdit = (kind, caret);
        SetState(new State(edited, hunks));
    }

    /// <remarks>Conflicts that are still open stay as they are, because an edit would count as a decision.</remarks>
    public async Task<ReplaceResult> ReplaceAllAsync(
        CompareSide side, SearchQuery query, string replacement, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (GetObstacle(side) is { } obstacle) throw new InvalidOperationException(obstacle);
        var before = _state;
        List<LineRange> open = [.. Enumerable.Range(0, Hunks.Length).Where(index => Hunks[index].IsOpen).Select(GetResultRange)];
        var replaced = await Task.Run(() => TextReplacer.ReplaceAll(before.Result, query, replacement, open, progress, cancellationToken), cancellationToken);
        if (replaced.Lines.Count == 0) return replaced.Result;
        if (!ReferenceEquals(before, _state)) throw new InvalidOperationException("The text was changed meanwhile.");

        var hunks = UpdateHunks(replaced);
        PushUndo();
        SetState(new State(replaced.Document, hunks));
        return replaced.Result;
    }

    public void EndEditGroup() => _lastEdit = null;

    public void Undo() => Step(_undo, _redo);

    public void Redo() => Step(_redo, _undo);

    public void Reveal(CompareSide side, int line)
    {
        if (!Rows.IsAnyHidden(side, line, line)) return;
        Rows = CreateRows(new TextSelection(side, new TextPosition(line, 0)));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Saves the result. Conflicts that are still open are saved like Git does it, with all three versions
    /// between markers.
    /// </summary>
    /// <param name="path">Another file to save to from now on, which may be overwritten. Null keeps the current one.</param>
    /// <param name="format">Encoding to save in from now on, or null to keep the current one.</param>
    /// <param name="overwriteExternalChanges">Save even if another program replaced the file.</param>
    /// <exception cref="SourceChangedException">The file changed on disk.</exception>
    /// <exception cref="UnrepresentableTextException">The encoding cannot store the text.</exception>
    public async Task SaveAsync(
        string? path = null, TextFormat? format = null, bool overwriteExternalChanges = false, CancellationToken cancellationToken = default)
    {
        string target = path ?? OutputPath ?? throw new InvalidOperationException("There is no file to save to.");
        format ??= Format;
        EndEditGroup();
        var state = _state;
        bool isMerged = OpenCount == 0;
        _stamp = await Task.Run(() =>
        {
            if (path is null && !overwriteExternalChanges && IsChangedOnDisk) throw new SourceChangedException($"'{target}' was changed by another program.", state.Result.IsIntact);
            TextDocumentWriter.Save(isMerged ? state.Result : AddMarkers(state), target, format, cancellationToken);
            return FileStamp.Read(target);
        }, cancellationToken);
        OutputPath = target;
        Format = format;
        IsMerged = isMerged;
        _saved = state.Result;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public (IReadOnlyList<TextSpan> Left, IReadOnlyList<TextSpan> Base, IReadOnlyList<TextSpan> Right) FindHighlights(
        in DiffRow row, string? left, string? middle, string? right)
    {
        if (row.Kind != RowKind.Changed) return ([], [], []);
        if (middle is null)
        {
            // Both sides added a line, so the interesting question is how the two differ.
            if (left is null || right is null || left == right) return ([], [], []);
            var (leftOnly, rightOnly) = InlineDiff.Compare(left, right, TextMerger.Options);
            return (leftOnly, [], rightOnly);
        }

        var (leftFrom, leftTo) = Compare(left);
        var (rightFrom, rightTo) = Compare(right);
        return (leftTo, Join(leftFrom, rightFrom), rightTo);

        (IReadOnlyList<TextSpan>, IReadOnlyList<TextSpan>) Compare(string? side) =>
            side is null || side == middle ? ([], []) : InlineDiff.Compare(middle, side, TextMerger.Options);
    }

    /// <summary>The result can replace one of the inputs, and that is no surprise.</summary>
    private bool IsOutput(string path) =>
        OutputPath is not null && AnyPath.AreEqual(path, OutputPath);

    public void Dispose()
    {
        foreach (var source in _sources) source.Dispose();
    }

    /// <summary>
    /// Merges the documents as far as the changes have been decided. The result has the encoding and line ending
    /// of the left side, unless only the right side changed them.
    /// </summary>
    private static TextDocument CreateResult(TextDocument left, TextDocument right, TextDocument middle, ImmutableArray<MergeHunk> hunks)
    {
        bool hasBase = middle.LineCount > 1 || middle.GetLineLength(0) > 0;
        bool startsWithRight = hasBase && HaveSameStyle(left, middle) && !HaveSameStyle(right, middle);
        var (start, side) = startsWithRight ? (right, CompareSide.Right) : (left, CompareSide.Left);
        return start.ReplaceLines(
            from hunk in hunks
            let taken = hunk.Kind == MergeKind.Both ? side : MergeHunk.GetSides(hunk.Choice)[0]
            where taken != side
            let replaced = hunk.GetRange(side)
            let lines = hunk.GetRange(taken)
            select new LineEdit(
                replaced.Start, replaced.Count, taken switch { CompareSide.Left => left, CompareSide.Right => right, _ => middle }, lines.Start, lines.Count),
            adoptEndings: true);

        static bool HaveSameStyle(TextDocument first, TextDocument second) =>
            first.DefaultEnding == second.DefaultEnding && first.Primary.Format.CodePage == second.Primary.Format.CodePage
            && first.Primary.Format.HasByteOrderMark == second.Primary.Format.HasByteOrderMark;
    }

    private static TextDocument CreateLines(string text) => new(TextSource.FromString(text));

    private static bool HaveSameText(TextDocument first, int firstLine, TextDocument second, int secondLine) =>
        first.GetLineLength(firstLine) <= DisplayRows.MaxLineBytes && second.GetLineLength(secondLine) <= DisplayRows.MaxLineBytes
        && first.GetLineText(firstLine) == second.GetLineText(secondLine);

    /// <summary>Joins two ordered lists of spans into one without overlaps.</summary>
    private static List<TextSpan> Join(IReadOnlyList<TextSpan> first, IReadOnlyList<TextSpan> second)
    {
        var result = new List<TextSpan>();
        foreach (var span in first.Concat(second).OrderBy(span => span.Start))
        {
            if (result.Count > 0 && result[^1] is var last && span.Start <= last.End)
            {
                result[^1] = last with { Length = Math.Max(last.End, span.End) - last.Start };
            }
            else
            {
                result.Add(span);
            }
        }

        return result;
    }

    private TextDocument AddMarkers(State state)
    {
        string left = Path.GetFileName(GetPath(CompareSide.Left)), right = Path.GetFileName(GetPath(CompareSide.Right));
        string middle = NoFile.Is(GetPath(CompareSide.Base)) ? "base" : Path.GetFileName(GetPath(CompareSide.Base));
        var markers = CreateLines($"<<<<<<< {left}\n||||||| {middle}\n=======\n>>>>>>> {right}");
        var edits = new List<LineEdit>();
        int line = 0, previousEnd = 0;
        foreach (var hunk in state.Hunks)
        {
            // Between hunks, the result has the same lines as the base.
            line += hunk.Base.Start - previousEnd;
            if (hunk.IsOpen)
            {
                edits.Add(new LineEdit(line, hunk.ResultCount, markers, 0, 1));
                Insert(Left, hunk.Left);
                Insert(markers, new LineRange(1, 1));
                Insert(Base, hunk.Base);
                Insert(markers, new LineRange(2, 1));
                Insert(Right, hunk.Right);
                Insert(markers, new LineRange(3, 1));
            }

            line += hunk.ResultCount;
            previousEnd = hunk.Base.End;
        }

        return state.Result.ReplaceLines(edits, adoptEndings: true);

        void Insert(TextDocument from, LineRange lines) =>
            edits.Add(new LineEdit(edits[^1].Start + edits[^1].Count, 0, from, lines.Start, lines.Count));
    }

    private void Take(int[] indexes, MergeChoice choice)
    {
        MergeHunk?[] hunks = [.. Hunks];
        var edits = new List<LineEdit>();
        long lineCount = Result.LineCount;
        foreach (int index in indexes)
        {
            var hunk = Hunks[index];
            var sides = MergeHunk.GetSides(hunk.Kind == MergeKind.Unchanged ? MergeChoice.Base : choice);
            int count = 0;
            foreach (var side in sides)
            {
                var lines = hunk.GetRange(side);
                edits.Add(count == 0 && side == sides[0]
                    ? new LineEdit(_resultStarts[index], hunk.ResultCount, GetDocument(side), lines.Start, lines.Count)
                    : new LineEdit(_resultStarts[index] + hunk.ResultCount, 0, GetDocument(side), lines.Start, lines.Count));
                count += lines.Count;
            }

            hunks[index] = hunk.Kind == MergeKind.Unchanged ? null : hunk.With(choice, count, sides.Length == 1 ? sides[0] : null);
            lineCount += count - hunk.ResultCount;
        }

        if (lineCount == 0)
        {
            // Even an empty text has one line.
            edits.Add(new LineEdit(Result.LineCount, 0, CreateLines(""), 0, 1));
            var last = Hunks[indexes[^1]];
            hunks[indexes[^1]] = last.With(last.Kind == MergeKind.Unchanged ? MergeChoice.Edited : choice, 1, null);
        }

        PushUndo();
        SetState(new State(Result.ReplaceLines(edits, adoptEndings: true), [.. hunks.OfType<MergeHunk>()]));
    }

    /// <summary>Finds the hunks for many lines that were replaced at once.</summary>
    private ImmutableArray<MergeHunk> UpdateHunks(ReplacedText replaced)
    {
        var lines = replaced.Lines;
        var hunks = new List<MergeHunk>();
        int next = 0;
        for (int i = 0; i < lines.Count;)
        {
            int line = lines[i].Line, stop = line, growth = 0;
            while (next < Hunks.Length && GetResultRange(next).End <= line) hunks.Add(Hunks[next++]);

            // Everything in one hunk is one edit. Elsewhere, lines below each other are, up to the next hunk.
            bool isInside = next < Hunks.Length && _resultStarts[next] <= line;
            int limit = isInside ? GetResultRange(next).End : next < Hunks.Length ? _resultStarts[next] : int.MaxValue;
            for (; i < lines.Count && lines[i].Line < limit && (isInside || lines[i].Line == stop); i++)
            {
                stop = lines[i].Line + 1;
                growth += lines[i].NewCount - 1;
            }

            hunks.Add(Join(next, isInside ? next + 1 : next, line, stop, growth));
            if (isInside) next++;
        }

        hunks.AddRange(Hunks.AsSpan()[next..]);
        int[] starts = GetResultStarts(hunks);
        return [.. hunks.Where((hunk, index) => !IsUndone(replaced.Document, hunk, starts[index]))];
    }

    /// <summary>True if the user changed something, and the result has the same lines as the base again.</summary>
    private bool IsUndone(TextDocument result, MergeHunk hunk, int start) =>
        hunk.Kind == MergeKind.Unchanged && hunk.ResultCount == hunk.Base.Count && hunk.ResultCount <= MaxCheckedLines
        && Enumerable.Range(0, hunk.ResultCount).All(i => HaveSameText(result, start + i, Base, hunk.Base.Start + i));

    /// <summary>
    /// Finds the hunk for an edit, or makes a new one, after some lines of the result were replaced by others.
    /// If the edit reaches over several hunks, they become one.
    /// </summary>
    private ImmutableArray<MergeHunk> UpdateHunks(TextDocument edited, int line, int oldCount, int newCount)
    {
        // Hunks [first, end) touch the edit.
        int first = 0;
        while (first < Hunks.Length && GetEnd(first) < line) first++;
        int end = first;
        while (end < Hunks.Length && GetStart(end) <= line + oldCount) end++;
        if (oldCount > 0)
        {
            // An edit next to a hunk does not concern it.
            while (first < end && GetEnd(first) <= line) first++;
            while (end > first && GetStart(end - 1) >= line + oldCount) end--;
        }
        else
        {
            // New lines belong to the hunk they are in. On the edge of one they can fill a conflict without lines,
            // or continue something the user has just typed. Anywhere else they are a change of their own.
            int owner = Find(i => GetStart(i) < line && GetEnd(i) > line)
                ?? Find(i => Hunks[i].IsOpen && Hunks[i].ResultCount == 0)
                ?? Find(i => Hunks[i].Choice == MergeChoice.Edited)
                ?? -1;
            if (owner < 0) while (first < end && GetEnd(first) <= line) first++;
            else first = owner;
            end = owner < 0 ? first : owner + 1;
        }

        var hunk = Join(first, end, line, line + oldCount, newCount - oldCount);
        bool isUndone = IsUndone(edited, hunk, first < end ? Math.Min(line, GetStart(first)) : line);
        return [.. Hunks.AsSpan()[..first], .. isUndone ? (ReadOnlySpan<MergeHunk>)[] : [hunk], .. Hunks.AsSpan()[end..]];

        int GetStart(int index) => _resultStarts[index];

        int GetEnd(int index) => _resultStarts[index] + Hunks[index].ResultCount;

        int? Find(Predicate<int> matches)
        {
            for (int i = first; i < end; i++)
            {
                if (matches(i)) return i;
            }

            return null;
        }
    }

    /// <summary>Makes one hunk of the hunks from first to end and of the result's lines from start to stop.</summary>
    private MergeHunk Join(int first, int end, int start, int stop, int growth)
    {
        // Before the first hunk, all documents have the same line numbers. After a hunk they go on together.
        var next = first == 0
            ? new LineNumbers()
            : new LineNumbers(Hunks[first - 1].Left.End, Hunks[first - 1].Right.End, Hunks[first - 1].Base.End, GetResultRange(first - 1).End);
        if (first < end) start = Math.Min(start, _resultStarts[first]);
        next = next.Skip(SideSet.All, start - next.Result);

        var origin = next;
        var kind = MergeKind.Unchanged;
        var runs = ImmutableArray.CreateBuilder<MergeRun>();
        for (int i = first; i < end; i++)
        {
            AddEqual(_resultStarts[i]);
            var hunk = Hunks[i];
            runs.AddRange(hunk.Runs);
            next = new LineNumbers(hunk.Left.End, hunk.Right.End, hunk.Base.End, GetResultRange(i).End);
            if (kind == MergeKind.Unchanged) kind = hunk.Kind;
            else if (hunk.Kind == MergeKind.Conflict) kind = MergeKind.Conflict;
            else if (kind != MergeKind.Conflict && kind != hunk.Kind && hunk.Kind != MergeKind.Unchanged) kind = MergeKind.Both;
        }

        AddEqual(Math.Max(stop, next.Result));

        // As long as no lines come or go, they stay next to the ones they came from.
        CompareSide? follows = growth != 0 ? null : end - first == 1 && runs.Count == Hunks[first].Runs.Length ? Hunks[first].ResultFollows
            : first == end ? CompareSide.Base : null;
        return new MergeHunk
        {
            Left = LineRange.FromTo(origin.Left, next.Left),
            Right = LineRange.FromTo(origin.Right, next.Right),
            Base = LineRange.FromTo(origin.Base, next.Base),
            Kind = kind,
            Choice = MergeChoice.Edited,
            ResultCount = next.Result - origin.Result + growth,
            ResultFollows = follows,
            Runs = runs.ToImmutable(),
        };

        void AddEqual(int resultEnd)
        {
            int lines = resultEnd - next.Result;
            if (lines == 0) return;
            runs.Add(new MergeRun(next, SideSet.Both | SideSet.Base, lines));
            next = next.Skip(SideSet.All, lines);
        }
    }

    private void Step(List<(State State, TextSelection Selection)> from, List<(State State, TextSelection Selection)> to)
    {
        if (from.Count == 0) return;
        var (state, selection) = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add((_state, Selection));
        _lastEdit = null;
        Selection = selection;
        SetState(state);
    }

    private void PushUndo()
    {
        // Every step has its own list of hunks, which can take up megabytes.
        int limit = Math.Clamp(MaxStoredHunks / Math.Max(1, Hunks.Length), MinUndoSteps, MaxUndoSteps);
        _undo.Add((_state, Selection));
        if (_undo.Count > limit) _undo.RemoveRange(0, _undo.Count - limit);
        _redo.Clear();
        _lastEdit = null;
    }

    private void SetState(State state)
    {
        _state = state;
        Selection = Selection.ClampTo(GetDocument(Selection.Side));
        Rows = Update();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Finds out where the hunks are now, and puts the lines next to each other.</summary>
    private RowMap Update()
    {
        _resultStarts = GetResultStarts(Hunks);
        ConflictCount = Hunks.Count(hunk => hunk.Kind == MergeKind.Conflict);
        OpenCount = Hunks.Count(hunk => hunk.IsOpen);
        return CreateRows(Selection);
    }

    private static int[] GetResultStarts(IReadOnlyList<MergeHunk> hunks)
    {
        int[] starts = new int[hunks.Count];
        int shift = 0;
        for (int i = 0; i < starts.Length; i++)
        {
            starts[i] = hunks[i].Base.Start + shift;
            shift += hunks[i].ResultCount - hunks[i].Base.Count;
        }

        return starts;
    }

    /// <param name="visible">Keeps the line with the cursor on screen even if it is not near a change.</param>
    private RowMap CreateRows(TextSelection visible)
    {
        int? context = ShowsOnlyDifferences ? ContextLines : null;
        int? line = ShowsOnlyDifferences ? ToBaseLine(visible.Side, visible.Caret.Line) : null;
        var rows = new RowMap(Hunks.Length);
        var next = new LineNumbers();
        for (int i = 0; i < Hunks.Length; i++)
        {
            var hunk = Hunks[i];
            rows.AddEqual(next, SideSet.All, hunk.Base.Start - next.Base, i > 0, true, context, line - next.Base);
            rows.StartHunk(i);
            next = AddRows(rows, i, hunk);
        }

        rows.AddEqual(next, SideSet.All, Base.LineCount - next.Base, Hunks.Length > 0, false, context, line - next.Base);
        return rows;
    }

    private LineNumbers AddRows(RowMap rows, int index, MergeHunk hunk)
    {
        int result = _resultStarts[index], rest = hunk.ResultCount;
        bool follows = hunk.ResultFollows is { } followed && hunk.GetRange(followed).Count == rest;
        foreach (var run in hunk.Runs)
        {
            // Rows that have a line of the result next to the inputs, and then those that do not.
            int beside = !follows ? Math.Min(rest, run.Lines) : (run.Sides & (SideSet)(1 << (int)hunk.ResultFollows!)) != 0 ? run.Lines : 0;
            var first = run.First with { Result = result };
            rows.Add(RowKind.Changed, first, run.Sides | SideSet.Result, beside, index);
            result += beside;
            rest -= beside;
            rows.Add(RowKind.Changed, first.Skip(run.Sides | SideSet.Result, beside), run.Sides, run.Lines - beside, index);
        }

        var end = new LineNumbers(hunk.Left.End, hunk.Right.End, hunk.Base.End, result);
        rows.Add(RowKind.Changed, end, SideSet.Result, rest, index);
        return end with { Result = result + rest };
    }

    /// <summary>The line of the base that equals the given line, or null if the line is part of a hunk.</summary>
    private int? ToBaseLine(CompareSide side, int line)
    {
        int low = 0, high = Hunks.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (GetRange(middle).Start <= line) low = middle + 1;
            else high = middle;
        }

        if (low == 0) return line;
        int end = GetRange(low - 1).End;
        return line < end ? null : line - end + Hunks[low - 1].Base.End;

        LineRange GetRange(int hunk) => side == CompareSide.Result ? GetResultRange(hunk) : Hunks[hunk].GetRange(side);
    }
}
