using System.Diagnostics;
using System.IO;
using System.Security;
using System.Windows;
using ICompare.App.Integration;
using ICompare.Core.Integration;

namespace ICompare.App;

internal static class Program
{
    /// <summary>How long to look for a window that takes the comparison before opening a new one.</summary>
    private static readonly TimeSpan SearchTime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>See <see cref="StartRequest.Help"/> for the arguments.</summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var request = StartRequest.Parse(args);
        try
        {
            var menu = new ExplorerMenu(Environment.ProcessPath!);
            var git = new GitTool(Environment.ProcessPath!);
            switch (request.Action)
            {
                case StartAction.EnableExplorer: menu.Enable(); return 0;
                case StartAction.DisableExplorer: menu.Disable(); return 0;
                case StartAction.EnableGit: git.EnableAsync().GetAwaiter().GetResult(); return 0;
                case StartAction.DisableGit: git.DisableAsync().GetAwaiter().GetResult(); return 0;
                case StartAction.SelectLeft: menu.SelectLeft(request.Left); return 0;
                case StartAction.CompareToLeft: request = new StartRequest(StartAction.Open, menu.LeftPath ?? "", request.Left); break;

                // The caller may be waiting for this window to close, so nothing else goes into it.
                case StartAction.Open when request.Left.Length + request.Right.Length > 0:
                case StartAction.Merge: return Run(request, null);

                case StartAction.ShowHelp:
                    string text = request.Error is null ? StartRequest.Help : $"{request.Error}\n\n{StartRequest.Help}";
                    MessageBox.Show(text, "ICompare", MessageBoxButton.OK, request.Error is null ? MessageBoxImage.Information : MessageBoxImage.Error);
                    return request.Error is null ? 0 : 1;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            MessageBox.Show(e.Message, "ICompare", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }

        return RunOrHandOver(request);
    }

    /// <summary>Opens a window, unless there is one already that takes the comparison.</summary>
    private static int RunOrHandOver(StartRequest request)
    {
        string name = WindowChannel.DefaultName;
        var channel = WindowChannel.TryOpen(name);
        if (request.Left.Length + request.Right.Length > 0)
        {
            try
            {
                // The other window can be busy or just closing, so this may take more than one attempt.
                for (long start = Stopwatch.GetTimestamp(); channel is null && Stopwatch.GetElapsedTime(start) < SearchTime; channel = WindowChannel.TryOpen(name))
                {
                    if (WindowChannel.TrySendAsync(name, request).GetAwaiter().GetResult()) return 0;
                    Thread.Sleep(RetryDelay);
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Windows keeps programs that run as administrator apart from the others.
            }
        }

        using (channel) return Run(request, channel);
    }

    private static int Run(StartRequest request, WindowChannel? channel)
    {
        var app = new App();
        app.InitializeComponent();

        // Not before the app runs, because work in the background could not come back to this thread yet.
        app.Startup += (_, _) => app.ShowMainWindow(request, channel);
        return app.Run();
    }
}
