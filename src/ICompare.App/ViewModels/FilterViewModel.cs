using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core.Folders;

namespace ICompare.App.ViewModels;

/// <summary>Asks which files of the folders to compare.</summary>
public sealed partial class FilterViewModel : QuestionViewModel
{
    private const NumberStyles SizeStyle = NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;

    public FilterViewModel(string names, DetailFilter details)
        : base("Filters", "Files that do not fit are not in the list, and nothing happens to them when you copy, delete or synchronise.", "Compare")
    {
        Names = names;
        (MinSize, MinUnit) = Split(details.MinSize);
        (MaxSize, MaxUnit) = Split(details.MaxSize);
        (Limit, Unit) = (details.Limit, details.Unit);
        Count = details.Count.ToString(CultureInfo.CurrentCulture);
        (FirstDay, LastDay) = (details.FirstDay?.ToDateTime(TimeOnly.MinValue), details.LastDay?.ToDateTime(TimeOnly.MinValue));
    }

    /// <summary>What the units of sizes stand for.</summary>
    public static IReadOnlyList<KeyValuePair<long, string>> SizeUnits { get; } = [new(1, "bytes"), new(1L << 10, "KB"), new(1L << 20, "MB"), new(1L << 30, "GB")];

    public static IReadOnlyList<KeyValuePair<DateLimit, string>> Limits { get; } =
    [
        new(DateLimit.None, "At any time"), new(DateLimit.Within, "In the last"), new(DateLimit.Before, "Longer ago than"), new(DateLimit.Days, "Between two days"),
    ];

    public static IReadOnlyList<KeyValuePair<TimeUnit, string>> TimeUnits { get; } =
    [
        new(TimeUnit.Hours, "hours"), new(TimeUnit.Days, "days"), new(TimeUnit.Weeks, "weeks"), new(TimeUnit.Months, "months"), new(TimeUnit.Years, "years"),
    ];

    /// <summary>See <see cref="NameFilter"/>.</summary>
    [ObservableProperty]
    public partial string Names { get; set; }

    /// <summary>A number, or empty for no limit.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake))]
    public partial string MinSize { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake))]
    public partial long MinUnit { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake))]
    public partial string MaxSize { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake))]
    public partial long MaxUnit { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake), nameof(CountsBack), nameof(ChoosesDays))]
    public partial DateLimit Limit { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake))]
    public partial string Count { get; set; }

    [ObservableProperty]
    public partial TimeUnit Unit { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake))]
    public partial DateTime? FirstDay { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake))]
    public partial DateTime? LastDay { get; set; }

    public bool CountsBack => Limit is DateLimit.Within or DateLimit.Before;

    public bool ChoosesDays => Limit == DateLimit.Days;

    /// <summary>What is wrong, or empty.</summary>
    public string Mistake => !TryRead(MinSize, MinUnit, out long? min) || !TryRead(MaxSize, MaxUnit, out long? max) ? "A size has to be a number, or empty for no limit."
        : min > max ? "No file can be larger than the first size and smaller than the second one."
        : CountsBack && ReadCount() is null ? "Enter how long ago as a whole number."
        : ChoosesDays && FirstDay > LastDay ? "The first day is after the last one."
        : "";

    public override bool CanAccept => Mistake.Length == 0;

    /// <summary>What was chosen about size and date.</summary>
    public DetailFilter GetDetails()
    {
        TryRead(MinSize, MinUnit, out long? min);
        TryRead(MaxSize, MaxUnit, out long? max);
        var details = new DetailFilter
        {
            MinSize = min,
            MaxSize = max,
            Limit = Limit,
            Count = ReadCount() ?? DetailFilter.None.Count,
            Unit = Unit,
            FirstDay = ChoosesDays && FirstDay is { } first ? DateOnly.FromDateTime(first) : null,
            LastDay = ChoosesDays && LastDay is { } last ? DateOnly.FromDateTime(last) : null,
        };
        return details.IsEmpty ? DetailFilter.None : details;
    }

    [RelayCommand]
    private void Clear()
    {
        Names = MinSize = MaxSize = "";
        Limit = DateLimit.None;
        FirstDay = LastDay = null;
    }

    private int? ReadCount() => int.TryParse(Count, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out int count) && count > 0 ? count : null;

    private static bool TryRead(string text, long unit, out long? size)
    {
        size = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!decimal.TryParse(text, SizeStyle, CultureInfo.CurrentCulture, out decimal number) || number > long.MaxValue / unit) return false;
        size = (long)decimal.Round(number * unit);
        return true;
    }

    /// <summary>The largest unit with which the size is still a short number.</summary>
    internal static (string Text, long Unit) Split(long? size)
    {
        if (size is not { } bytes) return ("", 1L << 20);
        foreach (var (unit, _) in SizeUnits.Reverse())
        {
            decimal number = (decimal)bytes / unit;
            if (unit == 1 || (number >= 1 && decimal.Round(number, 2) == number)) return (number.ToString("0.##", CultureInfo.CurrentCulture), unit);
        }

        return ("", 1);
    }
}
