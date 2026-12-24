using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Tests.Documents;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class DocumentTabTests(WpfFixture wpf) : WindowTests(wpf)
{
    private static readonly string[] Agreement =
    [
        "Rental Agreement",
        "This agreement is made between Harbour Properties (“the landlord”) and the person named in the last section (“the tenant”) "
            + "for the flat on the second floor of 14 Mill Lane, which consists of three rooms, a kitchen and a bathroom.",
        "Term",
        "The agreement starts on 1 March 2026 and runs for 12 months. After that, it goes on from month to month until one of the "
            + "parties ends it with a notice of 30 days.",
        "Rent",
        "The rent is 950 € per month. It is due on the first working day of every month and is paid by bank transfer.",
        "The landlord may raise the rent once a year, but not by more than 3 %, and has to announce this in writing two months before.",
        "Repairs",
        "The tenant reports damage without delay. The landlord repairs the heating, the water pipes and the roof at no charge.",
        "Pets",
        "Small animals such as fish and hamsters are allowed.",
    ];

    /// <summary>A new version with some changed words, a new paragraph and one that is gone.</summary>
    private static readonly string[] Changed =
    [
        .. Agreement[..3],
        Agreement[3].Replace("12 months", "24 months").Replace("30 days", "60 days"),
        Agreement[4],
        Agreement[5].Replace("950 €", "980 €"),
        .. Agreement[7..9],
        "Small repairs that cost less than 50 € are paid by the tenant, up to a total of 200 € in every year of the agreement.",
        .. Agreement[9..],
    ];

    private Task WithFiles(string left, string right, Func<MainWindow, DocumentCompareViewModel, DiffSurface, Task> test) =>
        ShowAsync(async (window, viewModel) =>
        {
            viewModel.Open(left, right);
            await WaitForAsync<DocumentCompareViewModel>(viewModel);
            await test(window, (DocumentCompareViewModel)viewModel.SelectedTab!, Find<DiffSurface>(window));
            Assert.Empty(Dialogs.Errors);
        });

    private static Task WaitForAsync<T>(MainViewModel viewModel) where T : ComparisonViewModel =>
        WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is T and { HasSession: true, IsBusy: false });

    private string WriteWord(string name, string[] paragraphs)
    {
        string path = Path.Combine(Folder, name);
        WordWriter.WriteText(path, paragraphs);
        return path;
    }

    private string WritePdf(string name, string[] paragraphs)
    {
        string path = Path.Combine(Folder, name);
        PdfWriter.WriteText(path, [.. paragraphs.Select(paragraph => paragraph.Replace("€", "EUR").Replace('“', '"').Replace('”', '"'))]);
        return path;
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsWordFilesAsText(string theme) =>
        WithFiles(WriteWord("Agreement 2025.docx", Agreement), WriteWord("Agreement 2026.docx", Changed), async (window, tab, surface) =>
        {
            Assert.True(surface.IsKeyboardFocused);
            window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
            await WpfFixture.SettleAsync();
            Assert.True(CountColors(WpfFixture.Capture(window, "document-" + theme)) > 20, "The window looks empty.");

            Assert.Equal("3 differences", tab.SummaryText);
            Assert.Equal(("Word  read-only", "Word  read-only"), (tab.LeftFormat, tab.RightFormat));
            Assert.True(Find<CheckBox>(window, box => box.Name == "NumbersBox").IsVisible);

            // Paragraphs take up several rows, and nothing is hidden at the right.
            Assert.Equal(0, surface.MaxHorizontalOffset);
            var last = surface.GetCharacterArea(CompareSide.Left, 1, Agreement[1].Length - 1);
            Assert.True(last.Right <= surface.ActualWidth / 2 && last.Y > surface.GetCharacterArea(CompareSide.Left, 1, 0).Y);
            Assert.Equal(surface.GetCharacterArea(CompareSide.Left, 1, 0).Y, surface.GetCharacterArea(CompareSide.Right, 1, 0).Y);

            tab.ShowOnlyDifferences = true;
            await WpfFixture.SettleAsync();
            Assert.False(tab.CopyToRightCommand.CanExecute(null));
            Assert.False(tab.HasUnsavedChanges);
        });

    [Fact]
    public Task TheMouseAndTheKeyboardFindTheirWayInBrokenLines() =>
        WithFiles(WriteWord("a.docx", Agreement), WriteWord("b.docx", Changed), async (_, tab, surface) =>
        {
            // The character that starts the second row of the second paragraph.
            double top = surface.GetCharacterArea(CompareSide.Left, 1, 0).Y;
            int second = Enumerable.Range(0, Agreement[1].Length).First(index => surface.GetCharacterArea(CompareSide.Left, 1, index).Y > top);
            surface.Press(At(surface, CompareSide.Left, 1, second + 3), 1, extend: false);
            Assert.Equal((1, second + 3), GetCaret());

            Press(surface, Key.Up);
            Assert.Equal((1, 3), GetCaret());
            Press(surface, Key.Down);
            Press(surface, Key.Down);
            Assert.Equal(1, GetCaret().Line);
            Assert.True(surface.GetCharacterArea(CompareSide.Left, 1, GetCaret().Column).Y > top + 20);

            // Drags over the end of a row.
            surface.Press(At(surface, CompareSide.Left, 1, second - 5), 1, extend: false);
            surface.DragTo(At(surface, CompareSide.Left, 1, second + 5));
            Assert.Equal(Agreement[1].Substring(second - 5, 10), tab.Editor!.GetSelectedText());
            surface.ReleaseMouseCapture();

            Type(surface, "x");
            Assert.Equal("The text of documents can only be compared, not changed.", tab.Notice);
            await WpfFixture.SettleAsync();

            (int Line, int Column) GetCaret() => (tab.Editor!.Selection.Caret.Line, tab.Editor.Selection.Caret.Column);
        });

    [Fact]
    public Task AnotherWidthKeepsTheTextWhereItIs()
    {
        string[] many = [.. Enumerable.Range(1, 300).Select(i => $"Paragraph {i}. " + Agreement[1 + i % 2 * 2])];
        string[] other = [.. many];
        other[199] = "Something else. " + other[199];
        return WithFiles(WriteWord("a.docx", many), WriteWord("b.docx", other), async (window, tab, surface) =>
        {
            Assert.Equal(199, tab.SelectedRow);
            double y = surface.GetCharacterArea(CompareSide.Left, 199, 0).Y;
            Assert.InRange(y, 0, surface.ActualHeight - 30);
            double rows = surface.MaxTopRow;

            await ResizeAsync(window, 900, UsualSize.Height);
            Assert.True(surface.MaxTopRow > rows);
            Assert.Equal(y, surface.GetCharacterArea(CompareSide.Left, 199, 0).Y);
            WpfFixture.Capture(window, "document-narrow");
        });
    }

    [Fact]
    public Task ComparesWordWithPdf() =>
        WithFiles(WriteWord("Agreement.docx", [.. Changed.Select(paragraph => paragraph.Replace("€", "EUR").Replace('“', '"').Replace('”', '"'))]),
            WritePdf("Agreement.pdf", Agreement), async (window, tab, _) =>
        {
            // The PDF file has page numbers too.
            Assert.Equal("4 differences", tab.SummaryText);
            Assert.Equal(("Word  read-only", "PDF  1 page  read-only"), (tab.LeftFormat, tab.RightFormat));
            Assert.False(tab.HasNumbersChoice);
            WpfFixture.Capture(window, "document-pdf");

            tab.Search.OpenCommand.Execute(null);
            tab.Search.Text = "rent";
            await WpfFixture.WaitUntilAsync(() => tab.Search.Matches is not null);
            await WpfFixture.SettleAsync();
            WpfFixture.Capture(window, "document-find");

            // Nothing can be replaced here.
            tab.Search.OpenReplaceCommand.Execute(null);
            Assert.False(tab.Search.IsReplacing);
            Assert.NotEmpty(tab.Notice);
        });

    [Fact]
    public Task ListNumbersAreAChoice()
    {
        string left = Path.Combine(Folder, "left.docx"), right = Path.Combine(Folder, "right.docx");
        const string numbering =
            """<w:abstractNum w:abstractNumId="0"><w:lvl w:ilvl="0"><w:start w:val="1"/><w:numFmt w:val="decimal"/><w:lvlText w:val="%1."/></w:lvl></w:abstractNum><w:num w:numId="1"><w:abstractNumId w:val="0"/></w:num>""";
        WordWriter.Write(left, WordWriter.Item("Flour") + WordWriter.Item("Sugar"), ("numbering", numbering));
        WordWriter.Write(right, WordWriter.Item("Eggs") + WordWriter.Item("Flour") + WordWriter.Item("Sugar"), ("numbering", numbering));
        return WithFiles(left, right, async (_, tab, _) =>
        {
            Assert.True(tab.HasNumbersChoice);
            Assert.Equal((0, 1), (tab.Session!.Diff.Hunks[0].LeftCount, tab.Session.Diff.Hunks[0].RightCount));
            tab.ComparesNumbers = true;
            await WpfFixture.WaitUntilAsync(() => !tab.IsBusy);
            Assert.Equal("1. Flour", tab.Session.GetDocument(CompareSide.Left).GetLineText(0));
            Assert.Equal(2, tab.Session.Diff.Hunks.Sum(hunk => hunk.LeftCount));
        });
    }

    [Fact]
    public Task SaysWhetherFilesWithTheSameTextAreIdentical()
    {
        string left = WriteWord("a.docx", Agreement), copy = Path.Combine(Folder, "copy.docx");
        File.Copy(left, copy);
        return WithFiles(left, copy, async (_, tab, _) =>
        {
            Assert.Equal("The files are identical", tab.SummaryText);
            tab.RightPath = Path.Combine(Folder, "b.docx");
            WordWriter.Write(tab.RightPath, string.Concat(Agreement.Select(text => $"<w:p><w:r><w:rPr><w:b/></w:rPr><w:t>{text}</w:t></w:r></w:p>")));
            await tab.CompareCommand.ExecuteAsync(null);
            Assert.Equal("The text is the same, but the files are not", tab.SummaryText);
        });
    }

    [Fact]
    public Task DocumentsThatCannotBeReadAreShownAsBytes() => ShowAsync(async (window, viewModel) =>
    {
        string good = WriteWord("good.docx", Agreement), damaged = Path.Combine(Folder, "damaged.docx");
        byte[] bytes = File.ReadAllBytes(good);
        bytes.AsSpan(200, 300).Clear();
        File.WriteAllBytes(damaged, bytes);
        viewModel.Open(good, damaged);
        await WaitForAsync<HexCompareViewModel>(viewModel);
        Assert.EndsWith("The bytes are shown instead.", viewModel.SelectedTab!.Notice);
        Assert.Contains("damaged.docx", viewModel.SelectedTab.Notice);
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task UsualCharactersHaveTheSameWidth() => RunAsync(() =>
    {
        // Lines with only these are drawn and measured quickly, by counting characters.
        var typeface = new Typeface(new FontFamily(RowSurface.CodeFonts), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        double usual = Measure('0');
        var others = Enumerable.Range(' ', char.MaxValue - ' ').Select(c => (char)c)
            .Where(c => !char.IsSurrogate(c) && new DisplayLine(c.ToString(), []).IsUniform && Math.Abs(Measure(c) - usual) > 0.001);
        Assert.Equal("", string.Join(' ', others.Select(c => $"{c} U+{(int)c:X4}")));
        return Task.CompletedTask;

        double Measure(char c) => new FormattedText(new string(c, 10), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 13,
            Brushes.Black, null, TextFormattingMode.Display, 1).WidthIncludingTrailingWhitespace;
    });
}
