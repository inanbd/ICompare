using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ICompare.App.ViewModels;

/// <summary>The main window: a row of comparison tabs.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly IDialogs _dialogs;

    public MainViewModel(IDialogs dialogs)
    {
        _dialogs = dialogs;
        AddTab();
    }

    public ObservableCollection<TextCompareViewModel> Tabs { get; } = [];

    [ObservableProperty]
    public partial TextCompareViewModel? SelectedTab { get; set; }

    partial void OnSelectedTabChanged(TextCompareViewModel? oldValue, TextCompareViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    /// <summary>Starts a comparison in the current tab if it is empty, or else in a new one.</summary>
    public void Open(string left, string right)
    {
        if (SelectedTab is not { IsEmpty: true }) AddTab();
        SelectedTab!.LeftPath = left;
        SelectedTab.RightPath = right;
        if (left.Length > 0 && right.Length > 0) SelectedTab.CompareCommand.Execute(null);
    }

    [RelayCommand]
    private void AddTab()
    {
        var tab = new TextCompareViewModel(_dialogs);
        Tabs.Add(tab);
        SelectedTab = tab;
    }

    [RelayCommand]
    private async Task CloseTabAsync(TextCompareViewModel? tab)
    {
        tab ??= SelectedTab;
        if (tab is null || !await tab.ConfirmCloseAsync()) return;

        int index = Tabs.IndexOf(tab);
        if (index < 0) return;
        bool wasSelected = SelectedTab == tab;
        Tabs.RemoveAt(index);
        tab.Dispose();
        if (Tabs.Count == 0) AddTab();
        else if (wasSelected) SelectedTab = Tabs[Math.Min(index, Tabs.Count - 1)];
    }

    /// <summary>Offers to save every modified tab. Returns false if the user wants to stay.</summary>
    public async Task<bool> ConfirmCloseAllAsync()
    {
        foreach (var tab in Tabs.ToList())
        {
            if (tab.HasUnsavedChanges) SelectedTab = tab;
            if (!await tab.ConfirmCloseAsync()) return false;
        }

        return true;
    }
}
