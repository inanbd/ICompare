using System.IO;
using System.Security;
using System.Windows;
using ICompare.App.Integration;
using ICompare.Core.Integration;

namespace ICompare.App;

internal static class Program
{
    /// <summary>How often to look for a running window before giving up. It can be closed at any moment.</summary>
    private const int MaxAttempts = 3;

    /// <summary>See <see cref="StartRequest.Help"/> for the arguments.</summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var request = StartRequest.Parse(args);
        try
        {
            var menu = new ExplorerMenu(Environment.ProcessPath!);
            var git = new GitDiffTool(Environment.ProcessPath!);
            switch (request.Action)
            {
                case StartAction.EnableExplorer: menu.Enable(); return 0;
                case StartAction.DisableExplorer: menu.Disable(); return 0;
                case StartAction.EnableGit: git.EnableAsync().GetAwaiter().GetResult(); return 0;
                case StartAction.DisableGit: git.DisableAsync().GetAwaiter().GetResult(); return 0;
                case StartAction.SelectLeft: menu.SelectLeft(request.Left); return 0;
                case StartAction.CompareToLeft: request = new StartRequest(StartAction.Open, menu.LeftPath ?? "", request.Left); break;

                // The caller may be waiting for this window to close, so nothing else goes into it.
                case StartAction.Open when request.Left.Length + request.Right.Length > 0: return Run(request, null);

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

        string name = WindowChannel.DefaultName;
        bool isEmpty = request is { Action: StartAction.Open, Left: "", Right: "" };
        for (int i = 0; i < MaxAttempts; i++)
        {
            using var channel = WindowChannel.TryOpen(name);
            if (channel is not null || isEmpty) return Run(request, channel);
            if (WindowChannel.TrySendAsync(name, request).GetAwaiter().GetResult()) return 0;
        }

        return Run(request, null);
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
