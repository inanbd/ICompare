namespace ICompare.Core.Folders;

/// <summary>Which items the list of a folder merge shows. Folders are there if they contain such items.</summary>
public enum FolderMergeFilter
{
    /// <summary>What any side has changed.</summary>
    Changes,

    /// <summary>What the user has to decide, or already has.</summary>
    Conflicts,
    All,
}

/// <summary>What is visible of a folder merge. What could not be read is always there.</summary>
public sealed class FolderMergeBrowser(FolderMergeSession session)
{
    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);

    public FolderMergeSession Session => session;

    public FolderMergeFilter Filter { get; set; }

    /// <summary>True if an item has a row, as soon as the folders around it are open.</summary>
    public bool Shows(FolderMergeItem item) => Filter switch
    {
        FolderMergeFilter.All => true,
        FolderMergeFilter.Conflicts => item.ConflictCount + item.ProblemCount > 0,
        _ => item.ChangeCount + item.ProblemCount > 0 || item.LeftChange != VersionChange.None || item.RightChange != VersionChange.None,
    };

    /// <summary>True if there is something to see in a folder.</summary>
    public bool CanExpand(FolderMergeItem item) => item.Children.Any(Shows);

    public bool IsExpanded(FolderMergeItem folder) => _expanded.Contains(folder.GetRelativePath());

    public void SetExpanded(FolderMergeItem folder, bool isExpanded)
    {
        if (isExpanded) _expanded.Add(folder.GetRelativePath());
        else _expanded.Remove(folder.GetRelativePath());
    }

    /// <summary>Opens the folders around an item.</summary>
    /// <returns>True if one of them was closed.</returns>
    public bool Reveal(FolderMergeItem item)
    {
        bool isNew = false;
        for (var folder = item.Parent; folder?.Parent is not null; folder = folder.Parent) isNew |= _expanded.Add(folder.GetRelativePath());
        return isNew;
    }

    /// <summary>Opens all folders with something to see, as long as the list does not get too long.</summary>
    /// <param name="maxRows">How many rows are fine.</param>
    public void ExpandAll(int maxRows = int.MaxValue)
    {
        _expanded.Clear();
        foreach (var folder in session.Root.Enumerate().Where(item => item.IsFolder && Shows(item)))
        {
            maxRows -= folder.Children.Count(Shows);
            if (maxRows < 0) return;
            _expanded.Add(folder.GetRelativePath());
        }
    }

    public void CollapseAll() => _expanded.Clear();

    /// <summary>Opens the same folders as in an earlier merge.</summary>
    public void Restore(FolderMergeBrowser old) => _expanded.UnionWith(old._expanded);

    /// <summary>The rows below a folder as far as it is open, with how deep they are in it. Zero is directly in it.</summary>
    public IEnumerable<(FolderMergeItem Item, int Depth)> GetRows(FolderMergeItem folder)
    {
        foreach (var item in folder.Children.Where(Shows))
        {
            yield return (item, 0);
            if (!item.IsFolder || !IsExpanded(item)) continue;
            foreach (var (child, depth) in GetRows(item)) yield return (child, depth + 1);
        }
    }
}
