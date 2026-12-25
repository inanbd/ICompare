using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Folders;
using ICompare.Core.Settings;
using ICompare.Core.Tidying;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class FolderTabTests(WpfFixture wpf) : WindowTests(wpf)
{
    private static readonly DateTime Noon = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private string LeftRoot => Path.Combine(Folder, "Shop 1.0");
    private string RightRoot => Path.Combine(Folder, "Shop 2.0");

    /// <param name="hours">Modification time, relative to noon.</param>
    private void WriteSide(CompareSide side, string path, string text, double hours = 0) =>
        File.SetLastWriteTimeUtc(Write(Path.Combine(side == CompareSide.Left ? LeftRoot : RightRoot, path), text), Noon.AddHours(hours));

    private void WriteBoth(string path, string text)
    {
        WriteSide(CompareSide.Left, path, text);
        WriteSide(CompareSide.Right, path, text);
    }

    private void WriteProject()
    {
        WriteBoth("docs/manual.md", "# Manual");
        WriteBoth("docs/images/logo.svg", "<svg/>");
        WriteBoth("src/Orders/Order.cs", "class Order;");
        WriteSide(CompareSide.Left, "src/Orders/PriceCalculator.cs", "decimal taxRate = 0.19m;");
        WriteSide(CompareSide.Right, "src/Orders/PriceCalculator.cs", "decimal taxRate = 0.21m;\r\n// Discounts", 30);
        WriteSide(CompareSide.Right, "src/Orders/Discount.cs", "class Discount;", 30);
        WriteSide(CompareSide.Left, "src/Legacy/OldOrder.cs", "class OldOrder;");
        WriteSide(CompareSide.Left, "src/Legacy/OldTotals.cs", "class OldTotals;");
        WriteSide(CompareSide.Left, "src/Program.cs", "Console.WriteLine(1);", 5);
        WriteSide(CompareSide.Right, "src/Program.cs", "Console.WriteLine(22);");
        WriteBoth("LICENSE", "MIT");
        WriteSide(CompareSide.Left, "README.md", "Version 1.0");
        WriteSide(CompareSide.Right, "README.md", "Version 2.0 with discounts");
        foreach (string root in new[] { LeftRoot, RightRoot })
        {
            foreach (string folder in Directory.GetDirectories(root, "*", SearchOption.AllDirectories)) Directory.SetLastWriteTimeUtc(folder, Noon.AddHours(folder.EndsWith("docs") ? 3 : 1));
        }
    }

    private Task WithProject(Func<MainWindow, MainViewModel, FolderCompareViewModel, Task> test) => ShowAsync(async (window, viewModel) =>
    {
        WriteProject();
        await test(window, viewModel, await OpenAsync(viewModel));
    });

    private async Task<FolderCompareViewModel> OpenAsync(MainViewModel viewModel)
    {
        viewModel.Open(LeftRoot, RightRoot);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false });
        return (FolderCompareViewModel)viewModel.SelectedTab!;
    }

    private static FolderItem Find(FolderCompareViewModel tab, string name) =>
        FolderCompareSession.EnumerateItems(tab.Browser!.Session.Root).Single(item => item.Name == name);

    private static string ShowRows(FolderCompareViewModel tab) => string.Join(' ', tab.Browser!.Rows.Select(row => row.Item.Name));

    private static void DoubleClick(FolderSurface surface, FolderItem item)
    {
        surface.Press(surface.GetNamePosition(item, CompareSide.Left), 1, ModifierKeys.None);
        surface.Press(surface.GetNamePosition(item, CompareSide.Left), 2, ModifierKeys.None);
    }

    private void AssertNoErrors() => Assert.True(Dialogs.Errors.Count == 0, string.Join('\n', Dialogs.Errors));

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsFolders(string theme) => WithProject(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        tab.Browser!.Select(tab.Browser.FindRow(Find(tab, "PriceCalculator.cs")));
        await WpfFixture.SettleAsync();
        var surface = Find<FolderSurface>(window);
        surface.InvalidateVisual();
        await WpfFixture.SettleAsync();

        Assert.True(CountColors(WpfFixture.Capture(window, "folders-" + theme)) > 20, "The window looks empty.");
        Assert.Equal("Shop 1.0 ↔ Shop 2.0", tab.Title);
        Assert.Equal("3 different, 3 only on the left, 1 only on the right, 4 the same", tab.SummaryText);
        Assert.Equal("Different, the right file is newer", tab.SelectionText);
        Assert.Equal("docs src Legacy Orders Discount.cs Order.cs PriceCalculator.cs Program.cs LICENSE README.md", ShowRows(tab));
        AssertNoErrors();
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task EverySecondRowIsShaded(string theme) => WithProject(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        var surface = Find<FolderSurface>(window);
        Click(surface, tab, "LICENSE", CompareSide.Left);
        surface.InvalidateVisual();
        await WpfFixture.SettleAsync();
        var bitmap = WpfFixture.Capture(surface, window, "folders-stripes-" + theme);
        double scale = bitmap.PixelWidth / surface.ActualWidth, center = surface.ActualWidth / 2;

        // Next to the text: at the end of the left side, beside the sign in the middle, and at the end of the right side.
        foreach (double x in new[] { center - 30, center - 18, surface.ActualWidth - 6 })
        {
            // From the top: docs, src, Legacy, Orders, Discount.cs, Order.cs, PriceCalculator.cs, Program.cs, LICENSE, README.md.
            var (plain, striped) = (GetBrightness("docs", x), GetBrightness("src", x));
            Assert.InRange(theme == "dark" ? striped - plain : plain - striped, 4, 14);
            Assert.Equal((striped, striped), (GetBrightness("Orders", x), GetBrightness("Order.cs", x)));

            // Colours can still be told apart, and are striped as well.
            Assert.InRange(theme == "dark" ? GetBrightness("Program.cs", x) - GetBrightness("PriceCalculator.cs", x) : GetBrightness("PriceCalculator.cs", x) - GetBrightness("Program.cs", x), 4, 14);
        }

        // What is selected has the same colour in every row.
        var selected = GetColor("LICENSE", center - 30);
        Click(surface, tab, "Order.cs", CompareSide.Left);
        await WpfFixture.SettleAsync();
        bitmap = WpfFixture.Capture(surface, window, "folders-stripes-selected-" + theme);
        Assert.Equal(selected, GetColor("Order.cs", center - 30));

        Color GetColor(string name, double x)
        {
            byte[] pixel = new byte[4];
            double y = surface.GetNamePosition(Find(tab, name), CompareSide.Left).Y;
            bitmap.CopyPixels(new Int32Rect((int)(x * scale), (int)(y * scale), 1, 1), pixel, 4, 0);
            return Color.FromRgb(pixel[2], pixel[1], pixel[0]);
        }

        int GetBrightness(string name, double x)
        {
            var color = GetColor(name, x);
            return (color.R + color.G + color.B) / 3;
        }
    });

    [Fact]
    public Task CopiesTheSelectionAfterAPreview() => WithProject(async (window, _, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        surface.Press(surface.GetNamePosition(Find(tab, "Legacy"), CompareSide.Left), 1, ModifierKeys.None);
        surface.Press(surface.GetNamePosition(Find(tab, "PriceCalculator.cs"), CompareSide.Left), 1, ModifierKeys.Control);
        surface.Press(surface.GetNamePosition(Find(tab, "Order.cs"), CompareSide.Left), 1, ModifierKeys.Control);
        Assert.Equal("3 selected on the left", tab.SelectionText);
        Assert.Equal((true, false), (tab.CopyToRightCommand.CanExecute(null), tab.CopyToLeftCommand.CanExecute(null)));

        Dialogs.Confirms = false;
        await tab.CopyToRightCommand.ExecuteAsync(null);
        Assert.False(Directory.Exists(Path.Combine(RightRoot, "src", "Legacy")));

        Dialogs.Confirms = true;
        await tab.CopyToRightCommand.ExecuteAsync(null);
        var preview = Dialogs.Plans[1];
        Assert.Equal(["Copy 3 files (55 bytes) to the right."], preview.Facts);
        Assert.Contains("1 existing file will be replaced, 1 of them newer", Assert.Single(preview.Warnings));
        Assert.Equal((true, true, false), (preview.HasOldVersions, preview.IsUndoable, preview.LosesData));
        Assert.StartsWith("Keep the old versions for 7 days, so that this can be undone (", preview.UndoText);
        Assert.Equal(
            [@"New folder on right: src\Legacy", @"Copy to right: src\Legacy\OldOrder.cs", @"Copy to right: src\Legacy\OldTotals.cs", @"Replace on right: src\Orders\PriceCalculator.cs"],
            Dialogs.Steps);

        Assert.Equal("class OldOrder;", File.ReadAllText(Path.Combine(RightRoot, "src", "Legacy", "OldOrder.cs")));
        Assert.Equal("decimal taxRate = 0.19m;", File.ReadAllText(Path.Combine(RightRoot, "src", "Orders", "PriceCalculator.cs")));
        Assert.Equal(ItemStatus.Same, Find(tab, "Legacy").Status);
        Assert.Equal("3 files copied", tab.Notice);
        AssertNoErrors();
    });

    [Fact]
    public Task DeletesIntoTheRealRecycleBin() => WithProject(async (window, _, tab) =>
    {
        string marker = Guid.NewGuid().ToString();
        WriteSide(CompareSide.Right, "src/unique.txt", marker);
        await tab.CompareCommand.ExecuteAsync(null);
        var surface = Find<FolderSurface>(window);
        await WpfFixture.SettleAsync();
        surface.Press(surface.GetNamePosition(Find(tab, "unique.txt"), CompareSide.Right), 1, ModifierKeys.None);
        surface.Press(surface.GetNamePosition(Find(tab, "Program.cs"), CompareSide.Right), 1, ModifierKeys.Control);
        Assert.Equal(CompareSide.Right, tab.ActiveSide);
        await tab.DeleteCommand.ExecuteAsync(null);

        AssertNoErrors();
        Assert.Equal(["Move 2 files on the right to the Recycle Bin."], Assert.Single(Dialogs.Plans).Facts);
        Assert.False(File.Exists(Path.Combine(RightRoot, "src", "unique.txt")));
        Assert.False(File.Exists(Path.Combine(RightRoot, "src", "Program.cs")));
        Assert.True(File.Exists(Path.Combine(LeftRoot, "src", "Program.cs")));
        Assert.Equal(ItemStatus.LeftOnly, Find(tab, "Program.cs").Status);

        // Windows keeps the contents under another name that starts with $R.
        string bin = Path.Combine(Path.GetPathRoot(Folder)!, "$Recycle.Bin", WindowsIdentity.GetCurrent().User!.Value);
        string recycled = Assert.Single(Directory.GetFiles(bin, "$R*.txt"), path => File.ReadAllText(path) == marker);

        // From there, undo brings them back.
        Assert.Equal("This can be undone for 7 days.", Dialogs.Plans[0].UndoText);
        await tab.UndoCommand.ExecuteAsync(null);
        AssertNoErrors();
        Assert.Equal(marker, File.ReadAllText(Path.Combine(RightRoot, "src", "unique.txt")));
        Assert.Equal((false, false), (File.Exists(recycled), File.Exists(Path.Combine(bin, Path.GetFileName(recycled).Replace("$R", "$I")))));
        Assert.Equal(ItemStatus.RightOnly, Find(tab, "unique.txt").Status);
        Assert.True(Find(tab, "Program.cs").Exists(CompareSide.Right));

        // Redo puts them into the Recycle Bin again, from where they can come back once more.
        await tab.RedoCommand.ExecuteAsync(null);
        AssertNoErrors();
        Assert.Equal((false, false), (File.Exists(Path.Combine(RightRoot, "src", "unique.txt")), File.Exists(Path.Combine(RightRoot, "src", "Program.cs"))));
        Assert.Single(Directory.GetFiles(bin, "$R*.txt"), path => File.ReadAllText(path) == marker);
        await tab.UndoCommand.ExecuteAsync(null);
        AssertNoErrors();
        Assert.Equal(marker, File.ReadAllText(Path.Combine(RightRoot, "src", "unique.txt")));
        Assert.DoesNotContain(Directory.GetFiles(bin, "$R*.txt"), path => File.ReadAllText(path) == marker);
    });

    /// <summary>Every file and folder on both sides.</summary>
    private string ReadSides() => string.Join('\n', new[] { LeftRoot, RightRoot }.SelectMany(root => new DirectoryInfo(root).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        .OrderBy(info => info.FullName, StringComparer.Ordinal)
        .Select(info => info is FileInfo ? $"{info.FullName} {info.LastWriteTimeUtc:O} {File.ReadAllText(info.FullName)}" : info.FullName));

    [Fact]
    public Task UndoesWhatWasDoneInFolders() => WithProject(async (window, _, tab) =>
    {
        WriteSide(CompareSide.Right, "extra/deep/a.txt", "1");
        await tab.CompareCommand.ExecuteAsync(null);
        string before = ReadSides(), summary = tab.SummaryText;
        Assert.False(tab.UndoCommand.CanExecute(null));
        Assert.Equal("Undo (Ctrl+Z)", tab.UndoText);

        var surface = Find<FolderSurface>(window);
        await WpfFixture.SettleAsync();
        Click(surface, tab, "PriceCalculator.cs", CompareSide.Left);
        await tab.CopyToRightCommand.ExecuteAsync(null);
        Click(surface, tab, "LICENSE", CompareSide.Left);
        Dialogs.Answer = question => ((NameViewModel)question).Name = "LICENCE.txt";
        await tab.RenameCommand.ExecuteAsync(null);
        await tab.SynchronizeCommand.ExecuteAsync(SyncMode.MirrorToRight);
        AssertNoErrors();
        string after = ReadSides(), summaryAfter = tab.SummaryText;
        Assert.DoesNotContain("different", tab.SummaryText);
        Assert.StartsWith("Undo: Make the right side like the left side, today at ", tab.UndoText);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "folders-undo");

        // Ctrl+Z goes back step by step, but only if the user agrees.
        var key = window.InputBindings.OfType<KeyBinding>().Single(binding => binding.Key == Key.Z);
        string changed = ReadSides();
        Dialogs.Confirms = false;
        key.Command.Execute(null);
        Assert.Equal(changed, ReadSides());
        Dialogs.Confirms = true;
        foreach (string next in new[] { "Undo: Rename “LICENSE” to “LICENCE.txt”, ", "Undo: Copy to the right, ", "Undo (Ctrl+Z)" })
        {
            key.Command.Execute(null);
            await WpfFixture.WaitUntilAsync(() => tab is { IsBusy: false, IsComparing: false } && tab.UndoText.StartsWith(next, StringComparison.Ordinal));
            AssertNoErrors();
        }

        Assert.Equal(before, ReadSides());
        Assert.Equal(summary, tab.SummaryText);
        Assert.False(key.Command.CanExecute(null));

        // Ctrl+Y goes forward again in the same steps.
        var redo = window.InputBindings.OfType<KeyBinding>().Single(binding => binding.Key == Key.Y);
        Assert.StartsWith("Redo: Copy to the right, today at ", tab.RedoText);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "folders-redo");
        foreach (string next in new[] { "Redo: Rename “LICENSE” to “LICENCE.txt”, ", "Redo: Make the right side like the left side, ", "Redo (Ctrl+Y)" })
        {
            redo.Command.Execute(null);
            await WpfFixture.WaitUntilAsync(() => tab is { IsBusy: false, IsComparing: false } && tab.RedoText.StartsWith(next, StringComparison.Ordinal));
            AssertNoErrors();
        }

        Assert.Equal(after, ReadSides());
        Assert.Equal(summaryAfter, tab.SummaryText);
        Assert.Equal("Redone: Make the right side like the left side", tab.Notice);

        // After something new, there is nothing to do again.
        await tab.UndoCommand.ExecuteAsync(null);
        Assert.True(redo.Command.CanExecute(null));
        Dialogs.Answer = question => ((NameViewModel)question).Name = "README.txt";
        Click(surface, tab, "README.md", CompareSide.Left);
        await tab.RenameCommand.ExecuteAsync(null);
        AssertNoErrors();
        Assert.False(redo.Command.CanExecute(null));
    });

    [Theory]
    [InlineData(@"C:\Work\Shop", @"C:\Work\Shop")]
    [InlineData(@"C:\Users\someone\Documents\Work\Projects\Shop 1.0", @"C:\…\Documents\Work\Projects\Shop 1.0")]
    [InlineData(@"\\server\share\with many folders\and another one\Shop\", @"\\server\…\and another one\Shop")]
    [InlineData("sftp://someone@files.example.org:2222/var/www/shop", "sftp://someone@files.example.org:2222/…/shop")]
    [InlineData(@"C:\A single folder with a name that is longer than the room for it", @"C:\A single folder with a name that is longer than the room for it")]
    public void ShortensPathsInTheMiddle(string path, string expected) => Assert.Equal(expected, FolderTexts.Shorten(path));

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ListsWhatCanBeUndone(string theme) => WithProject(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        var surface = Find<FolderSurface>(window);
        Click(surface, tab, "LICENSE", CompareSide.Left);
        Dialogs.Answer = question => ((NameViewModel)question).Name = "LICENCE.txt";
        await tab.RenameCommand.ExecuteAsync(null);
        await tab.UndoCommand.ExecuteAsync(null);
        Click(surface, tab, "PriceCalculator.cs", CompareSide.Left);
        await tab.CopyToRightCommand.ExecuteAsync(null);
        await tab.SynchronizeCommand.ExecuteAsync(SyncMode.MirrorToRight);
        AssertNoErrors();

        var history = new UndoHistoryViewModel(Undo, Dialogs, tab.LastAction);
        Assert.Equal(["Make the right side like the left side: ", "Copy to the right: ", "Rename “LICENSE” to “LICENCE.txt”: Undone"], history.Actions.Select(action => $"{action.Title}: {action.State}"));
        Assert.Equal("Make the right side like the left side", history.Selected!.Title);
        Assert.Contains(new UndoDetail("New file", @"Right: src\Legacy\OldOrder.cs", Path.Combine(RightRoot, @"src\Legacy\OldOrder.cs")), history.Details);
        Assert.EndsWith(@"\Shop 2.0", history.Selected.ShortFolders);
        var dialog = new UndoWindow { DataContext = history, Owner = window, ThemeMode = window.ThemeMode };
        var clicking = dialog.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                WpfFixture.Capture(dialog, $"undo-history-{theme}");
                var (list, button) = (Find<ListBox>(dialog, list => list.Name == "ActionList"), Find<Button>(dialog, button => button.Name == "AcceptButton"));
                var redoButton = Find<Button>(dialog, button => button.Name == "RedoButton");
                list.SelectedIndex = 2;
                Assert.Equal((false, true), (button.IsEnabled, redoButton.IsEnabled));
                Assert.Equal(new UndoDetail("Renamed", "Left: LICENSE  →  Left: LICENCE.txt", $"{Path.Combine(LeftRoot, "LICENSE")}  →  {Path.Combine(LeftRoot, "LICENCE.txt")}"), Assert.Single(history.Details));
                list.SelectedIndex = 1;
                Assert.Equal((true, false), (button.IsEnabled, redoButton.IsEnabled));
                Assert.Equal("Replaced", Assert.Single(history.Details).Action);
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
            finally
            {
                if (dialog.IsVisible) dialog.Close();
            }
        }, DispatcherPriority.ApplicationIdle);
        Assert.True(dialog.ShowDialog());
        await clicking;

        // Any of them can be undone, and not only the last one.
        Dialogs.Answer = question => ((UndoHistoryViewModel)question).Selected = ((UndoHistoryViewModel)question).Actions[1];
        await tab.ShowUndoHistoryCommand.ExecuteAsync(null);
        AssertNoErrors();
        Assert.Equal("Undone: Copy to the right", tab.Notice);
        Assert.Equal(ItemStatus.RightNewer, Find(tab, "PriceCalculator.cs").Status);

        // The same window does it again.
        Dialogs.Answer = question =>
        {
            var again = (UndoHistoryViewModel)question;
            (again.Selected, again.IsRedo) = (again.Actions[1], true);
        };
        await tab.ShowUndoHistoryCommand.ExecuteAsync(null);
        AssertNoErrors();
        Assert.Equal("Redone: Copy to the right", tab.Notice);
        Assert.Equal(ItemStatus.Same, Find(tab, "PriceCalculator.cs").Status);

        Assert.True(history.ClearCommand.CanExecute(null));
        history.ClearCommand.Execute(null);
        Assert.True(history.IsEmpty);
        Assert.Empty(Undo.Read());
        Assert.Equal((false, false), (history.CanAccept, history.ClearCommand.CanExecute(null)));
    });

    [Fact]
    public Task MirrorsAndUpdates() => WithProject(async (_, _, tab) =>
    {
        Assert.False(tab.SynchronizeCommand.CanExecute(null));
        await tab.SynchronizeCommand.ExecuteAsync(SyncMode.UpdateBoth);
        Assert.Equal(["Copy 3 files (52 bytes) to the right.", "Copy 2 files (53 bytes) to the left."], Dialogs.Plans[0].Facts);
        Assert.Contains("not clear which one to keep", Dialogs.Plans[0].Warnings[^1]);
        Assert.Equal("1 different, 9 the same", tab.SummaryText);

        WriteSide(CompareSide.Right, "extra/a.txt", "1");
        await tab.CompareCommand.ExecuteAsync(null);
        await tab.SynchronizeCommand.ExecuteAsync(SyncMode.MirrorToRight);
        Assert.Equal(["Copy 1 file (11 bytes) to the right.", "Move 1 file and 1 folder on the right to the Recycle Bin."], Dialogs.Plans[1].Facts);
        Assert.Equal("10 the same", tab.SummaryText);
        Assert.Equal("Version 1.0", File.ReadAllText(Path.Combine(RightRoot, "README.md")));
        Assert.False(Directory.Exists(Path.Combine(RightRoot, "extra")));

        await tab.SynchronizeCommand.ExecuteAsync(SyncMode.MirrorToRight);
        Assert.Equal((2, "There is nothing to do."), (Dialogs.Plans.Count, tab.Notice));
        AssertNoErrors();
    });

    [Fact]
    public Task OpensFilesAndNoticesTheirChanges() => WithProject(async (window, viewModel, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        DoubleClick(surface, Find(tab, "Legacy"));
        Assert.Contains("OldOrder.cs", ShowRows(tab));
        await WpfFixture.SettleAsync();
        DoubleClick(surface, Find(tab, "OldOrder.cs"));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is TextCompareViewModel { HasSession: true, IsBusy: false });
        Assert.Equal("OldOrder.cs ↔ (no file)", viewModel.SelectedTab!.Title);
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Same(tab, viewModel.SelectedTab);

        viewModel.AddTabCommand.Execute(null);
        Assert.Equal(TabKind.Home, viewModel.SelectedTab!.Kind);
        viewModel.SelectedTab = tab;
        DoubleClick(surface, Find(tab, "Program.cs"));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is TextCompareViewModel { HasSession: true, IsBusy: false });
        var text = (TextCompareViewModel)viewModel.SelectedTab!;
        Assert.Equal(1, viewModel.Tabs.IndexOf(text));
        Assert.Equal("Program.cs", text.Title);
        text.CopyAllToRightCommand.Execute(null);
        await text.SaveCommand.ExecuteAsync(null);

        // Closing goes back to the folders, and not to the empty tab next to it.
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Same(tab, viewModel.SelectedTab);
        await WpfFixture.WaitUntilAsync(() => Find(tab, "Program.cs").Status == ItemStatus.Same);
        AssertNoErrors();
    });

    [Fact]
    public Task WorksWithTheKeyboard() => WithProject(async (window, _, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        Assert.Same(surface, FocusManager.GetFocusedElement(window));
        tab.CollapseAllCommand.Execute(null);
        Assert.Equal("docs src LICENSE README.md", ShowRows(tab));
        Press(surface, Key.Down);
        Press(surface, Key.Right);
        Assert.Equal("docs src Legacy Orders Program.cs LICENSE README.md", ShowRows(tab));
        surface.HandleKey(Key.End, ModifierKeys.Shift);
        Assert.Equal(6, tab.Browser!.SelectedCount);
        TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, surface, "l"));
        Assert.Equal("Legacy", tab.Browser.Current!.Name);
        TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, surface, "i"));
        Assert.Equal("LICENSE", tab.Browser.Current!.Name);

        tab.NextCommand.Execute(null);
        Assert.Equal("README.md", tab.Browser.Current!.Name);
        Assert.False(tab.NextCommand.CanExecute(null));
        tab.PreviousCommand.Execute(null);
        tab.PreviousCommand.Execute(null);
        Assert.Equal("PriceCalculator.cs", tab.Browser.Current!.Name);
        Assert.Equal("docs src Legacy Orders Discount.cs Order.cs PriceCalculator.cs Program.cs LICENSE README.md", ShowRows(tab));
        surface.HandleKey(Key.A, ModifierKeys.Control);

        // The tenth item exists only on the right.
        Assert.Equal((9, CompareSide.Left), (tab.Browser.SelectedCount, tab.ActiveSide));
        Press(surface, Key.Tab);
        Assert.Equal((1, CompareSide.Right), (tab.Browser.SelectedCount, tab.ActiveSide));
        surface.HandleKey(Key.A, ModifierKeys.Control);
        Assert.Equal((9, CompareSide.Right), (tab.Browser.SelectedCount, tab.ActiveSide));
        Assert.False(surface.HandleKey(Key.Tab, ModifierKeys.None));
        Assert.True(surface.HandleKey(Key.Tab, ModifierKeys.Shift));
        Assert.Equal(CompareSide.Left, tab.ActiveSide);
        await WpfFixture.SettleAsync();
        AssertNoErrors();
    });

    [Fact]
    public Task FiltersAndHidesEqualItems() => WithProject(async (window, _, tab) =>
    {
        tab.Shown = ItemFilter.Differences;
        Assert.Equal("src Legacy Orders Discount.cs PriceCalculator.cs Program.cs README.md", ShowRows(tab));

        var box = Find<TextBox>(window, box => box.Name == "FilterBox");
        box.Focus();
        box.Text = "*.cs;-legacy";
        Press(box, Key.Enter);
        await WpfFixture.WaitUntilAsync(() => tab.Browser!.Session.Options.Filter == "*.cs;-legacy" && tab is { IsBusy: false, IsComparing: false });
        Assert.Equal("src Orders Discount.cs PriceCalculator.cs Program.cs", ShowRows(tab));
        Assert.Equal("2 different, 1 only on the right, 1 the same", tab.SummaryText);

        tab.Mode = FolderCompareMode.Contents;
        await WpfFixture.WaitUntilAsync(() => tab.Browser!.Session.Options.Mode == FolderCompareMode.Contents && tab is { IsBusy: false, IsComparing: false });
        AssertNoErrors();
    });

    [Fact]
    public Task KeepsItsPlaceInLongLists() => ShowAsync(async (window, viewModel) =>
    {
        for (int i = 0; i < 400; i++)
        {
            WriteBoth($"file {i:000}.txt", "same");
            if (i % 10 == 0) WriteSide(CompareSide.Right, $"file {i:000}.txt", "different");
        }

        var tab = await OpenAsync(viewModel);
        var surface = Find<FolderSurface>(window);
        tab.Browser!.GoTo(Find(tab, "file 300.txt"));
        await WpfFixture.SettleAsync();
        double offset = tab.Browser.CurrentRow - surface.TopRow;
        Assert.InRange(offset, 1, surface.ViewportRows - 2);
        tab.Shown = ItemFilter.Differences;
        Assert.Equal((40, "file 300.txt"), (tab.Browser.Rows.Count, tab.Browser.Current!.Name));
        Assert.InRange(tab.Browser.CurrentRow, surface.TopRow, surface.TopRow + surface.ViewportRows - 1);
        tab.Shown = ItemFilter.All;
        await tab.CompareCommand.ExecuteAsync(null);
        await WpfFixture.SettleAsync();
        Assert.Equal("file 300.txt", tab.Browser.Current!.Name);
        Assert.InRange(tab.Browser.CurrentRow, surface.TopRow, surface.TopRow + surface.ViewportRows - 1);

        // Rows above the visible ones disappear, and the first visible one stays.
        surface.TopRow = 100;
        await WpfFixture.SettleAsync();
        tab.Shown = ItemFilter.Differences;
        Assert.Equal("file 100.txt", tab.Browser.Rows[(int)surface.TopRow].Item.Name);
        AssertNoErrors();
    });

    [Fact]
    public Task ChangesTheKindOfATab() => ShowAsync(async (window, viewModel) =>
    {
        WriteProject();
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Folders);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "start-folders");
        Dialogs.Folder = LeftRoot;
        viewModel.SelectedTab.BrowseLeftCommand.Execute(null);
        Assert.Equal((LeftRoot, TabKind.Folders, 1), (viewModel.SelectedTab.LeftPath, viewModel.SelectedTab.Kind, viewModel.Tabs.Count));

        // The paths decide in the end.
        viewModel.SelectedTab.LeftPath = Path.Combine(LeftRoot, "README.md");
        viewModel.SelectedTab.RightPath = Path.Combine(RightRoot, "README.md");
        await viewModel.SelectedTab.CompareCommand.ExecuteAsync(null);
        Assert.True(viewModel.SelectedTab is TextCompareViewModel { HasSession: true });

        viewModel.SelectedTab.RightPath = RightRoot;
        await viewModel.SelectedTab.CompareCommand.ExecuteAsync(null);
        Assert.Contains("two files or two folders", Assert.Single(Dialogs.Errors));
    });

    [Fact]
    public Task RefusesFoldersInsideEachOther() => ShowAsync(async (_, viewModel) =>
    {
        WriteProject();
        viewModel.Open(LeftRoot, Path.Combine(LeftRoot, "src"));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false });
        var tab = (FolderCompareViewModel)viewModel.SelectedTab!;
        await tab.SynchronizeCommand.ExecuteAsync(SyncMode.MirrorToRight);
        Assert.Empty(Dialogs.Plans);
        Assert.Contains("inside the other", Assert.Single(Dialogs.Errors));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AsksBeforeChangingFiles(bool accept) => WithProject(async (window, _, tab) =>
    {
        WriteSide(CompareSide.Right, "extra/a.txt", "1");
        await tab.CompareCommand.ExecuteAsync(null);
        var plan = FolderPlan.Synchronize(tab.Browser!.Session.Root, SyncMode.MirrorToRight);
        var dialog = new PlanWindow { DataContext = new PlanPreview("Make the right side like the left side", "Synchronise", plan, _ => true, undo: accept ? Undo : null), Owner = window };
        string clicked = accept ? "AcceptButton" : "CancelButton";
        var clicking = dialog.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (accept) WpfFixture.Capture(dialog, "preview");
                Assert.Equal((accept, false), (Find<CheckBox>(dialog, box => box.Name == "UndoBox").IsVisible, Find<TextBlock>(dialog, text => text.Name == "UndoHint").IsVisible));

                // Files that can be restored are no reason to hesitate.
                Assert.Equal(accept ? "AcceptButton" : "CancelButton", (FocusManager.GetFocusedElement(dialog) as Button)?.Name);
            }
            finally
            {
                IInvokeProvider button = new ButtonAutomationPeer(Find<Button>(dialog, button => button.Name == clicked));
                button.Invoke();
            }
        }, DispatcherPriority.ContextIdle);
        Assert.Equal(accept, dialog.ShowDialog());
        await clicking;
    });

    [Fact]
    public Task MenusFindTheirCommands() => WithProject(async (window, _, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        surface.Press(surface.GetNamePosition(Find(tab, "Order.cs"), CompareSide.Left), 1, ModifierKeys.None);
        await OpenMenuAsync(surface);
        Assert.All(GetLines(surface.ContextMenu), item => Assert.True(item.HasItems || item.Command is not null, $"{item.Header}"));
        Assert.All(GetLines(surface.ContextMenu).Where(item => item.HasItems && item.Name != "ExplorerMenu").SelectMany(GetLines), item => Assert.True(item.Command is not null, $"{item.Header}"));
        surface.ContextMenu.IsOpen = false;

        var synchronize = Find<Menu>(window).Items.OfType<MenuItem>().Single();
        synchronize.IsSubmenuOpen = true;
        await WpfFixture.SettleAsync();
        Assert.All(synchronize.Items.OfType<MenuItem>(), item => Assert.True(item.IsEnabled && (item.Command == tab.SynchronizeCommand || item.Command == tab.AutomateCommand), $"{item.Header}"));
        synchronize.IsSubmenuOpen = false;
    });

    private static async Task OpenMenuAsync(FolderSurface surface)
    {
        surface.ContextMenu.PlacementTarget = surface;
        surface.ContextMenu.IsOpen = true;
        await WpfFixture.SettleAsync();
    }

    private static IEnumerable<MenuItem> GetLines(ItemsControl menu) => menu.Items.OfType<MenuItem>();

    /// <summary>What a menu offers. Lines that cannot be used are in brackets.</summary>
    private static string Describe(ItemsControl menu) => string.Join(", ", GetLines(menu).Select(item => item.IsEnabled ? $"{item.Header}" : $"({item.Header})"));

    private static void Click(FolderSurface surface, FolderCompareViewModel tab, string name, CompareSide side, ModifierKeys modifiers = ModifierKeys.None) =>
        surface.Press(surface.GetNamePosition(Find(tab, name), side), 1, modifiers);

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task OffersEverythingInAMenu(string theme) => WithProject(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        var surface = Find<FolderSurface>(window);
        surface.PressRight(surface.GetNamePosition(Find(tab, "Orders"), CompareSide.Left));
        await OpenMenuAsync(surface);
        var menu = surface.ContextMenu;
        Assert.True(CountColors(WpfFixture.Capture(menu, window, "folder-menu-" + theme)) > 10, "The menu looks empty.");
        Assert.Equal(
            "Compare contents…, Check for errors, Copy to right…, Move to right…, Copy to folder…, Move to folder…, Delete…, Rename…, Change date…, New folder…, Open in Explorer",
            string.Join(", ", GetLines(menu).Where(item => item.Icon is not null).Select(item => item.Header)));
        Assert.All(GetLines(menu).Select(item => item.Icon).OfType<Image>(), icon =>
        {
            // The icons are drawn as shapes, and their size is calculated from these.
            Assert.Equal(16, icon.ActualWidth, 0.01);
            Assert.Equal(16, icon.ActualHeight, 0.01);
        });
        Assert.True(((Image)GetLines(menu).Single(item => (string)item.Header == "Copy to right…").Icon).RenderTransform.Value.IsIdentity);
        Assert.Equal(
            "Close folder, Open subfolders, Close subfolders, Set as base folder, Set as base on other side, Open in new tab, Open with, Compare to…, Align with…, "
            + "Compare contents…, Check for errors, Copy to right…, Move to right…, Copy to folder…, Move to folder…, Delete…, Rename…, Attributes…, Change date…, Exclude, New folder…, "
            + "Copy file name, Ignored, Refresh selection, Synchronise, Open in Explorer, Explorer", Describe(menu));
        menu.IsOpen = false;

        // A file that is only on the right.
        surface.PressRight(surface.GetNamePosition(Find(tab, "Discount.cs"), CompareSide.Right));
        await OpenMenuAsync(surface);
        Assert.StartsWith("Open, (Open subfolders), (Close subfolders), (Set as base folder), (Set as base on other side), Open in new tab, Open with, ", Describe(menu));
        Assert.Contains("Copy to left…, Move to left…,", Describe(menu));
        Assert.Equal(-1, ((Image)GetLines(menu).Single(item => (string)item.Header == "Copy to left…").Icon).RenderTransform.Value.M11);
        WpfFixture.Capture(menu, window, "folder-menu-right-" + theme);
        Assert.Equal("Text, Table, Document, Picture, Hex, The usual program, Another program…", Describe(GetLines(menu).Single(item => (string)item.Header == "Open with")));
        menu.IsOpen = false;
        AssertNoErrors();
    });

    [Fact]
    public Task ShowsTheMenuOfExplorer() => WithProject(async (window, _, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        Click(surface, tab, "Program.cs", CompareSide.Left);
        await OpenMenuAsync(surface);
        var explorer = GetLines(surface.ContextMenu).Single(item => item.Name == "ExplorerMenu");
        explorer.IsSubmenuOpen = true;
        await WpfFixture.SettleAsync();
        string all = Describe(explorer);
        Assert.Contains("P_roperties", all);
        Assert.True(explorer.Items.Count > 5, all);
        Assert.False(explorer.Items[^1] is Separator);
        WpfFixture.Capture((FrameworkElement)VisualTreeHelper.GetParent((DependencyObject)explorer.Items[0]), window, "folder-menu-explorer");

        // Programs and Windows itself fill their submenus when they open.
        var nested = GetLines(explorer).FirstOrDefault(item => item.HasItems);
        if (nested is not null)
        {
            nested.IsSubmenuOpen = true;
            await WpfFixture.SettleAsync();
            Assert.All(GetLines(nested), item => Assert.NotEqual("", item.Header));
        }

        // It really does something: this is the usual way to copy a file for pasting it elsewhere.
        var copy = GetLines(explorer).Single(item => (string)item.Header == "_Copy");
        copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await WpfFixture.WaitUntilAsync(() => Clipboard.ContainsFileDropList());
        Assert.Equal(Path.Combine(LeftRoot, "src", "Program.cs"), Clipboard.GetFileDropList()[0]);
        surface.ContextMenu.IsOpen = false;
        AssertNoErrors();
    });

    [Fact]
    public Task NoticesWhatOtherProgramsDid() => WithProject(async (_, _, tab) =>
    {
        tab.Browser!.GoTo(Find(tab, "Program.cs"));
        tab.OpenWithProgramCommand.Execute(false);
        Assert.Equal("Open " + Path.Combine(LeftRoot, "src", "Program.cs"), Dialogs.Questions[^1]);
        WriteSide(CompareSide.Left, "src/Program.cs", "Console.WriteLine(22);");
        await tab.CheckForExternalChangesAsync();
        Assert.Equal(ItemStatus.Same, Find(tab, "Program.cs").Status);

        tab.Browser.GoTo(Find(tab, "Orders"));
        tab.ExpectChanges();
        File.Delete(Path.Combine(LeftRoot, "src", "Orders", "PriceCalculator.cs"));
        WriteSide(CompareSide.Left, "src/Orders/New.cs", "1");
        await tab.CheckForExternalChangesAsync();
        Assert.Equal((ItemStatus.RightOnly, ItemStatus.LeftOnly), (Find(tab, "PriceCalculator.cs").Status, Find(tab, "New.cs").Status));
        AssertNoErrors();
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ChoosesWhatToShow(string theme) => WithProject(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        SegmentButton all = Named<SegmentButton>("AllButton"), diffs = Named<SegmentButton>("DiffsButton"), same = Named<SegmentButton>("SameButton");
        Assert.True(all.IsChecked);
        string everything = ShowRows(tab);

        Click(diffs);
        Assert.Equal("src Legacy Orders Discount.cs PriceCalculator.cs Program.cs README.md", ShowRows(tab));
        Click(same);
        Assert.Equal("docs src Orders Order.cs LICENSE", ShowRows(tab));
        Assert.Equal((false, false, true), (all.IsChecked, diffs.IsChecked, same.IsChecked));
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, $"filter-same-{theme}");

        // The menu of the button in the middle narrows it down, and the button remembers the choice.
        var menuButton = Named<IconButton>("DiffsMenuButton");
        menuButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        var menu = menuButton.ContextMenu;
        await WpfFixture.WaitUntilAsync(() => menu.IsOpen);
        await WpfFixture.SettleAsync();
        var items = menu.Items.OfType<MenuItem>().ToList();
        Assert.Equal("All differences", items.Single(item => item.IsChecked).Header);
        Assert.All(items, item => Assert.NotNull(((Image)item.Icon).Source));
        await Task.Delay(500); // It slides open.
        WpfFixture.Capture(menu, window, $"filter-menu-{theme}");
        var rightOnly = items.Single(item => (string)item.Header == "Only on the right");
        rightOnly.Command.Execute(rightOnly.CommandParameter);
        menu.IsOpen = false;
        Assert.Equal("src Orders Discount.cs", ShowRows(tab));
        Assert.Equal((false, true, false), (all.IsChecked, diffs.IsChecked, same.IsChecked));
        Assert.Equal("Diffs: right only", diffs.Content);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, $"filter-right-only-{theme}");
        Click(all);
        Assert.Equal(everything, ShowRows(tab));
        Click(diffs);
        Assert.Equal("src Orders Discount.cs", ShowRows(tab));
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Equal("src Orders Discount.cs", ShowRows(tab));
        AssertNoErrors();

        T Named<T>(string name) where T : FrameworkElement => Find<T>(window, element => element.Name == name && element.IsVisible);

        static void Click(SegmentButton button) => ((ISelectionItemProvider)new RadioButtonAutomationPeer(button)).Select();
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task SortsByAClickOnAHeading(string theme) => WithProject(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        WriteBoth("app.config", "<configuration/>");
        WriteSide(CompareSide.Left, "notes.txt", "Only here, and the newest of all", 48);
        await tab.CompareCommand.ExecuteAsync(null);
        tab.CollapseAllCommand.Execute(null);
        await WpfFixture.SettleAsync();
        Assert.Equal("docs src app.config LICENSE notes.txt README.md", ShowRows(tab));

        // The headings can be clicked anywhere, and that does not select anything.
        var surface = Find<FolderSurface>(window);
        Click(surface, tab, "LICENSE", CompareSide.Left);
        surface.Press(surface.GetHeadingPosition(FolderColumn.Size, CompareSide.Right), 1, ModifierKeys.None);
        Assert.Equal("src docs notes.txt README.md app.config LICENSE", ShowRows(tab));
        Assert.Equal((CompareSide.Left, "LICENSE"), (tab.ActiveSide, tab.Browser!.GetSelectedItems().Single().Name));
        surface.Press(surface.GetHeadingPosition(FolderColumn.Size, CompareSide.Right), 1, ModifierKeys.None);
        Assert.Equal("docs src LICENSE app.config README.md notes.txt", ShowRows(tab));
        surface.Press(surface.GetHeadingPosition(FolderColumn.Name, CompareSide.Left), 1, ModifierKeys.None);
        surface.Press(surface.GetHeadingPosition(FolderColumn.Name, CompareSide.Right), 1, ModifierKeys.None);
        Assert.Equal("src docs README.md notes.txt LICENSE app.config", ShowRows(tab));

        surface.Press(surface.GetHeadingPosition(FolderColumn.Modified, CompareSide.Left), 1, ModifierKeys.None);
        surface.Hover(surface.GetHeadingPosition(FolderColumn.Size, CompareSide.Left));
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "folders-sorted-" + theme);
        surface.Hover(null);

        // The order stays when everything is compared again.
        Assert.StartsWith("docs src notes.txt ", ShowRows(tab));
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.StartsWith("docs src notes.txt ", ShowRows(tab));
        AssertNoErrors();
    });

    [Fact]
    public Task GoesDeeperIntoFolders() => WithProject(async (window, viewModel, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        tab.CollapseAllCommand.Execute(null);
        Click(surface, tab, "docs", CompareSide.Left);
        Click(surface, tab, "src", CompareSide.Left, ModifierKeys.Control);
        tab.ExpandSelectionCommand.Execute(null);
        Assert.Equal(15, tab.Browser!.Rows.Count);
        tab.CollapseSelectionCommand.Execute(null);
        Assert.Equal("docs src LICENSE README.md", ShowRows(tab));
        Assert.False(tab.SetAsBaseCommand.CanExecute(null));

        Click(surface, tab, "src", CompareSide.Left);
        tab.OpenInNewTabCommand.Execute(null);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab != tab && viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false });
        Assert.Equal((Path.Combine(LeftRoot, "src"), Path.Combine(RightRoot, "src"), 2), (viewModel.SelectedTab!.LeftPath, viewModel.SelectedTab.RightPath, viewModel.Tabs.Count));
        await viewModel.CloseTabCommand.ExecuteAsync(null);

        await tab.SetAsBaseCommand.ExecuteAsync(null);
        Assert.Equal((Path.Combine(LeftRoot, "src"), RightRoot), (tab.LeftPath, tab.RightPath));

        // The other side still shows the whole project, with its own "Orders" further down.
        tab.Browser!.GoTo(tab.Browser.Session.Root.Children.Single(item => item.Name == "Orders"));
        await tab.SetAsOtherBaseCommand.ExecuteAsync(null);
        Assert.Equal((Path.Combine(LeftRoot, "src"), Path.Combine(LeftRoot, "src", "Orders")), (tab.LeftPath, tab.RightPath));
        AssertNoErrors();
    });

    [Fact]
    public Task OpensFilesInAnyView() => WithProject(async (window, viewModel, tab) =>
    {
        Click(Find<FolderSurface>(window), tab, "README.md", CompareSide.Left);
        tab.OpenWithCommand.Execute(TabKind.Hex);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is HexCompareViewModel { HasSession: true, IsBusy: false });
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Same(tab, viewModel.SelectedTab);
        await WpfFixture.WaitUntilAsync(() => !tab.IsBusy);
        tab.OpenInNewTabCommand.Execute(null);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is TextCompareViewModel { HasSession: true, IsBusy: false });
        AssertNoErrors();
    });

    [Fact]
    public Task LetsTheUserClickASecondItem() => WithProject(async (window, viewModel, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        Click(surface, tab, "PriceCalculator.cs", CompareSide.Left);
        tab.AlignCommand.Execute(null);
        await WpfFixture.SettleAsync();
        Assert.True(Find<TextBlock>(window, text => text.Name == "PickText").IsVisible);
        Assert.Equal("Click the item on the right that belongs to 'PriceCalculator.cs', in 'Orders'", tab.PickPrompt);
        WpfFixture.Capture(window, "folders-align");
        Click(surface, tab, "README.md", CompareSide.Right);
        Assert.Contains("in the same folder", tab.Notice);
        Assert.True(tab.IsPicking);
        Click(surface, tab, "Discount.cs", CompareSide.Right);
        await WpfFixture.WaitUntilAsync(() => tab is { IsPicking: false, IsBusy: false, IsComparing: false });
        var pair = tab.Browser!.Current!;
        Assert.Equal(("PriceCalculator.cs", "Discount.cs"), (pair.LeftName, pair.RightName));

        // It stays a pair when everything is read again, and also when the sides are swapped.
        await tab.CompareCommand.ExecuteAsync(null);
        await tab.SwapCommand.ExecuteAsync(null);
        Assert.Equal(("Discount.cs", "PriceCalculator.cs"), (Find(tab, "Discount.cs").LeftName, Find(tab, "Discount.cs").RightName));
        await tab.SwapCommand.ExecuteAsync(null);
        tab.Browser!.GoTo(((FolderNode)Find(tab, "Orders")).Children.Single(item => item.RightName == "Discount.cs"));
        Assert.Equal("Take the pair apart", tab.AlignText);
        await tab.AlignCommand.ExecuteAsync(null);
        Assert.Equal("PriceCalculator.cs", Find(tab, "PriceCalculator.cs").RightName);

        // Comparing works with any two files.
        Click(surface, tab, "Order.cs", CompareSide.Right);
        tab.CompareToCommand.Execute(null);
        Press(surface, Key.Down);
        Press(surface, Key.Enter);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is TextCompareViewModel { HasSession: true, IsBusy: false });
        Assert.Equal("Order.cs ↔ PriceCalculator.cs", viewModel.SelectedTab!.Title);
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        tab.CompareToCommand.Execute(null);
        tab.CancelPickingCommand.Execute(null);
        Assert.False(tab.IsPicking);
        AssertNoErrors();
    });

    [Fact]
    public Task MovesFiles() => WithProject(async (window, _, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        Click(surface, tab, "Legacy", CompareSide.Left);
        await tab.MoveSelectionCommand.ExecuteAsync(null);
        Assert.Equal(["Move 2 files (31 bytes) to the right."], Dialogs.Plans[0].Facts);
        Assert.Equal([@"New folder on right: src\Legacy", @"Move to right: src\Legacy\OldOrder.cs", @"Move to right: src\Legacy\OldTotals.cs"], Dialogs.Steps);
        Assert.Equal(("2 files moved", ItemStatus.RightOnly), (tab.Notice, Find(tab, "Legacy").Status));
        Assert.False(Directory.Exists(Path.Combine(LeftRoot, "src", "Legacy")));

        string other = Dialogs.Folder = Directory.CreateDirectory(Path.Combine(Folder, "other")).FullName;
        Click(surface, tab, "Discount.cs", CompareSide.Right);
        Click(surface, tab, "README.md", CompareSide.Right, ModifierKeys.Control);
        await tab.CopyToFolderCommand.ExecuteAsync(null);
        Assert.Equal([$"Copy 2 files (41 bytes) to '{other}'."], Dialogs.Plans[1].Facts);
        Assert.Equal(["Copy: Discount.cs", "Copy: README.md"], Dialogs.Steps);
        await tab.CopyToFolderCommand.ExecuteAsync(null);
        Assert.Contains("already there", tab.Notice);

        // Into one of the compared folders, which then shows the file.
        Dialogs.Folder = Path.Combine(LeftRoot, "docs");
        Click(surface, tab, "Discount.cs", CompareSide.Right);
        await tab.MoveToFolderCommand.ExecuteAsync(null);
        Assert.Equal(("docs", ItemStatus.LeftOnly), (Find(tab, "Discount.cs").Parent!.Name, Find(tab, "Discount.cs").Status));
        AssertNoErrors();
    });

    [Fact]
    public Task RenamesAndCreatesFolders() => WithProject(async (window, _, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        Assert.False(tab.RenameCommand.CanExecute(null));
        tab.Browser!.SetExpandedInside([Find(tab, "Legacy")], true);
        Click(surface, tab, "OldOrder.cs", CompareSide.Left);
        Dialogs.Answer = question =>
        {
            var name = (NameViewModel)question;
            Assert.Equal(("OldOrder.cs", 8, false), (name.Name, name.SelectionLength, name.CanAccept));
            name.Name = "Order.cs";
        };
        await tab.RenameCommand.ExecuteAsync(null);
        Assert.Equal(("Order.cs", "Legacy"), (tab.Browser.Current!.Name, tab.Browser.Current.Parent!.Name));
        Assert.True(File.Exists(Path.Combine(LeftRoot, "src", "Legacy", "Order.cs")));

        // Next to the file, and only on this side.
        Dialogs.Answer = question => ((NameViewModel)question).Name = "Archive";
        await tab.NewFolderCommand.ExecuteAsync(null);
        Assert.Equal("In " + Path.Combine(LeftRoot, "src", "Legacy"), Dialogs.Questions[^1]);
        Assert.Equal(("Archive", ItemStatus.LeftOnly), (tab.Browser.Current!.Name, tab.Browser.Current.Status));
        AssertNoErrors();
        await tab.NewFolderCommand.ExecuteAsync(null);
        Assert.Contains("already a file or folder", Assert.Single(Dialogs.Errors));
    });

    [Fact]
    public Task ChangesDatesAndAttributes() => WithProject(async (window, _, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        Click(surface, tab, "Program.cs", CompareSide.Left);
        Click(surface, tab, "Orders", CompareSide.Left, ModifierKeys.Control);
        Dialogs.Answer = question =>
        {
            var date = (DateViewModel)question;
            Assert.True(date is { HasFolders: true, HasOtherSide: true, Description: "2 items on the left" });
            (date.Choice, date.IncludesContents) = (DateChoice.OtherSide, true);
        };
        await tab.ChangeDateCommand.ExecuteAsync(null);
        Assert.Equal(Noon.AddHours(30), File.GetLastWriteTimeUtc(Path.Combine(LeftRoot, "src", "Orders", "PriceCalculator.cs")));
        Assert.Equal(Noon, File.GetLastWriteTimeUtc(Path.Combine(LeftRoot, "src", "Program.cs")));

        Click(surface, tab, "LICENSE", CompareSide.Left);
        Dialogs.Answer = question =>
        {
            var date = (DateViewModel)question;
            date.Choice = DateChoice.Other;
            date.Time = "nonsense";
            Assert.False(date.CanAccept);
            (date.Date, date.Time) = (new DateTime(2020, 2, 3), new TimeOnly(4, 5, 6).ToString("T", null));
        };
        await tab.ChangeDateCommand.ExecuteAsync(null);
        Assert.Equal(new DateTime(2020, 2, 3, 4, 5, 6), File.GetLastWriteTime(Path.Combine(LeftRoot, "LICENSE")));

        string readMe = Path.Combine(LeftRoot, "README.md");
        File.SetAttributes(readMe, FileAttributes.Hidden | FileAttributes.Archive);
        await tab.CompareCommand.ExecuteAsync(null);
        Click(surface, tab, "LICENSE", CompareSide.Left);
        Click(surface, tab, "README.md", CompareSide.Left, ModifierKeys.Control);
        Dialogs.Answer = question =>
        {
            var attributes = (AttributesViewModel)question;
            Assert.Equal([false, null, false, true], attributes.Choices.Select(choice => choice.IsSet));
            attributes.Choices[0].IsSet = true;
        };
        await tab.ChangeAttributesCommand.ExecuteAsync(null);
        Assert.Equal(FileAttributes.Hidden | FileAttributes.Archive | FileAttributes.ReadOnly, File.GetAttributes(readMe));
        Assert.Equal(FileAttributes.Archive | FileAttributes.ReadOnly, File.GetAttributes(Path.Combine(LeftRoot, "LICENSE")));

        // Or the folder could not be deleted after the test.
        foreach (string name in new[] { "README.md", "LICENSE" }) File.SetAttributes(Path.Combine(LeftRoot, name), FileAttributes.Normal);
        AssertNoErrors();
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task LeavesItemsOut(string theme) => WithProject(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        var surface = Find<FolderSurface>(window);
        Click(surface, tab, "README.md", CompareSide.Left);
        Click(surface, tab, "Legacy", CompareSide.Left, ModifierKeys.Control);
        await tab.ToggleIgnoredCommand.ExecuteAsync(null);
        Assert.Equal("2 different, 1 only on the right, 4 the same, 4 ignored", tab.SummaryText);
        Assert.True(tab.IsIgnored);
        await OpenMenuAsync(surface);
        Assert.True(GetLines(surface.ContextMenu).Single(item => (string)item.Header == "Ignored").IsChecked);
        WpfFixture.Capture(surface.ContextMenu, window, "folder-menu-ignored-" + theme);
        surface.ContextMenu.IsOpen = false;
        tab.Browser!.Select(0);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "folders-ignored-" + theme);
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Equal(ItemStatus.Ignored, Find(tab, "README.md").Status);
        tab.Browser!.GoTo(Find(tab, "README.md"));
        await tab.ToggleIgnoredCommand.ExecuteAsync(null);
        Assert.Equal(ItemStatus.Different, Find(tab, "README.md").Status);

        Click(surface, tab, "docs", CompareSide.Left);
        Click(surface, tab, "LICENSE", CompareSide.Left, ModifierKeys.Control);
        tab.CopyFilenameCommand.Execute(null);
        Assert.Equal($"{Path.Combine(LeftRoot, "docs")}\r\n{Path.Combine(LeftRoot, "LICENSE")}", Dialogs.Clipboard);
        await tab.ExcludeCommand.ExecuteAsync(null);
        Assert.Equal(@"-docs\;-LICENSE", tab.Filter);
        Assert.Equal("src Legacy Orders Discount.cs Order.cs PriceCalculator.cs Program.cs README.md", ShowRows(tab));
        AssertNoErrors();
    });

    [Fact]
    public Task WorksOnlyOnTheSelection() => WithProject(async (window, _, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        Click(surface, tab, "Orders", CompareSide.Left);
        await tab.SynchronizeSelectionCommand.ExecuteAsync(SyncMode.MirrorToRight);
        Assert.Equal("Make the right side like the left side, only the selected items", Dialogs.Plans[0].Title);
        Assert.Equal((ItemStatus.Same, ItemStatus.LeftOnly), (Find(tab, "Orders").Status, Find(tab, "Legacy").Status));

        // The same size and date, so that only reading it finds the difference.
        WriteSide(CompareSide.Right, "LICENSE", "BSD");
        Click(surface, tab, "LICENSE", CompareSide.Left);
        await tab.RefreshSelectionCommand.ExecuteAsync(null);
        Assert.Equal(ItemStatus.Same, Find(tab, "LICENSE").Status);
        await tab.CompareSelectionCommand.ExecuteAsync(null);
        Assert.Equal(ItemStatus.Same, Find(tab, "LICENSE").Status); // The user gave up.
        Dialogs.Answer = question => Assert.IsType<ContentsViewModel>(question);
        await tab.CompareSelectionCommand.ExecuteAsync(null);
        Assert.Equal(ItemStatus.Different, Find(tab, "LICENSE").Status);
        AssertNoErrors();
    });

    [Fact]
    public Task AsksHowToCompareContents() => WithProject(async (window, _, tab) =>
    {
        WriteSide(CompareSide.Left, "docs/manual.md", "# Manual\r\nOne\r\n");
        WriteSide(CompareSide.Right, "docs/manual.md", "# Manual\nOne\n");
        WriteSide(CompareSide.Left, "docs/old.md", "old");
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Equal(ItemStatus.Different, Find(tab, "manual.md").Status);
        Click(Find<FolderSurface>(window), tab, "docs", CompareSide.Left);
        ContentsViewModel? asked = null;
        Dialogs.Answer = question =>
        {
            asked = (ContentsViewModel)question;
            Assert.Equal((new SideSummary("3 files", "2 folders", "24 bytes"), new SideSummary("2 files", "2 folders", "19 bytes")), (asked.Left, asked.Right));
            Assert.Equal("2 files are on both sides and will be compared.", asked.CountText);
            Assert.Equal(ContentMethod.Bytes, asked.Method);
            asked.Method = ContentMethod.Text;
            asked.ShowsResult = asked.IsLastTime = true;
        };
        await tab.CompareSelectionCommand.ExecuteAsync(null);
        Assert.Equal((ItemStatus.Same, true), (Find(tab, "manual.md").Status, Find(tab, "manual.md").IsSameText));
        Assert.Equal("2 files compared.\n\n1 the same\n1 with the same text, but not equal byte by byte", Assert.Single(Dialogs.Messages));
        tab.Browser!.GoTo(Find(tab, "manual.md"));
        await WpfFixture.SettleAsync();
        Assert.Equal("The same text, but not equal byte by byte", tab.SelectionText);
        WpfFixture.Capture(window, "folders-same-text");

        // From now on, the last choice counts without a question.
        asked = null;
        await tab.CompareSelectionCommand.ExecuteAsync(null);
        Assert.Null(asked);
        Assert.Equal(2, Dialogs.Messages.Count);
        Assert.Equal(new ContentSettings { IsAsked = false, ShowsResult = true, Options = new ContentOptions { Method = ContentMethod.Text } }, Settings.Read().Contents);
        AssertNoErrors();
    });

    [Fact]
    public Task CanIgnoreCommentsInContents() => WithProject(async (window, _, tab) =>
    {
        WriteSide(CompareSide.Left, "docs/one.cs", "// The first one\na();\n");
        WriteSide(CompareSide.Right, "docs/one.cs", "// Another\na();\n");
        WriteSide(CompareSide.Left, "docs/two.cs", "b(1); // TODO\n");
        WriteSide(CompareSide.Right, "docs/two.cs", "b(2);\n");
        await tab.CompareCommand.ExecuteAsync(null);
        Click(Find<FolderSurface>(window), tab, "docs", CompareSide.Left);
        Dialogs.Answer = question => (((ContentsViewModel)question).Method, ((ContentsViewModel)question).IgnoreUnimportant) = (ContentMethod.Text, true);
        await tab.CompareSelectionCommand.ExecuteAsync(null);
        Assert.Equal((ItemStatus.Same, true), (Find(tab, "one.cs").Status, Find(tab, "one.cs").IsSameText));
        Assert.Equal(ItemStatus.Different, Find(tab, "two.cs").Status);

        // What is unimportant can change later, and that counts the next time.
        Settings.Change(settings => settings with { Unimportant = new UnimportantText { Comments = false } });
        Dialogs.Answer = question => Assert.True(((ContentsViewModel)question).IgnoreUnimportant);
        await tab.CompareSelectionCommand.ExecuteAsync(null);
        Assert.Equal(ItemStatus.Different, Find(tab, "one.cs").Status);
        AssertNoErrors();
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsWhatWillBeCompared(string theme) => WithProject(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        var question = new ContentsViewModel([Find(tab, "src"), Find(tab, "README.md")], new ContentSettings { Options = new ContentOptions { Method = ContentMethod.Text } });
        var dialog = new QuestionWindow { DataContext = question, Owner = window, ThemeMode = window.ThemeMode };
        var clicking = dialog.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                Assert.True(Find<ComboBox>(dialog, box => box.Name == "WhitespaceBox").IsEnabled);
                question.TidiesUp = true;
                dialog.UpdateLayout();
                Assert.True(Find<CheckBox>(dialog, box => box.Name == "OrderBox").IsVisible);
                WpfFixture.Capture(dialog, $"ask-contents-{theme}");
                Find<RadioButton>(dialog, button => button.Name == "ChecksumButton").IsChecked = true;
                Find<CheckBox>(dialog, box => box.Name == "LastTimeBox").IsChecked = true;
                Find<Button>(dialog, button => button.Name == "AcceptButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
            finally
            {
                if (dialog.IsVisible) dialog.Close();
            }
        }, DispatcherPriority.ApplicationIdle);
        Assert.True(dialog.ShowDialog());
        await clicking;
        Assert.Equal(new ContentSettings { IsAsked = false, Options = new ContentOptions { Method = ContentMethod.Checksum, Tidy = new TidyOptions() } }, question.GetChoice());

        // A folder on one side has nothing to be compared with.
        Assert.False(new ContentsViewModel([Find(tab, "Legacy")], new ContentSettings()).CanAccept);
        AssertNoErrors();
    });

    [Theory]
    [InlineData("name")]
    [InlineData("date")]
    [InlineData("attributes")]
    public Task AsksInASmallWindow(string kind) => ShowAsync(async (window, _) =>
    {
        QuestionViewModel question = kind switch
        {
            "name" => new NameViewModel("Rename", "New name on the left:", "Rename", "PriceCalculator.cs", isFile: true),
            "date" => new DateViewModel(@"C:\Shop 1.0\src", new DateTime(2026, 5, 1, 12, 0, 0), hasFolders: true, hasOtherSide: true),
            _ => new AttributesViewModel("2 items on the left", [FileAttributes.Archive, FileAttributes.Archive | FileAttributes.Hidden], hasFolders: true),
        };
        var dialog = new QuestionWindow { DataContext = question, Owner = window };
        var clicking = dialog.Dispatcher.InvokeAsync(() =>
        {
            var button = Find<Button>(dialog, button => button.Name == "AcceptButton");
            try
            {
                Assert.Equal(kind switch { "name" => typeof(TextBox), "date" => typeof(RadioButton), _ => typeof(CheckBox) }, Keyboard.FocusedElement?.GetType());
                WpfFixture.Capture(dialog, "ask-" + kind);
                if (question is NameViewModel name)
                {
                    var box = Find<TextBox>(dialog);
                    Assert.Equal("PriceCalculator", box.SelectedText);
                    Assert.False(button.IsEnabled);
                    box.Text = "Prices.cs";
                    Assert.Equal("Prices.cs", name.Name);
                }
                else if (question is DateViewModel date)
                {
                    Find<RadioButton>(dialog, choice => (string)choice.Content == "Another date").IsChecked = true;
                    Assert.Equal((DateChoice.Other, new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Local).ToUniversalTime()), (date.Choice, date.GetModifiedUtc()));
                }
                else
                {
                    Find<CheckBox>(dialog, box => (string)box.Content == "Read-only").IsChecked = true;
                    Assert.Equal((FileAttributes.ReadOnly | FileAttributes.Archive, FileAttributes.System), ((AttributesViewModel)question).GetChange());
                }

                dialog.UpdateLayout();
                Assert.True(button.IsEnabled);
                IInvokeProvider provider = new ButtonAutomationPeer(button);
                provider.Invoke();
            }
            catch
            {
                dialog.Close();
                throw;
            }
        }, DispatcherPriority.ContextIdle);
        bool? answer = dialog.ShowDialog();
        await clicking;
        Assert.True(answer);
    });
}
