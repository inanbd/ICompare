using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core.Folders;

namespace ICompare.App.ViewModels;

/// <summary>The main window: a row of comparison tabs.</summary>
public sealed partial class MainViewModel : ObservableObject, ITabs
{
    private readonly IDialogs _dialogs;
    private readonly IRecycleBin _recycleBin;

    // Which tab a tab was opened from, to go back there when it is closed.
    private readonly ConditionalWeakTable<ComparisonViewModel, ComparisonViewModel> _openers = [];

    public MainViewModel(IDialogs dialogs, IRecycleBin recycleBin)
    {
        _dialogs = dialogs;
        _recycleBin = recycleBin;
        AddTab();
    }

    public ObservableCollection<ComparisonViewModel> Tabs { get; } = [];

    [ObservableProperty]
    public partial ComparisonViewModel? SelectedTab { get; set; }

    partial void OnSelectedTabChanged(ComparisonViewModel? oldValue, ComparisonViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    /// <summary>Starts a comparison in the current tab if it is empty, or else in a new one.</summary>
    public void Open(string left, string right)
    {
        if (SelectedTab is not { IsEmpty: true }) Insert(CreateTab(comparesFolders: false));
        SelectedTab!.LeftPath = left;
        SelectedTab.RightPath = right;
        if (left.Length > 0 && right.Length > 0) SelectedTab.CompareCommand.Execute(null);
    }

    public ComparisonViewModel? Replace(ComparisonViewModel tab)
    {
        int index = Tabs.IndexOf(tab);
        if (index < 0) return null;
        var other = CreateTab(!tab.ComparesFolders);
        (other.LeftPath, other.RightPath) = (tab.LeftPath, tab.RightPath);
        bool wasSelected = SelectedTab == tab;
        if (_openers.TryGetValue(tab, out var opener)) _openers.Add(other, opener);
        Tabs[index] = other;
        tab.Dispose();
        if (wasSelected) SelectedTab = other;
        return other;
    }

    /// <summary>Adds an empty tab of the same kind as the current one.</summary>
    [RelayCommand]
    private void AddTab() => Insert(CreateTab(SelectedTab?.ComparesFolders == true));

    private ComparisonViewModel CreateTab(bool comparesFolders) =>
        comparesFolders ? new FolderCompareViewModel(_dialogs, this, _recycleBin) : new TextCompareViewModel(_dialogs, this);

    /// <summary>Puts a tab right after the current one and shows it.</summary>
    private void Insert(ComparisonViewModel tab)
    {
        if (SelectedTab is not null) _openers.Add(tab, SelectedTab);
        Tabs.Insert(SelectedTab is null ? Tabs.Count : Tabs.IndexOf(SelectedTab) + 1, tab);
        SelectedTab = tab;
    }

    [RelayCommand]
    private async Task CloseTabAsync(ComparisonViewModel? tab)
    {
        tab ??= SelectedTab;
        if (tab is null || !await tab.ConfirmCloseAsync()) return;

        int index = Tabs.IndexOf(tab);
        if (index < 0) return;
        bool wasSelected = SelectedTab == tab;
        Tabs.RemoveAt(index);
        tab.Dispose();
        if (Tabs.Count == 0) AddTab();
        else if (wasSelected) SelectedTab = _openers.TryGetValue(tab, out var opener) && Tabs.Contains(opener) ? opener : Tabs[Math.Min(index, Tabs.Count - 1)];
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
