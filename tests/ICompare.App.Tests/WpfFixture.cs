using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ICompare.App.Tests;

[CollectionDefinition(nameof(WpfFixture))]
public sealed class WpfCollection : ICollectionFixture<WpfFixture>;

/// <summary>Runs one WPF application on its own thread for all tests, because a process can only have one.</summary>
public sealed class WpfFixture : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Thread _thread;
    private Exception? _failure;

    public WpfFixture()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        _thread = new Thread(() =>
        {
            try
            {
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();

                // Without this, one failure would end the thread, and all other tests would wait for it forever.
                app.DispatcherUnhandledException += (_, e) =>
                {
                    _failure ??= e.Exception;
                    e.Handled = true;
                };
                app.Dispatcher.BeginInvoke(() => ready.SetResult(app.Dispatcher));
                app.Run();
            }
            catch (Exception e)
            {
                ready.TrySetException(e);
            }
        });
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _dispatcher = ready.Task.GetAwaiter().GetResult();
    }

    public async Task RunAsync(Func<Task> test)
    {
        _failure = null;
        try
        {
            await _dispatcher.InvokeAsync(test).Task.Unwrap();
        }
        catch (Exception e) when (_failure is not null)
        {
            throw new AggregateException(_failure, e);
        }

        if (_failure is not null) throw new AggregateException(_failure);
    }

    /// <summary>Waits until bindings, layout and drawing are done.</summary>
    public static async Task SettleAsync()
    {
        for (int i = 0; i < 3; i++) await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
    }

    public static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition(), "Timed out.");
        await SettleAsync();
    }

    /// <summary>Saves a picture of the window's content. CI publishes the folder, so the design can be reviewed.</summary>
    public static BitmapSource Capture(Window window, string name) => Capture((FrameworkElement)window.Content, window, name);

    /// <param name="content">What to show, for example a menu, which has a window of its own.</param>
    public static BitmapSource Capture(FrameworkElement content, Window window, string name)
    {
        const double scale = 1.5;

        // Tests give the main window another size with margins on the right and below. Those are not part of the picture.
        var margin = content.Margin.Left > 0 ? content.Margin : default;
        var size = new Size(margin.Left + content.ActualWidth + margin.Right, margin.Top + content.ActualHeight + margin.Bottom);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(window.Background is SolidColorBrush { Color.A: 255 } brush ? brush
                : window.TryFindResource("ApplicationBackgroundBrush") as Brush ?? Brushes.White, null, new Rect(size));

            // Without a view box, a brush leaves out empty space at the edges.
            drawing.DrawRectangle(new VisualBrush(content) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(size) }, null, new Rect(size));
        }

        var bitmap = new RenderTargetBitmap((int)(size.Width * scale), (int)(size.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        Save(bitmap, name);
        return bitmap;
    }

    public static void Save(BitmapSource bitmap, string name)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(GetPath(name + ".png"));
        encoder.Save(file);
    }

    /// <summary>Keeps a file that a test has made next to the pictures.</summary>
    public static void Keep(string path, string name) => File.Copy(path, GetPath(name), overwrite: true);

    private static string GetPath(string name)
    {
        string folder = Environment.GetEnvironmentVariable("ICOMPARE_SCREENSHOTS") ?? Path.Combine(Path.GetTempPath(), "icompare-screenshots");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, name);
    }

    public void Dispose()
    {
        _dispatcher.InvokeShutdown();
        _thread.Join(TimeSpan.FromSeconds(10));
    }
}
