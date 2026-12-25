using ICompare.Core.Folders;

namespace ICompare.Core.Servers;

/// <summary>Thrown when a server does not accept how the user signs in.</summary>
internal sealed class SignInException(string message) : IOException(message);

/// <summary>
/// Files on a server. Can be used by many threads at the same time, which wait for the answers. If the connection is lost,
/// for example because the computer was asleep, the next call opens it again.
/// </summary>
internal abstract class ServerConnection(ServerAddress address) : IDisposable
{
    /// <summary>How many threads should use a connection at the same time. Most of the time they wait for answers.</summary>
    public virtual int ParallelCalls => 32;

    /// <summary>How long to wait for a server that does not answer.</summary>
    protected static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    /// <summary>After a failure, how long to wait before the next try. Otherwise each of thousands of files would wait for the server.</summary>
    protected static readonly TimeSpan Pause = TimeSpan.FromSeconds(3);

    private const string Leftover = ".icompare-";

    /// <summary>The server, with the name of the user if there is one.</summary>
    public ServerAddress Address => address;

    /// <summary>The name of the server for people.</summary>
    protected string Name => address.DisplayName;

    /// <summary>The folder that "~" stands for if the user has chosen one, or empty.</summary>
    public string StartFolder { get; init; } = "";

    /// <summary>True if the server does not accept the user any more, so that a new connection is needed.</summary>
    public bool IsRefused { get; protected set; }

    /// <summary>Connects if that has not happened yet.</summary>
    /// <param name="path">What the user wants to see. Some servers need to know that before they say if the user may.</param>
    /// <exception cref="SignInException">The server does not accept the user.</exception>
    /// <exception cref="IOException">There is no connection.</exception>
    public abstract void Connect(string path, CancellationToken cancellationToken);

    public abstract void Dispose();

    /// <summary>The path without the short form for the folder where the user starts.</summary>
    public string Resolve(string path, CancellationToken cancellationToken)
    {
        if (!path.StartsWith(ServerPath.Home, StringComparison.Ordinal)) return path;
        string home = StartFolder.Length > 0 ? StartFolder : GetHome(cancellationToken);
        return path.Length > 2 ? ServerPath.Join(home, path[2..]) : home;
    }

    /// <summary>The folder where the server lets the user start.</summary>
    protected abstract string GetHome(CancellationToken cancellationToken);

    /// <summary>Returns null if there is no such file or folder.</summary>
    /// <param name="followsLinks">False to describe links themselves and not what they lead to.</param>
    public abstract FileDetails? ReadDetails(string path, bool followsLinks, CancellationToken cancellationToken);

    /// <exception cref="DirectoryNotFoundException">There is no such folder.</exception>
    public abstract List<FolderEntry> List(string path, NameFilter? filter, CancellationToken cancellationToken);

    /// <summary>Where a link leads to, or null if the server does not tell.</summary>
    public virtual string? GetLinkTarget(string path, CancellationToken cancellationToken) => null;

    /// <summary>The path without links.</summary>
    public virtual string GetRealPath(string path, CancellationToken cancellationToken) => path;

    /// <summary>Opens a file for reading from start to end.</summary>
    public abstract Stream OpenRead(string path, CancellationToken cancellationToken);

    /// <summary>Creates a new file. If this fails, an unfinished one can be left.</summary>
    /// <param name="length">How long the contents are.</param>
    /// <param name="replaced">The file that the new one will take the place of. It gets the same permissions.</param>
    /// <param name="modifiedUtc">The date of the new file, or null for the current time.</param>
    /// <param name="written">Called with the number of bytes written since the last call.</param>
    public abstract void Create(string path, Stream contents, long length, string? replaced, DateTime? modifiedUtc, Action<long>? written, CancellationToken cancellationToken);

    public abstract void SetModified(string path, DateTime modifiedUtc, CancellationToken cancellationToken);

    /// <summary>The permissions of a file or folder, or null if the server has none or does not tell.</summary>
    public virtual int? ReadMode(string path, CancellationToken cancellationToken) => null;

    public virtual void SetMode(string path, int mode, CancellationToken cancellationToken)
    {
    }

    /// <summary>A name for a new file in the same folder, which does not look like a normal file.</summary>
    public virtual string GetTemporaryPath(string path) => $"{path[..(path.LastIndexOf('/') + 1)]}{Leftover}{Guid.NewGuid():N}.tmp";

    /// <summary>Renames a file or folder. Fails if there is another one with the new name.</summary>
    public abstract void Move(string from, string to, CancellationToken cancellationToken);

    /// <summary>Puts a finished new file in the place of an existing one.</summary>
    public abstract void Replace(string temporary, string target, CancellationToken cancellationToken);

    /// <summary>Creates a folder. Fails if there is anything with the same name.</summary>
    public abstract void CreateFolder(string path, CancellationToken cancellationToken);

    /// <summary>Deletes a file, or a link but not what it leads to.</summary>
    public abstract void DeleteFile(string path, CancellationToken cancellationToken);

    /// <summary>Deletes a file if that is possible.</summary>
    public void TryDeleteFile(string path)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ConnectTimeout);
            DeleteFile(path, timeout.Token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // Only used to clean up after another error, which is the one to report.
        }
    }

    /// <summary>Deletes an empty folder. Fails if there is anything in it.</summary>
    public abstract void DeleteFolder(string path, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces a file where the server cannot do it in a single step. The old file steps aside first and is kept until
    /// the new one is there. Nothing of this may be interrupted.
    /// </summary>
    protected void ReplaceInSteps(string temporary, string target)
    {
        string old = GetTemporaryPath(target);
        Move(target, old, CancellationToken.None);
        try
        {
            Move(temporary, target, CancellationToken.None);
        }
        catch
        {
            Move(old, target, CancellationToken.None);
            throw;
        }

        DeleteFile(old, CancellationToken.None);
    }

    /// <summary>What is wrong with a name that a server sent, or null. Such items cannot be opened.</summary>
    protected static string? GetProblem(string name) => name.Contains('/') || name.Contains('\0') || name is "" or "." or ".." ? "The server sent an invalid name."
        : name.Contains('\uFFFD') ? "The name is not written in Unicode, so the item cannot be opened."
        : null;

    protected FileNotFoundException NotFound(string path, Exception? inner = null) => new($"'{path}' does not exist on {Name}.", path, inner);

    protected UnauthorizedAccessException NotAllowed(string path, Exception? inner = null) => new($"{Name} does not allow access to '{path}'.", inner);
}
