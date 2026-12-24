using System.Text;

namespace ICompare.Core.Documents;

/// <summary>
/// Collects the paragraphs of a document. What cannot be seen, like the kind of a space or an empty paragraph,
/// is left out, because it would show up as a difference that nobody understands.
/// </summary>
internal sealed class ParagraphList
{
    // Text files can be larger, but not what is held in memory.
    private const long MaxSize = 1L << 30;

    private readonly List<string> _lines = [];
    private long _size;

    public IReadOnlyList<string> Lines => _lines;

    /// <summary>Adds a paragraph, unless there is nothing in it.</summary>
    public void Add(string text) => AddClean(Clean(text));

    /// <summary>Adds a row of a table.</summary>
    public void AddRow(IEnumerable<string> cells) => AddClean(string.Join('\t', cells.Select(Clean)).TrimEnd('\t'));

    public void AddRange(ParagraphList other)
    {
        foreach (string line in other._lines) AddClean(line);
    }

    public void Clear() => _lines.Clear();

    /// <summary>Adds what is printed on many pages, each line only once and without page numbers.</summary>
    public void AddMargins(IEnumerable<string> lines) => AddSection("Headers and footers", lines.Distinct().Where(line => line.Trim('#', '\t', ' ').Length > 0));

    /// <summary>Adds what was filled in.</summary>
    public void AddForm(IEnumerable<string> lines) => AddSection("Form fields", lines.Select(line => Clean(line.ReplaceLineEndings(" "))));

    /// <summary>Adds what is not part of the text itself.</summary>
    private void AddSection(string title, IEnumerable<string> lines)
    {
        bool isFirst = true;
        foreach (string line in lines)
        {
            if (isFirst) AddClean($"— {title} —");
            isFirst = false;
            AddClean(line);
        }
    }

    public byte[] ToUtf8() => Encoding.UTF8.GetBytes(string.Join('\n', _lines));

    private void AddClean(string line)
    {
        if (line.AsSpan().Trim().IsEmpty) return;
        _size += line.Length;
        if (_size > MaxSize) throw new NotSupportedException("The document has too much text.");
        _lines.Add(line);
    }

    /// <summary>Makes text comparable that different programs wrote.</summary>
    internal static string Clean(string text)
    {
        if (!text.AsSpan().ContainsAnyExceptInRange(' ', '~') && !text.Contains("   ", StringComparison.Ordinal)) return text.Trim();

        var output = new StringBuilder(text.Length);
        int spaces = 0;
        foreach (char c in text)
        {
            // Tabs only move the text that follows, so a small gap is enough.
            if (char.IsWhiteSpace(c))
            {
                spaces = c == '\t' ? 2 : Math.Min(spaces + 1, 2);
                continue;
            }

            if (IsInvisible(c)) continue;
            if (output.Length > 0) output.Append(' ', spaces);
            spaces = 0;
            if (c is >= '\uFB00' and <= '\uFB06') output.Append(c.ToString().Normalize(NormalizationForm.FormKC));
            else if (char.IsSurrogate(c) || !char.IsControl(c)) output.Append(c);
        }

        string cleaned = output.ToString();
        try
        {
            return cleaned.IsNormalized() ? cleaned : cleaned.Normalize();
        }
        catch (ArgumentException)
        {
            // Half of a character that takes up two. It cannot be shown either.
            return new string([.. cleaned.Where(c => !char.IsSurrogate(c))]);
        }

        // Places where a word may be broken, and marks at the start of files.
        static bool IsInvisible(char c) => c is '\xAD' or '\u200B' or '\u2060' or '\uFEFF';
    }
}
