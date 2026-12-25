using ICompare.Core.Folders;
using ICompare.Core.Settings;

namespace ICompare.Core.Tests.Folders;

/// <summary>What the list shows next to the names, above all the versions of programs and libraries.</summary>
public sealed class FolderColumnTests : IDisposable
{
    private readonly TestFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private string WriteLibrary(CompareSide side, string name, string version, string? product = null, string description = "", string company = "") =>
        FakeProgram.Write(Path.Combine(_folders.GetRoot(side), name), version, product, description, company);

    /// <summary>Waits until everything is read that was asked for.</summary>
    private static async Task<FileVersion> ReadAsync(FileVersions versions, FolderItem item, CompareSide side)
    {
        var limit = DateTime.UtcNow.AddSeconds(20);
        FileVersion? version;
        while ((version = versions.Get(item, side)) is null || versions.IsReading)
        {
            Assert.True(DateTime.UtcNow < limit, "The version was not read in time.");
            await Task.Delay(5);
        }

        return version;
    }

    private static string Show(FolderBrowser browser) => string.Join(' ', browser.Rows.Select(row => row.Item.Name));

    private static async Task<string> SortAsync(FolderBrowser browser, FolderColumn column, CompareSide side)
    {
        browser.SortBy(column, side);
        var limit = DateTime.UtcNow.AddSeconds(20);
        while (browser.Versions.IsReading)
        {
            Assert.True(DateTime.UtcNow < limit, "The versions were not read in time.");
            await Task.Delay(5);
        }

        // Without a window, the last message can still be on its way on another thread.
        await Task.Delay(50);
        return Show(browser);
    }

    [Fact]
    public async Task Programs_and_libraries_have_a_version()
    {
        WriteLibrary(CompareSide.Left, "Shop.dll", "2.10.3.0", "2.10.3-beta+5f2c", "Orders and prices  ", "Shop\r\nLtd");
        WriteLibrary(CompareSide.Right, "Shop.dll", "2.9.0.7");
        _folders.WriteBoth("broken.dll", "This is not a library");
        _folders.WriteBoth("notes.txt", "1.0");
        _folders.WriteBoth("folder.dll/notes.txt", "1.0");
        File.Copy(Path.Combine(_folders.Left, "Shop.dll"), Path.Combine(_folders.Left, "Shop.bin"));
        var session = await _folders.Open();
        var versions = new FolderBrowser(session).Versions;
        var library = TestFolders.Find(session, "Shop.dll");

        // The first question starts reading, and the answer comes later.
        int messages = 0;
        versions.Changed += (_, _) => Interlocked.Increment(ref messages);
        Assert.Null(versions.Get(library, CompareSide.Left));
        Assert.Equal(new FileVersion("2.10.3.0", "2.10.3-beta+5f2c", "Orders and prices", "Shop  Ltd"), await ReadAsync(versions, library, CompareSide.Left));
        Assert.Equal(new FileVersion("2.9.0.7", "2.9.0.7", "", ""), await ReadAsync(versions, library, CompareSide.Right));
        Assert.True(messages > 0);

        // Nobody has to wait for files that cannot have one.
        Assert.Equal(FileVersion.None, versions.Get(TestFolders.Find(session, "notes.txt"), CompareSide.Left));
        Assert.Equal(FileVersion.None, versions.Get(TestFolders.Find(session, "folder.dll"), CompareSide.Left));
        Assert.Equal(FileVersion.None, versions.Get(TestFolders.Find(session, "Shop.bin"), CompareSide.Left));
        Assert.Equal(FileVersion.None, versions.Get(TestFolders.Find(session, "Shop.bin"), CompareSide.Right));
        Assert.Equal(FileVersion.None, await ReadAsync(versions, TestFolders.Find(session, "broken.dll"), CompareSide.Left));
    }

    [Fact]
    public async Task A_file_that_was_replaced_is_read_again()
    {
        WriteLibrary(CompareSide.Left, "Shop.dll", "2.0.0.0");
        File.SetLastWriteTimeUtc(WriteLibrary(CompareSide.Right, "Shop.dll", "1.0.0.0"), TestFolders.Noon);
        var session = await _folders.Open();
        var browser = new FolderBrowser(session);
        var library = TestFolders.Find(session, "Shop.dll");
        Assert.Equal("1.0.0.0", (await ReadAsync(browser.Versions, library, CompareSide.Right)).Version);
        await session.RunAsync(FolderPlan.Copy([library], CompareSide.Right), _folders);
        Assert.Equal("2.0.0.0", (await ReadAsync(browser.Versions, library, CompareSide.Right)).Version);

        // Nothing is read for a list that is not there any more.
        WriteLibrary(CompareSide.Right, "Shop.dll", "3.0.0.0");
        await session.RefreshAsync([library]);
        browser.Versions.Stop();
        Assert.Null(browser.Versions.Get(library, CompareSide.Right));
        Assert.False(browser.Versions.IsReading);
    }

    [Fact]
    public async Task Archives_and_files_in_the_cloud_are_not_opened_for_it()
    {
        WriteLibrary(CompareSide.Left, "Shop.dll", "2.0.0.0");
        string archive = Path.Combine(_folders.Outside, "shop.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(_folders.Left, archive);
        var session = await FolderCompareSession.OpenAsync(archive, _folders.Left, FolderCompareOptions.Default);
        var library = TestFolders.Find(session, "Shop.dll");
        var versions = new FolderBrowser(session).Versions;
        Assert.Equal(FileVersion.None, await ReadAsync(versions, library, CompareSide.Left));
        Assert.Equal("2.0.0.0", (await ReadAsync(versions, library, CompareSide.Right)).Version);
        Assert.False(library.Left.HasCreated);
        Assert.True(library.Right.HasCreated);

        Assert.True(FileVersion.IsPossible("Shop.DLL", new FileDetails(1, 1, FileAttributes.Archive | FileAttributes.ReparsePoint)));
        Assert.False(FileVersion.IsPossible("Shop.dll", new FileDetails(1, 1, (FileAttributes)0x400000)));
        Assert.False(FileVersion.IsPossible("Shop.dll", new FileDetails(1, 1, FileAttributes.Normal, IsLink: true)));
    }

    [Fact]
    public async Task Rows_can_be_in_the_order_of_every_column()
    {
        WriteLibrary(CompareSide.Left, "a.dll", "1.10.0.0", "1.10", "Prices", "Beta");
        WriteLibrary(CompareSide.Left, "b.exe", "1.9.0.0", "3.0", "Orders", "alpha");
        File.SetLastWriteTimeUtc(WriteLibrary(CompareSide.Right, "b.exe", "2.0.0.0", "1.0", "Orders", "Zeta"), TestFolders.Noon);
        WriteLibrary(CompareSide.Right, "c.dll", "1.9.5.0", "2.0", "Stock", "Gamma");
        _folders.WriteBoth("d.txt", "1");
        _folders.WriteBoth("src/1.txt", "1");
        var browser = new FolderBrowser(await _folders.Open());

        // The newest version comes first, and no version comes last. A file that is not there goes where the other one would be.
        Assert.Equal("src a.dll c.dll b.exe d.txt", await SortAsync(browser, FolderColumn.Version, CompareSide.Left));
        Assert.True(browser.Sort.IsDescending);
        Assert.Equal("src d.txt b.exe c.dll a.dll", await SortAsync(browser, FolderColumn.Version, CompareSide.Left));
        Assert.Equal("src b.exe a.dll c.dll d.txt", await SortAsync(browser, FolderColumn.Version, CompareSide.Right));
        Assert.Equal("src b.exe c.dll a.dll d.txt", await SortAsync(browser, FolderColumn.ProductVersion, CompareSide.Left));

        // Texts start with A.
        Assert.Equal("src d.txt b.exe a.dll c.dll", await SortAsync(browser, FolderColumn.Description, CompareSide.Left));
        Assert.Equal("src d.txt b.exe a.dll c.dll", await SortAsync(browser, FolderColumn.Company, CompareSide.Left));
        Assert.Equal("src c.dll b.exe a.dll d.txt".Split(' ').Order(), (await SortAsync(browser, FolderColumn.Attributes, CompareSide.Left)).Split(' ').Order());
        Assert.Equal("src a.dll c.dll b.exe d.txt", await SortAsync(browser, FolderColumn.Extension, CompareSide.Left));
        Assert.Equal("src d.txt b.exe a.dll c.dll", await SortAsync(browser, FolderColumn.Extension, CompareSide.Left));
        Assert.False((await SortAsync(browser, FolderColumn.Created, CompareSide.Left)).Length == 0);

        // The rows go to their places again after a change.
        Assert.Equal("src a.dll c.dll b.exe d.txt", await SortAsync(browser, FolderColumn.Version, CompareSide.Left));
        await browser.Session.RunAsync(FolderPlan.Copy([TestFolders.Find(browser.Session, "b.exe")], CompareSide.Left), _folders);
        for (int i = 0; i < 400 && !Show(browser).StartsWith("src b.exe", StringComparison.Ordinal); i++) await Task.Delay(10);
        Assert.Equal("src b.exe a.dll c.dll d.txt", Show(browser));
        Assert.Equal(["src", "1.txt", "b.exe", "a.dll", "c.dll", "d.txt"], FolderBrowser.List(browser.Session, ItemFilter.All, browser.Sort, browser.Versions).Select(row => row.Item.Name));
    }

    [Theory]
    [InlineData("1.10", "1.9", 1)]
    [InlineData("1.2.0", "1.2", 0)]
    [InlineData("2.0-beta", "2.0", -1)]
    [InlineData("2.0-beta.2", "2.0-beta.1", 1)]
    [InlineData("2.0 SP1", "2.0", 1)]
    [InlineData("2.0+5f2c", "2.0+88aa", 0)]
    [InlineData("10.0.1", "9.9.9.9", 1)]
    [InlineData("", "0.0.0.1", -1)]
    [InlineData("", "", 0)]
    [InlineData("final", "beta", 1)]
    [InlineData("1.0", "beta", 1)]
    [InlineData("1..5", "1.5", -1)]
    [InlineData("99999999999999999999999999", "1", 1)]
    public void Versions_are_compared_number_by_number(string left, string right, int expected)
    {
        Assert.Equal(expected, Math.Sign(FileVersion.Compare(left, right)));
        Assert.Equal(-expected, Math.Sign(FileVersion.Compare(right, left)));
    }

    [Fact]
    public void Attributes_are_shown_as_letters()
    {
        Assert.Equal("RHSA", FolderColumns.Describe(FileAttributes.Archive | FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReadOnly | FileAttributes.Directory));
        Assert.Equal("", FolderColumns.Describe(FileAttributes.Normal));
    }

    [Fact]
    public void The_choice_of_columns_is_remembered()
    {
        string path = Path.Combine(_folders.Outside, "settings.json");
        var file = new SettingsFile(path);
        Assert.Equal([FolderColumn.Size, FolderColumn.Modified, FolderColumn.Version], file.Read().FolderColumns);
        file.Change(settings => settings with { FolderColumns = [FolderColumn.Company, FolderColumn.Name, FolderColumn.Size, FolderColumn.Company] });
        Assert.Contains("\"company\"", File.ReadAllText(path));
        Assert.Equal([FolderColumn.Size, FolderColumn.Company], new SettingsFile(path).Read().FolderColumns);

        // It is possible to see nothing but names.
        file.Change(settings => settings with { FolderColumns = [] });
        Assert.Empty(new SettingsFile(path).Read().FolderColumns);
        File.WriteAllText(path, "{ \"folderColumns\": null }");
        Assert.Equal(FolderColumns.Usual, file.Read().FolderColumns);
    }
}
