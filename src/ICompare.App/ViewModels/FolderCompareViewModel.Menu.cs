using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Folders;
using ICompare.Core.Text;

namespace ICompare.App.ViewModels;

/// <summary>An item that was clicked while the user was asked to choose one.</summary>
public sealed record PickedItem(FolderItem Item, CompareSide Side);

/// <summary>What the menu of the list can do with the selected items.</summary>
public sealed partial class FolderCompareViewModel
{
    // The first of two items that the user chooses one after the other, and what happens then.
    private PickedItem? _first;
    private Func<PickedItem, PickedItem, Task>? _pick;

    /// <summary>What to click now, or null if no item has to be chosen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPicking))]
    [NotifyCanExecuteChangedFor(nameof(CancelPickingCommand))]
    public partial string? PickPrompt { get; private set; }

    public bool IsPicking => PickPrompt is not null;

    public string OpenText => Browser?.Current is FolderNode folder ? Browser.IsExpanded(folder) ? "Close folder" : "Open folder" : "Open";

    public string CopyText => $"Copy to {Name(Opposite(ActiveSide))}…";

    public string MoveText => $"Move to {Name(Opposite(ActiveSide))}…";

    public string CopyShortcut => ActiveSide == CompareSide.Left ? "Ctrl+R" : "Ctrl+L";

    public string AlignText => IsAligned ? "Take the pair apart" : "Align with…";

    /// <summary>True if the selected items do not count as differences.</summary>
    public bool IsIgnored => SelectedItems is { Count: > 0 } items && items.All(item => item.IsIgnored);

    private bool IsAligned => SingleItem is { } item && Browser!.Session.IsAligned(item);

    private IReadOnlyList<FolderItem> SelectedItems => HasSelection ? Browser!.GetSelectedItems() : [];

    /// <summary>The selected item, if it is only one.</summary>
    private FolderItem? SingleItem => HasSelection && Browser!.SelectedCount == 1 ? Browser.GetSelectedItems()[0] : null;

    private bool HasFolders => SelectedItems.Any(item => item is FolderNode);

    /// <summary>The paths of the selected items if Windows can find them, which is not the case in archives and on servers.</summary>
    public IReadOnlyList<string> SelectedPaths => HasSelection && Browser!.Session.HasAttributes(ActiveSide) ? [.. SelectedItems.Select(item => item.GetPath(ActiveSide))] : [];

    private IRelayCommand[] MenuCommands =>
    [
        ExpandSelectionCommand, CollapseSelectionCommand, SetAsBaseCommand, SetAsOtherBaseCommand, OpenInNewTabCommand, OpenWithCommand, OpenWithProgramCommand,
        CompareToCommand, AlignCommand, CompareSelectionCommand, CheckSelectionCommand, CopySelectionCommand, MoveSelectionCommand, CopyToFolderCommand, MoveToFolderCommand, RenameCommand,
        ChangeAttributesCommand, ChangeDateCommand, ExcludeCommand, NewFolderCommand, CopyFilenameCommand, ToggleIgnoredCommand, RefreshSelectionCommand,
        SynchronizeSelectionCommand,
    ];

    private void UpdateMenu()
    {
        foreach (string name in new[] { nameof(ActiveSide), nameof(OpenText), nameof(CopyText), nameof(MoveText), nameof(CopyShortcut), nameof(AlignText), nameof(IsIgnored), nameof(SelectedPaths) })
        {
            OnPropertyChanged(name);
        }
    }

    [RelayCommand(CanExecute = nameof(HasFolders))]
    private void ExpandSelection() => Browser!.SetExpandedInside(SelectedItems, true);

    [RelayCommand(CanExecute = nameof(HasFolders))]
    private void CollapseSelection() => Browser!.SetExpandedInside(SelectedItems, false);

    private bool IsSingleFolder => SingleItem is FolderNode;

    /// <summary>Compares only what is in the selected folder, with the same folder as before on the other side.</summary>
    [RelayCommand(CanExecute = nameof(IsSingleFolder))]
    private Task SetAsBaseAsync() => SetBaseAsync(ActiveSide);

    [RelayCommand(CanExecute = nameof(IsSingleFolder))]
    private Task SetAsOtherBaseAsync() => SetBaseAsync(Opposite(ActiveSide));

    private Task SetBaseAsync(CompareSide side)
    {
        string path = SingleItem!.GetPath(ActiveSide);
        if (side == CompareSide.Left) LeftPath = path;
        else RightPath = path;
        return CompareCommand.ExecuteAsync(null);
    }

    private bool IsSingle => SingleItem is not null;

    // There is no way to compare a folder with nothing, or a file with what a snapshot remembers of it.
    private bool CanOpenInNewTab => SingleItem is { } item && (item is not FolderNode ? HasContents : item is { LeftName: not null, RightName: not null });

    /// <summary>Compares a pair of folders or files in a tab of its own.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenInNewTab))]
    private void OpenInNewTab()
    {
        if (SingleItem is FolderNode folder) Tabs.Open(folder.GetPath(CompareSide.Left), folder.GetPath(CompareSide.Right));
        else OpenFile(SingleItem!, null);
    }

    private bool IsSingleFile => SingleItem is not (null or FolderNode);

    /// <summary>Compares a pair of files in the way that the user wants.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenWith))]
    private void OpenWith(TabKind kind) => OpenFile(SingleItem!, kind);

    private bool CanOpenWith => IsSingleFile && HasContents;

    private void OpenFile(FolderItem file, TabKind? kind)
    {
        _opened.Add(file);
        Tabs.Open(GetPathOrNone(file, CompareSide.Left), GetPathOrNone(file, CompareSide.Right), isRemembered: false, kind);
    }

    private static string GetPathOrNone(FolderItem item, CompareSide side) => item.Exists(side) ? item.GetPath(side) : NoFile.Path;

    /// <param name="choosesProgram">True to let Windows ask which program to use.</param>
    [RelayCommand(CanExecute = nameof(CanOpenWithProgram))]
    private void OpenWithProgram(bool choosesProgram)
    {
        ExpectChanges();
        Dialogs.OpenFile(SelectedPaths[0], choosesProgram);
    }

    private bool CanOpenWithProgram(bool choosesProgram) => IsSingleFile && SelectedPaths.Count == 1;

    /// <summary>Looks at the selected items again as soon as the user comes back, because another program can change them now.</summary>
    public void ExpectChanges() => _opened.UnionWith(SelectedItems);

    /// <summary>Compares the selected item with any other one, which the user clicks next.</summary>
    [RelayCommand(CanExecute = nameof(CanCompareTo))]
    private void CompareTo() => Pick($"Click the item to compare '{SingleItem!.GetName(ActiveSide)}' with, on any side", (first, second) =>
    {
        if (first.Item is FolderNode != second.Item is FolderNode) throw new ArgumentException("Choose two files or two folders, not one of each.");
        if (second.Item is not FolderNode && !Browser!.Session.CanOpen(second.Side)) throw new ArgumentException("There are no files in a snapshot. Choose one on the other side.");
        var (left, right) = first.Side == CompareSide.Right && second.Side == CompareSide.Left ? (second, first) : (first, second);
        Tabs.Open(left.Item.GetPath(left.Side), right.Item.GetPath(right.Side));
        return Task.CompletedTask;
    });

    private bool CanCompareTo => IsSingle && (IsSingleFolder || HasReadableSelection);

    /// <summary>Makes a pair of two items with different names, which the user clicks one after the other, or takes it apart again.</summary>
    [RelayCommand(CanExecute = nameof(IsSingle))]
    private async Task AlignAsync()
    {
        var item = SingleItem!;
        if (IsAligned)
        {
            await RunAsync((_, cancellationToken) => Browser!.Session.SeparateAsync(item, cancellationToken));
            return;
        }

        string place = item.Parent!.Parent is null ? "the same folder" : $"'{item.Parent.Name}'";
        Pick($"Click the item on the {Name(Opposite(ActiveSide))} that belongs to '{item.GetName(ActiveSide)}', in {place}", async (first, second) =>
        {
            var (left, right) = first.Side == CompareSide.Left ? (first.Item, second.Item) : (second.Item, first.Item);
            if (first.Side == second.Side || !FolderCompareSession.CanAlign(left, right))
            {
                throw new ArgumentException($"Choose {(first.Item is FolderNode ? "a folder" : "a file")} on the {Name(Opposite(first.Side))} in the same folder.");
            }

            var browser = Browser!;
            string name = left.LeftName!;
            await RunAsync(async (_, cancellationToken) =>
            {
                await browser.Session.AlignAsync(left, right, cancellationToken);
                if (left.Parent!.Children.FirstOrDefault(item => item.LeftName == name) is { } pair) browser.GoTo(pair);
            });
        });
    }

    private void Pick(string prompt, Func<PickedItem, PickedItem, Task> action) => (_first, _pick, PickPrompt) = (new PickedItem(SingleItem!, ActiveSide), action, prompt);

    /// <summary>Goes on after the user has clicked an item.</summary>
    [RelayCommand]
    private async Task PickItemAsync(PickedItem second)
    {
        if (_first is not { } first || _pick is not { } action || PickPrompt is not { } prompt || (first.Item == second.Item && first.Side == second.Side)) return;
        try
        {
            CancelPicking();
            await action(first, second);
        }
        catch (ArgumentException e)
        {
            // The user can click another one.
            (_first, _pick, PickPrompt) = (first, action, prompt);
            ShowNotice(e.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(IsPicking))]
    private void CancelPicking() => (_first, _pick, PickPrompt) = (null, null, null);

    /// <summary>Compares the contents of the selected files, whatever their sizes and dates are.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task CompareSelectionAsync()
    {
        var (session, items) = (Browser!.Session, SelectedItems);
        var choice = _settings.Read().Contents;
        if (choice.IsAsked)
        {
            var question = new ContentsViewModel(items, choice);
            if (!Dialogs.Ask(question)) return;
            choice = question.GetChoice();
            try
            {
                _settings.Change(all => all with { Contents = choice });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Dialogs.ShowError($"The choice will not be remembered. {e.Message}");
            }
        }

        // What does not count may have been chosen anew since then.
        var options = choice.Options.Unimportant is null ? choice.Options : choice.Options with { Unimportant = _settings.Read().Unimportant };
        ContentSummary? summary = null;
        bool isDone = await CompareContentsAsync(async (progress, cancellationToken) => summary = await session.CompareContentsAsync(items, options, progress, cancellationToken));
        if (!isDone || summary is null) return;
        var results = FolderTexts.Describe(summary).ToList();
        ShowNotice(string.Join(", ", results));
        if (choice.ShowsResult) Dialogs.ShowMessage($"{FolderTexts.Count(summary.Total, "file")} compared.\n\n{string.Join("\n", results)}");
    }

    /// <summary>Finds broken files on the side with the selection.</summary>
    [RelayCommand(CanExecute = nameof(HasReadableSelection))]
    private async Task CheckSelectionAsync()
    {
        var (session, items, side) = (Browser!.Session, SelectedItems, ActiveSide);
        FolderCheckResult? result = null;
        await RunAsync(async (progress, cancellationToken) => result = await session.FindProblemsAsync(items, side, progress, cancellationToken));
        if (result is null) return;
        if (result.Checked == 0) ShowNotice("There are no JSON, XML, CSS, JavaScript or HTML files in the selection");
        else if (result.Broken.Count == 0) ShowNotice($"No errors in {FolderTexts.Count(result.Checked, "file")}");
        else Dialogs.ShowBrokenFiles(new BrokenFilesViewModel(result, session.Root.GetPath(side), side, Dialogs, Open));

        void Open(BrokenFile broken)
        {
            _opened.Add(broken.File);
            var place = broken.Problems.Count > 0 ? broken.Problems[0].Position : default;
            Tabs.Open(GetPathOrNone(broken.File, CompareSide.Left), GetPathOrNone(broken.File, CompareSide.Right), side, place);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopyToOther))]
    private Task CopySelectionAsync() => CopyAsync(Opposite(ActiveSide));

    private bool CanCopyToOther() => CanCopyTo(Opposite(ActiveSide));

    [RelayCommand(CanExecute = nameof(CanMoveToOther))]
    private Task MoveSelectionAsync()
    {
        var target = Opposite(ActiveSide);
        return RunPlanAsync($"Move to the {Name(target)}", "Move", "There is nothing to move.", () => FolderPlan.Move(Browser!.GetSelectedItems(), target));
    }

    private bool CanMoveToOther() => CanChangeSelection() && CanCopyToOther();

    [RelayCommand(CanExecute = nameof(HasReadableSelection))]
    private Task CopyToFolderAsync() => TransferAsync(isMove: false);

    [RelayCommand(CanExecute = nameof(CanChangeSelection))]
    private Task MoveToFolderAsync() => TransferAsync(isMove: true);

    private async Task TransferAsync(bool isMove)
    {
        string verb = isMove ? "Move" : "Copy";
        var (session, items, side) = (Browser!.Session, SelectedItems, ActiveSide);
        if (Dialogs.PickFolder(null, $"Choose the folder to {verb.ToLowerInvariant()} to") is not { } folder) return;
        await RunPlanAsync($"{verb} to a folder", verb, "There is nothing to do. The files are already there.", async cancellationToken =>
        {
            var transfer = await session.PrepareTransferAsync(items, side, folder, isMove, cancellationToken);
            return new PlanJob(transfer.Plan, (progress, token, undo) => session.RunAsync(transfer, RecycleBin, progress, token, undo), CountHidden(items, side), transfer.Folder);
        });

        // The new files can be in what is compared here.
        if (new[] { session.Root.LeftName!, session.Root.RightName! }.Any(root => IsInside(folder, root))) await CompareCommand.ExecuteAsync(null);

        static bool IsInside(string path, string folder) =>
            (Path.TrimEndingDirectorySeparator(path) + "\\").StartsWith(Path.TrimEndingDirectorySeparator(folder) + "\\", StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand(CanExecute = nameof(CanRename))]
    private async Task RenameAsync()
    {
        var (browser, item, side) = (Browser!, SingleItem!, ActiveSide);
        var question = new NameViewModel("Rename", $"New name on the {Name(side)}:", "Rename", item.GetName(side)!, item is not FolderNode);
        if (!Dialogs.Ask(question)) return;
        await RunAsync(async (_, cancellationToken) =>
        {
            string name = question.Name.Trim(), title = $"Rename “{item.GetName(side)}” to “{name}”";
            GoTo(browser, await RecordAsync(title, undo => browser.Session.RenameAsync(item, side, name, cancellationToken, undo)), side);
        });
    }

    private bool CanRename() => IsSingle && CanChangeSelection();

    [RelayCommand(CanExecute = nameof(CanCreateFolder))]
    private async Task NewFolderAsync()
    {
        var (browser, side) = (Browser!, ActiveSide);

        // In an open folder, or next to anything else.
        var parent = browser.Current is FolderNode folder && browser.IsExpanded(folder) ? folder : browser.Current?.Parent ?? browser.Session.Root;
        while (!parent.Exists(side)) parent = parent.Parent!;
        var question = new NameViewModel("New folder", $"In {parent.GetPath(side)}", "Create", "", isFile: false);
        if (!Dialogs.Ask(question)) return;
        await RunAsync(async (_, cancellationToken) =>
        {
            string name = question.Name.Trim();
            GoTo(browser, await RecordAsync($"New folder “{name}”", undo => browser.Session.CreateFolderAsync(parent, side, name, cancellationToken, undo)), side);
        });
    }

    private bool CanCreateFolder() => !IsBusy && !IsComparing && Browser is { } browser && browser.Session.CanChange(ActiveSide);

    private void GoTo(FolderBrowser browser, FolderItem? item, CompareSide side)
    {
        if (item is not null && browser.GoTo(item, side)) return;
        ShowNotice("Done. The item is not shown because of the filter.");
    }

    [RelayCommand(CanExecute = nameof(CanChangeAttributes))]
    private async Task ChangeAttributesAsync()
    {
        var (session, items, side) = (Browser!.Session, SelectedItems, ActiveSide);
        var question = new AttributesViewModel(DescribeSelection(), [.. items.Select(item => item.GetDetails(side).Attributes)], HasFolders);
        if (!Dialogs.Ask(question)) return;
        var (set, cleared) = question.GetChange();
        await ChangeDetailsAsync("Change attributes", question.IncludesContents, items, (all, cancellationToken, undo) => session.SetAttributesAsync(all, side, set, cleared, cancellationToken, undo));
    }

    private bool CanChangeAttributes() => HasSelection && Browser!.Session.HasAttributes(ActiveSide);

    [RelayCommand(CanExecute = nameof(CanChangeSelection))]
    private async Task ChangeDateAsync()
    {
        var (session, items, side) = (Browser!.Session, SelectedItems, ActiveSide);
        bool hasOtherSide = FolderCompareSession.WithContents(items).Any(item => item.Exists(Opposite(side)));
        var question = new DateViewModel(DescribeSelection(), items[0].GetDetails(side).ModifiedUtc.ToLocalTime(), HasFolders, hasOtherSide);
        if (!Dialogs.Ask(question)) return;
        await ChangeDetailsAsync("Change the date", question.IncludesContents, items, (all, cancellationToken, undo) => session.SetDatesAsync(all, side, question.GetModifiedUtc(), cancellationToken, undo));
    }

    private string DescribeSelection() => SingleItem is { } item ? item.GetPath(ActiveSide) : $"{FolderTexts.Count(SelectedItems.Count, "item")} on the {Name(ActiveSide)}";

    private async Task ChangeDetailsAsync(
        string title, bool includesContents, IReadOnlyList<FolderItem> items, Func<IEnumerable<FolderItem>, CancellationToken, UndoRecorder, Task<IReadOnlyList<PlanProblem>>> change)
    {
        IReadOnlyList<PlanProblem>? problems = null;
        var all = includesContents ? FolderCompareSession.WithContents(items) : items;
        await RunAsync(async (_, cancellationToken) => problems = await RecordAsync(title, undo => change(all, cancellationToken, undo)));
        if (problems is not null) Report("Done", problems);
    }

    /// <summary>Leaves out everything with the names of the selected items.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task ExcludeAsync()
    {
        // A semicolon would end the name.
        var names = SelectedItems.Select(item => $"-{item.GetName(ActiveSide)!.Replace(';', '?')}{(item is FolderNode ? "\\" : "")}");
        Filter = string.Join(';', Filter.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Concat(names).Distinct(StringComparer.OrdinalIgnoreCase));
        return ApplyFilterAsync();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void CopyFilename()
    {
        Dialogs.SetClipboardText(string.Join(Environment.NewLine, SelectedItems.Select(item => item.GetPath(ActiveSide))));
        ShowNotice(SelectedItems.Count == 1 ? "The path is in the clipboard" : "The paths are in the clipboard");
    }

    [RelayCommand(CanExecute = nameof(CanToggleIgnored))]
    private Task ToggleIgnoredAsync()
    {
        var (session, items, isIgnored) = (Browser!.Session, SelectedItems, !IsIgnored);
        return RunAsync((_, cancellationToken) => session.SetIgnoredAsync(items, isIgnored, cancellationToken));
    }

    // What is in an ignored folder cannot be taken in again without the folder.
    private bool CanToggleIgnored() => SelectedItems is { Count: > 0 } items && !items.Any(item => item.Parent!.IsIgnored);

    /// <summary>Looks at the selected items again, because another program may have changed them.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task RefreshSelectionAsync()
    {
        var (session, items) = (Browser!.Session, SelectedItems);
        return RunAsync((_, cancellationToken) => session.RescanAsync(items, cancellationToken));
    }

    /// <summary>Like <see cref="SynchronizeCommand"/>, but leaves everything alone that is not selected.</summary>
    [RelayCommand(CanExecute = nameof(CanSynchronizeSelection))]
    private Task SynchronizeSelectionAsync(SyncMode mode) => SynchronizeAsync(mode, SelectedItems);

    private bool CanSynchronizeSelection(SyncMode mode) => HasSelection && CanSynchronize(mode);
}
