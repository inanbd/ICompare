using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Text;

namespace ICompare.App.ViewModels;

/// <summary>One tab that compares two text files.</summary>
public sealed partial class TextCompareViewModel(IDialogs dialogs) : ObservableObject, IDisposable
{
    private static readonly TimeSpan RefineDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan NoticeDuration = TimeSpan.FromSeconds(6);

    private CancellationTokenSource? _running;
    private CancellationTokenSource? _refining;
    private CancellationTokenSource? _notice;
    private bool _applyingOptions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsEmpty))]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand), nameof(SwapCommand))]
    public partial string LeftPath { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsEmpty))]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand), nameof(SwapCommand))]
    public partial string RightPath { get; set; } = "";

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
    [NotifyCanExecuteChangedFor(
        nameof(CompareCommand), nameof(SwapCommand), nameof(NextCommand), nameof(PreviousCommand), nameof(CopyToLeftCommand),
        nameof(CopyToRightCommand), nameof(CopyAllToLeftCommand), nameof(CopyAllToRightCommand), nameof(UndoCommand),
        nameof(RedoCommand), nameof(SaveCommand), nameof(SaveLeftCommand), nameof(SaveRightCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>Like <see cref="IsBusy"/>, but only once the wait is long enough to notice.</summary>
    [ObservableProperty]
    public partial bool ShowsProgress { get; private set; }

    [ObservableProperty]
    public partial double Progress { get; private set; }

    [ObservableProperty]
    public partial bool IgnoreCase { get; set; }

    [ObservableProperty]
    public partial bool IgnoreLineEndings { get; set; } = true;

    [ObservableProperty]
    public partial WhitespaceMode Whitespace { get; set; }

    /// <summary>Hides equal lines, except for a few around each difference.</summary>
    [ObservableProperty]
    public partial bool ShowOnlyDifferences { get; set; }

    /// <summary>A short message in the status bar that goes away by itself.</summary>
    [ObservableProperty]
    public partial string Notice { get; private set; } = "";

    /// <summary>True if this is the visible tab. Set by <see cref="MainViewModel"/>.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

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

    public bool HasSession => Session is not null;

    public bool IsEmpty => LeftPath.Length == 0 && RightPath.Length == 0;

    public bool HasUnsavedChanges => IsLeftModified || IsRightModified;

    public bool IsLeftModified => Session?.IsModified(CompareSide.Left) == true;

    public bool IsRightModified => Session?.IsModified(CompareSide.Right) == true;

    public string LeftFormat => DescribeFormat(CompareSide.Left);

    public string RightFormat => DescribeFormat(CompareSide.Right);

    public string Title
    {
        get
        {
            string left = GetFileName(LeftPath), right = GetFileName(RightPath);
            string title = IsEmpty ? "New comparison" : left == right ? left : $"{left} ↔ {right}";
            return HasUnsavedChanges ? "• " + title : title;
        }
    }

    public string SummaryText
    {
        get
        {
            if (Session is null) return "";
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

    public void Dispose()
    {
        _running?.Cancel();
        _refining?.Cancel();
        _searching?.Cancel();
        _notice?.Cancel();
        Session?.Dispose();
    }

    [RelayCommand]
    private void BrowseLeft() => LeftPath = dialogs.PickFile(LeftPath) ?? LeftPath;

    [RelayCommand]
    private void BrowseRight() => RightPath = dialogs.PickFile(RightPath) ?? RightPath;

    [RelayCommand(CanExecute = nameof(CanCompare))]
    private async Task CompareAsync()
    {
        if (HasUnsavedChanges && !await ConfirmCloseAsync()) return;

        string left = CleanPath(LeftPath), right = CleanPath(RightPath);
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

    private bool CanCompare() => !IsBusy && LeftPath.Length > 0 && RightPath.Length > 0;

    [RelayCommand(CanExecute = nameof(CanSwap))]
    private async Task SwapAsync()
    {
        (LeftPath, RightPath) = (RightPath, LeftPath);
        if (HasSession && CanCompare()) await CompareAsync();
    }

    private bool CanSwap() => !IsBusy && !IsEmpty;

    [RelayCommand]
    private void Cancel() => _running?.Cancel();

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next() => SelectedRow = Session!.Rows.GetHunkRow(Session.Rows.FindHunkAfter(SelectedRow));

    private bool CanGoNext() => !IsBusy && Session is not null && Session.Rows.FindHunkAfter(SelectedRow) >= 0;

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private void Previous() => SelectedRow = Session!.Rows.GetHunkRow(Session.Rows.FindHunkBefore(SelectedRow));

    private bool CanGoPrevious() => !IsBusy && Session is not null && Session.Rows.FindHunkBefore(SelectedRow) >= 0;

    /// <param name="hunk">The difference to copy, or null for the one with the cursor.</param>
    [RelayCommand(CanExecute = nameof(CanCopy))]
    private void CopyToLeft(int? hunk) => CopyHunk(hunk ?? CurrentHunk, CompareSide.Left);

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private void CopyToRight(int? hunk) => CopyHunk(hunk ?? CurrentHunk, CompareSide.Right);

    private bool CanCopy(int? hunk) => !IsBusy && (hunk ?? CurrentHunk) >= 0;

    private void CopyHunk(int hunk, CompareSide target)
    {
        long row = Session!.Rows.GetHunkRow(hunk);
        Session.CopyHunk(hunk, target);

        // Move on to the next difference, so that repeating the command works through the file.
        SelectedRow = hunk < Session.Diff.Hunks.Length ? Session.Rows.GetHunkRow(hunk) : Math.Min(row, Session.Rows.RowCount - 1);
    }

    [RelayCommand(CanExecute = nameof(CanCopyAll))]
    private void CopyAllToLeft() => Session!.CopyAllHunks(CompareSide.Left);

    [RelayCommand(CanExecute = nameof(CanCopyAll))]
    private void CopyAllToRight() => Session!.CopyAllHunks(CompareSide.Right);

    private bool CanCopyAll() => !IsBusy && Session?.Diff.Hunks.Length > 0;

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
                if (!dialogs.Confirm(problem.Message, "Save the file as UTF-8 instead?")) return false;
                format = TextFormat.Utf8;
            }
            else
            {
                if (!dialogs.Confirm(problem.Message, "Overwrite the newer file?")) return false;
                overwrite = true;
            }
        }
    }

    /// <summary>Offers to save changes. Returns false if the tab must stay open.</summary>
    public async Task<bool> ConfirmCloseAsync()
    {
        if (!HasUnsavedChanges) return true;
        var names = new List<string>();
        if (IsLeftModified) names.Add(GetFileName(Session!.GetPath(CompareSide.Left)));
        if (IsRightModified) names.Add(GetFileName(Session!.GetPath(CompareSide.Right)));
        return dialogs.AskToSave($"Save changes to {string.Join(" and ", names)}?") switch
        {
            SaveChoice.Save => await SaveAsync(),
            SaveChoice.Discard => true,
            _ => false,
        };
    }

    /// <summary>Notices edits made by other programs. Called when the window becomes active.</summary>
    public async Task CheckForExternalChangesAsync()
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
                if (text.Length > 0) dialogs.SetClipboardText(text);
                return true;
            }

            ShowNotice("The selection is too large to copy.");
        }
        catch (IOException e)
        {
            dialogs.ShowError(e.Message);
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
        if (dialogs.GetClipboardText() is { Length: > 0 } text) Editor?.Paste(text);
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

    /// <summary>Runs one operation at a time and reports errors. Returns true if it succeeded.</summary>
    /// <param name="locksEditor">Block typing meanwhile. Saving does not need it, because it works on a snapshot.</param>
    private async Task<bool> RunAsync(Func<IProgress<double>, CancellationToken, Task> operation, bool locksEditor = true)
    {
        if (IsBusy) return false;
        using var running = new CancellationTokenSource();
        _running = running;
        Progress = 0;
        IsBusy = true;
        if (Editor is not null) Editor.IsLocked = locksEditor;
        ShowProgressAfterDelay(running.Token);
        try
        {
            await operation(new Progress<double>(value => Progress = value), running.Token);
            return true;
        }
        catch (Exception) when (running.IsCancellationRequested)
        {
            // Includes read errors caused by closing the files of a tab that was still busy.
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            dialogs.ShowError(e.Message);
            return false;
        }
        finally
        {
            _running = null;
            IsBusy = false;
            if (Editor is not null) Editor.IsLocked = false;
            ShowsProgress = false;
            if (Session is not null && Session.Options != GetOptions()) ApplyOptions();
        }
    }

    private async void ShowProgressAfterDelay(CancellationToken cancellationToken)
    {
        await Task.Delay(300);
        if (_running is { } running && running.Token == cancellationToken) ShowsProgress = IsBusy;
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

    private async void ShowNotice(string text)
    {
        _notice?.Cancel();
        var notice = _notice = new CancellationTokenSource();
        Notice = text;
        try
        {
            await Task.Delay(NoticeDuration, notice.Token);
            Notice = "";
        }
        catch (OperationCanceledException)
        {
            // Replaced by a newer message.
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

        foreach (var command in new IRelayCommand[]
        {
            NextCommand, PreviousCommand, CopyToLeftCommand, CopyToRightCommand, CopyAllToLeftCommand, CopyAllToRightCommand,
            UndoCommand, RedoCommand, SaveCommand, SaveLeftCommand, SaveRightCommand,
        })
        {
            command.NotifyCanExecuteChanged();
        }
    }

    private string DescribeFormat(CompareSide side)
    {
        if (Session is null) return "";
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

    /// <summary>Accepts paths pasted from Explorer's "Copy as path", which adds quotes.</summary>
    private static string CleanPath(string path) => path.Trim().Trim('"');

    private static string GetFileName(string path)
    {
        string name = path[(path.TrimEnd('\\', '/').LastIndexOfAny(['\\', '/']) + 1)..];
        return name.Length == 0 ? "?" : name;
    }
}
