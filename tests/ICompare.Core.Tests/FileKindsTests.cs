using ICompare.Core.Text;

namespace ICompare.Core.Tests;

public sealed class FileKindsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Write(string name, params byte[] bytes)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void LooksAtTheContents()
    {
        string text = Write("text.dat", (byte)'a', (byte)'b'), unicode = Write("unicode.txt", 0xFF, 0xFE, (byte)'a', 0);
        string binary = Write("binary.txt", 0x4D, 0x5A, 0x90, 0, 3, 0, 0, 0), empty = Write("empty");
        Assert.Equal(FileKind.Text, FileKinds.Detect(text, unicode));
        Assert.Equal(FileKind.Binary, FileKinds.Detect(binary, binary));
        Assert.Equal(FileKind.Binary, FileKinds.Detect(text, binary));
        Assert.Equal(FileKind.Binary, FileKinds.Detect(empty, binary));
        Assert.Equal(FileKind.Binary, FileKinds.Detect(binary, NoFile.Path));
        Assert.Equal(FileKind.Text, FileKinds.Detect(empty, NoFile.Path));
        Assert.Equal(FileKind.Text, FileKinds.Detect(text, Path.Combine(_folder, "missing")));
    }
}
