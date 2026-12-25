using ICompare.Core.Diff;
using ICompare.Core.Documents;
using ICompare.Core.Editing;
using ICompare.Core.Folders;
using ICompare.Core.Syntax;
using ICompare.Core.Text;
using ICompare.Core.Tidying;

namespace ICompare.Core;

/// <summary>
/// Two open files, their differences and the user's edits. Methods must be called from one thread at a
/// time; the slow ones do their work in the background and change the session only when they succeed.
/// </summary>
public sealed class TextCompareSession : ITextSession, IDisposable
{
    private static readonly CompareSide[] BothSides = [CompareSide.Left, CompareSide.Right];

    private const int MaxUndoSteps = 1000;

    /// <summary>Results with more differences than this are kept only for the latest steps.</summary>
    private const int LargeDiff = 10_000;
    private const int MaxLargeDiffs = 20;

    /// <summary>Lines shown around each difference when equal lines are hidden.</summary>
    private const int ContextLines = 3;

    /// <param name="IsApproximate">The differences were updated around an edit instead of found by a full comparison.</param>
    private sealed record State(TextDocument Left, TextDocument Right, TextDiff Diff, CompareOptions Options, bool IsApproximate);

    /// <summary>A state to go back to, with the cursor as it was then.</summary>
    /// <param name="HasDiff">False if the differences were dropped to save memory and have to be found again.</param>
    private sealed record Step(State State, TextSelection Selection, bool HasDiff = true);

    /// <param name="Filter">Tells which differences count, or null if all of them do.</param>
    private sealed record Compared(State State, ImportanceFilter? Filter);

    private readonly List<Step> _undo = [];
    private readonly List<Step> _redo = [];
    private readonly TextSource[] _sources;
    private readonly string[] _paths;
    private readonly bool[] _areInArchives;
    private readonly DocumentText?[] _documents;
    private readonly TidyText?[] _tidied;
    private readonly FileStamp?[] _stamps;
    private readonly TextFormat[] _formats;
    private readonly TextDocument[] _saved;
    private readonly (Language? Left, Language? Right) _languages;
    private State _state;
    private ImportanceFilter? _filter;
    private (EditKind Kind, CompareSide Side, TextPosition Caret)? _lastEdit;
    private bool _showsOnlyDifferences;

    /// <summary>A file that was opened.</summary>
    /// <param name="Format">The encoding of the file. The text can be in another one.</param>
    /// <param name="Document">Only if it is a Word or PDF file.</param>
    /// <param name="Tidied">Only if the text is a tidied up version of the file.</param>
    private sealed record OpenFile(string Path, FileStamp? Stamp, TextSource Text, TextFormat Format, DocumentText? Document = null, TidyText? Tidied = null)
    {
        public OpenFile(TextSource text)
            : this(text.Path!, (text.Bytes as FileByteSource)?.Stamp, text, text.Format)
        {
        }
    }

    private TextCompareSession(OpenFile left, OpenFile right, (Language? Left, Language? Right) languages, Compared compared)
    {
        var state = compared.State;
        _sources = [left.Text, right.Text];
        _paths = [left.Path, right.Path];
        _areInArchives = [.. _paths.Select(AnyPath.IsInArchive)];
        _documents = [left.Document, right.Document];
        _tidied = [left.Tidied, right.Tidied];
        _stamps = [left.Stamp, right.Stamp];
        _formats = [left.Format, right.Format];
        _saved = [state.Left, state.Right];
        _languages = languages;
        _state = state;
        _filter = compared.Filter;
        Rows = CreateRows(null);
    }

    /// <summary>Raised after an edit, undo, redo, recompare or save, and when other rows are shown.</summary>
    public event EventHandler? Changed;

    public TextDocument Left => _state.Left;
    public TextDocument Right => _state.Right;
    public TextDiff Diff => _state.Diff;
    public RowMap Rows { get; private set; }
    public CompareOptions Options => _state.Options;

    public IReadOnlyList<CompareSide> Sides => BothSides;

    public TextSelection Selection { get; set; }

    /// <summary>True after typing, until <see cref="RefineAsync"/> has compared the whole files again.</summary>
    public bool IsApproximate => _state.IsApproximate;

    /// <summary>Hides equal lines that are not near a difference.</summary>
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

    public static async Task<TextCompareSession> OpenAsync(
        string leftPath, string rightPath, CompareOptions options,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        TextSource? left = null, right = null;
        try
        {
            left = await TextSource.OpenAsync(leftPath, null, progress.Part(0, 0.2), cancellationToken).ConfigureAwait(false);
            right = await TextSource.OpenAsync(rightPath, null, progress.Part(0.2, 0.4), cancellationToken).ConfigureAwait(false);
            return await CreateAsync(new OpenFile(left), new OpenFile(right), options, progress.Part(0.4, 1), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            left?.Dispose();
            right?.Dispose();
            throw;
        }
    }

    /// <summary>Compares the text of Word and PDF files, or one of them with a text file. Nothing can be changed then.</summary>
    /// <param name="withNumbers">
    /// Compare the numbers of lists and footnotes too, although one more item changes all that follow. Only Word
    /// can leave them out, so this matters only for two Word files.
    /// </param>
    /// <exception cref="NotSupportedException">The files cannot be compared as documents. The message says why.</exception>
    public static Task<TextCompareSession> OpenDocumentsAsync(
        string leftPath, string rightPath, CompareOptions options, bool withNumbers = false,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        DocumentFormat? leftFormat = Document.Detect(leftPath, cancellationToken), rightFormat = Document.Detect(rightPath, cancellationToken);
        if (leftFormat is null && rightFormat is null) throw new NotSupportedException("There is no Word or PDF file to compare.");
        withNumbers = GetNumbersMode(leftFormat, rightFormat) ?? withNumbers;
        var left = Open(leftPath, progress.Part(0, 0.45));
        var right = Open(rightPath, progress.Part(0.45, 0.9));
        var session = await CreateAsync(left, right, options, progress.Part(0.9, 1), cancellationToken).ConfigureAwait(false);
        session.HasNumbersChoice = GetNumbersMode(leftFormat, rightFormat) is null;
        session.HasSameBytes = session.Diff.Hunks.IsEmpty && session.HasFile(CompareSide.Left) && session.HasFile(CompareSide.Right)
            && ContentComparer.AreEqual(left.Path, right.Path, cancellationToken);
        return session;

        OpenFile Open(string path, IProgress<double>? part)
        {
            if (NoFile.Is(path)) return new OpenFile(NoFile.Path, null, TextSource.FromBytes(default), TextFormat.Utf8);
            path = AnyPath.GetFullPath(path);
            var stamp = FileStamp.Read(path);
            if (Document.Read(path, withNumbers, part, cancellationToken) is { } document)
            {
                if (document.PageCount > 0 && document.Text.IsEmpty) throw new NotSupportedException($"{Path.GetFileName(path)} has only pictures and no text.");
                return new OpenFile(path, stamp, TextSource.FromBytes(document.Text, TextFormat.Utf8), TextFormat.Utf8, document);
            }

            // Empty lines and the like do not count, because they do not count in documents either.
            using var file = TextSource.Open(new FileByteSource(path, cancellationToken), null, path, part, cancellationToken);
            if (file.LooksBinary) throw new NotSupportedException($"{Path.GetFileName(path)} is not text.");
            var paragraphs = new ParagraphList();
            for (int line = 0; line < file.LineCount; line++) paragraphs.Add(file.GetLineText(line));
            return new OpenFile(path, stamp, TextSource.FromBytes(paragraphs.ToUtf8(), TextFormat.Utf8), file.Format);
        }

        // PDF files always have the numbers, and the old format of Word never.
        static bool? GetNumbersMode(DocumentFormat? left, DocumentFormat? right) =>
            left == DocumentFormat.OldWord || right == DocumentFormat.OldWord ? false
            : (left ?? right) == DocumentFormat.Word && (right ?? left) == DocumentFormat.Word && left is not null && right is not null ? null
            : true;
    }, cancellationToken);

    /// <summary>True if both sides can be compared without their layout.</summary>
    public bool CanTidy => !HasDocuments && !IsTidied && BothSides.Any(HasFile) && BothSides.All(side => !HasFile(side) || Tidier.CanTidy(GetLanguage(side), GetTidyPath(side)));

    /// <summary>True if this shows the contents of files in one and the same layout, whatever they really look like.</summary>
    public bool IsTidied => _tidied.Any(text => text is not null);

    /// <summary>
    /// Compares the contents of both sides, also what is not saved yet, in one and the same layout. This session stays as
    /// it is, and must stay open as long as somebody wants to go back to it.
    /// </summary>
    /// <exception cref="NotSupportedException">A file cannot be tidied up. The message says why.</exception>
    public Task<TextCompareSession> TidyAsync(
        TidyOptions tidyOptions, CompareOptions options, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        TextDocument leftDocument = Left, rightDocument = Right;
        return Task.Run(async () =>
        {
            // One after the other, because large files need a lot of memory.
            var left = Tidy(CompareSide.Left, leftDocument);
            progress?.Report(0.4);
            var right = Tidy(CompareSide.Right, rightDocument);
            return await CreateAsync(left, right, options, progress.Part(0.8, 1), cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

        OpenFile Tidy(CompareSide side, TextDocument document)
        {
            var tidied = HasFile(side) ? Tidier.Tidy(GetLanguage(side), GetTidyPath(side), Path.GetFileName(GetPath(side)), document, tidyOptions, cancellationToken) : new TidyText(default, [], []);
            return new OpenFile(GetPath(side), _stamps[(int)side], TextSource.FromBytes(tidied.Text, TextFormat.Utf8), GetFormat(side), Tidied: tidied);
        }
    }

    /// <summary>Where a line of a tidied up text comes from in the file.</summary>
    public TextPosition GetPlaceInFile(CompareSide side, int line) => _tidied[(int)side]?.GetSource(line) ?? new TextPosition(line, 0);

    /// <summary>The line of a tidied up text that has what is at a place in the file.</summary>
    public int FindTidiedLine(CompareSide side, TextPosition place) => _tidied[(int)side]?.FindLine(place) ?? place.Line;

    private Language? GetLanguage(CompareSide side) => side == CompareSide.Left ? _languages.Left : _languages.Right;

    /// <summary>The name that tells which rules a side follows. A temporary file follows the ones of the other side.</summary>
    private string GetTidyPath(CompareSide side) =>
        Languages.Find(GetPath(side)) is null && GetPath(side == CompareSide.Left ? CompareSide.Right : CompareSide.Left) is var other && Languages.Find(other) is not null ? other : GetPath(side);

    private static async Task<TextCompareSession> CreateAsync(
        OpenFile left, OpenFile right, CompareOptions options, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        // A file without any line break has no ending of its own, so it follows the other file.
        var leftDocument = new TextDocument(left.Text, Known(right.Text.Lines.DominantEnding));
        var rightDocument = new TextDocument(right.Text, Known(left.Text.Lines.DominantEnding));
        var languages = left.Document is null && right.Document is null ? FindLanguages() : default;
        var compared = await CompareAsync(null, null, leftDocument, rightDocument, options, languages, progress, cancellationToken).ConfigureAwait(false);
        return new TextCompareSession(left, right, languages, compared);

        // The other file helps if the name of one says nothing, such as that of a temporary file.
        (Language? Left, Language? Right) FindLanguages()
        {
            Language? leftLanguage = Language.Find(left.Path, leftDocument), rightLanguage = Language.Find(right.Path, rightDocument);
            return (leftLanguage ?? rightLanguage, rightLanguage ?? leftLanguage);
        }

        static LineEnding Known(LineEnding ending) => ending == LineEnding.None ? LineEnding.CrLf : ending;
    }

    public TextDocument GetDocument(CompareSide side) => side == CompareSide.Left ? Left : Right;

    public string GetPath(CompareSide side) => _paths[(int)side];

    /// <summary>The Word or PDF file that the text of a side is from, or null if it is a text file.</summary>
    public DocumentText? GetSource(CompareSide side) => _documents[(int)side];

    /// <summary>True if one of the files is a Word or PDF file.</summary>
    public bool HasDocuments => _documents.Any(document => document is not null);

    bool ITextSession.HasCells => HasDocuments;

    /// <summary>True if numbers of lists can be compared or not.</summary>
    public bool HasNumbersChoice { get; private set; }

    /// <summary>True if two documents without differences in their text are the same in everything else.</summary>
    public bool HasSameBytes { get; private set; }

    /// <summary>False if the side is empty because there is no such file.</summary>
    public bool HasFile(CompareSide side) => !NoFile.Is(GetPath(side));

    public string? GetObstacle(CompareSide side) =>
        !HasFile(side) ? "There is no file on this side."
        : HasDocuments ? "The text of documents can only be compared, not changed."
        : IsTidied ? "This is not how the text looks in the file. To change something, go back to the text as it is."
        : _areInArchives[(int)side] ? "Files in archives cannot be changed."
        : null;

    /// <summary>The encoding the side is saved in.</summary>
    public TextFormat GetFormat(CompareSide side) => _formats[(int)side];

    /// <summary>True if the side has edits that are not saved.</summary>
    public bool IsModified(CompareSide side) => !ReferenceEquals(GetDocument(side), _saved[(int)side]);

    /// <summary>The version of the file that was opened or saved last. Null if there is no file.</summary>
    public FileStamp? GetStamp(CompareSide side) => _stamps[(int)side];

    /// <summary>True if another program changed or deleted the file since it was opened or saved here.</summary>
    public bool IsChangedOnDisk(CompareSide side) => HasFile(side) && FileStamp.Read(_paths[(int)side]) != _stamps[(int)side];

    /// <summary>Copies one difference to the given side.</summary>
    public void CopyHunk(int index, CompareSide target)
    {
        ThrowIfReadOnly(target);
        var hunk = Diff.Hunks[index];
        bool adopt = Options.IgnoreLineEndings;
        bool toRight = target == CompareSide.Right;
        var left = toRight ? Left : Left.ReplaceLines(hunk.LeftStart, hunk.LeftCount, Right, hunk.RightStart, hunk.RightCount, adopt);
        var right = toRight ? Right.ReplaceLines(hunk.RightStart, hunk.RightCount, Left, hunk.LeftStart, hunk.LeftCount, adopt) : Right;
        Apply(left, right, Diff.Resolve(index, toRight));
    }

    /// <summary>Copies every difference that counts to the given side.</summary>
    public void CopyAllHunks(CompareSide target)
    {
        ThrowIfReadOnly(target);
        if (Diff.ImportantCount == 0) return;
        bool adopt = Options.IgnoreLineEndings;
        var hunks = Diff.Hunks.Where(hunk => !hunk.IsUnimportant);
        var left = target == CompareSide.Right
            ? Left
            : Left.ReplaceLines(hunks.Select(h => new LineEdit(h.LeftStart, h.LeftCount, Right, h.RightStart, h.RightCount)), adopt);
        var right = target == CompareSide.Left
            ? Right
            : Right.ReplaceLines(hunks.Select(h => new LineEdit(h.RightStart, h.RightCount, Left, h.LeftStart, h.LeftCount)), adopt);
        Apply(left, right, Diff.ResolveImportant(toRight: target == CompareSide.Right));
    }

    public void ReplaceText(TextSelection range, string text, EditKind kind = EditKind.Other)
    {
        var (start, end) = (range.Start, range.End);
        if (start == end && text.Length == 0) return;
        ThrowIfReadOnly(range.Side);

        var edited = GetDocument(range.Side).ReplaceText(start, end, text, out int lineCount, out var caret);
        var left = range.Side == CompareSide.Left ? edited : Left;
        var right = range.Side == CompareSide.Right ? edited : Right;
        var filter = _filter?.Update(left, right);
        var diff = TextComparer.Update(Diff, left, right, range.Side, start.Line, end.Line - start.Line + 1, lineCount, Options, filter);

        bool continues = kind != EditKind.Other && _redo.Count == 0 && _undo.Count > 0 && _lastEdit is { } last
            && last.Kind == kind && last.Side == range.Side && (last.Caret == start || last.Caret == end);
        if (!continues) PushUndo(Selection);
        Selection = new TextSelection(range.Side, caret);
        _lastEdit = (kind, range.Side, caret);
        SetState(new Compared(new State(left, right, diff, Options, IsApproximate: true), filter));
    }

    public async Task<ReplaceResult> ReplaceAllAsync(
        CompareSide side, SearchQuery query, string replacement, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ThrowIfReadOnly(side);
        var before = _state;
        var document = GetDocument(side);
        var replaced = await Task.Run(() => TextReplacer.ReplaceAll(document, query, replacement, [], progress.Part(0, 0.5), cancellationToken), cancellationToken);
        if (replaced.Lines.Count == 0) return replaced.Result;

        var (left, right) = side == CompareSide.Left ? (replaced.Document, Right) : (Left, replaced.Document);
        var compared = await CompareAsync(null, _filter, left, right, Options, _languages, progress.Part(0.5, 1), cancellationToken);
        if (!ReferenceEquals(before, _state)) throw new InvalidOperationException("The text was changed meanwhile.");
        PushUndo(Selection);
        SetState(compared);
        return replaced.Result;
    }

    public void EndEditGroup() => _lastEdit = null;

    public async Task UndoAsync(CancellationToken cancellationToken = default)
    {
        if (!CanUndo) return;
        var step = _undo[^1];
        var compared = await LoadAsync(step, cancellationToken);
        Push(_redo, new Step(_state, Selection));
        _undo.RemoveAt(_undo.Count - 1);
        Restore(compared, step.Selection);
    }

    public async Task RedoAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRedo) return;
        var step = _redo[^1];
        var compared = await LoadAsync(step, cancellationToken);
        Push(_undo, new Step(_state, Selection));
        _redo.RemoveAt(_redo.Count - 1);
        Restore(compared, step.Selection);
    }

    /// <summary>Compares again with different options, keeping edits and undo history.</summary>
    public async Task SetOptionsAsync(
        CompareOptions options, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var (left, right) = (Left, Right);
            var compared = await CompareAsync(_state, _filter, left, right, options, _languages, progress, cancellationToken);
            if (!ReferenceEquals(left, Left) || !ReferenceEquals(right, Right)) continue; // Edited meanwhile.
            SetState(compared);
            return;
        }
    }

    /// <summary>
    /// Compares the whole files again after typing. Does nothing if the documents are edited meanwhile; the
    /// session is then still approximate.
    /// </summary>
    public async Task RefineAsync(CancellationToken cancellationToken = default)
    {
        var current = _state;
        if (!current.IsApproximate) return;
        var refined = await CompareAsync(null, _filter, current.Left, current.Right, current.Options, _languages, null, cancellationToken);
        if (!ReferenceEquals(current, _state) || cancellationToken.IsCancellationRequested) return;

        bool isSame = _filter?.IsComplete != false && refined.State.Diff.Hunks.AsSpan().SequenceEqual(current.Diff.Hunks.AsSpan());
        if (isSame) (_state, _filter) = (current with { IsApproximate = false }, refined.Filter);
        else SetState(refined);
    }

    public void Reveal(CompareSide side, int line)
    {
        if (!Rows.IsAnyHidden(side, line, line)) return;
        Rows = CreateRows(new TextSelection(side, new TextPosition(line, 0)));
        Changed?.Invoke(this, EventArgs.Empty);
    }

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
        EndEditGroup();
        _stamps[(int)side] = await Task.Run(() =>
        {
            if (!overwriteExternalChanges && IsChangedOnDisk(side)) throw new SourceChangedException($"'{path}' was changed by another program.", document.IsIntact);
            TextDocumentWriter.Save(document, path, format, cancellationToken);
            return FileStamp.Read(path);
        }, cancellationToken);
        _formats[(int)side] = format;
        _saved[(int)side] = document;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public (IReadOnlyList<TextSpan> Left, IReadOnlyList<TextSpan> Base, IReadOnlyList<TextSpan> Right) FindHighlights(
        in DiffRow row, string? left, string? middle, string? right)
    {
        if (row.Kind != RowKind.Changed) return ([], [], []);
        var (leftSpans, rightSpans) = InlineDiff.Compare(left!, right!, Options);
        return (leftSpans, [], rightSpans);
    }

    public bool IsUnimportant(in DiffRow row) => row.Hunk >= 0 && _filter?.IsUnimportant(row, Diff.Hunks[row.Hunk]) == true;

    public IReadOnlyList<TextSpan> FindUnimportant(in DiffRow row, CompareSide side, string text) =>
        row.Hunk >= 0 && _filter is not null ? _filter.FindUnimportant(side, row.GetLine(side), text, Diff.Hunks[row.Hunk]) : [];

    public void Dispose()
    {
        foreach (var source in _sources) source.Dispose();
    }

    private void ThrowIfReadOnly(CompareSide side)
    {
        if (GetObstacle(side) is { } obstacle) throw new InvalidOperationException(obstacle);
    }

    private void Apply(TextDocument left, TextDocument right, TextDiff diff)
    {
        PushUndo(Selection);

        // With other comments before them, differences may count that did not, and the other way round.
        SetState(new Compared(new State(left, right, diff, Options, _state.IsApproximate || _filter is not null), _filter?.Update(left, right)));
    }

    private void PushUndo(TextSelection selection)
    {
        Push(_undo, new Step(_state, selection));
        _redo.Clear();
        _lastEdit = null;
    }

    private static void Push(List<Step> steps, Step step)
    {
        steps.Add(step);
        if (steps.Count > MaxUndoSteps) steps.RemoveAt(0);

        // Every step has its own list of differences, which can take up megabytes.
        int index = steps.Count - 1 - MaxLargeDiffs;
        if (index >= 0 && steps[index] is { HasDiff: true, State.Diff.Hunks.Length: > LargeDiff } old)
        {
            steps[index] = old with { State = old.State with { Diff = new TextDiff([], [], isIdentical: false) }, HasDiff = false };
        }
    }

    private void Restore(Compared compared, TextSelection selection)
    {
        _lastEdit = null;
        Selection = selection;
        SetState(compared);
    }

    private void SetState(Compared compared)
    {
        (_state, _filter) = compared;
        Selection = Selection.ClampTo(GetDocument(Selection.Side));
        Rows = CreateRows(Selection);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <param name="visible">Keeps the line with the cursor on screen even if it is not near a difference.</param>
    private RowMap CreateRows(TextSelection? visible)
    {
        if (!_showsOnlyDifferences) return new RowMap(Diff, Left.LineCount);
        return new RowMap(Diff, Left.LineCount, ContextLines, visible is { } selection ? (selection.Side, selection.Caret.Line) : null);
    }

    /// <summary>The same comparison for another thread, which can go on reading rows while this one is used. There is nothing to dispose.</summary>
    /// <param name="showsAll">False to leave out what is equal, except for a few lines around each difference.</param>
    internal TextCompareSession CreateSnapshot(bool showsAll)
    {
        var copy = (TextCompareSession)MemberwiseClone();
        copy.Changed = null;
        copy._filter = _filter?.Copy();
        copy._showsOnlyDifferences = !showsAll;
        copy.Rows = copy.CreateRows(null);
        return copy;
    }

    /// <summary>The state of a step, compared with the options that are in effect now.</summary>
    private Task<Compared> LoadAsync(Step step, CancellationToken cancellationToken) =>
        CompareAsync(step.HasDiff ? step.State : null, _filter, step.State.Left, step.State.Right, Options, _languages, null, cancellationToken);

    /// <param name="known">An earlier result for the same documents, perhaps with other options.</param>
    /// <param name="filter">The last one, perhaps for other versions of the documents.</param>
    private static Task<Compared> CompareAsync(
        State? known, ImportanceFilter? filter, TextDocument left, TextDocument right, CompareOptions options, (Language? Left, Language? Right) languages,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        // Often only what counts has changed, and that is found out much faster.
        bool isKnown = known is not null && known.Options with { Unimportant = null } == options with { Unimportant = null };
        if (isKnown && known!.Options == options && options.Unimportant is null) return Task.FromResult(new Compared(known, null));
        return Task.Run(() =>
        {
            bool filters = options.Unimportant is not null;
            var diff = isKnown ? known!.Diff : TextComparer.Compare(left, right, options, filters ? progress.Part(0, 0.8) : progress, cancellationToken);
            var next = filters ? ImportanceFilter.Create(left, right, options, languages, filter, cancellationToken) : null;
            if (!isKnown || known!.Options != options) diff = next?.Classify(diff, cancellationToken) ?? diff.WithImportance(null);
            return new Compared(new State(left, right, diff, options, IsApproximate: isKnown && known!.IsApproximate), next);
        }, cancellationToken);
    }
}
