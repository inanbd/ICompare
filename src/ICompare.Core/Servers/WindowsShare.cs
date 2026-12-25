using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ICompare.Core.Servers;

/// <summary>
/// Shared folders of Windows and others that speak SMB: \\server\share\folder. Windows itself reads and writes them like a
/// disk, so all that is needed here is to sign in, and to find out what a server offers.
/// </summary>
public static class WindowsShare
{
    public const string Prefix = "smb://";

    private const int AccessDenied = 5;
    private const int NoSuchServer = 53;
    private const int NoSuchName = 67;
    private const int AlreadyKnown = 1219;
    private static readonly HashSet<int> NotSignedIn = [AccessDenied, 86, 1326, 1327, 1328, 1330, 1331, 1385, 1907, 1909, 2202];

    /// <summary>True for a path that starts with the name of a server.</summary>
    public static bool Is(string path) =>
        path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || (path.Length > 2 && path.StartsWith(@"\\", StringComparison.Ordinal) && path[2] is not ('?' or '.' or '\\'));

    /// <summary>
    /// Turns the address that other systems use, smb://server/share/folder, into a path for Windows. Leaves other paths as
    /// they are.
    /// </summary>
    public static string ToPath(string path)
    {
        if (!path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return path;
        string[] parts = path[Prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return path;

        // Windows asks for the user separately.
        parts[0] = parts[0][(parts[0].LastIndexOf('@') + 1)..];
        return @"\\" + string.Join('\\', parts.Select(Uri.UnescapeDataString));
    }

    /// <summary>The name of the server and of the share, which is empty if the path has none.</summary>
    internal static (string Server, string Share) Split(string path)
    {
        string[] parts = path[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return (parts.ElementAtOrDefault(0) ?? "", parts.ElementAtOrDefault(1) ?? "");
    }

    /// <summary>Makes sure that Windows can use a path. Asks the user to sign in if that is necessary.</summary>
    /// <exception cref="OperationCanceledException">The user does not want to sign in.</exception>
    /// <exception cref="IOException">There is no such server or share.</exception>
    internal static void Connect(string path)
    {
        path = ToPath(path);
        if (!OperatingSystem.IsWindows() || Path.Exists(path)) return;
        var (server, share) = Split(path);
        if (share.Length == 0) throw new IOException($"Choose one of the shared folders of {server}.");
        SignIn(server, share, path);
    }

    /// <summary>The shared folders that a server shows to the user.</summary>
    /// <param name="server">Only the name.</param>
    /// <exception cref="OperationCanceledException">The user does not want to sign in.</exception>
    /// <exception cref="IOException">There is no such server.</exception>
    public static IReadOnlyList<string> ListShares(string server)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        int error = ListShares(server, out var shares);
        if (NotSignedIn.Contains(error))
        {
            // Every server has this one, and it leads to all the others.
            SignIn(server, "IPC$", null);
            error = ListShares(server, out shares);
        }

        if (error != 0) throw Explain(error, server, "");
        shares.Sort(StringComparer.CurrentCultureIgnoreCase);
        return shares;
    }

    /// <summary>Finds out if a user can sign in.</summary>
    /// <param name="address">Only the server, as \\server.</param>
    /// <param name="share">The shared folder that has to be there, or empty.</param>
    /// <exception cref="IOException">It does not work. The message says why.</exception>
    internal static void Test(string address, string share, ServerLogin login)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var (server, _) = Split(address);
        share = share.Trim('\\', '/');
        if (share.Length == 0) share = "IPC$";
        int error = AddConnection(server, share.Split('\\', '/')[0], share == "IPC$" ? null : $@"\\{server}\{share.Replace('/', '\\')}", login.User.Length == 0 ? null : login);
        if (error != 0) throw Explain(error, server, share.Split('\\', '/')[0]);
    }

    /// <param name="path">What has to exist afterwards, or null if it is enough to be connected.</param>
    private static void SignIn(string server, string share, string? path)
    {
        // Windows tries its own user first, and also what is saved in its Credential Manager.
        int error = AddConnection(server, share, path, null);
        if (error == 0) return;
        if (!NotSignedIn.Contains(error)) throw Explain(error, server, share);

        string address = @"\\" + server;
        var login = ServerPool.Book.FindLogin(address);
        if (login is { IsRemembered: true })
        {
            error = AddConnection(server, share, path, login);
            if (error == 0) return;
        }

        string? problem = login is { IsRemembered: true } ? Explain(error, server, share).Message : null;
        login ??= new ServerLogin("", "");
        while (true)
        {
            if (ServerPool.SignIn is not { } signIn) throw Explain(error, server, share);
            login = signIn.GetLogin(new SignInRequest(server, login, null, problem)) ?? throw new OperationCanceledException();
            error = AddConnection(server, share, path, login);
            if (error == 0)
            {
                ServerPool.Book.Remember(address, login);
                return;
            }

            var reason = Explain(error, server, share);
            if (!NotSignedIn.Contains(error) && error != AlreadyKnown) throw reason;
            problem = reason.Message;
        }
    }

    private static int AddConnection(string server, string share, string? path, ServerLogin? login)
    {
        int error = TryAddConnection(server, share, login);

        // Some servers let everybody connect, and refuse only when something is read.
        if (error == 0 && path is not null && !Path.Exists(path) && !CanRead($@"\\{server}\{share}")) return AccessDenied;

        // Windows says the same if there is no such share and if there is no such server.
        return error == NoSuchName && !Exists(server) ? NoSuchServer : error;
    }

    private static bool Exists(string server)
    {
        int error = ListShares(server, out _);
        return error == 0 || NotSignedIn.Contains(error);
    }

    private static bool CanRead(string folder)
    {
        try
        {
            using var items = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            items.MoveNext();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return true; // Another user would not help.
        }
    }

    private static int TryAddConnection(string server, string share, ServerLogin? login)
    {
        const int disk = 1, any = 0, temporary = 4;
        string remote = $@"\\{server}\{share}";
        var resource = new NetResource { Type = share == "IPC$" ? any : disk, RemoteName = remote };
        int error = WNetAddConnection2W(resource, login?.Password, login?.User, temporary);
        if (error != AlreadyKnown || login is null) return error;

        // Windows can use only one user for a server at a time. Let go of what is not needed.
        foreach (string known in new[] { remote, $@"\\{server}\IPC$" }) _ = WNetCancelConnection2W(known, 0, false);
        return WNetAddConnection2W(resource, login.Password, login.User, temporary);
    }

    private static int ListShares(string server, out List<string> names)
    {
        const int everything = -1, moreData = 234;
        names = [];
        int resume = 0, error;
        do
        {
            error = NetShareEnum(@"\\" + server, 1, out nint buffer, everything, out int count, out _, ref resume);
            if (error is 0 or moreData)
            {
                for (int i = 0; i < count; i++)
                {
                    var share = Marshal.PtrToStructure<ShareInfo>(buffer + (i * Marshal.SizeOf<ShareInfo>()));

                    // Others are printers, or meant for administrators.
                    if (share.Type == 0 && !share.Name.EndsWith('$')) names.Add(share.Name);
                }
            }

            if (buffer != 0) _ = NetApiBufferFree(buffer);
        }
        while (error == moreData);
        return error;
    }

    private static IOException Explain(int error, string server, string share) => new(error switch
    {
        AccessDenied => $"{server} does not allow access to {(share is "" or "IPC$" ? "its shared folders" : $"the shared folder “{share}”")}.",
        86 or 1326 => $"{server} does not accept this user name or password.",
        AlreadyKnown => $"Windows is already signed in to {server} as another user, and can use only one at a time. Close what uses the server, or sign in as that user.",
        NoSuchName => $"{server} has no shared folder “{share}”.",
        NoSuchServer or 51 or 64 or 121 or 1203 or 1222 or 1231 or 1702 or 1722 => $"There is no connection to {server}.",
        _ => $"There is no connection to {server}. {new Win32Exception(error).Message}",
    });

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private sealed class NetResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;
        public string? LocalName;
        public string? RemoteName;
        public string? Comment;
        public string? Provider;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShareInfo
    {
        public string Name;
        public uint Type;
        public string Remark;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetAddConnection2W(NetResource resource, string? password, string? user, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetCancelConnection2W(string name, int flags, [MarshalAs(UnmanagedType.Bool)] bool force);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int NetShareEnum(string server, int level, out nint buffer, int preferredLength, out int count, out int total, ref int resume);

    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern int NetApiBufferFree(nint buffer);
}
