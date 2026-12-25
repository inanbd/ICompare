using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Settings;
using ICompare.Core.Text;

namespace ICompare.App.ViewModels;

/// <summary>One tab that compares two text files.</summary>
public partial class TextCompareViewModel(IDialogs dialogs, ITabs tabs, SettingsFile settings) : TextTabViewModel(dialogs, tabs, settings)
{
    private static readonly TimeSpan RefineDelay = TimeSpan.FromMilliseconds(500);

    private CancellationTokenSource? _refining;
    private bool _applyingOptions;
    private UnimportantText _unimportant = settings.Read().Unimportant;

    public TextCompareSession? Session => (TextCompareSession?)Editor?.Session;

    [ObservableProperty]
    public partial bool IgnoreCase { get; set; }

    [ObservableProperty]
    public partial bool IgnoreLineEndings { get; set; } = true;

    [ObservableProperty]
    public partial WhitespaceMode Whitespace { get; set; }

    /// <summary>True to show differences in comments and the like in a pale colour, and to skip them.</summary>
    [ObservableProperty]
    public partial bool IgnoreUnimportant { get; set; } = settings.Read().IgnoresUnimportant;

    public static IReadOnlyList<KeyValuePair<WhitespaceMode, string>> WhitespaceModes { get; } =
    [
        new(WhitespaceMode.Exact, "Compare whitespace"),
        new(WhitespaceMode.IgnoreTrailing, "Ignore trailing whitespace"),
        new(WhitespaceMode.IgnoreAmount, "Ignore amount of whitespace"),
        new(WhitespaceMode.IgnoreAll, "Ignore all whitespace"),
    ];

    public override TabKind Kind => TabKind.Text;

    public override bool HasUnsavedChanges => IsLeftModified || IsRightModified;

    public bool IsLeftModified => Session?.IsModified(CompareSide.Left) == true;

    public bool IsRightModified => Session?.IsModified(CompareSide.Right) == true;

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
        session.Diff.IsIdentical ? "The files are identical"
        : HasUnsavedChanges || session.CanUndo ? "No differences left"
        : "Only ignored differences (whitespace, case, line endings or encoding)";

    public override string PositionText
    {
        get
        {
            if (Session is null || CurrentRow is not { } row) return "";
            string left = row.LeftLine < 0 ? "–" : $"{row.LeftLine + 1:N0}";
            string right = row.RightLine < 0 ? "–" : $"{row.RightLine + 1:N0}";
            string lines = $"Line {left} | {right}   Column {Editor!.Selection.Caret.Column + 1:N0}";
            if (row.Hunk < 0) return lines;
            var diff = Session.Diff;
            string hunk = diff.Hunks[row.Hunk].IsUnimportant ? "Unimportant difference" : $"Difference {diff.CountImportantBefore(row.Hunk) + 1:N0} of {diff.ImportantCount:N0}";
            return $"{hunk}   {lines}";
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        _refining?.Cancel();
        Session?.Dispose();
    }

    /// <summary>Where to put the cursor after opening the files, if not at the first difference.</summary>
    internal (CompareSide Side, TextPosition Place)? Start { get; set; }

    protected override async Task OpenAsync(string left, string right)
    {
        await RunAsync(async (progress, cancellationToken) =>
        {
            var session = await OpenSessionAsync(left, right, GetOptions(), progress, cancellationToken);
            if (session is null) return;
            if (cancellationToken.IsCancellationRequested)
            {
                session.Dispose();
                return;
            }

            bool sameFiles = Session is not null
                && Session.GetPath(CompareSide.Left) == session.GetPath(CompareSide.Left)
                && Session.GetPath(CompareSide.Right) == session.GetPath(CompareSide.Right);
            // The editor has to hear about changes first, because the handlers below use its current row.
            var editor = new TextEditor(session);
            if (Start is { } start)
            {
                editor.GoTo(start.Side, start.Place);
                Start = null;
            }
            else if (sameFiles)
            {
                var (side, caret) = (Session!.Selection.Side, Session.Selection.Caret);
                editor.Select(side, Math.Min(caret.Line, session.GetDocument(side).LineCount - 1), 0, 0);
            }
            else if (session.Diff.FindImportant(0, 1) is >= 0 and int first)
            {
                editor.GoToRow(session.Rows.GetHunkRow(first));
            }

            session.ShowsOnlyDifferences = ShowOnlyDifferences;
            _refining?.Cancel();
            LeftPath = session.GetPath(CompareSide.Left);
            RightPath = session.GetPath(CompareSide.Right);
            Show(editor);
        });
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
        (format, overwrite, cancellationToken) => Session!.SaveAsync(side, format, overwrite, cancellationToken));

    /// <summary>Offers to save changes. Returns false if the tab must stay open.</summary>
    public override async Task<bool> ConfirmCloseAsync()
    {
        if (!HasUnsavedChanges) return true;
        var names = new List<string>();
        if (IsLeftModified) names.Add(GetFileName(Session!.GetPath(CompareSide.Left)));
        if (IsRightModified) names.Add(GetFileName(Session!.GetPath(CompareSide.Right)));
        return Dialogs.AskToSave($"Save changes to {string.Join(" and ", names)}?") switch
        {
            SaveChoice.Save => await SaveAsync(),
            SaveChoice.Discard => true,
            _ => false,
        };
    }

    protected override bool IsChangedOnDisk() => Session!.IsChangedOnDisk(CompareSide.Left) || Session.IsChangedOnDisk(CompareSide.Right);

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
        if (saved.Text is not { } options) return;
        (IgnoreCase, Whitespace, IgnoreLineEndings) = (options.IgnoreCase, options.Whitespace, options.IgnoreLineEndings);
        _unimportant = options.Unimportant ?? _unimportant;
        if (HasCode) IgnoreUnimportant = options.Unimportant is not null;
    }

    protected override SavedComparison AddOptions(SavedComparison comparison) => base.AddOptions(comparison) with { Text = GetOptions() };

    private CompareOptions GetOptions() => new()
    {
        IgnoreCase = IgnoreCase, Whitespace = Whitespace, IgnoreLineEndings = IgnoreLineEndings,
        Unimportant = HasCode && IgnoreUnimportant ? _unimportant : null,
    };

    private async void ApplyOptions()
    {
        // While a comparison runs, its loop below or the check at its end picks up the latest options.
        if (_applyingOptions || IsBusy) return;
        _applyingOptions = true;
        try
        {
            while (Session is { } session && session.Options != GetOptions())
            {
                if (!await RunAsync((progress, cancellationToken) => session.SetOptionsAsync(GetOptions(), progress, cancellationToken)))
                {
                    // Cancelled or failed: show the options that are really in effect.
                    IgnoreCase = session.Options.IgnoreCase;
                    Whitespace = session.Options.Whitespace;
                    IgnoreLineEndings = session.Options.IgnoreLineEndings;
                    IgnoreUnimportant = session.Options.Unimportant is not null;
                    return;
                }
            }
        }
        finally
        {
            _applyingOptions = false;
        }
    }

    protected override void OnBusyChanged(bool locksEditor)
    {
        base.OnBusyChanged(locksEditor);
        if (!IsBusy && Session is not null && Session.Options != GetOptions()) ApplyOptions();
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
        foreach (string property in new[] { nameof(IsLeftModified), nameof(IsRightModified), nameof(LeftFormat), nameof(RightFormat) })
        {
            OnPropertyChanged(property);
        }

        base.OnSessionChanged();
    }

    private string DescribeFormat(CompareSide side)
    {
        if (Session?.HasFile(side) != true) return "";
        string format = DescribeFormat(Session, side);
        return Session.GetObstacle(side) is null ? format : $"{format}  read-only";
    }

    protected virtual string DescribeFormat(TextCompareSession session, CompareSide side) =>
        DescribeFormat(session.GetFormat(side), session.GetDocument(side));
}
