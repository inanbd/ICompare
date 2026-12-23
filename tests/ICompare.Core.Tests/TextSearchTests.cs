using System.Text.RegularExpressions;
using ICompare.Core.Editing;
using ICompare.Core.Text;

namespace ICompare.Core.Tests;

public class TextSearchTests
{
    private static SearchResult Find(string text, SearchQuery query, int maxMatches = TextSearch.MaxMatches) =>
        TextSearch.FindAll(new TextDocument(TextSource.FromString(text)), query, default, maxMatches);

    [Theory]
    [InlineData("Cat", false, false, false, "0:0 0:4 1:0 2:3")]
    [InlineData("Cat", true, false, false, "0:0 1:0")]
    [InlineData("cat", false, true, false, "0:0 1:0")]
    [InlineData("c.t", false, false, false, "")]
    [InlineData("c.t", false, true, true, "0:0 1:0")]
    [InlineData("^cat$", false, false, true, "1:0")]
    [InlineData("x*", false, false, true, "")]
    public void FindsMatches(string text, bool matchCase, bool wholeWord, bool isRegex, string expected)
    {
        var result = Find("Cat cats\nCat\nconcatenate", new SearchQuery(text, matchCase, wholeWord, isRegex));
        Assert.Equal(expected, string.Join(' ', result.Matches.Select(m => $"{m.Line}:{m.Start}")));
        Assert.True(result.IsComplete);
    }

    [Fact]
    public void SearchesEditedDocumentsAndEveryChunkInOrder()
    {
        // More than one index block, with an edit in the middle.
        string line = new string('.', 999) + "\n";
        int lines = 3 * LineIndex.DefaultBlockSize / 1000;
        var document = new TextDocument(TextSource.FromString(string.Concat(Enumerable.Repeat("needle" + line, lines))));
        var position = new TextPosition(lines / 2, 0);
        document = document.ReplaceText(position, position, "needle\nneedle ", out _, out _);

        var result = TextSearch.FindAll(document, new SearchQuery("needle"), default);
        Assert.Equal(lines + 2, result.Matches.Count);
        Assert.Equal(result.Matches.OrderBy(m => (m.Line, m.Start)), result.Matches);
        Assert.Equal(2, result.GetMatches(lines / 2 + 1).Count());
        Assert.Equal("needle", document.GetLineText(result.Matches[lines / 2].Line)[..6]);
    }

    [Fact]
    public void LimitsTheNumberOfMatches()
    {
        var result = Find("aaaa\naaaa", new SearchQuery("a"), maxMatches: 5);
        Assert.False(result.IsComplete);
        Assert.Equal(5, result.Matches.Count);
        Assert.Equal(new TextMatch(1, 0, 1), result.Matches[4]);
    }

    [Fact]
    public void FindsTheNextMatchFromAPosition()
    {
        var result = Find("a a\na", new SearchQuery("a"));
        Assert.Equal(0, result.FindIndex(new TextPosition(0, 0)));
        Assert.Equal(1, result.FindIndex(new TextPosition(0, 1)));
        Assert.Equal(2, result.FindIndex(new TextPosition(0, 3)));
        Assert.Equal(3, result.FindIndex(new TextPosition(1, 1)));
    }

    [Fact]
    public void ReportsBadAndSlowExpressions()
    {
        Assert.ThrowsAny<ArgumentException>(() => Find("a", new SearchQuery("(", IsRegex: true)));
        Assert.Throws<RegexMatchTimeoutException>(() => Find(new string('a', 40) + "!", new SearchQuery("^(a|aa)+$", IsRegex: true)));
    }
}
