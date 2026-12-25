using System.Buffers;
using System.Text;
using ICompare.Core.Editing;
using ICompare.Core.Text;

namespace ICompare.Core.Checking;

/// <summary>
/// Finds mistakes in JSON files of any size. After most of them it can go on, and find the next one. The parser of .NET
/// is not used, because it stops at the first mistake and reports it where it becomes visible, such as after the line
/// that misses a comma.
/// </summary>
internal sealed class JsonCheck : IDisposable
{
    private static readonly SearchValues<char> SpecialInText = SearchValues.Create([.. Enumerable.Range(0, 0x20).Select(i => (char)i), '"', '\\']);
    private static readonly SearchValues<char> SpecialInSingleQuotes = SearchValues.Create([.. Enumerable.Range(0, 0x20).Select(i => (char)i), '\'', '\\']);

    private readonly DocumentReader _reader;
    private readonly ProblemList _problems;
    private readonly bool _isRelaxed;
    private readonly bool _hasManyValues;
    private readonly Stack<(bool IsObject, TextPosition Start)> _open = [];
    private int _line;
    private int _column;
    private bool _hasComments;

    /// <param name="isRelaxed">True to allow comments, and a comma after the last item.</param>
    /// <param name="hasManyValues">True if there is a value in every line instead of a single one.</param>
    private JsonCheck(DocumentReader reader, ProblemList problems, bool isRelaxed, bool hasManyValues) =>
        (_reader, _problems, _isRelaxed, _hasManyValues) = (reader, problems, isRelaxed, hasManyValues);

    private TextPosition Position => new(_line, _column);

    public static void Run(TextDocument document, ProblemList problems, bool isRelaxed, bool hasManyValues, CancellationToken cancellationToken)
    {
        using var check = new JsonCheck(new DocumentReader(document, cancellationToken), problems, isRelaxed, hasManyValues);
        check.Run();
    }

    public void Dispose() => _reader.Dispose();

    /// <summary>What can come next.</summary>
    private enum Expected
    {
        Value,

        /// <summary>A value or the end of a list that has just begun.</summary>
        FirstItem,

        /// <summary>A name or the end of an object that has just begun.</summary>
        FirstName,
        Name,
        Colon,

        /// <summary>A comma or the end of the object or list.</summary>
        Next,
        End,
    }

    private void Run()
    {
        var expected = Expected.Value;
        TextPosition lastEnd = default, comma = default;
        string? name = null;
        bool hasValue = false, isAfterComma = false;
        while (!_problems.IsFull)
        {
            SkipSpace();
            var start = Position;
            int c = _reader.Peek();
            if (c < 0)
            {
                if (_open.TryPeek(out var open)) _problems.Add(start, $"The {(open.IsObject ? '{' : '[')} in line {open.Start.Line + 1} is never closed.");
                else if (!hasValue) _problems.Add(start, "There is no JSON in this file.");
                return;
            }

            if (expected == Expected.End)
            {
                if (!_hasManyValues || start.Line == lastEnd.Line)
                {
                    _problems.Add(start, c is '}' or ']' ? $"This {(char)c} closes nothing." : "The JSON ends before this. There can be only one value.");
                    return;
                }

                expected = Expected.Value;
            }

            // The end of an object or a list.
            if (c is '}' or ']')
            {
                if (!_open.TryPeek(out var open))
                {
                    _problems.Add(start, $"This {(char)c} closes nothing.");
                    return;
                }

                if (open.IsObject != (c == '}'))
                {
                    _problems.Add(start, $"This {(char)c} does not fit to the {(open.IsObject ? '{' : '[')} in line {open.Start.Line + 1}.");
                    return;
                }

                if (expected == Expected.Colon) _problems.Add(lastEnd, $"“{name}” has no value.");
                else if (isAfterComma && !_isRelaxed) _problems.Add(comma, "There is a comma after the last item.");
                else if (expected == Expected.Value && !isAfterComma) _problems.Add(lastEnd, $"“{name}” has no value.");
                Skip();
                _open.Pop();
                CloseValue();
                continue;
            }

            switch (expected)
            {
                case Expected.Next when c == ',':
                    Skip();
                    (comma, isAfterComma) = (start, true);
                    expected = _open.Peek().IsObject ? Expected.Name : Expected.Value;
                    continue;
                case Expected.Next when c == ':' || !CanStartValue(c):
                    _problems.Add(start, $"{Describe(c)} is not expected here.");
                    return;
                case Expected.Next:
                    _problems.Add(lastEnd, "A comma is missing.");
                    expected = _open.Peek().IsObject ? Expected.Name : Expected.Value;
                    continue;

                case Expected.Name or Expected.FirstName when c == ',':
                    _problems.Add(start, "There is a comma too many.");
                    Skip();
                    continue;
                case Expected.Name or Expected.FirstName:
                    if (!ReadName(c, out name)) return;
                    isAfterComma = false;
                    lastEnd = Position;
                    expected = Expected.Colon;
                    continue;

                case Expected.Colon:
                    if (c == ':') Skip();
                    else
                    {
                        _problems.Add(lastEnd, $"A colon is missing after “{name}”.");
                        if (c == '=') Skip();
                        else if (!CanStartValue(c)) return;
                    }

                    lastEnd = Position;
                    expected = Expected.Value;
                    continue;
            }

            // A value.
            if (c == ',')
            {
                _problems.Add(start, isAfterComma || expected == Expected.FirstItem || _open.Count == 0 ? "There is a comma too many." : $"“{name}” has no value.");
                if (_open.Count == 0) return;
                if (isAfterComma || expected == Expected.FirstItem) Skip();
                else expected = Expected.Next;
                continue;
            }

            isAfterComma = false;
            hasValue = true;
            if (c is '{' or '[')
            {
                Skip();
                _open.Push((c == '{', start));
                lastEnd = Position;
                expected = c == '{' ? Expected.FirstName : Expected.FirstItem;
                continue;
            }

            if (c == '"') ReadText();
            else if (c == '\'') ReadSingleQuoted();
            else if (!ReadWord(start)) return;
            CloseValue();
        }

        void CloseValue()
        {
            isAfterComma = false;
            lastEnd = Position;
            expected = _open.Count == 0 ? Expected.End : Expected.Next;
        }
    }

    private static bool CanStartValue(int c) => c is '"' or '\'' or '{' or '[' or '-' or '+' or '.' || IsWordPart(c);

    private static bool IsWordPart(int c) => c is '_' or '$' || (c >= 0 && char.IsLetterOrDigit((char)c));

    private static string Describe(int c) => c < ' ' ? $"The character with the number {c}" : $"“{(char)c}”";

    private void Skip()
    {
        _reader.Skip(1);
        _column++;
    }

    private void SkipSpace()
    {
        while (true)
        {
            var span = _reader.Available;
            if (span.IsEmpty) return;
            int i = 0;
            for (; i < span.Length && span[i] is ' ' or '\t' or '\n' or '\r'; i++)
            {
                if (span[i] == '\n') (_line, _column) = (_line + 1, 0);
                else _column++;
            }

            bool isEnd = i < span.Length;
            bool isComment = isEnd && span[i] == '/';
            _reader.Skip(i);
            if (!isEnd) continue;
            if (!isComment || !SkipComment()) return;
        }
    }

    /// <summary>Returns false if there is something else.</summary>
    private bool SkipComment()
    {
        var start = Position;
        Skip();
        int c = _reader.Peek();
        if (c is not ('/' or '*'))
        {
            _problems.Add(start, "“/” is not expected here.");
            return true;
        }

        // Once is enough.
        if (!_isRelaxed && !_hasComments) _problems.Add(start, "Comments are not allowed in JSON. Many programs cannot read them.");
        _hasComments = true;
        Skip();
        bool isStar = false;
        while ((_reader.Peek() is >= 0 and int next) && !(c == '/' && next == '\n'))
        {
            _reader.Skip(1);
            if (next == '\n') (_line, _column) = (_line + 1, 0);
            else _column++;
            if (c == '*' && next == '/' && isStar) return true;
            isStar = next == '*';
        }

        if (c == '*') _problems.Add(start, "This comment never ends.");
        return true;
    }

    /// <summary>Returns false if there is no name.</summary>
    private bool ReadName(int c, out string? name)
    {
        var start = Position;
        if (c == '"')
        {
            name = ReadText();
        }
        else if (c == '\'')
        {
            name = ReadSingleQuoted();
        }
        else if (IsWordPart(c) || c == '-')
        {
            name = TakeWord();
            _problems.Add(start, $"“{name}” needs double quotes.");
        }
        else
        {
            name = null;
            _problems.Add(start, $"{Describe(c)} is not expected here. Every value needs a name in double quotes.");
            return false;
        }

        return true;
    }

    /// <summary>Reads a text in double quotes.</summary>
    /// <returns>The beginning of the text, to tell the user about it.</returns>
    private string ReadText()
    {
        Skip();
        return ReadQuoted('"', SpecialInText);
    }

    private string ReadSingleQuoted()
    {
        _problems.Add(Position, "Texts need double quotes instead of single ones.");
        Skip();
        return ReadQuoted('\'', SpecialInSingleQuotes);
    }

    private string ReadQuoted(char quote, SearchValues<char> special)
    {
        const int maxShown = 40;
        var start = new TextPosition(_line, _column - 1);
        string shown = "";
        while (true)
        {
            var span = _reader.Available;
            int length = span.IndexOfAny(special);
            if (length < 0) length = span.Length;
            if (shown.Length < maxShown && length > 0) shown += span[..Math.Min(length, maxShown - shown.Length)].ToString();
            _reader.Skip(length);
            _column += length;

            int c = _reader.Peek();
            if (c < 0 || c == '\n')
            {
                _problems.Add(start, "This text has no closing quote.");
                return shown;
            }

            if (c == quote)
            {
                Skip();
                return shown;
            }

            if (c < ' ')
            {
                _problems.Add(Position, c == '\t' ? "A tab in a text must be written as \\t." : $"{Describe(c)} is not allowed in a text.");
                Skip();
            }
            else if (c == '\\')
            {
                SkipEscape();
            }
        }
    }

    private void SkipEscape()
    {
        var start = Position;
        Skip();
        int c = _reader.Peek();
        if (c < 0 || c == '\n') return; // The missing quote is reported.
        Skip();
        if (c is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't') return;
        if (c != 'u')
        {
            _problems.Add(start, $"“\\{(char)c}” means nothing in JSON. A backslash in a text must be written as \\\\.");
            return;
        }

        for (int i = 0; i < 4; i++)
        {
            if (_reader.Peek() is not (>= 0 and int digit) || !char.IsAsciiHexDigit((char)digit))
            {
                _problems.Add(start, "“\\u” needs four digits from 0 to F.");
                return;
            }

            Skip();
        }
    }

    /// <summary>Reads a number, or a word such as "true". Returns false if there is something else.</summary>
    private bool ReadWord(TextPosition start)
    {
        string word = TakeWord();
        if (word.Length == 0)
        {
            _problems.Add(start, $"{Describe(_reader.Peek())} is not expected here.");
            return false;
        }

        if (word is "true" or "false" or "null" || IsNumber(word)) return true;
        _problems.Add(start, char.IsAsciiDigit(word[0]) || word[0] is '-' or '+' or '.'
            ? $"“{word}” is not a valid number."
            : word.ToLowerInvariant() is "true" or "false" or "null" ? $"“{word}” must be written in small letters."
            : $"“{word}” needs double quotes, or it is not a value.");
        return true;
    }

    private string TakeWord()
    {
        const int maxLength = 1000;
        var word = new StringBuilder();
        while (_reader.Peek() is >= 0 and int c && (IsWordPart(c) || c is '-' or '+' or '.'))
        {
            if (word.Length < maxLength) word.Append((char)c);
            Skip();
        }

        return word.ToString();
    }

    private static bool IsNumber(string word)
    {
        int i = word[0] == '-' ? 1 : 0, first = i;
        if (!SkipDigits() || (word[first] == '0' && i > first + 1)) return false;
        if (i < word.Length && word[i] == '.')
        {
            i++;
            if (!SkipDigits()) return false;
        }

        if (i < word.Length && word[i] is 'e' or 'E')
        {
            i++;
            if (i < word.Length && word[i] is '+' or '-') i++;
            if (!SkipDigits()) return false;
        }

        return i == word.Length;

        bool SkipDigits()
        {
            int start = i;
            while (i < word.Length && char.IsAsciiDigit(word[i])) i++;
            return i > start;
        }
    }
}
