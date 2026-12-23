using System.Text;
using ICompare.Core.Binary;
using ICompare.Core.Text;

namespace ICompare.Core.Tests.Binary;

public sealed class BinaryCompareSessionTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Write(string name, byte[] bytes)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private Task<BinaryCompareSession> Open(byte[] left, byte[] right) =>
        BinaryCompareSession.OpenAsync(Write("left.bin", left), Write("right.bin", right));

    /// <summary>The bytes 0 to 255 again and again, but different in every block.</summary>
    private static byte[] Generate(int size) => [.. Enumerable.Range(0, size).Select(i => (byte)(i * 7 + i / 256 * 13))];

    [Fact]
    public async Task RowsShowBothSidesWithGaps()
    {
        byte[] left = Generate(64);
        using var session = await Open(left, [.. left[..20], 1, 2, 3, .. left[20..]]);
        Assert.Equal(5, session.Rows.RowCount);

        var row = session.GetRow(1);
        Assert.Equal((16, 16, 16), (row.Cell, row.LeftOffset, row.RightOffset));
        Assert.Equal([left[16], left[17], left[18], left[19], -1, -1, -1, left[20]], row.Left[..8]);
        Assert.Equal([left[16], left[17], left[18], left[19], 1, 2, 3, left[20]], row.Right[..8]);
        Assert.Equal([false, false, false, false, true, true, true, false], row.IsDifference[..8]);

        row = session.GetRow(4);
        Assert.Equal((61, 64, 3), (row.LeftOffset, row.RightOffset, row.Left.Length));

        session.SetRows(8, false);
        Assert.Equal(9, session.Rows.RowCount);
    }

    [Fact]
    public async Task HidingRowsKeepsTheCursorVisible()
    {
        byte[] left = Generate(16 * 200), right = [.. left];
        right[16 * 100] ^= 1;
        using var session = await Open(left, right);
        int changes = 0;
        session.RowsChanged += (_, _) => changes++;
        session.SetRows(16, showsOnlyDifferences: true);
        Assert.Equal(1, changes);
        Assert.False(session.Rows[session.Rows.GetRow(0)].IsHidden);
        Assert.Equal(83, session.GetRow(3).HiddenBytes / 16 - 12);

        session.MoveTo(CompareSide.Right, 16 * 40);
        Assert.Equal(2, changes);
        Assert.False(session.Rows[session.Rows.GetRow(16 * 40)].IsHidden);
        Assert.True(session.Rows[session.Rows.GetRow(0)].IsHidden);
    }

    [Fact]
    public async Task SelectsAndReadsBytesOfOneSide()
    {
        byte[] left = Generate(64);
        using var session = await Open(left, [.. left[..20], 1, 2, 3, .. left[20..]]);
        session.Select(CompareSide.Right, 18, 23);
        Assert.Equal([left[18], left[19], 1, 2, 3, left[20]], session.GetSelectedBytes()!);
        Assert.Equal([left[20], left[21]], session.GetBytesAtCaret(2));

        session.Select(CompareSide.Left, 23, 18);
        Assert.Equal([left[18], left[19], left[20]], session.GetSelectedBytes()!);

        // A gap has no bytes, and the other side starts a new selection.
        session.MoveTo(CompareSide.Left, 21);
        Assert.Empty(session.GetSelectedBytes()!);
        Assert.Empty(session.GetBytesAtCaret(4));
        session.MoveTo(CompareSide.Right, 5, extend: true);
        Assert.Equal(5, session.SelectionStart);

        session.MoveTo(CompareSide.Right, long.MaxValue);
        Assert.Equal(66, session.Caret);
        Assert.Single(session.GetBytesAtCaret(8));
    }

    [Fact]
    public async Task FindsBytesOnBothSidesInOrder()
    {
        byte[] left = new byte[3_000_000], right = new byte[3_000_010];
        byte[] word = [0xCA, 0xFE, 0xBA, 0xBE];
        new Random(1).NextBytes(left);
        left.CopyTo(right, 10);
        foreach (int offset in new[] { 1000, 1_048_574, 2_500_000 }) word.CopyTo(left, offset);
        foreach (int offset in new[] { 1010, 2_000_000 }) word.CopyTo(right, offset);
        using var session = await Open(left, right);
        var pattern = BytePattern.FromHex("CA FE BA BE")!;

        // On the right everything is 10 bytes further down, but shown in the same cell.
        (CompareSide, long)[] expected =
        [
            (CompareSide.Left, 1000), (CompareSide.Right, 1010), (CompareSide.Left, 1_048_574), (CompareSide.Right, 2_000_000), (CompareSide.Left, 2_500_000),
        ];
        await CheckAsync(expected, backwards: false);
        await CheckAsync(expected.Reverse(), backwards: true);

        async Task CheckAsync(IEnumerable<(CompareSide, long)> order, bool backwards)
        {
            session.MoveTo(CompareSide.Left, 0);
            var found = new List<(CompareSide, long)>();
            for (int i = 0; i < expected.Length; i++)
            {
                var match = await session.FindAsync(pattern, backwards);
                Assert.Equal((4, backwards && i == 0), (match!.Value.Length, match.Value.HasWrapped));
                found.Add((match.Value.Side, match.Value.Offset));
                long cell = session.Layout.GetCell(match.Value.Side, match.Value.Offset);
                session.Select(match.Value.Side, cell, cell + 3);
            }

            Assert.Equal(order, found);
            Assert.True((await session.FindAsync(pattern, backwards))!.Value.HasWrapped);
        }
    }

    [Fact]
    public async Task FindsTextInBothEncodings()
    {
        byte[] left = [.. new byte[100], .. Encoding.UTF8.GetBytes("Grüße"), .. new byte[100], .. Encoding.Unicode.GetBytes("Grüße"), .. new byte[100]];
        using var session = await Open(left, []);
        var pattern = BytePattern.FromText("Grüße")!;
        Assert.Equal(new ByteMatch(CompareSide.Left, 100, 7, false), await session.FindAsync(pattern, false));
        session.MoveTo(CompareSide.Left, 100);
        Assert.Equal(new ByteMatch(CompareSide.Left, 207, 10, false), await session.FindAsync(pattern, false));
        Assert.Null(await session.FindAsync(BytePattern.FromText("missing")!, false));
        Assert.Null(await session.FindAsync(BytePattern.FromText("missing")!, true));
    }

    [Theory]
    [InlineData("4D 5A 90", "4D5A90")]
    [InlineData("4d5a90", "4D5A90")]
    [InlineData("0x4D, 0x5A,0x90", "4D5A90")]
    [InlineData("4d-5a-9", "4D5A09")]
    [InlineData("4G", null)]
    [InlineData("  ", null)]
    public void ReadsBytes(string text, string? expected) =>
        Assert.Equal(expected, BytePattern.FromHex(text) is { } pattern ? Convert.ToHexString(pattern.Alternatives[0]) : null);

    [Theory]
    [InlineData("1F0", 0x1F0L)]
    [InlineData(" 0x1f0 ", 0x1F0L)]
    [InlineData("1F0h", 0x1F0L)]
    [InlineData("xyz", null)]
    [InlineData("", null)]
    [InlineData("FFFFFFFFFFFFFFFF", null)]
    public void ReadsOffsets(string text, long? expected) => Assert.Equal(expected, BytePattern.ParseOffset(text));

    [Fact]
    public async Task HandlesMissingFilesAndChangesOnDisk()
    {
        string path = Write("only.bin", Generate(100));
        using var session = await BinaryCompareSession.OpenAsync(NoFile.Path, path);
        Assert.False(session.HasFile(CompareSide.Left));
        Assert.Equal(100, session.Diff.Hunks.Single().RightCount);
        Assert.False(session.GetRow(0).HasBytes(CompareSide.Left));
        Assert.False(session.IsChangedOnDisk(CompareSide.Left) || session.IsChangedOnDisk(CompareSide.Right));
        File.AppendAllText(path, "more");
        Assert.True(session.IsChangedOnDisk(CompareSide.Right));
    }

    [Fact]
    public async Task HandlesEmptyFiles()
    {
        using var session = await Open([], []);
        Assert.True(session.Diff.IsIdentical);
        Assert.Equal(0, session.Rows.RowCount);
        session.MoveTo(CompareSide.Right, 5);
        Assert.Equal(0, session.Caret);
        Assert.Empty(session.GetSelectedBytes()!);
        Assert.Null(await session.FindAsync(BytePattern.FromHex("00")!, false));
        session.SetRows(16, true);
    }
}
