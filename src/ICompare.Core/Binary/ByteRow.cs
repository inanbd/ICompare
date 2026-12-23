using ICompare.Core.Text;

namespace ICompare.Core.Binary;

/// <summary>One row of the hex view.</summary>
/// <param name="Cell">The first cell of the row.</param>
/// <param name="HiddenBytes">If this is not 0, the row stands for equal bytes that are not shown.</param>
/// <param name="LeftOffset">The offset of the first byte, or of the next one if the side has none in this row.</param>
/// <param name="Left">The bytes, or <see cref="NoByte"/> or <see cref="Unreadable"/>.</param>
/// <param name="IsDifference">For each cell, whether it belongs to a difference.</param>
public sealed record ByteRow(long Cell, long HiddenBytes, long LeftOffset, long RightOffset, short[] Left, short[] Right, bool[] IsDifference)
{
    /// <summary>The cell is a gap on this side.</summary>
    public const short NoByte = -1;

    /// <summary>The file could not be read. Drawing must not fail because a network drive went away.</summary>
    public const short Unreadable = -2;

    public short[] GetBytes(CompareSide side) => side == CompareSide.Left ? Left : Right;

    public long GetOffset(CompareSide side) => side == CompareSide.Left ? LeftOffset : RightOffset;

    public bool HasBytes(CompareSide side) => GetBytes(side).Any(value => value != NoByte);
}

/// <summary>Reads a file in pages and keeps the latest ones, so that scrolling does not read every row again.</summary>
internal sealed class BytePages(ByteSource source)
{
    private const int PageSize = 64 * 1024;
    private const int MaxPages = 64;

    private readonly Dictionary<long, byte[]?> _pages = [];

    /// <summary>Copies bytes to <paramref name="target"/>, or <see cref="ByteRow.Unreadable"/> where reading fails.</summary>
    public void Read(long offset, Span<short> target)
    {
        for (int i = 0; i < target.Length;)
        {
            var (page, position) = Math.DivRem(offset + i, PageSize);
            var content = GetPage(page);
            for (; i < target.Length && position < PageSize; i++, position++) target[i] = content is null ? ByteRow.Unreadable : content[position];
        }
    }

    private byte[]? GetPage(long page)
    {
        if (_pages.TryGetValue(page, out var known)) return known;
        if (_pages.Count == MaxPages) _pages.Clear();
        var content = new byte[Math.Min(PageSize, source.Length - page * PageSize)];
        try
        {
            source.Read(page * PageSize, content);
        }
        catch (IOException)
        {
            content = null;
        }

        return _pages[page] = content;
    }
}
