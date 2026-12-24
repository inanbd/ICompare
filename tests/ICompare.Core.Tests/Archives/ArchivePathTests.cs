using ICompare.Core.Archives;
using ICompare.Core.Binary;
using ICompare.Core.Diff;
using ICompare.Core.Tables;
using ICompare.Core.Tests.Tables;
using ICompare.Core.Text;

namespace ICompare.Core.Tests.Archives;

public sealed class ArchivePathTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-paths").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string In(string archive, string path) => Path.Combine([ArchiveTests.GetFile(archive), .. path.Split('/')]);

    private string Write(string name, ZipWriter archive)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, archive.Build());
        return path;
    }

    [Fact]
    public void TellsWhatAPathLeadsTo()
    {
        string archive = ArchiveTests.GetFile("solid.7z"), page = In("solid.7z", "docs/page1.txt"), docs = In("solid.7z", "docs");

        Assert.Equal((true, false, false), (ArchivePath.IsFile(archive), ArchivePath.IsFolder(archive), ArchivePath.IsInside(archive)));
        Assert.Equal((true, false, true), (ArchivePath.IsFile(page), ArchivePath.IsFolder(page), ArchivePath.IsInside(page)));
        Assert.Equal((false, true, true), (ArchivePath.IsFile(docs), ArchivePath.IsFolder(docs), ArchivePath.IsInside(docs)));
        Assert.Equal((archive, _folder), (ArchivePath.GetPathOnDisk(page), ArchivePath.GetPathOnDisk(_folder)));
        Assert.True(ArchivePath.IsFile(In("solid.7z", "DOCS/PAGE1.TXT")));
        foreach (string missing in new[] { In("solid.7z", "docs/none.txt"), In("solid.7z", "docs/page1.txt/none"), Path.Combine(_folder, "none", "a.txt"), "", "nul", "a\0b" })
        {
            Assert.False(ArchivePath.IsFile(missing) || ArchivePath.IsFolder(missing) || ArchivePath.IsArchive(missing), missing);
        }
    }

    [Theory]
    [InlineData("solid.7z")]
    [InlineData("Deflate.zip")]
    public async Task ComparesTextInArchivesWithoutChangingIt(string name)
    {
        string copy = Path.Combine(_folder, "page.txt");
        File.WriteAllText(copy, string.Concat(Enumerable.Repeat("This is page 1.\n", 39)) + "Changed.\n");

        using var session = await TextCompareSession.OpenAsync(In(name, "docs/page1.txt"), copy, CompareOptions.Default);

        Assert.Single(session.Diff.Hunks);
        Assert.Equal("Files in archives cannot be changed.", session.GetObstacle(CompareSide.Left));
        Assert.Null(session.GetObstacle(CompareSide.Right));
        Assert.Throws<InvalidOperationException>(() => { session.CopyAllHunks(CompareSide.Left); });
        Assert.False(session.IsChangedOnDisk(CompareSide.Left));
        session.CopyAllHunks(CompareSide.Right);
        await session.SaveAsync(CompareSide.Right);
        Assert.Equal(string.Concat(Enumerable.Repeat("This is page 1.\n", 40)), File.ReadAllText(copy));
        Assert.Throws<IOException>(() => { TextDocumentWriter.Save(session.GetDocument(CompareSide.Right), In(name, "docs/page1.txt")); });
    }

    [Fact]
    public async Task ComparesBytesAndTablesInArchives()
    {
        string table = Path.Combine(_folder, "a.xlsx");
        WorkbookWriter.Write(table, ("Sheet", "<row r=\"1\"><c r=\"A1\"><v>5</v></c></row>"));
        string packed = Write("tables.zip", new ZipWriter().Add("b.csv", "5\n"));

        using var bytes = await BinaryCompareSession.OpenAsync(In("solid.7z", "program.bin"), In("LZMA.zip", "program.bin"));
        Assert.Empty(bytes.Diff.Hunks);
        Assert.False(bytes.IsChangedOnDisk(CompareSide.Left));
        using var tables = await TableCompareSession.OpenAsync(table, Path.Combine(packed, "b.csv"));
        await tables.CompareAsync(new TableOptions { HasNames = false });
        Assert.Empty(tables.Diff.Hunks.Hunks);
        Assert.False(tables.IsChangedOnDisk(CompareSide.Right));
    }

    [Fact]
    public async Task NoticesANewVersionOfTheArchive()
    {
        string path = Write("a.zip", new ZipWriter().Add("a.txt", "old", date: 2 << 5 | 2));
        using var session = await TextCompareSession.OpenAsync(Path.Combine(path, "a.txt"), NoFile.Path, CompareOptions.Default);
        Assert.False(session.IsChangedOnDisk(CompareSide.Left));

        Write("a.zip", new ZipWriter().Add("b.txt", "other").Add("a.txt", "old", date: 2 << 5 | 2));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        Assert.False(session.IsChangedOnDisk(CompareSide.Left));

        Write("a.zip", new ZipWriter().Add("a.txt", "newer", date: 3 << 5 | 2));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
        Assert.True(session.IsChangedOnDisk(CompareSide.Left));

        File.Delete(path);
        Assert.True(session.IsChangedOnDisk(CompareSide.Left));
    }

    [Fact]
    public void ReadsLargeFilesInArchives()
    {
        string line = new('x', 1023), path = Path.Combine(_folder, "large.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("large.txt").Open());
            for (int i = 0; i < FileByteSource.MaxLoadedSize / 1024 + 10; i++) writer.Write(line + "\n");
        }

        using var bytes = new FileByteSource(Path.Combine(path, "large.txt"));

        Assert.Equal(FileByteSource.MaxLoadedSize + 10 * 1024, bytes.Length);
        Assert.True(bytes.IsIntact);
        Assert.Equal(bytes.Stamp, FileStamp.Read(bytes.Path));
        var end = new byte[3];
        bytes.Read(bytes.Length - 3, end);
        Assert.Equal("xx\n"u8.ToArray(), end);
    }

    [Fact]
    public void KeepsOnlySomeCopies()
    {
        var writer = new ZipWriter();
        for (int i = 0; i < 40; i++) writer.Add($"{i}.txt", $"Text {i}");
        string path = Write("many.zip", writer);

        for (int round = 0; round < 2; round++)
        {
            for (int i = 0; i < 40; i++)
            {
                using var reader = new StreamReader(new FileStream(ArchivePath.OpenFile(Path.Combine(path, $"{i}.txt")), FileAccess.Read));
                Assert.Equal($"Text {i}", reader.ReadToEnd());
            }
        }
    }

    [Theory]
    [InlineData("solid.7z", "Deflate.zip", FileKind.Archive)]
    [InlineData("solid.7z", "make.sh", FileKind.Binary)]
    [InlineData("solid.7z/docs/page1.txt", "make.sh", FileKind.Text)]
    [InlineData("solid.7z", "nul", FileKind.Archive)]
    [InlineData("solid.7z/program.bin", "Deflate.zip/program.bin", FileKind.Binary)]
    public void RecognizesWhatAFileIs(string left, string right, FileKind expected)
    {
        string Get(string path) => path == "nul" ? path : ArchiveTests.GetFile(Path.Combine(path.Split('/')));

        Assert.Equal(expected, FileKinds.Detect(Get(left), Get(right)));
    }

    [Fact]
    public async Task ExplainsWhyAFileCannotBeOpened()
    {
        var locked = await Assert.ThrowsAsync<IOException>(() => TextSource.OpenAsync(In("locked.7z", "docs/page1.txt")));
        var missing = await Assert.ThrowsAsync<FileNotFoundException>(() => TextSource.OpenAsync(In("solid.7z", "docs/none.txt")));
        var notInArchive = await Assert.ThrowsAsync<FileNotFoundException>(() => TextSource.OpenAsync(In("make.sh", "none.txt")));

        Assert.Equal("'page1.txt' cannot be opened. It is protected with a password.", locked.Message);
        Assert.Equal("'none.txt' was not found in solid.7z.", missing.Message);
        Assert.Equal("make.sh is not a ZIP or 7z archive.", notInArchive.Message);
    }
}
