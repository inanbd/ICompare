using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace ICompare.Core.Integration;

/// <param name="IsInstalled">False if there is no Git on this computer. Then nothing else is known.</param>
/// <param name="IsEnabled">True if "git difftool" starts this copy of the program.</param>
/// <param name="Tool">The tool that Git uses now, or null if none is set.</param>
public sealed record GitStatus(bool IsInstalled, bool IsEnabled, string? Tool)
{
    /// <summary>True if Git starts ICompare, but from another folder.</summary>
    public bool UsesOtherCopy => !IsEnabled && Tool == GitDiffTool.Name;
}

/// <summary>
/// Makes "git difftool" use this program, by changing the user's own Git settings. The tool that was used
/// before is remembered there and comes back when this is undone.
/// </summary>
/// <param name="executable">The full path of the program.</param>
public sealed class GitDiffTool(string executable)
{
    internal const string Name = "icompare";

    private const string ToolKey = "diff.tool";
    private const string Section = "difftool." + Name;
    private const string CommandKey = Section + ".cmd";
    private const string PreviousKey = Section + ".previous";
    private const int NotFound = 1;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>Git runs this with a shell, on Windows too.</summary>
    internal string Command
    {
        get
        {
            // Nothing is special inside single quotes, except for the quote itself.
            string path = (OperatingSystem.IsWindows() ? executable.Replace('\\', '/') : executable).Replace("'", @"'\''");

            // Git has just written the files, so all of them have the same date.
            return $"""'{path}' {StartRequest.ContentsOption} "$LOCAL" "$REMOTE" """.TrimEnd();
        }
    }

    public async Task<GitStatus> GetStatusAsync()
    {
        if (FindGit() is null) return new GitStatus(false, false, null);
        string? tool = await GetAsync(ToolKey).ConfigureAwait(false);
        bool isEnabled = tool == Name && await GetAsync(CommandKey).ConfigureAwait(false) == Command;
        return new GitStatus(true, isEnabled, tool);
    }

    /// <exception cref="IOException">Git is missing or refused the change.</exception>
    public async Task EnableAsync()
    {
        string? previous = await GetAsync(ToolKey).ConfigureAwait(false);
        await SetAsync(CommandKey, Command).ConfigureAwait(false);
        if (previous is not null && previous != Name) await SetAsync(PreviousKey, previous).ConfigureAwait(false);

        // This comes last, so that Git never uses a tool that is only half set up.
        await SetAsync(ToolKey, Name).ConfigureAwait(false);
    }

    /// <exception cref="IOException">Git is missing or refused the change.</exception>
    public async Task DisableAsync()
    {
        // If the user has chosen another tool in the meantime, that choice stays.
        if (await GetAsync(ToolKey).ConfigureAwait(false) == Name)
        {
            if (await GetAsync(PreviousKey).ConfigureAwait(false) is { } previous) await SetAsync(ToolKey, previous).ConfigureAwait(false);
            else await RunAsync("--unset", ToolKey).ConfigureAwait(false);
        }

        if (await GetAsync(CommandKey).ConfigureAwait(false) is not null) await RunAsync("--remove-section", Section).ConfigureAwait(false);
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
