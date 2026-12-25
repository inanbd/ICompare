using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Folders;

namespace ICompare.App.Tests;

/// <summary>Comparing only files with some sizes and dates.</summary>
[Collection(nameof(WpfFixture))]
public sealed class FilterTests(WpfFixture wpf) : WindowTests(wpf)
{
    [Fact]
    public Task OnlyFilesOfTheLastDaysAreCompared() => ShowAsync(async (window, viewModel) =>
    {
        var now = DateTime.UtcNow;
        foreach (string side in new[] { "old", "new" })
        {
            foreach (string name in new[] { "src/app.cs", "src/data.bin", "docs/old.txt" }) Set(Write($"{side}/{name}", "text"), 90);
        }

        Set(Write("new/src/app.cs", "changed"), 2);
        Set(Write("new/src/data.bin", new string('x', 3_000_000)), 30);
        var tab = await OpenAsync();
        Button filters = Find<IconButton>(window, button => button.Name == "FiltersButton"), clear = Find<IconButton>(window, button => button.Name == "ClearFiltersButton");
        Assert.Equal((null, Visibility.Collapsed), (filters.Content, clear.Visibility));

        Dialogs.Answer = question => ((FilterViewModel)question).Limit = DateLimit.Within;
        await tab.ChooseFiltersCommand.ExecuteAsync(null);
        await WpfFixture.WaitUntilAsync(() => !tab.IsBusy && !tab.IsComparing);
        await WpfFixture.SettleAsync();
        Assert.Equal(["src", "app.cs"], tab.Browser!.Rows.Select(row => row.Item.Name));
        Assert.Equal(ItemStatus.RightNewer, tab.Browser.Rows[1].Item.Status);
        Assert.Equal(("last 7 days", Visibility.Visible), (filters.Content, clear.Visibility));
        WpfFixture.Capture(window, "folders-filtered");

        // The window shows what was chosen before, and leaving it changes nothing.
        Dialogs.Answer = question => Assert.Equal((DateLimit.Within, "7", TimeUnit.Days), (((FilterViewModel)question).Limit, ((FilterViewModel)question).Count, ((FilterViewModel)question).Unit));
        await tab.ChooseFiltersCommand.ExecuteAsync(null);
        Dialogs.Answer = null;
        await tab.ChooseFiltersCommand.ExecuteAsync(null);
        Assert.Equal("last 7 days", tab.DetailsText);

        Dialogs.Answer = question => (((FilterViewModel)question).Names, ((FilterViewModel)question).Limit, ((FilterViewModel)question).MinSize) = ("-docs", DateLimit.None, "100");
        await tab.ChooseFiltersCommand.ExecuteAsync(null);
        await WpfFixture.WaitUntilAsync(() => !tab.IsBusy && !tab.IsComparing);
        Assert.Equal((0, "-docs", "from 100 MB"), (tab.Browser!.Rows.Count, tab.Filter, tab.DetailsText));
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "folders-filtered-empty");

        await tab.ClearDetailsCommand.ExecuteAsync(null);
        await WpfFixture.WaitUntilAsync(() => !tab.IsBusy && !tab.IsComparing);
        Assert.Equal((null, "-docs"), (tab.DetailsText, tab.Filter));
        Assert.Equal(2, FolderCompareSession.EnumerateItems(tab.Browser!.Session.Root).Count(item => item is not FolderNode));
        Assert.Empty(Dialogs.Errors);

        static void Set(string file, int days) => File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-days));

        async Task<FolderCompareViewModel> OpenAsync()
        {
            viewModel.Open(Path.Combine(Folder, "old"), Path.Combine(Folder, "new"));
            await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false });
            return (FolderCompareViewModel)viewModel.SelectedTab!;
        }
    });

    [Fact]
    public void FiltersAreDescribedInAFewWords()
    {
        DateOnly first = new(2026, 5, 1), last = new(2026, 5, 3);
        foreach (var (filter, expected) in new (DetailFilter, string)[]
        {
            (new() { Limit = DateLimit.Within, Count = 1 }, "last day"),
            (new() { Limit = DateLimit.Within, Count = 3, Unit = TimeUnit.Months }, "last 3 months"),
            (new() { Limit = DateLimit.Before, Count = 1, Unit = TimeUnit.Years }, "older than 1 year"),
            (new() { Limit = DateLimit.Days, FirstDay = first }, $"since {first:d}"),
            (new() { Limit = DateLimit.Days, LastDay = last }, $"up to {last:d}"),
            (new() { Limit = DateLimit.Days, FirstDay = first, LastDay = first }, $"{first:d}"),
            (new() { Limit = DateLimit.Days, FirstDay = first, LastDay = last, MaxSize = 500 }, $"{first:d} – {last:d}, up to 500 bytes"),
            (new() { MinSize = 1024, MaxSize = 5L << 30 }, "1 KB – 5 GB"),
            (new() { MinSize = 1025 }, "from 1025 bytes"),
            (new(), ""),
        })
        {
            Assert.Equal(expected, FolderTexts.Describe(filter));
        }
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task FiltersAreChosenInAWindow(string theme) => ShowAsync(async (window, _) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        var filter = new DetailFilter { MinSize = 1_572_864, Limit = DateLimit.Within, Count = 2, Unit = TimeUnit.Weeks };
        var question = new FilterViewModel("*.cs", filter);
        Assert.Equal(filter, question.GetDetails());
        Assert.Equal((1.5.ToString(CultureInfo.CurrentCulture), 1L << 20, ""), (question.MinSize, question.MinUnit, question.MaxSize));
        var dialog = new QuestionWindow { DataContext = question, Owner = window, ThemeMode = window.ThemeMode };
        dialog.Show();
        try
        {
            await WpfFixture.SettleAsync();
            WpfFixture.Capture(dialog, "ask-filters-" + theme);
            Assert.Equal("2", Find<TextBox>(dialog, box => box.Name == "CountBox").Text);
            Find<ComboBox>(dialog, box => box.Name == "LimitBox").SelectedValue = DateLimit.Days;
            (question.FirstDay, question.LastDay) = (new DateTime(2026, 5, 2), new DateTime(2026, 5, 1));
            await WpfFixture.SettleAsync();
            Assert.Contains("after the last", Find<TextBlock>(dialog, text => text.Name == "MistakeText").Text);
            Assert.False(Find<Button>(dialog, button => button.Name == "AcceptButton").IsEnabled);
            WpfFixture.Capture(dialog, "ask-filters-days-" + theme);
            question.LastDay = new DateTime(2026, 5, 3);
            Assert.Equal((new DateOnly(2026, 5, 2), new DateOnly(2026, 5, 3)), (question.GetDetails().FirstDay, question.GetDetails().LastDay));

            Find<TextBox>(dialog, box => box.Name == "MaxSizeBox").Text = "one";
            Assert.Contains("has to be a number", question.Mistake);
            question.MaxSize = "1";
            Assert.Contains("larger than the first", question.Mistake);
            question.MaxUnit = 1L << 30;
            Assert.True(question.CanAccept);
            question.ClearCommand.Execute(null);
            Assert.Equal(("", true, DetailFilter.None), (question.Names, question.CanAccept, question.GetDetails()));
        }
        finally
        {
            dialog.Close();
        }
    });
}
