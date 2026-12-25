using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Folders;

namespace ICompare.App.ViewModels;

/// <summary>A file in the list.</summary>
/// <param name="path">Where it is, seen from the compared folder.</param>
public sealed class BrokenFileRow(BrokenFile file, string path)
{
    public BrokenFile File => file;

    public string Path => path;

    /// <summary>The first mistake. The rest can be seen in the file.</summary>
    public string Message => file.Obstacle ?? $"Line {file.Problems[0].Position.Line + 1:N0}: {file.Problems[0].Message}";

    public string Count => file.Obstacle is null ? FolderTexts.Count(file.Problems.Count, "error") : "Not readable";

    /// <summary>For screen readers.</summary>
    public override string ToString() => $"{Path}, {Count}, {Message}";
}

/// <summary>Lists the files that have mistakes, and leads to them.</summary>
public sealed partial class BrokenFilesViewModel : ObservableObject
{
    private readonly IDialogs _dialogs;
    private readonly Action<BrokenFile> _open;

    /// <param name="folder">The compared folder on this side.</param>
    /// <param name="open">Shows a file at its first mistake.</param>
    public BrokenFilesViewModel(FolderCheckResult result, string folder, CompareSide side, IDialogs dialogs, Action<BrokenFile> open)
    {
        (_dialogs, _open, Folder) = (dialogs, open, folder);
        Files = [.. result.Broken.Select(file => new BrokenFileRow(file, GetShortPath(file.File.GetPath(side))))];
        Title = $"{FolderTexts.Count(Files.Count, "file")} with errors on the {(side == CompareSide.Left ? "left" : "right")}";
        Summary = $"{FolderTexts.Count(result.Checked, "file")} checked in {folder}";
        Selected = Files[0];

        string GetShortPath(string path) => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) ? path[folder.Length..].TrimStart('/', '\\') : path;
    }

    public string Title { get; }

    public string Summary { get; }

    public string Folder { get; }

    public IReadOnlyList<BrokenFileRow> Files { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand))]
    public partial BrokenFileRow? Selected { get; set; }

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private void Open() => _open(Selected!.File);

    private bool CanOpen() => Selected is not null;

    /// <summary>Copies all mistakes, one in every line.</summary>
    [RelayCommand]
    private void Copy() => _dialogs.SetClipboardText(string.Join(Environment.NewLine, Files.SelectMany(row => row.File.Obstacle is { } obstacle
        ? [$"{row.Path}: {obstacle}"]
        : row.File.Problems.Select(problem => $"{row.Path}, line {problem.Position.Line + 1}: {problem.Message}"))));
}
