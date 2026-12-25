using System.Buffers;
using System.Text;
using ICompare.Core.Checking;

namespace ICompare.Core.Tidying;

/// <summary>Builds the lines of a tidy text, and remembers where each of them comes from.</summary>
internal sealed class TidyWriter
{
    private const int MaxIndent = 100;

    private static readonly byte[] Spaces = [.. Enumerable.Repeat((byte)' ', MaxIndent * 2)];

    private byte[] _bytes = new byte[4096];
    private int _length;
    private readonly List<int> _sources = [];
    private bool _isInLine;

    /// <summary>How deep the next line is nested.</summary>
    public int Indent { get; set; }

    /// <summary>True if there is something in the current line.</summary>
    public bool IsInLine => _isInLine;

    /// <summary>Ends the current line, if there is something in it.</summary>
    public void Break()
    {
        if (!_isInLine) return;
        Append((byte)'\n');
        _isInLine = false;
    }

    /// <summary>Leaves a line empty, but never the first one, and never two of them.</summary>
    public void Separate(int source)
    {
        Break();
        if (_length == 0 || (_length > 1 && _bytes[_length - 2] == '\n')) return;
        _sources.Add(source);
        Append((byte)'\n');
    }

    /// <summary>Adds text to the current line. It must not have line breaks in it.</summary>
    /// <param name="source">Where it is in the file.</param>
    public void Write(ReadOnlySpan<char> text, int source)
    {
        if (text.IsEmpty) return;
        Start(source, Indent);
        Encode(text);
    }

    /// <summary>Adds text as it is. The lines after its first one are not moved.</summary>
    public void WriteRaw(ReadOnlySpan<char> text, int source)
    {
        while (true)
        {
            int end = text.IndexOf('\n');
            var line = end < 0 ? text : text[..end];
            if (!line.IsEmpty || end >= 0)
            {
                Start(source, 0);
                Encode(line.TrimEnd('\r'));
            }

            if (end < 0) return;
            Append((byte)'\n');
            _isInLine = false;
            text = text[(end + 1)..];
            source += end + 1;
        }
    }

    /// <summary>Adds lines that belong together, such as a long comment. They keep the way they are indented against each other.</summary>
    /// <param name="hasStart">True if the first line starts after something else in the file, so that its indentation is not known.</param>
    public void WriteBlock(ReadOnlySpan<char> text, int source, bool hasStart = true)
    {
        // In a comment, only what is between its signs has an indentation that matters.
        string sign = text.StartsWith("/*") ? "/*" : text.StartsWith("<!--") ? "<!--" : "";
        int common = int.MaxValue, index = 0, margin = 0;
        foreach (var part in text.Split('\n'))
        {
            var line = text[part];
            var content = line.TrimStart();
            if (index == 0 && sign.Length > 0) margin = line.Trim().Length == sign.Length ? 2 : sign.Length + 1;
            if ((index > 0 || !hasStart) && !content.IsEmpty && !IsEdge(content)) common = Math.Min(common, line.Length - content.Length);
            index++;
        }

        index = 0;
        foreach (var part in text.Split('\n'))
        {
            var line = text[part].TrimEnd();
            if (index > 0) EndLine();
            index++;
            if (line.IsEmpty) continue;
            bool isFirst = index == 1 && hasStart, isEdge = !isFirst && IsEdge(line.TrimStart());
            line = isFirst ? line : isEdge ? line.TrimStart() : line[common..];
            Start(source + part.Start.Value, Indent);
            if (!isFirst) Append(Spaces.AsSpan(0, isEdge ? (sign == "/*" ? 1 : 0) : margin));
            Encode(line);
        }

        // The end of the comment, or one of the stars that stand below each other.
        bool IsEdge(ReadOnlySpan<char> line) => sign == "/*" ? line.StartsWith('*') : sign.Length > 0 && line.StartsWith("-->");

        void EndLine()
        {
            if (!_isInLine) _sources.Add(_sources.Count > 0 ? _sources[^1] : 0);
            Append((byte)'\n');
            _isInLine = false;
        }
    }

    /// <param name="text">What the places in the file belong to.</param>
    public TidyText ToText(WholeText text)
    {
        // The last line is not ended, like every other text.
        if (_length > 0 && _bytes[_length - 1] == '\n') _length--;
        int[] lines = new int[_sources.Count], columns = new int[_sources.Count];
        for (int i = 0; i < lines.Length; i++) (lines[i], columns[i]) = text.GetPosition(_sources[i]);
        return new TidyText(_bytes.AsMemory(0, _length), lines, columns);
    }

    private void Start(int source, int indent)
    {
        if (_isInLine) return;
        _isInLine = true;
        _sources.Add(source);
        Append(Spaces.AsSpan(0, Math.Min(indent, MaxIndent) * 2));
    }

    private void Encode(ReadOnlySpan<char> text)
    {
        // One character never needs more than three bytes.
        Reserve((long)text.Length * 3);
        _length += Encoding.UTF8.GetBytes(text, _bytes.AsSpan(_length));
    }

    private void Append(byte value)
    {
        Reserve(1);
        _bytes[_length++] = value;
    }

    private void Append(ReadOnlySpan<byte> values)
    {
        Reserve(values.Length);
        values.CopyTo(_bytes.AsSpan(_length));
        _length += values.Length;
    }

    private void Reserve(long count)
    {
        if (_length + count <= _bytes.Length) return;
        if (_length + count > Array.MaxLength) throw new NotSupportedException("The file is too large to be tidied up.");
        Array.Resize(ref _bytes, (int)Math.Min(Array.MaxLength, Math.Max(_length + count, _bytes.Length * 2L)));
    }
}
