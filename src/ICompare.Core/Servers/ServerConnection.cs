using System.Buffers;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using ICompare.Core.Folders;
using Tmds.Ssh;

namespace ICompare.Core.Servers;

/// <summary>Thrown when a server does not accept how the user signs in.</summary>
internal sealed class SignInException(string message) : IOException(message);

/// <summary>
/// Files on a server. Can be used by many threads at the same time, which wait for the answers. If the connection is lost,
/// for example because the computer was asleep, the next call opens it again.
/// </summary>
/// <param name="login">Null to use the keys that are set up on this computer.</param>
internal sealed class ServerConnection(ServerAddress address, ServerLogin? login, ISignIn? signIn, KnownServers knownServers) : IDisposable
{
    /// <summary>How many threads should use a connection at the same time. Most of the time they wait for answers.</summary>
    public const int ParallelCalls = 32;

    private const int ParallelRequests = ServerReadStream.MaxPending;
    private const string Leftover = ".icompare-";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    /// <summary>After a failure, how long to wait before the next try. Otherwise each of thousands of files would wait for the server.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(3);

    private readonly SemaphoreSlim _connecting = new(1);
    private Link? _link;
    private (long Time, string Message)? _failure;
    private bool _isDisposed;

    private sealed record Link(SshClient Client, SftpClient Files, FileSwapper? Swapper)
    {
        public bool IsLost => Client.Disconnected.IsCancellationRequested;

        public string Home => Files.WorkingDirectory.Path;
    }

    /// <summary>The server, always with the name of the user.</summary>
    public ServerAddress Address => address;

    /// <summary>Connects if that has not happened yet.</summary>
    /// <exception cref="SignInException">The server does not accept the user.</exception>
    /// <exception cref="IOException">There is no connection.</exception>
    public void Connect(CancellationToken cancellationToken) => GetLink(cancellationToken);

    public void Dispose()
    {
        _isDisposed = true;
        Close(_link);
    }

    /// <summary>The path without the short form for the home folder.</summary>
    public string Resolve(string path, CancellationToken cancellationToken)
    {
        if (!path.StartsWith(ServerPath.Home, StringComparison.Ordinal)) return path;
        string home = GetLink(cancellationToken).Home;
        return path.Length > 2 ? ServerPath.Join(home, path[2..]) : home;
    }

    /// <summary>Returns null if there is no such file or folder.</summary>
    /// <param name="followsLinks">False to describe links themselves and not what they lead to.</param>
    public FileDetails? ReadDetails(string path, bool followsLinks, CancellationToken cancellationToken) => Run(path, true, async files =>
        await files.GetAttributesAsync(path, followsLinks, [], cancellationToken).ConfigureAwait(false) is { } attributes ? GetDetails(attributes) : (FileDetails?)null, cancellationToken);

    /// <exception cref="DirectoryNotFoundException">There is no such folder.</exception>
    public List<FolderEntry> List(string path, NameFilter? filter, CancellationToken cancellationToken) => Run(path, true, async files =>
    {
        var options = new Tmds.Ssh.EnumerationOptions { FollowFileLinks = false, FollowDirectoryLinks = false, FileTypeFilter = (UnixFileTypeFilter)0xFF, ExtendedAttributes = [] };
        var entries = new List<FolderEntry>();
        await foreach (var entry in files.GetDirectoryEntriesAsync(path, Read, options).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (filter is null || filter.Matches(entry.Name, entry.IsFolder)) entries.Add(entry);
        }

        return entries;

        static FolderEntry Read(ref SftpFileEntry entry)
        {
            string name = entry.FileName.ToString();
            var details = GetDetails(entry.ToAttributes());
            string? problem = name.Contains('/') || name.Contains('\0') || name is "" or "." or ".." ? "The server sent an invalid name."
                : name.Contains('\uFFFD') ? "The name is not written in Unicode, so the item cannot be opened."
                : entry.FileType is UnixFileType.RegularFile or UnixFileType.Directory or UnixFileType.SymbolicLink ? null
                : "This is not a normal file, but a device or something similar.";
            return new FolderEntry(name, details, problem is null && entry.FileType == UnixFileType.Directory, problem);
        }
    }, cancellationToken);

    public string GetLinkTarget(string path, CancellationToken cancellationToken) =>
        Run(path, true, async files => await files.GetLinkTargetAsync(path, cancellationToken).ConfigureAwait(false), cancellationToken);

    /// <summary>The path without links.</summary>
    public string GetRealPath(string path, CancellationToken cancellationToken) =>
        Run(path, true, async files => await files.GetRealPathAsync(path, cancellationToken).ConfigureAwait(false), cancellationToken);

    /// <summary>Opens a file for reading from start to end.</summary>
    public Stream OpenRead(string path, CancellationToken cancellationToken) => Run<Stream>(path, true, async files =>
    {
        var file = await files.OpenFileAsync(path, FileAccess.Read, null, cancellationToken).ConfigureAwait(false) ?? throw Explain(SftpError.NoSuchFile, path);
        return await ServerReadStream.OpenAsync(file, e => Explain(e, path), cancellationToken).ConfigureAwait(false);
    }, cancellationToken);

    /// <summary>Creates a new file. If this fails, an unfinished one can be left.</summary>
    /// <param name="replaced">The file that the new one will take the place of. It gets the same permissions.</param>
    /// <param name="modifiedUtc">The date of the new file, or null for the current time.</param>
    /// <param name="written">Called with the number of bytes written since the last call.</param>
    public void Create(string path, Stream contents, string? replaced, DateTime? modifiedUtc, Action<long>? written, CancellationToken cancellationToken)
    {
        Exception? readError = null;
        try
        {
            Run(path, false, async files =>
            {
                var old = replaced is null ? null : await files.GetAttributesAsync(replaced, true, [], cancellationToken).ConfigureAwait(false);
                var options = new FileOpenOptions { OpenMode = OpenMode.Default };
                if (old is not null) options.CreatePermissions = old.Permissions;
                await using (var file = await files.CreateNewFileAsync(path, FileAccess.Write, options, cancellationToken).ConfigureAwait(false))
                {
                    await WriteAsync(file).ConfigureAwait(false);
                    await file.CloseAsync(cancellationToken).ConfigureAwait(false);
                }

                // Servers take away permissions from new files, depending on how they are set up.
                (DateTimeOffset, DateTimeOffset)? times = modifiedUtc is { } modified ? (ToServerTime(modified), ToServerTime(modified)) : null;
                if (times is not null || old is not null) await files.SetAttributesAsync(path, old?.Permissions, times, cancellationToken: cancellationToken).ConfigureAwait(false);
                return true;
            }, cancellationToken);
        }
        catch (Exception e) when (readError is not null && e is not OperationCanceledException)
        {
            // Not the fault of the server.
            ExceptionDispatchInfo.Throw(readError);
        }

        async Task WriteAsync(SftpFile file)
        {
            var pending = new Queue<(Task Write, byte[] Buffer, int Count)>();
            long position = 0;
            while (true)
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(ServerReadStream.BlockSize);
                int count = Fill(buffer);
                if (count > 0) pending.Enqueue((file.WriteAtAsync(buffer.AsMemory(0, count), position, cancellationToken).AsTask(), buffer, count));
                position += count;
                while (pending.Count > (count == 0 ? 0 : ParallelRequests))
                {
                    var (write, writtenBuffer, writtenCount) = pending.Dequeue();
                    await write.ConfigureAwait(false);
                    ArrayPool<byte>.Shared.Return(writtenBuffer);
                    written?.Invoke(writtenCount);
                }

                if (count == 0) return;
            }
        }

        int Fill(byte[] buffer)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return contents.ReadAtLeast(buffer.AsSpan(0, ServerReadStream.BlockSize), ServerReadStream.BlockSize, throwOnEndOfStream: false);
            }
            catch (Exception e)
            {
                readError = e;
                throw;
            }
        }
    }

    /// <summary>Servers count seconds from 1970, with 32 bits.</summary>
    private static DateTimeOffset ToServerTime(DateTime utc) =>
        DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeSeconds(), 0, uint.MaxValue));

    public void SetModified(string path, DateTime modifiedUtc, CancellationToken cancellationToken)
    {
        var time = ToServerTime(modifiedUtc);
        Do(path, files => files.SetAttributesAsync(path, times: (time, time), cancellationToken: cancellationToken), cancellationToken);
        AnyPath.ForgetCopies(address);
    }

    /// <summary>The permissions of a file or folder.</summary>
    public int? ReadMode(string path, CancellationToken cancellationToken) => Run(path, true, async files =>
        await files.GetAttributesAsync(path, true, [], cancellationToken).ConfigureAwait(false) is { } attributes ? (int)attributes.Permissions : (int?)null, cancellationToken);

    public void SetMode(string path, int mode, CancellationToken cancellationToken) =>
        Do(path, files => files.SetAttributesAsync(path, (UnixFilePermissions)mode, cancellationToken: cancellationToken), cancellationToken);

    /// <summary>A name for a new file in the same folder, which does not look like a normal file.</summary>
    public static string GetTemporaryPath(string path) => $"{path[..(path.LastIndexOf('/') + 1)]}{Leftover}{Guid.NewGuid():N}.tmp";

    /// <summary>Renames a file. Fails if there is another one with the new name.</summary>
    public void Move(string from, string to, CancellationToken cancellationToken)
    {
        Do(to, files => files.RenameAsync(from, to, cancellationToken), cancellationToken);
        AnyPath.ForgetCopies(address);
    }

    /// <summary>Puts a finished new file in the place of an existing one.</summary>
    public void Replace(string temporary, string target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GetLink(cancellationToken).Swapper is { } swapper)
        {
            SftpError error;
            try
            {
                error = Wait(() => swapper.SwapAsync(temporary, target));
            }
            catch (Exception e)
            {
                throw Explain(e, target);
            }

            AnyPath.ForgetCopies(address);
            if (error == SftpError.None) return;
            if (error != SftpError.Unsupported) throw Explain(error, target);
        }

        // Without that, the old file has to step aside first. It is kept until the new one is there. From here on nothing
        // may be interrupted.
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

    /// <summary>Creates a folder. Fails if there is anything with the same name.</summary>
    public void CreateFolder(string path, CancellationToken cancellationToken) => Do(path, files => files.CreateNewDirectoryAsync(path, cancellationToken: cancellationToken), cancellationToken);

    /// <summary>Deletes a file, or a link but not what it leads to.</summary>
    public void DeleteFile(string path, CancellationToken cancellationToken) => Do(path, files => files.DeleteFileAsync(path, cancellationToken), cancellationToken);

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
    public void DeleteFolder(string path, CancellationToken cancellationToken) => Do(path, files => files.DeleteDirectoryAsync(path, false, null, cancellationToken), cancellationToken);

    internal static FileDetails GetDetails(FileEntryAttributes attributes)
    {
        bool isLink = attributes.FileType == UnixFileType.SymbolicLink;
        var flags = isLink ? FileAttributes.ReparsePoint : attributes.FileType == UnixFileType.Directory ? FileAttributes.Directory : FileAttributes.Normal;
        return new FileDetails(attributes.FileType == UnixFileType.RegularFile ? attributes.Length : 0, attributes.LastWriteTime.UtcTicks, flags, isLink);
    }

    private void Do(string path, Func<SftpClient, ValueTask> action, CancellationToken cancellationToken) => Run(path, false, async files =>
    {
        await action(files).ConfigureAwait(false);
        return true;
    }, cancellationToken);

    /// <param name="repeats">Try again if the connection was lost. That is wrong for changes, which may have happened already.</param>
    private T Run<T>(string path, bool repeats, Func<SftpClient, Task<T>> action, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var link = Reconnect();
            try
            {
                return Wait(() => action(link.Files));
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested(); // With the right token.
                throw;
            }
            catch (Exception e) when (repeats && e is SshException && link.IsLost && !_isDisposed)
            {
                repeats = false;
            }
            catch (Exception e)
            {
                throw Explain(e, path);
            }
        }

        Link Reconnect()
        {
            try
            {
                return GetLink(cancellationToken);
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                // The user was asked again and gave up. That is no reason to stop everything else.
                throw new IOException($"The connection to {address.DisplayName} was lost.", e);
            }
        }
    }

    private static T Wait<T>(Func<Task<T>> action) =>
        SynchronizationContext.Current is null ? action().GetAwaiter().GetResult() : Task.Run(action).GetAwaiter().GetResult();

    private Link GetLink(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _link) is { IsLost: false } link) return link;
        _connecting.Wait(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            if (_link is { IsLost: false } other) return other;
            if (_failure is { } failure && Stopwatch.GetElapsedTime(failure.Time) < Pause) throw new IOException(failure.Message);
            Close(_link);
            _link = null;
            link = Wait(() => ConnectAsync(cancellationToken));
            Volatile.Write(ref _link, link);
            return link;
        }
        catch (IOException e) when (_failure is not { } last || Stopwatch.GetElapsedTime(last.Time) >= Pause)
        {
            _failure = (Stopwatch.GetTimestamp(), e.Message);
            throw;
        }
        finally
        {
            _connecting.Release();
        }
    }

    private static void Close(Link? link)
    {
        link?.Swapper?.Dispose();
        link?.Files.Dispose();
        link?.Client.Dispose();
    }

    private async Task<Link> ConnectAsync(CancellationToken cancellationToken)
    {
        string? problem = null;
        bool wasGivenUp = false;
        var settings = new SshClientSettings
        {
            HostName = address.Host,
            Port = address.Port,
            UserName = address.User,
            ConnectTimeout = ConnectTimeout,
            KeepAliveInterval = KeepAliveInterval,
            AutoConnect = false,
            AutoReconnect = false,
            SetNonInteractiveWhenConsoleIsRedirected = false,
            BannerHandler = null,
            UserKnownHostsFilePaths = [knownServers.FilePath],
            GlobalKnownHostsFilePaths = [.. SshClientSettings.DefaultUserKnownHostsFilePaths, .. SshClientSettings.DefaultGlobalKnownHostsFilePaths],
            UpdateKnownHostsFileAfterAuthentication = false,
            HostAuthentication = CheckServerAsync,
            Credentials = CreateCredentials(text => problem = text, () => wasGivenUp = true),
        };
        var client = new SshClient(settings);
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            var files = await client.OpenSftpClientAsync(cancellationToken).ConfigureAwait(false);
            return new Link(client, files, await FileSwapper.OpenAsync(client, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception e)
        {
            client.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            if (wasGivenUp) throw new OperationCanceledException();
            if (e is SshConnectFailedException { Reason: ConnectFailedReason.AuthenticationFailed }) throw new SignInException(problem ?? DescribeRefusal());
            throw Explain(problem is null ? e : new IOException(problem, e), "");
        }

        async ValueTask<bool> CheckServerAsync(HostAuthenticationContext context, CancellationToken token)
        {
            var key = context.ConnectionInfo.ServerKey.Key;
            if (signIn is null)
            {
                problem = $"It is not known if {address.DisplayName} is the right server.";
                return false;
            }

            context.SuspendConnectTimeout();
            var identity = new ServerIdentity(address.DisplayName, key.Type, $"SHA256:{key.SHA256FingerPrint}", context.KnownHostResult == KnownHostResult.Changed);
            if (!await Task.Run(() => signIn.Trusts(identity), token).ConfigureAwait(false))
            {
                wasGivenUp = true;
                return false;
            }

            try
            {
                knownServers.Trust(address, key);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The user will be asked again the next time.
            }

            return true;
        }
    }

    private string DescribeRefusal() => login switch
    {
        null => $"{address.DisplayName} does not accept the keys of this computer.",
        { KeyFile.Length: > 0 } => $"{address.DisplayName} does not accept this key for the user {address.User}.",
        _ => $"{address.DisplayName} does not accept this user name or password.",
    };

    /// <param name="report">Gets the reason if a key cannot be used at all.</param>
    /// <param name="giveUp">Called if the user does not want to answer a question.</param>
    private List<Credential> CreateCredentials(Action<string> report, Action giveUp)
    {
        // The attempt that used the password, or 0. Trying a wrong one again and again could lock the user out.
        int attemptWithPassword = 0;

        // Servers can ask questions of their own, such as for a code from a phone. That has to come before the plain
        // password, because servers that want both do not accept the password alone.
        var questions = new KeyboardInteractiveCredential(AnswerAsync);
        if (login is null) return [.. KeyFile.FindUsual().Select(path => new PrivateKeyCredential(path)), new SshAgentCredentials(), questions];
        if (login.KeyFile.Length > 0) return [new KeyFile(login.KeyFile, login.Password, report), questions];

        return [questions, new PasswordCredential((_, _) => ValueTask.FromResult(Interlocked.CompareExchange(ref attemptWithPassword, 1, 0) == 0 ? login.Password : null))];

        async ValueTask<IReadOnlyList<string>?> AnswerAsync(KeyboardInteractiveContext context, CancellationToken token)
        {
            var answers = new List<string>();
            foreach (var prompt in context.Prompts)
            {
                if (IsForPassword(prompt.Text) && prompt.IsSecret && login?.KeyFile.Length is null or 0 && attemptWithPassword != context.Attempt)
                {
                    // Without a password, the user will be asked for it together with the name.
                    if (login is null || attemptWithPassword > 0) return null;
                    attemptWithPassword = context.Attempt;
                    answers.Add(login.Password);
                    continue;
                }

                if (signIn is null) return null;
                context.SuspendConnectTimeout();
                string explanation = string.Join("\n", new[] { context.Title, context.Instruction }.Where(text => text.Length > 0));
                var question = new ServerQuestion(address.DisplayName, explanation, prompt.Text, prompt.IsSecret);
                if (await Task.Run(() => signIn.Answer(question), token).ConfigureAwait(false) is not { } answer)
                {
                    giveUp();
                    throw new OperationCanceledException();
                }

                answers.Add(answer);
            }

            return answers;
        }

        static bool IsForPassword(string prompt) =>
            prompt.Contains("password", StringComparison.OrdinalIgnoreCase) && !prompt.Contains("one-time", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Turns errors of the library into ones that the rest of the program expects.</summary>
    private Exception Explain(Exception error, string path)
    {
        string server = address.DisplayName;
        return error switch
        {
            SftpException sftp => Explain(sftp.Error, path, sftp),
            SshConnectFailedException { Reason: var reason } failed => new IOException(reason switch
            {
                ConnectFailedReason.Timeout => $"{server} does not answer.",
                ConnectFailedReason.NetworkFailed => $"There is no connection to {server}. {GetNetworkProblem(failed)}".TrimEnd(),
                ConnectFailedReason.KeyExchangeFailed => $"{server} supports none of the ways to connect that are considered safe today. {failed.Message}",
                ConnectFailedReason.ProtocolError => $"{server} is not an SFTP server, or speaks a version that is not supported.",
                _ => $"The connection to {server} failed. {failed.Message}",
            }, error),
            SshChannelException => new IOException($"{server} does not offer SFTP, or stopped it.", error),
            SshException => new IOException($"The connection to {server} was lost.", error),
            ObjectDisposedException => new IOException($"The connection to {server} was closed.", error),
            IOException or UnauthorizedAccessException or OperationCanceledException => error,
            _ => new IOException($"The connection to {server} failed. {error.Message}", error),
        };
    }

    private Exception Explain(SftpError error, string path, Exception? inner = null) => error switch
    {
        SftpError.NoSuchFile => new FileNotFoundException($"'{path}' does not exist on {address.DisplayName}.", path, inner),
        SftpError.PermissionDenied => new UnauthorizedAccessException($"{address.DisplayName} does not allow access to '{path}'.", inner),
        _ => new IOException($"{address.DisplayName} reports an error for '{path}'.", inner),
    };

    private static string GetNetworkProblem(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            if (error is SocketException socket) return socket.Message;
        }

        return "";
    }

    /// <summary>A private key that tells what is wrong with it.</summary>
    private sealed class KeyFile(string path, string passphrase, Action<string> report) : PrivateKeyCredential(token => LoadAsync(path, passphrase, report, token), path)
    {
        private static readonly string[] UsualNames = ["id_ed25519", "id_ecdsa", "id_rsa"];

        /// <summary>The keys that other SSH programs use without being told.</summary>
        public static IEnumerable<string> FindUsual() => UsualNames
            .Select(name => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", name)).Where(File.Exists);

        private static async ValueTask<Key> LoadAsync(string path, string passphrase, Action<string> report, CancellationToken cancellationToken)
        {
            bool isProtected = false;
            try
            {
                string text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                if (text.StartsWith("PuTTY-", StringComparison.Ordinal)) throw new NotSupportedException("Keys of PuTTY have to be converted first: open the file in PuTTYgen and choose “Export OpenSSH key” in its menu “Conversions”.");
                return new Key(text.AsMemory(), () =>
                {
                    isProtected = true;
                    return passphrase.Length > 0 ? passphrase : null;
                }, queryKey: false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                report(!isProtected ? $"The key file cannot be used. {e.Message}"
                    : passphrase.Length == 0 ? "The key file is protected with a passphrase."
                    : "The passphrase of the key file is wrong.");
                throw;
            }
        }
    }
}
