using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Text;

namespace ICompare.Core.Tests;

public sealed class RowLayoutTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-layout").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Theory]
    [InlineData("one two three", 20, "one two three")]
    [InlineData("one two three", 13, "one two three")]
    [InlineData("one two three", 8, "one two |three")]
    [InlineData("one two three", 7, "one two |three")]
    [InlineData("one two three", 6, "one |two |three")]
    [InlineData("a verylongword b", 6, "a |verylo|ngword |b")]
    [InlineData("well-known fact", 8, "well-|known |fact")]
    [InlineData("漢字漢字漢字", 5, "漢字|漢字|漢字")]
    [InlineData("😀😀😀", 4, "😀😀|😀")]
    [InlineData("", 5, "")]
    public void Lines_are_broken_between_words(string text, int width, string expected)
    {
        var line = new DisplayLine(text, []);
        Assert.Equal(expected, string.Join('|', line.GetParts(width).Select(part => line.Text.Substring(part.Start, part.Length))));
        Assert.Equal(new TextSpan(0, text.Length), Assert.Single(line.GetParts(null)));
    }

    [Fact]
    public void A_character_between_two_parts_belongs_to_the_second()
    {
        var line = new DisplayLine("one two three", []);
        Assert.Equal([0, 0, 1, 1, 2, 2], new[] { 0, 3, 4, 7, 8, 13 }.Select(column => line.FindPart(column, 6)));
    }

    [Fact]
    public void Cells_have_a_line_between_them()
    {
        var line = new DisplayLine("a\tb", [new TextSpan(2, 1)], hasCells: true);
        Assert.Equal("a │ b", line.Text);
        Assert.Equal(new TextSpan(4, 1), line.Highlights[0]);
        Assert.True(line.IsUniform);
    }

    [Fact]
    public async Task A_row_is_as_high_as_its_longest_line()
    {
        using var session = await Open("same\none two three\nsame", "same\none two\nnew\nsame");
        var layout = new RowLayout(session, 6);
        Assert.Equal([RowKind.Equal, RowKind.Changed, RowKind.RightOnly, RowKind.Equal], Enumerable.Range(0, 4).Select(row => session.Rows[row].Kind));
        Assert.Equal(6, layout.Count);
        Assert.Equal([0L, 1, 4, 5, 6], Enumerable.Range(0, 5).Select(row => layout.GetStart(row)));
        Assert.Equal([(0, 0), (1, 0), (1, 1), (1, 2), (2, 0), (3, 0)], Enumerable.Range(0, 6).Select(position => layout[position]));
        Assert.Equal(3, layout.GetPosition(CompareSide.Left, 1, 9));

        // The right side has two parts in the second row, and the left side no third row.
        Assert.Equal(4, layout.FindText(CompareSide.Right, 3, 1));
        Assert.Equal(2, layout.FindText(CompareSide.Right, 3, -1));
        Assert.Equal(5, layout.FindText(CompareSide.Left, 4, 1));
        Assert.Equal(3, layout.FindText(CompareSide.Left, 4, -1));
        Assert.Equal(-1, layout.FindText(CompareSide.Left, 6, 1));
    }

    [Fact]
    public async Task Without_a_width_every_row_is_one_row_on_screen()
    {
        using var session = await Open("a\nb", "a\nc\nd");
        var layout = new RowLayout(session);
        Assert.Equal(session.Rows.RowCount, layout.Count);
        Assert.Equal((2, 0), layout[2]);
        Assert.Equal(1, layout.FindText(CompareSide.Left, 2, -1));
    }

    [Fact]
    public async Task The_cursor_moves_through_the_parts_of_a_line()
    {
        using var session = await Open("abc\none two three\nabc def", "abc\none two three\nabc def");
        var editor = new TextEditor(session) { Layout = new RowLayout(session, 6) };
        editor.SetCaret(CompareSide.Left, 0, 3, extend: false);
        Assert.Equal(["1:3", "1:7", "1:11", "2:3", "2:7"], Enumerable.Range(0, 5).Select(_ => Move(1)));

        // It returns to the same column, also from parts that are shorter.
        Assert.Equal(["2:3", "1:11", "1:7", "1:3", "0:3"], Enumerable.Range(0, 5).Select(_ => Move(-1)));
        Assert.Equal("2:7", Move(100));

        string Move(long rows)
        {
            editor.MoveVertically(rows, extend: false);
            return $"{editor.Selection.Caret.Line}:{editor.Selection.Caret.Column}";
        }
    }

    [Fact]
    public async Task Many_lines_are_measured_quickly_and_in_order()
    {
        string text = string.Join('\n', Enumerable.Range(0, 50_000).Select(i => string.Join(' ', Enumerable.Repeat("word", 1 + i % 40))));
        using var session = await Open(text, text);
        var layout = new RowLayout(session, 20);
        Assert.Equal(Enumerable.Range(0, 50_000).Sum(i => (long)(i % 40) / 4 + 1), layout.Count);
        Assert.Equal((49_999, 0), layout[layout.GetStart(49_999)]);
    }

    private async Task<TextCompareSession> Open(string left, string right)
    {
        string leftPath = Path.Combine(_folder, "left.txt"), rightPath = Path.Combine(_folder, "right.txt");
        File.WriteAllText(leftPath, left);
        File.WriteAllText(rightPath, right);
        return await TextCompareSession.OpenAsync(leftPath, rightPath, CompareOptions.Default);
    }
}
