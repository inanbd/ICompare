using System.Text.Json;
using System.Text.Json.Serialization;

namespace ICompare.Core.Settings;

public enum Theme
{
    /// <summary>Light or dark, whichever is chosen in Windows.</summary>
    System,
    Light,
    Dark,
}

/// <summary>What the user chose, apart from what is kept in Windows or Git.</summary>
public sealed record UserSettings
{
    public Theme Theme { get; init; }
}

/// <summary>Remembers the settings of the user.</summary>
public sealed class SettingsFile(string path)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>The file of the current user.</summary>
    public static SettingsFile Default { get; } =
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ICompare", "settings.json"));

    /// <summary>Returns the usual settings if there are none, or if they cannot be read.</summary>
    public UserSettings Read()
    {
        try
        {
            using var file = File.OpenRead(path);
            return JsonSerializer.Deserialize<UserSettings>(file, Options) ?? new UserSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new UserSettings();
        }
    }

    /// <exception cref="IOException">The settings cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">The settings cannot be saved.</exception>
    public void Write(UserSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        // Another window can read them at the same time, and must not see half of them.
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, Options));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
