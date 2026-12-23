using ICompare.Core;
using ICompare.Core.Editing;

namespace ICompare.App.ViewModels;

/// <summary>The find bar of tabs with text. It searches all documents and steps through the matches of the one with the cursor.</summary>
/// <param name="showNotice">Shows a short message to the user.</param>
public sealed class SearchViewModel(Action<string> showNotice) : LiveSearchViewModel<IReadOnlyDictionary<CompareSide, SearchResult>>(showNotice)
{
    private TextEditor? _editor;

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
        var result = matches[side];
        int count = result.Matches.Count;
        if (count == 0) return;

        int index = 0;
        if (side == _editor.Side)
        {
            index = result.FindIndex(_editor.Selection.Start);
            if (direction > 0 && FindSelectedMatch(result) is not null) index++;
            if (direction < 0) index--;
            index = Wrap(index, count, direction);
        }

        var match = result.Matches[index];
        _editor.Select(side, match.Line, match.Start, match.Length);
    }

    private static string GetPlace(CompareSide side) => side switch
    {
        CompareSide.Left => "on the left",
        CompareSide.Right => "on the right",
        CompareSide.Base => "in the base",
        _ => "in the result",
    };

    private void OnMoved(object? sender, EventArgs e) => UpdateStatus();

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
