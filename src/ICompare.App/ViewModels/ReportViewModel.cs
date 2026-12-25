using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.Core.Settings;

namespace ICompare.App.ViewModels;

/// <summary>Asks what kind of report to make.</summary>
/// <param name="scope">What is in the report if it is not everything. Null if there is no choice.</param>
/// <param name="last">What was chosen the last time.</param>
public sealed partial class ReportViewModel(string name, string? scope, ReportSettings last) : QuestionViewModel("Report", $"A page about “{name}”, to send to somebody or to keep.", "")
{
    /// <summary>Where paper has the sizes of the USA, although lengths are mostly metric.</summary>
    private static readonly string[] LetterRegions = ["US", "CA", "MX", "CO", "VE", "CL", "CR", "GT", "SV", "NI", "PA", "DO", "PR", "PH"];

    public static IReadOnlyList<KeyValuePair<PaperSize, string>> Papers { get; } = [new(PaperSize.A4, "A4"), new(PaperSize.Letter, "Letter")];

    public static IReadOnlyList<KeyValuePair<bool, string>> Orientations { get; } = [new(false, "Landscape"), new(true, "Portrait")];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Action), nameof(IsPdf), nameof(HasPages), nameof(IsFile))]
    public partial ReportFormat Format { get; set; } = last.Format;

    public bool IsPdf => Format == ReportFormat.Pdf;

    /// <summary>True if it matters how the paper lies.</summary>
    public bool HasPages => Format != ReportFormat.Html;

    public bool IsFile => Format != ReportFormat.Print;

    public string? Scope => scope;

    public bool HasScope => scope is not null;

    [ObservableProperty]
    public partial bool ShowsAll { get; set; } = last.ShowsAll;

    [ObservableProperty]
    public partial PaperSize Paper { get; set; } = last.Paper ?? (LetterRegions.Contains(RegionInfo.CurrentRegion.TwoLetterISORegionName) ? PaperSize.Letter : PaperSize.A4);

    [ObservableProperty]
    public partial bool IsPortrait { get; set; } = last.IsPortrait;

    [ObservableProperty]
    public partial bool OpensAfterwards { get; set; } = last.OpensAfterwards;

    public override string Action => IsFile ? "Save…" : "Print…";

    /// <summary>What does not matter for this report stays as it was.</summary>
    public ReportSettings GetChoice() => last with
    {
        Format = Format, ShowsAll = ShowsAll, IsPortrait = IsPortrait, OpensAfterwards = OpensAfterwards,
        Paper = IsPdf ? Paper : last.Paper,
    };
}
