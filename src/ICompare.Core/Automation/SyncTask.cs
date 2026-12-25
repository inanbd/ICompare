using System.Globalization;
using System.Xml.Linq;
using ICompare.Core.Integration;
using ICompare.Core.Settings;

namespace ICompare.Core.Automation;

/// <summary>Describes a job for the Task Scheduler of Windows, which starts the program at the right time.</summary>
public static class SyncTask
{
    private static readonly XNamespace Schema = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>The name of the task. It does not depend on the name of the comparison, which can change.</summary>
    public static string GetName(Guid job) => $"ICompare sync {job:D}";

    /// <summary>The job that a task was made for, or null if it is about something else.</summary>
    public static Guid? FindJob(string taskName) => taskName.StartsWith("ICompare sync ", StringComparison.Ordinal) && Guid.TryParse(taskName.AsSpan(14), out var job) ? job : null;

    /// <summary>The definition of a task.</summary>
    /// <param name="saved">A comparison with a job that has a schedule.</param>
    /// <param name="program">The path of this program.</param>
    /// <param name="user">Who the task belongs to, for example DOMAIN\name.</param>
    /// <param name="today">The local date from which on it runs.</param>
    public static string CreateXml(SavedComparison saved, string program, string user, DateTime today)
    {
        var job = saved.Sync!;
        var schedule = job.Schedule!;

        // It runs as the user, only while they are signed in, and without more rights than usual. Otherwise Windows would
        // need the password, and the passwords of servers could not be read.
        var task = new XElement(Schema + "Task", new XAttribute("version", "1.2"),
            Element("RegistrationInfo", Element("Description", $"{saved.Name}: {SyncJob.Describe(job.Mode)}. Change this in ICompare, on the start page.")),
            Element("Triggers", CreateTrigger(schedule, today)),
            Element("Principals", new XElement(Schema + "Principal", new XAttribute("id", "Author"),
                Element("UserId", user), Element("LogonType", "InteractiveToken"), Element("RunLevel", "LeastPrivilege"))),
            Element("Settings",
                Element("MultipleInstancesPolicy", "IgnoreNew"),
                Element("DisallowStartIfOnBatteries", false),
                Element("StopIfGoingOnBatteries", false),

                // If the computer was off or asleep at that time, it is done as soon as possible.
                Element("StartWhenAvailable", true),

                // A first copy to a slow server can take days.
                Element("ExecutionTimeLimit", "PT0S"),
                Element("Enabled", true)),
            new XElement(Schema + "Actions", new XAttribute("Context", "Author"),
                Element("Exec", Element("Command", program), Element("Arguments", $"{StartRequest.SyncOption} {job.Id:D} {StartRequest.ScheduledOption}"))));
        return task.ToString();
    }

    private static XElement CreateTrigger(SyncSchedule schedule, DateTime today)
    {
        if (schedule.EveryMinutes > 0)
        {
            // Counted from midnight, so that it is at the full hour.
            return Element("TimeTrigger",
                Element("Repetition", Element("Interval", $"PT{schedule.EveryMinutes}M"), Element("StopAtDurationEnd", false)),
                Element("StartBoundary", Format(today.Date)), Element("Enabled", true));
        }

        var days = Enum.GetValues<SyncDays>().Where(day => day is not (SyncDays.None or SyncDays.All) && schedule.Days.HasFlag(day));
        return Element("CalendarTrigger",
            Element("StartBoundary", Format(today.Date + schedule.Time.ToTimeSpan())), Element("Enabled", true),
            schedule.Days == SyncDays.All
                ? Element("ScheduleByDay", Element("DaysInterval", 1))
                : Element("ScheduleByWeek", Element("DaysOfWeek", [.. days.Select(day => Element(day.ToString()))]), Element("WeeksInterval", 1)));
    }

    private static string Format(DateTime time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    private static XElement Element(string name, params object[] content) => new(Schema + name, content);
}
