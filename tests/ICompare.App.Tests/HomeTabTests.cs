using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Integration;
using ICompare.Core.Servers;
using ICompare.Core.Settings;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class HomeTabTests(WpfFixture wpf) : WindowTests(wpf)
{
    /// <summary>Lists comparisons as if they had been made some days ago.</summary>
    private void Remember(params (int Days, HistoryEntry Entry)[] comparisons)
    {
        // The list begins with the latest one.
        foreach (var (days, entry) in comparisons.Reverse())
        {
            History.Add(entry with { LastUsedUtc = DateTime.Now.Date.AddDays(-days).AddHours(12).ToUniversalTime() });
        }
    }

    private static HistoryEntry Folders(string left, string right) => new(nameof(TabKind.Folders), left, right);

    private Task WithHistory(Func<MainWindow, MainViewModel, HomeViewModel, Task> test)
    {
        Remember(
            (0, Folders(@"D:\Published\Shop", @"E:\Hosted\shop.example.com")),
            (0, new HistoryEntry(nameof(TabKind.Text), @"D:\Published\Shop\web.config", @"E:\Hosted\shop.example.com\web.config")),
            (1, Folders(@"D:\Published\Api", "sftp://me@server.example.com/var/www/api")),
            (3, new HistoryEntry(nameof(TabKind.Merge), @"C:\Work\mine\Order.cs", @"C:\Work\theirs\Order.cs", @"C:\Work\base\Order.cs", @"C:\Work\Order.cs")),
            (4, new HistoryEntry(nameof(TabKind.Table), @"C:\Reports\March.xlsx", @"C:\Reports\April.xlsx", IsKindChosen: true)),
            (9, new HistoryEntry(nameof(TabKind.Image), @"C:\Design\logo.png", @"C:\Design\logo new.png", IsKindChosen: true)),
            (12, new HistoryEntry("somethingNew", @"C:\Notes\todo.txt", @"D:\Backup\todo.txt")));
        return ShowAsync((window, viewModel) => test(window, viewModel, Assert.IsType<HomeViewModel>(viewModel.SelectedTab)));
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ListsWhatWasComparedNextToAllChoices(string theme) => WithHistory(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        var bitmap = WpfFixture.Capture(window, "home-" + theme);
        Assert.True(CountColors(bitmap) > 20, "The window looks empty.");
        Assert.Equal(
            ["Today: Shop ↔ shop.example.com", "Today: web.config", "Yesterday: Api ↔ api", "In the last 7 days: Merge: Order.cs",
                "In the last 7 days: March.xlsx ↔ April.xlsx", "Earlier: logo.png ↔ logo new.png", "Earlier: todo.txt"],
            tab.Items.Select(item => $"{item.Group}: {item.Title}"));
        Assert.Equal(TabKind.Text, tab.Items[^1].Kind);
        Assert.Equal((tab.Items[0], "Home"), (tab.Selected, tab.Title));
        Assert.Equal("Shop ↔ shop.example.com", Find<TextBlock>(window, text => text.Name == "SelectedTitle").Text);
        foreach (var choice in HomeViewModel.MainChoices.Concat(HomeViewModel.OtherChoices)) Find<Button>(window, button => Equals(button.DataContext, choice) && button.IsVisible);
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task ShowsAnEmptyListInTheBeginning() => ShowAsync(async (window, viewModel) =>
    {
        var tab = Assert.IsType<HomeViewModel>(viewModel.SelectedTab);
        WpfFixture.Capture(window, "home-empty");
        Assert.Equal(("What you compare will be listed here.", false), (tab.EmptyText, tab.HasSelection));

        // Also in a small window.
        await ResizeAsync(window, 720, 420);
        WpfFixture.Capture(window, "home-small");
    });

    [Fact]
    public Task WorksWithTheKeyboard() => WithHistory(async (window, viewModel, tab) =>
    {
        var list = Find<ListBox>(window, list => list.Name == "HistoryList");
        Assert.Equal(tab.Items[0], (Keyboard.FocusedElement as ListBoxItem)?.DataContext);
        Press((UIElement)Keyboard.FocusedElement, Key.Delete);
        await WpfFixture.SettleAsync();
        Assert.Equal((6, "web.config"), (tab.Items.Count, tab.Selected!.Title));
        Assert.Equal(tab.Selected, (Keyboard.FocusedElement as ListBoxItem)?.DataContext);

        tab.SearchText = "order THEIRS";
        Assert.Equal("Merge: Order.cs", Assert.Single(tab.Items).Title);
        tab.SearchText = "nowhere";
        Assert.Equal(("Nothing found.", null), (tab.EmptyText, tab.Selected));
        Assert.False(tab.OpenCommand.CanExecute(null) || tab.EditCommand.CanExecute(null) || tab.RemoveCommand.CanExecute(null));
        tab.SearchText = "order";

        // The paths can be changed before anything is compared.
        tab.EditCommand.Execute(null);
        var merge = Assert.IsType<MergeViewModel>(viewModel.SelectedTab);
        Assert.Equal((@"C:\Work\mine\Order.cs", @"C:\Work\base\Order.cs", @"C:\Work\theirs\Order.cs", @"C:\Work\Order.cs", false),
            (merge.LeftPath, merge.BasePath, merge.RightPath, merge.OutputPath, merge.IsBusy));
        merge.ChangeKindCommand.Execute(TabKind.Home);
        tab = Assert.IsType<HomeViewModel>(viewModel.SelectedTab);
        Assert.Equal((true, 6), (tab.IsEmpty, tab.Items.Count));

        Dialogs.Confirms = false;
        tab.ClearCommand.Execute(null);
        Assert.Equal(6, tab.Items.Count);
        Dialogs.Confirms = true;
        tab.ClearCommand.Execute(null);
        Assert.Equal((0, 0), (tab.Items.Count, History.Read().Count));
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task RemembersWhatTheUserCompares() => ShowAsync(async (window, viewModel) =>
    {
        string left = Path.Combine(Folder, "left"), right = Path.Combine(Folder, "right");
        Write("left/a.txt", "one\n");
        Write("right/a.txt", "two\n");
        viewModel.Open(left, right);
        await WaitForAsync<FolderCompareViewModel>(viewModel);

        // Files opened from a folder are not worth a place in the list, and neither are those of Git, which are gone soon.
        var folders = (FolderCompareViewModel)viewModel.SelectedTab!;
        folders.Browser!.Select(0);
        folders.OpenItemCommand.Execute(null);
        await WaitForAsync<TextCompareViewModel>(viewModel);
        viewModel.Start(new StartRequest(StartAction.Open, Path.Combine(left, "a.txt"), Path.Combine(right, "a.txt"), ReadsContents: true));
        await WaitForAsync<TextCompareViewModel>(viewModel);
        Assert.Equal((left, right), Assert.Single(History.Read().Select(entry => (entry.Left, entry.Right))));

        // What the user chose is chosen the next time too.
        viewModel.Open(Path.Combine(left, "a.txt"), Path.Combine(right, "a.txt"));
        await WaitForAsync<TextCompareViewModel>(viewModel);
        viewModel.SelectedTab!.FileView = TabKind.Hex;
        await WaitForAsync<HexCompareViewModel>(viewModel);
        viewModel.AddTabCommand.Execute(null);
        var home = Assert.IsType<HomeViewModel>(viewModel.SelectedTab);
        Assert.Equal([(TabKind.Hex, true), (TabKind.Folders, false)], home.Items.Select(item => (item.Kind, item.Entry.IsKindChosen)));
        Assert.All(home.Items, item => Assert.Equal("Today", item.Group));

        await WpfFixture.SettleAsync();
        Press(Find<ListBoxItem>(window, item => Equals(item.DataContext, home.Items[0])), Key.Enter);
        await WaitForAsync<HexCompareViewModel>(viewModel);
        Assert.Equal(5, viewModel.Tabs.Count);

        // A folder that is gone can be put right.
        Directory.Delete(right, true);
        viewModel.AddTabCommand.Execute(null);
        home = (HomeViewModel)viewModel.SelectedTab!;
        home.Selected = home.Items[1];
        home.OpenCommand.Execute(null);
        await WpfFixture.WaitUntilAsync(() => Dialogs.Errors.Count == 1);
        Assert.Equal((TabKind.Folders, left, right, false),
            (viewModel.SelectedTab!.Kind, viewModel.SelectedTab.LeftPath, viewModel.SelectedTab.RightPath, viewModel.SelectedTab.HasSession));
    });

    [Fact]
    public Task StartsEveryKindOfComparison() => ShowAsync((window, viewModel) =>
    {
        Dialogs.Archive = Path.Combine(Folder, "files.zip");
        foreach (var choice in HomeViewModel.MainChoices.Concat(HomeViewModel.OtherChoices))
        {
            viewModel.AddTabCommand.Execute(null);
            ((HomeViewModel)viewModel.SelectedTab!).ChooseCommand.Execute(choice);
            if (choice.Step == StartStep.PickOnServer)
            {
                // Nothing was chosen on a server.
                Assert.Equal(TabKind.Home, viewModel.SelectedTab.Kind);
                continue;
            }

            Assert.Equal((choice.Kind, choice.IsKindChosen), (viewModel.SelectedTab.Kind, viewModel.SelectedTab.IsKindChosen));
            Assert.Equal(choice.Step == StartStep.PickArchive ? Dialogs.Archive : "", viewModel.SelectedTab.LeftPath);
        }

        // On a server there are files too.
        var server = HomeViewModel.OtherChoices.Single(choice => choice.Step == StartStep.PickOnServer);
        Dialogs.ServerItem = new ServerItem("notes.txt", @"\\server\share\notes.txt", IsFolder: false);
        ((HomeViewModel)viewModel.SelectedTab!).Choose(server, []);
        Assert.Equal((TabKind.Text, "", @"\\server\share\notes.txt"), (viewModel.SelectedTab.Kind, viewModel.SelectedTab.LeftPath, viewModel.SelectedTab.RightPath));
        Assert.Empty(Dialogs.Errors);
        return Task.CompletedTask;
    });

    [Fact]
    public Task FoldersDroppedOnSyncAreSynchronised() => ShowAsync(async (window, viewModel) =>
    {
        Write("left/new.txt", "new");
        Directory.CreateDirectory(Path.Combine(Folder, "right"));
        var home = (HomeViewModel)viewModel.SelectedTab!;
        home.Choose(HomeViewModel.MainChoices.Single(choice => choice.Step == StartStep.Synchronize), [Path.Combine(Folder, "left"), Path.Combine(Folder, "right")]);
        await WaitForAsync<FolderCompareViewModel>(viewModel);
        await WpfFixture.WaitUntilAsync(() => Find<MenuItem>(window, item => item.Name == "SynchronizeMenu").IsSubmenuOpen);
        var tab = (FolderCompareViewModel)viewModel.SelectedTab!;
        Assert.False(tab.OffersSynchronizing);
        Find<MenuItem>(window, item => item.Name == "SynchronizeMenu").IsSubmenuOpen = false;

        // Anything dropped beside the symbols goes to the kind that fits.
        viewModel.AddTabCommand.Execute(null);
        viewModel.SelectedTab!.Drop([Path.Combine(Folder, "left")], 0.9);
        Assert.Equal((TabKind.Folders, Path.Combine(Folder, "left"), ""), (viewModel.SelectedTab.Kind, viewModel.SelectedTab.LeftPath, viewModel.SelectedTab.RightPath));
        Assert.Empty(Dialogs.Errors);
    });

    private static Task WaitForAsync<T>(MainViewModel viewModel) where T : ComparisonViewModel =>
        WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is T { HasSession: true, IsBusy: false } and not FolderCompareViewModel { IsComparing: true });
}
