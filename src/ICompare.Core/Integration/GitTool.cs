using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace ICompare.Core.Integration;

/// <param name="IsInstalled">False if there is no Git on this computer. Then nothing else is known.</param>
/// <param name="IsEnabled">True if Git starts this copy of the program, for differences and for merging.</param>
/// <param name="DiffTool">The tool that Git uses now to show differences, or null if none is set.</param>
/// <param name="MergeTool">The tool that Git uses now to merge, or null if none is set.</param>
public sealed record GitStatus(bool IsInstalled, bool IsEnabled, string? DiffTool = null, string? MergeTool = null)
{
    /// <summary>True if Git starts ICompare, but from another folder or in the way an older version did it.</summary>
    public bool UsesOtherCopy => !IsEnabled && (DiffTool == GitTool.Name || MergeTool == GitTool.Name);
}

/// <summary>
/// Makes "git difftool" and "git mergetool" use this program, by changing the user's own Git settings. The
/// tools that were used before are remembered there and come back when this is undone.
/// </summary>
public sealed class GitTool
{
    internal const string Name = "icompare";

    private const int NotFound = 1;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly Purpose _diff;
    private readonly Purpose _merge;

    /// <param name="executable">The full path of the program.</param>
    public GitTool(string executable)
    {
        // Git runs commands with a shell, on Windows too. Nothing is special inside single quotes, except for the quote itself.
        string program = $"'{(OperatingSystem.IsWindows() ? executable.Replace('\\', '/') : executable).Replace("'", @"'\''")}'";

        // Git has just written the files, so all of them have the same date.
        _diff = new Purpose("diff.tool", $"difftool.{Name}", $"""{program} {StartRequest.ContentsOption} "$LOCAL" "$REMOTE" """.TrimEnd());

        // The program knows better than Git whether all conflicts are decided.
        _merge = new Purpose(
            "merge.tool", $"mergetool.{Name}", $"""{program} {StartRequest.MergeOption} "$LOCAL" "$BASE" "$REMOTE" "$MERGED" """.TrimEnd(), ("trustExitCode", "true"));
    }

    /// <summary>One of the things that Git starts other programs for.</summary>
    /// <param name="ToolKey">The setting with the name of the tool.</param>
    /// <param name="Section">The settings that describe this tool.</param>
    /// <param name="Command">How to start the program.</param>
    private sealed record Purpose(string ToolKey, string Section, string Command, params (string Name, string Value)[] Others)
    {
        public string CommandKey => Section + ".cmd";

        public string PreviousKey => Section + ".previous";
    }

    public async Task<GitStatus> GetStatusAsync()
    {
        if (FindGit() is null) return new GitStatus(false, false);
        string? diffTool = await GetAsync(_diff.ToolKey).ConfigureAwait(false), mergeTool = await GetAsync(_merge.ToolKey).ConfigureAwait(false);
        bool isEnabled = diffTool == Name && mergeTool == Name
            && await GetAsync(_diff.CommandKey).ConfigureAwait(false) == _diff.Command
            && await GetAsync(_merge.CommandKey).ConfigureAwait(false) == _merge.Command;
        return new GitStatus(true, isEnabled, diffTool, mergeTool);
    }

    /// <exception cref="IOException">Git is missing or refused the change.</exception>
    public async Task EnableAsync()
    {
        foreach (var purpose in new[] { _diff, _merge })
        {
            string? previous = await GetAsync(purpose.ToolKey).ConfigureAwait(false);
            await SetAsync(purpose.CommandKey, purpose.Command).ConfigureAwait(false);
            foreach (var (name, value) in purpose.Others) await SetAsync($"{purpose.Section}.{name}", value).ConfigureAwait(false);
            if (previous is not null && previous != Name) await SetAsync(purpose.PreviousKey, previous).ConfigureAwait(false);

            // This comes last, so that Git never uses a tool that is only half set up.
            await SetAsync(purpose.ToolKey, Name).ConfigureAwait(false);
        }
    }

    /// <exception cref="IOException">Git is missing or refused the change.</exception>
    public async Task DisableAsync()
    {
        foreach (var purpose in new[] { _diff, _merge })
        {
            // If the user has chosen another tool in the meantime, that choice stays.
            if (await GetAsync(purpose.ToolKey).ConfigureAwait(false) == Name)
            {
                if (await GetAsync(purpose.PreviousKey).ConfigureAwait(false) is { } previous) await SetAsync(purpose.ToolKey, previous).ConfigureAwait(false);
                else await RunAsync("--unset", purpose.ToolKey).ConfigureAwait(false);
            }

            if (await GetAsync(purpose.CommandKey).ConfigureAwait(false) is not null)
            {
                await RunAsync("--remove-section", purpose.Section).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string?> GetAsync(string key)
    {
        var (exitCode, output, error) = await StartAsync("--get", key).ConfigureAwait(false);
        return exitCode switch
        {
            0 => output.TrimEnd('\r', '\n'),
            NotFound => null,
            _ => throw new IOException($"Git reported an error: {error.Trim()}"),
        };
    }

    private static Task SetAsync(string key, string value) => RunAsync(key, value);

    private static async Task RunAsync(params string[] arguments)
    {
        var (exitCode, _, error) = await StartAsync(arguments).ConfigureAwait(false);
        if (exitCode != 0) throw new IOException($"Git could not change its settings: {error.Trim()}");
    }

    private static async Task<(int ExitCode, string Output, string Error)> StartAsync(params string[] arguments)
    {
        string git = FindGit() ?? throw new IOException("Git was not found on this computer.");
        var start = new ProcessStartInfo(git, ["config", "--global", .. arguments])
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        try
        {
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(Timeout);
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                throw new IOException("Git did not answer.");
            }
        }
        catch (Win32Exception e)
        {
            throw new IOException($"Git could not be started: {e.Message}", e);
        }
    }

    /// <summary>Windows itself would first look in the current folder, where anyone could have put a "git.exe".</summary>
    private static string? FindGit()
    {
        string name = OperatingSystem.IsWindows() ? "git.exe" : "git";
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(folder => folder.Trim('"'))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd"));
        return folders.Where(Path.IsPathFullyQualified).Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);
    }
}
