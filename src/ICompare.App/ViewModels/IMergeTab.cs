using ICompare.Core;
using ICompare.Core.Folders;

namespace ICompare.App.ViewModels;

/// <summary>A tab that brings together two versions of a file or folder.</summary>
public interface IMergeTab
{
    /// <summary>What both sides started from. Empty if there is none.</summary>
    string BasePath { get; set; }

    /// <summary>Where the result goes. Empty if the user will be asked for it.</summary>
    string OutputPath { get; set; }

    /// <summary>True once the result was saved in this place, or anywhere if the path is empty, with every conflict decided.</summary>
    bool IsMerged(string path);
}

/// <summary>A file of a folder merge that is merged line by line in a tab of its own. The result goes back to the folder merge.</summary>
/// <param name="Output">A temporary file.</param>
public sealed record FolderMergePart(FolderMergeViewModel Owner, FolderMergeItem Item, string Output)
{
    /// <summary>False if the folder merge has been closed.</summary>
    public bool IsWanted => Owner.Browser is not null;

    /// <summary>The path of a version, or empty if it does not have the file.</summary>
    public string GetPath(CompareSide side) => Item.Exists(side) ? Item.GetPath(side) : "";

    /// <summary>True if this is about the same versions of the same file.</summary>
    public bool IsSame(FolderMergePart other) => Owner == other.Owner && Owner.Browser?.Session.FindSame(Item) == other.Item;

    /// <summary>Hands over the result once it was saved. Returns false if the versions have been changed since then.</summary>
    public bool Return() => Owner.TakeMerged(Item, Output);
}
