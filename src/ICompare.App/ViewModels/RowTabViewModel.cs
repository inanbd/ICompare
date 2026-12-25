using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.Core.Settings;

namespace ICompare.App.ViewModels;

/// <summary>What the tabs that show files in rows have in common.</summary>
public abstract partial class RowTabViewModel(IDialogs dialogs, ITabs tabs) : FileTabViewModel(dialogs, tabs)
{
    /// <summary>Hides what is equal, except for a little around each difference.</summary>
    [ObservableProperty]
    public partial bool ShowOnlyDifferences { get; set; }

    /// <summary>Called when the user wants to see more or less.</summary>
    protected abstract void OnShowOnlyDifferencesChanged();

    partial void OnShowOnlyDifferencesChanged(bool value) => OnShowOnlyDifferencesChanged();

    protected override void UseOptions(SavedComparison saved) => ShowOnlyDifferences = saved.ShowsOnlyDifferences;

    protected override SavedComparison AddOptions(SavedComparison comparison) => comparison with { ShowsOnlyDifferences = ShowOnlyDifferences };
}
