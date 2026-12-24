using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Security.Cryptography;

namespace ICompare.Core.Folders;

/// <summary>
/// Finds out which files have the same contents. Archives store a checksum of every file, so that often only the file
/// on the other side has to be read. Where every file is to be read, one pass through each 7z archive is enough.
/// </summary>
/// <param name="report">Gets the result of every file, from several threads.</param>
internal sealed class ContentCheck(
    FolderSource left, FolderSource right, FolderCompareOptions options, Action<FolderItem, ItemStatus, string?> report, CancellationToken cancellationToken)
{
    // Contents of files that only come one after the other on both sides, but in another order. Null if a file could not be read.
    private readonly ConcurrentDictionary<FolderItem, byte[]?> _hashes = new();
    private long _total;
    private long _done;

    /// <summary>The finished part, by bytes.</summary>
    public double Progress => _total == 0 ? 1 : Math.Min(1, (double)Interlocked.Read(ref _done) / _total);

    public void Run(IReadOnlyCollection<FolderItem> files)
    {
        var passes = files.ToLookup(file => (NeedsPass(left, file), NeedsPass(right, file)));
        var both = passes[(true, true)].ToList();
        _total = files.Sum(file => file.Left.Size) + both.Sum(file => file.Left.Size);
        Parallel.Invoke(
            new ParallelOptions { CancellationToken = cancellationToken },
            () => Compare(passes[(false, false)]),
            () => Pass(left, right, [.. passes[(true, false)], .. both]),
            () => Pass(right, left, [.. passes[(false, true)], .. both]));
    }

    /// <summary>True if the checksum from the archive is enough. Two files that differ have the same one in 1 of 4 billion cases.</summary>
    private bool HasChecksum(FolderSource source, FolderItem file) =>
        options.Mode != FolderCompareMode.Contents && file.GetDetails(source.Side).Checksum is not null;

    private bool NeedsPass(FolderSource source, FolderItem file) => source.ReadsInOrder && !HasChecksum(source, file);

    /// <summary>Compares files that can be opened in any order, many at the same time.</summary>
    private void Compare(IEnumerable<FolderItem> files) => Parallel.ForEach(
        Partitioner.Create(files, EnumerablePartitionerOptions.NoBuffering),
        new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) },
        file => Report(file, count =>
        {
            if (HasChecksum(left, file)) return IsMatch(file, left, right, count);
            if (HasChecksum(right, file)) return IsMatch(file, right, left, count);
            using var leftStream = left.Open(file, cancellationToken);
            using var rightStream = right.Open(file, cancellationToken);
            return ContentComparer.AreEqual(leftStream, rightStream, count, cancellationToken);
        }));

    private bool IsMatch(FolderItem file, FolderSource known, FolderSource other, Action<long> count)
    {
        using var stream = other.Open(file, cancellationToken);
        return IsMatch(file, known, stream, count);
    }

    private bool IsMatch(FolderItem file, FolderSource known, Stream other, Action<long> count)
    {
        var checksum = new Crc32();
        ContentComparer.ForEachBlock(other, checksum.Append, count, cancellationToken);
        return checksum.GetCurrentHashAsUInt32() == file.GetDetails(known.Side).Checksum;
    }

    /// <summary>Goes through an archive once and compares every file on the way.</summary>
    private void Pass(FolderSource source, FolderSource other, List<FolderItem> files)
    {
        if (files.Count == 0) return;
        var missing = files.ToHashSet();
        try
        {
            source.OpenEach(files, Read, cancellationToken);
        }
        catch (Exception e) when (IsReadError(e))
        {
            foreach (var file in missing) report(file, ItemStatus.Unreadable, e.Message);
        }

        void Read(FolderItem file, Stream stream)
        {
            missing.Remove(file);
            if (NeedsPass(other, file)) Exchange(file, stream);
            else Report(file, count =>
            {
                if (HasChecksum(other, file)) return IsMatch(file, other, stream, count);
                using var otherStream = other.Open(file, cancellationToken);
                return ContentComparer.AreEqual(stream, otherStream, count, cancellationToken);
            });
        }
    }

    /// <summary>Whichever side comes second compares.</summary>
    private void Exchange(FolderItem file, Stream stream)
    {
        byte[]? hash = null;
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            ContentComparer.ForEachBlock(stream, sha.AppendData, bytes => Interlocked.Add(ref _done, bytes), cancellationToken);
            hash = sha.GetHashAndReset();
        }
        catch (Exception e) when (IsReadError(e))
        {
            report(file, ItemStatus.Unreadable, e.Message);
        }

        if (_hashes.TryAdd(file, hash)) return;
        if (_hashes.TryRemove(file, out byte[]? otherHash) && hash is not null && otherHash is not null) report(file, Judge(file, hash.AsSpan().SequenceEqual(otherHash)), null);
    }

    private void Report(FolderItem file, Func<Action<long>, bool> areEqual)
    {
        long read = 0;
        try
        {
            report(file, Judge(file, areEqual(Count)), null);
        }
        catch (Exception e) when (IsReadError(e))
        {
            report(file, ItemStatus.Unreadable, e.Message);
        }
        finally
        {
            // Files that differ early count as a whole.
            Interlocked.Add(ref _done, file.Left.Size - read);
        }

        void Count(long bytes)
        {
            read += bytes;
            Interlocked.Add(ref _done, bytes);
        }
    }

    private static ItemStatus Judge(FolderItem file, bool areEqual) => areEqual ? ItemStatus.Same : FolderCompareOptions.JudgeDates(file.Left, file.Right);

    private static bool IsReadError(Exception e) => e is IOException or UnauthorizedAccessException or NotSupportedException;
}
