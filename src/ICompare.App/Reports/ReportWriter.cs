using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using ICompare.App.ViewModels;
using ICompare.Core;
using ICompare.Core.Reports;
using ICompare.Core.Settings;

namespace ICompare.App.Reports;

/// <summary>Makes a report and saves or prints it.</summary>
internal static class ReportWriter
{
    /// <summary>How much of the progress is about reading the files.</summary>
    private const double ReadingShare = 0.3;

    /// <param name="path">Where to save it. Null to print it.</param>
    /// <param name="printer">Null to save it.</param>
    public static Task WriteAsync(
        ReportDraft draft, string title, ReportSettings settings, string? path, IReportPrinter? printer, IProgress<double> progress, CancellationToken cancellationToken) => RunAsync(() =>
    {
        ReportSource left = null!, right = null!;
        try
        {
            // The larger one of the files decides how long it takes.
            Parallel.Invoke(
                () => left = draft.Describe(CompareSide.Left, new PartProgress(progress, 0, ReadingShare), cancellationToken),
                () => right = draft.Describe(CompareSide.Right, new PartProgress(progress, 0, ReadingShare), cancellationToken));
        }
        catch (AggregateException e)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw e.InnerExceptions[0];
        }

        var report = new Report(title, draft.Kind, draft.Summary, DateTime.Now, left, right, draft.Notes, draft.CreateParts(cancellationToken));
        var writing = new PartProgress(progress, ReadingShare, 1);
        if (printer is not null) printer.Print(new ReportPaginator(report, printer.PageSize, writing, cancellationToken), title);
        else if (settings.Format == ReportFormat.Pdf) PdfReport.Save(report, path!, GetSize(settings), writing, cancellationToken);
        else HtmlReport.Save(report, path!, writing, cancellationToken);
    });

    /// <summary>The paper, in units of 1/96 inch.</summary>
    private static Size GetSize(ReportSettings settings)
    {
        var (width, height) = settings.Paper == PaperSize.Letter ? (816.0, 1056.0) : (793.7, 1122.5);
        return settings.IsPortrait ? new Size(width, height) : new Size(height, width);
    }

    /// <summary>Runs something in the background that draws like a window.</summary>
    private static Task RunAsync(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Exception? error = null;
            try
            {
                action();
            }
            catch (Exception e)
            {
                error = e;
            }

            // Drawing has given this thread something that would never go away.
            Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown();
            if (error is OperationCanceledException canceled) done.SetCanceled(canceled.CancellationToken);
            else if (error is not null) done.SetException(error);
            else done.SetResult();
        }) { IsBackground = true, Name = "Report" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}

/// <summary>The pages of a report for a printer.</summary>
internal sealed class ReportPaginator : DocumentPaginator
{
    private const double LayoutShare = 0.4;

    private readonly ReportLayout _layout;
    private readonly IProgress<double>? _progress;
    private readonly CancellationToken _cancellationToken;

    public ReportPaginator(Report report, Size size, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        _layout = new ReportLayout(report, size, new PartProgress(progress, 0, LayoutShare), cancellationToken);
        (_progress, _cancellationToken, PageSize) = (progress, cancellationToken, size);
    }

    public override bool IsPageCountValid => true;

    public override int PageCount => _layout.PageCount;

    public override Size PageSize { get; set; }

    public override IDocumentPaginatorSource? Source => null;

    public override DocumentPage GetPage(int pageNumber)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        _progress?.Report(LayoutShare + (1 - LayoutShare) * pageNumber / PageCount);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen()) _layout.Draw(pageNumber, new DrawingCanvas(context));
        return new DocumentPage(visual, _layout.Size, new Rect(_layout.Size), new Rect(_layout.Size));
    }
}
