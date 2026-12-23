using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Text;

namespace ICompare.App.ViewModels;

/// <summary>One tab that compares two text files.</summary>
public sealed partial class TextCompareViewModel(IDialogs dialogs, ITabs tabs) : ComparisonViewModel(dialogs, tabs)
{
    private static readonly TimeSpan RefineDelay = TimeSpan.FromMilliseconds(500);

    private CancellationTokenSource? _refining;
    private bool _applyingOptions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSession))]
    public partial TextCompareSession? Session { get; private set; }

    /// <summary>The cursor and everything that edits text. Null without a session.</summary>
    [ObservableProperty]
    public partial TextEditor? Editor { get; private set; }

    /// <summary>The current row. Setting it scrolls the row into view.</summary>
    public long SelectedRow
    {
        get => Editor?.Row ?? 0;
        set => Editor?.GoToRow(value);
    }

    [ObservableProperty]
    public partial bool IgnoreCase { get; set; }

    [ObservableProperty]
    public partial bool IgnoreLineEndings { get; set; } = true;

    [ObservableProperty]
    public partial WhitespaceMode Whitespace { get; set; }

    /// <summary>Hides equal lines, except for a few around each difference.</summary>
    [ObservableProperty]
    public partial bool ShowOnlyDifferences { get; set; }

    /// <summary>True if a file changed on disk since it was opened.</summary>
    [ObservableProperty]
    public partial bool IsOutdated { get; private set; }

    public static IReadOnlyList<KeyValuePair<WhitespaceMode, string>> WhitespaceModes { get; } =
    [
        new(WhitespaceMode.Exact, "Compare whitespace"),
        new(WhitespaceMode.IgnoreTrailing, "Ignore trailing whitespace"),
        new(WhitespaceMode.IgnoreAmount, "Ignore amount of whitespace"),
        new(WhitespaceMode.IgnoreAll, "Ignore all whitespace"),
    ];

    public override bool ComparesFolders => false;

    public override bool HasSession => Session is not null;

    public override bool HasUnsavedChanges => IsLeftModified || IsRightModified;

    public bool IsLeftModified => Session?.IsModified(CompareSide.Left) == true;

    public bool IsRightModified => Session?.IsModified(CompareSide.Right) == true;

    public string LeftFormat => DescribeFormat(CompareSide.Left);

    public string RightFormat => DescribeFormat(CompareSide.Right);

    public string SummaryText
    {
        get
        {
            if (Session is null) return "";
            if (!Session.HasFile(CompareSide.Left)) return "The file exists only on the right";
            if (!Session.HasFile(CompareSide.Right)) return "The file exists only on the left";
            int count = Session.Diff.Hunks.Length;
            if (count > 0) return count == 1 ? "1 difference" : $"{count:N0} differences";
            if (Session.Diff.IsIdentical) return "The files are identical";
            return HasUnsavedChanges || Session.CanUndo ? "No differences left" : "Only ignored differences (whitespace, case, line endings or encoding)";
        }
    }

    public string PositionText
    {
        get
        {
            if (Session is null || CurrentRow is not { } row) return "";
            string left = row.LeftLine < 0 ? "–" : $"{row.LeftLine + 1:N0}";
            string right = row.RightLine < 0 ? "–" : $"{row.RightLine + 1:N0}";
            string lines = $"Line {left} | {right}   Column {Editor!.Selection.Caret.Column + 1:N0}";
            return row.Hunk < 0 ? lines : $"Difference {row.Hunk + 1:N0} of {Session.Diff.Hunks.Length:N0}   {lines}";
        }
    }

    private DiffRow? CurrentRow => Session is not null && SelectedRow < Session.Rows.RowCount ? Session.Rows[SelectedRow] : null;

    private int CurrentHunk => CurrentRow?.Hunk ?? -1;

    public override void Dispose()
    {
        base.Dispose();
        _refining?.Cancel();
        _searching?.Cancel();
        Session?.Dispose();
    }

    protected override async Task OpenAsync(string left, string right)
    {
        await RunAsync(async (progress, cancellationToken) =>
        {
            var session = await TextCompareSession.OpenAsync(left, right, GetOptions(), progress, cancellationToken);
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
            if (sameFiles)
            {
                var (side, caret) = (Session!.Selection.Side, Session.Selection.Caret);
                editor.Select(side, Math.Min(caret.Line, session.GetDocument(side).LineCount - 1), 0, 0);
            }
            else if (session.Diff.Hunks.Length > 0)
            {
                editor.GoToRow(session.Rows.GetHunkRow(0));
            }

            session.ShowsOnlyDifferences = ShowOnlyDifferences;
            _refining?.Cancel();
            _searching?.Cancel();
            Session?.Dispose();
            editor.Moved += (_, _) => OnCursorMoved();
            editor.Refused += (_, reason) => ShowNotice(reason);
            session.Changed += (_, _) => OnSessionChanged();
            LeftPath = session.GetPath(CompareSide.Left);
            RightPath = session.GetPath(CompareSide.Right);
            Session = session;
            Editor = editor;
            IsOutdated = false;
            OnCursorMoved();
            OnSessionChanged();
        });
    }

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next() => SelectedRow = Session!.Rows.GetHunkRow(Session.Rows.FindHunkAfter(SelectedRow));

    private bool CanGoNext() => !IsBusy && Session is not null && Session.Rows.FindHunkAfter(SelectedRow) >= 0;

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private void Previous() => SelectedRow = Session!.Rows.GetHunkRow(Session.Rows.FindHunkBefore(SelectedRow));

    private bool CanGoPrevious() => !IsBusy && Session is not null && Session.Rows.FindHunkBefore(SelectedRow) >= 0;

    /// <param name="hunk">The difference to copy, or null for the one with the cursor.</param>
    [RelayCommand(CanExecute = nameof(CanCopyToLeft))]
    private void CopyToLeft(int? hunk) => CopyHunk(hunk ?? CurrentHunk, CompareSide.Left);

    [RelayCommand(CanExecute = nameof(CanCopyToRight))]
    private void CopyToRight(int? hunk) => CopyHunk(hunk ?? CurrentHunk, CompareSide.Right);

    private bool CanCopyToLeft(int? hunk) => CanChange(CompareSide.Left) && (hunk ?? CurrentHunk) >= 0;

    private bool CanCopyToRight(int? hunk) => CanChange(CompareSide.Right) && (hunk ?? CurrentHunk) >= 0;

    private bool CanChange(CompareSide side) => !IsBusy && Session?.HasFile(side) == true;

    private void CopyHunk(int hunk, CompareSide target)
    {
        long row = Session!.Rows.GetHunkRow(hunk);
        Session.CopyHunk(hunk, target);

        // Move on to the next difference, so that repeating the command works through the file.
        SelectedRow = hunk < Session.Diff.Hunks.Length ? Session.Rows.GetHunkRow(hunk) : Math.Min(row, Session.Rows.RowCount - 1);
    }

    [RelayCommand(CanExecute = nameof(CanCopyAllToLeft))]
    private void CopyAllToLeft() => Session!.CopyAllHunks(CompareSide.Left);

    [RelayCommand(CanExecute = nameof(CanCopyAllToRight))]
    private void CopyAllToRight() => Session!.CopyAllHunks(CompareSide.Right);

    private bool CanCopyAllToLeft() => CanChange(CompareSide.Left) && Session?.Diff.Hunks.Length > 0;

    private bool CanCopyAllToRight() => CanChange(CompareSide.Right) && Session?.Diff.Hunks.Length > 0;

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

    private async Task<bool> SaveSideAsync(CompareSide side)
    {
        TextFormat? format = null;
        bool overwrite = false;
        while (true)
        {
            Exception? problem = null;
            bool finished = await RunAsync(locksEditor: false, operation: async (_, cancellationToken) =>
            {
                try
                {
                    await Session!.SaveAsync(side, format, overwrite, cancellationToken);
                }
                catch (Exception e) when (e is SourceChangedException { CanOverwrite: true } or UnrepresentableTextException)
                {
                    problem = e;
                }
            });

            if (problem is null) return finished;
            if (problem is UnrepresentableTextException)
            {
                if (!Dialogs.Confirm(problem.Message, "Save the file as UTF-8 instead?")) return false;
                format = TextFormat.Utf8;
            }
            else
            {
                if (!Dialogs.Confirm(problem.Message, "Overwrite the newer file?")) return false;
                overwrite = true;
            }
        }
    }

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

    /// <summary>Notices edits made by other programs. Called when the window becomes active.</summary>
    public override async Task CheckForExternalChangesAsync()
    {
        if (Session is not { } session || IsBusy) return;
        try
        {
            bool outdated = await Task.Run(() => session.IsChangedOnDisk(CompareSide.Left) || session.IsChangedOnDisk(CompareSide.Right));
            if (ReferenceEquals(session, Session) && !IsBusy) IsOutdated = outdated;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            IsOutdated = true;
        }
    }

    /// <summary>Copies the selection, or the current line if nothing is selected.</summary>
    public bool CopySelection()
    {
        if (Editor is null) return false;
        try
        {
            if (Editor.GetSelectedText() is { } text)
            {
                if (text.Length > 0) Dialogs.SetClipboardText(text);
                return true;
            }

            ShowNotice("The selection is too large to copy.");
        }
        catch (IOException e)
        {
            Dialogs.ShowError(e.Message);
        }

        return false;
    }

    public void CutSelection()
    {
        if (Editor is null || Editor.IsLocked || !CopySelection()) return;
        if (Editor.Selection.IsEmpty) Editor.SelectLine();
        Editor.Delete(1, byWord: false);
    }

    public void Paste()
    {
        if (Dialogs.GetClipboardText() is { Length: > 0 } text) Editor?.Paste(text);
    }

    /// <summary>Shows all lines again, starting from a row that stands for hidden ones.</summary>
    public void ShowHiddenLines(long row)
    {
        if (Session is null || Session.Rows[row].Kind != RowKind.Hidden) return;
        int line = row == 0 ? 0 : Session.Rows[row - 1].LeftLine + 1;
        ShowOnlyDifferences = false;
        SelectedRow = Session.Rows.GetRow(CompareSide.Left, line);
    }

    partial void OnShowOnlyDifferencesChanged(bool value)
    {
        if (Session is not null) Session.ShowsOnlyDifferences = value;
    }

    partial void OnIgnoreCaseChanged(bool value) => ApplyOptions();

    partial void OnIgnoreLineEndingsChanged(bool value) => ApplyOptions();

    partial void OnWhitespaceChanged(WhitespaceMode value) => ApplyOptions();

    private CompareOptions GetOptions() =>
        new() { IgnoreCase = IgnoreCase, Whitespace = Whitespace, IgnoreLineEndings = IgnoreLineEndings };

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
        if (Editor is not null) Editor.IsLocked = IsBusy && locksEditor;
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

    private void OnCursorMoved()
    {
        OnPropertyChanged(nameof(SelectedRow));
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(SearchStatus));
        foreach (var command in new IRelayCommand[] { NextCommand, PreviousCommand, CopyToLeftCommand, CopyToRightCommand })
        {
            command.NotifyCanExecuteChanged();
        }
    }

    private void OnSessionChanged()
    {
        if (Session is { IsApproximate: true }) RefineAfterPause(Session);
        if (Session is not null && !MatchesAreCurrent) _search = SearchAsync(goToMatch: false);
        foreach (string property in new[]
        {
            nameof(HasUnsavedChanges), nameof(IsLeftModified), nameof(IsRightModified), nameof(LeftFormat), nameof(RightFormat),
            nameof(Title), nameof(SummaryText), nameof(PositionText),
        })
        {
            OnPropertyChanged(property);
        }

        UpdateCommands();
    }

    private string DescribeFormat(CompareSide side)
    {
        if (Session?.HasFile(side) != true) return "";
        var lines = Session.GetDocument(side).Primary.Lines;
        string ending = lines.HasMixedEndings ? "Mixed" : lines.DominantEnding switch
        {
            LineEnding.CrLf => "CRLF",
            LineEnding.Lf => "LF",
            LineEnding.Cr => "CR",
            _ => "No line breaks",
        };
        return $"{Session.GetFormat(side).DisplayName}  {ending}";
    }
}
