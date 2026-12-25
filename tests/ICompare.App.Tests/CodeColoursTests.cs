using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.App.Controls;
using ICompare.App.Integration;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Integration;
using ICompare.Core.Settings;
using ICompare.Core.Syntax;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class CodeColoursTests(WpfFixture wpf) : WindowTests(wpf)
{
    private const string Page = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <title>Fruit &amp; more</title>
          <!-- The colours of the shop -->
          <style>
            h1, .price { color: #224466; margin: 0 1.5em; }
            /* Only on phones */
            @media (max-width: 600px) { .menu { display: none } }
          </style>
          <script>
            // Shows how many things are in the basket.
            function count(items) {
              const total = items.reduce((sum, item) => sum + item.count, 0);
              return `${total} ${total === 1 ? "thing" : "things"}`;
            }

            /* The basket is empty at first.
               It is filled when the page is there. */
            let basket = [];
          </script>
        </head>
        <body onload="show(basket)">
          <h1 class="title">Apples, pears and plums</h1>
          <p>Prices from <b>1.20</b> on, delivery is free.</p>
        </body>
        </html>
        """;

    /// <summary>How many pixels have exactly a colour that is only used for code.</summary>
    private static int CountColourful(FrameworkElement element) => FindColourful(element).Count;

    private static List<string> FindColourful(FrameworkElement element)
    {
        // ClearType gives the edges of black letters other colours, which could be the same as those of code.
        var mode = TextOptions.GetTextRenderingMode(element);
        TextOptions.SetTextRenderingMode(element, TextRenderingMode.Grayscale);
        element.UpdateLayout();
        var colors = DiffColors.For(element);
        var expected = Enum.GetValues<TokenKind>().Select(kind => ((SolidColorBrush)colors.GetText(kind)).Color).Select(color => 0xFF << 24 | color.R << 16 | color.G << 8 | color.B).ToHashSet();

        // Large, because small letters have nothing but edges.
        const int scale = 4;
        var bitmap = new RenderTargetBitmap((int)element.ActualWidth * scale, (int)element.ActualHeight * scale, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        TextOptions.SetTextRenderingMode(element, mode);
        var pixels = new int[bitmap.PixelWidth * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return [.. Enumerable.Range(0, pixels.Length).Where(i => expected.Contains(pixels[i])).Select(i => $"{pixels[i]:X8} at {i % bitmap.PixelWidth}, {i / bitmap.PixelWidth}")];
    }

    private async Task<TextCompareViewModel> CompareAsync(MainViewModel viewModel, string left, string leftText, string right, string rightText)
    {
        viewModel.Open(Write(left, leftText), Write(right, rightText));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
        await WpfFixture.SettleAsync();
        Assert.Empty(Dialogs.Errors);
        return Assert.IsType<TextCompareViewModel>(viewModel.SelectedTab);
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsCodeInColour(string theme) => ShowAsync(async (window, viewModel) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        string right = Page.Replace("pears", "cherries").Replace("1.5em", "2em").Replace("    // Shows how many", "    // Tells how many").Replace("    let basket = [];\n", "    let basket = [];\n    let guest = null;\n");
        var tab = await CompareAsync(viewModel, "before.html", Page, "after.html", right);
        tab.SelectedRow = 3;
        await WpfFixture.SettleAsync();
        Assert.Equal("HTML", tab.Syntax!.GetLanguage(CompareSide.Left)!.Name);
        Assert.Contains(tab.Syntax.GetTokens(CompareSide.Left, 17), token => token.Kind == TokenKind.Comment);
        WpfFixture.Capture(window, "code-" + theme);
    });

    [Fact]
    public Task FollowsTypingAndLeavesOtherTextAlone() => ShowAsync(async (window, viewModel) =>
    {
        const string Code = "int a;\nint b;\nint c;\n";
        var tab = await CompareAsync(viewModel, "a.cs", Code, "b.cs", Code);
        var surface = Find<DiffSurface>(window);
        int before = CountColourful(surface);
        Assert.True(before > 0);

        // Everything after the cursor becomes a comment.
        tab.Editor!.GoToLine(CompareSide.Right, 1);
        tab.Editor.Type("/*");
        await WpfFixture.SettleAsync();
        Assert.Equal(TokenKind.Comment, Assert.Single(tab.Syntax!.GetTokens(CompareSide.Right, 2)).Kind);
        Assert.Equal(TokenKind.Keyword, tab.Syntax.GetTokens(CompareSide.Left, 2)[0].Kind);

        tab = await CompareAsync(viewModel, "a.txt", Code, "b.txt", Code);
        surface = Find<DiffSurface>(window, surface => surface.IsVisible);
        Assert.Null(tab.Syntax!.GetLanguage(CompareSide.Left));
        Assert.Empty(FindColourful(surface));
    });

    [Fact]
    public Task AMergeIsInColourToo() => ShowAsync(async (window, viewModel) =>
    {
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Merge);
        var tab = Assert.IsType<MergeViewModel>(viewModel.SelectedTab);
        tab.LeftPath = Write("LOCAL", "int a; // left\nint b;\n");
        tab.BasePath = Write("BASE", "int a;\nint b;\n");
        tab.RightPath = Write("REMOTE", "int a;\nint b;\n");
        tab.OutputPath = Path.Combine(Folder, "result.cs");
        await tab.CompareCommand.ExecuteAsync(null);
        await WpfFixture.SettleAsync();
        Assert.Empty(Dialogs.Errors);
        foreach (var side in tab.Session!.Sides) Assert.Equal(TokenKind.Keyword, tab.Syntax!.GetTokens(side, 1)[0].Kind);
        Assert.True(CountColourful(Find<MergeSurface>(window)) > 0);
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task CanBeTurnedOffInATabOfTheSettings(string theme) => ShowAsync(async (window, viewModel) =>
    {
        const string Code = "/* A comment */\nstring text = \"text\";\nint number = 12;\n";
        var tab = await CompareAsync(viewModel, "a.cs", Code, "b.cs", Code);
        var surface = Find<DiffSurface>(window);
        int coloured = CountColourful(surface);

        var settings = new SettingsViewModel(Dialogs, new Appearance(new SettingsFile(Path.Combine(Folder, "theme.json"))),
            new ExplorerMenu(@"C:\none.exe", @"Software\ICompare tests\Classes"), new GitTool(@"C:\none.exe"), Settings, Update);
        var settingsWindow = new SettingsWindow { DataContext = settings, ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light };
        settingsWindow.Show();
        try
        {
            await WpfFixture.SettleAsync();
            double height = settingsWindow.ActualHeight;
            WpfFixture.Capture(settingsWindow, "settings-general-" + theme);
            Assert.True(Settings.Read().FindsProblems);
            ((IToggleProvider)new CheckBoxAutomationPeer(Find<CheckBox>(settingsWindow, box => box.Name == "ProblemsBox"))).Toggle();
            Assert.False(Settings.Read().FindsProblems);
            var tabs = Find<TabControl>(settingsWindow);
            tabs.SelectedItem = Find<TabItem>(settingsWindow, item => item.Name == "CodeTab");
            await WpfFixture.SettleAsync();
            Assert.True(settingsWindow.ActualHeight >= height - 1, "The window became smaller.");
            WpfFixture.Capture(settingsWindow, "settings-code-" + theme);
            var preview = Find<CodePreview>(settingsWindow);
            Assert.True(CountColourful(preview) > 0);
            var languages = Find<ListBox>(settingsWindow, list => list.Name == "LanguageList");
            Assert.Contains(languages.Items.Cast<KeyValuePair<string, string>>(), language => language is { Key: "C#", Value: ".cs  .csx" });

            // What is open changes at once.
            IToggleProvider box = new CheckBoxAutomationPeer(Find<CheckBox>(settingsWindow, box => box.Name == "ColoursBox"));
            Assert.Equal(System.Windows.Automation.ToggleState.On, box.ToggleState);
            box.Toggle();
            await WpfFixture.SettleAsync();
            Assert.Null(tab.Syntax);
            Assert.False(Settings.Read().ColoursCode);
            Assert.Equal(0, CountColourful(preview));
            Assert.Empty(FindColourful(surface));

            box.Toggle();
            await WpfFixture.SettleAsync();
            Assert.NotNull(tab.Syntax);
            Assert.True(Settings.Read().ColoursCode);
            Assert.Equal(coloured, CountColourful(surface));
        }
        finally
        {
            settingsWindow.Close();
        }
    });
}
