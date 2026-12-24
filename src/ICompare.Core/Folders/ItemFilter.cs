namespace ICompare.Core.Folders;

/// <summary>Which items a list shows. Folders are there if they contain such items.</summary>
public enum ItemFilter
{
    All,

    /// <summary>Everything that is not the same. What is not compared yet does not count.</summary>
    Differences,

    /// <summary>Files that are on both sides with different contents.</summary>
    Changed,
    OneSided,
    LeftNewer,
    LeftOnly,

    /// <summary>What the right side does not have, or only in an older version.</summary>
    LeftNewerOrOnly,
    RightNewer,
    RightOnly,
    RightNewerOrOnly,
    Same,
}

internal static class ItemFilters
{
    /// <summary>True if a list with this filter shows an item.</summary>
    public static bool Shows(this ItemFilter filter, FolderItem item)
    {
        if (filter == ItemFilter.All) return true;

        // The status of a folder on both sides only says that something in it is different, but not what.
        if (filter == ItemFilter.Differences || item is not FolderNode { LeftName: not null, RightName: not null } folder) return filter.Shows(item.Status);
        if (filter.Shows(folder.Status) && folder.Status == ItemStatus.Same) return true;
        for (var status = ItemStatus.Pending; status <= ItemStatus.Ignored; status++)
        {
            if (filter.Shows(status) && folder.GetCount(status) > 0) return true;
        }

        return false;
    }

    private static bool Shows(this ItemFilter filter, ItemStatus status) => filter switch
    {
        ItemFilter.All => true,
        ItemFilter.Differences => status is not (ItemStatus.Same or ItemStatus.Pending or ItemStatus.Ignored),
        ItemFilter.Changed => status is ItemStatus.Different or ItemStatus.LeftNewer or ItemStatus.RightNewer,
        ItemFilter.OneSided => status is ItemStatus.LeftOnly or ItemStatus.RightOnly,
        ItemFilter.LeftNewer => status == ItemStatus.LeftNewer,
        ItemFilter.LeftOnly => status == ItemStatus.LeftOnly,
        ItemFilter.LeftNewerOrOnly => status is ItemStatus.LeftNewer or ItemStatus.LeftOnly,
        ItemFilter.RightNewer => status == ItemStatus.RightNewer,
        ItemFilter.RightOnly => status == ItemStatus.RightOnly,
        ItemFilter.RightNewerOrOnly => status is ItemStatus.RightNewer or ItemStatus.RightOnly,
        _ => status == ItemStatus.Same,
    };
}
