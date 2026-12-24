using System.Buffers;

namespace ICompare.Core.Folders;

/// <summary>Knows which names Windows accepts. Archives can contain others, for example from Linux.</summary>
internal static class FileNames
{
    // With a colon, Windows would write to a hidden part of another file.
    private static readonly SearchValues<char> Forbidden = SearchValues.Create([.. Enumerable.Range(0, 32).Select(i => (char)i), .. "<>:\"/\\|?*"]);

    /// <summary>Names of devices, which cannot be used for files, not even with an extension.</summary>
    private static readonly HashSet<string> Devices = new(
        ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", .. "123456789¹²³".SelectMany(digit => new[] { $"COM{digit}", $"LPT{digit}" })],
        StringComparer.OrdinalIgnoreCase);

    public static bool IsValidOnServer(string name) => name is not ("" or "." or "..") && !name.AsSpan().ContainsAny('/', '\0');

    public static bool IsValid(string name)
    {
        // Windows drops dots and spaces at the end, so that another file could be meant.
        if (name.Length is 0 or > 255 || name[^1] is '.' or ' ' || name.AsSpan().ContainsAny(Forbidden)) return false;
        int dot = name.IndexOf('.');
        return !Devices.Contains((dot < 0 ? name : name[..dot]).TrimEnd(' '));
    }
}
