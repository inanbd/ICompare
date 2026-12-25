using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core.Servers;
using static ICompare.App.ViewModels.FolderTexts;

namespace ICompare.App.ViewModels;

public enum ServerKind
{
    /// <summary>Linux, web servers, and all others that are reached over SSH.</summary>
    Sftp,

    /// <summary>Shared folders of Windows computers and network drives (SMB).</summary>
    WindowsShare,
}

/// <summary>A server that was used before.</summary>
public sealed class KnownServer(SavedServer server)
{
    public SavedServer Server => server;

    public bool IsWindows => WindowsShare.Is(server.Address);

    public string Name => IsWindows ? server.Address : server.Address[ServerProtocol.Sftp.GetPrefix().Length..];

    public string Glyph => IsWindows ? "\uE977" : "\uE968";

    public string ConnectLabel => $"Connect to {Name}";

    public string ForgetLabel => $"Forget {Name}";
}

/// <summary>A line in the list of files.</summary>
public sealed class ServerRow(ServerItem item)
{
    public ServerItem Item => item;

    public string Name => item.Name;

    public string Glyph => item.IsFolder ? "\uE8B7" : "\uE8A5";

    public string Size => item.IsFolder ? "" : FormatSize(item.Size);

    public string Modified => item.ModifiedUtc is { } modified ? $"{modified.ToLocalTime():g}" : "";

    // Screen readers use this.
    public override string ToString() => item.IsFolder ? $"{Name}, folder" : $"{Name}, {Size}";
}

/// <summary>Connects to a server, and lets the user choose a file or folder there.</summary>
/// <param name="path">Where to start, if this is on a server.</param>
public sealed partial class ServerBrowserViewModel(string path) : ObservableObject, IDisposable
{
    private CancellationTokenSource? _running;
    private ServerListing? _listing;

    /// <summary>Raised when the user has made the <see cref="Choice"/>.</summary>
    public event EventHandler? Chosen;

    public static IReadOnlyList<KeyValuePair<ServerKind, string>> Kinds { get; } =
    [
        new(ServerKind.Sftp, "SFTP (SSH)"),
        new(ServerKind.WindowsShare, "Windows share (SMB)"),
    ];

    /// <summary>The latest one comes first.</summary>
    public ObservableCollection<KnownServer> Servers { get; } = [.. ServerPool.Book.Servers.Select(server => new KnownServer(server))];

    public bool HasServers => Servers.Count > 0;

    /// <summary>What a name without anything in front of it means.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddressHint))]
    public partial ServerKind Kind { get; set; } = WindowsShare.Is(path) ? ServerKind.WindowsShare : ServerKind.Sftp;

    /// <summary>The name of a server, or the whole address of a file or folder.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    public partial string Address { get; set; } = IsOnServer(path) ? path : "";

    public string AddressHint => Kind == ServerKind.Sftp
        ? "For example server.example.com, or name@server.example.com:2222/var/www"
        : @"For example fileserver, or \\fileserver\projects";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFolderEmpty))]
    public partial IReadOnlyList<ServerRow> Rows { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChooseLabel))]
    [NotifyCanExecuteChangedFor(nameof(ChooseCommand))]
    public partial ServerRow? SelectedRow { get; set; }

    /// <summary>Why something did not work, or empty.</summary>
    [ObservableProperty]
    public partial string Problem { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFolderEmpty))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(ConnectToCommand), nameof(GoUpCommand), nameof(OpenRowCommand), nameof(ChooseCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>True if there is nothing in the folder, which would look like a mistake without an explanation.</summary>
    public bool IsFolderEmpty => !IsBusy && _listing is not null && Rows.Count == 0;

    public string ChooseLabel => SelectedRow switch
    {
        null => "Choose this folder",
        { Item.IsFolder: true } => "Choose folder",
        _ => "Choose file",
    };

    /// <summary>What the user has chosen, or null.</summary>
    public ServerItem? Choice { get; private set; }

    /// <summary>True for a path that this can show.</summary>
    public static bool IsOnServer(string path) => ServerPath.Is(path) || WindowsShare.Is(path);

    public void Dispose() => _running?.Cancel();

    /// <summary>Shows the folder with the path that the user already has.</summary>
    public Task StartAsync() => IsOnServer(Address) ? ConnectAsync() : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task ConnectAsync()
    {
        string address = Address.Trim().Trim('"');
        bool isComplete = address.Contains("://", StringComparison.Ordinal) || address.StartsWith(@"\\", StringComparison.Ordinal);
        if (!isComplete) address = Kind == ServerKind.Sftp ? ServerProtocol.Sftp.GetPrefix() + address : @"\\" + address.Replace('/', '\\');
        Show(null);
        return OpenAsync(address);
    }

    private bool CanConnect() => !IsBusy && Address.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task ConnectToAsync(KnownServer server)
    {
        Kind = server.IsWindows ? ServerKind.WindowsShare : ServerKind.Sftp;
        Address = server.Server.Address;
        return ConnectAsync();
    }

    private bool IsIdle() => !IsBusy;

    /// <summary>Forgets the address and the password of a server.</summary>
    [RelayCommand]
    private void Forget(KnownServer server)
    {
        try
        {
            ServerPool.Book.Forget(server.Server);
            Servers.Remove(server);
            OnPropertyChanged(nameof(HasServers));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Problem = e.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private async Task GoUpAsync()
    {
        string from = _listing!.Path;
        await OpenAsync(_listing.Parent!);
        SelectedRow ??= Rows.FirstOrDefault(row => row.Item.Path == from);
    }

    private bool CanGoUp() => !IsBusy && _listing?.Parent is not null;

    /// <summary>Goes into a folder, or chooses a file.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenRow))]
    private Task OpenRowAsync()
    {
        if (SelectedRow!.Item.IsFolder) return OpenAsync(SelectedRow.Item.Path);
        Choose();
        return Task.CompletedTask;
    }

    private bool CanOpenRow() => !IsBusy && SelectedRow is not null;

    [RelayCommand(CanExecute = nameof(CanChoose))]
    private void Choose()
    {
        Choice = SelectedRow?.Item ?? new ServerItem("", _listing!.Path, true);
        Chosen?.Invoke(this, EventArgs.Empty);
    }

    private bool CanChoose() => !IsBusy && (SelectedRow is not null || _listing?.IsFolder == true);

    private async Task OpenAsync(string address)
    {
        using var running = new CancellationTokenSource();
        _running = running;
        IsBusy = true;
        Problem = "";
        try
        {
            Show(await Task.Run(() => ServerListing.Read(address, running.Token), running.Token));
            AddLatestServer();
        }
        catch (OperationCanceledException)
        {
            // The window was closed, or the user does not want to sign in.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Problem = e.Message;
        }
        finally
        {
            _running = null;
            IsBusy = false;
        }
    }

    /// <summary>Lists a new server right away. The others stay where they are, because the user may be about to click one.</summary>
    private void AddLatestServer()
    {
        if (ServerPool.Book.Servers is not [var latest, ..] || Servers.Any(server => server.Server.Address.Equals(latest.Address, StringComparison.OrdinalIgnoreCase))) return;
        Servers.Insert(0, new KnownServer(latest));
        OnPropertyChanged(nameof(HasServers));
    }

    private void Show(ServerListing? listing)
    {
        _listing = listing;
        Rows = listing is null ? [] : [.. listing.Items.Select(item => new ServerRow(item))];
        SelectedRow = listing?.Requested is { } requested ? Rows.First(row => row.Item == requested) : null;
        if (listing is not null) Address = listing.Path;
        ChooseCommand.NotifyCanExecuteChanged();
    }
}
