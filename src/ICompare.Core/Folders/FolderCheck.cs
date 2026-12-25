using ICompare.Core.Checking;
using ICompare.Core.Servers;
using ICompare.Core.Text;

namespace ICompare.Core.Folders;

/// <summary>A file with mistakes.</summary>
/// <param name="Obstacle">Why the file cannot be read, or null if it can.</param>
public sealed record BrokenFile(FolderItem File, IReadOnlyList<TextProblem> Problems, string? Obstacle = null);

/// <summary>What a search for mistakes has found.</summary>
/// <param name="Checked">How many files were looked at.</param>
/// <param name="Broken">In the order of the list.</param>
public sealed record FolderCheckResult(int Checked, IReadOnlyList<BrokenFile> Broken);

/// <summary>Looks for mistakes in many files of one side.</summary>
internal static class FolderCheck
{
    /// <summary>Understanding large files can take a lot of memory, so only one of them is read at a time.</summary>
    private const long LargeFile = 4_000_000;

    /// <summary>In an archive that has to be read in one go, files are kept in memory.</summary>
    private const long MaxBytesInMemory = 1_000_000_000;

    public static FolderCheckResult Run(FolderSource source, IEnumerable<FolderItem> items, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var files = items.Where(item => item is not FolderNode && item.Exists(source.Side) && FileCheck.CanCheck(item.GetPath(source.Side))).Distinct().ToList();
        var results = new Dictionary<FolderItem, BrokenFile>();
        var largeFiles = new Lock();
        long total = files.Sum(GetSize), done = 0;
        if (source.ReadsInOrder)
        {
            var missing = files.ToHashSet();
            try
            {
                if (files.Count > 0) source.OpenEach(files, Read, cancellationToken);
            }
            catch (Exception e) when (IsReadError(e))
            {
                foreach (var file in missing) Report(file, [], e.Message);
            }

            void Read(FolderItem file, Stream stream)
            {
                missing.Remove(file);
                Check(file, () =>
                {
                    if (GetSize(file) > MaxBytesInMemory) throw new IOException("The file is too large to be checked inside of an archive.");
                    using var memory = new MemoryStream((int)GetSize(file));
                    stream.CopyTo(memory);
                    return TextSource.FromBytes(memory.ToArray());
                });
            }
        }
        else
        {
            int threads = source.IsRemote ? ServerConnection.ParallelCalls : Math.Clamp(Environment.ProcessorCount, 2, 8);
            WorkQueue.ForEach(files, threads, file => Check(file, () => TextSource.OpenAsync(file.GetPath(source.Side), cancellationToken: cancellationToken).GetAwaiter().GetResult()), cancellationToken);
        }

        return new FolderCheckResult(files.Count, [.. files.Where(results.ContainsKey).Select(file => results[file])]);

        long GetSize(FolderItem file) => file.GetDetails(source.Side).Size;

        void Check(FolderItem file, Func<TextSource> open)
        {
            bool isLarge = GetSize(file) > LargeFile;
            if (isLarge) largeFiles.Enter();
            try
            {
                using var text = open();
                if (!text.LooksBinary) Report(file, FileCheck.Check(file.GetPath(source.Side), new TextDocument(text), cancellationToken));
            }
            catch (Exception e) when (IsReadError(e))
            {
                Report(file, [], e.Message);
            }
            finally
            {
                if (isLarge) largeFiles.Exit();
            }

            long finished = Interlocked.Add(ref done, GetSize(file));
            if (total > 0) progress?.Report((double)finished / total);
        }

        void Report(FolderItem file, IReadOnlyList<TextProblem> problems, string? obstacle = null)
        {
            if (problems.Count == 0 && obstacle is null) return;
            lock (results) results[file] = new BrokenFile(file, problems, obstacle);
        }
    }

    private static bool IsReadError(Exception e) => e is IOException or UnauthorizedAccessException or NotSupportedException;
}
