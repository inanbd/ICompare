using System.Text.Json;
using System.Text.Json.Serialization;

namespace ICompare.Core.Settings;

/// <summary>A small file that several windows can read and change at the same time.</summary>
internal sealed class JsonFile<T>(string path) where T : class, new()
{
    private static readonly Lock Gate = new();
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Returns an empty object if there is no file, or if it cannot be read.</summary>
    public T Read()
    {
        try
        {
            using var file = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(file, Options) ?? new T();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new T();
        }
    }

    /// <summary>Writes what a function makes of the latest content.</summary>
    /// <exception cref="IOException">The file cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be saved.</exception>
    public void Change(Func<T, T> change)
    {
        lock (Gate) Write(change(Read()));
    }

    private void Write(T content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        // Another window can read the file at the same time, and must not see half of it.
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(content, Options));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
