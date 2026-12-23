using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Text;

namespace ICompare.App.ViewModels;

/// <summary>What the tabs that show text have in common: a cursor, the clipboard, searching and saving.</summary>
public abstract partial class TextTabViewModel : ComparisonViewModel
{
    protected TextTabViewModel(IDialogs dialogs, ITabs tabs)
        : base(dialogs, tabs) => Search = new SearchViewModel(ShowNotice);

    /// <summary>The cursor and everything that edits text. Null until files are open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSession))]
    public partial TextEditor? Editor { get; private set; }

    /// <summary>Hides equal lines, except for a few around each difference.</summary>
    [ObservableProperty]
    public partial bool ShowOnlyDifferences { get; set; }

    /// <summary>True if a file changed on disk since it was opened.</summary>
    [ObservableProperty]
    public partial bool IsOutdated { get; private set; }

    public SearchViewModel Search { get; }

    public override bool HasSession => Editor is not null;

    /// <summary>The current row. Setting it scrolls the row into view.</summary>
    public long SelectedRow
    {
        get => Editor?.Row ?? 0;
        set => Editor?.GoToRow(value);
    }

    /// <summary>What the comparison found, in a few words.</summary>
    public abstract string SummaryText { get; }

    /// <summary>Where the cursor is.</summary>
    public abstract string PositionText { get; }

    protected DiffRow? CurrentRow => Editor is not null && SelectedRow < Editor.Session.Rows.RowCount ? Editor.Session.Rows[SelectedRow] : null;

    /// <summary>The difference with the cursor, or -1.</summary>
    protected int CurrentHunk => CurrentRow?.Hunk ?? -1;

    public override void Dispose()
    {
        base.Dispose();
        Search.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Shows other files from now on, and closes the ones before.</summary>
    protected void Show(TextEditor editor)
    {
        (Editor?.Session as IDisposable)?.Dispose();
        editor.Moved += (_, _) => OnCursorMoved();
        editor.Refused += (_, reason) => ShowNotice(reason);
        editor.Session.Changed += (_, _) => OnSessionChanged();
        Editor = editor;
        Search.Attach(editor);
        IsOutdated = false;
        OnCursorMoved();
        OnSessionChanged();
    }

    /// <summary>Notices edits made by other programs. Called when the window becomes active.</summary>
    public override async Task CheckForExternalChangesAsync()
    {
        if (Editor is not { } editor || IsBusy) return;
        try
        {
            bool outdated = await Task.Run(IsChangedOnDisk);
            if (ReferenceEquals(editor, Editor) && !IsBusy) IsOutdated = outdated;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            IsOutdated = true;
        }
    }

    /// <summary>Looks for changes made by other programs. Runs in the background.</summary>
    protected abstract bool IsChangedOnDisk();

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
        if (Editor?.Session is not { } session || session.Rows[row].Kind != RowKind.Hidden) return;

        // The row before is an equal line, so every side has it.
        int line = row == 0 ? 0 : session.Rows[row - 1].LeftLine + 1;
        ShowOnlyDifferences = false;
        SelectedRow = session.Rows.GetRow(CompareSide.Left, line);
    }

    /// <summary>Saves something, and asks what to do if there is a problem that the user can solve.</summary>
    /// <param name="save">Gets another encoding to save in or null, and whether to overwrite a newer file.</param>
    protected async Task<bool> SaveAsync(Func<TextFormat?, bool, CancellationToken, Task> save)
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
                    await save(format, overwrite, cancellationToken);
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

    protected static string DescribeFormat(TextFormat format, TextDocument document)
    {
        var lines = document.Primary.Lines;
        string ending = lines.HasMixedEndings ? "Mixed" : lines.DominantEnding switch
        {
            LineEnding.CrLf => "CRLF",
            LineEnding.Lf => "LF",
            LineEnding.Cr => "CR",
            _ => "No line breaks",
        };
        return $"{format.DisplayName}  {ending}";
    }

    protected override void OnBusyChanged(bool locksEditor)
    {
        base.OnBusyChanged(locksEditor);
        if (Editor is not null) Editor.IsLocked = IsBusy && locksEditor;
    }

    /// <summary>Called when the cursor moved to another place.</summary>
    protected virtual void OnCursorMoved()
    {
        OnPropertyChanged(nameof(SelectedRow));
        OnPropertyChanged(nameof(PositionText));
    }

    /// <summary>Called when the text or the differences changed.</summary>
    protected virtual void OnSessionChanged()
    {
        foreach (string property in new[] { nameof(HasUnsavedChanges), nameof(Title), nameof(SummaryText), nameof(PositionText) })
        {
            OnPropertyChanged(property);
        }

        UpdateCommands();
    }

    /// <summary>Called when the user wants to see more or fewer lines.</summary>
    protected abstract void OnShowOnlyDifferencesChanged();

    partial void OnShowOnlyDifferencesChanged(bool value) => OnShowOnlyDifferencesChanged();
}
