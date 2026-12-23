using ICompare.Core.Diff;

namespace ICompare.Core.Tests;

public class DisplayRowsTests
{
    [Fact]
    public void ExpandsTabsAndMovesHighlights()
    {
        var line = DisplayRows.Prepare("a\tb\tcd", [new TextSpan(2, 1), new TextSpan(3, 2)])!;
        Assert.Equal("a   b   cd", line.Text);
        Assert.Equal([new TextSpan(4, 1), new TextSpan(5, 4)], line.Highlights);
        Assert.True(line.IsUniform);
    }

    [Fact]
    public void ShowsControlCharacters()
    {
        var line = DisplayRows.Prepare("a\0b", [])!;
        Assert.Equal("a␀b", line.Text);
        Assert.False(line.IsUniform);
        Assert.False(DisplayRows.Prepare("漢字", [])!.IsUniform);
    }
}
