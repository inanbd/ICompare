using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Binary;
using ICompare.Core.Reports;

namespace ICompare.App.ViewModels;

/// <summary>One tab that compares two files byte by byte. It only shows them; the files are never changed.</summary>
public sealed partial class HexCompareViewModel : RowTabViewModel
{
    public HexCompareViewModel(IDialogs dialogs, ITabs tabs)
        : base(dialogs, tabs) => Search = new HexSearchViewModel(search => RunAsync((progress, cancellationToken) => search(progress, cancellationToken)));

    /// <summary>The open files. Null until there are some.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSession), nameof(LeftFormat), nameof(RightFormat), nameof(SummaryText), nameof(PositionText))]
    public partial BinaryCompareSession? Session { get; private set; }

    public HexSearchViewModel Search { get; }

    /// <summary>Goes to an offset. All tabs that can go somewhere have this command.</summary>
    public ICommand GoToCommand => Search.GoToCommand;

    public override TabKind Kind => TabKind.Hex;

    public override bool HasSession => Session is not null;

    public string LeftFormat => DescribeSize(CompareSide.Left);

    public string RightFormat => DescribeSize(CompareSide.Right);

    public override string SummaryText
    {
        get
        {
            if (Session is null) return "";
            if (!Session.HasFile(CompareSide.Left)) return "The file exists only on the right";
            if (!Session.HasFile(CompareSide.Right)) return "The file exists only on the left";
            return Session.Diff.Hunks.Length switch
            {
                0 => "The files are identical",
                1 => "1 difference",
                var count => $"{count:N0} differences",
            };
        }
    }

    public override string PositionText
    {
        get
        {
            if (Session is not { } session || session.Layout.CellCount == 0) return "";
            string text = $"Offset {GetOffset(CompareSide.Left)} | {GetOffset(CompareSide.Right)}";
            int hunk = session.Layout.GetHunk(session.Caret);
            if (hunk >= 0) text = $"Difference {hunk + 1:N0} of {session.Diff.Hunks.Length:N0}   {text}";
            long selected = session.Layout.GetOffset(session.Side, session.SelectionLast + 1).Offset - session.Layout.GetOffset(session.Side, session.SelectionStart).Offset;
            return selected > 1 ? $"{text}   {selected:N0} bytes selected" : text + DescribeValue(session.GetBytesAtCaret(4));

            string GetOffset(CompareSide side) => session.Layout.GetOffset(side, session.Caret) is (var offset, true) ? $"{offset:X}" : "–";
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        Session?.Dispose();
    }

    protected override async Task OpenAsync(string left, string right)
    {
        await RunAsync(async (progress, cancellationToken) =>
        {
            var session = await BinaryCompareSession.OpenAsync(left, right, progress, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                session.Dispose();
                return;
            }

            var old = Session;
            bool areSameFiles = old is not null && old.GetPath(CompareSide.Left) == session.GetPath(CompareSide.Left)
                && old.GetPath(CompareSide.Right) == session.GetPath(CompareSide.Right);
            if (areSameFiles) session.MoveTo(old!.Side, old.Caret);
            else if (session.Diff.Hunks.Length > 0) GoToHunk(session, 0);

            session.SetRows(old?.Rows.BytesPerRow ?? BinaryCompareSession.DefaultBytesPerRow, ShowOnlyDifferences);
            session.Moved += (_, _) => OnMoved();
            LeftPath = session.GetPath(CompareSide.Left);
            RightPath = session.GetPath(CompareSide.Right);
            Session = session;
            Search.Attach(session);
            old?.Dispose();
            OnOpened();
        });
    }

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next() => GoToHunk(Session!, Session!.Layout.FindHunkAfter(Session.Caret));

    private bool CanGoNext() => !IsBusy && Session is not null && Session.Layout.FindHunkAfter(Session.Caret) >= 0;

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private void Previous() => GoToHunk(Session!, Session!.Layout.FindHunkBefore(Session.Caret));

    private bool CanGoPrevious() => !IsBusy && Session is not null && Session.Layout.FindHunkBefore(Session.Caret) >= 0;

    /// <summary>Goes to the first byte of a difference, on the other side if this one has none there.</summary>
    private static void GoToHunk(BinaryCompareSession session, int hunk)
    {
        long cell = session.Layout.GetHunkCell(hunk);
        var side = session.Layout.GetOffset(session.Side, cell).HasByte ? session.Side : session.Side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;
        session.MoveTo(side, cell);
    }

    /// <summary>Copies the selected bytes as numbers.</summary>
    [RelayCommand(CanExecute = nameof(CanCopy))]
    private void CopyBytes() => Copy(bytes => BitConverter.ToString(bytes).Replace('-', ' '));

    /// <summary>Copies the selected bytes as text, without control characters.</summary>
    [RelayCommand(CanExecute = nameof(CanCopy))]
    private void CopyText() => Copy(bytes => string.Concat(Encoding.UTF8.GetString(bytes).Where(c => !char.IsControl(c) || c is '\r' or '\n' or '\t')));

    private bool CanCopy() => HasSession;

    private void Copy(Func<byte[], string> convert)
    {
        try
        {
            if (Session!.GetSelectedBytes() is not { } bytes) ShowNotice("The selection is too large to copy.");
            else if (convert(bytes) is { Length: > 0 } text) Dialogs.SetClipboardText(text);
        }
        catch (IOException e)
        {
            Dialogs.ShowError(e.Message);
        }
    }

    /// <summary>Shows all bytes again, starting from some that are hidden.</summary>
    public void ShowHiddenBytes(long cell)
    {
        ShowOnlyDifferences = false;
        Session?.MoveTo(Session.Side, cell);
    }

    protected override bool IsChangedOnDisk() => Session!.IsChangedOnDisk(CompareSide.Left) || Session.IsChangedOnDisk(CompareSide.Right);

    protected override void OnShowOnlyDifferencesChanged() => Session?.SetRows(Session.Rows.BytesPerRow, ShowOnlyDifferences);

    protected override void UpdateCommands()
    {
        base.UpdateCommands();
        foreach (var command in new IRelayCommand[] { NextCommand, PreviousCommand, CopyBytesCommand, CopyTextCommand }) command.NotifyCanExecuteChanged();
    }

    private void OnMoved()
    {
        OnPropertyChanged(nameof(PositionText));
        NextCommand.NotifyCanExecuteChanged();
        PreviousCommand.NotifyCanExecuteChanged();
    }

    protected override ReportDraft CreateReport(bool showsAll)
    {
        var session = Session!;
        return CreateDraft(
            "Comparison of two files, byte by byte", showsAll ? [] : ["Equal bytes are left out, except for a few around each difference."],
            side => new FileFacts(session.GetPath(side), session.GetStamp(side), ""), _ => [ReportTables.Create(session, showsAll)]);
    }

    private string DescribeSize(CompareSide side)
    {
        if (Session?.HasFile(side) != true) return "";
        long length = Session.GetLength(side);
        return length == 1 ? "1 byte" : $"{length:N0} bytes";
    }

    /// <summary>What the bytes at the cursor mean as numbers, in the byte order of Windows.</summary>
    private static string DescribeValue(byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        string text = $"   Value {bytes[0]}";
        if (bytes.Length >= 2) text += $", 16 bit {BinaryPrimitives.ReadInt16LittleEndian(bytes)}";
        if (bytes.Length >= 4) text += $", 32 bit {BinaryPrimitives.ReadInt32LittleEndian(bytes)}";
        return text;
    }
}
