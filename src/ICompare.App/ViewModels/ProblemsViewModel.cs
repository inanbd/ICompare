using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Checking;
using ICompare.Core.Editing;

namespace ICompare.App.ViewModels;

/// <summary>The bar that tells about mistakes in the files of a tab, one after the other.</summary>
public sealed partial class ProblemsViewModel : ObservableObject, IDisposable
{
    private TextEditor? _editor;
    private IReadOnlyList<SideProblem> _all = [];
    private int _index;
    private bool _isClosed;

    /// <summary>What looks for mistakes. Null if nobody does.</summary>
    [ObservableProperty]
    public partial ProblemFinder? Finder { get; private set; }

    /// <summary>The one to tell about, or null if there is none.</summary>
    public SideProblem? Current => _index < _all.Count ? _all[_index] : null;

    public bool IsVisible => _all.Count > 0 && !_isClosed;

    public bool HasSeveral => _all.Count > 1;

    public string Text => Current is { } problem ? $"{problem.Side}, line {problem.Problem.Position.Line + 1:N0}: {problem.Problem.Message}" : "";

    public string CountText => _all.Count switch
    {
        0 => "",
        1 => "1 error",
        _ => $"Error {_index + 1:N0} of {_all.Count:N0}",
    };

    /// <summary>Looks for mistakes in other documents from now on.</summary>
    public void Attach(TextEditor editor)
    {
        Detach();
        _editor = editor;
        editor.Moved += OnMoved;
        Finder = new ProblemFinder(editor.Session);
        Finder.Changed += OnFound;
        OnFound(this, EventArgs.Empty);
    }

    public void Detach()
    {
        if (_editor is not null) _editor.Moved -= OnMoved;
        var old = Finder;
        (_editor, Finder, _all, _index, _isClosed) = (null, null, [], 0, false);
        old?.Dispose();
        Update();
    }

    public void Dispose() => Detach();

    [RelayCommand]
    private void Show()
    {
        if (Current is { } problem) _editor?.GoTo(problem.Side, problem.Problem.Position);
    }

    [RelayCommand]
    private void Next() => Step(1);

    [RelayCommand]
    private void Previous() => Step(-1);

    [RelayCommand]
    private void Close()
    {
        _isClosed = true;
        Update();
    }

    private void Step(int step)
    {
        if (Current is not { } shown || _editor is null) return;

        // The first click shows what the bar tells about.
        if (_editor.Side == shown.Side && _editor.Selection.Caret.Line == shown.Problem.Position.Line) _index = (_index + step + _all.Count) % _all.Count;
        Update();
        Show();
    }

    private void OnFound(object? sender, EventArgs e)
    {
        // Stay close to the one that was shown, because the user may be correcting it.
        var shown = Current;
        _all = Finder!.Problems;
        int next = shown is null ? 0 : Enumerable.Range(0, _all.Count).FirstOrDefault(
            i => _all[i].Side > shown.Side || (_all[i].Side == shown.Side && _all[i].Problem.Position >= shown.Problem.Position), _all.Count - 1);
        _index = Math.Max(0, next);
        if (shown is null) FollowCursor();
        Update();
    }

    /// <summary>Tells about the mistake that the user has clicked.</summary>
    private void OnMoved(object? sender, EventArgs e)
    {
        int before = _index;
        FollowCursor();
        if (_index != before) Update();
    }

    private void FollowCursor()
    {
        if (_all.Count < 2 || Current is not { } shown) return;
        var caret = _editor!.Selection.Caret;
        if (shown.Side == _editor.Side && shown.Problem.Position.Line == caret.Line) return;
        for (int i = 0; i < _all.Count; i++)
        {
            if (_all[i].Side != _editor.Side || _all[i].Problem.Position.Line != caret.Line) continue;
            _index = i;
            return;
        }
    }

    private void Update()
    {
        foreach (string property in new[] { nameof(Current), nameof(IsVisible), nameof(HasSeveral), nameof(Text), nameof(CountText) }) OnPropertyChanged(property);
    }
}
