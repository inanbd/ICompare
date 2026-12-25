using System.Buffers;
using System.Globalization;
using System.Text;

namespace ICompare.Core.Tidying;

/// <summary>
/// Writes every item of a JSON text in a line of its own. Texts are written in the shortest way, because "\/" and "/" are
/// the same. Numbers stay as they are. The text must be free of mistakes, apart from comments and a comma after the last item.
/// </summary>
internal sealed class JsonTidier
{
    private const string Delimiters = "{}[],:\"/ \t\r\n";

    /// <summary>What can be written as it is.</summary>
    private static readonly SearchValues<char> Plain = SearchValues.Create([.. Enumerable.Range(' ', '~' - ' ' + 1).Select(i => (char)i).Where(c => c is not ('"' or '\\'))]);

    private readonly string _text;
    private readonly int _end;
    private readonly TidyWriter _writer;
    private readonly CancellationToken _cancellationToken;
    private readonly Dictionary<int, SortedObject> _sorted = [];
    private readonly Stack<Frame> _open = [];
    private int _position;

    /// <summary>True if the next item belongs in a new line.</summary>
    private bool _breaks;

    /// <summary>True if there is a line break after the last item in the file.</summary>
    private bool _hasBreak = true;

    private JsonTidier(string text, int start, int end, TidyWriter writer, CancellationToken cancellationToken) =>
        (_text, _position, _end, _writer, _cancellationToken) = (text, start, end, writer, cancellationToken);

    /// <summary>A name in an object with all that belongs to it: its value, the comments before it and the one after it.</summary>
    /// <param name="Decoded">The name, if it is not written in the plain way.</param>
    private readonly record struct Member(int Start, int End, int NameStart, int NameEnd, string? Decoded);

    /// <param name="Rest">What comes after the last member.</param>
    private sealed record SortedObject(Member[] Members, int Rest);

    /// <summary>An object or a list that is being written.</summary>
    /// <param name="Sorted">Null if everything is written in the order of the file.</param>
    private sealed class Frame(bool isObject, SortedObject? sorted)
    {
        public bool IsObject { get; } = isObject;

        public SortedObject? Sorted { get; } = sorted;

        /// <summary>The member that is being written.</summary>
        public int Index { get; set; }

        /// <summary>True if a name comes next, and not a value.</summary>
        public bool ExpectsName { get; set; } = isObject;
    }

    public static void Run(string text, int start, int end, TidyWriter writer, bool sortsNames, CancellationToken cancellationToken)
    {
        var tidier = new JsonTidier(text, start, end, writer, cancellationToken);
        if (sortsNames) tidier.Sort();
        tidier._position = start;
        tidier.Write();
    }

    private void Write()
    {
        for (int count = 0; ; count++)
        {
            if (count % 1024 == 0) _cancellationToken.ThrowIfCancellationRequested();

            // Members of a sorted object are written from all over the place.
            if (_open.TryPeek(out var frame) && frame.Sorted is { } sorted && frame.Index < sorted.Members.Length && _position >= sorted.Members[frame.Index].End)
            {
                frame.Index++;
                _position = frame.Index < sorted.Members.Length ? sorted.Members[frame.Index].Start : sorted.Rest;
                (_hasBreak, frame.ExpectsName) = (true, true);
                continue;
            }

            if (_position >= _end) return;
            int start = _position;
            char c = _text[start];
            switch (c)
            {
                case ' ' or '\t' or '\r' or '\n':
                    _hasBreak |= c == '\n';
                    _position++;
                    continue;
                case '/':
                    WriteComment();
                    continue;
                case ',':
                    // Written with the value before it.
                    _position++;
                    if (frame is not null) frame.ExpectsName = frame.IsObject;
                    continue;
                case ':':
                    _position++;
                    _writer.Write(": ", start);
                    _breaks = false;
                    if (frame is not null) frame.ExpectsName = false;
                    continue;
                case '{' or '[':
                    StartItem();
                    _position++;
                    int next = _position;
                    while (next < _end && Characters.IsSpace(_text[next])) next++;
                    if (next < _end && _text[next] == (c == '{' ? '}' : ']'))
                    {
                        _position = next + 1;
                        _writer.Write(c == '{' ? "{}" : "[]", start);
                        EndValue();
                        continue;
                    }

                    _writer.Write(_text.AsSpan(start, 1), start);
                    _writer.Indent++;
                    _breaks = true;
                    var inner = _sorted.GetValueOrDefault(start);
                    _open.Push(new Frame(c == '{', inner));
                    if (inner is not null) _position = inner.Members[0].Start;
                    continue;
                case '}' or ']':
                    _position++;
                    if (_open.Count > 0)
                    {
                        _open.Pop();
                        _writer.Indent--;
                    }

                    _writer.Break();
                    _writer.Write(_text.AsSpan(start, 1), start);
                    EndValue();
                    continue;
            }

            StartItem();
            _position = FindItemEnd(start);
            if (c == '"') _writer.Write(Simplify(_text.AsSpan(start, _position - start)), start);
            else _writer.Write(_text.AsSpan(start, _position - start), start);
            if (frame?.ExpectsName != true) EndValue();
        }
    }

    private void StartItem()
    {
        if (_breaks) _writer.Break();
        (_breaks, _hasBreak) = (false, false);
    }

    private void EndValue()
    {
        (_breaks, _hasBreak) = (true, false);
        if (_open.TryPeek(out var frame) && (frame.Sorted is { } sorted ? frame.Index < sorted.Members.Length - 1 : HasMore())) _writer.Write(",", _position);
    }

    /// <summary>True if there is another item before the end of the object or list.</summary>
    private bool HasMore()
    {
        int i = _position;
        while (i < _end)
        {
            if (_text[i] == '/') i = FindCommentEnd(i);
            else if (Characters.IsSpace(_text[i]) || _text[i] == ',') i++;
            else return _text[i] is not ('}' or ']');
        }

        return false;
    }

    private void WriteComment()
    {
        int start = _position;
        _position = FindCommentEnd(start);
        var comment = _text.AsSpan(start, _position - start).TrimEnd();
        bool isLine = comment.StartsWith("//");
        if (!_breaks && _writer.IsInLine)
        {
            // Between a name and its value.
            _writer.WriteBlock(comment, start);
            if (isLine) _breaks = true;
            else _writer.Write(" ", _position);
            return;
        }

        // A comment after something in the same line belongs to it.
        if (!_hasBreak && _writer.IsInLine && (isLine || IsLineEnd(_position))) _writer.Write(" ", start);
        else _writer.Break();
        _writer.WriteBlock(comment, start);
        _breaks = true;
    }

    private bool IsLineEnd(int position)
    {
        while (position < _end && _text[position] is ' ' or '\t' or '\r' or ',') position++;
        return position >= _end || _text[position] == '\n';
    }

    private int FindCommentEnd(int start)
    {
        if (start + 1 >= _end) return _end;
        bool isLine = _text[start + 1] == '/';
        if (!isLine && _text[start + 1] != '*') return start + 1;
        int end = _text.IndexOf(isLine ? "\n" : "*/", start + 2, _end - start - 2, StringComparison.Ordinal);
        return end < 0 ? _end : isLine ? end : end + 2;
    }

    /// <summary>The end of a text, a number or a word.</summary>
    private int FindItemEnd(int start)
    {
        if (_text[start] != '"')
        {
            int length = _text.AsSpan(start + 1, _end - start - 1).IndexOfAny(Delimiters);
            return length < 0 ? _end : start + 1 + length;
        }

        for (int i = start + 1; i < _end; i++)
        {
            int next = _text.AsSpan(i, _end - i).IndexOfAny('"', '\\');
            if (next < 0) return _end;
            i += next;
            if (_text[i] == '"') return i + 1;
            i++;
        }

        return _end;
    }

    /// <summary>Writes a text in double quotes in the shortest way that shows everything.</summary>
    private static ReadOnlySpan<char> Simplify(ReadOnlySpan<char> quoted)
    {
        if (quoted.Length < 2 || !quoted[1..^1].ContainsAnyExcept(Plain)) return quoted;
        var decoded = Decode(quoted[1..^1]);
        var result = new StringBuilder(decoded.Length + 2).Append('"');
        for (int i = 0; i < decoded.Length; i++)
        {
            char c = decoded[i];
            bool isPair = char.IsHighSurrogate(c) && i + 1 < decoded.Length && char.IsLowSurrogate(decoded[i + 1]);
            if (isPair) result.Append(c).Append(decoded[++i]);
            else if (GetShortForm(c) is { } form) result.Append('\\').Append(form);
            else if (char.IsSurrogate(c) || Characters.IsInvisible(c)) result.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            else result.Append(c);
        }

        return result.Append('"').ToString();
    }

    private static char? GetShortForm(char c) => c switch
    {
        '"' or '\\' => c,
        '\b' => 'b',
        '\f' => 'f',
        '\n' => 'n',
        '\r' => 'r',
        '\t' => 't',
        _ => null,
    };

    private static string Decode(ReadOnlySpan<char> text)
    {
        var result = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\' || i + 1 == text.Length)
            {
                result.Append(text[i]);
                continue;
            }

            char c = text[++i];
            if (c == 'u' && i + 4 < text.Length && ushort.TryParse(text.Slice(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort code))
            {
                result.Append((char)code);
                i += 4;
            }
            else
            {
                result.Append(c switch { 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => c });
            }
        }

        return result.ToString();
    }

    /// <summary>Finds the objects whose members are not in alphabetical order.</summary>
    private void Sort()
    {
        var open = new Stack<(int Start, List<Member>? Members, int MemberStart, int NameStart, int NameEnd)>();
        for (int count = 0; _position < _end; count++)
        {
            if (count % 1024 == 0) _cancellationToken.ThrowIfCancellationRequested();
            int start = _position;
            char c = _text[start];
            switch (c)
            {
                case ' ' or '\t' or '\r' or '\n' or ',' or ':':
                    _position++;
                    continue;
                case '/':
                    _position = FindCommentEnd(start);
                    continue;
                case '{' or '[':
                    _position++;
                    open.Push((start, c == '{' ? [] : null, _position, -1, -1));
                    continue;
                case '}' or ']':
                    _position++;
                    if (!open.TryPop(out var closed)) continue;
                    if (closed.Members is { Count: > 1 } members) Add(closed.Start, members);
                    break;
                default:
                    _position = FindItemEnd(start);
                    if (open.TryPeek(out var named) && named is { Members: not null, NameStart: < 0 })
                    {
                        open.Pop();
                        open.Push(named with { NameStart = start, NameEnd = _position });
                        continue;
                    }

                    break;
            }

            // A value has ended.
            if (!open.TryPeek(out var parent) || parent.Members is null || parent.NameStart < 0) continue;
            SkipToNext();
            var name = Unquote(_text.AsSpan(parent.NameStart, parent.NameEnd - parent.NameStart));
            parent.Members.Add(new Member(parent.MemberStart, _position, parent.NameStart, parent.NameEnd, name.ContainsAnyExcept(Plain) ? Decode(name) : null));
            open.Pop();
            open.Push(parent with { MemberStart = _position, NameStart = -1 });
        }
    }

    /// <summary>Goes after the comma behind a value, and after a comment in the same line.</summary>
    private void SkipToNext()
    {
        int i = _position;
        while (i < _end && (Characters.IsSpace(_text[i]) || _text[i] == '/'))
        {
            if (_text[i] != '/') i++;
            else
            {
                // Only a comment before the comma can be in another line.
                int end = FindCommentEnd(i);
                if (!_text.AsSpan(_position, i - _position).Contains('\n')) _position = end;
                i = end;
            }
        }

        if (i >= _end || _text[i] != ',') return;
        _position = ++i;
        while (i < _end && _text[i] is ' ' or '\t') i++;
        if (i >= _end || _text[i] != '/') return;
        int commentEnd = FindCommentEnd(i);
        if (IsLineEnd(commentEnd)) _position = commentEnd;
    }

    private void Add(int start, List<Member> members)
    {
        var order = Comparer<Member>.Create((one, other) => GetName(one).CompareTo(GetName(other), StringComparison.Ordinal) is not 0 and var result ? result : one.Start.CompareTo(other.Start));
        for (int i = 1; i < members.Count; i++)
        {
            if (order.Compare(members[i - 1], members[i]) <= 0) continue;
            int rest = members[^1].End;
            Member[] sorted = [.. members];
            Array.Sort(sorted, order);
            _sorted.Add(start, new SortedObject(sorted, rest));
            return;
        }
    }

    private ReadOnlySpan<char> GetName(in Member member) =>
        member.Decoded is { } decoded ? decoded : Unquote(_text.AsSpan(member.NameStart, member.NameEnd - member.NameStart));

    private static ReadOnlySpan<char> Unquote(ReadOnlySpan<char> text) => text.Length >= 2 && text[0] == '"' ? text[1..^1] : text;
}
