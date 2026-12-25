using System.Collections.Frozen;
using ICompare.Core.Text;

namespace ICompare.Core.Checking;

/// <summary>
/// Finds mistakes in web pages, also in their styles and scripts. Browsers accept everything and guess what was meant.
/// So only what they are likely to guess wrong is a mistake, such as tags that are never closed, and not a missing
/// "&lt;html&gt;".
/// </summary>
internal sealed class HtmlCheck
{
    /// <summary>Elements that never have an end.</summary>
    private static readonly FrozenSet<string> Void = CreateSet("area base br col embed hr img input link meta param source track wbr basefont bgsound frame keygen");

    /// <summary>Elements whose end can be left out.</summary>
    private static readonly FrozenSet<string> Optional =
        CreateSet("html head body p li dt dd rb rt rtc rp optgroup option colgroup caption thead tbody tfoot tr td th");

    /// <summary>Elements that contain only text, whatever it looks like.</summary>
    private static readonly FrozenSet<string> Raw = CreateSet("script style textarea title xmp iframe noembed noframes");

    /// <summary>Elements that end a paragraph, because they cannot be in one.</summary>
    private static readonly FrozenSet<string> EndsParagraph = CreateSet(
        "address article aside blockquote center details dialog dir div dl fieldset figcaption figure footer form h1 h2 h3 h4 h5 h6 header hgroup hr li dt dd "
        + "listing main menu nav ol p plaintext pre search section summary table ul xmp");

    /// <summary>Elements that cannot be in one of their own kind. Where they are, an end was forgotten.</summary>
    private static readonly FrozenSet<string> Single = CreateSet("a button form");

    /// <summary>Elements in which a new paragraph has nothing to do with one around them.</summary>
    private static readonly FrozenSet<string> Boundaries =
        CreateSet("applet button caption html marquee object select table td template th foreignobject desc svg math annotation-xml");

    private readonly WholeText _whole;
    private readonly string _text;
    private readonly ProblemList _problems;
    private readonly CancellationToken _cancellationToken;
    private readonly List<(string Name, int Start)> _open = [];

    /// <summary>How many elements of each kind are open, so that there is no need to look through all of them.</summary>
    private readonly Dictionary<string, int> _counts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Elements that were reported as not closed. If their end follows, it is no other mistake.</summary>
    private readonly List<string> _forgotten = [];
    private int _position;

    /// <summary>What ended the last paragraph.</summary>
    private (string Name, int Start)? _paragraphEnd;

    private HtmlCheck(WholeText text, ProblemList problems, CancellationToken cancellationToken) =>
        (_whole, _text, _problems, _cancellationToken) = (text, text.Text, problems, cancellationToken);

    public static void Run(WholeText text, ProblemList problems, CancellationToken cancellationToken) => new HtmlCheck(text, problems, cancellationToken).Run();

    private static FrozenSet<string> CreateSet(string names) => names.Split(' ').ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private void Run()
    {
        while (!_problems.IsFull)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            int start = _text.IndexOf('<', _position);
            if (start < 0) break;
            _position = start + 1;
            if (IsAt("<!--", start))
            {
                // "<!-->" is a complete comment, too.
                int end = _text.IndexOf("-->", start + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    Add(start, "This comment never ends.");
                    break;
                }

                _position = end + 3;
            }
            else if (IsAt("<![CDATA[", start) && IsInDrawing)
            {
                int end = _text.IndexOf("]]>", start, StringComparison.Ordinal);
                _position = end < 0 ? _text.Length : end + 3;
            }
            else if (start + 1 < _text.Length && _text[start + 1] is '!' or '?')
            {
                int end = _text.IndexOf('>', start);
                _position = end < 0 ? _text.Length : end + 1;
            }
            else if (start + 2 < _text.Length && _text[start + 1] == '/' && char.IsAsciiLetter(_text[start + 2]))
            {
                _position++;
                if (!ReadEnd(start)) break;
            }
            else if (start + 1 < _text.Length && char.IsAsciiLetter(_text[start + 1]))
            {
                if (!ReadStart(start)) break;
            }
        }

        foreach (var (name, start) in _open)
        {
            if (!Optional.Contains(name)) Add(start, $"<{name}> is never closed.");
        }
    }

    private static bool IsSame(string first, string second) => first.Equals(second, StringComparison.OrdinalIgnoreCase);

    private bool IsAt(string text, int position) => string.CompareOrdinal(_text, position, text, 0, text.Length) == 0;

    private void Add(int position, string message) => _problems.Add(_whole.GetPosition(position), message);

    private string ReadName()
    {
        int start = _position;
        while (_position < _text.Length && !char.IsWhiteSpace(_text[_position]) && _text[_position] is not ('/' or '>' or '<')) _position++;
        return _text[start.._position];
    }

    /// <summary>Returns false if nothing can come after it.</summary>
    private bool ReadEnd(int start)
    {
        string name = ReadName();
        int end = _text.IndexOfAny(['>', '<'], _position);
        if (end < 0 || _text[end] == '<')
        {
            Add(start, $"</{name} has no >.");
            _position = end < 0 ? _text.Length : end;
        }
        else
        {
            _position = end + 1;
        }

        Close(name, start);
        return true;
    }

    private void Close(string name, int start)
    {
        // "</br>" is so common that all browsers know what it means, but it is still wrong.
        int index = IsOpen(name) ? _open.FindLastIndex(element => IsSame(element.Name, name)) : -1;
        if (index < 0)
        {
            int forgotten = _forgotten.FindLastIndex(element => IsSame(element, name));
            if (forgotten >= 0) _forgotten.RemoveAt(forgotten);
            else if (Void.Contains(name)) Add(start, $"<{name}> has no end, so there must be no </{name}>.");
            else if (IsSame(name, "p") && _paragraphEnd is { } by) Add(start, $"</p> closes nothing, because <{by.Name}> in line {_whole.GetLineNumber(by.Start)} ended the paragraph.");
            else Add(start, $"</{name}> closes nothing.");
            return;
        }

        for (int i = index + 1; i < _open.Count; i++)
        {
            if (Optional.Contains(_open[i].Name)) continue;
            Add(_open[i].Start, $"<{_open[i].Name}> is not closed before </{name}> in line {_whole.GetLineNumber(start)}.");
            _forgotten.Add(_open[i].Name);
        }

        while (_open.Count > index) Remove(_open.Count - 1);
    }

    /// <summary>Returns false if nothing can come after it.</summary>
    private bool ReadStart(int start)
    {
        string name = ReadName();
        string? type = null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int lastQuote = -1;
        string lastName = "";
        bool closesItself = false;
        while (true)
        {
            while (_position < _text.Length && (char.IsWhiteSpace(_text[_position]) || _text[_position] == '/')) closesItself = _text[_position++] == '/';
            if (_position == _text.Length || _text[_position] == '<')
            {
                // After a quote that was forgotten, this is mostly far away from the mistake.
                if (lastQuote >= 0 && _text.IndexOf('>', lastQuote, _position - lastQuote) >= 0) AddQuote();
                else Add(start, $"<{name} has no >.");
                break;
            }

            if (_text[_position] == '>')
            {
                _position++;
                break;
            }

            closesItself = false;
            int nameStart = _position;
            while (_position < _text.Length && !char.IsWhiteSpace(_text[_position]) && (_text[_position] is not ('=' or '/' or '>' or '<') || _position == nameStart)) _position++;
            string attribute = _text[nameStart.._position];
            if (attribute.AsSpan().IndexOfAny('"', '\'') >= 0)
            {
                if (lastQuote >= 0) AddQuote();
                else Add(nameStart, "This quote does not belong here.");

                // Everything until the next end of a tag is a guess.
                int end = _text.IndexOf('>', nameStart);
                _position = end < 0 ? _text.Length : end + 1;
                break;
            }

            if (!names.Add(attribute)) Add(nameStart, $"“{attribute}” is there twice, and only the first one counts.");
            int equals = _position;
            while (equals < _text.Length && char.IsWhiteSpace(_text[equals])) equals++;
            if (equals == _text.Length || _text[equals] != '=') continue;
            _position = equals + 1;
            while (_position < _text.Length && char.IsWhiteSpace(_text[_position])) _position++;
            if (_position == _text.Length) continue;

            int valueStart = _position;
            string value;
            if (_text[_position] is '"' or '\'')
            {
                (lastQuote, lastName) = (_position, attribute);
                int end = _text.IndexOf(_text[_position], _position + 1);
                if (end < 0)
                {
                    AddQuote();
                    return false;
                }

                value = _text[(valueStart + 1)..end];
                _position = end + 1;
            }
            else
            {
                while (_position < _text.Length && !char.IsWhiteSpace(_text[_position]) && _text[_position] != '>') _position++;
                value = _text[valueStart.._position];
            }

            if (IsSame(attribute, "type")) type = value.Trim();
        }

        Open(name, start, type, closesItself);
        return true;

        void AddQuote() => Add(lastQuote, $"The quote of “{lastName}” is not closed.");
    }

    private void Open(string name, int start, string? type, bool closesItself)
    {
        if (Void.Contains(name)) return;
        bool isForeign = IsInDrawing || IsSame(name, "svg") || IsSame(name, "math");
        if (closesItself)
        {
            // Frameworks for web pages allow it for their own elements, whose names have a hyphen or capital letters.
            if (isForeign || name.Contains('-') || name.Contains(':') || name.Any(char.IsAsciiLetterUpper)) return;
            Add(start, $"<{name} /> does not close itself in HTML. It needs </{name}>.");
            return;
        }

        if (EndsParagraph.Contains(name)) EndParagraph(name, start);
        if (Single.Contains(name)) EndSame(name, start);
        if (Raw.Contains(name) && !isForeign)
        {
            ReadRaw(name, start, type);
            return;
        }

        if (IsSame(name, "plaintext")) _position = _text.Length;
        else
        {
            _open.Add((name, start));
            _counts[name] = _counts.GetValueOrDefault(name) + 1;
        }
    }

    /// <summary>True inside of a picture or a formula, which follow the rules of XML.</summary>
    private bool IsInDrawing => IsOpen("svg") || IsOpen("math");

    private bool IsOpen(string name) => _counts.GetValueOrDefault(name) > 0;

    private void Remove(int index)
    {
        _counts[_open[index].Name]--;
        _open.RemoveAt(index);
    }

    private void EndSame(string name, int start)
    {
        if (!IsOpen(name)) return;
        for (int i = _open.Count - 1; i >= 0 && (!Boundaries.Contains(_open[i].Name) || IsSame(name, "button")); i--)
        {
            if (!IsSame(_open[i].Name, name)) continue;
            Add(_open[i].Start, $"<{name}> is not closed before the next <{name}> in line {_whole.GetLineNumber(start)}.");
            _forgotten.Add(name);
            Remove(i);
            return;
        }
    }

    private void EndParagraph(string name, int start)
    {
        if (!IsOpen("p")) return;
        for (int i = _open.Count - 1; i >= 0 && !Boundaries.Contains(_open[i].Name); i--)
        {
            if (!IsSame(_open[i].Name, "p")) continue;

            // Something in the paragraph can go on after it, which is seen when it is closed.
            Remove(i);
            _paragraphEnd = (name, start);
            return;
        }
    }

    /// <summary>Goes to the end of an element that contains only text.</summary>
    private void ReadRaw(string name, int start, string? type)
    {
        int end = _position;
        while (true)
        {
            end = _text.IndexOf("</" + name, end, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                Add(start, $"<{name}> is never closed.");
                _position = _text.Length;
                return;
            }

            int next = end + 2 + name.Length;
            if (next == _text.Length || char.IsWhiteSpace(_text[next]) || _text[next] is '>' or '/') break;
            end = next;
        }

        if (IsSame(name, "script")) CheckScript(_position, end - _position, type ?? "");
        else if (IsSame(name, "style") && type is null or "" or "text/css") CssCheck.Run(_whole, _position, end - _position, _problems, _cancellationToken);
        int close = _text.IndexOf('>', end);
        _position = close < 0 ? _text.Length : close + 1;
    }

    private void CheckScript(int start, int length, string type)
    {
        // Many programs fill in what is in double braces.
        var code = _text.AsSpan(start, length);
        if (code.IsWhiteSpace() || code.Contains("{{", StringComparison.Ordinal)) return;
        switch (type.Split(';')[0].Trim().ToLowerInvariant())
        {
            case "" or "text/javascript" or "application/javascript" or "application/x-javascript" or "application/ecmascript" or "text/ecmascript":
                ScriptCheck.Run(_whole, start, length, false, false, _problems);
                break;
            case "module":
                ScriptCheck.Run(_whole, start, length, true, false, _problems);
                break;
            case "importmap" or "speculationrules" or "application/json" or "application/ld+json":
                CheckJson(start, length);
                break;
        }
    }

    private void CheckJson(int start, int length)
    {
        using var source = TextSource.FromString(_text.Substring(start, length));
        var found = new ProblemList();
        JsonCheck.Run(new TextDocument(source), found, false, false, _cancellationToken);
        var first = _whole.GetPosition(start);
        foreach (var (position, message) in found.ToSorted())
        {
            _problems.Add(new(first.Line + position.Line, position.Line == 0 ? first.Column + position.Column : position.Column), message);
        }
    }
}
