using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using ICompare.App.ViewModels;

namespace ICompare.App.Reports;

/// <summary>A printer of Windows. Only its name is kept, because everything else belongs to the thread that asks for it.</summary>
/// <param name="ticket">The options that the user has chosen, such as the paper.</param>
internal sealed class Printer(string server, string name, byte[] ticket, Size pageSize) : IReportPrinter
{
    public Size PageSize => pageSize;

    /// <summary>Lets the user choose. Returns null if they do not want to.</summary>
    /// <exception cref="IOException">Windows cannot print at the moment.</exception>
    public static IReportPrinter? Pick(bool isPortrait) => Try(() =>
    {
        var dialog = new PrintDialog { UserPageRangeEnabled = false };
        dialog.PrintTicket.PageOrientation = isPortrait ? PageOrientation.Portrait : PageOrientation.Landscape;
        if (dialog.ShowDialog() != true) return null;
        using var queue = dialog.PrintQueue;
        using var ticket = new MemoryStream();
        dialog.PrintTicket.SaveTo(ticket);
        return new Printer(queue.HostingPrintServer.Name, queue.FullName, ticket.ToArray(), new Size(dialog.PrintableAreaWidth, dialog.PrintableAreaHeight));
    });

    public void Print(DocumentPaginator pages, string title) => Try(() =>
    {
        using var queue = Find();
        queue.CurrentJobSettings.Description = title;
        PrintQueue.CreateXpsDocumentWriter(queue).Write(pages, new PrintTicket(new MemoryStream(ticket)));
        return true;
    });

    private PrintQueue Find()
    {
        try
        {
            return new LocalPrintServer().GetPrintQueue(name);
        }
        catch (PrintSystemException)
        {
            // It is not known on this computer, but on the one that it belongs to.
            return new PrintServer(server).GetPrintQueue(name[(name.LastIndexOf('\\') + 1)..]);
        }
    }

    private static T Try<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception e) when (e is PrintSystemException or PrintDialogException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new IOException($"Windows cannot print. {e.Message}", e);
        }
    }
}
