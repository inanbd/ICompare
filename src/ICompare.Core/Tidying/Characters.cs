using System.Globalization;

namespace ICompare.Core.Tidying;

/// <summary>Knows the characters that nobody can see.</summary>
internal static class Characters
{
    /// <summary>
    /// True for characters that look like a space or like nothing. In a tidy text they are written in the way that shows
    /// them, whatever way the file used.
    /// </summary>
    public static bool IsInvisible(char c) => c switch
    {
        ' ' => false,
        < ' ' or '\x7F' => true,
        < '\x7F' => false,
        _ => char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.SpaceSeparator
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator,
    };

    /// <summary>True for the characters that separate words in all languages here. Others, such as spaces that do not break, are text.</summary>
    public static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';
}
