using System.Diagnostics;
using System.Globalization;

namespace ICompare.Core.Folders;

/// <summary>What a program or library says about itself. Texts are empty if it does not say it.</summary>
public sealed record FileVersion(string Version, string ProductVersion, string Description, string Company)
{
    private const int MaxLength = 200;

    // Files that are still in the cloud have one of these, and would be downloaded by a look into them.
    private const FileAttributes InTheCloud = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    // Everything else would have to be opened only to learn that there is nothing.
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".ocx", ".cpl", ".scr", ".drv", ".mui", ".ax", ".acm", ".com", ".efi", ".fon", ".ime", ".node", ".pyd", ".rll", ".tlb", ".tsp", ".winmd", ".xll",
    }.GetAlternateLookup<ReadOnlySpan<char>>();

    public static FileVersion None { get; } = new("", "", "", "");

    /// <summary>True if a file can have a version, going by its name.</summary>
    internal static bool IsPossible(string name, in FileDetails details) =>
        !details.IsLink && (details.Attributes & InTheCloud) == 0 && Extensions.Contains(Path.GetExtension(name.AsSpan()));

    /// <summary>Returns <see cref="None"/> if there is no version, or if the file cannot be read.</summary>
    internal static FileVersion Read(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);

            // Some programs have only a text, and the one of Windows itself has the name of its build behind the number.
            string number = GetNumber(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            string product = GetNumber(info.ProductMajorPart, info.ProductMinorPart, info.ProductBuildPart, info.ProductPrivatePart);
            var version = new FileVersion(
                number.Length > 0 ? number : Clean(info.FileVersion), Clean(info.ProductVersion) is { Length: > 0 } text ? text : product,
                Clean(info.FileDescription), Clean(info.CompanyName));
            return version == None ? None : version;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return None;
        }
    }

    private static string GetNumber(int major, int minor, int build, int revision) =>
        (major | minor | build | revision) == 0 ? "" : string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{build}.{revision}");

    /// <summary>These texts are often filled up with spaces, and nothing prevents line breaks in them.</summary>
    private static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        text = string.Concat(text.Select(letter => char.IsControl(letter) ? ' ' : letter)).Trim();
        return text.Length <= MaxLength ? text : text[..MaxLength];
    }

    /// <summary>Compares two versions number by number, because 1.10 is newer than 1.9. No version comes before every other one.</summary>
    public static int Compare(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0) return left.Length.CompareTo(right.Length);
        int a = 0, b = 0;
        while (ReadNumber(left, ref a, out ulong one) | ReadNumber(right, ref b, out ulong other))
        {
            // "1.2" and "1.2.0" are the same.
            if (one != other) return one.CompareTo(other);
        }

        // "2.0-beta" is older than "2.0". What comes after a plus only says how it was made.
        ReadOnlySpan<char> rest = GetRest(left, a), otherRest = GetRest(right, b);
        if (rest.Length == 0 || otherRest.Length == 0) return Rank(rest).CompareTo(Rank(otherRest));
        return Math.Sign(rest.CompareTo(otherRest, StringComparison.OrdinalIgnoreCase));

        static int Rank(ReadOnlySpan<char> rest) => rest.Length == 0 ? 1 : rest[0] == '-' ? 0 : 2;

        static bool ReadNumber(string text, ref int position, out ulong number)
        {
            number = 0;
            int start = position > 0 && position < text.Length && text[position] == '.' ? position + 1 : position;
            int end = start;
            while (end < text.Length && char.IsAsciiDigit(text[end]) && end - start < 18) number = number * 10 + (ulong)(text[end++] - '0');
            if (end == start || (position > 0 && start == position)) return false;
            position = end;
            return true;
        }

        static ReadOnlySpan<char> GetRest(string text, int position)
        {
            var rest = text.AsSpan(position);
            int plus = rest.IndexOf('+');
            return (plus < 0 ? rest : rest[..plus]).Trim();
        }
    }
}
