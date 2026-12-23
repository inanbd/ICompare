using ICompare.Core.Diff;

namespace ICompare.Core.Tests;

public class InlineDiffTests
{
    [Theory]
    [InlineData("int count = 0;", "int total = 0;", "int [count] = 0;", "int [total] = 0;")]
    [InlineData("the color red", "the colour red", "the color red", "the colo[u]r red")]
    [InlineData("a b c d", "a c d", "a [b ]c d", "a c d")]
    [InlineData("price * item.Count;", "price * item.Size - item.Discount;", "price * item.[Count];", "price * item.[Size - item.Discount];")]
    [InlineData("alpha beta", "12345 6789", "[alpha beta]", "[12345 6789]")]
    [InlineData("same words here 😀", "same words here 😁", "same words here [😀]", "same words here [😁]")]
    [InlineData("", "text", "", "[text]")]
    public void MarksChangedCharacters(string left, string right, string expectedLeft, string expectedRight)
    {
        var (leftSpans, rightSpans) = InlineDiff.Compare(left, right, CompareOptions.Default);
        Assert.Equal(expectedLeft, Mark(left, leftSpans));
        Assert.Equal(expectedRight, Mark(right, rightSpans));
    }

    [Fact]
    public void DoesNotMarkIgnoredDifferences()
    {
        var options = new CompareOptions { IgnoreCase = true, Whitespace = WhitespaceMode.IgnoreAmount };
        var (left, right) = InlineDiff.Compare("Let  Value = 1;  ", "let value = 2;", options);
        Assert.Equal("Let  Value = [1];  ", Mark("Let  Value = 1;  ", left));
        Assert.Equal("let value = [2];", Mark("let value = 2;", right));

        options = new CompareOptions { Whitespace = WhitespaceMode.IgnoreAll };
        (left, _) = InlineDiff.Compare("foo (a, b)", "foo(a,c)", options);
        Assert.Equal("foo (a, [b])", Mark("foo (a, b)", left));
    }

    [Fact]
    public void HandlesVeryLongLines()
    {
        string text = new('x', 100_000);
        var (left, right) = InlineDiff.Compare(text + "1" + text, text + "2" + text, CompareOptions.Default);
        Assert.Equal([new TextSpan(100_000, 1)], left);
        Assert.Equal([new TextSpan(100_000, 1)], right);
    }

    private static string Mark(string text, IReadOnlyList<TextSpan> spans)
    {
        foreach (var span in spans.Reverse()) text = text.Insert(span.End, "]").Insert(span.Start, "[");
        return text;
    }
}
