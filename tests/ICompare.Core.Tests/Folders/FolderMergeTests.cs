using System.IO.Compression;
using System.Text;
using ICompare.Core.Folders;
using ICompare.Core.Merge;
using ICompare.Core.Snapshots;
using ICompare.Core.Tests.Archives;
using ICompare.Core.Text;
using static ICompare.Core.Tests.Folders.TestFolders;

namespace ICompare.Core.Tests.Folders;

public sealed class FolderMergeTests : IDisposable
{
    private const string Lines = "one\ntwo\nthree\nfour\nfive\nsix\nseven\n";

    private readonly TestFolders _folders = new();

    public FolderMergeTests()
    {
        foreach (string name in new[] { "left", "base", "right", "result" }) Directory.CreateDirectory(GetFolder(name));
    }

    public void Dispose() => _folders.Dispose();

    private string GetFolder(string name) => Path.Combine(_folders.Outside, name);

    /// <param name="folder">"left", "base", "right" or "result".</param>
    private void Write(string folder, string path, string text, double minutes = 0)
    {
        string full = Path.Combine(GetFolder(folder), path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        File.SetLastWriteTimeUtc(full, Noon.AddMinutes(minutes));
    }

    /// <summary>Writes a file in several versions. Null for a version that does not have it.</summary>
    private void Write(string path, string? left, string? basis, string? right)
    {
        if (left is not null) Write("left", path, left, left == basis ? 0 : 10);
        if (basis is not null) Write("base", path, basis);
        if (right is not null) Write("right", path, right, right == basis ? 0 : 20);
    }

    private Task<FolderMergeSession> Open(string filter = "", string basis = "base", FolderCompareMode mode = FolderCompareMode.ContentsIfDateDiffers) =>
        FolderMergeSession.OpenAsync(GetFolder("left"), basis.Length == 0 ? NoFile.Path : Path.IsPathRooted(basis) ? basis : GetFolder(basis), GetFolder("right"), filter, mode);

    private static FolderMergeItem Find(FolderMergeSession session, string path) => session.Root.Enumerate().Single(item => item.GetRelativePath() == path);

    private async Task<PlanResult> WriteResult(FolderMergeSession session, string folder = "result", UndoStore? undo = null)
    {
        var transfer = await session.PrepareAsync(GetFolder(folder));
        using var recorder = undo?.Begin("Merge", transfer.Folder, transfer.Folder);
        return await session.RunAsync(transfer, _folders, undo: recorder);
    }

    /// <summary>Every file and empty folder with its contents.</summary>
    private string Read(string folder)
    {
        string root = GetFolder(folder);
        return string.Join("|", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Where(path => File.Exists(path) || !Directory.EnumerateFileSystemEntries(path).Any())
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/') + (File.Exists(path) ? "=" + File.ReadAllText(path).ReplaceLineEndings(" ").Trim() : "/"))
            .Order(StringComparer.Ordinal));
    }

    [Theory]

    // Left, base and right version of a file, who changed it, and which one goes to the result.
    [InlineData("a", "a", "a", MergeKind.Unchanged, FolderMergeChoice.Left, "a")]
    [InlineData("b", "a", "a", MergeKind.Left, FolderMergeChoice.Left, "b")]
    [InlineData("a", "a", "b", MergeKind.Right, FolderMergeChoice.Right, "b")]
    [InlineData("b", "a", "b", MergeKind.Both, FolderMergeChoice.Left, "b")]
    [InlineData("b", "a", "c", MergeKind.Conflict, FolderMergeChoice.Open, null)]
    [InlineData("a", null, null, MergeKind.Left, FolderMergeChoice.Left, "a")]
    [InlineData(null, null, "a", MergeKind.Right, FolderMergeChoice.Right, "a")]
    [InlineData("a", null, "a", MergeKind.Both, FolderMergeChoice.Left, "a")]
    [InlineData("a", null, "b", MergeKind.Conflict, FolderMergeChoice.Open, null)]
    [InlineData(null, "a", "a", MergeKind.Left, FolderMergeChoice.Left, null)]
    [InlineData("a", "a", null, MergeKind.Right, FolderMergeChoice.Right, null)]
    [InlineData(null, "a", null, MergeKind.Both, FolderMergeChoice.Left, null)]
    [InlineData(null, "a", "b", MergeKind.Conflict, FolderMergeChoice.Open, null)]
    [InlineData("b", "a", null, MergeKind.Conflict, FolderMergeChoice.Open, null)]
    public async Task Takes_over_what_only_one_side_changed(string? left, string? basis, string? right, MergeKind kind, FolderMergeChoice choice, string? result)
    {
        Write("sub/file.txt", left, basis, right);
        using var session = await Open();

        var file = Find(session, "sub/file.txt");
        Assert.Equal((kind, choice, choice == FolderMergeChoice.Open), (file.Kind, file.Choice, file.IsOpen));
        Assert.Equal(Describe(left, basis), file.LeftChange);
        Assert.Equal(Describe(right, basis), file.RightChange);
        Assert.Equal((kind == MergeKind.Unchanged ? 0 : 1, file.IsOpen ? 1 : 0), (session.Root.ChangeCount, session.Root.OpenCount));
        if (file.IsOpen)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.PrepareAsync(GetFolder("result")));
            return;
        }

        Assert.Empty((await WriteResult(session)).Problems);
        Assert.Equal(result is null ? "" : $"sub/file.txt={result}", Read("result"));

        static VersionChange Describe(string? version, string? basis) =>
            version == basis ? VersionChange.None : version is null ? VersionChange.Deleted : basis is null ? VersionChange.Added : VersionChange.Changed;
    }

    [Theory]
    [InlineData(FolderMergeChoice.Left, "b.txt=left")]
    [InlineData(FolderMergeChoice.Right, "a.txt=right|c.txt=right")]
    [InlineData(FolderMergeChoice.Base, "a.txt=base|b.txt=base")]
    public async Task Lets_the_user_decide_about_conflicts(FolderMergeChoice choice, string expected)
    {
        Write("a.txt", null, "base", "right");
        Write("b.txt", "left", "base", null);
        Write("c.txt", null, null, "right");
        using var session = await Open();
        Assert.Equal((2, 2, 3), (session.Root.OpenCount, session.Root.ConflictCount, session.Root.ChangeCount));

        int changes = 0;
        session.Changed += (_, _) => changes++;
        session.Take([session.Root], choice);

        Assert.Equal((1, 0, 2), (changes, session.Root.OpenCount, session.Root.ConflictCount));
        await WriteResult(session);
        Assert.Equal(expected, Read("result"));

        // Afterwards everything is as it was found.
        session.Reset([session.Root]);
        Assert.Equal(2, session.Root.OpenCount);
        Assert.Equal(FolderMergeChoice.Right, Find(session, "c.txt").Choice);
    }

    [Fact]
    public async Task Merges_texts_that_were_changed_in_different_places()
    {
        Write("sub/text.txt", Lines.Replace("two", "TWO"), Lines, Lines.Replace("six", "SIX"));
        Write("same place.txt", Lines.Replace("two", "2"), Lines, Lines.Replace("two", "zwei"));
        Write("program.bin", "\0\u0001\u0002left" + Lines, "\0\u0001\u0002" + Lines, "\0\u0001\u0002" + Lines + "right");
        using var session = await Open();

        var merged = Find(session, "sub/text.txt");
        Assert.Equal((MergeKind.Conflict, FolderMergeChoice.Merged, false), (merged.Kind, merged.Choice, merged.IsMergedByUser));
        Assert.Equal(Lines.Replace("two", "TWO").Replace("six", "SIX"), File.ReadAllText(merged.MergedPath!));
        Assert.Equal(["same place.txt", "program.bin"], session.Root.Enumerate().Where(item => item.IsOpen).Select(item => item.Name).OrderDescending());

        session.Take([Find(session, "same place.txt")], FolderMergeChoice.Right);
        session.Take([Find(session, "program.bin")], FolderMergeChoice.Left);
        Assert.Equal((3, 0, 0), ((await WriteResult(session)).Copied, session.Root.OpenCount, _folders.Recycled.Count));
        Assert.Equal("one TWO three four five SIX seven", File.ReadAllText(Path.Combine(GetFolder("result"), "sub", "text.txt")).ReplaceLineEndings(" ").Trim());

        // Another version can be taken in spite of that, and then the merged one again.
        session.Take([merged], FolderMergeChoice.Left);
        Assert.Equal(FolderMergeChoice.Left, merged.Choice);
        session.Take([merged], FolderMergeChoice.Merged);
        Assert.Equal(FolderMergeChoice.Merged, merged.Choice);
    }

    [Fact]
    public async Task Takes_a_file_that_the_user_merged()
    {
        Write("a.txt", "left", "base", "right");
        Write("b.txt", Lines.Replace("two", "TWO"), Lines, Lines.Replace("six", "SIX"));
        Write("gone.txt", null, "base", "right");
        string folder;
        using (var session = await Open())
        {
            var file = Find(session, "a.txt");
            Assert.True(session.CanMerge(file) && session.CanMerge(Find(session, "b.txt")));
            Assert.False(session.CanMerge(Find(session, "gone.txt")) || session.CanTake(file, FolderMergeChoice.Merged) || session.CanMerge(session.Root));
            session.Take([Find(session, "gone.txt")], FolderMergeChoice.Left);

            string path = session.GetMergePath(file);
            Assert.Equal("a.txt", Path.GetFileName(path));
            Assert.NotEqual(path, session.GetMergePath(file));
            File.WriteAllText(path, "both");
            session.TakeMerged(file, path);
            Assert.True(file is { Choice: FolderMergeChoice.Merged, IsMergedByUser: true, IsOpen: false });

            // The user can also do better than the automatic merge.
            var automatic = Find(session, "b.txt");
            string old = automatic.MergedPath!, better = session.GetMergePath(automatic);
            File.WriteAllText(better, "better");
            session.TakeMerged(automatic, better);
            await WriteResult(session);
            Assert.Equal("a.txt=both|b.txt=better", Read("result"));

            session.Reset([session.Root]);
            Assert.Equal((old, false), (automatic.MergedPath, automatic.IsMergedByUser));
            Assert.True(file.IsOpen);
            folder = Path.GetDirectoryName(Path.GetDirectoryName(path))!;
            Assert.True(Directory.Exists(folder));
        }

        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task Goes_from_conflict_to_conflict()
    {
        Write("a/one.txt", "left", "base", "right");
        Write("a/same.txt", "same", "same", "same");
        Write("two.txt", "left", null, "right");
        using var session = await Open();

        FolderMergeItem one = Find(session, "a/one.txt"), two = Find(session, "two.txt"), same = Find(session, "a/same.txt");
        Assert.Equal((one, two, two, one), (session.FindOpen(null, 1), session.FindOpen(null, -1), session.FindOpen(same, 1), session.FindOpen(same, -1)));
        Assert.Equal((two, one), (session.FindOpen(one, 1), session.FindOpen(two, 1)));
        session.Take([one], FolderMergeChoice.Left);
        Assert.Equal(two, session.FindOpen(two, 1));
        session.Take([two], FolderMergeChoice.Left);
        Assert.Null(session.FindOpen(null, 1));
    }

    [Fact]
    public async Task Keeps_adds_and_removes_whole_folders()
    {
        Write("gone/by left.txt", null, "base", "base");
        Write("gone/deep/too.txt", null, "base", "base");
        Write("half/left.txt", null, "base", "base");
        Write("half/right.txt", "base", "base", "new");
        foreach (string folder in new[] { "left/new empty", "right/other empty/deep", "left/kept empty", "base/kept empty", "right/kept empty", "base/lost empty", "right/lost empty" })
            Directory.CreateDirectory(Path.Combine(_folders.Outside, folder));
        Write("refused/file.txt", "left", null, null);
        using var session = await Open();
        session.Take([Find(session, "refused")], FolderMergeChoice.Base);

        await WriteResult(session);
        Assert.Equal("half/right.txt=new|kept empty/|new empty/|other empty/deep/", Read("result"));
    }

    [Fact]
    public async Task Writes_the_result_over_one_of_the_versions()
    {
        Write("same.txt", "same", "same", "same");
        Write("mine.txt", "mine", "base", "base");
        Write("theirs.txt", "base", "base", "theirs");
        Write("deleted.txt", "base", "base", null);
        Write("lost/file.txt", "base", "base", null);
        Write("added/file.txt", null, null, "added");
        Write("text.txt", Lines.Replace("two", "TWO"), Lines, Lines.Replace("six", "SIX"));
        using var session = await Open();
        var undo = new UndoStore(GetFolder("undo"));
        string before = Read("left");

        var transfer = await session.PrepareAsync(GetFolder("left"));
        Assert.Equal((3, 2, 2), (transfer.Plan.CopyCount, transfer.Plan.ReplaceCount, transfer.Plan.DeleteCount));
        Assert.Equal((3, 2), ((await WriteResult(session, "left", undo)) is var result ? (result.Copied, result.Deleted) : default));
        string after = "added/file.txt=added|mine.txt=mine|same.txt=same|text.txt=one TWO three four five SIX seven|theirs.txt=theirs";
        Assert.Equal(after, Read("left"));
        Assert.Equal(2, _folders.Recycled.Count);

        // The other versions are as before. Doing the same again changes nothing.
        Assert.Equal("base", File.ReadAllText(Path.Combine(GetFolder("right"), "mine.txt")));
        Assert.Empty((await session.PrepareAsync(GetFolder("left"))).Plan.Actions);

        // Everything can be undone and done again.
        var entry = undo.FindLast(GetFolder("left"), GetFolder("left"))!;
        Assert.Empty((await undo.UndoAsync(entry, _folders)).Problems);
        Assert.Equal(before, Read("left"));
        Assert.Empty((await undo.RedoAsync(undo.FindRedo(GetFolder("left"), GetFolder("left"))!, _folders)).Problems);
        Assert.Equal(after, Read("left"));
    }

    [Fact]
    public async Task Leaves_alone_what_none_of_the_versions_knows()
    {
        Write("gone.txt", null, "base", "base");
        Write("gone/file.txt", "base", "base", null);
        Write("new.txt", "new", null, null);
        Write("result", "gone.txt", "base");
        Write("result", "gone/file.txt", "base");
        Write("result", "gone/notes.txt", "notes");
        Write("result", "mine/notes.txt", "notes");
        Write("result", "notes.txt", "notes");
        using var session = await Open();

        var transfer = await session.PrepareAsync(GetFolder("result"));
        Assert.Equal((1, 2, 0), (transfer.Plan.CopyCount, transfer.Plan.DeleteCount, transfer.Plan.Skipped.Count));
        await WriteResult(session);
        Assert.Equal("gone/notes.txt=notes|mine/notes.txt=notes|new.txt=new|notes.txt=notes", Read("result"));
    }

    [Fact]
    public async Task Leaves_out_what_the_filter_does()
    {
        Write("code.cs", "left", "base", "base");
        Write("bin/code.dll", "left", "base", "right");
        Write("log.txt", null, "base", "base");
        Write("result", "log.txt", "log");
        using var session = await Open("-bin\\;-*.txt");

        Assert.Equal(["code.cs"], session.Root.Enumerate().Select(item => item.Name));
        await WriteResult(session);
        Assert.Equal("code.cs=left|log.txt=log", Read("result"));
    }

    [Fact]
    public async Task Works_without_a_base()
    {
        Write("left.txt", "left", null, null);
        Write("right.txt", null, null, "right");
        Write("same.txt", "same", null, "same");
        Write("both.txt", "left", null, "right");
        using var session = await Open(basis: "");

        Assert.False(session.HasBase);
        Assert.Equal((3, 1), (session.Root.ChangeCount, session.Root.OpenCount));
        Assert.False(new FolderMergeBrowser(session).Shows(Find(session, "same.txt")));
        var both = Find(session, "both.txt");
        Assert.True(session.CanMerge(both));
        Assert.False(session.CanTake(both, FolderMergeChoice.Base));
        session.Take([both], FolderMergeChoice.Base);
        Assert.True(both.IsOpen);
        session.Take([both], FolderMergeChoice.Right);
        await WriteResult(session);
        Assert.Equal("both.txt=right|left.txt=left|right.txt=right|same.txt=same", Read("result"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_snapshot_can_be_the_base(bool readsContents)
    {
        Write("mine.txt", "mine", "base", "base");
        Write("theirs.txt", "base", "base", "theirs");
        Write("text.txt", Lines.Replace("two", "TWO"), Lines, Lines.Replace("six", "SIX"));
        Write("added.txt", "left", null, "right");
        Write("gone.txt", "base", "base", null);
        string file = Path.Combine(_folders.Outside, "before.icsnap");
        await Snapshot.CreateAsync(GetFolder("base"), file, new SnapshotOptions { ReadsContents = readsContents });
        using var session = await Open(basis: file);

        Assert.False(session.HasBase);
        Assert.StartsWith("Snapshot from", session.GetDescription(CompareSide.Base));
        Assert.Equal(["added.txt", "text.txt"], session.Root.Enumerate().Where(item => item.IsOpen).Select(item => item.Name));
        var text = Find(session, "text.txt");

        // There is nothing in the snapshot that the lines could be compared with, or that could be copied.
        Assert.False(session.CanMerge(text) || session.CanTake(text, FolderMergeChoice.Base));
        Assert.True(session.CanTake(Find(session, "added.txt"), FolderMergeChoice.Base));
        session.Take([session.Root], FolderMergeChoice.Base);
        Assert.Equal(["text.txt"], session.Root.Enumerate().Where(item => item.IsOpen).Select(item => item.Name));
        session.Reset([session.Root]);
        session.Take([text, Find(session, "added.txt")], FolderMergeChoice.Left);
        await WriteResult(session);
        Assert.Equal("added.txt=left|mine.txt=mine|text.txt=one TWO three four five six seven|theirs.txt=theirs", Read("result"));

        var error = await Assert.ThrowsAsync<NotSupportedException>(() => FolderMergeSession.OpenAsync(file, GetFolder("base"), GetFolder("right")));
        Assert.Contains("only be the base", error.Message);
    }

    [Fact]
    public async Task Merges_archives()
    {
        Write("sub/text.txt", Lines.Replace("two", "TWO"), Lines, Lines.Replace("six", "SIX"));
        Write("mine.txt", "mine", "base", "base");
        Write("theirs.txt", "base", "base", "theirs");
        string[] archives = [.. new[] { "left", "base", "right" }.Select(name =>
        {
            string file = GetFolder(name) + ".zip";
            ZipFile.CreateFromDirectory(GetFolder(name), file);
            return file;
        })];
        using var session = await FolderMergeSession.OpenAsync(archives[0], archives[1], archives[2]);

        Assert.True(session.HasBase);
        Assert.Equal("ZIP archive", session.GetDescription(CompareSide.Left));
        await WriteResult(session);
        Assert.Equal("mine.txt=mine|sub/text.txt=one TWO three four five SIX seven|theirs.txt=theirs", Read("result"));
        var error = await Assert.ThrowsAsync<IOException>(() => session.PrepareAsync(archives[0]));
        Assert.Contains("Choose a folder", error.Message);
    }

    [Fact]
    public async Task The_result_cannot_be_inside_a_version()
    {
        Write("a.txt", "left", "base", "base");
        Directory.CreateDirectory(Path.Combine(GetFolder("left"), "inside"));
        using var session = await Open();

        foreach (string folder in new[] { Path.Combine("left", "inside"), "" })
        {
            var error = await Assert.ThrowsAsync<IOException>(() => session.PrepareAsync(GetFolder(folder)));
            Assert.Contains("are inside each other", error.Message);
        }

        // Only the beginning of the name is the same.
        Directory.CreateDirectory(GetFolder("left result"));
        await WriteResult(session, "left result");
        Assert.Equal("a.txt=left|inside/", Read("left result"));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => session.PrepareAsync(GetFolder("missing")));
    }

    [Fact]
    public async Task Does_not_touch_files_that_were_changed_since_then()
    {
        Write("a.txt", "base", "base", "right");
        Write("b.txt", "base", "base", "right");
        using var session = await Open();
        Write("right", "a.txt", "changed", 60);

        var result = await WriteResult(session, "left");
        Assert.Equal((1, "a.txt"), (result.Copied, Path.GetFileName(Assert.Single(result.Problems).Path)));
        Assert.Equal("a.txt=base|b.txt=right", Read("left"));
    }

    [Fact]
    public async Task Compares_files_with_other_dates_byte_by_byte()
    {
        Write("left", "a.txt", "same", 10);
        Write("base", "a.txt", "same");
        Write("right", "a.txt", "same", 20);
        Write("left", "b.txt", "left");
        Write("base", "b.txt", "base");
        Write("right", "b.txt", "base", 30);
        using var quick = await Open();
        Assert.Equal((0, MergeKind.Unchanged), (quick.Root.ChangeCount, Find(quick, "b.txt").Kind));

        // Files with the same size and date are read only if the user wants it.
        using var all = await Open(mode: FolderCompareMode.Contents);
        Assert.Equal((1, MergeKind.Left), (all.Root.ChangeCount, Find(all, "b.txt").Kind));
    }

    [Fact]
    public async Task Upper_and_lower_case_do_not_make_another_file()
    {
        Write("left", "readme.md", "left", 10);
        Write("base", "readme.md", "base");
        Write("right", "README.md", "base");
        using var session = await Open();

        var file = Assert.Single(session.Root.Children);
        Assert.Equal(("README.md", MergeKind.Left), (file.Name, file.Kind));
        await WriteResult(session);
        Assert.Equal("README.md=left", Read("result"));
    }

    [Fact]
    public async Task A_file_can_take_the_place_of_a_folder()
    {
        Write("left", "thing", "file", 10);
        Write("base", "thing/file.txt", "base");
        Write("right", "thing/file.txt", "base");
        Write("result", "thing/file.txt", "base");
        using var session = await Open();

        Assert.Equal(0, session.Root.OpenCount);
        await WriteResult(session);
        Assert.Equal("thing=file", Read("result"));
    }

    [Fact]
    public async Task Opens_and_writes_nothing_when_cancelled()
    {
        for (int i = 0; i < 50; i++) Write($"{i}.txt", "left", "base", "right");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => FolderMergeSession.OpenAsync(GetFolder("left"), GetFolder("base"), GetFolder("right"), cancellationToken: cancel.Token));
        Assert.Equal("", Read("result"));
    }

    [Fact]
    public async Task Keeps_decisions_when_the_folders_are_read_again()
    {
        Write("a.txt", "left", "base", "right");
        Write("b.txt", "left", "base", "right");
        Write("c.txt", "left", "base", "right");
        Write("d.txt", "left", "base", "base");
        var old = await Open();
        Assert.False(old.HasDecisions);
        old.Take([Find(old, "a.txt"), Find(old, "b.txt")], FolderMergeChoice.Right);
        old.Take([Find(old, "d.txt")], FolderMergeChoice.Base);
        string merged = old.GetMergePath(Find(old, "c.txt"));
        File.WriteAllText(merged, "both");
        old.TakeMerged(Find(old, "c.txt"), merged);
        Assert.True(old.HasDecisions);
        Write("right", "b.txt", "changed", 60);

        var session = await Open();
        Assert.Same(Find(session, "a.txt"), session.FindSame(Find(old, "a.txt")));
        Assert.Null(session.FindSame(Find(old, "b.txt")));
        session.Restore(old);
        old.Dispose();
        Assert.Equal(
            [FolderMergeChoice.Right, FolderMergeChoice.Open, FolderMergeChoice.Merged, FolderMergeChoice.Base], session.Root.Children.Select(file => file.Choice));
        Assert.Equal(1, session.Root.OpenCount);
        Assert.True(session.CanReset(session.Root));
        Assert.False(session.CanReset(Find(session, "b.txt")));
        session.TakeForOpen(FolderMergeChoice.Left);
        await WriteResult(session);
        Assert.Equal("a.txt=right|b.txt=left|c.txt=both|d.txt=base", Read("result"));
        session.Dispose();
        Assert.False(File.Exists(merged));
    }

    [Fact]
    public async Task Shows_only_what_the_user_wants_to_see()
    {
        Write("changed/deep/file.txt", "left", "base", "base");
        Write("conflict/file.txt", "left", "base", "right");
        Write("same/file.txt", "same", "same", "same");
        Directory.CreateDirectory(Path.Combine(GetFolder("left"), "new"));
        Write("mine.txt", "left", null, null);
        using var session = await Open();
        var browser = new FolderMergeBrowser(session);

        Assert.Equal("changed conflict new mine.txt", Rows());
        browser.SetExpanded(Find(session, "changed"), true);
        Assert.Equal("changed -deep conflict new mine.txt", Rows());
        Assert.True(browser.Reveal(Find(session, "conflict/file.txt")));
        Assert.False(browser.Reveal(Find(session, "conflict/file.txt")) || browser.Reveal(Find(session, "mine.txt")));
        browser.ExpandAll();
        Assert.Equal("changed -deep --file.txt conflict -file.txt new mine.txt", Rows());
        Assert.False(browser.CanExpand(Find(session, "new")) || browser.CanExpand(Find(session, "same")));

        browser.Filter = FolderMergeFilter.Conflicts;
        Assert.Equal("conflict -file.txt", Rows());
        session.Take([session.Root], FolderMergeChoice.Left);
        Assert.Equal("conflict -file.txt", Rows());
        browser.Filter = FolderMergeFilter.All;
        Assert.Equal("changed -deep --file.txt conflict -file.txt new same mine.txt", Rows());

        // The first folder with its row fits, and the others do not.
        browser.ExpandAll(1);
        Assert.Equal("changed -deep conflict new same mine.txt", Rows());
        var again = new FolderMergeBrowser(session) { Filter = FolderMergeFilter.All };
        again.Restore(browser);
        Assert.Equal(browser.GetRows(session.Root), again.GetRows(session.Root));
        browser.CollapseAll();
        Assert.Equal("changed conflict new same mine.txt", Rows());
        Assert.Equal((3, 3, 1), (session.Root.ChangeCount, session.Root.LeftCount, session.Root.RightCount));

        string Rows() => string.Join(" ", browser.GetRows(session.Root).Select(row => new string('-', row.Depth) + row.Item.Name));
    }

    [Fact]
    public async Task Reports_how_far_it_is()
    {
        for (int i = 0; i < 30; i++) Write($"{i}.txt", Lines.Replace("two", "TWO"), Lines, Lines.Replace("six", "SIX"));
        var (found, progress) = (new Reports<int>(), new Reports<double>());
        using var session = await FolderMergeSession.OpenAsync(GetFolder("left"), GetFolder("base"), GetFolder("right"), found: found, progress: progress);
        Assert.Equal(30, found.Values.Max());
        Assert.Equal(1, progress.Values.Max(), 3);
        Assert.All(session.Root.Children, file => Assert.Equal(FolderMergeChoice.Merged, file.Choice));
    }

    private sealed class Reports<T> : IProgress<T>
    {
        public List<T> Values { get; } = [];

        public void Report(T value)
        {
            lock (Values) Values.Add(value);
        }
    }

    [Fact]
    public async Task What_cannot_be_read_is_left_alone()
    {
        byte[] damaged = await File.ReadAllBytesAsync(ArchiveTests.GetFile("blocks.7z"));
        damaged[60] ^= 0x55;
        string archive = Path.Combine(_folders.Outside, "damaged.7z");
        await File.WriteAllBytesAsync(archive, damaged);
        Write("result", "docs/page3.txt", "old");
        using var session = await FolderMergeSession.OpenAsync(archive, ArchiveTests.GetFile("solid.7z"), ArchiveTests.GetFile("solid.7z"), mode: FolderCompareMode.Contents);

        var file = Find(session, "docs/page3.txt");
        Assert.Equal(("The archive is damaged.", false), (file.Problem, file.IsOpen));
        Assert.True(session.Root.ProblemCount > 0);
        Assert.False(session.CanTake(file, FolderMergeChoice.Right) || session.CanMerge(file));
        var transfer = await session.PrepareAsync(GetFolder("result"));
        Assert.Contains(transfer.Plan.Skipped, item => item.Item.Name == "page3.txt" && item.Reason == "The archive is damaged.");
        Assert.DoesNotContain(transfer.Plan.Actions, action => action.Item.Name == "page3.txt");
        await WriteResult(session);
        Assert.Contains("docs/page3.txt=old", Read("result"));
    }

    [Fact]
    public async Task A_folder_that_one_version_cannot_list_is_left_alone()
    {
        // The file system of a test cannot be made unreadable for every user, but a snapshot remembers that it was.
        Write("closed/file.txt", "left", "base", "right");
        Write("open.txt", "left", "base", "base");
        Write("result", "closed/file.txt", "old");
        string file = Path.Combine(_folders.Outside, "before.icsnap");
        await Snapshot.CreateAsync(GetFolder("base"), file, new SnapshotOptions());
        Rewrite(file, json => json.Replace("\"name\":\"closed\"", "\"name\":\"closed\",\"problem\":\"No access.\""));
        using var session = await Open(basis: file);

        var closed = Find(session, "closed");
        Assert.Contains("No access.", closed.Problem);
        Assert.Equal((0, 1, 1), (closed.Children.Count, session.Root.ProblemCount, session.Root.ChangeCount));
        var transfer = await session.PrepareAsync(GetFolder("result"));
        Assert.Contains("No access.", Assert.Single(transfer.Plan.Skipped).Reason);
        await WriteResult(session);
        Assert.Equal("closed/file.txt=old|open.txt=left", Read("result"));

        static void Rewrite(string file, Func<string, string> change)
        {
            byte[] all = File.ReadAllBytes(file);
            int start = Array.IndexOf(all, (byte)'\n') + 1;
            using var reader = new StreamReader(new GZipStream(new MemoryStream(all, start, all.Length - start), CompressionMode.Decompress));
            string json = reader.ReadToEnd(), changed = change(json);
            Assert.NotEqual(json, changed);
            using var output = new MemoryStream();
            using (var writer = new StreamWriter(new GZipStream(output, CompressionLevel.Fastest), new UTF8Encoding(false))) writer.Write(changed);
            File.WriteAllBytes(file, [.. all.AsSpan(0, start), .. output.ToArray()]);
        }
    }
}
