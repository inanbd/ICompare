using System.Globalization;
using ICompare.Core.Folders;

namespace ICompare.Core.Servers;

/// <summary>A file or folder on a server.</summary>
/// <param name="Path">The whole address, which every comparison understands.</param>
public sealed record ServerItem(string Name, string Path, bool IsFolder, long Size = 0, DateTime? ModifiedUtc = null);

/// <summary>What is in a folder on a server, so that the user can choose something. Folders come first.</summary>
/// <param name="Path">The folder: sftp://user@host/folder, or \\server\share\folder.</param>
/// <param name="Parent">The folder around it, or null if there is none.</param>
/// <param name="Requested">The file that the address leads to, or null if it leads to the folder.</param>
public sealed record ServerListing(string Path, string? Parent, IReadOnlyList<ServerItem> Items, ServerItem? Requested = null)
{
    /// <summary>Sorts names like Explorer does, so that "version 9" comes before "version 10".</summary>
    public static StringComparer NameOrder { get; } = StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    /// <summary>False for a Windows server itself, which offers only a list of shared folders.</summary>
    public bool IsFolder => ServerPath.Is(Path) || Parent is not null;

    /// <summary>Connects to a server and reads one folder. Waits for the server, and for the user to sign in.</summary>
    /// <param name="address">sftp://user@host/folder, \\server\share\folder or smb://server/share/folder. Can lead to a file too.</param>
    /// <exception cref="OperationCanceledException">The user does not want to sign in.</exception>
    /// <exception cref="IOException">There is no such server or folder.</exception>
    public static ServerListing Read(string address, CancellationToken cancellationToken = default)
    {
        if (ServerPath.Is(address)) return Read(ServerPath.Parse(address), cancellationToken);
        string path = WindowsShare.ToPath(address);
        return WindowsShare.Is(path) ? ReadShare(path) : throw new IOException($"'{address}' is not an address of a server.");
    }

    private static ServerListing Read(ServerPath path, CancellationToken cancellationToken)
    {
        var connection = ServerPool.Connect(path.Server, true, cancellationToken);
        string folder = connection.Resolve(path.Path, cancellationToken);
        var details = connection.ReadDetails(folder, true, cancellationToken) ?? throw new FileNotFoundException($"'{path}' does not exist.");
        string? file = null;
        if (!details.IsFolder())
        {
            file = folder;
            folder = new ServerPath(connection.Address, folder).GetParent()!.Path;
        }

        var items = connection.List(folder, null, cancellationToken).Where(entry => entry.Problem is null).ToArray();

        // Only the server knows if a link leads to a folder. Links that lead nowhere cannot be chosen.
        var targets = new FileDetails?[items.Length];
        WorkQueue.ForEach(Enumerable.Range(0, items.Length), ServerConnection.ParallelCalls, i =>
        {
            targets[i] = items[i].Details.IsLink ? TryFollow(ServerPath.Join(folder, items[i].Name)) : items[i].Details;
        }, cancellationToken);

        ServerPool.Book.Add(connection.Address.ToString(), connection.Address.User);
        var here = new ServerPath(connection.Address, folder);
        var found = items.Zip(targets).Where(item => item.Second is not null)
            .Select(item => new ServerItem(
                item.First.Name, (here with { Path = ServerPath.Join(folder, item.First.Name) }).ToString(), item.Second!.Value.IsFolder(), item.Second.Value.Size,
                item.Second.Value.ModifiedUtc));
        return Create(here.ToString(), here.GetParent()?.ToString(), found, file is null ? null : (here with { Path = file }).ToString());

        FileDetails? TryFollow(string link)
        {
            try
            {
                return connection.ReadDetails(link, true, cancellationToken);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null; // For example a link to itself.
            }
        }
    }

    private static ServerListing ReadShare(string path)
    {
        var (server, share) = WindowsShare.Split(path);
        if (server.Length == 0) throw new IOException($"'{path}' is not an address of a server.");
        string root = @"\\" + server;
        if (share.Length == 0)
        {
            var shares = WindowsShare.ListShares(server);
            ServerPool.Book.Add(root, "");
            return new ServerListing(root, null, [.. shares.Select(name => new ServerItem(name, $@"{root}\{name}", true))]);
        }

        path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        WindowsShare.Connect(path);
        string? file = File.Exists(path) ? path : null;
        var folder = new DirectoryInfo(file is null ? path : System.IO.Path.GetDirectoryName(path)!);
        if (!folder.Exists) throw new DirectoryNotFoundException($"'{path}' does not exist.");

        // Explorer does not show what is both hidden and part of the system either.
        const FileAttributes secret = FileAttributes.Hidden | FileAttributes.System;
        var items = folder.EnumerateFileSystemInfos().Where(item => (item.Attributes & secret) != secret)
            .Select(item => new ServerItem(item.Name, item.FullName, item is DirectoryInfo, item is FileInfo { Exists: true } found ? found.Length : 0, item.LastWriteTimeUtc))
            .ToList();
        ServerPool.Book.Add(root, "");
        return Create(folder.FullName, System.IO.Path.GetDirectoryName(folder.FullName) ?? root, items, file);
    }

    private static ServerListing Create(string path, string? parent, IEnumerable<ServerItem> items, string? requested)
    {
        List<ServerItem> sorted = [.. items.OrderBy(item => !item.IsFolder).ThenBy(item => item.Name, NameOrder)];
        return new ServerListing(path, parent, sorted, requested is null ? null : sorted.Find(item => item.Path.Equals(requested, StringComparison.OrdinalIgnoreCase)));
    }
}
