using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core.Editing;

namespace ICompare.App.ViewModels;

/// <summary>A find bar that lists all matches while the user types, and then steps through them.</summary>
/// <typeparam name="TMatches">What a search finds.</typeparam>
/// <param name="showNotice">Shows a short message to the user.</param>
public abstract partial class LiveSearchViewModel<TMatches>(Action<string> showNotice) : ObservableObject, ISearch, IDisposable
    where TMatches : class
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(150);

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

    /// <summary>True if the box with the new text is shown.</summary>
    [ObservableProperty]
    public partial bool IsReplacing { get; set; }

    /// <summary>True if there is something to replace text in.</summary>
    public virtual bool CanReplace => false;

    /// <summary>What was found, or null as long as that is not known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status))]
    public partial TMatches? Matches { get; private set; }

    ICommand ISearch.Close => CloseCommand;

    ICommand ISearch.FindNext => FindNextCommand;

    ICommand ISearch.FindPrevious => FindPreviousCommand;

    public string Status
    {
        get
        {
            if (!IsOpen || Text.Length == 0 || !HasFiles) return "";
            return _problem ?? (Matches is null ? "Searching…" : Describe(Matches));
        }
    }

    /// <summary>What the user is looking for now.</summary>
    protected SearchQuery Query => new(Text, MatchCase, WholeWord, IsRegex);

    /// <summary>Ends when the list of matches is up to date.</summary>
    protected Task Searching => _search;

    /// <summary>True if there is something to search.</summary>
    protected abstract bool HasFiles { get; }

    /// <summary>The selected text if it is worth searching for, or null.</summary>
    protected virtual string? SelectedText => null;

    /// <summary>False if the matches do not fit any more, because the files or how they are shown changed.</summary>
    protected abstract bool AreCurrent(TMatches matches);

    protected abstract Task<TMatches> FindAllAsync(SearchQuery query, CancellationToken cancellationToken);

    /// <summary>How many matches there are, and which one is selected.</summary>
    protected abstract string Describe(TMatches matches);

    /// <summary>Selects a match.</summary>
    /// <param name="direction">1 for the next match, -1 for the previous, 0 for the first one from the cursor on.</param>
    protected abstract void GoToMatch(TMatches matches, int direction);

    public void Dispose()
    {
        _searching?.Cancel();
        GC.SuppressFinalize(this);
    }

    /// <summary>Must be called when other files are shown.</summary>
    protected void Restart()
    {
        _searching?.Cancel();
        _search = SearchAsync(goToMatch: false);
    }

    /// <summary>Must be called when what can be searched has changed.</summary>
    protected void Refresh()
    {
        if (IsOpen && (Matches is null || !AreCurrent(Matches))) _search = SearchAsync(goToMatch: false);
    }

    /// <summary>Must be called when the cursor moved.</summary>
    protected void UpdateStatus() => OnPropertyChanged(nameof(Status));

    /// <summary>Shows a short message to the user.</summary>
    protected void ShowNotice(string text) => showNotice(text);

    /// <summary>Finds the next place in a list, and goes on at the other end after the last one.</summary>
    protected int Wrap(int index, int count, int direction)
    {
        if (index >= 0 && index < count) return index;
        if (direction != 0) showNotice(index < 0 ? "Search continued from the end" : "Search continued from the start");
        return (index + count) % count;
    }

    [RelayCommand]
    protected void Open()
    {
        if (!IsRegex && SelectedText is { } text) Text = text;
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
        UpdateStatus();
        if (!IsOpen || Text.Length == 0 || !HasFiles) return;

        var searching = _searching = new CancellationTokenSource();
        try
        {
            await Task.Delay(Delay, searching.Token);
            var matches = await FindAllAsync(Query, searching.Token);
            if (searching.IsCancellationRequested) return;
            Matches = matches;
            if (goToMatch && AreCurrent(matches)) GoToMatch(matches, 0);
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

        UpdateStatus();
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
        if (!isAboutToMove && Matches is { } matches && AreCurrent(matches)) GoToMatch(matches, direction);
    }
}
