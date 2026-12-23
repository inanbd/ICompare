using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Binary;

namespace ICompare.App.ViewModels;

public enum HexSearchMode
{
    Bytes,
    Text,

    /// <summary>Does not search, but goes to a place in the file.</summary>
    Offset,
}

/// <summary>The find bar of a hex tab.</summary>
/// <param name="run">Runs a search that may take long. Returns false if it was cancelled.</param>
public sealed partial class HexSearchViewModel(Func<Func<IProgress<double>, CancellationToken, Task>, Task<bool>> run) : ObservableObject, ISearch
{
    private BinaryCompareSession? _session;

    public event EventHandler? FocusRequested;

    public static IReadOnlyList<KeyValuePair<HexSearchMode, string>> Modes { get; } =
    [
        new(HexSearchMode.Bytes, "Bytes"),
        new(HexSearchMode.Text, "Text"),
        new(HexSearchMode.Offset, "Go to offset"),
    ];

    [ObservableProperty]
    public partial bool IsOpen { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hint))]
    public partial HexSearchMode Mode { get; set; }

    [ObservableProperty]
    public partial string Text { get; set; } = "";

    /// <summary>What was found, or what is wrong with the input.</summary>
    [ObservableProperty]
    public partial string Status { get; private set; } = "";

    ICommand ISearch.Close => CloseCommand;

    ICommand ISearch.FindNext => FindNextCommand;

    ICommand ISearch.FindPrevious => FindPreviousCommand;

    public string Hint => Mode switch
    {
        HexSearchMode.Bytes => "Bytes to find in both files, for example 4D 5A 90",
        HexSearchMode.Text => "Text to find in both files, stored as UTF-8 or UTF-16",
        _ => "Hexadecimal offset, for example 1F40",
    };

    public void Attach(BinaryCompareSession session)
    {
        _session = session;
        Status = "";
    }

    partial void OnTextChanged(string value) => Status = "";

    partial void OnModeChanged(HexSearchMode value) => Status = "";

    [RelayCommand]
    private void Open()
    {
        if (_session is null) return;
        if (Mode == HexSearchMode.Offset) Mode = HexSearchMode.Bytes;
        Show();
    }

    [RelayCommand]
    private void GoTo()
    {
        if (_session is null) return;
        Mode = HexSearchMode.Offset;
        Show();
    }

    private void Show()
    {
        IsOpen = true;
        FocusRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Close() => IsOpen = false;

    [RelayCommand]
    private Task FindNextAsync() => FindAsync(backwards: false);

    [RelayCommand]
    private Task FindPreviousAsync() => FindAsync(backwards: true);

    private async Task FindAsync(bool backwards)
    {
        if (_session is not { } session || Text.Trim().Length == 0) return;
        if (Mode == HexSearchMode.Offset)
        {
            Status = GoToOffset(session);
            return;
        }

        if ((Mode == HexSearchMode.Text ? BytePattern.FromText(Text) : BytePattern.FromHex(Text)) is not { } pattern)
        {
            Status = "These are not bytes. Example: 4D 5A 90";
            return;
        }

        ByteMatch? found = null;
        if (!await run(async (progress, cancellationToken) => found = await session.FindAsync(pattern, backwards, progress, cancellationToken))) return;
        if (session != _session) return;
        if (found is not { } match)
        {
            Status = "No matches";
            return;
        }

        var layout = session.Layout;
        session.Select(match.Side, layout.GetCell(match.Side, match.Offset), layout.GetCell(match.Side, match.Offset + match.Length - 1));
        string side = match.Side == CompareSide.Left ? "left" : "right";
        string wrapped = !match.HasWrapped ? "" : backwards ? ", searched on from the end" : ", searched on from the start";
        Status = $"{match.Offset:X} on the {side}{wrapped}";
    }

    private string GoToOffset(BinaryCompareSession session)
    {
        if (BytePattern.ParseOffset(Text) is not { } offset) return "This is not a hexadecimal number.";
        long length = session.GetLength(session.Side);
        if (offset >= length) return length == 0 ? "The file is empty." : $"The file ends at {length - 1:X}.";
        session.MoveTo(session.Side, session.Layout.GetCell(session.Side, offset));
        return "";
    }
}
