using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Settings;
using ICompare.Core.Syntax;
using ICompare.Core.Text;

namespace ICompare.App.ViewModels;

/// <summary>What the tabs that show text have in common: a cursor, the clipboard, searching and saving.</summary>
public abstract partial class TextTabViewModel : RowTabViewModel
{
    protected TextTabViewModel(IDialogs dialogs, ITabs tabs, SettingsFile settings)
        : base(dialogs, tabs)
    {
        Search = new SearchViewModel(ShowNotice, operation => RunAsync(operation));
        Settings = settings;
        settings.Changed += OnSettingsChanged;
    }

    /// <summary>The cursor and everything that edits text. Null until files are open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSession))]
    [NotifyCanExecuteChangedFor(nameof(GoToCommand))]
    public partial TextEditor? Editor { get; private set; }

    public SearchViewModel Search { get; }

    /// <summary>The mistakes in the files.</summary>
    public ProblemsViewModel Problems { get; } = new();

    protected SettingsFile Settings { get; }

    /// <summary>What to show in colour. Null if the user does not want it, or if there is no code.</summary>
    [ObservableProperty]
    public partial SyntaxHighlighter? Syntax { get; private set; }

    /// <summary>True if the text can be code.</summary>
    protected virtual bool HasCode => true;

    public override bool HasSession => Editor is not null;

    /// <summary>The current row. Setting it scrolls the row into view.</summary>
    public long SelectedRow
    {
        get => Editor?.Row ?? 0;
        set => Editor?.GoToRow(value);
    }

    protected DiffRow? CurrentRow => Editor is not null && SelectedRow < Editor.Session.Rows.RowCount ? Editor.Session.Rows[SelectedRow] : null;

    /// <summary>The difference with the cursor, or -1.</summary>
    protected int CurrentHunk => CurrentRow?.Hunk ?? -1;

    public override void Dispose()
    {
        base.Dispose();
        Settings.Changed -= OnSettingsChanged;
        Syntax?.Dispose();
        Problems.Dispose();
        Search.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Shows other files from now on, and closes the ones before.</summary>
    protected void Show(TextEditor editor)
    {
        var old = Editor?.Session as IDisposable;
        Follow(editor);
        Switch(editor);
        old?.Dispose();
        OnOpened();
    }

    /// <summary>Listens to an editor. Must be called once, before it is shown.</summary>
    protected void Follow(TextEditor editor)
    {
        editor.Moved += (_, _) => OnCursorMoved();
        editor.Refused += (_, reason) => ShowNotice(reason);
        editor.Session.Changed += (_, _) => OnSessionChanged();
    }

    /// <summary>Shows another editor. The one from before stays open.</summary>
    protected void Switch(TextEditor editor)
    {
        ShowColours(null);
        Problems.Detach();
        Editor = editor;
        ShowColours(editor);
        Search.Attach(editor);
        if (FindsProblems(Settings.Read())) Problems.Attach(editor);
        OnCursorMoved();
        OnSessionChanged();
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => OnSettingsChanged(Settings.Read());

    /// <summary>Called when the user changed a setting, here or somewhere else.</summary>
    protected virtual void OnSettingsChanged(UserSettings settings)
    {
        if (settings.ColoursCode != Syntax is not null) ShowColours(Editor);
        if (Editor is null || FindsProblems(settings) == Problems.Finder is not null) return;
        if (FindsProblems(settings)) Problems.Attach(Editor);
        else Problems.Detach();
    }

    private bool FindsProblems(UserSettings settings) => HasCode && settings.FindsProblems;

    private void ShowColours(TextEditor? editor)
    {
        var old = Syntax;
        Syntax = editor is not null && HasCode && Settings.Read().ColoursCode ? new SyntaxHighlighter(editor.Session) : null;
        old?.Dispose();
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

    /// <summary>Asks for the number of a line, and goes there on the side with the cursor.</summary>
    [RelayCommand(CanExecute = nameof(CanGoTo))]
    private void GoTo()
    {
        var editor = Editor!;
        var side = editor.Side;
        string file = side switch { CompareSide.Left => "left file", CompareSide.Right => "right file", CompareSide.Base => "base", _ => "result" };
        int count = editor.Session.GetDocument(side).LineCount;
        var question = new LineViewModel($"The {file} has {(count == 1 ? "1 line" : $"{count:N0} lines")}.", editor.Selection.Caret.Line + 1);
        if (Dialogs.Ask(question) && question.Line is { } line) editor.GoToLine(side, line - 1);
    }

    private bool CanGoTo() => Editor is not null;

    /// <summary>Shows all lines again, starting from a row that stands for hidden ones.</summary>
    public void ShowHiddenLines(long row)
    {
        if (Editor?.Session is not { } session || session.Rows[row].Kind != RowKind.Hidden) return;

        int line = session.Rows.GetHiddenLine(CompareSide.Left, row);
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
}
