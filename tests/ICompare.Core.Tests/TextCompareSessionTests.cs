using System.Text;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Text;

namespace ICompare.Core.Tests;

public sealed class TextCompareSessionTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Write(string name, byte[] bytes)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private Task<TextCompareSession> Open(string left, string right, CompareOptions? options = null) =>
        Open(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right), options);

    private Task<TextCompareSession> Open(byte[] left, byte[] right, CompareOptions? options = null) =>
        TextCompareSession.OpenAsync(Write("left.txt", left), Write("right.txt", right), options ?? CompareOptions.Default);

    [Fact]
    public async Task CopiesUndoesRedoesAndSaves()
    {
        using var session = await Open("a\nb\nc\nd\n", "a\nB\nc\n");
        Assert.Equal(2, session.Diff.Hunks.Length);

        session.CopyHunk(0, CompareSide.Right);
        Assert.Single(session.Diff.Hunks);
        Assert.True(session.IsModified(CompareSide.Right));
        Assert.False(session.IsModified(CompareSide.Left));

        await session.UndoAsync();
        Assert.False(session.IsModified(CompareSide.Right));
        Assert.Equal(2, session.Diff.Hunks.Length);
        await session.RedoAsync();
        session.CopyAllHunks(CompareSide.Right);
        await session.SaveAsync(CompareSide.Right);

        Assert.False(session.IsModified(CompareSide.Right));
        Assert.False(session.IsChangedOnDisk(CompareSide.Right));
        Assert.Equal("a\nb\nc\nd\n", File.ReadAllText(session.GetPath(CompareSide.Right)));
        Assert.Equal(2, Directory.GetFiles(_folder).Length);

        // The original text is still available for undo after the file was replaced.
        await session.UndoAsync();
        await session.UndoAsync();
        Assert.True(session.IsModified(CompareSide.Right));
        await session.SaveAsync(CompareSide.Right);
        Assert.Equal("a\nB\nc\n", File.ReadAllText(session.GetPath(CompareSide.Right)));
    }

    [Fact]
    public async Task CopyingHunkByHunkMatchesAFreshComparison()
    {
        var random = new Random(8);
        for (int round = 0; round < 150; round++)
        {
            using var session = await Open(RandomText(), RandomText());
            while (!session.Diff.Hunks.IsEmpty)
            {
                session.CopyHunk(random.Next(session.Diff.Hunks.Length), random.Next(2) == 0 ? CompareSide.Left : CompareSide.Right);
                TextComparerTests.AssertRowsCoverEveryLine(session.Diff, session.Left, session.Right);
                AssertHunksDescribeDocuments(session);
            }

            Assert.Empty(TextComparer.Compare(session.Left, session.Right, CompareOptions.Default).Hunks);
        }

        string RandomText() => string.Concat(Enumerable.Range(0, random.Next(15)).Select(_ => (char)('a' + random.Next(6)) + "\n"));
    }

    [Fact]
    public async Task ReplacesEverythingInOneStep()
    {
        using var session = await Open("cat\none cat\nsame\ncat cat\n", "dog\none cat\nsame\n");
        session.Selection = new TextSelection(CompareSide.Left, new TextPosition(3, 7));
        Assert.Equal(new ReplaceResult(4, 0), await session.ReplaceAllAsync(CompareSide.Left, new SearchQuery("cat"), "dog"));
        Assert.Equal([new DiffHunk(1, 1, 1, 1), new DiffHunk(3, 1, 3, 0)], session.Diff.Hunks.AsEnumerable());
        Assert.Equal((true, false, false), (session.IsModified(CompareSide.Left), session.IsModified(CompareSide.Right), session.IsApproximate));
        AssertHunksDescribeDocuments(session);

        // Nothing is found any more, and that is no step.
        Assert.Equal(new ReplaceResult(0, 0), await session.ReplaceAllAsync(CompareSide.Left, new SearchQuery("cat"), "dog"));
        await session.UndoAsync();
        Assert.False(session.CanUndo);
        Assert.False(session.IsModified(CompareSide.Left));
        Assert.Equal(new TextPosition(3, 7), session.Selection.Caret);
        await session.RedoAsync();
        await session.SaveAsync(CompareSide.Left);
        Assert.Equal("dog\none dog\nsame\ndog dog\n", File.ReadAllText(session.GetPath(CompareSide.Left)));
    }

    internal static void AssertHunksDescribeDocuments(TextCompareSession session)
    {
        var numbers = new Dictionary<string, ulong>();
        ulong[] Lines(TextDocument document) => Enumerable.Range(0, document.LineCount).Select(i =>
        {
            string line = document.GetLineText(i);
            if (!session.Options.IgnoreLineEndings) line += document.GetEnding(i);
            return numbers.TryGetValue(line, out ulong number) ? number : numbers[line] = (ulong)numbers.Count;
        }).ToArray();
        SequenceDifferTests.AssertValid(Lines(session.Left), Lines(session.Right), [.. session.Diff.Hunks]);
    }

    [Fact]
    public async Task CopiedLinesAdoptTheTargetsLineEnding()
    {
        using var session = await Open("a\nnew\nb\n", "a\r\nb\r\n");
        session.CopyAllHunks(CompareSide.Right);
        await session.SaveAsync(CompareSide.Right);
        Assert.Equal("a\r\nnew\r\nb\r\n", File.ReadAllText(session.GetPath(CompareSide.Right)));
    }

    [Fact]
    public async Task CopiedLinesAreConvertedToTheTargetsEncoding()
    {
        using var session = await Open(Encoding.UTF8.GetBytes("é\nç\n"), [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("é\n")]);
        session.CopyAllHunks(CompareSide.Right);
        await session.SaveAsync(CompareSide.Right);
        Assert.Equal([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("é\nç\n")], File.ReadAllBytes(session.GetPath(CompareSide.Right)));
    }

    [Fact]
    public async Task RefusesToSaveCharactersTheEncodingLacks()
    {
        byte[] original = TextFormat.Windows1252.Encoding.GetBytes("é\nb\n");
        using var session = await Open(Encoding.UTF8.GetBytes("é\n漢\n"), original);
        session.CopyAllHunks(CompareSide.Right);

        var error = await Assert.ThrowsAsync<UnrepresentableTextException>(() => session.SaveAsync(CompareSide.Right));
        Assert.Equal(1, error.Line);
        Assert.Equal(original, File.ReadAllBytes(session.GetPath(CompareSide.Right)));
        Assert.Equal(2, Directory.GetFiles(_folder).Length);

        await session.SaveAsync(CompareSide.Right, TextFormat.Utf8);
        Assert.Equal("é\n漢\n", File.ReadAllText(session.GetPath(CompareSide.Right)));
        Assert.Same(TextFormat.Utf8, session.GetFormat(CompareSide.Right));
    }

    [Fact]
    public async Task SmallFilesCanBeReplacedOrRewrittenWhileOpen()
    {
        using var session = await Open("a\nsame\n", "b\nsame\n");
        session.CopyAllHunks(CompareSide.Right);
        string path = session.GetPath(CompareSide.Right);

        // Windows refuses this move if the file is still open.
        File.Move(Write("newer.txt", "written elsewhere\n"u8.ToArray()), path, overwrite: true);
        File.AppendAllText(path, "and appended\n");

        var error = await Assert.ThrowsAsync<SourceChangedException>(() => session.SaveAsync(CompareSide.Right));
        Assert.True(error.CanOverwrite);
        await session.SaveAsync(CompareSide.Right, overwriteExternalChanges: true);
        Assert.Equal("a\nsame\n", File.ReadAllText(path));
    }

    /// <summary>Text just too big to be held in memory, starting with the given line.</summary>
    private static string LargeText(string firstLine) =>
        firstLine + "\n" + string.Concat(Enumerable.Repeat(new string('x', 1023) + "\n", FileByteSource.MaxLoadedSize / 1024));

    [Fact]
    public async Task CanOverwriteALargeFileThatWasReplaced()
    {
        using var session = await Open(LargeText("a"), LargeText("b"));
        session.CopyAllHunks(CompareSide.Right);
        string path = session.GetPath(CompareSide.Right);
        File.Replace(Write("newer.txt", "written elsewhere\n"u8.ToArray()), path, null);

        var error = await Assert.ThrowsAsync<SourceChangedException>(() => session.SaveAsync(CompareSide.Right));
        Assert.True(error.CanOverwrite);
        await session.SaveAsync(CompareSide.Right, overwriteExternalChanges: true);
        Assert.True(LargeText("a") == File.ReadAllText(path));
    }

    [Fact]
    public async Task NeverSavesFromALargeFileThatWasModifiedInPlace()
    {
        using var session = await Open(LargeText("a"), LargeText("b"));
        session.CopyAllHunks(CompareSide.Right);
        string path = session.GetPath(CompareSide.Right);
        File.WriteAllText(path, "completely different content\n");

        var error = await Assert.ThrowsAsync<SourceChangedException>(() => session.SaveAsync(CompareSide.Right));
        Assert.False(error.CanOverwrite);
        await Assert.ThrowsAsync<SourceChangedException>(() => session.SaveAsync(CompareSide.Right, overwriteExternalChanges: true));
        Assert.Equal("completely different content\n", File.ReadAllText(path));
        Assert.Equal(2, Directory.GetFiles(_folder).Length);
    }

    [Fact]
    public async Task ChangingOptionsKeepsEditsAndHistory()
    {
        using var session = await Open("A\nx\nb\n", "a\ny\nb\n");
        Assert.Single(session.Diff.Hunks);
        session.CopyAllHunks(CompareSide.Right);
        await session.SetOptionsAsync(new CompareOptions { IgnoreCase = true });
        Assert.Empty(session.Diff.Hunks);

        await session.UndoAsync();
        Assert.Equal([new DiffHunk(1, 1, 1, 1)], session.Diff.Hunks.ToArray());
        Assert.False(session.IsModified(CompareSide.Right));
    }

    [Fact]
    public async Task MissingFileReportsAnError() => await Assert.ThrowsAsync<FileNotFoundException>(
        () => TextCompareSession.OpenAsync(Path.Combine(_folder, "nope"), Path.Combine(_folder, "nope2"), CompareOptions.Default));

    [Fact]
    public async Task ASideWithoutAFileIsEmptyAndCannotBeEdited()
    {
        string path = Write("new.txt", "a\nb\n"u8.ToArray());
        using var session = await TextCompareSession.OpenAsync("/dev/null", path, CompareOptions.Default);
        Assert.False(session.HasFile(CompareSide.Left));
        Assert.True(session.HasFile(CompareSide.Right));
        Assert.Single(session.Diff.Hunks);
        Assert.False(session.IsChangedOnDisk(CompareSide.Left));
        Assert.Throws<InvalidOperationException>(() => session.CopyAllHunks(CompareSide.Left));
        Assert.Throws<InvalidOperationException>(() => session.CopyHunk(0, CompareSide.Left));

        string? refusal = null;
        var editor = new TextEditor(session);
        editor.Refused += (_, reason) => refusal = reason;
        session.Selection = new TextSelection(CompareSide.Left, default);
        editor.Type("x");
        Assert.Equal("There is no file on this side.", refusal);
        Assert.False(session.IsModified(CompareSide.Left));
    }

    [Fact]
    public async Task ALinkedFileIsNoticedAndSavedBehindTheLink()
    {
        string file = Write("file.txt", "a\n"u8.ToArray());
        string other = Write("other.txt", "b\n"u8.ToArray());
        string link = Path.Combine(_folder, "link.txt");
        try
        {
            File.CreateSymbolicLink(link, file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return; // Windows allows links only to some users.
        }

        using var session = await TextCompareSession.OpenAsync(other, link, CompareOptions.Default);
        Assert.False(session.IsChangedOnDisk(CompareSide.Right));
        session.CopyAllHunks(CompareSide.Right);
        await session.SaveAsync(CompareSide.Right);
        Assert.Equal("b\n", File.ReadAllText(file));
        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.False(session.IsChangedOnDisk(CompareSide.Right));

        File.WriteAllText(file, "changed elsewhere\n");
        Assert.True(session.IsChangedOnDisk(CompareSide.Right));
    }
}
