using System.IO;
using System.Runtime.InteropServices;
using ICompare.Core.Automation;
using ICompare.Core.Folders;
using ICompare.Core.Integration;
using ICompare.Core.Servers;
using ICompare.Core.Settings;

namespace ICompare.App.Integration;

/// <summary>What the program does without a window: it synchronises the folders of a saved comparison.</summary>
internal static class SyncProgram
{
    // The exit codes that the help describes.
    private const int AllDone = 0, PartlyDone = 1, NotDone = 2;

    /// <summary>Synchronises the folders of a saved comparison, and returns the exit code.</summary>
    public static int Run(StartRequest request)
    {
        UsePrompt();
        try
        {
            if (SavedComparisons.Default.Find(request.Name) is not { } saved || saved.Sync is null)
            {
                Console.Error.WriteLine($"There is no saved comparison \"{request.Name}\" that is set up to be synchronised. Do that in ICompare, on the start page.");
                return NotDone;
            }

            // Nobody is there to answer questions, so there is nobody who asks them.
            ServerPool.Book = new ServerBook(SettingsFile.Default, new WindowsPasswords());
            using var stopping = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stopping.Cancel();
            };
            var sync = new AutomaticSync(new RecycleBin(), UndoStore.Default, SyncLogs.Default);
            var run = Task.Run(() => sync.RunAsync(saved, request.IsPreview, Console.Out.WriteLine, null, stopping.Token)).GetAwaiter().GetResult();
            if (run.HasProblem && request.IsScheduled) SyncNotice.Start(saved.Sync.Id);
            return run.Outcome switch
            {
                SyncOutcome.Done => AllDone,
                SyncOutcome.Stopped when request.IsPreview => AllDone,
                SyncOutcome.NotDone => NotDone,
                _ => PartlyDone,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Nothing was done. {e.Message}");
            return NotDone;
        }
    }

    /// <summary>Connects to the prompt that has started this program, because Windows does not do that for a program with windows.</summary>
    private static void UsePrompt()
    {
        // The text goes into a file or to another program already.
        const int output = -11, parent = -1, file = 1, pipe = 3;
        if (GetFileType(GetStdHandle(output)) is not (file or pipe)) AttachConsole(parent);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetStdHandle(int which);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetFileType(nint handle);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int processId);
}
