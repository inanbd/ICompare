using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Editing;

namespace ICompare.App.ViewModels;

/// <summary>
/// The find bar of tabs with text. It searches all documents and steps through the matches of the one with the
/// cursor. Only that one is changed when text is replaced.
/// </summary>
/// <param name="showNotice">Shows a short message to the user.</param>
/// <param name="run">Runs something that can take a while, with progress.</param>
public sealed partial class SearchViewModel(Action<string> showNotice, Func<Func<OperationProgress, CancellationToken, Task>, Task<bool>> run)
    : LiveSearchViewModel<IReadOnlyDictionary<CompareSide, SearchResult>>(showNotice)
{
    private TextEditor? _editor;

    /// <summary>What to put in the place of the matches.</summary>
    [ObservableProperty]
    public partial string Replacement { get; set; } = "";

    public override bool CanReplace => ReplaceSide is not null;

    /// <summary>Says which side will be changed.</summary>
    public string ReplaceAllText => ReplaceSide is { } side ? $"Replace all {GetPlace(side)}" : "Replace all";

    /// <summary>The side with the cursor, or the first other one that can be edited.</summary>
    private CompareSide? ReplaceSide
    {
        get
        {
            if (_editor is not { Session: var session }) return null;
            if (session.GetObstacle(_editor.Side) is null) return _editor.Side;
            return session.Sides.Where(side => session.GetObstacle(side) is null).Select(side => (CompareSide?)side).FirstOrDefault();
        }
    }

    protected override bool HasFiles => _editor is not null;

    /// <summary>The selection, unless it is long or what the last search selected.</summary>
    protected override string? SelectedText =>
        _editor is { Selection: { IsEmpty: false } selection } && selection.Start.Line == selection.End.Line
        && (Matches is null || FindSelectedMatch(Matches[selection.Side]) is null)
        && selection.End.Column - selection.Start.Column < 200
            ? _editor.GetSelectedText()
            : null;

    /// <summary>Searches other documents from now on.</summary>
    public void Attach(TextEditor editor)
    {
        if (_editor is not null)
        {
            _editor.Moved -= OnMoved;
            _editor.Session.Changed -= OnSessionChanged;
        }

        _editor = editor;
        editor.Moved += OnMoved;
        editor.Session.Changed += OnSessionChanged;
        if (!CanReplace) IsReplacing = false;
        UpdateReplaceSide();
        Restart();
    }

    /// <summary>False if the text was edited after the last search.</summary>
    protected override bool AreCurrent(IReadOnlyDictionary<CompareSide, SearchResult> matches) =>
        _editor!.Session.Sides.All(side => matches.TryGetValue(side, out var result) && ReferenceEquals(result.Document, _editor.Session.GetDocument(side)));

    protected override async Task<IReadOnlyDictionary<CompareSide, SearchResult>> FindAllAsync(SearchQuery query, CancellationToken cancellationToken)
    {
        var session = _editor!.Session;
        var matches = new Dictionary<CompareSide, SearchResult>();
        foreach (var side in session.Sides) matches[side] = await TextSearch.FindAllAsync(session.GetDocument(side), query, cancellationToken);
        return matches;
    }

    protected override string Describe(IReadOnlyDictionary<CompareSide, SearchResult> matches)
    {
        return matches.Values.All(result => result.Matches.Count == 0)
            ? "No matches"
            : string.Join(", ", _editor!.Session.Sides.Select(side => $"{Count(side, matches[side])} {GetPlace(side)}"));

        string Count(CompareSide side, SearchResult result)
        {
            string count = result.IsComplete ? $"{result.Matches.Count:N0}" : $"{result.Matches.Count:N0}+";
            return side == _editor.Side && FindSelectedMatch(result) is { } index ? $"{index + 1:N0} of {count}" : count;
        }
    }

    protected override void GoToMatch(IReadOnlyDictionary<CompareSide, SearchResult> matches, int direction)
    {
        var side = _editor!.Side;
        if (matches[side].Matches.Count == 0) side = _editor.Session.Sides.FirstOrDefault(other => matches[other].Matches.Count > 0, side);
        GoToMatch(matches, direction, side);
    }

    private void GoToMatch(IReadOnlyDictionary<CompareSide, SearchResult> matches, int direction, CompareSide side)
    {
        var result = matches[side];
        int count = result.Matches.Count;
        if (count == 0) return;

        int index = 0;
        if (side == _editor!.Side)
        {
            index = result.FindIndex(_editor.Selection.Start);
            if (direction > 0 && FindSelectedMatch(result) is not null) index++;
            if (direction < 0) index--;
            index = Wrap(index, count, direction);
        }

        var match = result.Matches[index];
        _editor.Select(side, match.Line, match.Start, match.Length);
    }

    /// <summary>Opens the bar with the box for the new text.</summary>
    [RelayCommand]
    private void OpenReplace()
    {
        if (CanReplace) IsReplacing = true;
        else if (_editor is not null) ShowNotice(_editor.Session.GetObstacle(_editor.Side)!);
        Open();
    }

    /// <summary>Replaces the selected match and goes to the next one. If none is selected, it only goes there.</summary>
    [RelayCommand]
    private async Task ReplaceAsync()
    {
        await Searching;
        if (_editor is not { } editor || ReplaceSide is not { } side || Matches is not { } matches || !AreCurrent(matches)) return;
        if (side == editor.Side && FindSelectedMatch(matches[side]) is { } index)
        {
            var document = editor.Session.GetDocument(side);
            if (TextReplacer.GetReplacement(document, Query, matches[side].Matches[index], Replacement) is not { } text) return;
            editor.Paste(text);
            if (ReferenceEquals(document, editor.Session.GetDocument(side))) return; // Refused, and the user knows why.
            await Searching;
            if (editor != _editor || Matches is null || !AreCurrent(Matches)) return;
            matches = Matches;
        }

        if (matches[side].Matches.Count > 0) GoToMatch(matches, 0, side);
        else ShowNotice($"Nothing left to replace {GetPlace(side)}");
    }

    [RelayCommand]
    private async Task ReplaceAllAsync()
    {
        if (_editor is not { } editor || ReplaceSide is not { } side || Text.Length == 0) return;
        if (editor.GetObstacle(side) is { } obstacle)
        {
            if (obstacle.Length > 0) ShowNotice(obstacle);
            return;
        }

        ReplaceResult result = default;
        string? problem = null;
        bool isDone = await run(async (progress, cancellationToken) =>
        {
            try
            {
                result = await editor.Session.ReplaceAllAsync(side, Query, Replacement, progress, cancellationToken);
            }
            catch (RegexParseException)
            {
                problem = "This is not a valid regular expression";
            }
            catch (RegexMatchTimeoutException)
            {
                problem = "This expression takes too long";
            }
        });
        if (isDone) ShowNotice(problem ?? Describe(result, side));
    }

    private static string Describe(ReplaceResult result, CompareSide side)
    {
        string count = result.Count == 0 ? $"Nothing to replace {GetPlace(side)}" : $"{result.Count:N0} replaced {GetPlace(side)}";
        return result.Skipped == 0 ? count
            : side == CompareSide.Result ? $"{count}, {result.Skipped:N0} left alone in open conflicts or very long lines"
            : $"{count}, {result.Skipped:N0} left alone in very long lines";
    }

    private void UpdateReplaceSide()
    {
        OnPropertyChanged(nameof(CanReplace));
        OnPropertyChanged(nameof(ReplaceAllText));
    }

    private static string GetPlace(CompareSide side) => side switch
    {
        CompareSide.Left => "on the left",
        CompareSide.Right => "on the right",
        CompareSide.Base => "in the base",
        _ => "in the result",
    };

    private void OnMoved(object? sender, EventArgs e)
    {
        UpdateStatus();
        UpdateReplaceSide();
    }

    private void OnSessionChanged(object? sender, EventArgs e) => Refresh();

    private int? FindSelectedMatch(SearchResult result)
    {
        var selection = _editor!.Selection;
        int index = result.FindIndex(selection.Start);
        return index < result.Matches.Count && result.Matches[index] is var match
            && selection.Start == new TextPosition(match.Line, match.Start)
            && selection.End == new TextPosition(match.Line, match.Start + match.Length)
                ? index
                : null;
    }
}
