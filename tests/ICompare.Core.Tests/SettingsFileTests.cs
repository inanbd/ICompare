using ICompare.Core.Settings;

namespace ICompare.Core.Tests;

public sealed class SettingsFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-settings").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void Settings_are_remembered()
    {
        string path = Path.Combine(_folder, "ICompare", "settings.json");
        var file = new SettingsFile(path);
        Assert.Equal(new UserSettings { Theme = Theme.System }, file.Read());
        file.Write(new UserSettings { Theme = Theme.Light });
        file.Write(new UserSettings { Theme = Theme.Dark });
        Assert.Equal(new UserSettings { Theme = Theme.Dark }, new SettingsFile(path).Read());
        Assert.Contains("\"theme\": \"dark\"", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ \"theme\": ")]
    [InlineData("{ \"theme\": \"purple\" }")]
    public void Damaged_settings_do_not_keep_the_program_from_starting(string text)
    {
        string path = Path.Combine(_folder, "settings.json");
        File.WriteAllText(path, text);
        Assert.Equal(new UserSettings(), new SettingsFile(path).Read());
    }
}
