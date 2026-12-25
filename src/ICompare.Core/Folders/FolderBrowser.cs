namespace ICompare.Core.Folders;

/// <summary>A visible item. The depth is zero for items directly in the compared folders.</summary>
public readonly record struct FolderRow(FolderItem Item, int Depth);

public enum SelectionMode
{
    /// <summary>Select only the given row.</summary>
    Replace,

    /// <summary>Select everything between the last clicked row and the given one.</summary>
    Extend,

    /// <summary>Add the given row to the selection, or take it out.</summary>
    Toggle,
}

/// <summary>
/// What is visible and selected in a folder comparison. It knows nothing about drawing, so all of it can be
/// tested without a window.
/// </summary>
public sealed class FolderBrowser
{
    private static readonly Comparer<string> VersionOrder = Comparer<string>.Create(FileVersion.Compare);

    private readonly HashSet<FolderNode> _expanded = [];
    private readonly HashSet<FolderItem> _selection = [];

    // Rows are made again whenever a folder opens, and sorting a large folder every time would be slow.
    private readonly Dictionary<FolderNode, IReadOnlyList<FolderItem>> _sorted = [];
    private List<FolderRow> _rows = [];
    private List<FolderRow> _previousRows = [];
    private int _anchor;
    private IReadOnlyList<FolderItem>? _selectedItems;
    private int _selectedCount;
    private ItemFilter _filter;
    private FolderSort _sort;

    public FolderBrowser(FolderCompareSession session)
    {
        Session = session;
        Versions = new FileVersions(session);
        session.Changed += (_, change) =>
        {
            if (change == FolderChange.Items)
            {
                _sorted.Clear();
                if (FolderColumns.IsInFiles(_sort.Column)) Versions.RequestAll();
            }

            // Results arrive several times a second, so do not go through all rows if they stay the same.
            if (change == FolderChange.Items || _filter != ItemFilter.All) Rebuild();
            else OnChanged();
        };

        // Rows that go to their places one by one would be hard to follow.
        Versions.Changed += (_, _) =>
        {
            if (!FolderColumns.IsInFiles(_sort.Column) || Versions.IsReading) return;
            _sorted.Clear();
            Rebuild();
        };
        Rebuild();
    }

    /// <summary>What the files say about themselves, for the columns that show it.</summary>
    public FileVersions Versions { get; }

    /// <summary>Raised when the rows, the selection or the current row changed.</summary>
    public event EventHandler? Changed;

    public FolderCompareSession Session { get; }

    public IReadOnlyList<FolderRow> Rows => _rows;

    /// <summary>Changes whenever the rows do.</summary>
    public int Version { get; private set; }

    /// <summary>The row with the keyboard focus. Zero if there are no rows.</summary>
    public int CurrentRow { get; private set; }

    public FolderItem? Current => CurrentRow < _rows.Count ? _rows[CurrentRow].Item : null;

    /// <summary>The side on which items are selected. It is always only one, so that nobody has to guess what will be changed.</summary>
    public CompareSide Side { get; private set; }

    /// <summary>How many items are selected. Rows without an item on the selected side do not count.</summary>
    public int SelectedCount => _selectedCount;

    /// <summary>Which items have a row.</summary>
    public ItemFilter Filter
    {
        get => _filter;
        set
        {
            if (_filter == value) return;
            _filter = value;
            Rebuild();
        }
    }

    /// <summary>False if the filter hides an item. It can still be in a closed folder.</summary>
    public bool IsShown(FolderItem item) => _filter.Shows(item);

    /// <summary>By name at first.</summary>
    public FolderSort Sort
    {
        get => _sort;
        set
        {
            if (_sort == value) return;
            _sort = value;
            _sorted.Clear();
            if (FolderColumns.IsInFiles(value.Column)) Versions.RequestAll();
            Rebuild();
        }
    }

    /// <summary>Sorts by a column, or turns the order around if the rows are already sorted by it.</summary>
    public void SortBy(FolderColumn column, CompareSide side)
    {
        // As in Explorer, the newest and the largest files come first.
        bool isDescending = Sort.IsBy(column, side) ? !Sort.IsDescending : !FolderColumns.IsText(column);
        Sort = new FolderSort(column, side, isDescending);
    }

    public bool IsSelected(FolderItem item, CompareSide side) => side == Side && item.Exists(side) && _selection.Contains(item);

    public bool IsExpanded(FolderItem item) => item is FolderNode folder && _expanded.Contains(folder);

    /// <summary>The selected items in order, without those inside a selected folder. All of them exist on the selected side.</summary>
    public IReadOnlyList<FolderItem> GetSelectedItems() => _selectedItems ??=
        _rows.Where(row => IsSelected(row.Item, Side) && !IsInsideSelection(row.Item)).Select(row => row.Item).ToList();

    public void Select(int row, SelectionMode mode = SelectionMode.Replace) => Select(row, Side, mode);

    /// <summary>Selects a row on one side. A selection on the other side ends with that.</summary>
    public void Select(int row, CompareSide side, SelectionMode mode = SelectionMode.Replace)
    {
        if (side != Side) mode = SelectionMode.Replace;
        Side = side;
        if (_rows.Count == 0) return;
        row = Math.Clamp(row, 0, _rows.Count - 1);
        CurrentRow = row;
        if (mode == SelectionMode.Toggle)
        {
            if (!_selection.Remove(_rows[row].Item)) _selection.Add(_rows[row].Item);
            _anchor = row;
        }
        else
        {
            if (mode == SelectionMode.Replace) _anchor = row;
            _selection.Clear();
            for (int i = Math.Min(_anchor, row); i <= Math.Max(_anchor, row); i++) _selection.Add(_rows[i].Item);
        }

        OnChanged();
    }

    /// <summary>Goes to the same row on a side.</summary>
    public void SelectSide(CompareSide side)
    {
        if (side != Side) Select(CurrentRow, side);
    }

    public void SelectAll()
    {
        foreach (var row in _rows) _selection.Add(row.Item);
        OnChanged();
    }

    public void SetExpanded(FolderNode folder, bool isExpanded)
    {
        if (isExpanded ? _expanded.Add(folder) : _expanded.Remove(folder)) Rebuild();
    }

    /// <summary>Opens or closes folders with all folders in them.</summary>
    public void SetExpandedInside(IEnumerable<FolderItem> items, bool isExpanded)
    {
        foreach (var folder in FolderCompareSession.WithContents(items).OfType<FolderNode>().ToList())
        {
            if (isExpanded) _expanded.Add(folder);
            else _expanded.Remove(folder);
        }

        Rebuild();
    }

    public void ExpandAll()
    {
        foreach (var folder in FolderCompareSession.EnumerateItems(Session.Root).OfType<FolderNode>()) _expanded.Add(folder);
        Rebuild();
    }

    public void CollapseAll()
    {
        // Stay at the same place, which is now inside a closed folder.
        var top = Current;
        while (top?.Parent is { Parent: not null } parent) top = parent;
        _expanded.Clear();
        Rebuild(top);
    }

    /// <summary>Opens the folders that contain differences, level by level, as long as there are not too many rows.</summary>
    public void ExpandDifferences(int maxRows)
    {
        int rows = Session.Root.Children.Count;
        var open = new Queue<FolderNode>([Session.Root]);
        while (open.TryDequeue(out var folder))
        {
            foreach (var child in folder.Children.OfType<FolderNode>())
            {
                if (child.LeftName is null || child.RightName is null || !child.HasDifferences) continue;
                rows += child.Children.Count;
                if (rows > maxRows)
                {
                    Rebuild();
                    return;
                }

                _expanded.Add(child);
                open.Enqueue(child);
            }
        }

        Rebuild();
    }

    /// <summary>Opens the same folders and goes to the same item as in an earlier comparison of the same folders.</summary>
    public void Restore(FolderBrowser previous)
    {
        FolderItem? current = null;
        Side = previous.Side;
        Copy(previous.Session.Root, Session.Root);
        Rebuild(current);

        void Copy(FolderNode from, FolderNode to)
        {
            foreach (var old in from.Children)
            {
                bool isExpanded = previous.IsExpanded(old);
                if (!isExpanded && !ReferenceEquals(old, previous.Current)) continue;
                var match = to.Children.FirstOrDefault(item => item is FolderNode == old is FolderNode && string.Equals(item.Name, old.Name, StringComparison.OrdinalIgnoreCase));
                if (match is null) continue;
                if (ReferenceEquals(old, previous.Current)) current = match;
                if (!isExpanded) continue;
                _expanded.Add((FolderNode)match);
                Copy((FolderNode)old, (FolderNode)match);
            }
        }
    }

    /// <summary>Closes the current folder, or goes to the folder around the current item.</summary>
    public void MoveOut()
    {
        if (Current is FolderNode folder && _expanded.Contains(folder)) SetExpanded(folder, false);
        else if (Current?.Parent is { Parent: not null } parent) Select(FindRow(parent));
    }

    /// <summary>Opens the current folder, or goes to the first item in it.</summary>
    public void MoveIn()
    {
        if (Current is not FolderNode folder) return;
        if (!_expanded.Contains(folder)) SetExpanded(folder, true);
        else if (CurrentRow + 1 < _rows.Count && _rows[CurrentRow + 1].Item.Parent == folder) Select(CurrentRow + 1);
    }

    /// <summary>Selects the next item on this side whose name starts with a text, beginning with the current row.</summary>
    /// <param name="skipCurrent">Look for another match, even if the current row is one.</param>
    public bool GoToName(string start, bool skipCurrent)
    {
        for (int i = skipCurrent ? 1 : 0; i <= _rows.Count; i++)
        {
            int row = (CurrentRow + i) % Math.Max(1, _rows.Count);
            if (row >= _rows.Count || _rows[row].Item.GetName(Side)?.StartsWith(start, StringComparison.CurrentCultureIgnoreCase) != true) continue;
            Select(row);
            return true;
        }

        return false;
    }

    /// <summary>Selects an item, and opens the folders around it. The side stays the same if the item exists there.</summary>
    public void GoTo(FolderItem item)
    {
        if (!item.Exists(Side)) Side = Side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;
        for (var folder = item.Parent; folder?.Parent is not null; folder = folder.Parent) _expanded.Add(folder);
        Rebuild(item);
        Select(FindRow(item));
    }

    /// <summary>Selects an item on a side. Returns false if it is not in the list or does not exist there.</summary>
    public bool GoTo(FolderItem item, CompareSide side)
    {
        if (!item.Exists(side)) return false;
        Side = side;
        GoTo(item);
        return ReferenceEquals(Current, item);
    }

    /// <summary>
    /// The next (1) or previous (-1) item that differs, also in closed folders. A folder that exists only on
    /// one side counts as one difference.
    /// </summary>
    public FolderItem? FindDifference(int direction)
    {
        var item = Current;
        if (item is null) return null;

        // Nothing is selected in the beginning, and then the first item has not been visited yet.
        if (_selection.Count == 0 && direction > 0 && Find(item, direction) is { } first) return first;

        // From inside a one-sided folder, go on from the outermost one.
        for (var folder = item.Parent; folder?.Parent is not null; folder = folder.Parent)
        {
            if (IsOneSided(folder)) item = folder;
        }

        if (direction > 0 && item is FolderNode node && !IsOneSided(node) && FindInside(node, direction) is { } inside) return inside;
        for (; item.Parent is { } parent; item = parent)
        {
            var siblings = GetChildren(parent);
            for (int i = IndexOf(siblings, item) + direction; i >= 0 && i < siblings.Count; i += direction)
            {
                if (Find(siblings[i], direction) is { } found) return found;
            }
        }

        return null;
    }

    private static bool IsOneSided(FolderItem item) => item.LeftName is null || item.RightName is null;

    private static bool IsDifference(ItemStatus status) => status is not (ItemStatus.Same or ItemStatus.Pending or ItemStatus.Ignored);

    private static int IndexOf(IReadOnlyList<FolderItem> items, FolderItem item)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], item)) return i;
        }

        return -1;
    }

    private FolderItem? Find(FolderItem item, int direction)
    {
        if (!IsDifference(item.Status) || !IsShown(item)) return null;
        return item is FolderNode { Problem: null } folder && !IsOneSided(folder) ? FindInside(folder, direction) : item;
    }

    private FolderItem? FindInside(FolderNode folder, int direction)
    {
        var children = GetChildren(folder);
        for (int i = direction > 0 ? 0 : children.Count - 1; i >= 0 && i < children.Count; i += direction)
        {
            if (Find(children[i], direction) is { } found) return found;
        }

        return null;
    }

    /// <summary>What is in a folder, in the order of the rows.</summary>
    private IReadOnlyList<FolderItem> GetChildren(FolderNode folder)
    {
        if (!_sorted.TryGetValue(folder, out var children)) _sorted[folder] = children = SortItems(folder.Children, _sort, Versions);
        return children;
    }

    /// <param name="versions">Null if nobody has asked for the versions of the files.</param>
    private static IReadOnlyList<FolderItem> SortItems(IReadOnlyList<FolderItem> items, FolderSort sort, FileVersions? versions)
    {
        // They are sorted by name already, and that also decides between equal sizes, dates and so on.
        if (sort is { Column: FolderColumn.Name, IsDescending: false }) return items;
        var folders = items.Where(item => item is FolderNode);
        var files = items.Where(item => item is not FolderNode);
        if (sort.Column == FolderColumn.Name) return [.. folders.Reverse(), .. files.Reverse()];
        return sort.Column switch
        {
            FolderColumn.Size => Sort((item, side) => item.GetSize(side)),
            FolderColumn.Modified => Sort((item, side) => item.GetDetails(side).ModifiedTicks),
            FolderColumn.Created => Sort((item, side) => item.GetDetails(side).CreatedTicks),
            FolderColumn.Extension => Sort(FolderColumns.GetExtension, StringComparer.OrdinalIgnoreCase),
            FolderColumn.Attributes => Sort((item, side) => FolderColumns.Describe(item.GetDetails(side).Attributes), StringComparer.Ordinal),
            FolderColumn.Version => Sort((item, side) => GetVersion(item, side).Version, VersionOrder),
            FolderColumn.ProductVersion => Sort((item, side) => GetVersion(item, side).ProductVersion, VersionOrder),
            FolderColumn.Description => Sort((item, side) => GetVersion(item, side).Description, StringComparer.CurrentCultureIgnoreCase),
            _ => Sort((item, side) => GetVersion(item, side).Company, StringComparer.CurrentCultureIgnoreCase),
        };

        FileVersion GetVersion(FolderItem item, CompareSide side) => versions?.Peek(item, side) ?? FileVersion.None;

        IReadOnlyList<FolderItem> Sort<TKey>(Func<FolderItem, CompareSide, TKey> getKey, IComparer<TKey>? comparer = null)
        {
            return [.. SortByKey(folders), .. SortByKey(files)];

            IEnumerable<FolderItem> SortByKey(IEnumerable<FolderItem> group) =>
                sort.IsDescending ? group.OrderByDescending(GetKey, comparer) : group.OrderBy(GetKey, comparer);

            // Items that are missing on this side go where they would be with the size, date and so on of the other side.
            TKey GetKey(FolderItem item) => getKey(item, item.Exists(sort.Side) ? sort.Side : item.Exists(CompareSide.Left) ? CompareSide.Left : CompareSide.Right);
        }
    }

    private bool IsInsideSelection(FolderItem item)
    {
        for (var folder = item.Parent; folder is not null; folder = folder.Parent)
        {
            if (_selection.Contains(folder)) return true;
        }

        return false;
    }

    /// <summary>The first row that is still there of those that came after a row that is gone.</summary>
    private int FindSuccessor(int previousRow)
    {
        if (_previousRows.Count == 0) return 0;
        var rows = new Dictionary<FolderItem, int>(_rows.Count);
        for (int i = 0; i < _rows.Count; i++) rows[_rows[i].Item] = i;
        for (int i = previousRow + 1; i < _previousRows.Count; i++)
        {
            if (rows.TryGetValue(_previousRows[i].Item, out int row)) return row;
        }

        return Math.Max(0, _rows.Count - 1);
    }

    /// <summary>The row of an item, or -1 if it is not visible.</summary>
    public int FindRow(FolderItem item) => _rows.FindIndex(row => ReferenceEquals(row.Item, item));

    private void OnChanged()
    {
        _selectedItems = null;
        _selectedCount = _selection.Count(item => item.Exists(Side));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <param name="current">The item to make current, or null to keep it.</param>
    private void Rebuild(FolderItem? current = null)
    {
        current ??= Current;
        var anchor = _anchor < _rows.Count ? _rows[_anchor].Item : null;
        bool hadSelection = _selection.Count > 0;
        (_rows, _previousRows) = (_previousRows, _rows);
        _rows.Clear();
        Version++;
        int currentRow = -1, anchorRow = -1;

        // Items that are no longer visible must not stay selected, or the user would change them without noticing.
        var visible = new HashSet<FolderItem>();
        var stack = new Stack<FolderRow>();
        Push(Session.Root, 0);
        while (stack.TryPop(out var row))
        {
            if (ReferenceEquals(row.Item, current)) currentRow = _rows.Count;
            if (ReferenceEquals(row.Item, anchor)) anchorRow = _rows.Count;
            if (_selection.Contains(row.Item)) visible.Add(row.Item);
            _rows.Add(row);
            if (row.Item is FolderNode folder && _expanded.Contains(folder)) Push(folder, row.Depth + 1);
        }

        _selection.IntersectWith(visible);
        CurrentRow = currentRow >= 0 ? currentRow : FindSuccessor(CurrentRow);
        _anchor = anchorRow >= 0 ? anchorRow : CurrentRow;

        // After the selected items are gone, go on with what took their place.
        if (hadSelection && _selection.Count == 0 && _rows.Count > 0) _selection.Add(_rows[CurrentRow].Item);
        OnChanged();

        void Push(FolderNode folder, int depth)
        {
            var children = GetChildren(folder);
            for (int i = children.Count - 1; i >= 0; i--)
            {
                var child = children[i];
                if (IsShown(child)) stack.Push(new FolderRow(child, depth));
            }
        }
    }

    /// <summary>The rows there would be if all folders were open.</summary>
    /// <param name="versions">What is known about the files, if they can be sorted by it.</param>
    public static IReadOnlyList<FolderRow> List(FolderCompareSession session, ItemFilter filter, FolderSort sort, FileVersions? versions = null)
    {
        var rows = new List<FolderRow>();
        var stack = new Stack<FolderRow>();
        Push(session.Root, 0);
        while (stack.TryPop(out var row))
        {
            rows.Add(row);
            if (row.Item is FolderNode folder) Push(folder, row.Depth + 1);
        }

        return rows;

        void Push(FolderNode folder, int depth)
        {
            var children = SortItems(folder.Children, sort, versions);
            for (int i = children.Count - 1; i >= 0; i--)
            {
                if (filter.Shows(children[i])) stack.Push(new FolderRow(children[i], depth));
            }
        }
    }
}
