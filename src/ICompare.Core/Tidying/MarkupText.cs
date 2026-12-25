using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;

namespace ICompare.Core.Tidying;

/// <summary>What to do with spaces, tabs and line breaks in a text.</summary>
internal enum SpaceMode
{
    Keep,

    /// <summary>All between two words is the same as one space.</summary>
    Collapse,

    /// <summary>Only where there is a line break. Everything else can have a meaning.</summary>
    CollapseBreaks,
}

/// <summary>Writes the text of web pages and XML files in the shortest way: "&amp;#233;", "&amp;eacute;" and "é" are the same.</summary>
internal static class MarkupText
{
    private const int MaxReferenceLength = 40;

    private static readonly (string Name, string Character)[] Unfinished = [("amp", "&"), ("lt", "<"), ("gt", ">"), ("quot", "\""), ("nbsp", "\xA0"), ("copy", "©"), ("reg", "®")];

    private static readonly SearchValues<char> Special = SearchValues.Create([.. Enumerable.Range(0, 0x20).Select(i => (char)i), '&', '<', '"', ' ', '\x7F']);

    /// <param name="isValue">True for the value of an attribute, which is in double quotes.</param>
    public static void Append(StringBuilder result, ReadOnlySpan<char> text, SpaceMode mode, bool isHtml, bool isValue)
    {
        for (int i = 0; i < text.Length;)
        {
            char c = text[i];
            if (Characters.IsSpace(c))
            {
                int end = i + 1;
                while (end < text.Length && Characters.IsSpace(text[end])) end++;
                var space = text[i..end];
                if (mode == SpaceMode.Collapse || (mode == SpaceMode.CollapseBreaks && space.Contains('\n'))) result.Append(' ');
                else result.Append(space);
                i = end;
            }
            else if (c == '&' && ReadReference(text[i..], isHtml, isValue, out int length) is { } decoded)
            {
                // A space that was written like this is not a part of the layout.
                foreach (char part in decoded) AppendCharacter(part, text[(i + length)..], isWritten: true);
                i += length;
            }
            else
            {
                AppendCharacter(c, text[(i + 1)..], isWritten: false);
                i++;
            }

            if (i >= text.Length) return;
            int plain = text[i..].IndexOfAny(Special);
            var rest = plain < 0 ? text[i..] : text.Slice(i, plain);
            int visible = 0;
            while (visible < rest.Length && !(rest[visible] >= '\x80' && Characters.IsInvisible(rest[visible]))) visible++;
            result.Append(rest[..visible]);
            i += visible;
        }

        void AppendCharacter(char c, ReadOnlySpan<char> next, bool isWritten)
        {
            char following = next.IsEmpty ? ' ' : next[0];
            if (c == '&') result.Append(!isHtml || isWritten || char.IsAsciiLetterOrDigit(following) || following == '#' ? GetAmpersand(following) : "&");
            else if (c == '<' && !isValue) result.Append(!isHtml || char.IsAsciiLetter(following) || following is '/' or '!' or '?' ? "&lt;" : "<");
            else if (c == '<' && !isHtml) result.Append("&lt;");
            else if (c == '"' && isValue) result.Append("&quot;");
            else if (c == '\xA0' && isHtml) result.Append("&nbsp;");
            else if (Characters.IsInvisible(c) || (isWritten && c == ' ')) result.Append(CultureInfo.InvariantCulture, $"&#x{(int)c:X};");
            else result.Append(c);
        }

        // In a web page, "&" is only special if something follows it that looks like a name.
        string GetAmpersand(char following) => !isHtml || char.IsAsciiLetterOrDigit(following) || following == '#' ? "&amp;" : "&";
    }

    public static string Format(ReadOnlySpan<char> text, SpaceMode mode, bool isHtml, bool isValue)
    {
        var result = new StringBuilder(text.Length);
        Append(result, text, mode, isHtml, isValue);
        return result.ToString();
    }

    /// <summary>Removes the layout around a text. Spaces without a line break stay, because they can have a meaning.</summary>
    public static ReadOnlySpan<char> TrimBreaks(ReadOnlySpan<char> text)
    {
        int start = 0, end = text.Length;
        while (start < end && Characters.IsSpace(text[start])) start++;
        if (!text[..start].Contains('\n')) start = 0;
        while (end > start && Characters.IsSpace(text[end - 1])) end--;
        return text[end..].Contains('\n') ? text[start..end] : text[start..];
    }

    public static bool IsBlank(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (!Characters.IsSpace(c)) return false;
        }

        return true;
    }

    /// <summary>The characters that something like "&amp;lt;" stands for, or null if nobody knows.</summary>
    private static string? ReadReference(ReadOnlySpan<char> text, bool isHtml, bool isValue, out int length)
    {
        length = text[..Math.Min(text.Length, MaxReferenceLength)].IndexOf(';') + 1;
        if (length >= 3 && Decode(text, isHtml, length) is { } decoded) return decoded;
        if (!isHtml || isValue) return null;

        // Some old ones do not need a semicolon.
        foreach (var (name, character) in Unfinished)
        {
            if (!text[1..].StartsWith(name)) continue;
            length = name.Length + 1;
            return character;
        }

        return null;
    }

    private static string? Decode(ReadOnlySpan<char> text, bool isHtml, int length)
    {
        var name = text[1..(length - 1)];
        if (name[0] == '#')
        {
            bool isHex = name.Length > 1 && name[1] is 'x' or 'X';
            bool isNumber = int.TryParse(name[(isHex ? 2 : 1)..], isHex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out int code);
            return isNumber && Rune.TryCreate(code, out var rune) ? rune.ToString() : null;
        }

        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c)) return null;
        }

        if (isHtml)
        {
            string reference = text[..length].ToString();
            return WebUtility.HtmlDecode(reference) is var decoded && decoded != reference ? decoded : null;
        }

        return name switch { "lt" => "<", "gt" => ">", "amp" => "&", "quot" => "\"", "apos" => "'", _ => null };
    }
}
