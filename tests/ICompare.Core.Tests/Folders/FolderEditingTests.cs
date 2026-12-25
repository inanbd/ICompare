using ICompare.Core.Diff;
using ICompare.Core.Folders;
using ICompare.Core.Tests.Archives;
using ICompare.Core.Tidying;
using static ICompare.Core.Tests.Folders.TestFolders;

namespace ICompare.Core.Tests.Folders;

public sealed class FolderEditingTests : IDisposable
{
    private static readonly FolderCompareOptions Contents = new() { Mode = FolderCompareMode.Contents };

    private readonly TestFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    /// <summary>The tree in memory must look as if the folders had been compared again.</summary>
    private async Task AssertUpToDate(FolderCompareSession session) =>
        Assert.Equal(Describe(await _folders.Open(session.Options)), Describe(session));

    private string[] Names(CompareSide side) => [.. _folders.Read(side).Keys];

    [Theory]
    [InlineData(CompareSide.Left)]
    [InlineData(CompareSide.Right)]
    public async Task MovesRandomItemsLikeAModel(CompareSide target)
    {
        var source = target == CompareSide.Left ? CompareSide.Right : CompareSide.Left;
        for (int seed = 0; seed < 25; seed++)
        {
            using var folders = new TestFolders();
            var random = new Random(seed);
            FolderPlanTests.CreateRandomTrees(folders, random);
            var (from, to) = (folders.Read(source), folders.Read(target));
            var session = await folders.Open(Contents);
            var items = FolderCompareSession.EnumerateItems(session.Root).Where(item => item.Exists(source) && random.Next(4) == 0).ToList();
            items.RemoveAll(item => items.Any(other => IsInside(item, other)));
            foreach (string path in from.Keys.ToList())
            {
                if (!items.Exists(item => (path + "/").StartsWith(GetPath(item) + "/", StringComparison.Ordinal))) continue;
                to[path] = from[path];
                from.Remove(path);
                for (int slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1)) to.TryAdd(path[..slash], (null, default));
            }

            var plan = FolderPlan.Move(items, target);
            var result = await session.RunAsync(plan, folders);
            Assert.Empty(result.Problems);
            Assert.Equal((0, 0, plan.CopyCount), (result.Copied, result.Deleted, result.Moved));
            Assert.Equal(from, folders.Read(source));
            Assert.Equal(to, folders.Read(target));
            Assert.Equal(Describe(await folders.Open(Contents)), Describe(session));
            Assert.Empty(folders.Recycled);
        }

        static bool IsInside(FolderItem item, FolderItem other)
        {
            for (var folder = item.Parent; folder is not null; folder = folder.Parent) if (folder == other) return true;
            return false;
        }
    }

    private static string GetPath(FolderItem item) => item.Parent!.Parent is null ? item.Name : $"{GetPath(item.Parent)}/{item.Name}";

    [Fact]
    public async Task LeavesWhatCouldNotBeMoved()
    {
        _folders.Write(CompareSide.Left, "a/good.txt", "good");
        _folders.Write(CompareSide.Left, "a/changed.txt", "old");
        _folders.Write(CompareSide.Left, "a/deep/fine.txt", "fine");
        _folders.Write(CompareSide.Left, "b/hidden.tmp", "not compared");
        _folders.Write(CompareSide.Left, "b/seen.txt", "seen");
        _folders.WriteBoth("same.txt", "same");
        var session = await _folders.Open(new FolderCompareOptions { Filter = "-*.tmp" });
        _folders.Write(CompareSide.Left, "a/changed.txt", "newer", 5);
        var result = await session.RunAsync(FolderPlan.Move(session.Root.Children, CompareSide.Right), _folders);

        Assert.Equal((4, 0, 0), (result.Moved, result.Copied, result.Deleted));
        Assert.Equal([Path.Combine(_folders.Left, "b"), Path.Combine(_folders.Right, "a", "changed.txt")], result.Problems.Select(problem => problem.Path));
        Assert.Equal(["a", "a/changed.txt", "b", "b/hidden.tmp"], Names(CompareSide.Left));
        Assert.Equal(["a", "a/deep", "a/deep/fine.txt", "a/good.txt", "b", "b/seen.txt", "same.txt"], Names(CompareSide.Right));
        Assert.Equal(Noon, _folders.Read(CompareSide.Right)["a/good.txt"].Modified);
    }

    [Fact]
    public async Task MovesReadOnlyFilesAndReplacesOthers()
    {
        string source = _folders.Write(CompareSide.Left, "a.txt", "left");
        _folders.Write(CompareSide.Right, "a.txt", "right", 10);
        File.SetAttributes(source, FileAttributes.ReadOnly);
        var session = await _folders.Open();
        var plan = FolderPlan.Move(session.Root.Children, CompareSide.Right);
        Assert.Equal((1, 1), (plan.ReplaceCount, plan.ReplaceNewerCount));
        var result = await session.RunAsync(plan, _folders);
        Assert.Empty(result.Problems);
        Assert.Empty(Names(CompareSide.Left));
        Assert.Equal("left", _folders.Read(CompareSide.Right)["a.txt"].Text);
        Assert.Equal(ItemStatus.RightOnly, session.Root.Children.Single().Status);
    }

    [Fact]
    public async Task RenamesOnOneSide()
    {
        _folders.WriteBoth("sub/a.txt", "1");
        _folders.Write(CompareSide.Right, "sub/b.txt", "1");
        _folders.WriteBoth("sub/deep/x.txt", "x");
        var session = await _folders.Open();
        var (sub, a, b) = (Find(session, "sub"), Find(session, "sub/a.txt"), Find(session, "sub/b.txt"));

        // The renamed file belongs to another one now. Items that are still there stay the same.
        Assert.Same(b, await session.RenameAsync(a, CompareSide.Left, "b.txt"));
        Assert.Equal((ItemStatus.Same, ItemStatus.RightOnly), (b.Status, a.Status));
        Assert.Same(sub, Find(session, "sub"));
        await AssertUpToDate(session);

        // Its contents are read again, because both folders have only one side now.
        var deep = Find(session, "sub/deep");
        var renamed = await session.RenameAsync(deep, CompareSide.Right, "Deeper");
        Assert.Equal((null, "Deeper", ItemStatus.RightOnly), (renamed!.LeftName, renamed.RightName, renamed.Status));
        Assert.Equal("x.txt", Assert.Single(((FolderNode)renamed).Children).RightName);
        await AssertUpToDate(session);
        await session.RenameAsync(renamed, CompareSide.Right, "deep");
        Assert.Equal(ItemStatus.Same, Find(session, "sub/deep").Status);
        await session.RenameAsync(b, CompareSide.Left, "B.txt");
        Assert.Equal("B.txt", b.LeftName);
        await AssertUpToDate(session);

        foreach (string name in new[] { "", "..", "a/b", "deep" }.Concat(OperatingSystem.IsWindows() ? ["DEEP", "con", "a?"] : []))
        {
            await Assert.ThrowsAsync<IOException>(() => session.RenameAsync(b, CompareSide.Left, name));
        }

        File.Delete(Path.Combine(_folders.Left, "sub", "B.txt"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => session.RenameAsync(b, CompareSide.Left, "c.txt"));
    }

    [Fact]
    public async Task CreatesFolders()
    {
        _folders.Write(CompareSide.Right, "new/a.txt", "1");
        var session = await _folders.Open();
        var created = await session.CreateFolderAsync(session.Root, CompareSide.Left, "new");
        Assert.Equal(("new", "new", ItemStatus.Different), (created!.LeftName, created.RightName, created.Status));
        await session.CreateFolderAsync((FolderNode)created, CompareSide.Left, "inside");
        Assert.Equal(["new", "new/inside"], Names(CompareSide.Left));
        await AssertUpToDate(session);
        await Assert.ThrowsAsync<IOException>(() => session.CreateFolderAsync(session.Root, CompareSide.Left, "new"));

        // Folders without files are of no interest if only some files are.
        session = await _folders.Open(new FolderCompareOptions { Filter = "*.txt" });
        Assert.Null(await session.CreateFolderAsync(session.Root, CompareSide.Left, "empty"));
        Assert.True(Directory.Exists(Path.Combine(_folders.Left, "empty")));
    }

    [Fact]
    public async Task ChangesDates()
    {
        _folders.WriteBoth("a/same.txt", "1");
        _folders.Write(CompareSide.Left, "a/other.txt", "left", 5);
        _folders.Write(CompareSide.Right, "a/other.txt", "the right one");
        _folders.Write(CompareSide.Left, "a/only.txt", "1", 5);
        File.SetAttributes(Path.Combine(_folders.Left, "a", "same.txt"), FileAttributes.ReadOnly);
        var session = await _folders.Open();
        var items = FolderCompareSession.WithContents([Find(session, "a")]).ToList();
        Assert.Equal(4, items.Count);

        // With another date, files of the same size are read, and are still the same.
        Assert.Empty(await session.SetDatesAsync(items, CompareSide.Left, Noon.AddDays(-1)));
        Assert.All(_folders.Read(CompareSide.Left).Values.Where(file => file.Text is not null), file => Assert.Equal(Noon.AddDays(-1), file.Modified));
        Assert.Equal(Noon.AddDays(-1), Directory.GetLastWriteTimeUtc(Path.Combine(_folders.Left, "a")));
        Assert.True(File.GetAttributes(Path.Combine(_folders.Left, "a", "same.txt")).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal((ItemStatus.Same, ItemStatus.RightNewer), (Find(session, "a/same.txt").Status, Find(session, "a/other.txt").Status));
        await AssertUpToDate(session);

        Assert.Empty(await session.SetDatesAsync(items, CompareSide.Left, null));
        var left = _folders.Read(CompareSide.Left);
        Assert.Equal((Noon, Noon, Noon.AddDays(-1)), (left["a/same.txt"].Modified, left["a/other.txt"].Modified, left["a/only.txt"].Modified));
        Assert.Equal(ItemStatus.Different, Find(session, "a/other.txt").Status);

        File.Delete(Path.Combine(_folders.Left, "a", "only.txt"));
        Assert.Equal(Path.Combine(_folders.Left, "a", "only.txt"), Assert.Single(await session.SetDatesAsync(items, CompareSide.Left, Noon)).Path);
    }

    [Fact]
    public async Task ChangesAttributes()
    {
        string path = _folders.Write(CompareSide.Left, "a.txt", "1");
        _folders.Write(CompareSide.Right, "a.txt", "1");
        var session = await _folders.Open();
        Assert.True(session.HasAttributes(CompareSide.Left));
        Assert.Empty(await session.SetAttributesAsync(session.Root.Children, CompareSide.Left, FileAttributes.ReadOnly, 0));
        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly) && session.Root.Children[0].Left.Attributes.HasFlag(FileAttributes.ReadOnly));
        Assert.Empty(await session.SetAttributesAsync(session.Root.Children, CompareSide.Left, 0, FileAttributes.ReadOnly));
        Assert.False(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(ItemStatus.Same, session.Root.Children[0].Status);
    }

    [Fact]
    public async Task ReadsSelectedFilesWhateverTheirDateIs()
    {
        _folders.Write(CompareSide.Left, "a/1.txt", "one");
        _folders.Write(CompareSide.Right, "a/1.txt", "two");
        _folders.Write(CompareSide.Left, "2.txt", "one");
        _folders.Write(CompareSide.Right, "2.txt", "two");
        var session = await _folders.Open();
        Assert.Equal(2, session.Root.GetCount(ItemStatus.Same));
        Assert.Equal(new ContentSummary(0, 0, 1, 0), await session.CompareContentsAsync([Find(session, "a")], new ContentOptions()));
        Assert.Equal((ItemStatus.Different, ItemStatus.Same), (Find(session, "a/1.txt").Status, Find(session, "2.txt").Status));
        Assert.Equal((1, 1, 0), (session.Root.GetCount(ItemStatus.Same), session.Root.GetCount(ItemStatus.Different), session.Root.GetCount(ItemStatus.Pending)));
    }

    [Theory]
    [InlineData(ContentMethod.Bytes, false, "bytes.bin: different, case.txt: different, encoding.txt: different, endings.txt: different, same.txt: same, spaces.txt: different, words.txt: different", 1, 0)]
    [InlineData(ContentMethod.Checksum, false, "bytes.bin: different, case.txt: different, encoding.txt: different, endings.txt: different, same.txt: same, spaces.txt: different, words.txt: different", 1, 0)]
    [InlineData(ContentMethod.Text, false, "bytes.bin: different, case.txt: different, encoding.txt: same text, endings.txt: same text, same.txt: same, spaces.txt: different, words.txt: different", 1, 2)]
    [InlineData(ContentMethod.Text, true, "bytes.bin: different, case.txt: same text, encoding.txt: same text, endings.txt: same text, same.txt: same, spaces.txt: same text, words.txt: different", 1, 4)]
    public async Task ComparesContentsInTheChosenWay(ContentMethod method, bool ignores, string expected, int same, int sameText)
    {
        Write("bytes.bin", "\0\u0001\u0002\r\n", "\0\u0001\u0002\n");
        Write("case.txt", "Hello", "hello");
        Write("endings.txt", "one\r\ntwo\r\n", "one\ntwo\n");
        Write("same.txt", "same", "same");
        Write("spaces.txt", "a  b", "a b ");
        Write("words.txt", "one", "two");
        _folders.Write(CompareSide.Left, "encoding.txt", "Größe");
        File.WriteAllText(_folders.Write(CompareSide.Right, "encoding.txt", ""), "Größe", System.Text.Encoding.Unicode);
        _folders.Write(CompareSide.Left, "alone.txt", "1");

        var session = await _folders.Open();
        var options = new ContentOptions { Method = method, IgnoreCase = ignores, Whitespace = ignores ? WhitespaceMode.IgnoreAll : WhitespaceMode.Exact };
        var summary = await session.CompareContentsAsync(session.Root.Children, options);
        Assert.Equal(new ContentSummary(same, sameText, 7 - same - sameText, 0), summary);
        Assert.Equal(expected, string.Join(", ", session.Root.Children.Where(FolderCompareSession.HasContents).Select(Describe)));
        Assert.Equal(ItemStatus.LeftOnly, Find(session, "alone.txt").Status);

        // Another way to compare starts from the beginning.
        await session.CompareContentsAsync(session.Root.Children, new ContentOptions());
        Assert.DoesNotContain(session.Root.Children, item => item.IsSameText);

        void Write(string name, string left, string right)
        {
            _folders.Write(CompareSide.Left, name, left);
            _folders.Write(CompareSide.Right, name, right);
        }

        static string Describe(FolderItem item) => $"{item.Name}: {(item.IsSameText ? "same text" : item.Status == ItemStatus.Same ? "same" : "different")}";
    }

    [Theory]
    [InlineData(null, "broken.json: different, order.json: different, page.html: different, same.txt: same text, shop.css: different, words.xml: different")]
    [InlineData(false, "broken.json: different, order.json: different, page.html: same text, same.txt: same text, shop.css: same text, words.xml: different")]
    [InlineData(true, "broken.json: different, order.json: same text, page.html: same text, same.txt: same text, shop.css: same text, words.xml: different")]
    public async Task CanTidyUpContentsFirst(bool? sortsNames, string expected)
    {
        foreach (var (name, left, right) in new[]
        {
            ("broken.json", "{\"a\":1", "{ \"a\": 1"),
            ("order.json", "{\"a\":1,\"b\":2}", "{\n  \"b\": 2,\n  \"a\": 1\n}"),
            ("page.html", "<ul><li>a<li>b</ul>", "<ul>\n<li>a</li>\n<li>b</li>\n</ul>\n"),
            ("same.txt", "a\n", "a\r\n"),
            ("shop.css", "a{color:#FFF}", "a {\n  color: #fff;\n}\n"),
            ("words.xml", "<a>one</a>", "<a>\n  two\n</a>"),
        })
        {
            _folders.Write(CompareSide.Left, name, left);
            _folders.Write(CompareSide.Right, name, right);
        }

        var session = await _folders.Open();
        var options = new ContentOptions { Method = ContentMethod.Text, Tidy = sortsNames is null ? null : new TidyOptions(sortsNames.Value) };
        var summary = await session.CompareContentsAsync(session.Root.Children, options);
        Assert.Equal(0, summary.Unreadable);
        Assert.Equal(expected, string.Join(", ", session.Root.Children.Select(item => $"{item.Name}: {(item.IsSameText ? "same text" : "different")}")));
    }

    [Fact]
    public async Task LooksAtSelectedItemsAgain()
    {
        _folders.WriteBoth("a/deep/x.txt", "1");
        _folders.WriteBoth("a/y.txt", "1");
        _folders.WriteBoth("b/z.txt", "1");
        var session = await _folders.Open();
        var (a, x, b) = (Find(session, "a"), Find(session, "a/deep/x.txt"), Find(session, "b"));
        _folders.Write(CompareSide.Left, "a/deep/x.txt", "longer", 5);
        _folders.Write(CompareSide.Left, "a/deep/new.txt", "1");
        File.Delete(Path.Combine(_folders.Right, "a", "y.txt"));
        _folders.Write(CompareSide.Left, "b/z.txt", "longer", 5);
        _folders.Write(CompareSide.Left, "beside.txt", "1");
        await session.RescanAsync([a]);
        Assert.Equal((a, x), (Find(session, "a"), Find(session, "a/deep/x.txt")));
        Assert.Equal((ItemStatus.LeftNewer, ItemStatus.LeftOnly, ItemStatus.LeftOnly), (x.Status, Find(session, "a/deep/new.txt").Status, Find(session, "a/y.txt").Status));
        Assert.Equal((ItemStatus.Same, ItemStatus.LeftOnly), (b.Status, Find(session, "beside.txt").Status));
        await session.RescanAsync([b]);
        await AssertUpToDate(session);

        Directory.Delete(Path.Combine(_folders.Left, "a"), true);
        Directory.Delete(Path.Combine(_folders.Right, "a"), true);
        await session.RescanAsync([Find(session, "a/deep/x.txt"), a]);
        await session.RescanAsync([a]);
        Assert.Equal(["b", "beside.txt"], session.Root.Children.Select(child => child.Name));
    }

    [Fact]
    public async Task LeavesIgnoredItemsAlone()
    {
        _folders.Write(CompareSide.Left, "logs/1.log", "left");
        _folders.Write(CompareSide.Right, "logs/1.log", "right one");
        _folders.Write(CompareSide.Right, "old/keep.txt", "1");
        _folders.Write(CompareSide.Right, "old/drop.txt", "1");
        _folders.Write(CompareSide.Left, "a.txt", "left");
        _folders.Write(CompareSide.Right, "a.txt", "right");
        var session = await _folders.Open();
        var browser = new FolderBrowser(session) { Filter = ItemFilter.Differences };
        await session.SetIgnoredAsync([Find(session, "logs"), Find(session, "old/keep.txt")], true);
        Assert.Equal((ItemStatus.Ignored, ItemStatus.Ignored, ItemStatus.RightOnly), (Find(session, "logs").Status, Find(session, "logs/1.log").Status, Find(session, "old").Status));
        Assert.Equal((2, true, false), (session.Root.GetCount(ItemStatus.Ignored), Find(session, "logs/1.log").IsIgnored, Find(session, "old").IsIgnored));
        Assert.Equal(["old", "a.txt"], browser.Rows.Select(row => row.Item.Name));

        // They stay ignored when the folders are compared again.
        await AssertUpToDate(session);
        await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight), _folders);
        Assert.Equal(["a.txt", "logs", "logs/1.log", "old", "old/keep.txt"], Names(CompareSide.Right));
        Assert.Equal(("left", "right one"), (_folders.Read(CompareSide.Right)["a.txt"].Text, _folders.Read(CompareSide.Right)["logs/1.log"].Text));
        await AssertUpToDate(session);

        // Whoever copies them on purpose gets them.
        await session.RunAsync(FolderPlan.Copy([Find(session, "logs")], CompareSide.Right), _folders);
        Assert.Equal(("left", ItemStatus.Ignored), (_folders.Read(CompareSide.Right)["logs/1.log"].Text, Find(session, "logs/1.log").Status));
        await session.SetIgnoredAsync([Find(session, "logs"), Find(session, "old/keep.txt")], false);
        Assert.Equal((ItemStatus.Same, 0), (Find(session, "logs").Status, session.Root.GetCount(ItemStatus.Ignored)));
        Assert.Equal(FolderCompareOptions.Default.Filter, session.Options.Filter);
        await AssertUpToDate(session);
    }

    [Fact]
    public async Task AlignsItemsWithDifferentNames()
    {
        _folders.Write(CompareSide.Left, "sub/shop 1.0/a.txt", "1");
        _folders.Write(CompareSide.Right, "sub/shop 2.0/a.txt", "22", 5);
        _folders.Write(CompareSide.Right, "sub/z.txt", "1");
        var session = await _folders.Open();
        var (left, right) = (Find(session, "sub/shop 1.0"), Find(session, "sub/shop 2.0"));
        Assert.True(FolderCompareSession.CanAlign(left, right));
        Assert.False(FolderCompareSession.CanAlign(right, left) || FolderCompareSession.CanAlign(left, left) || FolderCompareSession.CanAlign(left, Find(session, "sub/z.txt")));
        await session.AlignAsync(left, right);
        var pair = (FolderNode)Find(session, "sub/shop 1.0");
        Assert.Equal(("shop 1.0", "shop 2.0", ItemStatus.Different, true), (pair.LeftName, pair.RightName, pair.Status, session.IsAligned(pair)));
        Assert.Equal(ItemStatus.RightNewer, pair.Children.Single().Status);
        Assert.Equal(["shop 1.0", "z.txt"], ((FolderNode)Find(session, "sub")).Children.Select(child => child.Name));
        await AssertUpToDate(session);

        // Copies keep the name of the other side.
        await session.RunAsync(FolderPlan.Copy([pair], CompareSide.Right), _folders);
        Assert.Equal(["sub", "sub/shop 2.0", "sub/shop 2.0/a.txt", "sub/z.txt"], Names(CompareSide.Right));
        Assert.Equal((ItemStatus.Same, "1"), (pair.Status, _folders.Read(CompareSide.Right)["sub/shop 2.0/a.txt"].Text));
        var swapped = await FolderCompareSession.OpenAsync(_folders.Right, _folders.Left, session.Options.Swap());
        Assert.Equal(("shop 2.0", "shop 1.0"), (Find(swapped, "sub/shop 2.0").LeftName, Find(swapped, "sub/shop 2.0").RightName));

        await session.SeparateAsync(pair);
        Assert.Equal(["shop 1.0", "shop 2.0", "z.txt"], ((FolderNode)Find(session, "sub")).Children.Select(child => child.Name));
        await AssertUpToDate(session);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopiesOrMovesToAnyFolder(bool isMove)
    {
        _folders.Write(CompareSide.Left, "a/1.txt", "new", 5);
        _folders.Write(CompareSide.Left, "a/deep/2.txt", "2");
        _folders.Write(CompareSide.Left, "b/3.txt", "3");
        _folders.Write(CompareSide.Left, "b/stays.txt", "4");
        _folders.Write(CompareSide.Right, "a/1.txt", "right");
        string target = Directory.CreateDirectory(Path.Combine(_folders.Outside, "target")).FullName;
        Directory.CreateDirectory(Path.Combine(target, "a"));
        Directory.CreateDirectory(Path.Combine(target, "unrelated"));
        File.WriteAllText(Path.Combine(target, "a", "1.txt"), "old one");
        File.Copy(Path.Combine(_folders.Left, "b", "3.txt"), Path.Combine(target, "3.txt"));

        var session = await _folders.Open();
        var transfer = await session.PrepareTransferAsync([Find(session, "a"), Find(session, "b/3.txt")], CompareSide.Left, target, isMove);
        Assert.Equal((target, isMove ? 3 : 2, 1), (transfer.Folder, transfer.Plan.CopyCount, transfer.Plan.ReplaceCount));
        var result = await session.RunAsync(transfer, _folders);
        Assert.Empty(result.Problems);
        Assert.Equal(isMove ? (0, 3) : (2, 0), (result.Copied, result.Moved));
        Assert.Equal(("new", "2", "3"), (File.ReadAllText(Path.Combine(target, "a", "1.txt")), File.ReadAllText(Path.Combine(target, "a", "deep", "2.txt")), File.ReadAllText(Path.Combine(target, "3.txt"))));
        Assert.Equal(isMove ? ["b", "b/stays.txt"] : ["a", "a/1.txt", "a/deep", "a/deep/2.txt", "b", "b/3.txt", "b/stays.txt"], Names(CompareSide.Left));
        Assert.Equal(["a", "a/1.txt"], Names(CompareSide.Right));
        await AssertUpToDate(session);
    }

    [Theory]
    [InlineData("solid.7z")]
    [InlineData("Deflate.zip")]
    public async Task CopiesOutOfAnArchiveToAnyFolder(string archive)
    {
        var session = await FolderCompareSession.OpenAsync(ArchiveTests.GetFile(archive), _folders.Right, FolderCompareOptions.Default);
        var transfer = await session.PrepareTransferAsync([Find(session, "docs"), Find(session, "program.bin")], CompareSide.Left, _folders.Outside, isMove: false);
        var result = await session.RunAsync(transfer, _folders);
        Assert.Empty(result.Problems);
        Assert.Equal((transfer.Plan.CopyCount, 0), (result.Copied, result.Moved));
        Assert.Equal(Find(session, "program.bin").Left.Size, new FileInfo(Path.Combine(_folders.Outside, "program.bin")).Length);
        Assert.True(File.Exists(Path.Combine(_folders.Outside, "docs", "page1.txt")));

        // Nothing can be taken out of it, and nothing can be put in.
        var move = await session.PrepareTransferAsync([Find(session, "program.bin")], CompareSide.Left, _folders.Right, isMove: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync(move, _folders));
        await Assert.ThrowsAsync<IOException>(() => session.PrepareTransferAsync([Find(session, "docs")], CompareSide.Left, ArchiveTests.GetFile(archive), false));
    }

    [Fact]
    public async Task RefusesFoldersThatMakeNoSense()
    {
        _folders.Write(CompareSide.Left, "a/same.txt", "1");
        _folders.Write(CompareSide.Left, "a/deep/same.txt", "1");
        var session = await _folders.Open();
        var a = Find(session, "a");
        var file = Find(session, "a/same.txt");
        Assert.Contains("already in this folder", await Refuse([a], _folders.Left));
        Assert.Contains("into itself", await Refuse([a], Path.Combine(_folders.Left, "a", "deep")));
        Assert.Contains("have the name", await Refuse([file, Find(session, "a/deep/same.txt")], _folders.Outside));
        if (!OperatingSystem.IsWindows())
        {
            string link = Path.Combine(_folders.Outside, "link");
            Directory.CreateSymbolicLink(link, Path.Combine(_folders.Left, "a"));
            Assert.Contains("already in this folder", await Refuse([file], link));
        }

        // Into a folder next to it is fine.
        var transfer = await session.PrepareTransferAsync([file], CompareSide.Left, _folders.Left, true);
        Assert.Equal(1, (await session.RunAsync(transfer, _folders)).Moved);
        Assert.Equal(["a", "a/deep", "a/deep/same.txt", "same.txt"], Names(CompareSide.Left));

        async Task<string> Refuse(FolderItem[] items, string folder) =>
            (await Assert.ThrowsAnyAsync<IOException>(() => session.PrepareTransferAsync(items, CompareSide.Left, folder, true))).Message;
    }
}
