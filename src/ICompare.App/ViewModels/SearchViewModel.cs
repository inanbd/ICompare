using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Editing;

namespace ICompare.App.ViewModels;

/// <summary>The find bar. It searches all documents and steps through the matches of the one with the cursor.</summary>
/// <param name="showNotice">Shows a short message to the user.</param>
public sealed partial class SearchViewModel(Action<string> showNotice) : ObservableObject, ISearch, IDisposable
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(150);

    private TextEditor? _editor;
    private CancellationTokenSource? _searching;
    private Task _search = Task.CompletedTask;
    private bool _searchGoesToMatch;
    private string? _problem;

    public event EventHandler? FocusRequested;

    [ObservableProperty]
    public partial bool IsOpen { get; private set; }

    [ObservableProperty]
    public partial string Text { get; set; } = "";

    [ObservableProperty]
    public partial bool MatchCase { get; set; }

    [ObservableProperty]
    public partial bool WholeWord { get; set; }

    [ObservableProperty]
    public partial bool IsRegex { get; set; }

    /// <summary>What was found in each document, or null as long as that is not known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status))]
    public partial IReadOnlyDictionary<CompareSide, SearchResult>? Matches { get; private set; }

    ICommand ISearch.Close => CloseCommand;

    ICommand ISearch.FindNext => FindNextCommand;

    ICommand ISearch.FindPrevious => FindPreviousCommand;

    public string Status
    {
        get
        {
            if (!IsOpen || Text.Length == 0 || _editor is null) return "";
            if (_problem is not null) return _problem;
            if (Matches is null) return "Searching…";
            return Matches.Values.All(result => result.Matches.Count == 0)
                ? "No matches"
                : string.Join(", ", _editor.Session.Sides.Select(side => $"{Describe(side, Matches[side])} {GetPlace(side)}"));

            string Describe(CompareSide side, SearchResult result)
            {
                string count = result.IsComplete ? $"{result.Matches.Count:N0}" : $"{result.Matches.Count:N0}+";
                return side == _editor.Side && FindSelectedMatch(result) is { } index ? $"{index + 1:N0} of {count}" : count;
            }
        }
    }

    /// <summary>False if the text was edited after the last search.</summary>
    private bool MatchesAreCurrent => !IsOpen || _editor is null
        || (Matches is not null && _editor.Session.Sides.All(side => ReferenceEquals(Matches[side].Document, _editor.Session.GetDocument(side))));

    /// <summary>Searches other documents from now on.</summary>
    public void Attach(TextEditor editor)
    {
        _searching?.Cancel();
        if (_editor is not null)
        {
            _editor.Moved -= OnMoved;
            _editor.Session.Changed -= OnSessionChanged;
        }

        _editor = editor;
        editor.Moved += OnMoved;
        editor.Session.Changed += OnSessionChanged;
        _search = SearchAsync(goToMatch: false);
    }

    public void Dispose() => _searching?.Cancel();

    private static string GetPlace(CompareSide side) => side switch
    {
        CompareSide.Left => "on the left",
        CompareSide.Right => "on the right",
        CompareSide.Base => "in the base",
        _ => "in the result",
    };

    private void OnMoved(object? sender, EventArgs e) => OnPropertyChanged(nameof(Status));

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        if (!MatchesAreCurrent) _search = SearchAsync(goToMatch: false);
    }

    [RelayCommand]
    private void Open()
    {
        // Look for the selected text, unless it is what the last search selected.
        if (_editor is { Selection: { IsEmpty: false } selection } && selection.Start.Line == selection.End.Line && !IsRegex
            && (Matches is null || FindSelectedMatch(Matches[selection.Side]) is null)
            && selection.End.Column - selection.Start.Column < 200 && _editor.GetSelectedText() is { } text)
        {
            Text = text;
        }

        if (!IsOpen)
        {
            IsOpen = true;
            _search = SearchAsync(goToMatch: false);
        }

        FocusRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Close()
    {
        IsOpen = false;
        _searching?.Cancel();
        Matches = null;
    }

    [RelayCommand]
    private Task FindNextAsync() => StepAsync(1);

    [RelayCommand]
    private Task FindPreviousAsync() => StepAsync(-1);

    partial void OnTextChanged(string value) => _search = SearchAsync(goToMatch: true);

    partial void OnMatchCaseChanged(bool value) => _search = SearchAsync(goToMatch: true);

    partial void OnWholeWordChanged(bool value) => _search = SearchAsync(goToMatch: true);

    partial void OnIsRegexChanged(bool value) => _search = SearchAsync(goToMatch: true);

    private async Task SearchAsync(bool goToMatch)
    {
        _searching?.Cancel();
        _problem = null;
        _searchGoesToMatch = goToMatch;
        if (goToMatch || Text.Length == 0) Matches = null;
        OnPropertyChanged(nameof(Status));
        if (!IsOpen || Text.Length == 0 || _editor is not { Session: var session }) return;

        var searching = _searching = new CancellationTokenSource();
        try
        {
            await Task.Delay(Delay, searching.Token);
            var query = new SearchQuery(Text, MatchCase, WholeWord, IsRegex);
            var matches = new Dictionary<CompareSide, SearchResult>();
            foreach (var side in session.Sides)
            {
                matches[side] = await TextSearch.FindAllAsync(session.GetDocument(side), query, searching.Token);
            }

            if (searching.IsCancellationRequested) return;
            Matches = matches;
            if (goToMatch) GoToMatch(0);
        }
        catch (Exception) when (searching.IsCancellationRequested)
        {
            // The text to find changed again, or the tab was closed.
        }
        catch (ArgumentException)
        {
            _problem = "This is not a valid regular expression";
        }
        catch (RegexMatchTimeoutException)
        {
            _problem = "This expression takes too long";
        }
        catch (IOException e)
        {
            _problem = e.Message;
        }

        OnPropertyChanged(nameof(Status));
    }

    private async Task StepAsync(int direction)
    {
        if (!IsOpen)
        {
            if (Text.Length == 0)
            {
                Open();
                return;
            }

            IsOpen = true;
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
        if (_editor is null || Matches is null || !MatchesAreCurrent) return;
        var side = _editor.Side;
        if (Matches[side].Matches.Count == 0) side = _editor.Session.Sides.FirstOrDefault(other => Matches[other].Matches.Count > 0, side);
        var result = Matches[side];
        int count = result.Matches.Count;
        if (count == 0) return;

        int index = 0;
        if (side == _editor.Side)
        {
            index = result.FindIndex(_editor.Selection.Start);
            if (direction > 0 && FindSelectedMatch(result) is not null) index++;
            if (direction < 0) index--;
            if (index < 0 || index >= count)
            {
                if (direction != 0) showNotice(index < 0 ? "Search continued from the end" : "Search continued from the start");
                index = (index + count) % count;
            }
        }

        var match = result.Matches[index];
        _editor.Select(side, match.Line, match.Start, match.Length);
    }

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
