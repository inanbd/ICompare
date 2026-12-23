using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.Core;

namespace ICompare.App.ViewModels;

/// <summary>What the tabs that show the contents of files have in common.</summary>
public abstract partial class FileTabViewModel(IDialogs dialogs, ITabs tabs) : ComparisonViewModel(dialogs, tabs)
{
    private int _openCount;

    /// <summary>True if a file changed on disk since it was opened.</summary>
    [ObservableProperty]
    public partial bool IsOutdated { get; private set; }

    /// <summary>What the comparison found, in a few words.</summary>
    public abstract string SummaryText { get; }

    /// <summary>Where the cursor is.</summary>
    public abstract string PositionText { get; }

    /// <summary>Notices edits made by other programs. Called when the window becomes active.</summary>
    public override async Task CheckForExternalChangesAsync()
    {
        if (!HasSession || IsBusy) return;
        int opened = _openCount;
        bool isOutdated;
        try
        {
            isOutdated = await Task.Run(IsChangedOnDisk);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            isOutdated = true;
        }

        if (opened == _openCount && !IsBusy) IsOutdated = isOutdated;
    }

    /// <summary>Looks for changes made by other programs. Runs in the background.</summary>
    protected abstract bool IsChangedOnDisk();

    /// <summary>Shows the files in a way that always works, because this one does not.</summary>
    /// <param name="problem">A sentence that says why.</param>
    protected async Task ReplaceAsync(string problem)
    {
        var (left, right) = (CleanPath(LeftPath), CleanPath(RightPath));
        bool areBinary = await Task.Run(() => FileKinds.IsAnyBinary(left, right));
        if (Tabs.Replace(this, areBinary ? TabKind.Hex : TabKind.Text, isChosen: true) is not { } other) return;
        await other.CompareCommand.ExecuteAsync(null);
        other.ShowNotice($"{problem} The {(areBinary ? "bytes are" : "text is")} shown instead.");
    }

    /// <summary>Must be called when other files or a new version of them are shown.</summary>
    protected void OnOpened()
    {
        _openCount++;
        IsOutdated = false;
    }
}
