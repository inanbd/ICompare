using System.Text.Json;
using System.Text.Json.Serialization;

namespace ICompare.Core.Settings;

internal static class JsonFile
{
    /// <summary>How everything is written that people may want to read or change by hand.</summary>
    public static JsonSerializerOptions Options { get; } = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}

/// <summary>A small file that several windows can read and change at the same time.</summary>
internal sealed class JsonFile<T>(string path) where T : class, new()
{
    // A virus scanner or a backup can have the file open, but not for long.
    private const int Attempts = 10;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(25);

    private static readonly Lock Gate = new();

    /// <summary>Returns an empty object if there is no file, or if it cannot be read.</summary>
    public T Read()
    {
        try
        {
            return Load();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new T();
        }
    }

    /// <summary>
    /// Writes what a function makes of the latest content. If the file is there but cannot be read, it stays as it is,
    /// because everything in it would be lost otherwise. If it is damaged, a copy of it is kept next to it.
    /// </summary>
    /// <exception cref="IOException">The file cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be saved.</exception>
    public void Change(Func<T, T> change)
    {
        lock (Gate) Write(change(Load(keepsDamaged: true)));
    }

    /// <summary>Returns an empty object if there is no file, or if it is damaged.</summary>
    private T Load(bool keepsDamaged = false)
    {
        try
        {
            // Another window can put a new file in the place of this one meanwhile.
            using var file = Retry(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return JsonSerializer.Deserialize<T>(file, JsonFile.Options) ?? new T();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new T();
        }
        catch (JsonException)
        {
            // Mostly somebody has edited it by hand, and does not want to do that again because of one comma.
            if (keepsDamaged) File.Copy(path, path + ".damaged", overwrite: true);
            return new T();
        }
    }

    private static TResult Retry<TResult>(Func<TResult> action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception e) when (attempt < Attempts && (e is UnauthorizedAccessException || (e is IOException and not (FileNotFoundException or DirectoryNotFoundException))))
            {
                Thread.Sleep(RetryDelay);
            }
        }
    }

    private void Write(T content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        // Another window can read the file at the same time, and must not see half of it.
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(file, content, JsonFile.Options);
                file.Flush(flushToDisk: true); // Or the file could be empty after a power failure.
            }

            Retry(() =>
            {
                File.Move(temporary, path, overwrite: true);
                return true;
            });
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
