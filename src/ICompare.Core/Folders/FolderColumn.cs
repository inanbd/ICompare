namespace ICompare.Core.Folders;

/// <summary>What the list of a folder comparison can show about every item, in the order of its columns.</summary>
public enum FolderColumn
{
    Name,
    Extension,
    Size,
    Modified,
    Created,
    Attributes,

    /// <summary>The version of a program or library. This one and the following are written in the files themselves.</summary>
    Version,
    ProductVersion,
    Description,
    Company,
}

/// <summary>The order of the rows in a folder. Folders always come before files.</summary>
/// <param name="Side">Whose sizes, dates and so on count. Names are the same on both sides.</param>
public readonly record struct FolderSort(FolderColumn Column, CompareSide Side, bool IsDescending)
{
    /// <summary>True if the rows are in the order of this column.</summary>
    public bool IsBy(FolderColumn column, CompareSide side) => column == Column && (column == FolderColumn.Name || side == Side);
}

public static class FolderColumns
{
    /// <summary>What is next to the names until the user chooses something else.</summary>
    public static IReadOnlyList<FolderColumn> Usual { get; } = [FolderColumn.Size, FolderColumn.Modified, FolderColumn.Version];

    /// <summary>True if a column shows something that is only known after a look into the files.</summary>
    public static bool IsInFiles(FolderColumn column) => column >= FolderColumn.Version;

    /// <summary>True if there is no better order than the one of the alphabet, which starts with A.</summary>
    internal static bool IsText(FolderColumn column) =>
        column is FolderColumn.Name or FolderColumn.Extension or FolderColumn.Attributes or FolderColumn.Description or FolderColumn.Company;

    /// <summary>The columns that can be shown, in their usual order. Names are always there and not in this list.</summary>
    internal static IReadOnlyList<FolderColumn> Clean(IEnumerable<FolderColumn>? columns) =>
        columns is null ? Usual : [.. columns.Where(column => column != FolderColumn.Name && Enum.IsDefined(column)).Distinct().Order()];

    /// <summary>The end of a name without the dot, for example "dll". Folders have none.</summary>
    public static string GetExtension(FolderItem item, CompareSide side) =>
        item is FolderNode ? "" : Path.GetExtension(item.GetName(side) ?? item.Name).TrimStart('.');

    /// <summary>The letters that Explorer shows for the attributes of a file, like "RHA".</summary>
    public static string Describe(FileAttributes attributes)
    {
        ReadOnlySpan<(FileAttributes Flag, char Letter)> letters =
        [
            (FileAttributes.ReadOnly, 'R'), (FileAttributes.Hidden, 'H'), (FileAttributes.System, 'S'), (FileAttributes.Archive, 'A'),
            (FileAttributes.Compressed, 'C'), (FileAttributes.Encrypted, 'E'), (FileAttributes.Offline, 'O'),
        ];
        string text = "";
        foreach (var (flag, letter) in letters)
        {
            if (attributes.HasFlag(flag)) text += letter;
        }

        return text;
    }
}
