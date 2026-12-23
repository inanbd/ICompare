using System.Diagnostics;
using ICompare.Core.Integration;

namespace ICompare.Core.Tests.Integration;

/// <summary>Uses the real Git, with a settings file of its own.</summary>
public sealed class GitToolTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-git").FullName;
    private readonly string? _original = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
    private readonly string _config;

    public GitToolTests()
    {
        _config = Path.Combine(_folder, "settings");
        File.WriteAllText(_config, "[user]\n\tname = Somebody\n");
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", _config);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", _original);
        foreach (string file in Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_folder, recursive: true);
    }

    private string Git(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = _folder, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        var error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error.Result);
        return output.TrimEnd();
    }

    [Fact]
    public async Task TurnsOnAndOffWithoutATrace()
    {
        string before = File.ReadAllText(_config);
        var tool = new GitTool(Path.Combine(_folder, "ICompare.exe"));
        Assert.Equal(new GitStatus(true, false), await tool.GetStatusAsync());

        await tool.EnableAsync();
        await tool.EnableAsync();
        Assert.Equal(new GitStatus(true, true, "icompare", "icompare"), await tool.GetStatusAsync());
        Assert.Equal("Somebody", Git("config", "--global", "user.name"));

        // The first version knew nothing about merging.
        Git("config", "--global", "--unset", "merge.tool");
        Assert.True(await tool.GetStatusAsync() is { IsEnabled: false, UsesOtherCopy: true });
        await tool.EnableAsync();

        // Another copy of the program is not mistaken for this one.
        var status = await new GitTool("/elsewhere/ICompare.exe").GetStatusAsync();
        Assert.True(status is { IsEnabled: false, UsesOtherCopy: true });

        await tool.DisableAsync();
        await tool.DisableAsync();
        Assert.Equal(new GitStatus(true, false), await tool.GetStatusAsync());
        Assert.Equal(before, File.ReadAllText(_config).Replace("[diff]\n", "").Replace("[merge]\n", ""));
    }

    [Fact]
    public async Task BringsBackThePreviousTool()
    {
        Git("config", "--global", "diff.tool", "vimdiff");
        Git("config", "--global", "merge.tool", "kdiff3");
        var tool = new GitTool("/ICompare.exe");
        Assert.Equal(new GitStatus(true, false, "vimdiff", "kdiff3"), await tool.GetStatusAsync());
        await tool.EnableAsync();
        await tool.EnableAsync();
        await tool.DisableAsync();
        Assert.Equal(new GitStatus(true, false, "vimdiff", "kdiff3"), await tool.GetStatusAsync());

        // A tool that was chosen later is not touched.
        await tool.EnableAsync();
        Git("config", "--global", "diff.tool", "meld");
        await tool.DisableAsync();
        Assert.Equal(new GitStatus(true, false, "meld", "kdiff3"), await tool.GetStatusAsync());
        Assert.DoesNotContain("icompare", File.ReadAllText(_config));
    }

    [Fact]
    public async Task ReportsWhatGitSays()
    {
        File.WriteAllText(_config, "[broken");
        var error = await Assert.ThrowsAsync<IOException>(() => new GitTool("/ICompare.exe").EnableAsync());
        Assert.Contains("config", error.Message);
        Assert.Equal("[broken", File.ReadAllText(_config));
    }

    /// <summary>Makes a repository and a program that writes down its arguments, and tells Git to use it.</summary>
    /// <param name="action">What else the program does.</param>
    /// <returns>The file with one line for every start.</returns>
    private async Task<string> EnableAsync(string action)
    {
        // A name with everything that means something to a shell.
        string log = Path.Combine(_folder, "log"), program = Path.Combine(_folder, "it's $HOME \"I\" `Compare`");
        File.WriteAllText(program, $"#!/bin/sh\nprintf '%s|' \"$@\" >> '{log}'\necho >> '{log}'\n{action}\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        await new GitTool(program).EnableAsync();
        Git("init", "-q");
        Git("config", "user.email", "somebody@example.com");
        return log;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GitTrustsTheProgramAboutConflicts(bool isMerged)
    {
        if (OperatingSystem.IsWindows()) return; // Tested with the real program in the workflow.

        string log = await EnableAsync(isMerged ? "cat \"$4\" > \"$5\"" : "echo unfinished > \"$5\"; exit 1");
        string file = Path.Combine(_folder, "a b.txt");
        void Commit(string text)
        {
            File.WriteAllText(file, text);
            Git("add", "a b.txt");
            Git("commit", "-q", "-m", text);
        }

        Commit("base");
        Git("checkout", "-q", "-b", "other");
        Commit("theirs");
        Git("checkout", "-q", "-");
        Commit("ours");
        Assert.ThrowsAny<Exception>(() => Git("merge", "-q", "other"));
        if (isMerged) Git("mergetool");
        else Assert.ThrowsAny<Exception>(() => Git("mergetool"));

        var call = StartRequest.Parse(Assert.Single(File.ReadAllLines(log)).TrimEnd('|').Split('|'));
        Assert.Equal((StartAction.Merge, "a b.txt"), (call.Action, Path.GetFileName(call.Output)));
        Assert.Contains("_LOCAL_", call.Left);
        Assert.Contains("_BASE_", call.Base);
        Assert.Contains("_REMOTE_", call.Right);
        Assert.Equal(isMerged ? "" : "a b.txt", Git("diff", "--name-only", "--diff-filter=U"));
    }

    [Fact]
    public async Task GitStartsTheProgramWithBothSides()
    {
        if (OperatingSystem.IsWindows()) return; // Tested with the real program in the workflow.

        string log = await EnableAsync("exit 0");
        File.WriteAllText(Path.Combine(_folder, "a b.txt"), "one");
        File.WriteAllText(Path.Combine(_folder, "gone.txt"), "one");
        Git("add", "a b.txt", "gone.txt");
        Git("commit", "-q", "-m", "x");
        File.WriteAllText(Path.Combine(_folder, "a b.txt"), "two");
        File.Delete(Path.Combine(_folder, "gone.txt"));
        Git("difftool", "-y");

        var calls = File.ReadAllLines(log).Select(line => StartRequest.Parse(line.TrimEnd('|').Split('|'))).ToList();
        Assert.Equal(2, calls.Count);
        Assert.All(calls, call => Assert.True(call.ReadsContents));
        Assert.Equal("a b.txt", Path.GetFileName(calls[0].Right));
        Assert.Equal(("gone.txt", "nul"), (Path.GetFileName(calls[1].Left), calls[1].Right));

        File.Delete(log);
        Git("difftool", "-y", "-d");
        var folders = StartRequest.Parse(Assert.Single(File.ReadAllLines(log)).TrimEnd('|').Split('|'));
        Assert.True(folders is { Action: StartAction.Open, ReadsContents: true, Left.Length: > 0, Right.Length: > 0 });
    }
}
