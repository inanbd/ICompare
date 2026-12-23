using ICompare.Core.Diff;
using ICompare.Core.Text;

namespace ICompare.Core;

public enum CompareSide
{
    Left,
    Right,
}

/// <summary>
/// Two open files, their differences and the user's edits. Methods must be called from one thread at a
/// time; the slow ones do their work in the background and change the session only when they succeed.
/// </summary>
public sealed class TextCompareSession : IDisposable
{
    private const int MaxUndoSteps = 1000;

    private sealed record State(TextDocument Left, TextDocument Right, TextDiff Diff, RowMap Rows, CompareOptions Options);

    private readonly List<State> _undo = [];
    private readonly Stack<State> _redo = new();
    private readonly TextSource[] _sources;
    private readonly string[] _paths;
    private readonly FileStamp?[] _stamps;
    private readonly TextFormat[] _formats;
    private readonly TextDocument[] _saved;
    private State _state;

    private TextCompareSession(TextSource left, TextSource right, State state)
    {
        _sources = [left, right];
        _paths = [left.Path!, right.Path!];
        _stamps = [((FileByteSource)left.Bytes).Stamp, ((FileByteSource)right.Bytes).Stamp];
        _formats = [left.Format, right.Format];
        _saved = [state.Left, state.Right];
        _state = state;
    }

    /// <summary>Raised after an edit, undo, redo, recompare or save.</summary>
    public event EventHandler? Changed;

    public TextDocument Left => _state.Left;
    public TextDocument Right => _state.Right;
    public TextDiff Diff => _state.Diff;
    public RowMap Rows => _state.Rows;
    public CompareOptions Options => _state.Options;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public static async Task<TextCompareSession> OpenAsync(
        string leftPath, string rightPath, CompareOptions options,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        TextSource? left = null, right = null;
        try
        {
            left = await TextSource.OpenAsync(leftPath, null, Scale(progress, 0, 0.2), cancellationToken).ConfigureAwait(false);
            right = await TextSource.OpenAsync(rightPath, null, Scale(progress, 0.2, 0.4), cancellationToken).ConfigureAwait(false);

            // A file without any line break has no ending of its own, so it follows the other file.
            var leftDocument = new TextDocument(left, Known(right.Lines.DominantEnding));
            var rightDocument = new TextDocument(right, Known(left.Lines.DominantEnding));
            var state = await CompareAsync(leftDocument, rightDocument, options, Scale(progress, 0.4, 1), cancellationToken)
                .ConfigureAwait(false);
            return new TextCompareSession(left, right, state);
        }
        catch
        {
            left?.Dispose();
            right?.Dispose();
            throw;
        }

        static LineEnding Known(LineEnding ending) => ending == LineEnding.None ? LineEnding.CrLf : ending;
    }

    public TextDocument GetDocument(CompareSide side) => side == CompareSide.Left ? Left : Right;

    public string GetPath(CompareSide side) => _paths[(int)side];

    /// <summary>The encoding the side is saved in.</summary>
    public TextFormat GetFormat(CompareSide side) => _formats[(int)side];

    /// <summary>True if the side has edits that are not saved.</summary>
    public bool IsModified(CompareSide side) => !ReferenceEquals(GetDocument(side), _saved[(int)side]);

    /// <summary>True if another program changed or deleted the file since it was opened or saved here.</summary>
    public bool IsChangedOnDisk(CompareSide side) => FileStamp.Read(_paths[(int)side]) != _stamps[(int)side];

    /// <summary>Copies one difference to the given side.</summary>
    public void CopyHunk(int index, CompareSide target)
    {
        var hunk = Diff.Hunks[index];
        bool adopt = Options.IgnoreLineEndings;
        bool toRight = target == CompareSide.Right;
        var left = toRight ? Left : Left.ReplaceLines(hunk.LeftStart, hunk.LeftCount, Right, hunk.RightStart, hunk.RightCount, adopt);
        var right = toRight ? Right.ReplaceLines(hunk.RightStart, hunk.RightCount, Left, hunk.LeftStart, hunk.LeftCount, adopt) : Right;
        Apply(left, right, Diff.Resolve(index, toRight));
    }

    /// <summary>Copies every difference to the given side.</summary>
    public void CopyAllHunks(CompareSide target)
    {
        if (Diff.Hunks.IsEmpty) return;
        bool adopt = Options.IgnoreLineEndings;
        var left = target == CompareSide.Right
            ? Left
            : Left.ReplaceLines(Diff.Hunks.Select(h => (h.LeftStart, h.LeftCount, h.RightStart, h.RightCount)), Right, adopt);
        var right = target == CompareSide.Left
            ? Right
            : Right.ReplaceLines(Diff.Hunks.Select(h => (h.RightStart, h.RightCount, h.LeftStart, h.LeftCount)), Left, adopt);
        Apply(left, right, new TextDiff([], [], isIdentical: false));
    }

    public async Task UndoAsync(CancellationToken cancellationToken = default)
    {
        if (!CanUndo) return;
        var state = await WithCurrentOptionsAsync(_undo[^1], cancellationToken);
        _redo.Push(_state);
        _undo.RemoveAt(_undo.Count - 1);
        SetState(state);
    }

    public async Task RedoAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRedo) return;
        var state = await WithCurrentOptionsAsync(_redo.Peek(), cancellationToken);
        _undo.Add(_state);
        _redo.Pop();
        SetState(state);
    }

    /// <summary>Compares again with different options, keeping edits and undo history.</summary>
    public async Task SetOptionsAsync(
        CompareOptions options, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        SetState(await CompareAsync(Left, Right, options, progress, cancellationToken));

    /// <summary>Saves one side to its own file.</summary>
    /// <param name="format">Encoding to save in from now on, or null to keep the current one.</param>
    /// <param name="overwriteExternalChanges">Save even if another program replaced the file.</param>
    /// <exception cref="SourceChangedException">The file changed on disk.</exception>
    /// <exception cref="UnrepresentableTextException">The encoding cannot store the copied text.</exception>
    public async Task SaveAsync(
        CompareSide side, TextFormat? format = null, bool overwriteExternalChanges = false, CancellationToken cancellationToken = default)
    {
        string path = GetPath(side);
        var document = GetDocument(side);
        format ??= GetFormat(side);
        if (!overwriteExternalChanges && IsChangedOnDisk(side))
        {
            throw new SourceChangedException($"'{path}' was changed by another program.", document.IsIntact);
        }

        await Task.Run(() => TextDocumentWriter.Save(document, path, format, cancellationToken), cancellationToken);
        _stamps[(int)side] = FileStamp.Read(path);
        _formats[(int)side] = format;
        _saved[(int)side] = document;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        foreach (var source in _sources) source.Dispose();
    }

    private void Apply(TextDocument left, TextDocument right, TextDiff diff)
    {
        _undo.Add(_state);
        if (_undo.Count > MaxUndoSteps) _undo.RemoveAt(0);
        _redo.Clear();
        SetState(new State(left, right, diff, new RowMap(diff, left.LineCount, right.LineCount), Options));
    }

    private void SetState(State state)
    {
        _state = state;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private Task<State> WithCurrentOptionsAsync(State state, CancellationToken cancellationToken) =>
        state.Options == Options
            ? Task.FromResult(state)
            : CompareAsync(state.Left, state.Right, Options, null, cancellationToken);

    private static Task<State> CompareAsync(
        TextDocument left, TextDocument right, CompareOptions options, IProgress<double>? progress, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            var diff = TextComparer.Compare(left, right, options, progress, cancellationToken);
            return new State(left, right, diff, new RowMap(diff, left.LineCount, right.LineCount), options);
        }, cancellationToken);

    private static IProgress<double>? Scale(IProgress<double>? progress, double from, double to) =>
        progress is null ? null : new ScaledProgress(progress, from, to);

    private sealed class ScaledProgress(IProgress<double> target, double from, double to) : IProgress<double>
    {
        public void Report(double value) => target.Report(from + value * (to - from));
    }
}
