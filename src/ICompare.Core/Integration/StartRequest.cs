using ICompare.Core.Text;

namespace ICompare.Core.Integration;

public enum StartAction
{
    /// <summary>Open a window with up to two paths. The program ends when the window is closed, which Git waits for.</summary>
    Open,

    /// <summary>Compare a path with the next one that is added. Explorer starts the program once for every selected item.</summary>
    Add,

    /// <summary>Remember a path as the left side, without opening a window.</summary>
    SelectLeft,

    /// <summary>Compare the remembered path with this one.</summary>
    CompareToLeft,

    EnableExplorer,
    DisableExplorer,
    EnableGit,
    DisableGit,
    ShowHelp,
}

/// <summary>What the command line asks for.</summary>
/// <param name="Left">The first path, always absolute, or empty.</param>
/// <param name="ReadsContents">Compare folders by the contents of all files, and not by size and date.</param>
/// <param name="Error">What is wrong with the command line, together with <see cref="StartAction.ShowHelp"/>.</param>
public sealed record StartRequest(StartAction Action, string Left = "", string Right = "", bool ReadsContents = false, string? Error = null)
{
    public const string AddOption = "--add";
    public const string SelectLeftOption = "--select-left";
    public const string CompareToLeftOption = "--compare-to-left";
    public const string ContentsOption = "--contents";

    public const string Help = """
        ICompare.exe [--contents] [left] [right]
            Compare two files or two folders. The program ends when the window is closed.
            --contents reads all files in folders instead of relying on size and date.

        ICompare.exe --enable explorer|git
        ICompare.exe --disable explorer|git
            Add ICompare to Explorer's right-click menu, or use it for "git difftool".

        ICompare.exe --select-left path
        ICompare.exe --compare-to-left path
        ICompare.exe --add path
            Used by the right-click menu.
        """;

    public static StartRequest Parse(IReadOnlyList<string> args)
    {
        try
        {
            return args.Count > 0 && args[0].StartsWith("--", StringComparison.Ordinal) ? ParseOption(args) : ParsePaths(args, false);
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
        {
            return Fail(e.Message);
        }
    }

    private static StartRequest ParseOption(IReadOnlyList<string> args)
    {
        string option = args[0];
        if (option == ContentsOption) return ParsePaths([.. args.Skip(1)], true);
        if (option == "--help") return new StartRequest(StartAction.ShowHelp);
        if (args.Count != 2) return Fail($"'{option}' is unknown, or needs exactly one value.");
        return (option, args[1]) switch
        {
            (AddOption, var path) => new StartRequest(StartAction.Add, GetFullPath(path)),
            (SelectLeftOption, var path) => new StartRequest(StartAction.SelectLeft, GetFullPath(path)),
            (CompareToLeftOption, var path) => new StartRequest(StartAction.CompareToLeft, GetFullPath(path)),
            ("--enable", "explorer") => new StartRequest(StartAction.EnableExplorer),
            ("--disable", "explorer") => new StartRequest(StartAction.DisableExplorer),
            ("--enable", "git") => new StartRequest(StartAction.EnableGit),
            ("--disable", "git") => new StartRequest(StartAction.DisableGit),
            _ => Fail($"'{option} {args[1]}' is unknown."),
        };
    }

    private static StartRequest ParsePaths(IReadOnlyList<string> paths, bool readsContents) => paths.Count > 2
        ? Fail("Only two files or folders can be compared.")
        : new StartRequest(StartAction.Open, GetFullPath(paths.ElementAtOrDefault(0)), GetFullPath(paths.ElementAtOrDefault(1)), readsContents);

    private static StartRequest Fail(string error) => new(StartAction.ShowHelp, Error: error);

    /// <summary>Paths are relative to the folder of whoever started the program, and Git uses that.</summary>
    private static string GetFullPath(string? path) =>
        string.IsNullOrWhiteSpace(path) ? "" : NoFile.Is(path) ? NoFile.Path : Path.GetFullPath(path);
}
