using ICompare.Core.Diff;
using ICompare.Core.Folders;
using ICompare.Core.Servers;

namespace ICompare.Core.Settings;

public enum Theme
{
    /// <summary>Light or dark, whichever is chosen in Windows.</summary>
    System,
    Light,
    Dark,
}

/// <summary>What to do when the user wants the contents of selected files compared.</summary>
public sealed record ContentSettings
{
    /// <summary>True to ask how to compare.</summary>
    public bool IsAsked { get; init; } = true;

    public ContentOptions Options { get; init; } = new();

    /// <summary>True to show the result in a window.</summary>
    public bool ShowsResult { get; init; }
}

public enum ReportFormat
{
    /// <summary>A web page in a single file.</summary>
    Html,
    Pdf,

    /// <summary>Paper.</summary>
    Print,
}

public enum PaperSize
{
    A4,
    Letter,
}

/// <summary>What the last report was like.</summary>
public sealed record ReportSettings
{
    public ReportFormat Format { get; init; }

    /// <summary>True for everything, false for only the differences.</summary>
    public bool ShowsAll { get; init; }

    /// <summary>Null as long as the user has not chosen one.</summary>
    public PaperSize? Paper { get; init; }

    /// <summary>Both sides have more room next to each other if this is false.</summary>
    public bool IsPortrait { get; init; }

    public bool OpensAfterwards { get; init; } = true;
}

/// <summary>What the user chose, apart from what is kept in Windows or Git.</summary>
public sealed record UserSettings
{
    public Theme Theme { get; init; }

    /// <summary>True to ask GitHub once a day for a newer version.</summary>
    public bool ChecksForUpdates { get; init; } = true;

    /// <summary>True to show comments, texts and other parts of code in colour.</summary>
    public bool ColoursCode { get; init; } = true;

    /// <summary>True to look for mistakes in open JSON, XML, CSS, JavaScript and HTML files.</summary>
    public bool FindsProblems { get; init; } = true;

    /// <summary>What does not count, as long as unimportant differences are ignored.</summary>
    public UnimportantText Unimportant { get; init; } = new();

    /// <summary>True to ignore unimportant differences in new text comparisons.</summary>
    public bool IgnoresUnimportant { get; init; }

    public ContentSettings Contents { get; init; } = new();

    public ReportSettings Report { get; init; } = new();

    /// <summary>What the lists of folder comparisons show next to the names.</summary>
    public IReadOnlyList<FolderColumn> FolderColumns { get; init; } = Folders.FolderColumns.Usual;

    /// <summary>Servers that the user has signed in to. Passwords are kept elsewhere.</summary>
    public IReadOnlyList<SavedServer> Servers { get; init; } = [];
}

/// <summary>Remembers the settings of the user.</summary>
public sealed class SettingsFile(string path)
{
    private readonly JsonFile<UserSettings> _file = new(path);

    /// <summary>Raised after this object changed the settings, on the same thread.</summary>
    public event EventHandler? Changed;

    /// <summary>The file of the current user.</summary>
    public static SettingsFile Default { get; } =
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ICompare", "settings.json"));

    /// <summary>The path of another file in the same folder.</summary>
    internal string GetPath(string name) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, name);

    /// <summary>Returns the usual settings if there are none, or if they cannot be read.</summary>
    public UserSettings Read()
    {
        var settings = _file.Read();
        var contents = settings.Contents ?? new ContentSettings();
        var unimportant = settings.Unimportant ?? new UnimportantText();
        return settings with
        {
            Unimportant = unimportant with { Patterns = unimportant.Patterns ?? "" },
            Report = settings.Report ?? new ReportSettings(),
            FolderColumns = Folders.FolderColumns.Clean(settings.FolderColumns),
            Contents = contents with { Options = contents.Options ?? new ContentOptions() },
            Servers = [.. (settings.Servers ?? []).Where(server => server is { Address: not null, User: not null, KeyFile: not null, Folder: not null })],
        };
    }

    /// <summary>Changes some of the settings and keeps the others.</summary>
    /// <exception cref="IOException">The settings cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">The settings cannot be saved.</exception>
    public void Change(Func<UserSettings, UserSettings> change)
    {
        _file.Change(change);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
