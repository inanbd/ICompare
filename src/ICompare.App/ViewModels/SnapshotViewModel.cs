using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.Core.Snapshots;

namespace ICompare.App.ViewModels;

/// <summary>Asks what to remember of a folder.</summary>
/// <param name="folder">The path of the folder.</param>
/// <param name="names">The names that the comparison is limited to.</param>
public sealed partial class SnapshotViewModel(string folder, string names) : QuestionViewModel(
    "Save a snapshot",
    "It remembers how the folder looks now: all names, sizes and dates, but not the files themselves. Compare it with the folder later to see what has changed.",
    "Save…")
{
    public string Folder => folder;

    /// <summary>True to read all files, so that every change can be found.</summary>
    [ObservableProperty]
    public partial bool ReadsContents { get; set; } = true;

    /// <summary>See <see cref="Core.Folders.NameFilter"/>.</summary>
    [ObservableProperty]
    public partial string Names { get; set; } = names;

    public SnapshotOptions GetOptions() => new() { ReadsContents = ReadsContents, Filter = Names.Trim() };
}
