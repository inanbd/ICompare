using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Security.Cryptography;
using ICompare.Core.Diff;
using ICompare.Core.Servers;

namespace ICompare.Core.Folders;

/// <summary>
/// Finds out which files have the same contents. Archives store a checksum of every file, so that often only the file
/// on the other side has to be read. Where every file is to be read, one pass through each 7z archive is enough.
/// </summary>
/// <param name="chosen">How to compare, or null to do what the options of the folders say.</param>
/// <param name="report">Gets the result of every file, from several threads.</param>
internal sealed class ContentCheck(
    FolderSource left, FolderSource right, FolderCompareOptions options, ContentOptions? chosen, Action<ContentCheck.Result> report, CancellationToken cancellationToken)
{
    /// <param name="IsSameText">True if the files are the same only as text.</param>
    public readonly record struct Result(FolderItem File, ItemStatus Status, string? Problem = null, bool IsSameText = false);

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
        (chosen is null ? options.Mode != FolderCompareMode.Contents : chosen.Method == ContentMethod.Checksum) && file.GetDetails(source.Side).Checksum is not null;

    private bool NeedsPass(FolderSource source, FolderItem file) => source.ReadsInOrder && !HasChecksum(source, file) && HasSameSize(file);

    /// <summary>Files of different sizes can still have the same text.</summary>
    private static bool HasSameSize(FolderItem file) => file.Left.Size == file.Right.Size;

    /// <summary>Compares files that can be opened in any order, many at the same time.</summary>
    private void Compare(IEnumerable<FolderItem> files) => WorkQueue.ForEach(
        files,
        ThreadCount.Get(left, right, Math.Clamp(Environment.ProcessorCount, 2, 8)),
        file => Report(file, count =>
        {
            if (!HasSameSize(file)) return false;
            if (HasChecksum(left, file) && HasChecksum(right, file)) return file.Left.Checksum == file.Right.Checksum;
            if (!left.CanOpen) return IsAsRemembered(file, left, right, null, count);
            if (!right.CanOpen) return IsAsRemembered(file, right, left, null, count);
            if (HasChecksum(left, file)) return IsMatch(file, left, right, count);
            if (HasChecksum(right, file)) return IsMatch(file, right, left, count);
            using var leftStream = left.Open(file, cancellationToken);
            using var rightStream = right.Open(file, cancellationToken);
            return chosen?.Method == ContentMethod.Checksum
                ? GetChecksum(leftStream, count) == GetChecksum(rightStream, null)
                : ContentComparer.AreEqual(leftStream, rightStream, count, cancellationToken);
        }),
        cancellationToken);

    private bool IsMatch(FolderItem file, FolderSource known, FolderSource other, Action<long> count)
    {
        using var stream = other.Open(file, cancellationToken);
        return IsMatch(file, known, stream, count);
    }

    private bool IsMatch(FolderItem file, FolderSource known, Stream other, Action<long> count) => GetChecksum(other, count) == file.GetDetails(known.Side).Checksum;

    /// <summary>Compares a file with what is known about it, if one of the sides has no contents.</summary>
    /// <param name="contents">The file on the other side if it is open already, or null.</param>
    private bool IsAsRemembered(FolderItem file, FolderSource memory, FolderSource other, Stream? contents, Action<long> count)
    {
        // Without its fingerprint, only the date can tell.
        if (memory.GetHash(file) is not { } hash) return FolderCompareOptions.JudgeDates(file.Left, file.Right) == ItemStatus.Different;
        if (!other.CanOpen) return other.GetHash(file) is { } otherHash ? hash.AsSpan().SequenceEqual(otherHash) : FolderCompareOptions.JudgeDates(file.Left, file.Right) == ItemStatus.Different;
        using var opened = contents is null ? other.Open(file, cancellationToken) : null;
        return hash.AsSpan().SequenceEqual(GetHash(contents ?? opened!, count));
    }

    private byte[] GetHash(Stream contents, Action<long>? count)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ContentComparer.ForEachBlock(contents, sha.AppendData, count, cancellationToken);
        return sha.GetHashAndReset();
    }

    private uint GetChecksum(Stream contents, Action<long>? count)
    {
        var checksum = new Crc32();
        ContentComparer.ForEachBlock(contents, checksum.Append, count, cancellationToken);
        return checksum.GetCurrentHashAsUInt32();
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
            foreach (var file in missing) report(new Result(file, ItemStatus.Unreadable, e.Message));
        }

        void Read(FolderItem file, Stream stream)
        {
            missing.Remove(file);
            if (NeedsPass(other, file)) Exchange(file, stream);
            else Report(file, count =>
            {
                if (HasChecksum(other, file)) return IsMatch(file, other, stream, count);
                if (!other.CanOpen) return IsAsRemembered(file, other, source, stream, count);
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
            hash = GetHash(stream, bytes => Interlocked.Add(ref _done, bytes));
        }
        catch (Exception e) when (IsReadError(e))
        {
            report(new Result(file, ItemStatus.Unreadable, e.Message));
        }

        if (_hashes.TryAdd(file, hash)) return;
        if (!_hashes.TryRemove(file, out byte[]? otherHash) || hash is null || otherHash is null) return;
        Report(file, _ => hash.AsSpan().SequenceEqual(otherHash), isCounted: true);
    }

    /// <param name="isCounted">True if the bytes of the file have been counted already.</param>
    private void Report(FolderItem file, Func<Action<long>, bool> areEqual, bool isCounted = false)
    {
        long read = 0;
        try
        {
            bool isEqual = areEqual(Count), isSameText = !isEqual && chosen?.Method == ContentMethod.Text && left.CanOpen && right.CanOpen && IsSameText(file);
            report(new Result(file, isEqual || isSameText ? ItemStatus.Same : FolderCompareOptions.JudgeDates(file.Left, file.Right), IsSameText: isSameText));
        }
        catch (Exception e) when (IsReadError(e))
        {
            report(new Result(file, ItemStatus.Unreadable, e.Message));
        }
        finally
        {
            // Files that differ early count as a whole.
            if (!isCounted) Interlocked.Add(ref _done, file.Left.Size - read);
        }

        void Count(long bytes)
        {
            read += bytes;
            Interlocked.Add(ref _done, bytes);
        }
    }

    /// <summary>True if a text comparison of the files would not show any difference that counts.</summary>
    private bool IsSameText(FolderItem file)
    {
        string leftPath = file.GetPath(CompareSide.Left), rightPath = file.GetPath(CompareSide.Right);
        if (FileKinds.IsAnyBinary(leftPath, rightPath)) return false;
        var rules = new CompareOptions { Whitespace = chosen!.Whitespace, IgnoreCase = chosen.IgnoreCase, Unimportant = chosen.Unimportant };
        using var session = TextCompareSession.OpenAsync(leftPath, rightPath, rules, null, cancellationToken).GetAwaiter().GetResult();
        if (session.Diff.ImportantCount == 0 || chosen.Tidy is null || !session.CanTidy) return session.Diff.ImportantCount == 0;
        try
        {
            using var tidied = session.TidyAsync(chosen.Tidy, rules, null, cancellationToken).GetAwaiter().GetResult();
            return tidied.Diff.ImportantCount == 0;
        }
        catch (NotSupportedException)
        {
            // Broken or too large, but it could be compared as it is.
            return false;
        }
    }

    private static bool IsReadError(Exception e) => e is IOException or UnauthorizedAccessException or NotSupportedException;
}
