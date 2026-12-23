using System.IO;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Editing;

namespace ICompare.App.ViewModels;

/// <content>The find bar. It searches both sides and steps through the matches of the side with the cursor.</content>
public sealed partial class TextCompareViewModel
{
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(150);

    private CancellationTokenSource? _searching;
    private Task _search = Task.CompletedTask;
    private bool _searchGoesToMatch;
    private string? _searchProblem;

    /// <summary>Raised when the find box should get the keyboard focus.</summary>
    public event EventHandler? SearchFocusRequested;

    [ObservableProperty]
    public partial bool IsSearchOpen { get; private set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial bool SearchMatchCase { get; set; }

    [ObservableProperty]
    public partial bool SearchWholeWord { get; set; }

    [ObservableProperty]
    public partial bool SearchRegex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SearchStatus))]
    public partial SearchResult? LeftMatches { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SearchStatus))]
    public partial SearchResult? RightMatches { get; private set; }

    public string SearchStatus
    {
        get
        {
            if (!IsSearchOpen || SearchText.Length == 0 || Session is null) return "";
            if (_searchProblem is not null) return _searchProblem;
            if (LeftMatches is null || RightMatches is null) return "Searching…";
            if (LeftMatches.Matches.Count + RightMatches.Matches.Count == 0) return "No matches";

            string left = $"{Describe(CompareSide.Left)} on the left", right = $"{Describe(CompareSide.Right)} on the right";
            return $"{left}, {right}";

            string Describe(CompareSide side)
            {
                var result = GetMatches(side)!;
                string count = result.IsComplete ? $"{result.Matches.Count:N0}" : $"{result.Matches.Count:N0}+";
                return side == Editor!.Side && FindSelectedMatch(result) is { } index ? $"{index + 1:N0} of {count}" : count;
            }
        }
    }

    /// <summary>False if the text was edited after the last search.</summary>
    private bool MatchesAreCurrent =>
        !IsSearchOpen || (ReferenceEquals(LeftMatches?.Document, Session?.Left) && ReferenceEquals(RightMatches?.Document, Session?.Right));

    private SearchResult? GetMatches(CompareSide side) => side == CompareSide.Left ? LeftMatches : RightMatches;

    [RelayCommand]
    private void OpenSearch()
    {
        // Look for the selected text, unless it is what the last search selected.
        if (Editor is { Selection: { IsEmpty: false } selection } && selection.Start.Line == selection.End.Line && !SearchRegex
            && (GetMatches(selection.Side) is not { } matches || FindSelectedMatch(matches) is null)
            && selection.End.Column - selection.Start.Column < 200 && Editor.GetSelectedText() is { } text)
        {
            SearchText = text;
        }

        if (!IsSearchOpen)
        {
            IsSearchOpen = true;
            _search = SearchAsync(goToMatch: false);
        }

        SearchFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void CloseSearch()
    {
        IsSearchOpen = false;
        _searching?.Cancel();
        LeftMatches = RightMatches = null;
    }

    [RelayCommand]
    private Task FindNextAsync() => StepAsync(1);

    [RelayCommand]
    private Task FindPreviousAsync() => StepAsync(-1);

    partial void OnSearchTextChanged(string value) => _search = SearchAsync(goToMatch: true);

    partial void OnSearchMatchCaseChanged(bool value) => _search = SearchAsync(goToMatch: true);

    partial void OnSearchWholeWordChanged(bool value) => _search = SearchAsync(goToMatch: true);

    partial void OnSearchRegexChanged(bool value) => _search = SearchAsync(goToMatch: true);

    private async Task SearchAsync(bool goToMatch)
    {
        _searching?.Cancel();
        _searchProblem = null;
        _searchGoesToMatch = goToMatch;
        if (goToMatch || SearchText.Length == 0) LeftMatches = RightMatches = null;
        OnPropertyChanged(nameof(SearchStatus));
        if (!IsSearchOpen || SearchText.Length == 0 || Session is not { } session) return;

        var searching = _searching = new CancellationTokenSource();
        try
        {
            await Task.Delay(SearchDelay, searching.Token);
            var query = new SearchQuery(SearchText, SearchMatchCase, SearchWholeWord, SearchRegex);
            var left = await TextSearch.FindAllAsync(session.Left, query, searching.Token);
            var right = await TextSearch.FindAllAsync(session.Right, query, searching.Token);
            if (searching.IsCancellationRequested) return;
            LeftMatches = left;
            RightMatches = right;
            if (goToMatch) GoToMatch(0);
        }
        catch (Exception) when (searching.IsCancellationRequested)
        {
            // The text to find changed again, or the tab was closed.
        }
        catch (ArgumentException)
        {
            _searchProblem = "This is not a valid regular expression";
        }
        catch (RegexMatchTimeoutException)
        {
            _searchProblem = "This expression takes too long";
        }
        catch (IOException e)
        {
            _searchProblem = e.Message;
        }

        OnPropertyChanged(nameof(SearchStatus));
    }

    private async Task StepAsync(int direction)
    {
        if (!IsSearchOpen)
        {
            if (SearchText.Length == 0)
            {
                OpenSearch();
                return;
            }

            IsSearchOpen = true;
            _search = SearchAsync(goToMatch: false);
        }

        // Pressing Enter right after typing means the first match, which the search is about to select.
        bool isAboutToMove = !_search.IsCompleted && _searchGoesToMatch;
        await _search;
        if (!isAboutToMove) GoToMatch(direction);
    }

    /// <param name="direction">1 for the next match, -1 for the previous, 0 for the first one from the cursor on.</param>
    private void GoToMatch(int direction)
    {
        if (Editor is null || LeftMatches is null || RightMatches is null || !MatchesAreCurrent) return;
        var side = Editor.Side;
        if (GetMatches(side)!.Matches.Count == 0) side = side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;
        var result = GetMatches(side)!;
        int count = result.Matches.Count;
        if (count == 0) return;

        int index = 0;
        if (side == Editor.Side)
        {
            var start = Editor.Selection.Start;
            index = result.FindIndex(start);
            if (direction > 0 && FindSelectedMatch(result) is not null) index++;
            if (direction < 0) index--;
            if (index < 0 || index >= count)
            {
                if (direction != 0) ShowNotice(index < 0 ? "Search continued from the end" : "Search continued from the start");
                index = (index + count) % count;
            }
        }

        var match = result.Matches[index];
        Editor.Select(side, match.Line, match.Start, match.Length);
    }

    private int? FindSelectedMatch(SearchResult result)
    {
        var selection = Editor!.Selection;
        int index = result.FindIndex(selection.Start);
        return index < result.Matches.Count && result.Matches[index] is var match
            && selection.Start == new TextPosition(match.Line, match.Start)
            && selection.End == new TextPosition(match.Line, match.Start + match.Length)
                ? index
                : null;
    }
}
