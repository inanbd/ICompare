using ICompare.Core.Merge;
using ICompare.Core.Text;

namespace ICompare.Core.Folders;

/// <summary>What one version did to an item of the base.</summary>
public enum VersionChange : byte
{
    None,
    Added,
    Changed,
    Deleted,
}

/// <summary>Which version of a file goes to the merged folder. If that version does not have the file, it will not be there.</summary>
public enum FolderMergeChoice : byte
{
    /// <summary>A conflict that is not decided yet.</summary>
    Open,
    Left,
    Right,
    Base,

    /// <summary>A new file with the changes of both sides.</summary>
    Merged,
}

/// <summary>A file or folder that exists in at least one of two versions of a folder and their common base.</summary>
public sealed class FolderMergeItem
{
    // The same item as two comparisons see it: the left version with the base, and the base with the right version.
    // Null if both of the two do not have it.
    private readonly FolderItem? _left;
    private readonly FolderItem? _right;

    internal FolderMergeItem(FolderMergeItem? parent, bool isFolder, FolderItem? left, FolderItem? right) => (Parent, IsFolder, _left, _right) = (parent, isFolder, left, right);

    /// <summary>The folder that contains the item. Null for the merged folders themselves.</summary>
    public FolderMergeItem? Parent { get; }

    public bool IsFolder { get; }

    /// <summary>Folders first, then files, each sorted by name.</summary>
    public IReadOnlyList<FolderMergeItem> Children { get; internal set; } = [];

    /// <summary>The name that the item has in the end. If only one side changed upper and lower case, that counts.</summary>
    public string Name => (GetName(CompareSide.Left), GetName(CompareSide.Base), GetName(CompareSide.Right)) switch
    {
        (null, var basis, var right) => right ?? basis!,
        (var left, var basis, { } right) when left == basis => right,
        var (left, _, _) => left,
    };

    /// <summary>Who changed the item. For a folder this is only about the folder itself, and not about what is in it.</summary>
    public MergeKind Kind { get; internal set; }

    /// <summary>What the left version did. A changed folder contains changes.</summary>
    public VersionChange LeftChange { get; internal set; }

    /// <summary>What the right version did.</summary>
    public VersionChange RightChange { get; internal set; }

    /// <summary>What goes to the merged folder. Means nothing for folders, which are there if anything in them is.</summary>
    public FolderMergeChoice Choice { get; internal set; }

    /// <summary>What was found without asking, or <see cref="FolderMergeChoice.Open"/> for a conflict.</summary>
    public FolderMergeChoice Suggestion { get; internal set; }

    /// <summary>True if the user has to decide about this file.</summary>
    public bool IsOpen => !IsFolder && Problem is null && Choice == FolderMergeChoice.Open;

    /// <summary>Why the item could not be read. Nothing will be done with it then.</summary>
    public string? Problem => _left?.Problem ?? _right?.Problem ?? BothProblem;

    /// <summary>The file with the changes of both sides, or null if there is none.</summary>
    public string? MergedPath { get; internal set; }

    /// <summary>True if the user made the merged file, and not this program by itself.</summary>
    public bool IsMergedByUser { get; internal set; }

    /// <summary>How many files in this folder were changed on any side, or 1 for a changed file.</summary>
    public int ChangeCount { get; private set; }

    /// <summary>How many of them the left version has changed.</summary>
    public int LeftCount { get; private set; }

    /// <summary>How many of them the right version has changed.</summary>
    public int RightCount { get; private set; }

    /// <summary>How many files in this folder the user has to decide about, or already has. Files that were merged without asking do not count.</summary>
    public int ConflictCount { get; private set; }

    /// <summary>How many files in this folder still have to be decided.</summary>
    public int OpenCount { get; private set; }

    /// <summary>How many items in this folder could not be read.</summary>
    public int ProblemCount { get; private set; }

    public bool IsLink => _left?.IsLink == true || _right?.IsLink == true;

    /// <summary>The merged file as this program found it, before the user made another one.</summary>
    internal string? AutomaticPath { get; set; }

    internal FolderItem? LeftPair => _left;

    internal FolderItem? RightPair => _right;

    /// <summary>The two versions as a pair, if that matters.</summary>
    internal FolderItem? BothPair { get; set; }

    /// <summary>Why the two versions could not be compared with each other.</summary>
    private string? BothProblem => IsFolder ? null : BothPair?.Problem;

    /// <summary>The name in a version, or null if it does not have the item.</summary>
    public string? GetName(CompareSide side) => side switch
    {
        CompareSide.Left => _left?.LeftName,
        CompareSide.Right => _right?.RightName,
        _ => _left?.RightName ?? _right?.LeftName,
    };

    public bool Exists(CompareSide side) => GetName(side) is not null;

    public FileDetails GetDetails(CompareSide side) => side switch
    {
        CompareSide.Left => _left?.Left,
        CompareSide.Right => _right?.Right,
        _ => _left?.Right ?? _right?.Left,
    } ?? default;

    /// <summary>The full path in a version, or <see cref="NoFile"/> if the item does not exist there.</summary>
    public string GetPath(CompareSide side) => !Exists(side) ? NoFile.Path : side switch
    {
        CompareSide.Left => _left!.GetPath(CompareSide.Left),
        CompareSide.Right => _right!.GetPath(CompareSide.Right),
        _ => _left?.GetPath(CompareSide.Right) ?? _right!.GetPath(CompareSide.Left),
    };

    /// <summary>The names from the merged folders down to this item.</summary>
    public string GetRelativePath() => Parent is null ? "" : Parent.Parent is null ? Name : $"{Parent.GetRelativePath()}/{Name}";

    /// <summary>True if the item will be in the merged folder.</summary>
    public bool IsInResult => Problem is not null ? true : IsFolder ? Parent is null || Children.Any(child => child.IsInResult) || KeepsFolder : Choice switch
    {
        FolderMergeChoice.Merged => true,
        FolderMergeChoice.Open => true,
        _ => Exists(ChosenSide),
    };

    /// <summary>The version that was chosen.</summary>
    internal CompareSide ChosenSide => Choice switch { FolderMergeChoice.Left => CompareSide.Left, FolderMergeChoice.Right => CompareSide.Right, _ => CompareSide.Base };

    /// <summary>Whether a folder without any file is still wanted: if no side has deleted it, or if it was added like that.</summary>
    private bool KeepsFolder => Exists(CompareSide.Base) ? Exists(CompareSide.Left) && Exists(CompareSide.Right) : Children.Count == 0;

    /// <summary>Everything in a folder, each folder before its contents.</summary>
    public IEnumerable<FolderMergeItem> Enumerate()
    {
        var stack = new Stack<FolderMergeItem>(Children.Reverse());
        while (stack.TryPop(out var item))
        {
            yield return item;
            for (int i = item.Children.Count - 1; i >= 0; i--) stack.Push(item.Children[i]);
        }
    }

    /// <summary>Counts again, after everything in the folder has been counted.</summary>
    internal void Count()
    {
        if (!IsFolder)
        {
            ChangeCount = Kind == MergeKind.Unchanged || Problem is not null ? 0 : 1;
            LeftCount = LeftChange == VersionChange.None ? 0 : ChangeCount;
            RightCount = RightChange == VersionChange.None ? 0 : ChangeCount;
            ConflictCount = Kind == MergeKind.Conflict && Suggestion == FolderMergeChoice.Open && Problem is null ? 1 : 0;
            OpenCount = IsOpen ? 1 : 0;
            ProblemCount = Problem is null ? 0 : 1;
            return;
        }

        (ChangeCount, LeftCount, RightCount, ConflictCount, OpenCount, ProblemCount) = (0, 0, 0, 0, 0, Problem is null ? 0 : 1);
        foreach (var child in Children)
        {
            ChangeCount += child.ChangeCount;
            LeftCount += child.LeftCount;
            RightCount += child.RightCount;
            ConflictCount += child.ConflictCount;
            OpenCount += child.OpenCount;
            ProblemCount += child.ProblemCount;
        }
    }
}
