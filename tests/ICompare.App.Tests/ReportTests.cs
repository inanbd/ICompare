using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Xps.Packaging;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core.Settings;
using UglyToad.PdfPig;

namespace ICompare.App.Tests;

/// <summary>Saving and printing what a comparison has found.</summary>
[Collection(nameof(WpfFixture))]
public sealed class ReportTests(WpfFixture wpf) : WindowTests(wpf)
{
    private const string Old = """
        // Prices of the shop
        static decimal GetPrice(Product product, int count)
        {
            decimal price = product.Price * count;
            if (count > 10) price *= 0.9m; // A discount for large orders
            return Math.Round(price, 2);
        }

        static bool IsOpen(DayOfWeek day) => day != DayOfWeek.Sunday;
        """;

    private const string New = """
        // Prices of the shop
        static decimal GetPrice(Product product, int count)
        {
            decimal price = product.Price * count;
            if (count > 20) price *= 0.85m; // A discount for large orders
            else if (count > 10) price *= 0.9m;
            return Math.Round(price, 2);
        }
        """;

    /// <summary>Opens two files or folders and makes a report about them.</summary>
    /// <returns>The file.</returns>
    private async Task<string> SaveAsync(MainViewModel viewModel, string left, string right, ReportFormat format, bool showsAll = false, bool isPortrait = false, Action<ComparisonViewModel>? prepare = null)
    {
        viewModel.Open(left, right);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false } tab && tab.CreateReportCommand.CanExecute(null));
        prepare?.Invoke(viewModel.SelectedTab!);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab!.CreateReportCommand.CanExecute(null));
        Dialogs.Answer = question =>
        {
            var report = Assert.IsType<ReportViewModel>(question);
            (report.Format, report.ShowsAll, report.IsPortrait, report.Paper, report.OpensAfterwards) = (format, showsAll, isPortrait, PaperSize.A4, false);
        };
        Dialogs.ReportFolder = Directory.CreateDirectory(Path.Combine(Folder, "reports")).FullName;
        foreach (string old in Directory.GetFiles(Dialogs.ReportFolder)) File.Delete(old);
        await viewModel.SelectedTab!.CreateReportCommand.ExecuteAsync(null);
        Assert.Empty(Dialogs.Errors);
        return format == ReportFormat.Print ? "" : Assert.Single(Directory.GetFiles(Dialogs.ReportFolder));
    }

    private static string[] ReadPages(string path)
    {
        using var document = PdfDocument.Open(path, new ParsingOptions { UseLenientParsing = false });
        return [.. document.GetPages().Select(page => string.Join(' ', page.GetWords().Select(word => word.Text)))];
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task AsksWhatToMake(string theme) => RunAsync(async () =>
    {
        var question = new ReportViewModel("prices.cs", "Only the differences", new ReportSettings { Paper = PaperSize.A4 });
        var window = new QuestionWindow { DataContext = question, ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light };
        window.Show();
        await WpfFixture.SettleAsync();
        var accept = Find<Button>(window, button => button.Name == "AcceptButton");
        Assert.Equal("Save…", accept.Content);
        Assert.False(Find<ComboBox>(window, box => box.Name == "PaperBox").IsVisible);
        WpfFixture.Capture(window, "ask-report-" + theme);

        Find<RadioButton>(window, button => button.Name == "PdfButton").IsChecked = true;
        Find<RadioButton>(window, button => button.Name == "AllButton").IsChecked = true;
        await WpfFixture.SettleAsync();
        Assert.True(Find<ComboBox>(window, box => box.Name == "PaperBox").IsVisible);
        WpfFixture.Capture(window, "ask-report-pdf-" + theme);

        Find<RadioButton>(window, button => button.Name == "PrintButton").IsChecked = true;
        await WpfFixture.SettleAsync();
        Assert.Equal("Print…", accept.Content);
        Assert.True(Find<ComboBox>(window, box => box.Name == "OrientationBox").IsVisible);
        Assert.False(Find<CheckBox>(window, box => box.Name == "OpenBox").IsVisible);
        Assert.Equal((ReportFormat.Print, true), (question.GetChoice().Format, question.GetChoice().ShowsAll));
        window.Close();
    });

    [Fact]
    public Task SavesAWebPage() => ShowAsync(async (window, viewModel) =>
    {
        var button = Find<IconButton>(window, button => button.Name == "ReportButton");
        Assert.False(button.IsEnabled);
        viewModel.Open(Write(@"old\prices.cs", Old), Write(@"new\prices.cs", New));
        await WpfFixture.WaitUntilAsync(() => button.IsEnabled);

        // Without an answer, nothing happens.
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        await WpfFixture.SettleAsync();
        Assert.Contains("prices.cs", Dialogs.Questions[^1]);

        Dialogs.Answer = question => ((ReportViewModel)question).ShowsAll = true;
        Dialogs.ReportFolder = Directory.CreateDirectory(Path.Combine(Folder, "reports")).FullName;
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab!.Notice.StartsWith("Saved as ", StringComparison.Ordinal));

        string path = Assert.Single(Directory.GetFiles(Dialogs.ReportFolder));
        Assert.Equal($"prices.cs {DateTime.Now:yyyy-MM-dd}.html", Path.GetFileName(path));
        Assert.Equal($"Open {path}", Dialogs.Questions[^1]);
        Assert.Equal((ReportFormat.Html, true), (Settings.Read().Report.Format, Settings.Read().Report.ShowsAll));
        string html = File.ReadAllText(path);
        Assert.Contains("<h1>prices.cs</h1>", html);
        Assert.Contains("<p class=\"summary\">2 differences</p>", html);
        Assert.Contains("Not counted as differences: line endings.", html);
        Assert.Contains("SHA-256 ", html);
        Assert.Contains("if (count &gt; <mark>1</mark>0) price *= 0.<mark>9</mark>m;", html);
        WpfFixture.Keep(path, "report-text.html");
    });

    [Fact]
    public Task SavesATextAsPdf() => ShowAsync(async (_, viewModel) =>
    {
        string path = await SaveAsync(viewModel, Write(@"old\prices.cs", Old), Write(@"new\prices.cs", New), ReportFormat.Pdf, showsAll: true);
        WpfFixture.Keep(path, "report-text.pdf");
        string page = Assert.Single(ReadPages(path));
        Assert.Contains("Comparison of two text files prices.cs 2 differences", page);
        Assert.Contains("static decimal GetPrice(Product product, int count)", page);
        Assert.Contains("else if (count > 10) price *= 0.9m;", page);
        Assert.Contains("Page 1 of 1", page);
        using var document = PdfDocument.Open(path);
        Assert.Equal("prices.cs", document.Information.Title);
        Assert.InRange(document.GetPage(1).Width, 841, 842.5);
        Assert.Contains(document.GetPage(1).Letters, letter => letter.FontName!.Contains("Consolas", StringComparison.Ordinal));
        Assert.InRange(new FileInfo(path).Length, 5_000, 300_000);
    });

    [Fact]
    public Task WritesAllKindsOfLetters() => ShowAsync(async (_, viewModel) =>
    {
        const string Text = "Ελληνικά, русский, Zürich, naïve café, 5 €, a → b\n日本語のテキスト と 漢字\n한국어 텍스트\nשלום עולם\nمرحبا بالعالم\nहिन्दी पाठ\nภาษาไทย\ne\u0301 combined\n😀 smile\n\tone\ttwo\tthree\nbell \u0007 end\n";
        string path = await SaveAsync(viewModel, Write(@"old\letters.txt", Text), Write(@"new\letters.txt", Text.Replace("smile", "grin").Replace("עולם", "לכולם")), ReportFormat.Pdf, showsAll: true, isPortrait: true);
        WpfFixture.Keep(path, "report-letters.pdf");
        string page = Assert.Single(ReadPages(path)).Replace(" ", "");
        foreach (string part in new[] { "Ελληνικά,русский,Zürich,naïvecafé,5€,a→b", "日本語のテキストと漢字", "한국어텍스트", "😀grin", "onetwothree" }) Assert.Contains(part, page);
    });

    [Fact]
    public Task DividesLongTextsIntoPages() => ShowAsync(async (_, viewModel) =>
    {
        string sentence = string.Concat(Enumerable.Range(1, 3000).Select(i => $"word{i} "));
        string[] lines = [.. Enumerable.Range(1, 400).Select(i => $"This is line {i}.")];
        string left = string.Join('\n', lines) + "\n" + sentence, right = string.Join('\n', lines.Select((line, i) => i % 50 == 7 ? line + " New" : line)) + "\n" + sentence + "end";
        string path = await SaveAsync(viewModel, Write(@"old\long.txt", left), Write(@"new\long.txt", right), ReportFormat.Pdf, showsAll: true);
        WpfFixture.Keep(path, "report-long.pdf");
        string[] pages = ReadPages(path);
        Assert.InRange(pages.Length, 8, 25);
        for (int i = 0; i < pages.Length; i++) Assert.Contains($"Page {i + 1} of {pages.Length}", pages[i]);
        string all = string.Join(' ', pages);
        for (int i = 1; i <= 400; i++) Assert.Equal(2, System.Text.RegularExpressions.Regex.Count(all, $@"line {i}\."));
        for (int i = 1; i <= 3000; i += 7) Assert.Equal(2, System.Text.RegularExpressions.Regex.Count(all, $@"\bword{i}\b"));

        path = await SaveAsync(viewModel, Write(@"old\long.txt", left), Write(@"new\long.txt", right), ReportFormat.Pdf);
        Assert.Contains("equal lines", string.Join(' ', ReadPages(path)));
    });

    [Fact]
    public Task SavesFolders() => ShowAsync(async (_, viewModel) =>
    {
        foreach (string side in new[] { "old", "new" })
        {
            for (int i = 1; i <= 5; i++) Write($@"{side}\pictures\summer\photo {i}.txt", "same");
            Write($@"{side}\texts\letter.txt", side == "old" ? "Hello" : "Hello again");
        }

        Write(@"old\texts\only here.txt", "1");
        Write(@"new\more\deep\new file.txt", new string('x', 5000));
        string left = Path.Combine(Folder, "old"), right = Path.Combine(Folder, "new");
        string path = await SaveAsync(viewModel, left, right, ReportFormat.Html);
        WpfFixture.Keep(path, "report-folders.html");
        string html = File.ReadAllText(path);
        Assert.Contains("Comparison of two folders", html);
        Assert.Contains("7 files and 3 folders", html);
        Assert.Contains("letter.txt", html);
        Assert.Contains("new file.txt", html);
        Assert.DoesNotContain("photo 1.txt", html);

        path = await SaveAsync(viewModel, left, right, ReportFormat.Pdf, showsAll: true);
        WpfFixture.Keep(path, "report-folders.pdf");
        string page = Assert.Single(ReadPages(path));
        Assert.Contains("photo 5.txt", page);
        Assert.Contains("5 the same", page);
    });

    [Fact]
    public Task SavesTables() => ShowAsync(async (_, viewModel) =>
    {
        string left = Write(@"old\stock.csv", "Id,Product,Price,Stock\n1,Apples,2.50,120\n2,Pears,3.10,80\n3,Plums,4.00,15\n4,Figs,6.20,9\n");
        string right = Write(@"new\stock.csv", "Id,Product,Price,Stock\n1,Apples,2.50,120\n2,Pears,3.40,75\n4,Figs,6.20,9\n5,Cherries,8.90,30\n");
        string path = await SaveAsync(viewModel, left, right, ReportFormat.Html, showsAll: true, prepare: tab => ((TableCompareViewModel)tab).Matching = 1);
        WpfFixture.Keep(path, "report-table.html");
        Assert.Contains("Rows are matched by Id.", File.ReadAllText(path));
        path = await SaveAsync(viewModel, left, right, ReportFormat.Pdf, showsAll: true, prepare: tab => ((TableCompareViewModel)tab).Matching = 1);
        WpfFixture.Keep(path, "report-table.pdf");
        Assert.Contains("3.10 → 3.40 80 → 75", Assert.Single(ReadPages(path)));

        // More columns than a page has room for.
        string names = string.Join(',', Enumerable.Range(1, 60).Select(i => $"Column number {i}")), cells = string.Join(',', Enumerable.Range(1, 60).Select(i => $"cell{i}"));
        path = await SaveAsync(viewModel, Write(@"old\wide.csv", $"{names}\n{cells}\n"), Write(@"new\wide.csv", $"{names}\n{cells.Replace("cell40", "new40")}\n"), ReportFormat.Pdf);
        WpfFixture.Keep(path, "report-wide.pdf");
        string all = string.Join(' ', ReadPages(path));
        for (int i = 1; i <= 60; i++) Assert.Contains($"cell{i}", all);
        Assert.Contains("cell40 → new40", all);
    });

    [Fact]
    public Task SavesBytes() => ShowAsync(async (_, viewModel) =>
    {
        byte[] bytes = [.. Enumerable.Range(0, 2000).Select(i => (byte)(i * 7))];
        string left = Write(@"old\data.bin", ""), right = Write(@"new\data.bin", "");
        File.WriteAllBytes(left, bytes);
        bytes[700] = 1;
        File.WriteAllBytes(right, [.. bytes, 1, 2, 3]);
        foreach (bool isPortrait in new[] { false, true })
        {
            string path = await SaveAsync(viewModel, left, right, ReportFormat.Pdf, isPortrait: isPortrait);
            WpfFixture.Keep(path, isPortrait ? "report-bytes-portrait.pdf" : "report-bytes.pdf");
            string page = Assert.Single(ReadPages(path));
            Assert.Contains("byte by byte", page);
            Assert.Contains("equal bytes", page);
            Assert.Contains("02B0", page);
        }
    });

    [Fact]
    public Task SavesPictures() => ShowAsync(async (_, viewModel) =>
    {
        string left = Write(@"old\house.png", ""), right = Write(@"new\house.png", "");
        DrawHouse(left, Colors.Firebrick);
        DrawHouse(right, Colors.SteelBlue);
        string path = await SaveAsync(viewModel, left, right, ReportFormat.Html);
        WpfFixture.Keep(path, "report-picture.html");
        string html = File.ReadAllText(path);
        Assert.Equal(3, html.Split("<img ").Length - 1);
        Assert.Contains("Differences, 320 × 240", System.Net.WebUtility.HtmlDecode(html));

        path = await SaveAsync(viewModel, left, right, ReportFormat.Pdf);
        WpfFixture.Keep(path, "report-picture.pdf");
        using var document = PdfDocument.Open(path);
        Assert.Equal(3, document.GetPages().Sum(page => page.GetImages().Count()));
    });

    private static void DrawHouse(string path, Color door)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.BurlyWood, null, new Rect(60, 100, 200, 120));
            context.DrawGeometry(Brushes.Brown, null, Geometry.Parse("M 40,100 L 160,20 L 280,100 Z"));
            context.DrawRectangle(new SolidColorBrush(door), null, new Rect(140, 150, 40, 70));
        }

        var bitmap = new RenderTargetBitmap(320, 240, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    [Fact]
    public Task Prints() => ShowAsync(async (_, viewModel) =>
    {
        var printer = new XpsPrinter(Path.Combine(Folder, "printed.xps"));
        Dialogs.Printer = printer;
        await SaveAsync(viewModel, Write(@"old\prices.cs", Old), Write(@"new\prices.cs", New), ReportFormat.Print, showsAll: true);
        Assert.Equal("The report was sent to the printer.", viewModel.SelectedTab!.Notice);
        Assert.Equal("prices.cs", printer.Title);
        using var document = new XpsDocument(printer.Path, FileAccess.Read);
        Assert.Equal(1, document.GetFixedDocumentSequence().DocumentPaginator.PageCount);
        WpfFixture.Save(printer.FirstPage!, "report-printed");
    });

    [Fact]
    public Task TellsWhyAReportCannotBeSaved() => ShowAsync(async (_, viewModel) =>
    {
        viewModel.Open(Write(@"old\a.txt", "1"), Write(@"new\a.txt", "2"));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab!.CreateReportCommand.CanExecute(null));
        Dialogs.Answer = _ => { };
        Dialogs.ReportFolder = Path.Combine(Folder, "missing");
        await viewModel.SelectedTab!.CreateReportCommand.ExecuteAsync(null);
        Assert.Single(Dialogs.Errors);
        Assert.Equal("", viewModel.SelectedTab.Notice);
    });

    /// <summary>Prints into a file, with the same parts of Windows as for a real printer.</summary>
    private sealed class XpsPrinter(string path) : IReportPrinter
    {
        public string Path => path;

        public string? Title { get; private set; }

        public BitmapSource? FirstPage { get; private set; }

        public Size PageSize => new(1122.5, 793.7);

        public void Print(DocumentPaginator pages, string title)
        {
            Title = title;
            using (var document = new XpsDocument(path, FileAccess.ReadWrite)) XpsDocument.CreateXpsDocumentWriter(document).Write(pages);
            var bitmap = new RenderTargetBitmap(1684, 1191, 144, 144, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var context = background.RenderOpen()) context.DrawRectangle(Brushes.White, null, new Rect(PageSize));
            bitmap.Render(background);
            bitmap.Render(pages.GetPage(0).Visual);
            bitmap.Freeze();
            FirstPage = bitmap;
        }
    }
}
