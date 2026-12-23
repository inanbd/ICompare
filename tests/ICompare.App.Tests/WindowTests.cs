using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;

namespace ICompare.App.Tests;

/// <summary>Base for tests that need the main window and a folder with files.</summary>
public abstract class WindowTests(WpfFixture wpf) : IDisposable
{
    protected string Folder { get; } = Directory.CreateTempSubdirectory("icompare-ui").FullName;

    private protected FakeDialogs Dialogs { get; } = new();

    public void Dispose()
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
    protected Task RunAsync(Func<Task> test) => wpf.RunAsync(test);

    /// <summary>Opens the main window and closes it after the test.</summary>
    private protected Task ShowAsync(Func<MainWindow, MainViewModel, Task> test) => RunAsync(async () =>
    {
        var viewModel = new MainViewModel(Dialogs, new RecycleBin());
        var window = new MainWindow { DataContext = viewModel };
        window.Show();
        try
        {
            await WpfFixture.SettleAsync();
            await test(window, viewModel);
        }
        finally
        {
            Dialogs.SaveChoice = SaveChoice.Discard;
            window.Close();
        }
    });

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
