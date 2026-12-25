using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using ICompare.App.Integration;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Automation;
using ICompare.Core.Folders;
using ICompare.Core.Settings;

namespace ICompare.App.Tests;

/// <summary>Synchronising without a window, at a certain time or with a click.</summary>
[Collection(nameof(WpfFixture))]
public sealed class SyncTests(WpfFixture wpf) : WindowTests(wpf)
{
    private string LeftRoot => Path.Combine(Folder, "Documents");

    private string RightRoot => Path.Combine(Folder, "Backup");

    private SavedComparison Create(string name = "Nightly backup", SyncJob? job = null) => new(name, new HistoryEntry(nameof(TabKind.Folders), LeftRoot, RightRoot)) { Sync = job };

    private void WriteFiles()
    {
        Write(@"Documents\letter.txt", "new text");
        Write(@"Documents\plans\garden.txt", "garden");
        Write(@"Backup\letter.txt", "old");
        File.SetLastWriteTimeUtc(Path.Combine(RightRoot, "letter.txt"), DateTime.UtcNow.AddDays(-3));
    }

    private static void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private SyncViewModel Ask(SavedComparison saved, bool isNew = false) => new(Dialogs, saved, ["Photos"], isNew, _ => true, name => $"\"{Tasks.Program}\" --sync \"{name}\"");

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task AsksWhatAndWhen(string theme) => RunAsync(async () =>
    {
        var question = Ask(Create(), isNew: true);
        var window = new QuestionWindow { DataContext = question, ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light };
        window.Show();
        await WpfFixture.SettleAsync();
        Assert.True(Find<TextBox>(window, box => box.Name == "NameBox").IsVisible);
        Assert.False(Find<TextBox>(window, box => box.Name == "LimitBox").IsVisible);
        Assert.True(Find<TextBox>(window, box => box.Name == "TimeBox").IsVisible);
        Assert.False(Find<ItemsControl>(window, list => list.Name == "DayList").IsVisible);
        Assert.Equal("\"C:\\Tools\\ICompare.exe\" --sync \"Nightly backup\"", Find<TextBox>(window, box => box.Name == "CommandBox").Text);
        WpfFixture.Capture(window, "ask-sync-" + theme);

        Find<ComboBox>(window, box => box.Name == "ModeBox").SelectedValue = SyncMode.MirrorToRight;
        Find<ComboBox>(window, box => box.Name == "RhythmBox").SelectedValue = SyncViewModel.OnDays;
        Find<TextBox>(window, box => box.Name == "TimeBox").Text = "half past";
        await WpfFixture.SettleAsync();
        Assert.True(Find<TextBox>(window, box => box.Name == "LimitBox").IsVisible);
        var days = Find<ItemsControl>(window, list => list.Name == "DayList");
        Assert.True(days.IsVisible);
        Assert.Equal(7, question.Days.Count);
        Assert.StartsWith("Enter the time like this", Find<TextBlock>(window, text => text.Name == "MistakeText").Text, StringComparison.Ordinal);
        Assert.False(Find<Button>(window, button => button.Name == "AcceptButton").IsEnabled);
        Find<TextBox>(window, box => box.Name == "TimeBox").Text = "6:30 AM";
        await WpfFixture.SettleAsync();
        Assert.True(Find<Button>(window, button => button.Name == "AcceptButton").IsEnabled);
        WpfFixture.Capture(window, "ask-sync-days-" + theme);
        Click(Find<Button>(window, button => button.Name == "CopyButton"));
        await WpfFixture.SettleAsync();
        Assert.Equal(question.CommandLine, Dialogs.Clipboard);
        window.Close();

        const SyncDays weekdays = SyncDays.Monday | SyncDays.Tuesday | SyncDays.Wednesday | SyncDays.Thursday | SyncDays.Friday;
        var job = question.GetJob();
        Assert.Equal((SyncMode.MirrorToRight, SyncJob.DefaultMaxLost, true), (job.Mode, job.MaxLost, job.KeepsOldVersions));
        Assert.Equal(new SyncSchedule { Time = new TimeOnly(6, 30), Days = weekdays }, job.Schedule);
        Assert.Equal($"from Monday to Friday at {new TimeOnly(6, 30):t}", SyncTexts.Describe(job.Schedule));
    });

    [Fact]
    public void MistakesAreExplained()
    {
        var question = Ask(Create("Photos"), isNew: true);
        Assert.Equal(("Photos (2)", true), (question.Name, question.CanAccept));
        question.Name = "photos";
        Assert.Equal(("There is already a comparison with this name.", false), (question.Mistake, question.CanAccept));
        question.Name = " ";
        Assert.Equal("It needs a name.", question.Mistake);
        question.Name = "Mine";
        (question.Mode, question.MaxLost) = (SyncMode.MirrorToLeft, "many");
        Assert.StartsWith("Enter how many files", question.Mistake, StringComparison.Ordinal);
        question.MaxLost = 1000.ToString("N0", CultureInfo.CurrentCulture);
        question.Rhythm = SyncViewModel.OnDays;
        foreach (var day in question.Days) day.IsChosen = false;
        Assert.Equal("Choose at least one day.", question.Mistake);
        question.Days[0].IsChosen = question.Days[6].IsChosen = true;
        Assert.Equal("", question.Mistake);
        Assert.Equal((1000, question.Days[0].Day | question.Days[6].Day), (question.GetJob().MaxLost, question.GetJob().Schedule!.Days));
        question.Rhythm = SyncViewModel.Never;
        Assert.Null(question.GetJob().Schedule);

        // Archives are never changed.
        var archive = new SyncViewModel(Dialogs, Create(), [], false, side => side == CompareSide.Left, name => name);
        Assert.Equal([SyncMode.UpdateLeft, SyncMode.MirrorToLeft], archive.Modes.Select(mode => mode.Key));
        archive = new SyncViewModel(Dialogs, Create(), [], false, _ => false, name => name);
        Assert.False(archive.CanAccept);
    }

    [Theory]
    [InlineData(0, 90)]
    [InlineData(1, 15)]
    [InlineData(2, 0)]
    [InlineData(3, SyncViewModel.OnDays)]
    [InlineData(4, SyncViewModel.Never)]
    public void OpensWithWhatWasChosenBefore(int number, int rhythm)
    {
        SyncSchedule?[] schedules =
        [
            new SyncSchedule { EveryMinutes = 90 }, new SyncSchedule { EveryMinutes = 15 }, new SyncSchedule { Time = new TimeOnly(23, 15) },
            new SyncSchedule { Time = new TimeOnly(7, 5), Days = SyncDays.Sunday | SyncDays.Wednesday }, null,
        ];
        var job = new SyncJob(Guid.NewGuid(), SyncMode.UpdateBoth) { MaxLost = 7, KeepsOldVersions = false, Schedule = schedules[number] };
        var question = Ask(Create(job: job));
        Assert.Equal((rhythm, SyncMode.UpdateBoth, ""), (question.Rhythm, question.Mode, question.Mistake));
        Assert.Equal(job, question.GetJob());
        Assert.Contains(rhythm, question.Rhythms.Select(choice => choice.Key));
    }

    [Fact]
    public Task AFolderTabGetsAJob() => ShowAsync(async (window, viewModel) =>
    {
        WriteFiles();
        viewModel.Open(LeftRoot, RightRoot);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false });
        var tab = (FolderCompareViewModel)viewModel.SelectedTab!;

        // Nobody has decided anything yet.
        tab.AutomateCommand.Execute(null);
        Assert.Empty(Saved.Read());

        Dialogs.Answer = question =>
        {
            var sync = Assert.IsType<SyncViewModel>(question);
            Assert.True(sync.IsNew);
            Assert.Equal("Documents ↔ Backup", sync.Name);
            (sync.Name, sync.Mode) = ("Nightly backup", SyncMode.MirrorToRight);
        };
        tab.AutomateCommand.Execute(null);
        var saved = Assert.Single(Saved.Read());
        Assert.Equal(("Nightly backup", SyncMode.MirrorToRight, new SyncSchedule()), (saved.Name, saved.Sync!.Mode, saved.Sync.Schedule));
        Assert.Equal(saved, Tasks.All[saved.Sync.Id]);
        Assert.Equal(("Nightly backup", $"“Nightly backup” is on the start page, and synchronises every day at {new TimeOnly(20, 0):t}"), (tab.Title, tab.Notice));
        Assert.True(tab.IsSaved);

        // The second time it knows what was chosen, and keeps its identity.
        Dialogs.Answer = question =>
        {
            var sync = Assert.IsType<SyncViewModel>(question);
            Assert.Equal((false, SyncMode.MirrorToRight, SyncViewModel.Daily), (sync.IsNew, sync.Mode, sync.Rhythm));
            sync.Rhythm = SyncViewModel.Never;
        };
        tab.AutomateCommand.Execute(null);
        Assert.Equal(saved.Sync.Id, Assert.Single(Saved.Read()).Sync!.Id);
        Assert.Empty(Tasks.All);

        // Saving only the filters does not take it away.
        Dialogs.Answer = _ => { };
        tab.Shown = ItemFilter.Differences;
        tab.SaveComparisonCommand.Execute(null);
        Assert.NotNull(Assert.Single(Saved.Read()).Sync);

        Tasks.Error = "Windows does not want to.";
        Dialogs.Answer = question => ((SyncViewModel)question).Rhythm = 60;
        tab.AutomateCommand.Execute(null);
        Assert.Equal(["Windows does not want to."], Dialogs.Errors);
        Assert.Null(Assert.Single(Saved.Read()).Sync!.Schedule);
        await WpfFixture.SettleAsync();
        Assert.Contains("Synchronise automatically…", Find<MenuItem>(window, item => item.Name == "SynchronizeMenu").Items.OfType<MenuItem>().Select(item => item.Header));
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task TheStartPageRunsJobsAndShowsWhatTheyDid(string theme) => ShowAsync(async (window, viewModel) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        WriteFiles();
        var job = new SyncJob(Guid.NewGuid(), SyncMode.MirrorToRight) { Schedule = new SyncSchedule { Time = new TimeOnly(22, 0) } };
        Saved.Save(Create("Holiday photos"));
        Saved.Save(Create(job: job));
        var sync = new AutomaticSync(new RecycleBin(), Undo, Logs);
        Tasks.Run = id => Task.Run(() => sync.RunAsync(Saved.Find(id.ToString())!));

        await viewModel.SelectedTab!.CheckForExternalChangesAsync();
        var home = Assert.IsType<HomeViewModel>(viewModel.SelectedTab);
        home.Selected = home.Items.Single(item => item.Title == "Holiday photos");
        await WpfFixture.SettleAsync();
        Assert.True(Find<Button>(window, button => button.Name == "AutomateButton").IsVisible);
        Assert.False(Find<Border>(window, border => border.Name == "JobPanel").IsVisible);

        home.Selected = home.Items.Single(item => item.Title == "Nightly backup");
        await WpfFixture.SettleAsync();
        Assert.False(Find<Button>(window, button => button.Name == "AutomateButton").IsVisible);
        Assert.Equal($"Make the right side like the left side, every day at {new TimeOnly(22, 0):t}", Find<TextBlock>(window, text => text.Name == "JobText").Text);
        Assert.Equal("It has not run yet", Find<TextBlock>(window, text => text.Name == "LastRunText").Text);

        Click(Find<Button>(window, button => button.Name == "RunButton"));
        await WpfFixture.WaitUntilAsync(() => home.Selected?.LastRun?.Outcome == SyncOutcome.Done && !home.RunJobCommand.IsRunning);
        Assert.Equal("new text", File.ReadAllText(Path.Combine(RightRoot, "letter.txt")));
        Assert.EndsWith(": 2 files copied", home.Selected!.LastRunText, StringComparison.Ordinal);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "home-sync-" + theme);

        // The drive is empty all of a sudden, so nothing is deleted.
        Directory.Delete(LeftRoot, true);
        Directory.CreateDirectory(LeftRoot);
        await home.RunJobCommand.ExecuteAsync(null);
        Assert.True(home.Selected!.HasSyncProblem);
        Assert.True(File.Exists(Path.Combine(RightRoot, "letter.txt")));
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "home-sync-problem-" + theme);

        SyncLogViewModel? log = null;
        Dialogs.Answer = question => log = Assert.IsType<SyncLogViewModel>(question);
        home.ShowLogCommand.Execute(null);
        Assert.Equal([true, false], log!.Runs.Select(run => run.HasProblem));
        Assert.Contains("Nothing was done", log.Text);
        var details = new SyncLogWindow { DataContext = log, ThemeMode = window.ThemeMode };
        details.Show();
        log.Selected = log.Runs[1];
        await WpfFixture.SettleAsync();
        string text = Find<TextBox>(details, box => box.Name == "LogBox").Text;
        Assert.Contains("letter.txt", text);
        Assert.Contains("2 files copied", text);
        WpfFixture.Capture(details, "sync-log-" + theme);
        log.OpenFileCommand.Execute(null);
        Assert.Equal($"Open {Logs.GetPath(log.Runs[1].Run)}", Dialogs.Questions[^1]);
        details.Close();

        // Somebody clicks on the message of Windows.
        log = null;
        viewModel.Start(new Core.Integration.StartRequest(Core.Integration.StartAction.ShowSyncLog, Name: job.Id.ToString()));
        Assert.NotNull(log);

        home.StopAutomationCommand.Execute(null);
        Assert.Empty(Tasks.All);
        Assert.Empty(Logs.Read());
        Assert.False(home.HasJob);
        Assert.Equal(["Holiday photos", "Nightly backup"], Saved.Read().Select(saved => saved.Name).Order());
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task DeletingAComparisonEndsItsJob() => ShowAsync(async (_, viewModel) =>
    {
        var job = new SyncJob(Guid.NewGuid(), SyncMode.UpdateRight) { Schedule = new SyncSchedule() };
        Saved.Save(Create(job: job));
        Tasks.Set(Create(job: job));
        await viewModel.SelectedTab!.CheckForExternalChangesAsync();
        var home = (HomeViewModel)viewModel.SelectedTab!;
        Dialogs.Answer = question => ((NameViewModel)question).Name = "Every night";
        home.Selected = home.Items[0];
        home.RenameCommand.Execute(null);
        Assert.Equal("Every night", Assert.Single(Tasks.All.Values).Name);
        home.RemoveCommand.Execute(null);
        Assert.Empty(Tasks.All);
        Assert.Empty(Saved.Read());
    });

    /// <summary>With the real Task Scheduler. Nothing is started, because the times are far away.</summary>
    [Fact]
    public void WindowsTakesEveryKindOfSchedule()
    {
        string program = Write(@"with space & more\ICompare.exe", "");
        var tasks = new WindowsTasks(program);
        var later = TimeOnly.FromDateTime(DateTime.Now.AddHours(-2));
        SyncSchedule[] schedules =
        [
            new() { Time = later }, new() { Time = later, Days = SyncDays.Sunday | SyncDays.Tuesday }, new() { EveryMinutes = 60 * 8 }, new() { EveryMinutes = 15 },
        ];
        var jobs = schedules.Select((schedule, i) => Create($"“Bücher” & <{i}>", new SyncJob(Guid.NewGuid(), SyncMode.UpdateRight) { Schedule = schedule })).ToList();
        try
        {
            foreach (var saved in jobs)
            {
                Assert.False(tasks.IsReady(saved.Sync!.Id));
                tasks.Set(saved);
                Assert.True(tasks.IsReady(saved.Sync.Id));
            }

            // Another time in the place of the first one.
            tasks.Set(jobs[0] with { Sync = jobs[0].Sync! with { Schedule = schedules[3] } });
            tasks.Remove(jobs[0].Sync!.Id);
            Assert.False(tasks.IsReady(jobs[0].Sync!.Id));
            tasks.Remove(jobs[0].Sync!.Id);

            // Somebody has moved the program. The next window puts it right.
            File.Move(program, program + ".old");
            Assert.False(tasks.IsReady(jobs[1].Sync!.Id));
            File.Move(program + ".old", program);

            // Another copy of the program has nothing to do with them.
            new WindowsTasks(@"C:\other\ICompare.exe").RemoveAll();
            Assert.True(tasks.IsReady(jobs[1].Sync!.Id));
        }
        finally
        {
            tasks.RemoveAll();
        }

        Assert.All(jobs, saved => Assert.False(tasks.IsReady(saved.Sync!.Id)));
    }
}
