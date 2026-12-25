using ICompare.Core.Automation;
using ICompare.Core.Folders;
using ICompare.Core.Settings;

namespace ICompare.Core.Tests.Automation;

public sealed class SyncTaskTests
{
    private static readonly Guid Job = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    private static string Create(SyncSchedule schedule) => SyncTask.CreateXml(
        new SavedComparison("Photos & <more>", new HistoryEntry("Folders", @"C:\Photos", @"D:\Photos")) { Sync = new SyncJob(Job, SyncMode.UpdateRight) { Schedule = schedule } },
        @"C:\Program Files\ICompare\ICompare.exe", @"PC\Me", new DateTime(2026, 5, 1, 13, 14, 15));

    [Fact]
    public void Describes_a_time_of_day()
    {
        string xml = Create(new SyncSchedule { Time = new TimeOnly(22, 30) });
        Assert.Contains("<StartBoundary>2026-05-01T22:30:00</StartBoundary>", xml);
        Assert.Contains("<DaysInterval>1</DaysInterval>", xml);
        Assert.Contains(@"<Command>C:\Program Files\ICompare\ICompare.exe</Command>", xml);
        Assert.Contains($"<Arguments>--sync {Job} --scheduled</Arguments>", xml);
        Assert.Contains("Photos &amp; &lt;more&gt;: Update the right side.", xml);
    }

    [Fact]
    public void Describes_days_of_the_week()
    {
        string xml = Create(new SyncSchedule { Days = SyncDays.Monday | SyncDays.Sunday });
        Assert.Contains("<Monday />", xml);
        Assert.Contains("<Sunday />", xml);
        Assert.DoesNotContain("<Tuesday />", xml);
        Assert.DoesNotContain("None", xml);
        Assert.DoesNotContain("All", xml);
    }

    [Fact]
    public void Describes_a_repetition()
    {
        string xml = Create(new SyncSchedule { EveryMinutes = 15 });
        Assert.Contains("<Interval>PT15M</Interval>", xml);
        Assert.Contains("<StartBoundary>2026-05-01T00:00:00</StartBoundary>", xml);
    }

    [Fact]
    public void A_task_leads_back_to_its_job()
    {
        Assert.Equal(Job, SyncTask.FindJob(SyncTask.GetName(Job)));
        Assert.Null(SyncTask.FindJob("ICompare sync"));
        Assert.Null(SyncTask.FindJob("Other"));
    }
}
