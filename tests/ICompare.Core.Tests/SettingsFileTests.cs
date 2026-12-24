using ICompare.Core.Folders;
using ICompare.Core.Servers;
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
        Assert.Equal((Theme.System, 0), (file.Read().Theme, file.Read().Servers.Count));
        file.Change(settings => settings with { Theme = Theme.Light });
        file.Change(settings => settings with { Servers = [new SavedServer("sftp://me@host", "me", "key")] });
        file.Change(settings => settings with { Theme = Theme.Dark });
        var saved = new SettingsFile(path).Read();
        Assert.Equal(Theme.Dark, saved.Theme);
        Assert.Equal([new SavedServer("sftp://me@host", "me", "key")], saved.Servers);
        Assert.Contains("\"theme\": \"dark\"", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ \"theme\": ")]
    [InlineData("{ \"theme\": \"purple\" }")]
    [InlineData("{ \"servers\": null }")]
    [InlineData("{ \"contents\": null }")]
    [InlineData("{ \"contents\": { \"options\": null } }")]
    [InlineData("{ \"servers\": [ null, { \"address\": \"sftp://host\" } ] }")]
    public void Damaged_settings_do_not_keep_the_program_from_starting(string text)
    {
        string path = Path.Combine(_folder, "settings.json");
        File.WriteAllText(path, text);
        var settings = new SettingsFile(path).Read();
        Assert.Equal((Theme.System, 0), (settings.Theme, settings.Servers.Count));
        Assert.Equal(new ContentSettings { Options = new ContentOptions() }, settings.Contents);
    }
}
