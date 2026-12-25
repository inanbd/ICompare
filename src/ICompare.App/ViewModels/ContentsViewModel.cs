using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Folders;
using ICompare.Core.Settings;
using ICompare.Core.Tidying;

namespace ICompare.App.ViewModels;

/// <summary>What is selected on one side.</summary>
public sealed record SideSummary(string Files, string Folders, string Size);

/// <summary>Asks how to compare the contents of the selected files.</summary>
public sealed partial class ContentsViewModel : QuestionViewModel
{
    private readonly int _count;

    /// <param name="last">What was chosen the last time.</param>
    public ContentsViewModel(IReadOnlyCollection<FolderItem> items, ContentSettings last) : base("Compare contents", "", "Start")
    {
        var all = FolderCompareSession.WithContents(items).ToList();
        _count = all.Count(FolderCompareSession.HasContents);
        Left = Summarize(CompareSide.Left);
        Right = Summarize(CompareSide.Right);
        Method = last.Options.Method;
        Whitespace = last.Options.Whitespace;
        IgnoreCase = last.Options.IgnoreCase;
        IgnoreUnimportant = last.Options.Unimportant is not null;
        TidiesUp = last.Options.Tidy is not null;
        IgnoresOrder = last.Options.Tidy?.SortsNames == true;
        ShowsResult = last.ShowsResult;

        SideSummary Summarize(CompareSide side)
        {
            var there = all.Where(item => item.Exists(side)).ToLookup(item => item is FolderNode);
            return new SideSummary(
                FolderTexts.Count(there[false].Count(), "file"),
                FolderTexts.Count(there[true].Count(), "folder"),
                FolderTexts.FormatSize(there[false].Sum(item => item.GetDetails(side).Size)));
        }
    }

    public SideSummary Left { get; }

    public SideSummary Right { get; }

    /// <summary>How many files have a partner to be compared with.</summary>
    public string CountText => _count switch
    {
        0 => "None of the files is on both sides, so there is nothing to compare.",
        1 => "1 file is on both sides and will be compared.",
        _ => $"{_count:N0} files are on both sides and will be compared.",
    };

    [ObservableProperty]
    public partial ContentMethod Method { get; set; }

    [ObservableProperty]
    public partial WhitespaceMode Whitespace { get; set; }

    [ObservableProperty]
    public partial bool IgnoreCase { get; set; }

    /// <summary>True if differences in comments and the like do not count.</summary>
    [ObservableProperty]
    public partial bool IgnoreUnimportant { get; set; }

    /// <summary>True if the layout of JSON, XML, CSS and HTML files does not count.</summary>
    [ObservableProperty]
    public partial bool TidiesUp { get; set; }

    /// <summary>True if the order of names in them does not count either.</summary>
    [ObservableProperty]
    public partial bool IgnoresOrder { get; set; }

    [ObservableProperty]
    public partial bool ShowsResult { get; set; }

    /// <summary>True to use the same choice from now on without asking.</summary>
    [ObservableProperty]
    public partial bool IsLastTime { get; set; }

    public override bool CanAccept => _count > 0;

    public ContentSettings GetChoice() => new()
    {
        IsAsked = !IsLastTime,
        Options = new ContentOptions
        {
            Method = Method,
            Whitespace = Whitespace,
            IgnoreCase = IgnoreCase,
            Unimportant = IgnoreUnimportant ? new UnimportantText() : null,
            Tidy = TidiesUp ? new TidyOptions(IgnoresOrder) : null,
        },
        ShowsResult = ShowsResult,
    };
}
