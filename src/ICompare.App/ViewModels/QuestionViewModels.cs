using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.Core.Diff;
using ICompare.Core.Folders;
using ICompare.Core.Settings;

namespace ICompare.App.ViewModels;

/// <summary>Something that the user has to fill in before a command goes on.</summary>
/// <param name="action">The text of the button that goes on.</param>
public abstract class QuestionViewModel(string title, string description, string action) : ObservableObject
{
    public string Title => title;

    /// <summary>What it is about, for example which file.</summary>
    public string Description => description;

    public virtual string Action => action;

    /// <summary>False as long as something is missing or wrong.</summary>
    public virtual bool CanAccept => true;
}

/// <summary>Asks for the name of a file or folder.</summary>
public sealed partial class NameViewModel(string title, string description, string action, string name, bool isFile) : QuestionViewModel(title, description, action)
{
    private readonly string _oldName = name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept))]
    public partial string Name { get; set; } = name;

    /// <summary>How much of the name is selected in the beginning. The ending of a file mostly stays the same.</summary>
    public int SelectionLength => isFile && Path.GetFileNameWithoutExtension(_oldName) is { Length: > 0 } start ? start.Length : _oldName.Length;

    public override bool CanAccept => Name.Trim().Length > 0 && Name.Trim() != _oldName;
}

/// <summary>Asks for the name of a comparison that will be on the start page.</summary>
/// <param name="names">The names of all saved comparisons.</param>
/// <param name="isNew">True if the name is only a suggestion. Then it is one that is not used yet.</param>
public sealed partial class SaveComparisonViewModel(string name, IReadOnlyList<string> names, bool isNew) : QuestionViewModel(
    isNew ? "Save this comparison" : "Save the changes",
    isNew ? "It will be on the start page with its paths and options, just as they are now. What you change later is only kept if you save it again."
        : $"“{name}” gets the paths and options that this tab has now. If you choose another name, “{name}” stays as it is.",
    "Save")
{
    private readonly string _ownName = isNew ? "" : name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Warning))]
    public partial string Name { get; set; } = isNew ? MakeUnique(name, names) : name;

    /// <summary>Tells about another comparison that would be lost.</summary>
    public string Warning => Names(names, Name) && !SavedComparisons.AreEqual(Name.Trim(), _ownName) ? "There is already a comparison with this name. It will be replaced." : "";

    public override bool CanAccept => Name.Trim().Length > 0;

    private static bool Names(IReadOnlyList<string> names, string name) => names.Any(other => SavedComparisons.AreEqual(other, name.Trim()));

    internal static string MakeUnique(string name, IReadOnlyList<string> names)
    {
        string unique = name;
        for (int number = 2; Names(names, unique); number++) unique = $"{name} ({number})";
        return unique;
    }
}

/// <summary>Asks for the number of a line.</summary>
public sealed partial class LineViewModel(string description, int line) : QuestionViewModel("Go to line", description, "Go")
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept))]
    public partial string Text { get; set; } = line.ToString(CultureInfo.CurrentCulture);

    /// <summary>The number that was typed, or null if it is none.</summary>
    public int? Line => int.TryParse(Text, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out int number) && number > 0 ? number : null;

    public override bool CanAccept => Line is not null;
}

/// <summary>Asks which differences do not count.</summary>
public sealed partial class UnimportantViewModel(UnimportantText current) : QuestionViewModel(
    "Ignore unimportant differences", "They are still shown, in a pale colour. But they are not counted, and you do not stop at them.", "Ignore")
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept))]
    public partial bool Comments { get; set; } = current.Comments;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept))]
    public partial bool BlankLines { get; set; } = current.BlankLines;

    /// <summary>Regular expressions, one in each line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Mistake))]
    public partial string Patterns { get; set; } = current.Patterns;

    /// <summary>What is wrong with the expressions, or null.</summary>
    public string? Mistake => GetChoice().FindMistake();

    public override bool CanAccept => Mistake is null && (Comments || BlankLines || !string.IsNullOrWhiteSpace(Patterns));

    public UnimportantText GetChoice() => new() { Comments = Comments, BlankLines = BlankLines, Patterns = Patterns };
}

public enum DateChoice
{
    Now,
    Other,

    /// <summary>The date that each item has on the other side.</summary>
    OtherSide,
}

/// <summary>Asks for the date of the last change.</summary>
public sealed partial class DateViewModel : QuestionViewModel
{
    /// <param name="modified">The local time to start with.</param>
    /// <param name="hasFolders">True if folders are selected, whose contents can be meant too.</param>
    /// <param name="hasOtherSide">True if some items are on both sides.</param>
    public DateViewModel(string description, DateTime modified, bool hasFolders, bool hasOtherSide)
        : base("Change the date", description, "Change")
    {
        Date = modified.Date;
        Time = modified.ToString("T", CultureInfo.CurrentCulture);
        (HasFolders, HasOtherSide) = (hasFolders, hasOtherSide);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept))]
    public partial DateChoice Choice { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept))]
    public partial DateTime? Date { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept))]
    public partial string Time { get; set; }

    public bool HasFolders { get; }

    public bool HasOtherSide { get; }

    [ObservableProperty]
    public partial bool IncludesContents { get; set; }

    public override bool CanAccept => Choice != DateChoice.Other || GetOther() is not null;

    /// <summary>The new date, or null if it comes from the other side.</summary>
    public DateTime? GetModifiedUtc() => Choice switch
    {
        DateChoice.Now => DateTime.UtcNow,
        DateChoice.Other => GetOther()!.Value.ToUniversalTime(),
        _ => null,
    };

    // Windows counts from the year 1601.
    private DateTime? GetOther() => Date is { Year: > 1601 } date && TimeOnly.TryParse(Time, CultureInfo.CurrentCulture, out var time)
        ? DateTime.SpecifyKind(date.Date + time.ToTimeSpan(), DateTimeKind.Local)
        : null;
}

/// <summary>One attribute. It is null while some of the items have it and others do not.</summary>
public sealed partial class AttributeChoice(string name, FileAttributes attribute, bool? isSet) : ObservableObject
{
    public string Name => name;

    public FileAttributes Attribute => attribute;

    /// <summary>True if the items can also stay as different as they are.</summary>
    public bool IsMixed { get; } = isSet is null;

    [ObservableProperty]
    public partial bool? IsSet { get; set; } = isSet;
}

/// <summary>Asks for attributes like read-only.</summary>
public sealed partial class AttributesViewModel : QuestionViewModel
{
    /// <param name="current">The attributes of every item.</param>
    public AttributesViewModel(string description, IReadOnlyCollection<FileAttributes> current, bool hasFolders)
        : base("Change attributes", description, "Change")
    {
        HasFolders = hasFolders;
        Choices =
        [
            Create("Read-only", FileAttributes.ReadOnly),
            Create("Hidden", FileAttributes.Hidden),
            Create("System", FileAttributes.System),
            Create("Archive: changed since the last backup", FileAttributes.Archive),
        ];

        AttributeChoice Create(string name, FileAttributes attribute)
        {
            int count = current.Count(attributes => attributes.HasFlag(attribute));
            return new AttributeChoice(name, attribute, count == 0 ? false : count == current.Count ? true : null);
        }
    }

    public IReadOnlyList<AttributeChoice> Choices { get; }

    public bool HasFolders { get; }

    [ObservableProperty]
    public partial bool IncludesContents { get; set; }

    /// <summary>What the items get and what they lose. Attributes that stay mixed are in neither of them.</summary>
    public (FileAttributes Set, FileAttributes Cleared) GetChange() => (Combine(true), Combine(false));

    private FileAttributes Combine(bool isSet) => Choices.Where(choice => choice.IsSet == isSet).Aggregate((FileAttributes)0, (all, choice) => all | choice.Attribute);
}
