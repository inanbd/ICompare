using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.App.Reports;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Reports;
using ICompare.Core.Settings;
using ICompare.Core.Text;
using ICompare.Core.Tidying;

namespace ICompare.App.ViewModels;

/// <summary>One tab that compares two text files.</summary>
public partial class TextCompareViewModel(IDialogs dialogs, ITabs tabs, SettingsFile settings) : TextTabViewModel(dialogs, tabs, settings)
{
    private static readonly TimeSpan RefineDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>Breaking lines takes too long if there are more.</summary>
    private const int MaxRowsToBreak = 300_000;

    /// <summary>The files as they are. Something else is shown while they are tidied up, but only these can be changed and saved.</summary>
    private TextEditor? _files;

    /// <summary>How the files on screen were tidied up. Null if they are shown as they are.</summary>
    private TidyOptions? _shownTidy;

    private CancellationTokenSource? _refining;
    private bool _applyingOptions;
    private UnimportantText _unimportant = settings.Read().Unimportant;

    /// <summary>What is on screen.</summary>
    public TextCompareSession? Session => (TextCompareSession?)Editor?.Session;

    private TextCompareSession? Files => (TextCompareSession?)_files?.Session;

    [ObservableProperty]
    public partial bool IgnoreCase { get; set; }

    [ObservableProperty]
    public partial bool IgnoreLineEndings { get; set; } = true;

    [ObservableProperty]
    public partial WhitespaceMode Whitespace { get; set; }

    /// <summary>True to show differences in comments and the like in a pale colour, and to skip them.</summary>
    [ObservableProperty]
    public partial bool IgnoreUnimportant { get; set; } = settings.Read().IgnoresUnimportant;

    /// <summary>True to compare what is in the files, whatever their layout is.</summary>
    [ObservableProperty]
    public partial bool TidiesUp { get; set; }

    /// <summary>True if names and the like may be in another order. Only when tidying up.</summary>
    [ObservableProperty]
    public partial bool IgnoresOrder { get; set; }

    /// <summary>True if there are rules for tidying up these files.</summary>
    public bool CanTidy => Files?.CanTidy == true;

    public bool CanIgnoreOrder => CanTidy && TidiesUp;

    /// <summary>True to break lines at the edge of the window. Texts that were tidied up can have whole paragraphs in one line.</summary>
    public bool BreaksLines => _shownTidy is not null && Session?.Rows.RowCount <= MaxRowsToBreak;

    public static IReadOnlyList<KeyValuePair<WhitespaceMode, string>> WhitespaceModes { get; } =
    [
        new(WhitespaceMode.Exact, "Compare whitespace"),
        new(WhitespaceMode.IgnoreTrailing, "Ignore trailing whitespace"),
        new(WhitespaceMode.IgnoreAmount, "Ignore amount of whitespace"),
        new(WhitespaceMode.IgnoreAll, "Ignore all whitespace"),
    ];

    public override TabKind Kind => TabKind.Text;

    public override bool HasUnsavedChanges => IsLeftModified || IsRightModified;

    public bool IsLeftModified => Files?.IsModified(CompareSide.Left) == true;

    public bool IsRightModified => Files?.IsModified(CompareSide.Right) == true;

    public string LeftFormat => DescribeFormat(CompareSide.Left);

    public string RightFormat => DescribeFormat(CompareSide.Right);

    public override string SummaryText
    {
        get
        {
            if (Session is null) return "";
            if (!Session.HasFile(CompareSide.Left)) return "The file exists only on the right";
            if (!Session.HasFile(CompareSide.Right)) return "The file exists only on the left";
            int count = Session.Diff.ImportantCount, unimportant = Session.Diff.UnimportantCount;
            string text = count == 1 ? "1 difference" : $"{count:N0} differences";
            return (count, unimportant) switch
            {
                (0, 0) => DescribeEqual(Session),
                (0, 1) => "Only 1 unimportant difference",
                (0, _) => $"Only {unimportant:N0} unimportant differences",
                (_, 0) => text,
                (_, 1) => $"{text} and 1 unimportant one",
                _ => $"{text} and {unimportant:N0} unimportant ones",
            };
        }
    }

    /// <summary>What to say about files that have no differences.</summary>
    protected virtual string DescribeEqual(TextCompareSession session) =>
        Files!.Diff.IsIdentical ? "The files are identical"
        : _shownTidy is not null && session.Diff.IsIdentical ? $"The content is the same, only the layout{(_shownTidy.SortsNames ? " or the order" : "")} is different"
        : HasUnsavedChanges || session.CanUndo ? "No differences left"
        : "Only ignored differences (whitespace, case, line endings or encoding)";

    public override string PositionText
    {
        get
        {
            if (Session is null || CurrentRow is not { } row) return "";
            string left = row.LeftLine < 0 ? "–" : $"{row.LeftLine + 1:N0}";
            string right = row.RightLine < 0 ? "–" : $"{row.RightLine + 1:N0}";
            string lines = $"Line {left} | {right}   Column {Editor!.Selection.Caret.Column + 1:N0}{DescribePlaceInFile()}";
            if (row.Hunk < 0) return lines;
            var diff = Session.Diff;
            string hunk = diff.Hunks[row.Hunk].IsUnimportant ? "Unimportant difference" : $"Difference {diff.CountImportantBefore(row.Hunk) + 1:N0} of {diff.ImportantCount:N0}";
            return $"{hunk}   {lines}";
        }
    }

    /// <summary>The numbers of the lines on screen say nothing about the file while it is tidied up.</summary>
    private string DescribePlaceInFile()
    {
        if (_shownTidy is null) return "";
        var place = GetPlaceInFile()!.Value.Place;
        return $"   In the file: line {place.Line + 1:N0}, column {place.Column + 1:N0}";
    }

    /// <summary>Where the cursor is in the files as they are. Null if there are none.</summary>
    private (CompareSide Side, TextPosition Place)? GetPlaceInFile()
    {
        if (Session is not { } session) return null;
        var (side, caret) = (session.Selection.Side, session.Selection.Caret);
        return (side, _shownTidy is null ? caret : session.GetPlaceInFile(side, caret.Line));
    }

    public override void Dispose()
    {
        base.Dispose();
        _refining?.Cancel();
        Session?.Dispose();
        Files?.Dispose();
    }

    /// <summary>Where to put the cursor after opening the files, if not at the first difference.</summary>
    internal (CompareSide Side, TextPosition Place)? Start { get; set; }

    protected override async Task OpenAsync(string left, string right)
    {
        await RunAsync(async (progress, cancellationToken) =>
        {
            var session = await OpenSessionAsync(left, right, GetOptions(), progress, cancellationToken);
            if (session is null) return;
            var options = GetTidyOptions(session);
            TextCompareSession? tidied;
            try
            {
                tidied = await TidyAsync(session, options, progress, cancellationToken);
                if (cancellationToken.IsCancellationRequested) tidied?.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                session.Dispose();
                throw;
            }

            bool areSameFiles = Files is not null
                && Files.GetPath(CompareSide.Left) == session.GetPath(CompareSide.Left)
                && Files.GetPath(CompareSide.Right) == session.GetPath(CompareSide.Right);
            var place = Start ?? (areSameFiles ? GetPlaceInFile() : null);
            Start = null;

            _refining?.Cancel();
            LeftPath = session.GetPath(CompareSide.Left);
            RightPath = session.GetPath(CompareSide.Right);
            var (oldFiles, old) = (Files, Session);
            _files = new TextEditor(session);
            Show(_files, tidied, options, place, isNew: true);
            old?.Dispose();
            oldFiles?.Dispose();
            OnOpened();
        });
    }

    /// <summary>Returns null if the files should not or cannot be tidied up.</summary>
    private async Task<TextCompareSession?> TidyAsync(TextCompareSession files, TidyOptions? options, OperationProgress progress, CancellationToken cancellationToken)
    {
        if (options is null) return null;
        try
        {
            return await files.TidyAsync(options, GetOptions(), progress, cancellationToken);
        }
        catch (NotSupportedException e)
        {
            // Not worth a message box, because the files can still be compared as they are.
            TidiesUp = false;
            ShowNotice(e.Message);
            return null;
        }
    }

    /// <summary>Shows the files, or a tidied up version of them.</summary>
    /// <param name="options">How they were tidied up.</param>
    /// <param name="place">Where to put the cursor, as a place in the files. Null for the first difference.</param>
    /// <param name="isNew">True if the files were not shown before.</param>
    private void Show(TextEditor files, TextCompareSession? tidied, TidyOptions? options, (CompareSide Side, TextPosition Place)? place, bool isNew)
    {
        // An editor has to hear about changes first, because the handlers of this tab use its current row.
        var editor = tidied is null ? files : new TextEditor(tidied);
        var session = tidied ?? (TextCompareSession)files.Session;
        if (place is var (side, position)) editor.GoTo(side, tidied is null ? position : new TextPosition(tidied.FindTidiedLine(side, position), 0));
        else if (session.Diff.FindImportant(0, 1) is >= 0 and int first) editor.GoToRow(session.Rows.GetHunkRow(first));

        session.ShowsOnlyDifferences = ShowOnlyDifferences;
        if (isNew) Follow(files);
        if (tidied is not null) Follow(editor);
        _shownTidy = tidied is null ? null : options;
        Switch(editor);
    }

    /// <summary>Opens the files. Returns null if this kind of tab cannot show them.</summary>
    protected virtual async Task<TextCompareSession?> OpenSessionAsync(
        string left, string right, CompareOptions options, OperationProgress progress, CancellationToken cancellationToken) =>
        await TextCompareSession.OpenAsync(left, right, options, progress, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next() => SelectedRow = Session!.Rows.GetHunkRow(FindNext(Session));

    private bool CanGoNext() => !IsBusy && Session is not null && FindNext(Session) >= 0;

    /// <summary>The next difference that counts, or -1.</summary>
    private int FindNext(TextCompareSession session) => session.Diff.FindImportant(session.Rows.FindHunkAfter(SelectedRow), 1);

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private void Previous() => SelectedRow = Session!.Rows.GetHunkRow(FindPrevious(Session));

    private bool CanGoPrevious() => !IsBusy && Session is not null && FindPrevious(Session) >= 0;

    private int FindPrevious(TextCompareSession session) => session.Diff.FindImportant(session.Rows.FindHunkBefore(SelectedRow), -1);

    /// <param name="hunk">The difference to copy, or null for the one with the cursor.</param>
    [RelayCommand(CanExecute = nameof(CanCopyToLeft))]
    private void CopyToLeft(int? hunk) => CopyHunk(hunk ?? CurrentHunk, CompareSide.Left);

    [RelayCommand(CanExecute = nameof(CanCopyToRight))]
    private void CopyToRight(int? hunk) => CopyHunk(hunk ?? CurrentHunk, CompareSide.Right);

    private bool CanCopyToLeft(int? hunk) => CanChange(CompareSide.Left) && (hunk ?? CurrentHunk) >= 0;

    private bool CanCopyToRight(int? hunk) => CanChange(CompareSide.Right) && (hunk ?? CurrentHunk) >= 0;

    private bool CanChange(CompareSide side) => !IsBusy && Session is not null && Session.GetObstacle(side) is null;

    private void CopyHunk(int hunk, CompareSide target)
    {
        long row = Session!.Rows.GetHunkRow(hunk);
        Session.CopyHunk(hunk, target);

        // Move on to the next difference, so that repeating the command works through the file.
        int next = Session.Diff.FindImportant(hunk, 1);
        SelectedRow = next >= 0 ? Session.Rows.GetHunkRow(next) : Math.Min(row, Session.Rows.RowCount - 1);
    }

    [RelayCommand(CanExecute = nameof(CanCopyAllToLeft))]
    private void CopyAllToLeft() => Session!.CopyAllHunks(CompareSide.Left);

    [RelayCommand(CanExecute = nameof(CanCopyAllToRight))]
    private void CopyAllToRight() => Session!.CopyAllHunks(CompareSide.Right);

    private bool CanCopyAllToLeft() => CanChange(CompareSide.Left) && Session?.Diff.ImportantCount > 0;

    private bool CanCopyAllToRight() => CanChange(CompareSide.Right) && Session?.Diff.ImportantCount > 0;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private Task UndoAsync() => RunAsync((_, cancellationToken) => Session!.UndoAsync(cancellationToken));

    private bool CanUndo() => !IsBusy && Session?.CanUndo == true;

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private Task RedoAsync() => RunAsync((_, cancellationToken) => Session!.RedoAsync(cancellationToken));

    private bool CanRedo() => !IsBusy && Session?.CanRedo == true;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task<bool> SaveAsync() =>
        (!IsLeftModified || await SaveSideAsync(CompareSide.Left)) && (!IsRightModified || await SaveSideAsync(CompareSide.Right));

    private bool CanSave() => !IsBusy && HasUnsavedChanges;

    [RelayCommand(CanExecute = nameof(CanSaveLeft))]
    private Task SaveLeftAsync() => SaveSideAsync(CompareSide.Left);

    private bool CanSaveLeft() => !IsBusy && IsLeftModified;

    [RelayCommand(CanExecute = nameof(CanSaveRight))]
    private Task SaveRightAsync() => SaveSideAsync(CompareSide.Right);

    private bool CanSaveRight() => !IsBusy && IsRightModified;

    private Task<bool> SaveSideAsync(CompareSide side) => SaveAsync(
        (format, overwrite, cancellationToken) => Files!.SaveAsync(side, format, overwrite, cancellationToken));

    /// <summary>Offers to save changes. Returns false if the tab must stay open.</summary>
    public override async Task<bool> ConfirmCloseAsync()
    {
        if (!HasUnsavedChanges) return true;
        var names = new List<string>();
        if (IsLeftModified) names.Add(GetFileName(Files!.GetPath(CompareSide.Left)));
        if (IsRightModified) names.Add(GetFileName(Files!.GetPath(CompareSide.Right)));
        return Dialogs.AskToSave($"Save changes to {string.Join(" and ", names)}?") switch
        {
            SaveChoice.Save => await SaveAsync(),
            SaveChoice.Discard => true,
            _ => false,
        };
    }

    protected override bool IsChangedOnDisk() => Files!.IsChangedOnDisk(CompareSide.Left) || Files.IsChangedOnDisk(CompareSide.Right);

    protected override void OnShowOnlyDifferencesChanged()
    {
        if (Session is not null) Session.ShowsOnlyDifferences = ShowOnlyDifferences;
    }

    partial void OnIgnoreCaseChanged(bool value) => ApplyOptions();

    partial void OnIgnoreLineEndingsChanged(bool value) => ApplyOptions();

    partial void OnWhitespaceChanged(WhitespaceMode value) => ApplyOptions();

    partial void OnIgnoreUnimportantChanged(bool value)
    {
        Remember(settings => settings with { IgnoresUnimportant = value });
        ApplyOptions();
    }

    partial void OnTidiesUpChanged(bool value)
    {
        OnPropertyChanged(nameof(CanIgnoreOrder));
        ApplyOptions();
    }

    partial void OnIgnoresOrderChanged(bool value) => ApplyOptions();

    /// <summary>Asks what does not count.</summary>
    [RelayCommand]
    private void DefineUnimportant()
    {
        var question = new UnimportantViewModel(_unimportant);
        if (!Dialogs.Ask(question)) return;
        _unimportant = question.GetChoice();
        Remember(settings => settings with { Unimportant = _unimportant });
        IgnoreUnimportant = true;
        ApplyOptions();
    }

    /// <summary>Uses a choice in new comparisons too, but not one that belongs to a saved comparison.</summary>
    private void Remember(Func<UserSettings, UserSettings> change)
    {
        if (Saved is not null) return;
        try
        {
            Settings.Change(change);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowNotice($"This will not be remembered. {e.Message}");
        }
    }

    protected override void OnSettingsChanged(UserSettings settings)
    {
        base.OnSettingsChanged(settings);
        if (Saved is null) _unimportant = settings.Unimportant;
        ApplyOptions();
    }

    protected override void UseOptions(SavedComparison saved)
    {
        base.UseOptions(saved);
        (TidiesUp, IgnoresOrder) = (saved.Tidy is not null, saved.Tidy?.SortsNames == true);
        if (saved.Text is not { } options) return;
        (IgnoreCase, Whitespace, IgnoreLineEndings) = (options.IgnoreCase, options.Whitespace, options.IgnoreLineEndings);
        _unimportant = options.Unimportant ?? _unimportant;
        if (HasCode) IgnoreUnimportant = options.Unimportant is not null;
    }

    protected override SavedComparison AddOptions(SavedComparison comparison) => base.AddOptions(comparison) with
    {
        Text = GetOptions(), Tidy = TidiesUp ? new TidyOptions(IgnoresOrder) : null,
    };

    protected override ReportDraft CreateReport(bool showsAll)
    {
        var (session, files) = (Session!, Files!);
        var options = session.Options;
        var ignored = new List<string>();
        if (options.Whitespace != WhitespaceMode.Exact) ignored.Add(WhitespaceModes.First(mode => mode.Key == options.Whitespace).Value["Ignore ".Length..]);
        if (options.IgnoreCase) ignored.Add("upper and lower case");
        if (options.IgnoreLineEndings && HasCode) ignored.Add("line endings");
        if (options.Unimportant is { } unimportant) ignored.Add(Describe(unimportant));

        var notes = new List<string>();
        if (ignored.Count > 0) notes.Add($"Not counted as differences: {string.Join(", ", ignored)}.");
        if (_shownTidy is not null) notes.Add($"The files were tidied up first, so the numbers of the lines are not the ones in the files.{(_shownTidy.SortsNames ? " The order of names does not count." : "")}");
        if (!showsAll) notes.Add("Equal lines are left out, except for a few around each difference.");
        return CreateDraft(
            HasCode ? "Comparison of two text files" : "Comparison of the text of two documents", notes,
            side => new FileFacts(files.GetPath(side), files.GetStamp(side), DescribeFormat(side), files.IsModified(side) ? ["With changes that are not in the file yet"] : [], files.IsModified(side)),
            _ => [ReportTables.Create(session, showsAll)]);

        static string Describe(UnimportantText unimportant)
        {
            string[] parts = [.. new[] { unimportant.Comments ? "comments" : "", unimportant.BlankLines ? "blank lines" : "", unimportant.Patterns.Length > 0 ? "some patterns" : "" }.Where(part => part.Length > 0)];
            return parts.Length == 0 ? "nothing else" : string.Join(", ", parts);
        }
    }

    private CompareOptions GetOptions() => new()
    {
        IgnoreCase = IgnoreCase, Whitespace = Whitespace, IgnoreLineEndings = IgnoreLineEndings,
        Unimportant = HasCode && IgnoreUnimportant ? _unimportant : null,
    };

    /// <summary>How to tidy up some files, or null if they should be shown as they are.</summary>
    private TidyOptions? GetTidyOptions(TextCompareSession files) => TidiesUp && files.CanTidy ? new TidyOptions(IgnoresOrder) : null;

    /// <summary>True if something else is on screen than what the user chose.</summary>
    private bool IsOutOfDate => Files is { } files && (Session!.Options != GetOptions() || _shownTidy != GetTidyOptions(files));

    private async void ApplyOptions()
    {
        // While a comparison runs, its loop below or the check at its end picks up the latest options.
        if (_applyingOptions || IsBusy) return;
        _applyingOptions = true;
        try
        {
            while (IsOutOfDate)
            {
                var session = Session!;
                if (!await RunAsync((progress, cancellationToken) => ApplyOptionsAsync(session, progress, cancellationToken)))
                {
                    // Cancelled or failed: show the options that are really in effect.
                    IgnoreCase = session.Options.IgnoreCase;
                    Whitespace = session.Options.Whitespace;
                    IgnoreLineEndings = session.Options.IgnoreLineEndings;
                    IgnoreUnimportant = session.Options.Unimportant is not null;
                    TidiesUp = _shownTidy is not null;
                    if (_shownTidy is not null) IgnoresOrder = _shownTidy.SortsNames;
                    return;
                }
            }
        }
        finally
        {
            _applyingOptions = false;
        }
    }

    private async Task ApplyOptionsAsync(TextCompareSession session, OperationProgress progress, CancellationToken cancellationToken)
    {
        var options = GetTidyOptions(Files!);
        if (_shownTidy == options)
        {
            await session.SetOptionsAsync(GetOptions(), progress, cancellationToken);
            return;
        }

        // The files stay open, with all changes that are not saved yet, for the way back.
        var tidied = await TidyAsync(Files!, options, progress, cancellationToken);
        if (cancellationToken.IsCancellationRequested) tidied?.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        Show(_files!, tidied, options, GetPlaceInFile(), isNew: false);
        if (session != Files) session.Dispose();
    }

    protected override void OnBusyChanged(bool locksEditor)
    {
        base.OnBusyChanged(locksEditor);
        if (!IsBusy && IsOutOfDate) ApplyOptions();
    }

    protected override void UpdateCommands()
    {
        base.UpdateCommands();
        foreach (var command in new IRelayCommand[]
        {
            NextCommand, PreviousCommand, CopyToLeftCommand, CopyToRightCommand, CopyAllToLeftCommand, CopyAllToRightCommand,
            UndoCommand, RedoCommand, SaveCommand, SaveLeftCommand, SaveRightCommand,
        })
        {
            command.NotifyCanExecuteChanged();
        }
    }

    /// <summary>Compares the whole files again once the user stops typing.</summary>
    private async void RefineAfterPause(TextCompareSession session)
    {
        _refining?.Cancel();
        var refining = _refining = new CancellationTokenSource();
        try
        {
            await Task.Delay(RefineDelay, refining.Token);
            await session.RefineAsync(refining.Token);
        }
        catch (Exception) when (refining.IsCancellationRequested)
        {
            // Superseded by a newer edit, or the tab was closed.
        }
        catch (IOException e)
        {
            // The differences on screen are still correct, so this is not worth interrupting the user.
            ShowNotice(e.Message);
        }
    }

    protected override void OnCursorMoved()
    {
        base.OnCursorMoved();
        foreach (var command in new IRelayCommand[] { NextCommand, PreviousCommand, CopyToLeftCommand, CopyToRightCommand })
        {
            command.NotifyCanExecuteChanged();
        }
    }

    protected override void OnSessionChanged()
    {
        if (Session is { IsApproximate: true }) RefineAfterPause(Session);
        foreach (string property in new[] { nameof(IsLeftModified), nameof(IsRightModified), nameof(LeftFormat), nameof(RightFormat), nameof(CanTidy), nameof(CanIgnoreOrder), nameof(BreaksLines) })
        {
            OnPropertyChanged(property);
        }

        base.OnSessionChanged();
    }

    private string DescribeFormat(CompareSide side)
    {
        if (Files?.HasFile(side) != true) return "";
        string format = DescribeFormat(Files, side);
        return _shownTidy is not null ? $"{format}  tidied up" : Files.GetObstacle(side) is null ? format : $"{format}  read-only";
    }

    protected virtual string DescribeFormat(TextCompareSession session, CompareSide side) =>
        DescribeFormat(session.GetFormat(side), session.GetDocument(side));
}
