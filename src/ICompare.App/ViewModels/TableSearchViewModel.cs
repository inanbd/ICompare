using ICompare.Core.Editing;
using ICompare.Core.Tables;

namespace ICompare.App.ViewModels;

/// <summary>The find bar of a tab with tables. It finds cells on both sides.</summary>
/// <param name="showNotice">Shows a short message to the user.</param>
public sealed class TableSearchViewModel(Action<string> showNotice) : LiveSearchViewModel<TableMatches>(showNotice)
{
    private TableCompareSession? _session;

    protected override bool HasFiles => _session is not null;

    private TableMatch Current => new(_session!.Pair, _session.Side, _session.Column);

    /// <summary>Searches other tables from now on.</summary>
    public void Attach(TableCompareSession session)
    {
        if (_session is not null)
        {
            _session.Moved -= OnMoved;
            _session.RowsChanged -= OnRowsChanged;
        }

        _session = session;
        session.Moved += OnMoved;
        session.RowsChanged += OnRowsChanged;
        Restart();
    }

    protected override bool AreCurrent(TableMatches matches) => matches.Diff == _session!.Diff;

    protected override Task<TableMatches> FindAllAsync(SearchQuery query, CancellationToken cancellationToken) => _session!.FindAllAsync(query, cancellationToken);

    protected override string Describe(TableMatches matches)
    {
        if (matches.Count == 0) return "No matches";
        string count = $"{matches.Count:N0}{(matches.IsComplete ? "" : "+")} {(matches.Count == 1 ? "cell" : "cells")}";
        int index = AreCurrent(matches) ? matches.IndexOf(Current) : -1;
        return index >= 0 ? $"{index + 1:N0} of {count}" : count;
    }

    protected override void GoToMatch(TableMatches matches, int direction)
    {
        if (matches.Count == 0) return;
        int index = matches.IndexOf(Current);
        bool isMatch = index >= 0;
        if (!isMatch) index = ~index;
        if (direction > 0 && isMatch) index++;
        if (direction < 0) index--;
        var match = matches[Wrap(index, matches.Count, direction)];
        _session!.MoveTo(match.Side, match.Pair, match.Column);
    }

    private void OnMoved(object? sender, EventArgs e) => UpdateStatus();

    private void OnRowsChanged(object? sender, EventArgs e) => Refresh();
}
