using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Threading;
using ICompare.Core.Automation;
using ICompare.Core.Integration;

namespace ICompare.App.Integration;

/// <summary>Tells the user that a job had a problem when it was started by Windows.</summary>
internal static class SyncNotice
{
    /// <summary>What closes all messages. The installer knows this name too.</summary>
    private const string ClosingName = @"Local\ICompareClosesNotices";

    /// <summary>How often to look if somebody has taken care of the problem.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Shows the message in another program, because Windows does not start the job again while the first one is
    /// still waiting for a click.
    /// </summary>
    public static void Start(Guid job)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, [StartRequest.SyncNoticeOption, job.ToString()]))?.Dispose();
        }
        catch (Win32Exception)
        {
            // The start page shows it too.
        }
    }

    /// <summary>Stays next to the clock until the user clicks on it or opens ICompare, or until the problem is gone.</summary>
    /// <returns>True if the user has clicked on it.</returns>
    public static bool Show(string job)
    {
        if (!Guid.TryParse(job, out var id)) return false;

        // One for each job is enough, however often it goes wrong.
        using var only = new Mutex(false, $@"Local\ICompareNotice-{id:N}", out bool isFirst);
        if (!isFirst || FindProblem(id) is not { } problem) return false;
        using var closing = new EventWaitHandle(false, EventResetMode.ManualReset, ClosingName);
        bool isClicked = false;
        var frame = new DispatcherFrame();
        using var notice = new TrayNotice($"“{problem.Name}” had a problem", problem.Summary);
        notice.Clicked += (_, _) =>
        {
            isClicked = true;
            frame.Continue = false;
        };
        var timer = new DispatcherTimer { Interval = Interval };
        timer.Tick += (_, _) => frame.Continue &= !closing.WaitOne(0) && FindProblem(id) is not null;
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        return isClicked;
    }

    /// <summary>Closes the messages, because the user sees the start page now.</summary>
    public static void CloseAll()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(ClosingName, out var closing)) return;
            using (closing) closing.Set();
        }
        catch (UnauthorizedAccessException)
        {
            // They belong to a program that runs as administrator.
        }
    }

    private static SyncRun? FindProblem(Guid job) =>
        SyncLogs.Default.Read().FirstOrDefault(run => run.Job == job && run.Outcome is not (SyncOutcome.Running or SyncOutcome.Stopped)) is { HasProblem: true } run ? run : null;
}
