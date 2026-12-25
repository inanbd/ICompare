using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Folders;
using ICompare.Core.Integration;
using ICompare.Core.Merge;
using ICompare.Core.Text;

namespace ICompare.App.Tests;

/// <summary>Merging two versions of a whole folder.</summary>
[Collection(nameof(WpfFixture))]
public sealed class FolderMergeTabTests(WpfFixture wpf) : WindowTests(wpf)
{
    private static readonly DateTime Noon = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private const string Calculator = "class PriceCalculator\r\n{\r\n    decimal tax = 0.19m;\r\n\r\n    decimal Total(Order order) => order.Sum * (1 + tax);\r\n}\r\n";

    private string Mine => Path.Combine(Folder, "mine");

    private string Original => Path.Combine(Folder, "original");

    private string Theirs => Path.Combine(Folder, "theirs");

    private string Merged => Path.Combine(Folder, "merged");

    /// <summary>Writes the versions of a file. A version that is null does not have it.</summary>
    private void WriteVersions(string path, string? mine, string? original, string? theirs)
    {
        WriteVersion("mine", mine, 26);
        WriteVersion("original", original, 0);
        WriteVersion("theirs", theirs, 50);

        void WriteVersion(string folder, string? text, double hours)
        {
            // What a version has not touched keeps its date.
            if (text is not null) File.SetLastWriteTimeUtc(Write($"{folder}/{path}", text), text == original ? Noon : Noon.AddHours(hours));
        }
    }

    private void WriteShop()
    {
        WriteVersions("docs/logo.png", "\0mine", "\0original", "\0theirs");
        WriteVersions("docs/manual.md", "# Manual", "# Manual", "# Manual of the shop");
        WriteVersions("src/Legacy/OldOrder.cs", null, "class OldOrder;", "class OldOrder { }");
        WriteVersions("src/Orders/Discount.cs", "class Discount;", null, null);
        WriteVersions("src/Orders/Invoice.cs", "class Invoice;", "class Invoice;", "class Invoice;");
        WriteVersions("src/Orders/Order.cs", "class Order(int number);\r\n", "class Order;\r\n", "class Order(string name);\r\n");
        WriteVersions("src/Orders/PriceCalculator.cs", Calculator.Replace("0.19m", "0.21m"), Calculator, Calculator.Replace("order.Sum * (1 + tax)", "Math.Round(order.Sum * (1 + tax), 2)"));
        WriteVersions("LICENSE", "MIT", "MIT", "MIT");
        WriteVersions("README.md", "Version 1.1", "Version 1.0", "Version 1.1");
    }

    private Task WithShop(Func<MainWindow, MainViewModel, FolderMergeViewModel, Task> test) => ShowAsync(async (window, viewModel) =>
    {
        WriteShop();
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.FolderMerge);
        var tab = Assert.IsType<FolderMergeViewModel>(viewModel.SelectedTab);
        (tab.LeftPath, tab.BasePath, tab.RightPath, tab.OutputPath) = (Mine, Original, Theirs, Merged);
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Empty(Dialogs.Errors);
        await WpfFixture.SettleAsync();
        await test(window, viewModel, tab);
    });

    private static FolderMergeRow Row(FolderMergeViewModel tab, string name) => tab.Rows.Single(row => row.Name == name);

    private static string Results(FolderMergeViewModel tab) => string.Join("|", tab.Rows.Where(row => !row.IsFolder).Select(row => $"{row.Name}={row.Result}"));

    private static async Task SelectAsync(FolderMergeViewModel tab, string name)
    {
        tab.Current = Row(tab, name);
        await WpfFixture.SettleAsync();
        Assert.Equal([name], tab.Selection.Select(row => row.Name));
    }

    private string ReadResult() => string.Join("|", Directory.GetFiles(Merged, "*", SearchOption.AllDirectories)
        .Select(file => Path.GetRelativePath(Merged, file).Replace('\\', '/')).Order(StringComparer.Ordinal));

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsWhatEveryVersionHasDone(string theme) => WithShop(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await SelectAsync(tab, "logo.png");
        tab.TakeLeftCommand.Execute(null);
        await SelectAsync(tab, "Order.cs");
        await WpfFixture.SettleAsync();
        var bitmap = WpfFixture.Capture(window, "folder-merge-" + theme);
        Assert.True(CountColors(bitmap) > 20, "The window looks empty.");

        Assert.Equal("Merge: merged", tab.Title.TrimStart('•', ' '));
        Assert.Equal("2 of 3 conflicts left to decide, 4 other changes", tab.SummaryText);
        Assert.Equal("Both versions have changed this file, each in another way", tab.SelectionText);
        Assert.Equal(
            "logo.png=Left version|manual.md=Right version|OldOrder.cs=Decide|Discount.cs=Left version|Order.cs=Decide|PriceCalculator.cs=Merged|README.md=Same on both sides",
            Results(tab));
        Assert.Equal((MergeState.Decided, MergeState.Automatic, MergeState.Open), (Row(tab, "logo.png").State, Row(tab, "manual.md").State, Row(tab, "OldOrder.cs").State));
        Assert.Equal(("1 change", "2 changes", "1 to decide"), (Row(tab, "docs").Left, Row(tab, "docs").Right, Row(tab, "Legacy").Result));
        Assert.Equal(("Deleted", "–"), (Row(tab, "OldOrder.cs").Left, Row(tab, "Discount.cs").Base));
        Assert.StartsWith("Changed, ", Row(tab, "OldOrder.cs").Right);
        Assert.StartsWith("New, ", Row(tab, "Discount.cs").Left);
        Assert.Equal("", Row(tab, "Discount.cs").Right);
        Assert.Contains("Right: does not have this file", Row(tab, "Discount.cs").Details);

        // The rows are really there, with a heading right above each column.
        var list = Find<ListBox>(window, list => list.Name == "List" && list.IsVisible);
        var item = Find<ListBoxItem>(list, item => ((FolderMergeRow)item.DataContext).Name == "Order.cs");
        double heading = Find<TextBlock>(list, text => text.Text == "Result").TranslatePoint(default, list).X;
        Assert.Equal(heading, Find<TextBlock>(item, text => text.Text == "Decide").TranslatePoint(default, list).X, 1.0);
    });

    [Fact]
    public Task DecidesAndWritesTheResult() => WithShop(async (_, viewModel, tab) =>
    {
        Assert.Equal("logo.png", tab.Current!.Name);
        Assert.False(tab.HasUnsavedChanges);

        // Nothing is written as long as something is not decided, and the user sees where.
        await tab.WriteCommand.ExecuteAsync(null);
        Assert.Contains("3 conflicts are not decided yet", Assert.Single(Dialogs.Errors));
        Assert.False(Directory.Exists(Merged));
        Dialogs.Errors.Clear();
        tab.CopyToRightCommand.Execute(null);
        Assert.Equal(("Right version", true), (Row(tab, "logo.png").Result, tab.HasUnsavedChanges));
        await tab.WriteCommand.ExecuteAsync(null);
        await WpfFixture.SettleAsync();
        Assert.Equal("OldOrder.cs", tab.Current.Name);
        Assert.Contains("2 conflicts", Assert.Single(Dialogs.Errors));
        Dialogs.Errors.Clear();

        // The next conflict is the last one, then it starts from the beginning.
        tab.NextCommand.Execute(null);
        await WpfFixture.SettleAsync();
        Assert.Equal("Order.cs", tab.Selection.Single().Name);
        tab.NextCommand.Execute(null);
        await WpfFixture.SettleAsync();
        Assert.Equal("OldOrder.cs", tab.Selection.Single().Name);
        tab.TakeLeftCommand.Execute(null);
        Assert.Equal("Deleted", Row(tab, "OldOrder.cs").Result);
        tab.TakeRightForOpenCommand.Execute(null);
        Assert.Equal("All 3 conflicts are decided, 4 other changes", tab.SummaryText);
        Assert.False(tab.NextCommand.CanExecute(null));

        // Giving up in the preview leaves no doubt that nothing was written.
        Directory.CreateDirectory(Merged);
        Dialogs.Confirms = false;
        await tab.WriteCommand.ExecuteAsync(null);
        Assert.True(tab.HasUnsavedChanges);
        Assert.Equal("", ReadResult());
        Dialogs.Confirms = true;
        await tab.WriteCommand.ExecuteAsync(null);
        Assert.Empty(Dialogs.Errors);
        string fact = Assert.Single(Dialogs.Plans[^1].Facts);
        Assert.StartsWith("Copy 8 files (", fact);
        Assert.EndsWith($"to '{Merged}'.", fact);
        Assert.Contains(@"Copy: src\Orders\PriceCalculator.cs", Dialogs.Steps);
        Assert.Equal(("8 files copied", false, true), (tab.Notice, tab.HasUnsavedChanges, tab.IsMerged(Merged)));
        Assert.Equal("LICENSE|README.md|docs/logo.png|docs/manual.md|src/Orders/Discount.cs|src/Orders/Invoice.cs|src/Orders/Order.cs|src/Orders/PriceCalculator.cs", ReadResult());
        Assert.Equal(
            Calculator.Replace("0.19m", "0.21m").Replace("order.Sum * (1 + tax)", "Math.Round(order.Sum * (1 + tax), 2)"), File.ReadAllText(Path.Combine(Merged, "src/Orders/PriceCalculator.cs")));
        Assert.Equal("class Order(string name);\r\n", File.ReadAllText(Path.Combine(Merged, "src/Orders/Order.cs")));

        // Once more, there is nothing to do.
        await tab.WriteCommand.ExecuteAsync(null);
        Assert.Equal("The folder for the result is already like that", tab.Notice);

        // With another version, only that file is replaced. It can be undone.
        await SelectAsync(tab, "Order.cs");
        tab.TakeLeftCommand.Execute(null);
        tab.SaveCommand.Execute(null);
        await WpfFixture.WaitUntilAsync(() => !tab.IsBusy && !tab.HasUnsavedChanges);
        Assert.Equal(["Replace: src\\Orders\\Order.cs"], Dialogs.Steps);
        Assert.Equal("class Order(int number);\r\n", File.ReadAllText(Path.Combine(Merged, "src/Orders/Order.cs")));
        Assert.StartsWith("Undo: Write the merged folder", tab.UndoText);
        await tab.UndoCommand.ExecuteAsync(null);
        Assert.Equal("class Order(string name);\r\n", File.ReadAllText(Path.Combine(Merged, "src/Orders/Order.cs")));
        await tab.RedoCommand.ExecuteAsync(null);
        Assert.Equal("class Order(int number);\r\n", File.ReadAllText(Path.Combine(Merged, "src/Orders/Order.cs")));
        Assert.Empty(Dialogs.Errors);
        Assert.Single(viewModel.Tabs);
    });

    [Fact]
    public Task MergesAFileInATabOfItsOwn() => WithShop(async (window, viewModel, tab) =>
    {
        await SelectAsync(tab, "Order.cs");
        Assert.Equal("Merge line by line…", tab.OpenText);
        await tab.OpenItemCommand.ExecuteAsync(null);
        var part = Assert.IsType<MergeViewModel>(viewModel.SelectedTab);
        await WpfFixture.WaitUntilAsync(() => part is { HasSession: true, IsBusy: false });
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "folder-merge-part");
        Assert.Equal(("Merge: Order.cs", "1 conflict to decide"), (part.Title, part.SummaryText));
        Assert.True(Find<TextBlock>(window, text => text.Name == "PartText" && text.DataContext == part).IsVisible);
        Assert.False(part.SaveComparisonCommand.CanExecute(null));

        // With markers in it, the file would be broken in the merged folder.
        await part.SaveCommand.ExecuteAsync(null);
        Assert.Contains("goes back to the folder merge once nothing is left to decide", Assert.Single(Dialogs.Errors));
        Dialogs.Errors.Clear();
        Assert.Equal("Decide", Row(tab, "Order.cs").Result);
        part.TakeLeftThenRightCommand.Execute(null);
        await part.SaveCommand.ExecuteAsync(null);
        Assert.StartsWith("The folder merge uses this file now", part.Notice);
        Assert.Equal(("Merged by you", MergeState.Decided), (Row(tab, "Order.cs").Result, Row(tab, "Order.cs").State));
        Assert.True(tab.HasUnsavedChanges);

        // The same file goes to the same tab, and closing that leads back.
        viewModel.SelectedTab = tab;
        await tab.OpenItemCommand.ExecuteAsync(null);
        Assert.Same(part, viewModel.SelectedTab);
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Same(tab, viewModel.SelectedTab);

        // Reading the folders again keeps what is done.
        tab.TakeLeftForOpenCommand.Execute(null);
        await tab.CompareCommand.ExecuteAsync(null);
        await WpfFixture.SettleAsync();
        Assert.Equal(("Order.cs", "Merged by you", true), (tab.Current!.Name, tab.Current.Result, tab.HasUnsavedChanges));
        await tab.WriteCommand.ExecuteAsync(null);
        Assert.Equal("Create it for the result?", Dialogs.Questions[^1]);
        Assert.Equal("class Order(int number);\r\nclass Order(string name);\r\n", File.ReadAllText(Path.Combine(Merged, "src/Orders/Order.cs")));
        Assert.Empty(Dialogs.Errors);
        Assert.Equal(nameof(TabKind.FolderMerge), Assert.Single(History.Read()).Kind);
    });

    [Fact]
    public Task KeepsAMergedFileWhenTheFolderMergeIsGone() => WithShop(async (_, viewModel, tab) =>
    {
        await SelectAsync(tab, "Order.cs");
        await tab.OpenItemCommand.ExecuteAsync(null);
        var part = Assert.IsType<MergeViewModel>(viewModel.SelectedTab);
        await WpfFixture.WaitUntilAsync(() => part is { HasSession: true, IsBusy: false });
        part.TakeRightCommand.Execute(null);

        // The left version changes, so this result is about something old.
        WriteVersions("src/Orders/Order.cs", "class Order(long number);\r\n", "class Order;\r\n", "class Order(string name);\r\n");
        File.SetLastWriteTimeUtc(Path.Combine(Mine, "src/Orders/Order.cs"), Noon.AddHours(99));
        await tab.CompareCommand.ExecuteAsync(null);
        await part.SaveCommand.ExecuteAsync(null);
        Assert.Contains("have been changed since the folders were compared", Assert.Single(Dialogs.Errors));
        Assert.Equal("Decide", Row(tab, "Order.cs").Result);
        Dialogs.Errors.Clear();

        // Without the folder merge, it is a merge like any other.
        await viewModel.CloseTabCommand.ExecuteAsync(tab);
        Dialogs.SaveFile = Path.Combine(Folder, "Order.cs");
        await part.SaveCommand.ExecuteAsync(null);
        Assert.Empty(Dialogs.Errors);
        Assert.Equal("class Order(string name);\r\n", File.ReadAllText(Dialogs.SaveFile));
        Assert.False(part.IsPart);
    });

    [Fact]
    public Task ShowsWhatWasChangedInAFile() => WithShop(async (_, viewModel, tab) =>
    {
        // Pictures cannot be merged, only compared.
        await OpensAsync("logo.png", "mine", "theirs");
        await OpensAsync("manual.md", "original", "theirs");
        await OpensAsync("README.md", "mine", "original");
        await OpensAsync("OldOrder.cs", "original", "theirs");
        await OpensAsync("Discount.cs", "mine", null);

        await SelectAsync(tab, "Order.cs");
        tab.CompareLeftWithRightCommand.Execute(null);
        Assert.Equal((Path.Combine(Mine, @"src\Orders\Order.cs"), Path.Combine(Theirs, @"src\Orders\Order.cs")), (viewModel.SelectedTab!.LeftPath, viewModel.SelectedTab.RightPath));
        viewModel.SelectedTab = tab;
        await SelectAsync(tab, "Discount.cs");
        Assert.False(tab.CompareLeftWithBaseCommand.CanExecute(null) || tab.CompareBaseWithRightCommand.CanExecute(null) || tab.CompareLeftWithRightCommand.CanExecute(null));

        async Task OpensAsync(string name, string left, string? right)
        {
            viewModel.SelectedTab = tab;
            await SelectAsync(tab, name);
            Assert.Equal(name == "logo.png" ? "Merge line by line…" : "Show what was changed", tab.OpenText);
            await tab.OpenItemCommand.ExecuteAsync(null);
            var opened = viewModel.SelectedTab;
            Assert.NotSame(tab, opened);
            await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
            Assert.StartsWith(Path.Combine(Folder, left), viewModel.SelectedTab.LeftPath);
            Assert.EndsWith(name, viewModel.SelectedTab.LeftPath);
            if (right is not null) Assert.StartsWith(Path.Combine(Folder, right), viewModel.SelectedTab.RightPath);
            else Assert.True(NoFile.Is(viewModel.SelectedTab.RightPath));
            Assert.Empty(Dialogs.Errors);
        }
    });

    [Fact]
    public Task MovesThroughTheListWithTheKeyboard() => WithShop(async (window, _, tab) =>
    {
        var list = Find<ListBox>(window, list => list.Name == "List" && list.IsVisible);
        int all = tab.Rows.Count;
        await SelectAsync(tab, "Order.cs");
        await PressAsync(Key.Left);
        Assert.Equal(("Orders", all), (tab.Current!.Name, tab.Rows.Count));
        await PressAsync(Key.Left);
        Assert.Equal(("Orders", all - 3), (tab.Current.Name, tab.Rows.Count));
        await PressAsync(Key.Left);
        Assert.Equal("src", tab.Current.Name);
        await PressAsync(Key.Enter);
        Assert.False(tab.Current.IsExpanded);
        await PressAsync(Key.Right);
        Assert.True(tab.Current.IsExpanded);

        // Whole folders can be decided at once.
        tab.TakeRightCommand.Execute(null);
        Assert.Equal("1 of 3 conflicts left to decide, 4 other changes", tab.SummaryText);
        Assert.True(tab.ResetCommand.CanExecute(null));
        tab.ResetCommand.Execute(null);
        Assert.Equal("3 conflicts to decide, 4 other changes", tab.SummaryText);

        // The next conflict opens the folder around it again.
        tab.CollapseAllCommand.Execute(null);
        Assert.Equal(["docs", "src", "README.md"], tab.Rows.Select(row => row.Name));
        tab.PreviousCommand.Execute(null);
        await WpfFixture.SettleAsync();
        Assert.Equal("logo.png", tab.Selection.Single().Name);
        Assert.Same(tab.Current, (Keyboard.FocusedElement as FrameworkElement)?.DataContext);
        tab.ExpandAllCommand.Execute(null);
        Assert.Equal(all, tab.Rows.Count);

        // Everything that is selected gets the same version.
        list.SelectAll();
        Assert.Equal($"{all} selected", tab.SelectionText);
        tab.TakeBaseCommand.Execute(null);
        Assert.Equal(0, tab.Rows.Count(row => row.State == MergeState.Open));
        Assert.Equal("Not there", Row(tab, "Discount.cs").Result);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "folder-merge-all-selected");

        Task PressAsync(Key key)
        {
            var target = (UIElement?)list.ItemContainerGenerator.ContainerFromItem(tab.Current) ?? list;
            target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list)!, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            return WpfFixture.SettleAsync();
        }
    });

    [Fact]
    public Task ShowsOnlySomeOfTheFiles() => WithShop(async (window, viewModel, tab) =>
    {
        Find<SegmentButton>(window, button => button.Name == "ConflictsButton" && button.IsVisible).IsChecked = true;
        Assert.Equal("logo.png=Decide|OldOrder.cs=Decide|Order.cs=Decide", Results(tab));
        Find<SegmentButton>(window, button => button.Name == "AllButton" && button.IsVisible).IsChecked = true;
        Assert.Contains("LICENSE=|", Results(tab));
        Assert.Equal("The same in all versions", Row(tab, "LICENSE").Describe());
        await SelectAsync(tab, "LICENSE");
        Assert.False(tab.TakeLeftCommand.CanExecute(null));

        // Only the changes are left, so the cursor goes somewhere else.
        Find<SegmentButton>(window, button => button.Name == "ChangesButton" && button.IsVisible).IsChecked = true;
        Assert.Equal("docs", tab.Current!.Name);

        // Names that are left out are not in the result either.
        await SelectAsync(tab, "logo.png");
        tab.TakeLeftCommand.Execute(null);
        tab.Filter = "-src";
        await tab.ApplyFilterCommand.ExecuteAsync(null);
        await WpfFixture.SettleAsync();
        Assert.Equal("logo.png=Left version|manual.md=Right version|README.md=Same on both sides", Results(tab));
        Assert.Equal("The conflict is decided, 2 other changes", tab.SummaryText);

        // A saved comparison brings back everything that is needed.
        Dialogs.Answer = question => Assert.IsType<SaveComparisonViewModel>(question).Name = "Shop";
        tab.SaveComparisonCommand.Execute(null);
        var saved = Assert.Single(Saved.Read());
        Assert.Equal((nameof(TabKind.FolderMerge), Mine, Original, Theirs, Merged, "-src"),
            (saved.Comparison.Kind, saved.Comparison.Left, saved.Comparison.Base, saved.Comparison.Right, saved.Comparison.Output, saved.Folders!.Filter));
        viewModel.AddTabCommand.Execute(null);
        var home = Assert.IsType<HomeViewModel>(viewModel.SelectedTab);
        home.Selected = home.Items.Single(item => item.Title == "Shop");
        home.OpenCommand.Execute(null);
        var again = Assert.IsType<FolderMergeViewModel>(viewModel.SelectedTab);
        await WpfFixture.WaitUntilAsync(() => again is { HasSession: true, IsBusy: false });
        Assert.Equal(("Shop", true, 5), (again.Title, again.IsSaved, again.Rows.Count));
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task AsksBeforeDecisionsAreLost() => WithShop(async (_, viewModel, tab) =>
    {
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Empty(Dialogs.Questions);
        viewModel.Start(StartRequest.Parse(["--merge", Mine, Original, Theirs, Merged]));
        Assert.False(viewModel.IsFinished);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderMergeViewModel { HasSession: true, IsBusy: false });
        tab = (FolderMergeViewModel)viewModel.SelectedTab!;
        Assert.Equal((Original, Merged), (tab.BasePath, tab.OutputPath));
        tab.TakeRightForOpenCommand.Execute(null);
        Assert.StartsWith("•", tab.Title);

        Dialogs.SaveChoice = SaveChoice.Cancel;
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Same(tab, viewModel.SelectedTab);

        // Another folder would start all over again.
        tab.RightPath = Original;
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Equal("Right version", Row(tab, "Order.cs").Result);
        tab.RightPath = Theirs;
        Assert.False(viewModel.IsFinished);

        Dialogs.SaveChoice = SaveChoice.Save;
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Empty(Dialogs.Errors);
        Assert.DoesNotContain(tab, viewModel.Tabs);
        Assert.True(viewModel.IsFinished);
        Assert.Contains("src/Legacy/OldOrder.cs", ReadResult());
    });

    [Fact]
    public Task TellsWhatCannotBeMerged() => ShowAsync(async (_, viewModel) =>
    {
        WriteShop();
        string file = Path.Combine(Mine, "LICENSE");
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.FolderMerge);
        var tab = Assert.IsType<FolderMergeViewModel>(viewModel.SelectedTab);
        Assert.Equal(("New folder merge", true), (tab.Title, tab.IsEmpty));
        tab.Drop([Mine], 0.1);
        tab.Drop([Original], 0.5);
        tab.Drop([file], 0.9);
        Assert.Equal((Mine, Original, file), (tab.LeftPath, tab.BasePath, tab.RightPath));
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Contains("not one of each", Assert.Single(Dialogs.Errors));
        Dialogs.Errors.Clear();

        // Without a base, every file with two versions is a conflict.
        tab.Drop([Mine, Theirs], 0);
        tab.BasePath = "";
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Equal("4 conflicts to decide, 3 other changes", tab.SummaryText);
        Assert.False(tab.TakeBaseCommand.CanExecute(null));

        // The result cannot be inside of a version.
        tab.TakeLeftForOpenCommand.Execute(null);
        Dialogs.Folder = Path.Combine(Mine, "docs");
        await tab.WriteCommand.ExecuteAsync(null);
        Assert.Contains("are inside each other", Assert.Single(Dialogs.Errors));
        Assert.Equal(Dialogs.Folder, tab.OutputPath);
        Assert.True(tab.HasUnsavedChanges);
    });

    [Fact]
    public Task SwitchesBetweenFilesAndFolders() => ShowAsync(async (_, viewModel) =>
    {
        WriteShop();
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.FolderMerge);
        var tab = viewModel.SelectedTab!;
        (tab.LeftPath, tab.RightPath, ((IMergeTab)tab).BasePath) = (Path.Combine(Mine, "README.md"), Path.Combine(Theirs, "README.md"), Path.Combine(Original, "README.md"));
        await tab.CompareCommand.ExecuteAsync(null);
        var files = Assert.IsType<MergeViewModel>(viewModel.SelectedTab);
        Assert.Equal((Path.Combine(Original, "README.md"), true), (files.BasePath, files.HasSession));
        Assert.Empty(Dialogs.Errors);
    });
}
