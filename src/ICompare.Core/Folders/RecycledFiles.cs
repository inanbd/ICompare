using System.Buffers.Binary;
using System.Text;

namespace ICompare.Core.Folders;

/// <summary>Something that was moved to the Recycle Bin.</summary>
/// <param name="TimeUtc">When that was, or a moment before.</param>
public readonly record struct RecycledItem(string Path, DateTime TimeUtc);

/// <summary>
/// The Recycle Bin of one drive. For every item, Windows keeps a file "$I…" that says where it was, and next to it the
/// item itself with the same name, but "$R…".
/// </summary>
public static class RecycledFiles
{
    private const int HeaderLength = 24;
    private const int MaxInfoLength = 128 * 1024;

    /// <summary>The clock for files can be a little behind.</summary>
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(3);

    /// <summary>Puts items back where they were.</summary>
    /// <param name="bin">The folder of the Recycle Bin that belongs to the user.</param>
    /// <returns>Why some of them could not be restored.</returns>
    public static IReadOnlyList<PlanProblem> Restore(string bin, IReadOnlyCollection<RecycledItem> items)
    {
        var wanted = items.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = Read(bin).Where(entry => wanted.Contains(entry.Item.Path)).ToLookup(entry => entry.Item.Path, StringComparer.OrdinalIgnoreCase);
        var problems = new List<PlanProblem>();
        foreach (var item in items)
        {
            try
            {
                // The same path can be in there more than once.
                string info = found[item.Path].Where(entry => entry.Item.TimeUtc >= item.TimeUtc - Tolerance).OrderBy(entry => entry.Item.TimeUtc).Select(entry => entry.Info).FirstOrDefault()
                    ?? throw new FileNotFoundException("It is not in the Recycle Bin any more.");
                string contents = GetContents(info);
                if (Directory.Exists(contents)) Directory.Move(contents, item.Path);
                else File.Move(contents, item.Path, overwrite: false);
                File.Delete(info);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problems.Add(new PlanProblem(item.Path, e.Message));
            }
        }

        return problems;
    }

    private static string GetContents(string info) => Path.Join(Path.GetDirectoryName(info), "$R" + Path.GetFileName(info)[2..]);

    private static IEnumerable<(string Info, RecycledItem Item)> Read(string bin)
    {
        if (!Directory.Exists(bin)) yield break;
        foreach (string info in Directory.EnumerateFiles(bin, "$I*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }))
        {
            byte[] bytes;
            try
            {
                if (new FileInfo(info).Length > MaxInfoLength) continue;
                bytes = File.ReadAllBytes(info);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (Parse(bytes) is { } item) yield return (info, item);
        }
    }

    /// <summary>Version, size and time with 8 bytes each. Then the path, before Windows 10 without its length.</summary>
    private static RecycledItem? Parse(ReadOnlySpan<byte> info)
    {
        if (info.Length <= HeaderLength) return null;
        var path = BinaryPrimitives.ReadInt64LittleEndian(info) switch
        {
            1 => info[HeaderLength..],
            2 when info.Length > HeaderLength + 4 => info[(HeaderLength + 4)..],
            _ => default,
        };
        long time = BinaryPrimitives.ReadInt64LittleEndian(info[16..]);
        if (path.IsEmpty || time < 0 || time > DateTime.MaxValue.ToFileTimeUtc()) return null;
        string text = Encoding.Unicode.GetString(path);
        int end = text.IndexOf('\0');
        return new RecycledItem(end < 0 ? text : text[..end], DateTime.FromFileTimeUtc(time));
    }
}
