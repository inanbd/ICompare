namespace ICompare.Core.Diff;

/// <summary>
/// Reduces a line to the characters that matter under the given options. A line can be fed in chunks:
/// whitespace that may turn out to be trailing stays in the buffer but outside <see cref="Committed"/>.
/// </summary>
internal sealed class LineNormalizer(CompareOptions options)
{
    private char[] _buffer = new char[1024];
    private int _length;
    private int _committed;
    private bool _inWhitespace;

    /// <summary>The part of the output that no later input can change.</summary>
    public ReadOnlySpan<char> Committed => _buffer.AsSpan(0, _committed);

    public void Reset()
    {
        _length = _committed = 0;
        _inWhitespace = false;
    }

    /// <summary>Forgets the committed output so that a long line does not accumulate in memory.</summary>
    public void DropCommitted()
    {
        _buffer.AsSpan(_committed, _length - _committed).CopyTo(_buffer);
        _length -= _committed;
        _committed = 0;
    }

    public void Append(ReadOnlySpan<char> input)
    {
        if (_buffer.Length - _length < input.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_length + input.Length, (int)Math.Min(_buffer.Length * 2L, Array.MaxLength)));
        }

        int start = _length;
        var output = _buffer.AsSpan();
        switch (options.Whitespace)
        {
            case WhitespaceMode.Exact:
                input.CopyTo(output[_length..]);
                _length += input.Length;
                _committed = _length;
                break;

            case WhitespaceMode.IgnoreTrailing:
                input.CopyTo(output[_length..]);
                int kept = input.TrimEnd().Length;
                if (kept > 0) _committed = _length + kept;
                _length += input.Length;
                break;

            case WhitespaceMode.IgnoreAmount:
                foreach (char c in input)
                {
                    if (!char.IsWhiteSpace(c))
                    {
                        output[_length++] = c;
                        _committed = _length;
                        _inWhitespace = false;
                    }
                    else if (!_inWhitespace)
                    {
                        output[_length++] = ' ';
                        _inWhitespace = true;
                    }
                }

                break;

            case WhitespaceMode.IgnoreAll:
                foreach (char c in input)
                {
                    if (!char.IsWhiteSpace(c)) output[_length++] = c;
                }

                _committed = _length;
                break;
        }

        if (options.IgnoreCase)
        {
            foreach (ref char c in output[start.._length])
            {
                if (char.IsAsciiLetterLower(c)) c = (char)(c & ~0x20);
                else if (c >= 0x80) c = char.ToUpperInvariant(c);
            }
        }
    }
}
