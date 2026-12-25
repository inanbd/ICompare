using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ICompare.Core.Folders;

namespace ICompare.Core.Servers;

/// <summary>
/// The real dates of files that were uploaded to a server which gives every file the date of its arrival. Without this,
/// all of them would look newer than their originals. As soon as anybody changes a file there, its date on the server is
/// another one, and what is known here does not count any more.
/// </summary>
internal sealed class ServerDates(string path)
{
    private readonly Lock _gate = new();
    private readonly Lazy<ConcurrentDictionary<string, Entry>> _entries = new(() => Load(path));

    /// <param name="OnServer">The date that the server shows.</param>
    private readonly record struct Entry(long Size, long OnServer, long Real);

    /// <summary>The file of a server in a folder.</summary>
    public static ServerDates For(ServerAddress server, string folder) =>
        new(Path.Combine(folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(server.ToString())))[..16] + ".txt"));

    /// <summary>The details of a file with its real date, if that is known.</summary>
    public FileDetails Apply(string file, FileDetails onServer) => TryGet(file, onServer, out long real) ? onServer with { ModifiedTicks = real } : onServer;

    /// <summary>Finds the real date of a file that is still the one that was uploaded.</summary>
    public bool TryGet(string file, FileDetails onServer, out long real)
    {
        bool isKnown = _entries.Value.TryGetValue(file, out var entry) && entry.Size == onServer.Size && entry.OnServer == onServer.ModifiedTicks && !onServer.IsLink;
        real = entry.Real;
        return isKnown;
    }

    /// <param name="onServer">How the server describes the file.</param>
    public void Remember(string file, FileDetails onServer, long real)
    {
        if (file.AsSpan().ContainsAny('\r', '\n')) return;
        var entry = new Entry(onServer.Size, onServer.ModifiedTicks, real);
        _entries.Value[file] = entry;
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                // Another window can do the same.
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                stream.Write(Encoding.UTF8.GetBytes(Format(file, entry)));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // It is known until the program ends, and that is better than an upload that fails.
        }
    }

    /// <summary>Everything in a folder got another path. Nothing else about the files has changed.</summary>
    public void MoveFolder(string from, string to)
    {
        string prefix = from + "/";
        foreach (var (file, entry) in _entries.Value)
        {
            if (!file.StartsWith(prefix, StringComparison.Ordinal)) continue;
            Remember($"{to}/{file[prefix.Length..]}", new FileDetails(entry.Size, entry.OnServer, FileAttributes.Normal), entry.Real);
            _entries.Value.TryRemove(file, out _);
        }
    }

    private static string Format(string file, Entry entry) => string.Create(CultureInfo.InvariantCulture, $"{entry.Size}\t{entry.OnServer}\t{entry.Real}\t{file}\n");

    private static ConcurrentDictionary<string, Entry> Load(string path)
    {
        var entries = new ConcurrentDictionary<string, Entry>(StringComparer.Ordinal);
        try
        {
            int count = 0;
            using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
            {
                while (reader.ReadLine() is { } line)
                {
                    count++;
                    string[] parts = line.Split('\t', 4);
                    if (parts.Length == 4 && Parse(parts[0]) is { } size && Parse(parts[1]) is { } onServer && Parse(parts[2]) is { } real) entries[parts[3]] = new Entry(size, onServer, real);
                }
            }

            // Files that are uploaded again and again would let it grow forever.
            if (count > 1000 && count > entries.Count * 2) Rewrite(path, entries);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Most of the time there is none.
        }

        return entries;

        static long? Parse(string text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long number) && number <= DateTime.MaxValue.Ticks ? number : null;
    }

    private static void Rewrite(string path, ConcurrentDictionary<string, Entry> entries)
    {
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllLines(temporary, entries.Select(entry => Format(entry.Key, entry.Value).TrimEnd('\n')));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
