using System.IO;
using CommunityToolkit.Mvvm.Input;
using ICompare.App.Reports;
using ICompare.Core;
using ICompare.Core.Reports;
using ICompare.Core.Settings;

namespace ICompare.App.ViewModels;

/// <summary>What a tab puts in a report. Everything else is the same for all kinds of tabs.</summary>
/// <param name="Describe">Tells about a side. Runs in the background, because it can read the whole file.</param>
/// <param name="CreateParts">Runs in the background too.</param>
public sealed record ReportDraft(
    string Kind, string Summary, IReadOnlyList<string> Notes, Func<CompareSide, IProgress<double>, CancellationToken, ReportSource> Describe,
    Func<CancellationToken, IReadOnlyList<ReportPart>> CreateParts);

public abstract partial class ComparisonViewModel
{
    /// <summary>True if there is something that a report can show.</summary>
    protected virtual bool CanReport => false;

    /// <summary>What a report shows if it does not show everything. Null if there is no choice.</summary>
    protected virtual string? ReportScope => "Only the differences";

    /// <summary>Collects what is in a report about this tab.</summary>
    /// <param name="showsAll">False for only the differences.</param>
    protected virtual ReportDraft CreateReport(bool showsAll) => throw new NotSupportedException();

    /// <summary>Saves or prints what this tab shows, for somebody else or for later.</summary>
    [RelayCommand(CanExecute = nameof(CanCreateReport))]
    private async Task CreateReportAsync()
    {
        string name = GetName();
        var question = new ReportViewModel(name, ReportScope, tabs.Settings.Read().Report);
        if (!dialogs.Ask(question)) return;
        var choice = question.GetChoice();
        IReportPrinter? printer = null;
        string? path = null;
        if (choice.Format == ReportFormat.Print) printer = dialogs.PickPrinter(choice.IsPortrait);
        else path = dialogs.PickReportFile($"{name} {DateTime.Now:yyyy-MM-dd}", choice.Format == ReportFormat.Pdf);
        if (printer is null && path is null) return;

        string note = "";
        try
        {
            tabs.Settings.Change(settings => settings with { Report = choice });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            note = $" Your choice will not be remembered. {e.Message}";
        }

        var draft = CreateReport(choice.ShowsAll);
        if (!await RunAsync((progress, cancellationToken) => ReportWriter.WriteAsync(draft, name, choice, path, printer, progress, cancellationToken))) return;
        ShowNotice((path is null ? "The report was sent to the printer." : $"Saved as {path}") + note);
        if (path is not null && choice.OpensAfterwards) dialogs.OpenFile(path, choosesProgram: false);
    }

    private bool CanCreateReport() => !IsBusy && CanReport;
}
