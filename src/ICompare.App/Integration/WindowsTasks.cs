using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using ICompare.Core.Automation;
using ICompare.Core.Integration;
using ICompare.Core.Settings;

namespace ICompare.App.Integration;

/// <summary>
/// Jobs in the Task Scheduler of Windows. They belong to the current user, so no administrator rights are needed.
/// </summary>
/// <param name="program">The full path of the program that the tasks start.</param>
public sealed class WindowsTasks(string program) : ISyncTasks
{
    public string Program => program;

    // What the Task Scheduler calls TASK_CREATE_OR_UPDATE, TASK_LOGON_INTERACTIVE_TOKEN and TASK_ENUM_HIDDEN.
    private const int CreateOrUpdate = 6, InteractiveToken = 3, WithHidden = 1;

    public void Set(SavedComparison saved) => Use(folder =>
    {
        using var user = WindowsIdentity.GetCurrent();
        folder.RegisterTask(SyncTask.GetName(saved.Sync!.Id), SyncTask.CreateXml(saved, program, user.User!.Value, DateTime.Now), CreateOrUpdate, null, null, InteractiveToken, null);
        return true;
    });

    public void Remove(Guid job) => Use(folder =>
    {
        if (Find(folder, job) is not null) folder.DeleteTask(SyncTask.GetName(job), 0);
        return true;
    });

    public bool IsReady(Guid job) => Use(folder => Find(folder, job) is { } task && File.Exists(GetProgram(task)));

    public async Task RunAsync(Guid job)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, [StartRequest.SyncOption, job.ToString()])) ?? throw new IOException("It did not start.");
            await process.WaitForExitAsync();
        }
        catch (Win32Exception e)
        {
            throw new IOException(e.Message, e);
        }
    }

    /// <summary>Removes everything that starts this copy of the program.</summary>
    public void RemoveAll() => Use(folder =>
    {
        var names = new List<string>();
        dynamic tasks = folder.GetTasks(WithHidden);
        for (int i = 1; i <= tasks.Count; i++)
        {
            dynamic task = tasks.Item(i);
            if (SyncTask.FindJob((string)task.Name) is not null && string.Equals(GetProgram(task), program, StringComparison.OrdinalIgnoreCase)) names.Add((string)task.Name);
        }

        foreach (string name in names) folder.DeleteTask(name, 0);
        return true;
    });

    private static dynamic? Find(dynamic folder, Guid job)
    {
        try
        {
            return folder.GetTask(SyncTask.GetName(job));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static string GetProgram(dynamic task) => (string)task.Definition.Actions.Item(1).Path;

    /// <summary>Does something with the folder that all programs of a user may use.</summary>
    private static T Use<T>(Func<dynamic, T> action)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new IOException("The Task Scheduler of Windows is not there.");
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            return action(service.GetFolder(@"\"));
        }
        catch (Exception e) when (e is COMException or ArgumentException)
        {
            throw new IOException($"The Task Scheduler of Windows does not accept this. {e.Message}", e);
        }
    }
}
