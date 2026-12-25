using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Automation;
using ICompare.Core.Folders;
using ICompare.Core.Settings;

namespace ICompare.App.ViewModels;

/// <summary>A day of the week that can be chosen.</summary>
public sealed partial class SyncDay(SyncDays day, bool isChosen) : ObservableObject
{
    public SyncDays Day => day;

    public string Name => day.ToString();

    public string ShortName => Name[..3];

    [ObservableProperty]
    public partial bool IsChosen { get; set; } = isChosen;
}

/// <summary>Asks how and when the folders of a saved comparison should be synchronised without a window.</summary>
public sealed partial class SyncViewModel : QuestionViewModel
{
    /// <summary>Choices for the time that are not a number of minutes.</summary>
    public const int Never = -1, Daily = 0, OnDays = -2;

    private static readonly int[] UsualIntervals = [15, 30, 60, 120, 240, 480];

    private readonly SyncJob? _job;
    private readonly IReadOnlyList<string> _names;
    private readonly Func<string, string> _getCommandLine;
    private readonly IDialogs _dialogs;

    /// <param name="saved">What will be synchronised. The name is only a suggestion if it is new.</param>
    /// <param name="names">The names of all saved comparisons.</param>
    /// <param name="isNew">True if it has no name yet.</param>
    /// <param name="canChange">Tells if a side is not an archive.</param>
    /// <param name="getCommandLine">Tells how to start the job of a comparison with a certain name.</param>
    public SyncViewModel(IDialogs dialogs, SavedComparison saved, IReadOnlyList<string> names, bool isNew, Func<CompareSide, bool> canChange, Func<string, string> getCommandLine)
        : base("Synchronise automatically", isNew
            ? "This comparison gets a name, and is then on the start page with its paths and options. From there, or at the right time, it does its work without a window and without questions."
            : $"“{saved.Name}” does its work without a window and without questions, with the paths and options that it has now.", "Save")
    {
        (_dialogs, _job, _names, _getCommandLine, IsNew) = (dialogs, saved.Sync, names, getCommandLine, isNew);
        Name = isNew ? SaveComparisonViewModel.MakeUnique(saved.Name, names) : saved.Name;
        Modes = [.. AllModes.Where(mode => mode.Key switch
        {
            SyncMode.UpdateRight or SyncMode.MirrorToRight => canChange(CompareSide.Right),
            SyncMode.UpdateLeft or SyncMode.MirrorToLeft => canChange(CompareSide.Left),
            _ => canChange(CompareSide.Left) && canChange(CompareSide.Right),
        })];
        Mode = _job is not null && Modes.Any(mode => mode.Key == _job.Mode) ? _job.Mode : Modes.Count > 0 ? Modes[0].Key : SyncMode.UpdateRight;
        MaxLost = (_job?.MaxLost ?? SyncJob.DefaultMaxLost).ToString(CultureInfo.CurrentCulture);
        KeepsOldVersions = _job?.KeepsOldVersions ?? true;

        var schedule = _job?.Schedule;
        int minutes = schedule?.EveryMinutes ?? 0;
        Rhythms =
        [
            new(Never, "Only when I start it"),
            .. UsualIntervals.Append(minutes).Where(interval => interval > 0).Distinct().Order().Select(interval => KeyValuePair.Create(interval, Capitalize(SyncTexts.DescribeInterval(interval)))),
            new(Daily, "Every day"), new(OnDays, "On some days"),
        ];
        Rhythm = _job is null ? Daily : schedule is null ? Never : minutes > 0 ? minutes : schedule.Days == SyncDays.All ? Daily : OnDays;
        Time = (schedule?.Time ?? new SyncSchedule().Time).ToString("t", CultureInfo.CurrentCulture);
        var days = Rhythm == OnDays ? schedule!.Days : SyncDays.All & ~(SyncDays.Saturday | SyncDays.Sunday);
        Days = [.. SyncTexts.Days.Select(day => new SyncDay(day, days.HasFlag(day)))];
        foreach (var day in Days) day.PropertyChanged += OnDayChanged;
    }

    private static IReadOnlyList<KeyValuePair<SyncMode, string>> AllModes { get; } =
    [
        new(SyncMode.UpdateRight, "Update right: copy new and newer files"),
        new(SyncMode.UpdateLeft, "Update left: copy new and newer files"),
        new(SyncMode.UpdateBoth, "Update both sides"),
        new(SyncMode.MirrorToRight, "Mirror to right: make right exactly like left"),
        new(SyncMode.MirrorToLeft, "Mirror to left: make left exactly like right"),
    ];

    /// <summary>True if the comparison gets its name here.</summary>
    public bool IsNew { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake), nameof(CommandLine))]
    public partial string Name { get; set; }

    /// <summary>What can be done with these folders. Archives are never changed.</summary>
    public IReadOnlyList<KeyValuePair<SyncMode, string>> Modes { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake), nameof(CanLose))]
    public partial SyncMode Mode { get; set; }

    /// <summary>True if files can disappear.</summary>
    public bool CanLose => SyncJob.CanLose(Mode);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake))]
    public partial string MaxLost { get; set; }

    [ObservableProperty]
    public partial bool KeepsOldVersions { get; set; }

    public static string KeepText => $"Keep the old versions for {UndoStore.Duration.Days} days, so that it can be undone";

    /// <summary>Minutes, or one of the constants of this class.</summary>
    public IReadOnlyList<KeyValuePair<int, string>> Rhythms { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake), nameof(HasTime), nameof(HasDays), nameof(IsScheduled))]
    public partial int Rhythm { get; set; }

    public bool HasTime => Rhythm is Daily or OnDays;

    public bool HasDays => Rhythm == OnDays;

    public bool IsScheduled => Rhythm != Never;

    /// <summary>The time of day, as the user is used to write it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake))]
    public partial string Time { get; set; }

    public ObservableCollection<SyncDay> Days { get; }

    /// <summary>How to start it from a script.</summary>
    public string CommandLine => _getCommandLine(Name.Trim());

    /// <summary>What is wrong, or empty.</summary>
    public string Mistake => Modes.Count == 0 ? "Files in archives cannot be changed, so there is nothing that could be synchronised."
        : Name.Trim().Length == 0 ? "It needs a name."
        : IsNew && _names.Any(other => SavedComparisons.AreEqual(other, Name.Trim())) ? "There is already a comparison with this name."
        : CanLose && ReadMaxLost() is null ? "Enter how many files may be lost as a whole number."
        : HasTime && ReadTime() is null ? $"Enter the time like this: {new TimeOnly(20, 0).ToString("t", CultureInfo.CurrentCulture)}"
        : HasDays && !Days.Any(day => day.IsChosen) ? "Choose at least one day."
        : "";

    public override bool CanAccept => Mistake.Length == 0;

    public SyncJob GetJob() => new(_job?.Id ?? Guid.NewGuid(), Mode)
    {
        MaxLost = ReadMaxLost() ?? SyncJob.DefaultMaxLost,
        KeepsOldVersions = KeepsOldVersions,
        Schedule = !IsScheduled ? null : new SyncSchedule
        {
            EveryMinutes = Math.Max(Rhythm, 0),
            Time = ReadTime() ?? new SyncSchedule().Time,
            Days = HasDays ? Days.Where(day => day.IsChosen).Aggregate(SyncDays.None, (all, day) => all | day.Day) : SyncDays.All,
        },
    };

    [RelayCommand]
    private void CopyCommandLine() => _dialogs.SetClipboardText(CommandLine);

    private static string Capitalize(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private int? ReadMaxLost() => int.TryParse(MaxLost, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out int count) && count >= 0 ? count : null;

    private TimeOnly? ReadTime() => TimeOnly.TryParse(Time, CultureInfo.CurrentCulture, out var time) ? time : null;

    private void OnDayChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(Mistake));
        OnPropertyChanged(nameof(CanAccept));
    }
}
