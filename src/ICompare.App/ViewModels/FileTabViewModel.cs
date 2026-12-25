using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.App.Reports;
using ICompare.Core;
using ICompare.Core.Reports;
using ICompare.Core.Text;

namespace ICompare.App.ViewModels;

/// <summary>What the tabs that show the contents of files have in common.</summary>
public abstract partial class FileTabViewModel(IDialogs dialogs, ITabs tabs) : ComparisonViewModel(dialogs, tabs)
{
    private int _openCount;

    /// <summary>True if a file changed on disk since it was opened.</summary>
    [ObservableProperty]
    public partial bool IsOutdated { get; private set; }

    /// <summary>What the comparison found, in a few words.</summary>
    public abstract string SummaryText { get; }

    /// <summary>Where the cursor is.</summary>
    public abstract string PositionText { get; }

    protected override bool CanReport => HasSession;

    /// <summary>Puts together what all reports about files have.</summary>
    /// <param name="kind">What was compared.</param>
    /// <param name="describe">Tells about the file on a side.</param>
    protected ReportDraft CreateDraft(string kind, IEnumerable<string> notes, Func<CompareSide, FileFacts> describe, Func<CancellationToken, IReadOnlyList<ReportPart>> createParts)
    {
        var (left, right) = (describe(CompareSide.Left), describe(CompareSide.Right));
        return new ReportDraft(kind, SummaryText, [.. notes], (side, progress, cancellationToken) => Describe(side == CompareSide.Left ? left : right, progress, cancellationToken), createParts);

        // The descriptions above the files are put together with gaps.
        static ReportSource Describe(FileFacts file, IProgress<double> progress, CancellationToken cancellationToken) => ReportSources.Create(
            file.Path, file.Stamp, string.Join(", ", file.Format.Split("  ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)), file.Notes ?? [],
            !file.IsModified, progress, cancellationToken);
    }

    /// <param name="Stamp">The version that was opened.</param>
    /// <param name="Format">What kind of file it is.</param>
    /// <param name="IsModified">True if something else was compared than what is in the file.</param>
    protected sealed record FileFacts(string Path, FileStamp? Stamp, string Format, IReadOnlyList<string>? Notes = null, bool IsModified = false);

    /// <summary>Notices edits made by other programs. Called when the window becomes active.</summary>
    public override async Task CheckForExternalChangesAsync()
    {
        if (!HasSession || IsBusy) return;
        int opened = _openCount;
        bool isOutdated = IsOutdated;
        try
        {
            isOutdated = await Task.Run(IsChangedOnDisk);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The drive or the server cannot be reached at the moment, so nobody knows.
        }

        if (opened == _openCount && !IsBusy) IsOutdated = isOutdated;
    }

    /// <summary>Looks for changes made by other programs. Runs in the background.</summary>
    protected abstract bool IsChangedOnDisk();

    /// <summary>Must be called when other files or a new version of them are shown.</summary>
    protected void OnOpened()
    {
        _openCount++;
        IsOutdated = false;
    }
}
