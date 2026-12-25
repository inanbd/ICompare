namespace ICompare.Core.Checking;

/// <summary>
/// Finds mistakes in style sheets. Browsers never complain about them, they leave out what they do not understand. So
/// only what is built in a wrong way is a mistake, and not a property or a value that nobody knows.
/// </summary>
internal sealed class CssCheck
{
    private readonly WholeText _whole;
    private readonly string _text;
    private readonly int _end;
    private readonly ProblemList _problems;
    private readonly CancellationToken _cancellationToken;
    private int _position;

    private CssCheck(WholeText text, int start, int length, ProblemList problems, CancellationToken cancellationToken) =>
        (_whole, _text, _position, _end, _problems, _cancellationToken) = (text, text.Text, start, start + length, problems, cancellationToken);

    /// <param name="start">Where the styles begin in the text. In a web page, there is something before.</param>
    public static void Run(WholeText text, int start, int length, ProblemList problems, CancellationToken cancellationToken) =>
        new CssCheck(text, start, length, problems, cancellationToken).Run();

    private int Current => _position < _end ? _text[_position] : -1;

    private void Run()
    {
        // Where the blocks begin that are open.
        var blocks = new Stack<int>();
        while (!_problems.IsFull)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            SkipSpace();
            int c = Current;
            if (c < 0)
            {
                if (blocks.TryPeek(out int open)) Add(open, "This { is never closed.");
                return;
            }

            if (c == '}')
            {
                if (!blocks.TryPop(out _)) Add(_position, "This } closes nothing.");
                _position++;
            }
            else if (c == ';')
            {
                _position++;
            }
            else if (IsAt("<!--") || IsAt("-->"))
            {
                // Allowed for historical reasons.
                _position += c == '<' ? 4 : 3;
            }
            else
            {
                ReadItem(blocks);
            }
        }
    }

    /// <summary>Reads a property with its value, or the part of a rule before its block.</summary>
    private void ReadItem(Stack<int> blocks)
    {
        int start = _position, found = _problems.Count;
        bool isCustom = IsAt("--");
        int colon = -1, line = -1, lineStart = -1;
        var item = new List<int>(); // The brackets that are open.
        while (true)
        {
            int c = Current;
            if (item.Count == 0 && (c < 0 || c is ';' or '}' || (c == '{' && !(isCustom && colon >= 0)))) break;
            if (c < 0)
            {
                Add(item[^1], $"This {_text[item[^1]]} is never closed.");
                return;
            }

            switch (c)
            {
                case '"' or '\'':
                    SkipText();
                    continue;
                case '/' when IsAt("/*"):
                    SkipComment();
                    continue;
                case '\\':
                    _position = Math.Min(_position + 1, _end - 1);
                    break;
                case '(' when IsUrl(start):
                    SkipUrl();
                    continue;
                case '(' or '[' or '{':
                    item.Add(_position);
                    break;
                case ')' or ']' or '}':
                    if (item.Count == 0 || GetEnd(_text[item[^1]]) != c)
                    {
                        // A } mostly belongs to the block, so the other one is missing.
                        if (item.Count > 0) Add(item[^1], $"This {_text[item[^1]]} is never closed.");
                        else Add(_position, $"This {(char)c} closes nothing.");
                        item.Clear();
                        if (c == '}') continue;
                    }
                    else
                    {
                        item.RemoveAt(item.Count - 1);
                    }

                    break;
                case ':' when item.Count == 0:
                    if (colon < 0) colon = _position;
                    else if (lineStart > colon && !isCustom && line < 0 && IsPropertyName(lineStart, _position)) line = lineStart;
                    break;
                case '\n':
                    lineStart = _position + 1;
                    break;
            }

            _position++;
        }

        int end = _position;
        while (end > start && char.IsWhiteSpace(_text[end - 1])) end--;

        // After a quote or a bracket that was forgotten, nothing else makes sense.
        bool isRule = _text[start] == '@' || _problems.Count > found;
        if (Current == '{')
        {
            // Something like "color: red" in a line before a rule.
            if (!isRule && colon >= 0 && lineStart > colon && IsPropertyName(start, colon) && FindLineEnd(colon) is var last && IsValue(colon + 1, last))
            {
                Add(last, "A ; is missing.");
            }

            blocks.Push(_position++);
            return;
        }

        if (isRule || end == start) return;
        if (blocks.Count == 0)
        {
            Add(start, $"“{Shorten(start, end)}” has no block in {{ }}.");
        }
        else if (IsAt("//", start))
        {
            Add(start, "// does not start a comment in CSS. Use /* and */ instead.");
        }
        else if (colon < 0)
        {
            Add(start, $"“{Shorten(start, end)}” has no value. It needs a : and what comes after it.");
        }
        else if (!IsPropertyName(start, colon))
        {
            Add(start, $"“{Shorten(start, colon)}” is not the name of a property.");
        }
        else if (!isCustom && IsBlank(colon + 1, end))
        {
            Add(start, $"“{Shorten(start, colon)}” has no value.");
        }
        else if (line >= 0)
        {
            Add(FindLineEnd(colon, line), "A ; is missing.");
        }
    }

    private static char GetEnd(char bracket) => bracket switch { '(' => ')', '[' => ']', _ => '}' };

    /// <summary>The end of the last line that has something in it, before a position.</summary>
    /// <param name="next">The beginning of the line after it, or -1 for the line of the start itself.</param>
    private int FindLineEnd(int start, int next = -1)
    {
        int end = next;
        if (next < 0)
        {
            end = _text.IndexOf('\n', start, _end - start);
            if (end < 0) end = _end;
        }

        while (end > start && char.IsWhiteSpace(_text[end - 1])) end--;
        return end;
    }

    /// <summary>True if there is a value and not a part of a selector, such as "hover" in "a:hover,".</summary>
    private bool IsValue(int start, int end) => char.IsWhiteSpace(_text[start]) && !IsBlank(start, end) && _text[end - 1] is not (',' or '>' or '+' or '~');

    private bool IsBlank(int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            if (!char.IsWhiteSpace(_text[i])) return false;
        }

        return true;
    }

    /// <summary>True if there is nothing but a name, perhaps with a sign that only old browsers accept.</summary>
    private bool IsPropertyName(int start, int end)
    {
        while (start < end && char.IsWhiteSpace(_text[start])) start++;
        while (end > start && char.IsWhiteSpace(_text[end - 1])) end--;
        if (start < end && _text[start] is '*' or '_') start++;
        if (start == end) return false;
        for (int i = start; i < end; i++)
        {
            char c = _text[i];
            if (c == '\\') i++;
            else if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_') && c < '\x80') return false;
        }

        return !char.IsAsciiDigit(_text[start]);
    }

    private string Shorten(int start, int end)
    {
        const int maxLength = 40;
        string text = string.Join(' ', _text[start..Math.Min(end, start + maxLength + 1)].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length > maxLength ? text[..maxLength] + "…" : text;
    }

    private bool IsAt(string text) => IsAt(text, _position);

    private bool IsAt(string text, int position) => string.CompareOrdinal(_text, position, text, 0, text.Length) == 0 && position + text.Length <= _end;

    private void Add(int position, string message) => _problems.Add(_whole.GetPosition(position), message);

    private void SkipSpace()
    {
        while (_position < _end)
        {
            if (char.IsWhiteSpace(_text[_position])) _position++;
            else if (IsAt("/*")) SkipComment();
            else return;
        }
    }

    private void SkipComment()
    {
        int end = _text.IndexOf("*/", _position + 2, _end - _position - 2, StringComparison.Ordinal);
        if (end < 0) Add(_position, "This comment never ends.");
        _position = end < 0 ? _end : end + 2;
    }

    private void SkipText()
    {
        int start = _position++;
        for (; _position < _end; _position++)
        {
            char c = _text[_position];
            if (c == '\\')
            {
                _position++;
            }
            else if (c == '\n')
            {
                break;
            }
            else if (c == _text[start])
            {
                _position++;
                return;
            }
        }

        _position = Math.Min(_position, _end);
        Add(start, "This text has no closing quote.");
    }

    /// <summary>True for "url(" without quotes after it. Then almost everything is part of the address.</summary>
    private bool IsUrl(int start)
    {
        if (_position - 3 < start || !_text.AsSpan(_position - 3, 3).Equals("url", StringComparison.OrdinalIgnoreCase)) return false;
        int i = _position + 1;
        while (i < _end && char.IsWhiteSpace(_text[i])) i++;
        return i < _end && _text[i] is not ('"' or '\'');
    }

    private void SkipUrl()
    {
        int start = _position;
        for (; _position < _end; _position++)
        {
            char c = _text[_position];
            if (c == '\\') _position++;
            else if (c == ')') break;
            else if (c is '\n' or '{' or '}')
            {
                Add(start, "This ( is never closed.");
                return;
            }
        }

        if (_position >= _end) Add(start, "This ( is never closed.");
        _position = Math.Min(_position + 1, _end);
    }
}
