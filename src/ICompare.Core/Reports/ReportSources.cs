using System.Security.Cryptography;
using ICompare.Core.Servers;
using ICompare.Core.Text;

namespace ICompare.Core.Reports;

/// <summary>Describes the files that were compared, so that everybody can check later which ones they were.</summary>
public static class ReportSources
{
    private const int BlockSize = 1024 * 1024;

    /// <param name="stamp">The version that was compared, or null if there is no file.</param>
    /// <param name="format">Such as the encoding.</param>
    /// <param name="notes">What else there is to say.</param>
    /// <param name="hasFingerprint">False if the file on disk is not what was compared.</param>
    public static ReportSource Create(
        string path, FileStamp? stamp, string format, IEnumerable<string> notes, bool hasFingerprint = true,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (NoFile.Is(path) || stamp is not { } version) return new ReportSource("There is no file on this side", [.. notes]);
        var changed = version.ModifiedUtc.ToLocalTime();
        string exact = version.Length < 1024 ? "" : $" ({version.Length:N0} bytes)";
        var details = new List<string> { $"{SizeText.Format(version.Length)}{exact}, changed on {changed:d} at {changed:T}" };
        if (format.Length > 0) details.Add(format);
        details.AddRange(notes);
        if (hasFingerprint && Hash(path, version, progress, cancellationToken) is { } hash) details.Add($"SHA-256 {hash}");
        return new ReportSource(path, details);
    }

    /// <summary>
    /// A fingerprint of the file. Null if it cannot be read, if it is no longer the version that was compared, or if it is
    /// on a server and would have to be downloaded again.
    /// </summary>
    private static string? Hash(string path, FileStamp version, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (ServerPath.Is(path)) return null;
        try
        {
            if (FileStamp.Read(path) != version) return null;
            using var file = AnyPath.OpenFile(path, cancellationToken);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = GC.AllocateUninitializedArray<byte>((int)Math.Min(BlockSize, Math.Max(1, version.Length)));
            long position = 0;
            while (RandomAccess.Read(file, buffer, position) is > 0 and int count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, count);
                position += count;
                progress?.Report(Math.Min(1, (double)position / version.Length));
            }

            return Convert.ToHexStringLower(sha.GetHashAndReset());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
