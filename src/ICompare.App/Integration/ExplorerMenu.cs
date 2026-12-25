using System.IO;
using System.Runtime.InteropServices;
using ICompare.Core;
using ICompare.Core.Integration;
using ICompare.Core.Snapshots;
using Microsoft.Win32;

namespace ICompare.App.Integration;

/// <summary>
/// The entries of ICompare in Explorer's right-click menu. They are kept in the registry of the current user,
/// so no administrator rights are needed.
/// </summary>
/// <param name="executable">The full path of the program that the entries start.</param>
/// <param name="classes">The registry key with the menus, which tests replace.</param>
public sealed class ExplorerMenu(string executable, string classes = @"Software\Classes")
{
    // Explorer shows the entries in alphabetical order of these names.
    internal const string CompareVerb = "ICompare.Compare";
    internal const string CompareToVerb = "ICompare.CompareTo";
    internal const string SelectVerb = "ICompare.Select";

    private const string Files = "*";
    private const string Folders = "Directory";
    private const string TextValue = "MUIVerb";
    private const string LeftPathValue = "LeftPath";
    private const int MaxNameLength = 40;

    // What Windows calls the files that belong to this program.
    private const string SnapshotType = "ICompare.Snapshot";

    private static readonly string[] Kinds = [Files, Folders];

    /// <summary>Files that can be compared with a folder.</summary>
    private static readonly string[] Archives = [@"SystemFileAssociations\.zip", @"SystemFileAssociations\.7z", $@"SystemFileAssociations\{Snapshot.Extension}"];
    private static readonly string[] AllKinds = [.. Kinds, .. Archives];
    private static readonly string[] Verbs = [CompareVerb, CompareToVerb, SelectVerb];

    /// <summary>True if the menu starts this copy of the program.</summary>
    public bool IsEnabled => Kinds.All(kind => ReadCommand(kind) == GetCommand(StartRequest.AddOption));

    /// <summary>True if the menu starts ICompare, but from another folder.</summary>
    public bool UsesOtherCopy => !IsEnabled && Kinds.Any(kind => ReadCommand(kind) is not null);

    /// <summary>What was chosen with "Select left side", or null. Windows forgets it when the user signs out.</summary>
    public string? LeftPath
    {
        get
        {
            foreach (string kind in AllKinds)
            {
                using var key = Registry.CurrentUser.OpenSubKey(GetKey(kind, CompareToVerb));
                if (key?.GetValue(LeftPathValue) is string path) return path;
            }

            return null;
        }
    }

    public void Enable()
    {
        foreach (string kind in Kinds)
        {
            // Explorer starts the program once for every selected item, and the running window puts them together.
            Write(kind, CompareVerb, "Compare in ICompare", "Document", StartRequest.AddOption);
            Write(kind, SelectVerb, "Select left side to compare", "Single", StartRequest.SelectLeftOption);
        }

        WriteSnapshotType();
        NotifyExplorer();
    }

    /// <summary>Adds what the menu did not have when the user turned it on.</summary>
    public void Repair()
    {
        if (!IsEnabled) return;
        using (var key = Registry.CurrentUser.OpenSubKey($@"{classes}\{SnapshotType}\shell\open\command"))
        {
            if (key?.GetValue("") as string == OpenCommand) return;
        }

        WriteSnapshotType();
        NotifyExplorer();
    }

    /// <summary>A double click on a snapshot shows what has changed since then.</summary>
    private void WriteSnapshotType()
    {
        using var type = Registry.CurrentUser.CreateSubKey($@"{classes}\{SnapshotType}");
        type.SetValue("", "Snapshot of a folder");
        using var icon = type.CreateSubKey("DefaultIcon");
        icon.SetValue("", $"\"{executable}\"");
        using var command = type.CreateSubKey(@"shell\open\command");
        command.SetValue("", OpenCommand);
        using var extension = Registry.CurrentUser.CreateSubKey($@"{classes}\{Snapshot.Extension}");
        extension.SetValue("", SnapshotType);
    }

    public void Disable()
    {
        foreach (string kind in Kinds)
        {
            foreach (string verb in Verbs) Registry.CurrentUser.DeleteSubKeyTree(GetKey(kind, verb), throwOnMissingSubKey: false);
        }

        foreach (string name in new[] { SnapshotType, Snapshot.Extension }) Registry.CurrentUser.DeleteSubKeyTree($@"{classes}\{name}", throwOnMissingSubKey: false);
        DeleteCompareTo();
        NotifyExplorer();
    }

    /// <summary>Remembers the left side and adds "Compare with …" to the menu of items that it can be compared with.</summary>
    public void SelectLeft(string path)
    {
        bool isFolder = Directory.Exists(path);
        if (!isFolder && !File.Exists(path)) throw new FileNotFoundException($"'{path}' was not found.");

        DeleteCompareTo();
        foreach (string kind in isFolder ? [Folders, .. Archives] : AnyPath.IsArchive(path) ? Kinds : [Files])
        {
            // Only the entry itself should be gone after signing out. Other programs must be able to add theirs next to it.
            Registry.CurrentUser.CreateSubKey($@"{classes}\{kind}\shell").Dispose();
            using var key = Write(kind, CompareToVerb, GetCompareToText(path), "Single", StartRequest.CompareToLeftOption, RegistryOptions.Volatile);

            // The path is not part of the command, because Windows would replace a "%1" in it.
            key.SetValue(LeftPathValue, path);
        }
    }

    private void DeleteCompareTo()
    {
        foreach (string kind in AllKinds) Registry.CurrentUser.DeleteSubKeyTree(GetKey(kind, CompareToVerb), throwOnMissingSubKey: false);

        // The menus of archives are only there for this entry, unless other programs use them too.
        foreach (string kind in Archives)
        {
            DeleteIfEmpty($@"{classes}\{kind}\shell");
            DeleteIfEmpty($@"{classes}\{kind}");
        }
    }

    private static void DeleteIfEmpty(string path)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(path))
        {
            if (key is null || key.SubKeyCount + key.ValueCount > 0) return;
        }

        Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false);
    }

    internal static string GetCompareToText(string path)
    {
        string name = Path.GetFileName(path.TrimEnd('\\', '/'));
        if (name.Length > MaxNameLength) name = $"{name[..(MaxNameLength / 2)]}…{name[^(MaxNameLength / 2)..]}";

        // A single "&" would underline the next letter.
        return $"Compare with “{name.Replace("&", "&&")}”";
    }

    private RegistryKey Write(string kind, string verb, string text, string selection, string option, RegistryOptions options = RegistryOptions.None)
    {
        var key = Registry.CurrentUser.CreateSubKey(GetKey(kind, verb), writable: true, options);
        key.SetValue(TextValue, text);
        key.SetValue("Icon", $"\"{executable}\"");
        key.SetValue("MultiSelectModel", selection);
        using var command = key.CreateSubKey("command", writable: true, options);
        command.SetValue("", GetCommand(option));
        return key;
    }

    private string OpenCommand => $"\"{executable}\" \"%1\"";

    private string GetCommand(string option) => $"\"{executable}\" {option} \"%1\"";

    private string? ReadCommand(string kind)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{GetKey(kind, CompareVerb)}\command");
        return key?.GetValue("") as string;
    }

    private string GetKey(string kind, string verb) => $@"{classes}\{kind}\shell\{verb}";

    private static void NotifyExplorer()
    {
        const int associationsChanged = 0x08000000;
        SHChangeNotify(associationsChanged, 0, 0, 0);
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
}
