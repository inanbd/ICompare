using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ICompare.Core.Archives;
using ICompare.Core.Folders;
using ICompare.Core.Servers;
using ICompare.Core.Tests.Folders;
using Xunit.Abstractions;

namespace ICompare.Core.Tests.Servers;

/// <summary>The same actions on every kind of server. All of them have to do exactly the same, whatever language they speak.</summary>
[Collection("Servers")]
public sealed class EveryServerTests(ITestOutputHelper output) : IDisposable
{
    private static readonly DateTime Date = new(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
    private static readonly FolderCompareOptions Contents = new() { Mode = FolderCompareMode.Contents };

    private readonly TestFolders _folders = new();
    private TestUser _user = null!;

    public static TheoryData<string> Kinds { get; } =
    [
        "FTP", "FTP with TLS", "FTP on Unix", "FTP on Windows", "vsftpd", "vsftpd with TLS", "ProFTPD", "ProFTPD with TLS", "ProFTPD with implicit TLS", "Pure-FTPd", "rclone FTP",
        "WebDAV", "WebDAV with TLS", "WebDAV on Windows", "WebDAV in a cloud", "WebDAV with Digest", "rclone WebDAV", "rclone WebDAV with TLS", "Apache", "Apache with TLS", "Apache with Digest", "Nextcloud",
        "S3", "S3 with TLS", "MinIO", "MinIO with TLS", "rclone S3",
    ];

    public void Dispose()
    {
        ServerPool.SignIn = null;
        _folders.Dispose();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Files_and_folders_are_handled_the_same_everywhere(string kind)
    {
        using var server = Start(kind);
        if (server is null) return;
        try
        {
            var connection = ServerPool.Connect(server.Files, true, default);
            CheckSignIn(server);
            CheckFolders(connection, server.Files.Path);
            CheckNames(connection, server.Files.Path);
            CheckContents(connection, server.Files.Path);
            CheckReplacing(connection, server.Files.Path, server);
            CheckDates(connection, server);
            CheckMissing(connection, server.Files.Path);
            if (server.IsUnix) CheckLinks(connection, server);
        }
        catch
        {
            output.WriteLine(server.Output);
            throw;
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Folders_are_synchronized_like_on_disk(string kind)
    {
        using var server = Start(kind);
        if (server is null) return;
        foreach (var mode in Enum.GetValues<SyncMode>())
        {
            using var disk = new TestFolders();
            using var mixed = new TestFolders();
            foreach (var folders in new[] { disk, mixed }) FolderPlanTests.CreateRandomTrees(folders, new Random(100 * (int)mode));
            string address = server.Files.ToString().TrimEnd('/') + $"/{mode}";
            foreach (string name in new[] { "", "/mixed", "/left", "/right" }) ServerPool.Connect(server.Files, true, default).CreateFolder(ServerPath.Parse(address + name).Path, default);
            await Upload(disk.Right, address + "/mixed");
            await Upload(disk.Left, address + "/left");
            await Upload(disk.Right, address + "/right");

            var expected = await Synchronize(disk.Left, disk.Right);
            Assert.Equal(expected, await Synchronize(mixed.Left, address + "/mixed"));
            Assert.Equal(expected, await Synchronize(address + "/left", address + "/right"));
            Assert.Equal(disk.Read(CompareSide.Left), mixed.Read(CompareSide.Left));
            Assert.Equal(disk.Read(CompareSide.Left), await Download("/left"));
            Assert.Equal(disk.Read(CompareSide.Right), await Download("/mixed"));
            Assert.Equal(disk.Read(CompareSide.Right), await Download("/right"));

            async Task<(int, int)> Synchronize(string left, string right)
            {
                var session = await Open(left, right);
                var plan = FolderPlan.Synchronize(session.Root, mode);
                var result = await session.RunAsync(plan, disk);
                Assert.Empty(result.Problems);
                Assert.Equal((plan.CopyCount, plan.DeleteCount, false), (result.Copied, result.Deleted, result.WasCancelled));
                Assert.Equal(TestFolders.Describe(await Open(left, right)).Split('\n'), TestFolders.Describe(session).Split('\n'));
                return (result.Copied, result.Deleted);
            }

            async Task<SortedDictionary<string, (string? Text, DateTime Modified)>> Download(string name)
            {
                using var copy = new TestFolders();
                var session = await Open(address + name, copy.Right);
                Assert.Empty((await session.RunAsync(FolderPlan.Copy(session.Root.Children, CompareSide.Right), copy)).Problems);
                return copy.Read(CompareSide.Right);
            }
        }

        async Task Upload(string folder, string address)
        {
            var session = await Open(folder, address);
            Assert.Empty((await session.RunAsync(FolderPlan.Copy(session.Root.Children, CompareSide.Right), _folders)).Problems);
        }
    }

    private static async Task<FolderCompareSession> Open(string left, string right)
    {
        var session = await FolderCompareSession.OpenAsync(left, right, Contents);
        await session.CompareContentsAsync();
        return session;
    }

    private ServerUnderTest? Start(string kind)
    {
        string? only = Environment.GetEnvironmentVariable("ICOMPARE_TEST_KIND");
        if (only is not null && only != kind) return null;
        _user = TestServer.UseSettings(_folders.Outside);
        _user.Login = _ => new ServerLogin(ServerUnderTest.User, ServerUnderTest.Password);
        var server = ServerUnderTest.Start(kind, Directory.CreateDirectory(Path.Combine(_folders.Outside, Guid.NewGuid().ToString("N")[..8])).FullName);
        Assert.True(server is not null || only is null, $"{kind} is not installed.");
        if (server is null) output.WriteLine($"{kind} is not installed.");
        else _user.Login = _ => new ServerLogin(server.Files.Server.User, ServerUnderTest.Password);
        return server;
    }

    private void CheckSignIn(ServerUnderTest server)
    {
        Assert.Single(_user.Requests);
        Assert.Equal(server.Files.Server.Protocol.IsEncrypted() ? 1 : 0, _user.Identities.Count);
        if (_user.Identities.Count > 0) Assert.Equal((false, "The server made its certificate itself."), (_user.Identities[0].HasChanged, _user.Identities[0].Certificate));

        // A wrong password is asked for again, with a reason.
        ServerPool.Disconnect(server.Files.Server);
        var right = _user.Login;
        _user.Login = request => _user.Requests.Count == 2 ? new ServerLogin(server.Files.Server.User, "wrong") : right(request);
        ServerPool.Connect(server.Files, true, default);
        Assert.Equal(3, _user.Requests.Count);
        Assert.Contains(IsStorage(server.Files.Server) ? "The secret key does not belong to this access key" : "does not accept this user name or password", _user.Requests[2].Problem);
        Assert.InRange(_user.Identities.Count, 0, 1);
        ServerPool.Disconnect(server.Files.Server);
        Assert.Throws<SignInException>(() => ServerPool.Connect(server.Files, false, default));
    }

    private static void CheckFolders(ServerConnection old, string root)
    {
        var connection = ServerPool.Connect(old.Address, true, default);
        Assert.Empty(connection.List(root, null, default));
        Assert.True(connection.ReadDetails(root, true, default)!.Value.IsFolder());
        string folder = ServerPath.Join(root, "Übung 1");
        connection.CreateFolder(folder, default);
        _ = Record.Exception(() => connection.CreateFolder(folder, default)); // Not every server says that it is there already.
        Assert.True(connection.ReadDetails(folder, false, default)!.Value.IsFolder());
        var entry = Assert.Single(connection.List(root, null, default));
        Assert.Equal(("Übung 1", true, null), (entry.Name, entry.IsFolder, entry.Problem));
        Assert.Empty(connection.List(folder, null, default));

        Write(connection, folder + "/file", "text");
        var error = Assert.ThrowsAny<Exception>(() => connection.DeleteFolder(folder, default));
        Assert.True(error is IOException, error.ToString());
        Assert.Equal("text", Read(connection, folder + "/file"));
        connection.DeleteFile(folder + "/file", default);
        connection.DeleteFolder(folder, default);
        Assert.Null(connection.ReadDetails(folder, true, default));
        Assert.Empty(connection.List(root, null, default));
    }

    private static void CheckNames(ServerConnection connection, string root)
    {
        connection = ServerPool.Connect(connection.Address, true, default);
        List<string> names = ["-la", ".hidden", "a b", "100%25 #1&2+3=5.txt", "semi;colon, comma", "brackets [1] (2) {3}", "it's ä€😀", "UPPER", "~", "a -> b"];
        if (!OperatingSystem.IsWindows()) names.AddRange(["question?", "star*", "quote\"", "upper", "less<", "colon:1"]);
        string folder = ServerPath.Join(root, "Names & more");
        connection.CreateFolder(folder, default);
        foreach (string name in names) Write(connection, $"{folder}/{name}", name);
        var entries = connection.List(folder, null, default);
        Assert.Equal(names.Order(StringComparer.Ordinal), entries.Select(entry => entry.Name).Order(StringComparer.Ordinal));
        foreach (var entry in entries)
        {
            string path = $"{folder}/{entry.Name}";
            Assert.Equal((entry.Name, null), (Read(connection, path), entry.Problem));
            Assert.Equal(entry.Details, connection.ReadDetails(path, false, default));
            Assert.Equal((Encoding.UTF8.GetByteCount(entry.Name), Date), (entry.Details.Size, entry.Details.ModifiedUtc));
            connection.DeleteFile(path, default);
        }

        connection.DeleteFolder(folder, default);
    }

    private static void CheckContents(ServerConnection connection, string root)
    {
        connection = ServerPool.Connect(connection.Address, true, default);
        string folder = ServerPath.Join(root, "contents");
        connection.CreateFolder(folder, default);
        Write(connection, folder + "/empty", "");
        Assert.Equal((0, ""), (connection.ReadDetails(folder + "/empty", true, default)!.Value.Size, Read(connection, folder + "/empty")));

        var files = new ConcurrentDictionary<string, byte[]>();
        long written = 0;
        WorkQueue.ForEach(Enumerable.Range(0, 24), 12, i =>
        {
            byte[] contents = RandomNumberGenerator.GetBytes(i < 4 ? 18_000_000 + i : i * 10_000);
            Write(connection, $"{folder}/{i}", new MemoryStream(contents), contents.Length, count => Interlocked.Add(ref written, count));
            files[$"{folder}/{i}"] = contents;
        }, default);
        Assert.Equal(files.Values.Sum(contents => (long)contents.Length), written);

        // Two files at the same time in each of many threads, more than any server has connections for.
        WorkQueue.ForEach(Enumerable.Range(0, 24), 12, i =>
        {
            string first = $"{folder}/{i % 4}", second = $"{folder}/{(i + 1) % 4}";
            using var one = connection.OpenRead(first, default);
            using var other = connection.OpenRead(second, default);
            byte[] buffer = new byte[300_000];
            for (int round = 0; round < 8; round++)
            {
                one.ReadExactly(buffer);
                Assert.True(buffer.AsSpan().SequenceEqual(files[first].AsSpan(round * buffer.Length, buffer.Length)));
                other.ReadExactly(buffer);
                Assert.True(buffer.AsSpan().SequenceEqual(files[second].AsSpan(round * buffer.Length, buffer.Length)));
            }
        }, default);
        WorkQueue.ForEach(files.Keys, 12, path =>
        {
            using var stream = connection.OpenRead(path, default);
            var copy = new MemoryStream();
            stream.CopyTo(copy);
            Assert.Equal(files[path].Length, stream.Position);
            Assert.True(copy.ToArray().AsSpan().SequenceEqual(files[path]));
        }, default);

        // From the server to the same server.
        WorkQueue.ForEach(Enumerable.Range(0, 8), 8, i =>
        {
            using var stream = connection.OpenRead($"{folder}/{i % 4}", default);
            Write(connection, $"{folder}/copy {i}", stream, files[$"{folder}/{i % 4}"].Length);
        }, default);
        for (int i = 0; i < 8; i++)
        {
            using var stream = connection.OpenRead($"{folder}/copy {i}", default);
            Assert.Equal(SHA256.HashData(files[$"{folder}/{i % 4}"]), SHA256.HashData(stream));
        }

        // Stopping in the middle leaves the connection in order.
        using var source = new CancellationTokenSource();
        using var stopped = connection.OpenRead($"{folder}/0", source.Token);
        source.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => stopped.CopyTo(Stream.Null));
        Assert.Equal(33, connection.List(folder, null, default).Count);
        WorkQueue.ForEach(connection.List(folder, null, default), 8, entry => connection.DeleteFile($"{folder}/{entry.Name}", default), default);
        connection.DeleteFolder(folder, default);
    }

    private static void CheckReplacing(ServerConnection connection, string root, ServerUnderTest server)
    {
        connection = ServerPool.Connect(connection.Address, true, default);
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherExecute;
        string path = ServerPath.Join(root, "file"), other = ServerPath.Join(root, "other");
        Write(connection, path, "old");
        Write(connection, other, "other");
        if (server.IsUnix && !OperatingSystem.IsWindows()) File.SetUnixFileMode(server.OnDisk + "/file", mode);
        Assert.ThrowsAny<IOException>(() => connection.Move(path, other, default));
        Assert.Equal(("old", "other"), (Read(connection, path), Read(connection, other)));

        string temporary = connection.GetTemporaryPath(path);
        connection.Create(temporary, new MemoryStream("newer"u8.ToArray()), 5, path, Date.AddDays(1), null, default);
        Assert.Equal(("old", 5), (Read(connection, path), connection.ReadDetails(temporary, false, default)?.Size));
        connection.Replace(temporary, path, default);
        Assert.Equal("newer", Read(connection, path));
        Assert.Equal(Date.AddDays(1), connection.ReadDetails(path, false, default)!.Value.ModifiedUtc);
        Assert.Equal(["file", "other"], connection.List(root, null, default).Select(entry => entry.Name).Order(StringComparer.Ordinal));
        if (server.IsUnix && !OperatingSystem.IsWindows()) Assert.Equal(mode, File.GetUnixFileMode(server.OnDisk + "/file"));

        // Giving up an unfinished file leaves nothing behind.
        temporary = connection.GetTemporaryPath(path);
        connection.Create(temporary, new MemoryStream(new byte[9_000_000]), 9_000_000, path, Date, null, default);
        connection.TryDeleteFile(temporary);
        Assert.Equal("newer", Read(connection, path));
        Assert.Equal(2, connection.List(root, null, default).Count);

        connection.Move(path, path + " renamed", default);
        Assert.Equal(("newer", Date.AddDays(1)), (Read(connection, path + " renamed"), connection.ReadDetails(path + " renamed", false, default)!.Value.ModifiedUtc));
        connection.CreateFolder(ServerPath.Join(root, "folder"), default);
        Write(connection, ServerPath.Join(root, "folder/a"), "in folder");
        connection.Move(ServerPath.Join(root, "folder"), ServerPath.Join(root, "new folder"), default);
        Assert.Equal("in folder", Read(connection, ServerPath.Join(root, "new folder/a")));
        Assert.Null(connection.ReadDetails(ServerPath.Join(root, "folder"), true, default));
        foreach (string name in new[] { "file renamed", "other", "new folder/a" }) connection.DeleteFile(ServerPath.Join(root, name), default);
        connection.DeleteFolder(ServerPath.Join(root, "new folder"), default);
        Assert.Empty(connection.List(root, null, default));
    }

    private void CheckDates(ServerConnection connection, ServerUnderTest server)
    {
        connection = ServerPool.Connect(connection.Address, true, default);
        string path = ServerPath.Join(server.Files.Path, "dated");
        Write(connection, path, "text");

        // Also after the program was started again.
        ServerPool.Disconnect(connection.Address);
        connection = ServerPool.Connect(connection.Address, true, default);
        Assert.Equal(Date, Assert.Single(connection.List(server.Files.Path, null, default)).Details.ModifiedUtc);
        Assert.Equal(Date, connection.ReadDetails(path, true, default)!.Value.ModifiedUtc);
        try
        {
            connection.SetModified(path, Date.AddYears(-1), default);
            Assert.Equal(Date.AddYears(-1), connection.ReadDetails(path, true, default)!.Value.ModifiedUtc);
        }
        catch (IOException e)
        {
            output.WriteLine(e.Message);
            Assert.Contains("change dates", e.Message);
            Assert.Equal(Date, connection.ReadDetails(path, true, default)!.Value.ModifiedUtc);
        }

        // Somebody else changes the file.
        if (server.OnDisk is { } folder)
        {
            File.WriteAllText(folder + "/dated", "TEXT");
            File.SetLastWriteTimeUtc(folder + "/dated", Date.AddYears(2));
            Assert.Equal(Date.AddYears(2), connection.ReadDetails(path, true, default)!.Value.ModifiedUtc);
        }

        connection.DeleteFile(path, default);
    }

    private static void CheckMissing(ServerConnection connection, string root)
    {
        connection = ServerPool.Connect(connection.Address, true, default);
        string missing = ServerPath.Join(root, "missing");
        Assert.Null(connection.ReadDetails(missing, true, default));
        Assert.Null(connection.ReadDetails(missing + "/file", false, default));
        Assert.ThrowsAny<IOException>(() => connection.OpenRead(missing, default).Dispose());
        Assert.ThrowsAny<IOException>(() => connection.List(missing, null, default));
        Assert.ThrowsAny<IOException>(() => connection.DeleteFile(missing, default));
        Assert.ThrowsAny<IOException>(() => connection.Move(missing, missing + " 2", default));
        if (!IsStorage(connection.Address)) Assert.ThrowsAny<IOException>(() => Write(connection, missing + "/file", "text")); // A storage has no real folders.
        Assert.Empty(connection.List(root, null, default));
    }

    private static void CheckLinks(ServerConnection connection, ServerUnderTest server)
    {
        connection = ServerPool.Connect(connection.Address, true, default);
        string root = server.Files.Path, folder = server.OnDisk!;
        Write(connection, ServerPath.Join(root, "real"), "text");
        connection.CreateFolder(ServerPath.Join(root, "folder"), default);
        Write(connection, ServerPath.Join(root, "folder/inside"), "inside");
        File.CreateSymbolicLink(folder + "/link", "real");
        File.CreateSymbolicLink(folder + "/way", "folder");
        File.CreateSymbolicLink(folder + "/lost", "nowhere");
        File.CreateSymbolicLink(folder + "/circle", ".");

        // ProFTPD does not tell about links that lead nowhere.
        var entries = connection.List(root, null, default).ToDictionary(entry => entry.Name);
        string[] lost = entries.ContainsKey("lost") || !server.IsProftpd ? ["lost"] : [];
        Assert.Equal(["circle", "folder", "link", .. lost, "real", "way"], entries.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["folder"], entries.Values.Where(entry => entry.IsFolder).Select(entry => entry.Name));
        Assert.Equal(["circle", "link", .. lost, "way"], entries.Values.Where(entry => entry.Details.IsLink).Select(entry => entry.Name).Order(StringComparer.Ordinal));
        Assert.True(connection.ReadDetails(ServerPath.Join(root, "link"), false, default)!.Value.IsLink);
        Assert.Equal((4, false), (connection.ReadDetails(ServerPath.Join(root, "link"), true, default)!.Value.Size, connection.ReadDetails(ServerPath.Join(root, "link"), true, default)!.Value.IsLink));
        Assert.True(connection.ReadDetails(ServerPath.Join(root, "way"), true, default)!.Value.IsFolder());
        Assert.Null(connection.ReadDetails(ServerPath.Join(root, "lost"), true, default));
        Assert.EndsWith("real", connection.GetLinkTarget(ServerPath.Join(root, "link"), default));
        Assert.EndsWith("/real", connection.GetRealPath(ServerPath.Join(root, "link"), default));
        foreach (string name in new[] { "link", "way", "lost", "circle", "folder/inside", "real" }) connection.DeleteFile(ServerPath.Join(root, name), default);
        Assert.Equal(["folder"], connection.List(root, null, default).Select(entry => entry.Name));
        connection.DeleteFolder(ServerPath.Join(root, "folder"), default);
    }

    private static void Write(ServerConnection connection, string path, string text) => Write(connection, path, new MemoryStream(Encoding.UTF8.GetBytes(text)), Encoding.UTF8.GetByteCount(text));

    /// <summary>Writes a new file like the rest of the program does.</summary>
    private static void Write(ServerConnection connection, string path, Stream contents, long length, Action<long>? written = null)
    {
        string temporary = connection.GetTemporaryPath(path);
        connection.Create(temporary, contents, length, null, Date, written, default);
        Assert.Equal(length, connection.ReadDetails(temporary, false, default)?.Size);
        connection.Move(temporary, path, default);
    }

    private static bool IsStorage(ServerAddress address) => address.Protocol is ServerProtocol.S3 or ServerProtocol.S3Http;

    private static string Read(ServerConnection connection, string path)
    {
        using var reader = new StreamReader(connection.OpenRead(path, default));
        return reader.ReadToEnd();
    }
}
