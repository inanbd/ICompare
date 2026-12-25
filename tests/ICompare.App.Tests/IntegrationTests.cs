using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.App.Controls;
using ICompare.App.Integration;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Folders;
using ICompare.Core.Integration;
using ICompare.Core.Settings;
using Microsoft.Win32;

namespace ICompare.App.Tests;

/// <summary>Explorer's menu, the settings window, and comparisons that come from outside the window.</summary>
[Collection(nameof(WpfFixture))]
public sealed class IntegrationTests : WindowTests, IDisposable
{
    private const string Executable = @"C:\Program Files\ICompare\ICompare.exe";

    private readonly string _classes = $@"Software\ICompare.Tests\{Guid.NewGuid():N}";
    private readonly ExplorerMenu _menu;

    public IntegrationTests(WpfFixture wpf) : base(wpf) => _menu = new ExplorerMenu(Executable, _classes);

    void IDisposable.Dispose()
    {
        Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_classes, throwOnMissingSubKey: false);
    }

    private string? Read(string verb, string name = "")
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{_classes}\{verb}");
        return key?.GetValue(name) as string;
    }

    [Fact]
    public void TheExplorerMenuTurnsOnAndOff()
    {
        Assert.False(_menu.IsEnabled || _menu.UsesOtherCopy);
        _menu.Enable();
        _menu.Enable();
        Assert.True(_menu.IsEnabled);
        Assert.Equal($"\"{Executable}\" --add \"%1\"", Read(@"*\shell\ICompare.Compare\command"));
        Assert.Equal($"\"{Executable}\" --select-left \"%1\"", Read(@"Directory\shell\ICompare.Select\command"));

        var other = new ExplorerMenu(@"D:\ICompare.exe", _classes);
        Assert.True(other is { IsEnabled: false, UsesOtherCopy: true });

        _menu.SelectLeft(Folder);
        _menu.Disable();
        _menu.Disable();
        Assert.False(_menu.IsEnabled || _menu.UsesOtherCopy);
        Assert.Null(_menu.LeftPath);
        foreach (string kind in new[] { "*", "Directory" })
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{_classes}\{kind}\shell");
            Assert.Empty(key!.GetSubKeyNames());
        }

        Assert.All(new[] { ".icsnap", "ICompare.Snapshot" }, name => Assert.Null(Read(name)));
        using var archives = Registry.CurrentUser.OpenSubKey($@"{_classes}\SystemFileAssociations");
        Assert.Empty(archives!.GetSubKeyNames());
    }

    [Fact]
    public void SnapshotsOpenWithADoubleClick()
    {
        _menu.Repair();
        Assert.Null(Read(".icsnap"));

        _menu.Enable();
        Assert.Equal(("ICompare.Snapshot", $"\"{Executable}\" \"%1\""), (Read(".icsnap"), Read(@"ICompare.Snapshot\shell\open\command")));

        // The menu can be from a version that did not know snapshots.
        foreach (string name in new[] { ".icsnap", "ICompare.Snapshot" }) Registry.CurrentUser.DeleteSubKeyTree($@"{_classes}\{name}");
        _menu.Repair();
        Assert.Equal(("ICompare.Snapshot", $"\"{Executable}\" \"%1\""), (Read(".icsnap"), Read(@"ICompare.Snapshot\shell\open\command")));
    }

    [Fact]
    public void TheLeftSideAppearsInTheMenuOfItsKind()
    {
        string file = Write("R&D %1.txt", "text");
        _menu.Enable();
        _menu.SelectLeft(file);
        Assert.Equal(file, _menu.LeftPath);
        Assert.Equal("Compare with “R&&D %1.txt”", Read(@"*\shell\ICompare.CompareTo", "MUIVerb"));
        Assert.Equal($"\"{Executable}\" --compare-to-left \"%1\"", Read(@"*\shell\ICompare.CompareTo\command"));
        Assert.Null(Read(@"Directory\shell\ICompare.CompareTo", "MUIVerb"));

        _menu.SelectLeft(Folder);
        Assert.Equal(Folder, _menu.LeftPath);
        Assert.Null(Read(@"*\shell\ICompare.CompareTo", "MUIVerb"));
        Assert.StartsWith("Compare with “icompare-ui", Read(@"Directory\shell\ICompare.CompareTo", "MUIVerb"));

        // A folder can be compared with an archive, and the other way round.
        const string zipMenu = @"SystemFileAssociations\.zip\shell";
        Assert.StartsWith("Compare with “icompare-ui", Read($@"{zipMenu}\ICompare.CompareTo", "MUIVerb"));
        string archive = Path.Combine(Folder, "a.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create)) zip.CreateEntry("a.txt");
        _menu.SelectLeft(archive);
        Assert.Equal("Compare with “a.zip”", Read(@"*\shell\ICompare.CompareTo", "MUIVerb"));
        Assert.Equal("Compare with “a.zip”", Read(@"Directory\shell\ICompare.CompareTo", "MUIVerb"));
        using (var key = Registry.CurrentUser.OpenSubKey($@"{_classes}\{zipMenu}")) Assert.Null(key);
        _menu.SelectLeft(Folder);

        Assert.Throws<FileNotFoundException>(() => _menu.SelectLeft(Path.Combine(Folder, "missing")));
        Assert.Equal(Folder, _menu.LeftPath);
        Assert.Equal(56, ExplorerMenu.GetCompareToText(new string('x', 200)).Length);
    }

    [Fact]
    public async Task OneWindowReceivesTheComparisonsOfOthers()
    {
        string name = $"ICompare-test-{Guid.NewGuid():N}";
        var requests = new[]
        {
            new StartRequest(StartAction.Add, @"C:\ü 漢 “x”.txt"), new StartRequest(StartAction.Open, "a", "b"), new StartRequest(StartAction.Add, "c"),
        };
        var received = new List<StartRequest>();
        var channel = WindowChannel.TryOpen(name);
        Assert.NotNull(channel);
        Assert.Null(WindowChannel.TryOpen(name));

        // The first one is sent before anybody listens, like while the first window is still opening.
        var early = WindowChannel.TrySendAsync(name, requests[0]);
        await Task.Delay(100);
        var receiving = channel.ReceiveAsync(received.Add);
        Assert.True(await early);
        var later = await Task.WhenAll(requests[1..].Select(request => WindowChannel.TrySendAsync(name, request)));
        Assert.All(later, Assert.True);
        Assert.Equal(requests[0], received[0]);
        Assert.Equal(requests.ToHashSet(), received.ToHashSet());

        channel.Dispose();
        await receiving.WaitAsync(TimeSpan.FromSeconds(10));
        using var next = WindowChannel.TryOpen(name);
        Assert.NotNull(next);
    }

    private static StartRequest Add(string path) => new(StartAction.Add, path);

    [Fact]
    public Task TwoSelectedFilesAreComparedInOrder() => ShowAsync(async (_, viewModel) =>
    {
        string v9 = Write("version 9.txt", "a"), v10 = Write("version 10.txt", "b");
        viewModel.Start(Add(v10));
        Assert.Equal((v10, ""), (viewModel.SelectedTab!.LeftPath, viewModel.SelectedTab.RightPath));
        viewModel.Start(Add(v9));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
        Assert.Equal("version 9.txt ↔ version 10.txt", viewModel.SelectedTab.Title);
        Assert.Single(viewModel.Tabs);

        // The next two get a tab of their own.
        viewModel.Start(Add(v9));
        viewModel.Start(Add(v10));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
        Assert.Equal(2, viewModel.Tabs.Count);

        // A path that the user has changed is left alone.
        viewModel.Start(Add(v9));
        viewModel.SelectedTab.RightPath = "typing";
        viewModel.Start(Add(v10));
        Assert.Equal(4, viewModel.Tabs.Count);
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task GitFoldersAreComparedByTheirContents() => ShowAsync(async (_, viewModel) =>
    {
        // Same size and date, like the files that Git has just written.
        foreach (var (name, text) in new[] { ("left/a.txt", "one"), ("right/a.txt", "two"), ("right/new.txt", "x") })
        {
            File.SetLastWriteTimeUtc(Write(name, text), new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc));
        }

        viewModel.Start(new StartRequest(StartAction.Open, Path.Combine(Folder, "left"), Path.Combine(Folder, "right"), ReadsContents: true));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false });
        var tab = (FolderCompareViewModel)viewModel.SelectedTab!;
        Assert.Equal(FolderCompareMode.Contents, tab.Mode);
        Assert.Equal("1 different, 1 only on the right", tab.SummaryText);
        Assert.Single(viewModel.Tabs);
    });

    [Fact]
    public Task AFileThatGitAddedHasNoLeftSide() => ShowAsync(async (window, viewModel) =>
    {
        string path = Write("Discount.cs", "class Discount\r\n{\r\n}\r\n");
        viewModel.Start(StartRequest.Parse(["--contents", "nul", path]));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
        var tab = (TextCompareViewModel)viewModel.SelectedTab!;
        Assert.Equal("(no file) ↔ Discount.cs", tab.Title);
        Assert.Equal("The file exists only on the right", tab.SummaryText);
        WpfFixture.Capture(window, "no-file");

        Assert.False(tab.CopyToLeftCommand.CanExecute(null) || tab.CopyAllToLeftCommand.CanExecute(null));
        Assert.True(tab.CopyToRightCommand.CanExecute(null));
        tab.Editor!.SetCaret(CompareSide.Left, 0, 0, extend: false);
        tab.Editor.Paste("text");
        Assert.Equal("There is no file on this side.", tab.Notice);
        Assert.False(tab.HasUnsavedChanges);

        await tab.SwapCommand.ExecuteAsync(null);
        Assert.Equal("Discount.cs ↔ (no file)", tab.Title);
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task TheThemeCanBeChosenAndIsRemembered() => ShowAsync(async (window, viewModel) =>
    {
        var file = new SettingsFile(Path.Combine(Folder, "settings.json"));
        string lines = string.Concat(Enumerable.Range(1, 200).Select(i => $"line {i}\n"));
        viewModel.Open(Write("a.txt", lines), Write("b.txt", lines.Replace("line 60\n", "another line\n")));
        await WpfFixture.WaitUntilAsync(() => ((TextCompareViewModel)viewModel.SelectedTab!).HasSession);
        var surface = Find<DiffSurface>(window);
        Assert.True(surface.IsKeyboardFocused);
        surface.TopRow = 100;
        var settings = new SettingsViewModel(Dialogs, new Appearance(file), _menu, new GitTool(Executable), Settings, Update);
        var settingsWindow = new SettingsWindow { DataContext = settings, Owner = window };
        settingsWindow.Show();
        try
        {
            await WpfFixture.SettleAsync();
            Assert.True(GetButton("SystemButton").IsChecked);

            int step = 1;

            // Both windows change while they are open, and so does what is drawn without WPF's own controls.
            foreach (string name in new[] { "Dark", "Light", "Dark" })
            {
                ((ISelectionItemProvider)new RadioButtonAutomationPeer(GetButton(name + "Button"))).Select();
                await WpfFixture.SettleAsync();
                Assert.Equal(name, file.Read().Theme.ToString());
                Assert.Equal(name, new Appearance(file).Theme.ToString());

                // The view is still the same one, and shows the same lines.
                Assert.Same(surface, Find<DiffSurface>(window));
                Assert.Equal(100, surface.TopRow);

                // Text is bright on a dark background.
                string state = $"app {Application.Current.ThemeMode}, settings {GetTextColor(settingsWindow)}, window {GetTextColor(window)}, "
                    + $"surface {GetTextColor(surface)} with {surface.GetValue(TextElement.ForegroundProperty)}, background {GetBackground(surface)}";
                WpfFixture.Capture(window, $"theme-{step++}-{name}");
                Assert.True(name == "Dark" == GetTextColor(settingsWindow).R > 128, state);
                Assert.True(name == "Dark" == GetTextColor(surface).R > 128, state);
                Assert.True(name == "Dark" == GetBackground(surface).R < 128, state);
            }

            Assert.Empty(Dialogs.Errors);
        }
        finally
        {
            settingsWindow.Close();
            settings.Theme = Theme.System;
        }

        // The user can go on with the keyboard.
        await WpfFixture.SettleAsync();
        Assert.True(surface.IsKeyboardFocused, $"The focus is on {Keyboard.FocusedElement}.");

        RadioButton GetButton(string name) => Find<RadioButton>(settingsWindow, button => button.Name == name);

        static Color GetTextColor(FrameworkElement element) => ((SolidColorBrush)element.FindResource("TextFillColorPrimaryBrush")).Color;

        // The colour of a pixel to the right of the short lines, as it was drawn last.
        static Color GetBackground(FrameworkElement element)
        {
            // Draws the element if it has to be drawn again, and otherwise not.
            element.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(element);
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(bitmap.PixelWidth / 3, bitmap.PixelHeight - 20, 1, 1), pixel, 4, 0);
            return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
        }
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task TheSettingsWindowChangesExplorerAndGit(string theme) => RunAsync(async () =>
    {
        // The real Git, with a settings file of its own.
        string? original = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", Write("git-settings", "[diff]\n\ttool = vimdiff\n"));
        var settings = new SettingsViewModel(Dialogs, new Appearance(new SettingsFile(Path.Combine(Folder, "settings.json"))), _menu, new GitTool(Executable), Settings, Update);
        var window = new SettingsWindow { DataContext = settings, ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light };
        window.Show();
        try
        {
            await WpfFixture.WaitUntilAsync(() => settings.CanUseGit);
            CheckBox explorerBox = Find<CheckBox>(window, box => box.Name == "ExplorerBox"), gitBox = Find<CheckBox>(window, box => box.Name == "GitBox");
            Assert.True(explorerBox.IsChecked == false && gitBox.IsChecked == false);
            Assert.Contains("Git uses “vimdiff” now", settings.GitText);

            Click(explorerBox);
            Click(gitBox);
            await WpfFixture.WaitUntilAsync(() => settings.GitText.Contains("one changed file after the other"));
            Assert.True(explorerBox.IsChecked == true && gitBox.IsChecked == true && _menu.IsEnabled);
            WpfFixture.Capture(window, "settings-" + theme);

            // Clicking again before Git has finished ends with what was clicked last.
            Click(explorerBox);
            foreach (var box in new[] { gitBox, gitBox, gitBox }) Click(box);
            await WpfFixture.WaitUntilAsync(() => settings.GitText.Contains("vimdiff"));
            Assert.True(explorerBox.IsChecked == false && gitBox.IsChecked == false && !_menu.IsEnabled);
            Assert.Contains("Git uses “vimdiff” now", settings.GitText);
            Assert.Empty(Dialogs.Errors);
        }
        finally
        {
            window.Close();
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", original);
        }

        static void Click(CheckBox box)
        {
            IToggleProvider peer = new CheckBoxAutomationPeer(box);
            peer.Toggle();
        }
    });
}
