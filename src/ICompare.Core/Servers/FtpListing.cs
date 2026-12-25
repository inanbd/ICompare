using System.Globalization;
using System.Text.RegularExpressions;
using ICompare.Core.Folders;

namespace ICompare.Core.Servers;

/// <summary>A line in a list that an FTP server sends.</summary>
/// <param name="Mode">The permissions, if the server tells them.</param>
/// <param name="Target">Where a link leads to, if the server tells it.</param>
/// <param name="HasExactDate">False if the date is only to the minute or worse, and in a time zone that nobody knows.</param>
internal readonly record struct FtpItem(string Name, FileDetails Details, int? Mode, string? Target, bool HasExactDate, bool IsNormal = true);

/// <summary>Understands the lists of FTP servers.</summary>
internal static partial class FtpListing
{
    /// <summary>Reads a line that is made for programs: "type=file;size=12;modify=20260131120000; name".</summary>
    /// <returns>Null for the folder itself and the one around it.</returns>
    public static FtpItem? ParseFacts(string line)
    {
        int space = line.IndexOf(' ');
        if (space < 0) return null;
        string name = line[(space + 1)..], type = "file";
        long size = 0, modified = 0;
        int? mode = null;
        foreach (string fact in line[..space].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = fact.IndexOf('=');
            if (equals < 0) continue;
            string value = fact[(equals + 1)..];
            switch (fact[..equals].ToLowerInvariant())
            {
                case "type":
                    type = value;
                    break;
                case "size":
                    _ = long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out size);
                    break;
                case "modify":
                    modified = ParseTime(value) ?? 0;
                    break;
                case "unix.mode":
                    mode = ParseMode(value);
                    break;
            }
        }

        string kind = type.ToLowerInvariant();
        if (kind is "cdir" or "pdir") return null;
        if (kind == "dir") return new FtpItem(name, new FileDetails(0, modified, FileAttributes.Directory), mode, null, true);
        if (kind.StartsWith("os.unix=slink", StringComparison.Ordinal) || kind.StartsWith("os.unix=symlink", StringComparison.Ordinal))
        {
            int colon = type.IndexOf(':');
            return new FtpItem(name, new FileDetails(0, modified, FileAttributes.ReparsePoint, IsLink: true), mode, colon < 0 || colon == type.Length - 1 ? null : type[(colon + 1)..], true);
        }

        return new FtpItem(name, new FileDetails(size, modified, FileAttributes.Normal), mode, null, true, kind == "file");
    }

    /// <summary>Reads a line that is made for people. It looks like the one of "ls -l" on Linux, or like "dir" on Windows.</summary>
    /// <returns>Null for a line that describes nothing.</returns>
    public static FtpItem? ParseLine(string line, DateTime now)
    {
        if (UnixLine().Match(line) is { Success: true } unix)
        {
            char type = line[0];
            string name = unix.Groups["name"].Value;
            string? target = null;
            if (type == 'l' && name.IndexOf(" -> ", StringComparison.Ordinal) is > 0 and var arrow) (name, target) = (name[..arrow], name[(arrow + 4)..]);
            if (name is "." or "..") return null;
            long size = type == '-' ? long.Parse(unix.Groups["size"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture) : 0;
            var attributes = type switch { 'd' => FileAttributes.Directory, 'l' => FileAttributes.ReparsePoint, _ => FileAttributes.Normal };
            return new FtpItem(name, new FileDetails(size, GetUnixDate(unix, now), attributes, type == 'l'), ParseLetters(unix.Groups["mode"].ValueSpan), target, false, type is '-' or 'd' or 'l');
        }

        if (WindowsLine().Match(line) is { Success: true } windows)
        {
            string name = windows.Groups["name"].Value;
            if (name is "." or "..") return null;
            bool isFolder = !windows.Groups["size"].Success;
            long size = isFolder ? 0 : long.Parse(windows.Groups["size"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
            return new FtpItem(name, new FileDetails(size, GetWindowsDate(windows), isFolder ? FileAttributes.Directory : FileAttributes.Normal), null, null, false);
        }

        return null;
    }

    /// <summary>Reads a date like 20260131120000.5, which is always in UTC.</summary>
    public static long? ParseTime(string text) =>
        text.Length >= 14 && DateTime.TryParseExact(text.AsSpan(0, 14), "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ? time.Ticks : null;

    public static string FormatTime(DateTime utc) => utc.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    private static int? ParseMode(string octal)
    {
        try
        {
            return Convert.ToInt32(octal, 8) & 0xFFF;
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Reads permissions like "rwxr-xr--".</summary>
    private static int ParseLetters(ReadOnlySpan<char> letters)
    {
        int mode = 0;
        for (int i = 0; i < 9; i++)
        {
            char letter = letters[i];
            if (letter is not ('-' or 'S' or 'T')) mode |= 1 << (8 - i);
            if (i % 3 == 2 && letter is 's' or 'S' or 't' or 'T') mode |= 0x800 >> (i / 3);
        }

        return mode;
    }

    private static long GetUnixDate(Match line, DateTime now)
    {
        string time = line.Groups["time"].Value;
        bool hasYear = !time.Contains(':');
        string text = $"{line.Groups["day"].Value} {line.Groups["month"].Value} {(hasYear ? time + " 0:00" : $"{now.Year} {time}")}";
        if (!DateTime.TryParseExact(text, "d MMM yyyy H:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)) return 0;

        // Dates of the last months have no year.
        return (!hasYear && date > now.AddDays(1) ? date.AddYears(-1) : date).Ticks;
    }

    private static long GetWindowsDate(Match line)
    {
        string text = line.Groups["date"].Value + " " + line.Groups["time"].Value;
        string[] formats = ["MM-dd-yy hh:mmtt", "MM-dd-yyyy hh:mmtt", "MM-dd-yy HH:mm", "MM-dd-yyyy HH:mm", "yyyy-MM-dd HH:mm"];
        return DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date.Ticks : 0;
    }

    // Some servers leave out the group, and in others it has spaces. Devices have two numbers instead of a size.
    [GeneratedRegex(@"^[-dlbcpsD](?<mode>[-rwxsStTlL]{9})[.+@]?\s*\d+\s+(\S+\s+)+?((?<size>\d+)|\d+,\s*\d+)\s+(?<month>[^\s\d]\S*)\s+(?<day>\d{1,2})\s+(?<time>\d{4}|\d{1,2}:\d{2}) (?<name>.+)$")]
    private static partial Regex UnixLine();

    [GeneratedRegex(@"^(?<date>\d{2}-\d{2}-(\d{4}|\d{2})|\d{4}-\d{2}-\d{2})\s+(?<time>\d{2}:\d{2}([AP]M)?)\s+(<\w+>|(?<size>\d+))\s+(?<name>.+)$")]
    private static partial Regex WindowsLine();
}
