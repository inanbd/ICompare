using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.App.Controls;
using ICompare.App.Integration;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Automation;
using ICompare.Core.Folders;
using ICompare.Core.Settings;
using ICompare.Core.Tests.Updates;
using ICompare.Core.Updates;

namespace ICompare.App.Tests;

/// <summary>Base for tests that need the main window and a folder with files.</summary>
public abstract class WindowTests : IDisposable
{
    private readonly WpfFixture _wpf;

    protected WindowTests(WpfFixture wpf)
    {
        _wpf = wpf;
        History = new History(Path.Combine(Folder, "settings", "history.json"));
        Saved = new SavedComparisons(Path.Combine(Folder, "settings", "saved.json"));
        Logs = new SyncLogs(Path.Combine(Folder, "settings", "logs"));
        Undo = new UndoStore(Path.Combine(Folder, "settings", "undo"));
        Settings = new SettingsFile(Path.Combine(Folder, "settings", "settings.json"));
        Update = CreateUpdate("1.0.0", Installation);
    }

    protected string Folder { get; } = Directory.CreateTempSubdirectory("icompare-ui").FullName;

    private protected FakeDialogs Dialogs { get; } = new();

    /// <summary>What the start page lists. Not the one of the user who runs the tests.</summary>
    private protected History History { get; }

    private protected SavedComparisons Saved { get; }

    /// <summary>What Windows would start at the right time.</summary>
    private protected FakeTasks Tasks { get; } = new();

    private protected SyncLogs Logs { get; }

    private protected UndoStore Undo { get; }

    private protected SettingsFile Settings { get; }

    /// <summary>Where new versions come from in tests.</summary>
    private protected FakeGitHub GitHub { get; } = new();

    private protected FakeInstallation Installation { get; } = new();

    private protected UpdateViewModel Update { get; }

    private protected UpdateViewModel CreateUpdate(string version, IInstallation installation) =>
        new(Dialogs, GitHub.Source, new UpdateCheck(GitHub.Source, new Version(version), Settings), installation);

    public virtual void Dispose()
    {
        Directory.Delete(Folder, recursive: true);
        GC.SuppressFinalize(this);
    }

    protected string Write(string name, string text)
    {
        string path = Path.Combine(Folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>Runs a test on the thread of the app.</summary>
    protected Task RunAsync(Func<Task> test) => _wpf.RunAsync(test);

    /// <summary>Opens the main window and closes it after the test.</summary>
    private protected Task ShowAsync(Func<MainWindow, MainViewModel, Task> test) => RunAsync(async () =>
    {
        var viewModel = new MainViewModel(Dialogs, new RecycleBin(), History, new SyncJobs(Saved, Tasks, Logs), Undo, Settings, Update);
        var window = new MainWindow { DataContext = viewModel };
        window.Show();
        try
        {
            await WpfFixture.SettleAsync();
            await ResizeAsync(window, UsualSize.Width, UsualSize.Height);
            await test(window, viewModel);
        }
        finally
        {
            Dialogs.SaveChoice = SaveChoice.Discard;
            window.Close();
        }
    });

    /// <summary>The size of the content of a new window on a normal screen.</summary>
    protected static readonly Size UsualSize = new(1264, 761);

    /// <summary>
    /// Changes the size of what is in a window. Windows does not let the window itself become larger than the screen,
    /// which is small on a build server, so the content reaches beyond its edges instead.
    /// </summary>
    protected static Task ResizeAsync(Window window, double width, double height)
    {
        var content = (FrameworkElement)window.Content;
        double right = content.ActualWidth + content.Margin.Right - width, bottom = content.ActualHeight + content.Margin.Bottom - height;
        content.Margin = new Thickness(0, 0, right, bottom);
        return WpfFixture.SettleAsync();
    }

    protected static T Find<T>(DependencyObject root, Func<T, bool>? condition = null) where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>([root]);
        while (queue.TryDequeue(out var current))
        {
            if (current is T found && condition?.Invoke(found) != false) return found;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(current); i++) queue.Enqueue(VisualTreeHelper.GetChild(current, i));
        }

        throw new InvalidOperationException($"No {typeof(T).Name} found.");
    }

    protected static void Press(UIElement element, Key key) => element.RaiseEvent(
        new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(element)!, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });

    protected static void Type(TextSurface surface, string text) =>
        TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, surface, text));

    /// <summary>A point just inside the left edge of a character.</summary>
    protected static Point At(TextSurface surface, CompareSide side, int line, int index)
    {
        var area = surface.GetCharacterArea(side, line, index);
        return new Point(area.X + area.Width * 0.2, area.Y + area.Height / 2);
    }

    protected static int CountColors(BitmapSource bitmap)
    {
        int stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        var colors = new HashSet<int>();
        for (int i = 0; i < pixels.Length; i += 4) colors.Add(BitConverter.ToInt32(pixels, i));
        return colors.Count;
    }
}
