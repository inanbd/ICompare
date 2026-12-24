using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using ICompare.App.Integration;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core.Integration;
using ICompare.Core.Settings;
using ICompare.Core.Updates;
using Microsoft.Win32;

namespace ICompare.App.Tests;

/// <summary>Remembers what it should have started.</summary>
internal sealed class FakeInstallation : IInstallation
{
    public bool Allows { get; set; } = true;

    public string? Target { get; set; }

    /// <summary>The contents of the file that was started.</summary>
    public string? Started { get; private set; }

    public ReleaseFile? GetFile(Release release) => release.Installer;

    public string CreateTarget() => Target ?? throw new IOException("There is no space left.");

    public Task<bool> StartAsync(string file)
    {
        Started = File.ReadAllText(file);
        return Task.FromResult(Allows);
    }
}

[Collection(nameof(WpfFixture))]
public sealed class UpdateTests(WpfFixture wpf) : WindowTests(wpf)
{
    private const string Notes = "- Right-click menu for files and folders\n- Start page with your last comparisons\n- Faster folder comparison";

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task OffersANewVersionAndInstallsIt(string theme) => ShowAsync(async (window, viewModel) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        var bar = Find<UpdateBar>(window);
        Assert.False(bar.IsVisible);

        GitHub.Publish("v1.2.0", Notes, new string('x', 300_000), "portable");
        await Update.FindAsync();
        await WpfFixture.SettleAsync();
        Assert.True(bar.IsVisible);
        Assert.Equal("ICompare 1.2.0 is available. You have 1.0.0.", Update.Title);
        Assert.True(Find<TextBlock>(bar, text => text.Text.Contains("• Start page with your last comparisons")).IsVisible);
        WpfFixture.Capture(window, "update-offered-" + theme);
        Update.OpenPageCommand.Execute(null);
        Assert.Equal("https://github.com/inanbd/ICompare/releases/tag/v1.2.0", Dialogs.Questions[^1]);

        // The user can change their mind while it is loading.
        Installation.Target = Path.Combine(Folder, "setup.exe");
        var pause = new TaskCompletionSource();
        GitHub.Pause = pause.Task;
        var updating = Update.UpdateCommand.ExecuteAsync(null);
        await WpfFixture.SettleAsync();
        Assert.Equal("Downloading ICompare 1.2.0…", Update.Title);
        WpfFixture.Capture(window, "update-downloading-" + theme);
        Update.CancelCommand.Execute(null);
        await updating;
        Assert.Equal((UpdateStep.Offered, "", null), (Update.Step, Update.Problem, Installation.Started));

        bool isClosed = false;
        window.Closed += (_, _) => isClosed = true;
        GitHub.Pause = Task.CompletedTask;
        await Update.UpdateCommand.ExecuteAsync(null);
        Assert.Equal(300_000, Installation.Started!.Length);
        Assert.True(isClosed);
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task NeverLosesChanges() => ShowAsync(async (window, viewModel) =>
    {
        viewModel.Open(Write("a.txt", "old\n"), Write("b.txt", "new\n"));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is TextCompareViewModel { HasSession: true, IsBusy: false });
        var text = (TextCompareViewModel)viewModel.SelectedTab!;
        text.CopyAllToRightCommand.Execute(null);
        Assert.True(text.HasUnsavedChanges);
        GitHub.Publish("v1.2.0", Notes, "setup", "portable");
        await Update.FindAsync();
        Installation.Target = Path.Combine(Folder, "setup.exe");

        Dialogs.SaveChoice = SaveChoice.Cancel;
        await Update.UpdateCommand.ExecuteAsync(null);
        Assert.Equal((UpdateStep.Offered, null), (Update.Step, Installation.Started));
        Assert.False(File.Exists(Installation.Target));

        // Windows asks for an administrator, and the user refuses. The program stays open.
        Dialogs.SaveChoice = SaveChoice.Save;
        Installation.Allows = false;
        await Update.UpdateCommand.ExecuteAsync(null);
        Assert.Equal((UpdateStep.Offered, "The new version was not installed."), (Update.Step, Update.Problem));
        Assert.Equal("old\n", File.ReadAllText(Path.Combine(Folder, "b.txt")));
        Assert.True(window.IsVisible && ((FrameworkElement)window.Content).IsEnabled);
    });

    [Fact]
    public Task TellsWhatWentWrong() => ShowAsync(async (window, _) =>
    {
        // Without a connection nothing is said, because nobody has asked.
        GitHub.Status = HttpStatusCode.ServiceUnavailable;
        await Update.FindAsync();
        Assert.False(Update.IsVisible);
        await Update.CheckNowCommand.ExecuteAsync(null);
        Assert.Contains("503", Update.Answer);

        GitHub.Status = null;
        GitHub.Publish("v1.2.0", Notes, "setup", "portable");
        await Update.CheckNowCommand.ExecuteAsync(null);
        Assert.StartsWith("ICompare 1.2.0 is available.", Update.Answer);
        await Update.UpdateCommand.ExecuteAsync(null);
        Assert.Equal("There is no space left.", Update.Problem);
        Installation.Target = Path.Combine(Folder, "setup.exe");
        GitHub.Files.Clear();
        await Update.UpdateCommand.ExecuteAsync(null);
        Assert.Contains("download failed", Update.Problem);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "update-problem");

        Update.PostponeCommand.Execute(null);
        Assert.False(Update.IsVisible);
        await Update.FindAsync();
        Assert.False(Update.IsVisible);
        Assert.Null(Installation.Started);
        Assert.Empty(Dialogs.Errors);
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task CanBeTurnedOffInTheSettings(string theme) => RunAsync(async () =>
    {
        string settingsPath = Path.Combine(Folder, "settings", "settings.json");
        var settings = new SettingsViewModel(
            Dialogs, new Appearance(new SettingsFile(settingsPath)), new ExplorerMenu(@"C:\none.exe", @"Software\ICompare tests\Classes"), new GitTool(@"C:\none.exe"), Settings, Update);
        var window = new SettingsWindow { DataContext = settings, ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light };
        window.Show();
        try
        {
            await WpfFixture.SettleAsync();
            var box = Find<CheckBox>(window, box => box.Name == "UpdateBox");
            Assert.True(box.IsChecked);
            Assert.Equal("This is ICompare 1.0.0.", Update.VersionText);
            await Update.CheckNowCommand.ExecuteAsync(null);
            Assert.Equal("You have the latest version.", Find<TextBlock>(window, text => text.Name == "AnswerText").Text);
            await WpfFixture.SettleAsync();
            WpfFixture.Capture(window, "settings-update-" + theme);
            box.IsChecked = false;
            Assert.False(new SettingsFile(settingsPath).Read().ChecksForUpdates);

            var licences = new LicencesWindow { Owner = window };
            licences.Show();
            string text = Find<TextBox>(licences).Text;
            Assert.Contains("MIT License", text);
            Assert.True(text.Length > 5000);
            licences.Close();
        }
        finally
        {
            window.Close();
        }

        GitHub.Publish("v1.2.0", Notes, "setup", "portable");
        await Update.FindAsync();
        Assert.False(Update.IsVisible);
    });

    [Fact]
    public async Task ReplacesAPortableProgram()
    {
        string program = Write("ICompare.exe", "1");
        var installation = new Installation(program, @"Software\ICompare tests\" + Path.GetFileName(Folder));
        Assert.False(installation.IsInstalled);
        string file = installation.CreateTarget();
        File.WriteAllText(file, "2");
        Assert.True(await installation.StartAsync(file));
        Assert.Equal((program, "2"), (installation.Successor, File.ReadAllText(program)));
        installation.CleanUp();
        for (int i = 0; i < 100 && Directory.GetFiles(Folder).Length > 1; i++) await Task.Delay(50);
        Assert.Equal([program], Directory.GetFiles(Folder));
    }

    [Fact]
    public void KnowsHowItWasInstalled()
    {
        string programs = @"Software\ICompare tests\" + Path.GetFileName(Folder);
        try
        {
            // This is what the installer writes.
            using (var key = Registry.CurrentUser.CreateSubKey(programs + @"\{6E3C1C0B-6B0F-4D53-9E0C-2B8A3F5B7D41}_is1")) key.SetValue("InstallLocation", Folder + @"\");
            var file = new ReleaseFile(new Uri("https://example.com/"), 1, "");
            var release = new Release(new Version(1, 0, 0), "", new Uri("https://example.com/"), file, file with { Size = 2 });
            var installation = new Installation(Path.Combine(Folder.ToUpperInvariant(), "ICompare.exe"), programs);
            Assert.Equal((true, 1), (installation.IsInstalled, installation.GetFile(release)!.Size));
            string target = installation.CreateTarget();
            Assert.Equal("ICompare-setup.exe", Path.GetFileName(target));
            Directory.Delete(Path.GetDirectoryName(target)!);

            // Another copy on the same computer is not the installed one.
            installation = new Installation(Path.Combine(Folder, "portable", "ICompare.exe"), programs);
            Assert.Equal((false, 2), (installation.IsInstalled, installation.GetFile(release)!.Size));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(programs);
        }
    }
}
