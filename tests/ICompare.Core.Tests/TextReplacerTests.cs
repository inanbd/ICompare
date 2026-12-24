using System.Text;
using System.Text.RegularExpressions;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Merge;
using ICompare.Core.Text;

namespace ICompare.Core.Tests;

public class TextReplacerTests
{
    private static TextDocument Create(string text) => new(TextSource.FromString(text));

    private static string GetText(TextDocument document)
    {
        var stream = new MemoryStream();
        TextDocumentWriter.Write(document, stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static (string Text, ReplaceResult Result) Replace(string text, SearchQuery query, string replacement, params LineRange[] excluded)
    {
        var replaced = TextReplacer.ReplaceAll(Create(text), query, replacement, excluded);
        return (GetText(replaced.Document), replaced.Result);
    }

    [Theory]
    [InlineData("cat", "dog", false, false, "dog dogs\r\ncondogenate\ndog", 4)]
    [InlineData("cat", "dog", true, false, "Cat dogs\r\ncondogenate\ndog", 3)]
    [InlineData("cat", "$0\\n", false, false, "$0\\n $0\\ns\r\ncon$0\\nenate\n$0\\n", 4)]
    [InlineData("(c)at", "$1ow", false, true, "Cow cows\r\nconcowenate\ncow", 4)]
    [InlineData(" cat", "\\n\\tcat", false, true, "Cat\r\n\tcats\r\nconcatenate\ncat", 1)]
    [InlineData("^cat$", "", false, true, "Cat cats\r\nconcatenate\n", 1)]
    [InlineData("x*", "y", false, true, "Cat cats\r\nconcatenate\ncat", 0)]
    [InlineData("missing", "y", false, false, "Cat cats\r\nconcatenate\ncat", 0)]
    [InlineData("cat", "cat", true, false, "Cat cats\r\nconcatenate\ncat", 3)]
    public void ReplacesMatches(string find, string replacement, bool matchCase, bool isRegex, string expected, int count) =>
        Assert.Equal((expected, new ReplaceResult(count, 0)), Replace("Cat cats\r\nconcatenate\ncat", new SearchQuery(find, matchCase, IsRegex: isRegex), replacement));

    [Fact]
    public void ReplacesInLargeEditedDocumentsLikeDotNet()
    {
        // More than one index block, with lines from other sources in between.
        string line = new string('.', 499) + "\n";
        int lines = 3 * LineIndex.DefaultBlockSize / 500;
        var document = Create(string.Concat(Enumerable.Range(0, lines).Select(i => i % 3 == 0 ? "needle" + line : line)));
        for (int i = 0; i < 20; i++)
        {
            var position = new TextPosition(i * lines / 20, 0);
            document = document.ReplaceText(position, position, "needle\nold needle ", out _, out _);
        }

        string before = GetText(document);
        var replaced = TextReplacer.ReplaceAll(document, new SearchQuery("needle"), "pin and é", []);
        Assert.Equal(before.Replace("needle", "pin and é"), GetText(replaced.Document));
        Assert.Equal(Regex.Count(before, "needle"), replaced.Result.Count);

        // The changed lines are kept in one piece of memory, and not in thousands.
        Assert.InRange(replaced.Document.Pieces.Select(piece => piece.Source).Distinct().Count(), 1, 42);
    }

    [Fact]
    public void LeavesExcludedAndVeryLongLinesAlone()
    {
        Assert.Equal(("b\na\na\nb\na\nb", new ReplaceResult(3, 3)), Replace("a\na\na\na\na\na", new SearchQuery("a"), "b", new LineRange(1, 2), new LineRange(3, 0), new LineRange(4, 1)));
        string longLine = "a" + new string(' ', DisplayRows.MaxLineBytes) + "a";
        Assert.Equal(($"b\n{longLine}\nb", new ReplaceResult(2, 1)), Replace($"a\n{longLine}\na", new SearchQuery("a"), "b"));
    }

    [Fact]
    public void KeepsCharactersThatTheEncodingLacks()
    {
        var format = TextFormat.Windows1252;
        var document = new TextDocument(TextSource.FromBytes(format.Encoding.GetBytes("é 1\né 2\n"), format));
        var replaced = TextReplacer.ReplaceAll(document, new SearchQuery("1"), "漢", []);
        Assert.Equal("é 漢", replaced.Document.GetLineText(0));
        Assert.Equal("é 2", replaced.Document.GetLineText(1));
    }

    [Fact]
    public void FindsTheReplacementOfOneMatch()
    {
        // What is around the match counts too.
        var query = new SearchQuery(@"(?<=x)(\d)\b", IsRegex: true);
        var document = Create("1 x2 x34 x5");
        var matches = TextSearch.FindAll(document, query, default).Matches;
        Assert.Equal([3, 10], matches.Select(match => match.Start));
        Assert.Equal("<5>", TextReplacer.GetReplacement(document, query, matches[1], "<$1>"));
        Assert.Null(TextReplacer.GetReplacement(document, query, new TextMatch(0, 0, 1), "<$1>"));
        Assert.Null(TextReplacer.GetReplacement(document, query, new TextMatch(0, 99, 1), "<$1>"));
    }

    [Fact]
    public void ReportsBadAndSlowExpressions()
    {
        Assert.ThrowsAny<ArgumentException>(() => Replace("a", new SearchQuery("(", IsRegex: true), ""));
        Assert.Throws<RegexMatchTimeoutException>(() => Replace(new string('a', 40) + "!", new SearchQuery("^(a|aa)+$", IsRegex: true), ""));
    }
}
