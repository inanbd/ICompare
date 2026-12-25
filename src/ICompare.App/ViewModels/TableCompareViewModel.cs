using System.Collections.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.App.Reports;
using ICompare.Core;
using ICompare.Core.Reports;
using ICompare.Core.Tables;

namespace ICompare.App.ViewModels;

/// <summary>One tab that compares two CSV or Excel files cell by cell. It only shows them; the files are never changed.</summary>
public sealed partial class TableCompareViewModel : RowTabViewModel
{
    /// <summary>What the user wants. Can be ahead of the session while that compares again.</summary>
    private TableOptions _options = new();
    private TableRow? _current;

    public TableCompareViewModel(IDialogs dialogs, ITabs tabs)
        : base(dialogs, tabs) => Search = new TableSearchViewModel(ShowNotice);

    /// <summary>The open tables. Null until there are some.</summary>
    [ObservableProperty]
    public partial TableCompareSession? Session { get; private set; }

    public TableSearchViewModel Search { get; }

    public override TabKind Kind => TabKind.Table;

    public override bool HasSession => Session is not null;

    public string LeftFormat => DescribeFormat(CompareSide.Left);

    public string RightFormat => DescribeFormat(CompareSide.Right);

    /// <summary>The sheets to choose from. Empty if there is no choice.</summary>
    public IReadOnlyList<string> LeftSheets => GetSheets(CompareSide.Left);

    public IReadOnlyList<string> RightSheets => GetSheets(CompareSide.Right);

    public string? LeftSheet
    {
        get => Session?.Left.Sheet;
        set
        {
            // The lists are empty for a moment when they change.
            if (value is null || Session is not { } session || value == session.Left.Sheet) return;
            string other = session.Right.Sheets.FirstOrDefault(sheet => sheet.Equals(value, StringComparison.OrdinalIgnoreCase), session.Right.Sheet);
            ShowSheets(value, other);
        }
    }

    public string? RightSheet
    {
        get => Session?.Right.Sheet;
        set
        {
            if (value is not null && Session is { } session && value != session.Right.Sheet) ShowSheets(session.Left.Sheet, value);
        }
    }

    /// <summary>The ways to find out which rows belong together: in order, or by one of the columns.</summary>
    public IReadOnlyList<string> Matchings
    {
        get
        {
            var keys = GetNames(column => column.IsKey);
            return
            [
                "Match rows in order",
                .. SharedColumns.Select(column => $"Match rows by {column.Name}"),
                .. keys.Length > 1 ? [$"Match rows by {string.Join(", ", keys)}"] : (string[])[],
            ];
        }
    }

    public int Matching
    {
        get
        {
            var keys = GetNames(column => column.IsKey);
            return keys.Length switch
            {
                0 => 0,
                1 => 1 + SharedColumns.TakeWhile(column => !column.IsKey).Count(),
                _ => 1 + SharedColumns.Count(),
            };
        }
        set
        {
            // The last entry is there only if several columns were chosen in the menu, and stands for them.
            var columns = SharedColumns.ToList();
            if (value < 0 || value > columns.Count || value == Matching) return;
            Change(_options with { Keys = value == 0 ? [] : [columns[value - 1].Name] });
        }
    }

    /// <summary>True if the first row has the names of the columns.</summary>
    public bool HasNames
    {
        get => _options.HasNames ?? Session?.Diff.HasNames ?? true;
        set => Change(_options with { HasNames = value });
    }

    public bool IgnoreCase
    {
        get => _options.IgnoreCase;
        set => Change(_options with { IgnoreCase = value });
    }

    public bool ComparesNumbersByValue
    {
        get => _options.ComparesNumbersByValue;
        set => Change(_options with { ComparesNumbersByValue = value });
    }

    /// <summary>True if rows are matched by the column with the cursor.</summary>
    public bool IsKey => Column?.IsKey == true;

    /// <summary>True if differences in the column with the cursor do not count.</summary>
    public bool IsIgnored => Column?.IsIgnored == true;

    /// <summary>All text of the current cell, which can be longer than what fits into the table.</summary>
    public string LeftValue => _current?.Left[Session!.Column] ?? "";

    public string RightValue => _current?.Right[Session!.Column] ?? "";

    public override string SummaryText
    {
        get
        {
            if (Session is null) return "";
            if (!Session.HasFile(CompareSide.Left)) return "The file exists only on the right";
            if (!Session.HasFile(CompareSide.Right)) return "The file exists only on the left";
            var diff = Session.Diff;
            var parts = new List<string>();
            if (diff.ChangedCount > 0) parts.Add(diff.ChangedCount == 1 ? "1 row changed" : $"{diff.ChangedCount:N0} rows changed");
            if (diff.LeftOnlyCount > 0) parts.Add($"{diff.LeftOnlyCount:N0} only on the left");
            if (diff.RightOnlyCount > 0) parts.Add($"{diff.RightOnlyCount:N0} only on the right");
            string text = parts.Count > 0 ? string.Join(", ", parts) : "No differences";
            return text + DescribeColumns(column => column.Right < 0, "left") + DescribeColumns(column => column.Left < 0, "right");

            string DescribeColumns(Func<TableColumn, bool> condition, string side) => GetNames(condition) switch
            {
                [] => "",
                [var name] => $"; column {name} is only on the {side}",
                var names => $"; {names.Length:N0} columns are only on the {side}",
            };
        }
    }

    public override string PositionText
    {
        get
        {
            if (_current is null || Column is null) return "";
            string text = $"Row {Describe(_current.LeftRow)} | {Describe(_current.RightRow)}   Column {Column.Name}";
            int hunk = Session!.Rows[Session.CurrentRow].Hunk;
            return hunk < 0 ? text : $"Difference {hunk + 1:N0} of {Session.Rows.HunkCount:N0}   {text}";

            static string Describe(int row) => row < 0 ? "–" : $"{row + 1:N0}";
        }
    }

    private TableColumn? Column => Session is { } session && session.Column < session.Diff.Columns.Length ? session.Diff.Columns[session.Column] : null;

    private IEnumerable<TableColumn> SharedColumns => Session?.Diff.Columns.Where(column => column is { Left: >= 0, Right: >= 0 }) ?? [];

    public override void Dispose()
    {
        base.Dispose();
        Search.Dispose();
        Session?.Dispose();
    }

    protected override Task OpenAsync(string left, string right)
    {
        // Comparing the same files again keeps everything, also after swapping them.
        var (oldLeft, oldRight) = (Session?.Left, Session?.Right);
        bool areSwapped = oldLeft?.Path == right && oldRight?.Path == left;
        if (areSwapped && left != right) return LoadAsync(left, right, oldRight!.Sheet, oldLeft!.Sheet, _options);
        if (oldLeft?.Path == left && oldRight?.Path == right) return LoadAsync(left, right, oldLeft.Sheet, oldRight.Sheet, _options);

        // The names of columns mean nothing in other files.
        return LoadAsync(left, right, null, null, _options with { HasNames = null, Keys = [], Ignored = [] });
    }

    private async void ShowSheets(string left, string right)
    {
        // The drop-down list that this comes from must not disappear before it is closed.
        await Task.Yield();
        if (Session is { } session) await LoadAsync(session.Left.Path, session.Right.Path, left, right, _options with { HasNames = null });
        OnPropertyChanged(nameof(LeftSheet));
        OnPropertyChanged(nameof(RightSheet));
    }

    private async Task LoadAsync(string left, string right, string? leftSheet, string? rightSheet, TableOptions options)
    {
        string? problem = null;
        bool isDone = await RunAsync(async (progress, cancellationToken) =>
        {
            TableCompareSession session;
            try
            {
                session = await TableCompareSession.OpenAsync(left, right, options, leftSheet, rightSheet, progress, cancellationToken);
            }
            catch (NotSupportedException e)
            {
                problem = e.Message;
                return;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                session.Dispose();
                return;
            }

            var old = Session;
            _options = options;
            bool isSameTable = old is not null && IsSame(old.Left, session.Left) && IsSame(old.Right, session.Right);
            if (isSameTable) session.MoveTo(old!.Side, old.Pair, old.Column);
            else if (session.Rows.HunkCount > 0) GoToHunk(session, 0);
            session.SetShowsOnlyDifferences(ShowOnlyDifferences);
            session.Moved += (_, _) => OnMoved();
            LeftPath = session.Left.Path;
            RightPath = session.Right.Path;
            _current = null;
            Session = session;
            Search.Attach(session);
            old?.Dispose();
            OnOpened();
            OnCompared();
        });
        if (problem is not null) await ReplaceAsync(problem);
        else if (isDone) Recompare();

        static bool IsSame(Table old, Table current) => (old.Path, old.Sheet) == (current.Path, current.Sheet);
    }

    protected override ReportDraft CreateReport(bool showsAll)
    {
        var session = Session!;
        var keys = GetNames(column => column.IsKey);
        var notes = new List<string> { keys.Length == 0 ? "Rows are matched in order." : $"Rows are matched by {string.Join(", ", keys)}." };
        if (GetNames(column => column.IsIgnored) is { Length: > 0 } ignored) notes.Add($"Not compared: {string.Join(", ", ignored)}.");
        if (session.Options.IgnoreCase) notes.Add("Upper and lower case are the same.");
        if (session.Options.ComparesNumbersByValue) notes.Add("Numbers are the same if their values are.");
        if (!showsAll) notes.Add("Equal rows are left out.");
        return CreateDraft("Comparison of two tables", notes, Describe, _ => [ReportTables.Create(session, showsAll)]);

        FileFacts Describe(CompareSide side)
        {
            var table = side == CompareSide.Left ? session.Left : session.Right;
            return new FileFacts(table.Path, table.Stamp, DescribeFormat(side), table.Sheet.Length > 0 ? [$"Sheet “{table.Sheet}”"] : []);
        }
    }

    private void Change(TableOptions options)
    {
        _options = options;
        OnOptionsChanged();
        if (!IsBusy) Recompare();
    }

    /// <summary>Compares again until the result is what the user wants, who can change the options meanwhile.</summary>
    private async void Recompare()
    {
        while (Session is { } session && _options != session.Options)
        {
            var options = _options;
            bool isDone = await RunAsync(async (progress, cancellationToken) =>
            {
                _current = null;
                await session.CompareAsync(options, progress, cancellationToken);
            });
            if (!isDone) _options = session.Options;
            if (session == Session) OnCompared();
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next() => GoToHunk(Session!, Session!.Rows.FindHunkAfter(Session.CurrentRow));

    private bool CanGoNext() => !IsBusy && Session is not null && Session.Rows.FindHunkAfter(Session.CurrentRow) >= 0;

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private void Previous() => GoToHunk(Session!, Session!.Rows.FindHunkBefore(Session.CurrentRow));

    private bool CanGoPrevious() => !IsBusy && Session is not null && Session.Rows.FindHunkBefore(Session.CurrentRow) >= 0;

    /// <summary>Goes to the first changed cell of a difference, on the other side if this one has no row there.</summary>
    private static void GoToHunk(TableCompareSession session, int hunk)
    {
        var row = session.GetRow(session.Rows.GetHunkRow(hunk));
        var side = row.GetRow(session.Side) >= 0 ? session.Side : session.Side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;
        int column = Array.IndexOf(row.IsDifferent, true);
        session.MoveTo(side, row.Pair, column < 0 ? session.Column : column);
    }

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private void CopyCell() => Copy(_current?.GetCells(Session!.Side)[Session.Column]);

    /// <summary>Copies the current row in a form that Excel can paste.</summary>
    [RelayCommand(CanExecute = nameof(CanCopy))]
    private void CopyRow() => Copy(_current?.GetRow(Session!.Side) >= 0
        ? string.Join('\t', _current!.GetCells(Session!.Side).OfType<string>().Select(Quote))
        : null);

    private bool CanCopy() => HasSession;

    private void Copy(string? text)
    {
        if (text is { Length: > 0 }) Dialogs.SetClipboardText(text);
    }

    private static string Quote(string cell) => cell.AsSpan().IndexOfAny("\"\t\r\n") < 0 ? cell : $"\"{cell.Replace("\"", "\"\"")}\"";

    /// <summary>Matches rows by the column with the cursor too, or no longer.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleKey))]
    private void ToggleKey() => Change(_options with { Keys = Toggle(GetNames(column => column.IsKey)) });

    private bool CanToggleKey() => Column is { Left: >= 0, Right: >= 0 };

    [RelayCommand(CanExecute = nameof(CanToggleKey))]
    private void ToggleIgnored() => Change(_options with { Ignored = Toggle(GetNames(column => column.IsIgnored)) });

    private ImmutableArray<string> Toggle(string[] names) => names.Contains(Column!.Name) ? [.. names.Except([Column.Name])] : [.. names, Column.Name];

    /// <summary>Shows all rows again, starting from some that are hidden.</summary>
    public void ShowHiddenRows(int pair)
    {
        ShowOnlyDifferences = false;
        Session?.MoveTo(Session.Side, pair, Session.Column);
    }

    protected override bool IsChangedOnDisk() => Session!.IsChangedOnDisk(CompareSide.Left) || Session.IsChangedOnDisk(CompareSide.Right);

    protected override void OnShowOnlyDifferencesChanged() => Session?.SetShowsOnlyDifferences(ShowOnlyDifferences);

    protected override void UpdateCommands()
    {
        base.UpdateCommands();
        foreach (var command in new IRelayCommand[] { NextCommand, PreviousCommand, CopyCellCommand, CopyRowCommand, ToggleKeyCommand, ToggleIgnoredCommand })
            command.NotifyCanExecuteChanged();
    }

    /// <summary>Must be called when there is a new result.</summary>
    private void OnCompared()
    {
        Notify(nameof(HasSession), nameof(LeftFormat), nameof(RightFormat), nameof(LeftSheets), nameof(RightSheets), nameof(LeftSheet), nameof(RightSheet));
        Notify(nameof(SummaryText), nameof(Matchings));
        OnOptionsChanged();
        OnMoved();
    }

    private void OnOptionsChanged() => Notify(nameof(Matching), nameof(HasNames), nameof(IgnoreCase), nameof(ComparesNumbersByValue));

    private void OnMoved()
    {
        _current = Session is { Diff.PairCount: > 0 } session ? session.GetPair(session.Pair) : null;
        Notify(nameof(PositionText), nameof(LeftValue), nameof(RightValue), nameof(IsKey), nameof(IsIgnored));
        UpdateCommands();
    }

    private void Notify(params ReadOnlySpan<string> properties)
    {
        foreach (string property in properties) OnPropertyChanged(property);
    }

    private string[] GetNames(Func<TableColumn, bool> condition) => Session is null ? [] : [.. Session.Diff.Columns.Where(condition).Select(column => column.Name)];

    private IReadOnlyList<string> GetSheets(CompareSide side) => Session?.GetTable(side).Sheets is { Count: > 1 } sheets ? sheets : [];

    private string DescribeFormat(CompareSide side)
    {
        if (Session?.HasFile(side) != true) return "";
        var table = Session.GetTable(side);
        int count = table.RowCount - (Session.Diff.HasNames && table.RowCount > 0 ? 1 : 0);
        return $"{table.Description}  {(count == 1 ? "1 row" : $"{count:N0} rows")}";
    }
}
