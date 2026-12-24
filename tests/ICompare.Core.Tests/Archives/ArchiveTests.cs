using System.Text;
using ICompare.Core.Archives;
using ICompare.Core.Text;
using SharpCompress.Compressors.ZStandard;

namespace ICompare.Core.Tests.Archives;

public sealed class ArchiveTests : IDisposable
{
    private static readonly DateTime Noon = new DateTime(2026, 5, 1, 12, 0, 1, DateTimeKind.Utc).AddTicks(1234567);

    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-archives").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    public static string GetFile(string name) => Path.Combine(AppContext.BaseDirectory, "Archives", "Files", name);

    private Archive Open(byte[] bytes)
    {
        string path = Path.Combine(_folder, $"{Guid.NewGuid():N}.zip");
        File.WriteAllBytes(path, bytes);
        return Archive.Open(path);
    }

    private static string Read(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string Read(Archive archive, string path)
    {
        using var stream = archive.OpenRead(Find(archive, path));
        return Read(stream);
    }

    private static ArchiveNode Find(Archive archive, string path) => path.Split('/').Aggregate(archive.Root, (node, name) => node.Find(name)!);

    private static IEnumerable<(string Path, ArchiveNode Node)> List(ArchiveNode folder, string path = "") => folder.Children.SelectMany(child =>
        List(child, $"{path}{child.Name}/").Prepend((path + child.Name + (child.IsFolder ? "/" : ""), child)));

    private static string Repeat(string line, int count) => string.Concat(Enumerable.Repeat(line, count));

    [Theory]
    [InlineData("solid.7z")]
    [InlineData("separate.7z")]
    [InlineData("ppmd.7z")]
    [InlineData("bcj2.7z")]
    [InlineData("Copy.zip")]
    [InlineData("Deflate.zip")]
    [InlineData("Deflate64.zip")]
    [InlineData("BZip2.zip")]
    [InlineData("LZMA.zip")]
    [InlineData("PPMd.zip")]
    public void ReadsArchivesOfManyKinds(string name)
    {
        var archive = Archive.Open(GetFile(name));

        Assert.True(ArchivePath.IsArchive(GetFile(name)));
        Assert.Equal(
            ["docs/", "docs/page1.txt", "docs/page2.txt", "docs/page3.txt", "docs/ünïcödé.txt", "empty/", "empty.txt", "program.bin"],
            List(archive.Root).Select(item => item.Path));
        var files = List(archive.Root).Where(item => !item.Node.IsFolder).ToDictionary(item => item.Node, item => item.Path);
        var expected = new Dictionary<string, string>
        {
            ["docs/page1.txt"] = Repeat("This is page 1.\n", 40),
            ["docs/page2.txt"] = Repeat("This is page 2.\n", 40),
            ["docs/page3.txt"] = Repeat("This is page 3.\n", 40),
            ["docs/ünïcödé.txt"] = Repeat("Names\n", 20),
            ["empty.txt"] = "",
        };

        // One by one, and all in one go.
        foreach (var (path, text) in expected) Assert.Equal(text, Read(archive, path));
        var all = new Dictionary<string, byte[]>();
        archive.ReadEach(files.Keys, (file, stream) =>
        {
            var content = new MemoryStream();
            stream.CopyTo(content);
            all.Add(files[file], content.ToArray());
        }, default);
        foreach (var (path, text) in expected) Assert.Equal(text, Encoding.UTF8.GetString(all[path]));
        Assert.Equal(Repeat("\u00E8\x10\0\0\0\u00E9\x20\0\0\0code", 40), Encoding.Latin1.GetString(all["program.bin"]));

        Assert.All(files.Keys, file => Assert.Equal(Noon, file.Details.ModifiedUtc));
        Assert.All(files.Keys, file => Assert.Equal(all[files[file]].Length, file.Details.Size));
        Assert.All(files.Keys, file => Assert.Equal(System.IO.Hashing.Crc32.HashToUInt32(all[files[file]]), file.Details.Checksum));
    }

    [Fact]
    public void ReadsZstandardInZip()
    {
        var packed = new MemoryStream();
        using (var compressor = new CompressionStream(packed, leaveOpen: true)) compressor.Write(Encoding.UTF8.GetBytes(Repeat("zstd ", 100)));

        var archive = Open(new ZipWriter().Add("a.txt", Repeat("zstd ", 100), method: 93, packed: packed.ToArray()).Build());

        Assert.Equal(Repeat("zstd ", 100), Read(archive, "a.txt"));
    }

    [Theory]
    [InlineData("locked.7z")]
    [InlineData("locked.zip")]
    [InlineData("aes.zip")]
    public void ListsProtectedArchivesButDoesNotReadThem(string name)
    {
        var archive = Archive.Open(GetFile(name));

        var page = Find(archive, "docs/page1.txt");
        Assert.Equal(640, page.Details.Size);
        Assert.Contains("password", Assert.Throws<IOException>(() => Read(archive, "docs/page1.txt")).Message);
        archive.ReadEach([page], (_, stream) => Assert.Contains("password", Assert.Throws<IOException>(() => Read(stream)).Message), default);
    }

    [Fact]
    public void ExplainsWhyAnArchiveCannotBeOpened()
    {
        string text = Path.Combine(_folder, "notes.zip");
        File.WriteAllText(text, "This is not an archive.");
        string cut = Path.Combine(_folder, "cut.zip");
        File.WriteAllBytes(cut, File.ReadAllBytes(GetFile("Deflate.zip"))[..500]);

        Assert.Equal("hidden.7z is protected with a password.", Assert.Throws<NotSupportedException>(() => Archive.Open(GetFile("hidden.7z"))).Message);
        Assert.Equal("notes.zip is not a ZIP or 7z archive.", Assert.Throws<NotSupportedException>(() => Archive.Open(text)).Message);
        Assert.Equal("cut.zip cannot be opened. The archive is damaged.", Assert.Throws<NotSupportedException>(() => Archive.Open(cut)).Message);
        Assert.False(ArchivePath.IsArchive(text));
        var unknown = Archive.Open(GetFile("unknown.7z"));
        Assert.Contains("packed in a way", Assert.Throws<IOException>(() => Read(unknown, "docs/page1.txt")).Message);
    }

    [Fact]
    public void FindsNamesInAnyEncoding()
    {
        const ushort noFlags = 0;
        byte[] old = [(byte)'M', 0x81, (byte)'l', (byte)'l'];
        var archive = Open(new ZipWriter()
            .Add("grün")
            .Add("weiß", flags: noFlags)
            .Add("", flags: noFlags, rawName: old)
            .Add("", flags: noFlags, rawName: "x??"u8.ToArray(), extra: ZipWriter.Field(0x7075, [1, .. BitConverter.GetBytes(System.IO.Hashing.Crc32.HashToUInt32("x??"u8)), .. "x漢字"u8]))
            .Add("", flags: noFlags, rawName: "y"u8.ToArray(), extra: ZipWriter.Field(0x7075, [1, 1, 2, 3, 4, .. "wrong"u8]))
            .Build());

        Assert.Equal(["grün", "Müll", "weiß", "x漢字", "y"], archive.Root.Children.Select(child => child.Name).Order(StringComparer.InvariantCultureIgnoreCase));
    }

    [Fact]
    public void BuildsFoldersFromPathsInAnyForm()
    {
        var archive = Open(new ZipWriter()
            .Add("b/c/deep.txt", "deep")
            .Add("a.txt", "old")
            .Add(@"b\windows.txt", "backslash")
            .Add("./b//./dots.txt", "dots")
            .Add("/root.txt", "slash")
            .Add("b/", extra: ZipWriter.Field(0x5455, [1, .. BitConverter.GetBytes(1_777_000_000)]))
            .Add("a.txt", "new")
            .Add("A.txt", "other case")
            .Add("./")
            .Build());

        Assert.Equal(["b/", "b/c/", "b/c/deep.txt", "b/dots.txt", "b/windows.txt", "A.txt", "a.txt", "root.txt"], List(archive.Root).Select(item => item.Path));
        Assert.Equal("new", Read(archive, "a.txt"));
        Assert.Equal("other case", Read(archive, "A.txt"));
        Assert.Equal("dots", Read(archive, "B/DOTS.TXT"));
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(1_777_000_000), Find(archive, "b").Details.ModifiedUtc);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData(@"docs\..\..\evil.txt")]
    [InlineData("..")]
    [InlineData("a\0b")]
    public void NeverFollowsPathsOutOfTheArchive(string path)
    {
        var archive = Open(new ZipWriter().Add(path, "evil").Add("../folder/").Add("good.txt", "good").Build());

        Assert.Equal(2, archive.Root.Children.Count);
        var evil = archive.Root.Children.Single(child => child.Name != "good.txt");
        Assert.Equal(-1, evil.Name.IndexOfAny(['/', '\\', '\0']));
        Assert.Contains("unsafe", evil.Problem);
        Assert.Throws<IOException>(() => archive.OpenRead(evil));
        Assert.Equal("good", Read(archive, "good.txt"));
    }

    [Fact]
    public void SurvivesVeryDeepFolders()
    {
        var archive = Open(new ZipWriter().Add(Repeat("a/", 20_000) + "b", "deep").Add(Repeat("a/", 100) + "b", "fine").Build());

        Assert.Equal(2, archive.Root.Children.Count);
        Assert.NotNull(archive.Root.Children[1].Problem);
        Assert.Equal("fine", Read(archive, Repeat("a/", 100) + "b"));
    }

    [Fact]
    public void UsesTheMostExactDate()
    {
        var exact = Noon.AddTicks(3);
        byte[] windows = ZipWriter.Field(0x000A, [0, 0, 0, 0, 1, 0, 24, 0, .. BitConverter.GetBytes(exact.ToFileTimeUtc()), .. new byte[16]]);
        byte[] unix = ZipWriter.Field(0x5455, [1, .. BitConverter.GetBytes((int)(Noon - DateTime.UnixEpoch).TotalSeconds + 60)]);
        var archive = Open(new ZipWriter()
            .Add("both", extra: [.. unix, .. windows])
            .Add("unix", extra: unix)
            .Add("old", time: 13 << 11 | 30 << 5 | 7)
            .Add("none", date: 0)
            .Add("rubbish", extra: [1, 2, 200, 200, 5])
            .Build());

        Assert.Equal(exact, Find(archive, "both").Details.ModifiedUtc);
        Assert.Equal(new DateTime(2026, 5, 1, 12, 1, 1, DateTimeKind.Utc), Find(archive, "unix").Details.ModifiedUtc);
        Assert.Equal(new DateTime(2026, 1, 1, 13, 30, 14, DateTimeKind.Local).ToUniversalTime(), Find(archive, "old").Details.ModifiedUtc);
        Assert.Equal(new DateTime(1980, 1, 1), Find(archive, "none").Details.ModifiedUtc);
        Assert.Equal(new DateTime(2026, 1, 1).ToUniversalTime(), Find(archive, "rubbish").Details.ModifiedUtc);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1000)]
    [InlineData(true, 1000)]
    public void FindsTheDirectoryOfLargeAndMovedArchives(bool isLarge, int prefix)
    {
        var archive = Open(new ZipWriter { IsLarge = isLarge }.Add("a.txt", "first").Add("b.txt", "second").Build("A comment with PK\x05\x06 in it, and more", prefix));

        Assert.Equal("first", Read(archive, "a.txt"));
        Assert.Equal("second", Read(archive, "b.txt"));
    }

    [Fact]
    public void ReadsMoreFilesThanTheFormatCanCount()
    {
        var writer = new ZipWriter();
        for (int i = 0; i < 70_000; i++) writer.Add($"{i % 7}/{i}");

        var archive = Open(writer.Build());

        Assert.Equal(7, archive.Root.Children.Count);
        Assert.Equal(70_000, archive.Root.Children.Sum(folder => folder.Children.Count));
    }

    [Fact]
    public void RecognizesLinks()
    {
        var archive = Archive.Open(GetFile("link.zip"));

        Assert.True(Find(archive, "link").Details.IsLink);
        Assert.Equal("docs/page1.txt", Read(archive, "link"));
        Assert.False(Find(archive, "later.txt").Details.IsLink);
    }

    [Fact]
    public void NoticesDamagedContents()
    {
        var archive = Open(new ZipWriter()
            .Add("wrong", "text", checksum: 1)
            .Add("too long", "text", size: 3)
            .Add("too short", "text", size: 5)
            .Add("not deflated", "text", method: 8)
            .Add("unknown", "text", method: 7)
            .Add("good", "text")
            .Build());

        foreach (string name in new[] { "wrong", "too long", "too short", "not deflated" })
        {
            Assert.Equal("The archive is damaged.", Assert.Throws<IOException>(() => Read(archive, name)).Message);
        }

        Assert.Contains("packed in a way", Assert.Throws<IOException>(() => Read(archive, "unknown")).Message);
        int good = 0;
        archive.ReadEach(archive.Root.Children, (_, stream) =>
        {
            try
            {
                if (Read(stream) == "text") good++;
            }
            catch (IOException)
            {
                // All but one.
            }
        }, default);
        Assert.Equal(1, good);
    }

    [Fact]
    public void ReadsTheRestOfA7zArchiveAfterADamagedBlock()
    {
        byte[] bytes = File.ReadAllBytes(GetFile("blocks.7z"));
        bytes[60] ^= 0x55; // In the first block.
        var archive = Open(bytes);

        var results = new Dictionary<string, string>();
        archive.ReadEach(List(archive.Root).Select(item => item.Node).Where(node => !node.IsFolder), (file, stream) =>
        {
            try
            {
                results[file.Name] = Read(stream);
            }
            catch (IOException e)
            {
                results[file.Name] = e.Message;
            }
        }, default);

        Assert.Equal("Added later\n", results["later.txt"]);
        Assert.Equal("", results["empty.txt"]);
        Assert.Equal("The archive is damaged.", results["page3.txt"]);
    }

    [Fact]
    public void ReadsSomeFilesOfABlockOnlyInPart()
    {
        var archive = Archive.Open(GetFile("blocks.7z"));
        var files = new[] { "later.txt", "program.bin", "docs/page2.txt", "docs/ünïcödé.txt" }.Select(path => Find(archive, path)).ToArray();

        var starts = new Dictionary<string, string>();
        archive.ReadEach(files, (file, stream) =>
        {
            var start = new byte[4];
            stream.ReadExactly(start);
            starts[file.Name] = Encoding.Latin1.GetString(start);
        }, default);

        Assert.Equal(("Adde", "This", "Name"), (starts["later.txt"], starts["page2.txt"], starts["ünïcödé.txt"]));
        Assert.Equal("\u00E8\x10\0\0", starts["program.bin"]);
    }

    [Theory]
    [InlineData("solid.7z")]
    [InlineData("Deflate.zip")]
    public void RefusesToReadAnArchiveThatWasReplaced(string name)
    {
        string path = Path.Combine(_folder, name);
        File.Copy(GetFile(name), path);
        var archive = Archive.Open(path);
        File.WriteAllBytes(path, new ZipWriter().Add("other").Build());

        Assert.Contains("changed by another program", Assert.Throws<SourceChangedException>(() => Read(archive, "docs/page1.txt")).Message);
    }

    /// <summary>Archives come from strangers. Whatever is in them, only errors with a message may come out.</summary>
    [Fact]
    public void SurvivesRandomDamage()
    {
        var random = new Random(5);
        string[] names = ["solid.7z", "bcj2.7z", "ppmd.7z", "Deflate.zip", "Deflate64.zip", "BZip2.zip", "LZMA.zip", "PPMd.zip"];
        string path = Path.Combine(_folder, "damaged");
        for (int round = 0; round < 400; round++)
        {
            byte[] bytes = File.ReadAllBytes(GetFile(names[round % names.Length]));
            for (int i = random.Next(1, 5); i > 0; i--) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            File.WriteAllBytes(path, bytes);
            try
            {
                var archive = Archive.Open(path);
                archive.ReadEach(List(archive.Root).Select(item => item.Node).Where(node => !node.IsFolder), (_, stream) =>
                {
                    try
                    {
                        stream.CopyTo(Stream.Null);
                    }
                    catch (IOException)
                    {
                        // As it should be.
                    }
                }, default);
            }
            catch (Exception e) when (e is NotSupportedException or IOException)
            {
                // As it should be.
            }
        }
    }
}
