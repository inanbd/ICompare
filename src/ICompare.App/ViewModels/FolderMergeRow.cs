using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.Core;
using ICompare.Core.Folders;
using ICompare.Core.Merge;

namespace ICompare.App.ViewModels;

/// <summary>One line in the list of a folder merge.</summary>
/// <param name="depth">How many folders the item is in, apart from the merged ones.</param>
public sealed class FolderMergeRow(FolderMergeItem item, int depth, FolderMergeBrowser browser) : ObservableObject
{
    private const double IndentWidth = 18;

    private static readonly (CompareSide Side, string Name)[] Sides = [(CompareSide.Left, "Left"), (CompareSide.Base, "Base"), (CompareSide.Right, "Right")];

    public FolderMergeItem Item => item;

    public double Indent => depth * IndentWidth;

    public string Name => item.Name;

    public bool IsFolder => item.IsFolder;

    public bool CanExpand => item.IsFolder && browser.CanExpand(item);

    public bool IsExpanded => item.IsFolder && browser.IsExpanded(item);

    /// <summary>What the left version did. Empty if nothing.</summary>
    public string Left => Describe(CompareSide.Left, item.LeftChange, item.LeftCount);

    public string Base => !item.Exists(CompareSide.Base) ? "–" : item.IsFolder ? "" : Format(item.GetDetails(CompareSide.Base).ModifiedUtc);

    public string Right => Describe(CompareSide.Right, item.RightChange, item.RightCount);

    /// <summary>What is in the merged folder.</summary>
    public string Result
    {
        get
        {
            if (item.Problem is not null) return "Could not be read";
            if (item.IsFolder) return item.OpenCount > 0 ? $"{item.OpenCount:N0} to decide" : item.IsInResult ? "" : "Not there";
            if (item.Kind == MergeKind.Unchanged) return "";
            if (item.Choice == FolderMergeChoice.Open) return "Decide";
            if (item.Choice == FolderMergeChoice.Merged) return item.IsMergedByUser ? "Merged by you" : "Merged";
            if (!item.IsInResult) return item.Exists(CompareSide.Base) ? "Deleted" : "Not there";
            return item.Kind == MergeKind.Both && item.Choice != FolderMergeChoice.Base ? "Same on both sides" : $"{item.Choice} version";
        }
    }

    /// <summary>Whether the result was found without asking. Null if there is nothing to say about it.</summary>
    public MergeState? State =>
        item.OpenCount > 0 || item.Problem is not null ? MergeState.Open
        : item.IsFolder || item.Kind == MergeKind.Unchanged ? null
        : item.Choice != item.Suggestion || item.IsMergedByUser ? MergeState.Decided
        : MergeState.Automatic;

    /// <summary>The size and date of all versions.</summary>
    public string Details => item.Problem ?? (item.IsFolder
        ? string.Join("\n", Sides.Where(side => item.Exists(side.Side)).Select(side => $"{side.Name}: {item.GetPath(side.Side)}"))
        : string.Join("\n", Sides.Select(side => $"{side.Name}: {(item.Exists(side.Side) ? Describe(item.GetDetails(side.Side)) : "does not have this file")}")));

    /// <summary>Everything that the list shows may have changed.</summary>
    public void Refresh() => OnPropertyChanged(string.Empty);

    /// <summary>What happened to the item, in a sentence for the status bar.</summary>
    public string Describe()
    {
        if (item.Problem is { } problem) return problem;
        if (item.IsFolder)
        {
            return item.ChangeCount == 0 ? "Nothing in this folder was changed"
                : $"{FolderTexts.Count(item.ChangeCount, "changed file")}, {(item.ConflictCount == 0 ? "no conflicts" : FolderTexts.Count(item.ConflictCount, "conflict"))}";
        }

        return item.Kind switch
        {
            MergeKind.Unchanged => "The same in all versions",
            MergeKind.Left => $"Only the left version has {Name(item.LeftChange)} this file",
            MergeKind.Right => $"Only the right version has {Name(item.RightChange)} this file",
            MergeKind.Both when item.LeftChange == VersionChange.Deleted => "Both versions have deleted this file",
            MergeKind.Both => $"Both versions have {Name(item.LeftChange)} this file in the same way",
            _ when item.Suggestion == FolderMergeChoice.Merged => "Both versions have changed this file in different places, so both changes fit together",
            _ when item.LeftChange == item.RightChange => $"Both versions have {Name(item.LeftChange)} this file, each in another way",
            _ => $"The left version has {Name(item.LeftChange)} this file, and the right one has {Name(item.RightChange)} it",
        };

        static string Name(VersionChange change) => change.ToString().ToLowerInvariant();
    }

    /// <summary>For screen readers.</summary>
    public override string ToString() =>
        string.Join(", ", new[] { item.Name, Left.Length > 0 ? $"left: {Left}" : "", Right.Length > 0 ? $"right: {Right}" : "", Result.Length > 0 ? $"result: {Result}" : "" }.Where(text => text.Length > 0));

    private string Describe(CompareSide side, VersionChange change, int count)
    {
        string what = change switch { VersionChange.Added => "New", VersionChange.Deleted => "Deleted", VersionChange.Changed when !item.IsFolder => "Changed", _ => "" };
        string more = item.IsFolder ? count == 0 ? "" : what.Length > 0 ? FolderTexts.Count(count, "file") : $"{FolderTexts.Count(count, "change")}"
            : change is VersionChange.None or VersionChange.Deleted ? "" : Format(item.GetDetails(side).ModifiedUtc);
        return string.Join(", ", new[] { what, more }.Where(text => text.Length > 0));
    }

    private static string Describe(FileDetails details) => $"{FolderTexts.FormatSize(details.Size)}, {Format(details.ModifiedUtc)}";

    private static string Format(DateTime utc) => utc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
}
