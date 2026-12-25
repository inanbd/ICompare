using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Documents;
using ICompare.Core.Settings;

namespace ICompare.App.ViewModels;

/// <summary>
/// One tab that compares the text of two Word or PDF files, or of one with a text file. It only shows them; the files
/// are never changed.
/// </summary>
public sealed partial class DocumentCompareViewModel : TextCompareViewModel
{
    private string? _problem;

    public DocumentCompareViewModel(IDialogs dialogs, ITabs tabs, SettingsFile settings)
        : base(dialogs, tabs, settings)
    {
        // How wide the gaps between words are says nothing in a document, and PDF files do not even know it.
        Whitespace = WhitespaceMode.IgnoreAmount;
    }

    /// <summary>Compares the numbers of lists too. One more item then changes all that follow.</summary>
    [ObservableProperty]
    public partial bool ComparesNumbers { get; set; }

    /// <summary>True if there is a choice, which is only so for two Word files.</summary>
    [ObservableProperty]
    public partial bool HasNumbersChoice { get; private set; }

    public override TabKind Kind => TabKind.Document;

    protected override bool HasCode => false;

    protected override async Task OpenAsync(string left, string right)
    {
        _problem = null;
        await base.OpenAsync(left, right);
        HasNumbersChoice = Session?.HasNumbersChoice == true;
        if (_problem is not null) await ReplaceAsync(_problem);
    }

    protected override async Task<TextCompareSession?> OpenSessionAsync(
        string left, string right, CompareOptions options, OperationProgress progress, CancellationToken cancellationToken)
    {
        try
        {
            return await TextCompareSession.OpenDocumentsAsync(left, right, options, ComparesNumbers, progress, cancellationToken);
        }
        catch (NotSupportedException e)
        {
            // Not worth a message box, because the files can still be shown in another way.
            _problem = e.Message;
            return null;
        }
    }

    protected override string DescribeEqual(TextCompareSession session) =>
        session.HasSameBytes ? "The files are identical"
        : session.Diff.IsIdentical ? "The text is the same, but the files are not"
        : "Only ignored differences (whitespace or case)";

    protected override string DescribeFormat(TextCompareSession session, CompareSide side)
    {
        if (session.GetSource(side) is not { } document) return $"Text  {session.GetFormat(side).DisplayName}";
        if (document.Format != DocumentFormat.Pdf) return "Word";
        string pages = document.PageCount == 1 ? "PDF  1 page" : $"PDF  {document.PageCount:N0} pages";
        return document.EmptyPageCount == 0 ? pages : $"{pages}, {document.EmptyPageCount:N0} without text";
    }

    protected override void UseOptions(SavedComparison saved)
    {
        base.UseOptions(saved);
        ComparesNumbers = saved.ComparesNumbers;
    }

    protected override SavedComparison AddOptions(SavedComparison comparison) => base.AddOptions(comparison) with { ComparesNumbers = ComparesNumbers };

    async partial void OnComparesNumbersChanged(bool value)
    {
        // The numbers are part of the text, so the files have to be read again.
        if (Session is not { } session || IsBusy) return;
        await OpenAsync(session.GetPath(CompareSide.Left), session.GetPath(CompareSide.Right));
    }
}
