using ICompare.Core.Integration;
using ICompare.Core.Text;

namespace ICompare.Core.Tests.Integration;

public class StartRequestTests
{
    private static string Full(string path) => Path.GetFullPath(path);

    [Fact]
    public void UnderstandsPaths()
    {
        Assert.Equal(new StartRequest(StartAction.Open), StartRequest.Parse([]));
        Assert.Equal(new StartRequest(StartAction.Open, Full("a.txt")), StartRequest.Parse(["a.txt"]));
        Assert.Equal(new StartRequest(StartAction.Open, Full("a.txt"), Full("sub/b.txt")), StartRequest.Parse(["a.txt", "sub/b.txt"]));
        Assert.Equal(new StartRequest(StartAction.Open, Full("a"), Full("b"), ReadsContents: true), StartRequest.Parse(["--contents", "a", "b"]));
        Assert.Equal(new StartRequest(StartAction.Open, "", Full("b")), StartRequest.Parse(["", "b"]));
    }

    [Theory]
    [InlineData("nul")]
    [InlineData("NUL")]
    [InlineData("/dev/null")]
    [InlineData(@"\\.\nul")]
    public void UnderstandsTheNullDeviceOfGit(string path) =>
        Assert.Equal((NoFile.Path, Full("new.txt")), (StartRequest.Parse([path, "new.txt"]).Left, StartRequest.Parse([path, "new.txt"]).Right));

    [Fact]
    public void UnderstandsOptions()
    {
        Assert.Equal(new StartRequest(StartAction.Add, Full("a.txt")), StartRequest.Parse(["--add", "a.txt"]));
        Assert.Equal(new StartRequest(StartAction.SelectLeft, Full("a.txt")), StartRequest.Parse(["--select-left", "a.txt"]));
        Assert.Equal(new StartRequest(StartAction.CompareToLeft, Full("a.txt")), StartRequest.Parse(["--compare-to-left", "a.txt"]));
        Assert.Equal(StartAction.EnableExplorer, StartRequest.Parse(["--enable", "explorer"]).Action);
        Assert.Equal(StartAction.DisableExplorer, StartRequest.Parse(["--disable", "explorer"]).Action);
        Assert.Equal(StartAction.EnableGit, StartRequest.Parse(["--enable", "git"]).Action);
        Assert.Equal(StartAction.DisableGit, StartRequest.Parse(["--disable", "git"]).Action);
        Assert.Equal(new StartRequest(StartAction.ShowHelp), StartRequest.Parse(["--help"]));
    }

    [Theory]
    [InlineData("a", "b", "c")]
    [InlineData("--add")]
    [InlineData("--add", "a", "b")]
    [InlineData("--enable", "word")]
    [InlineData("--unknown")]
    [InlineData("a\0b")]
    public void ExplainsMistakes(params string[] args)
    {
        var request = StartRequest.Parse(args);
        Assert.Equal(StartAction.ShowHelp, request.Action);
        Assert.False(string.IsNullOrEmpty(request.Error));
    }
}
