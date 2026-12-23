using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ICompare.App.ViewModels;

/// <summary>What the tabs that show the contents of files have in common.</summary>
public abstract partial class FileTabViewModel(IDialogs dialogs, ITabs tabs) : ComparisonViewModel(dialogs, tabs)
{
    private int _openCount;

    /// <summary>Hides what is equal, except for a little around each difference.</summary>
    [ObservableProperty]
    public partial bool ShowOnlyDifferences { get; set; }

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

    /// <summary>Must be called when other files or a new version of them are shown.</summary>
    protected void OnOpened()
    {
        _openCount++;
        IsOutdated = false;
    }

    /// <summary>Called when the user wants to see more or less.</summary>
    protected abstract void OnShowOnlyDifferencesChanged();

    partial void OnShowOnlyDifferencesChanged(bool value) => OnShowOnlyDifferencesChanged();
}
