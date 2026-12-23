using ICompare.Core.Diff;

namespace ICompare.Core.Tests;

public class DisplayRowsTests
{
    [Fact]
    public void ExpandsTabsAndMovesHighlights()
    {
        var line = new DisplayLine("a\tb\tcd", [new TextSpan(2, 1), new TextSpan(3, 2)]);
        Assert.Equal("a   b   cd", line.Text);
        Assert.Equal([new TextSpan(4, 1), new TextSpan(5, 4)], line.Highlights);
        Assert.True(line.IsUniform);
    }

    [Fact]
    public void ConvertsBetweenCharactersAndColumns()
    {
        var line = new DisplayLine("a\tbc", [], isCut: true);
        Assert.Equal([0, 1, 4, 5, 6, 6], Enumerable.Range(0, 6).Select(line.ToColumn));
        Assert.Equal([0, 1, 1, 2, 2, 3, 4, 4], Enumerable.Range(0, 8).Select(line.ToIndex));

        var plain = new DisplayLine("abc", []);
        Assert.Equal(3, plain.ToColumn(9));
        Assert.Equal(3, plain.ToIndex(9));
    }

    [Fact]
    public void ShowsControlCharacters()
    {
        var line = new DisplayLine("a\0b", []);
        Assert.Equal("a␀b", line.Text);
        Assert.False(line.IsUniform);
        Assert.False(new DisplayLine("漢字", []).IsUniform);
    }
}
