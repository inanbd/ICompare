using System.Collections.Frozen;
using System.Net;
using System.Text;
using ICompare.Core.Checking;
using ICompare.Core.Text;

namespace ICompare.Core.Tidying;

/// <summary>
/// Writes a web page with every block, such as a paragraph or a cell, in a line of its own. Spaces between words and
/// between elements in a text stay, because they are visible. Browsers ignore all others, and so does this. Mistakes do
/// not matter: what was never closed is written without an end.
/// </summary>
internal sealed class HtmlTidier
{
    /// <summary>Elements that never have an end.</summary>
    private static readonly FrozenSet<string> Void = CreateSet("area base br col embed hr img input link meta param source track wbr basefont bgsound frame keygen");

    /// <summary>Elements whose end can be left out. It is written then.</summary>
    private static readonly FrozenSet<string> Optional =
        CreateSet("html head body p li dt dd rb rt rtc rp optgroup option colgroup caption thead tbody tfoot tr td th");

    /// <summary>Elements that are a part of the text around them. Before and after all others, spaces are not visible.</summary>
    private static readonly FrozenSet<string> Inline = CreateSet(
        "a abbr acronym b bdi bdo big br button cite code data del dfn em font i img input ins kbd label map mark meter nobr object output progress q rb rp rt rtc ruby "
        + "s samp select slot small span strike strong sub sup time tt u var wbr");

    /// <summary>Elements in which every space is visible.</summary>
    private static readonly FrozenSet<string> Exact = CreateSet("pre textarea listing xmp plaintext");

    /// <summary>Elements that contain only text, whatever it looks like.</summary>
    private static readonly FrozenSet<string> Raw = CreateSet("script style textarea title xmp iframe noembed noframes");

    private static readonly FrozenSet<string> EndsParagraph = CreateSet(
        "address article aside blockquote center details dialog dir div dl fieldset figcaption figure footer form h1 h2 h3 h4 h5 h6 header hgroup hr li dt dd "
        + "listing main menu nav ol p plaintext pre search section summary table ul xmp");

    /// <summary>Attributes that are there or not. Their value says nothing.</summary>
    private static readonly FrozenSet<string> Switches = CreateSet(
        "allowfullscreen async autofocus autoplay checked compact controls default defer disabled formnovalidate hidden inert ismap itemscope loop multiple muted "
        + "nomodule noresize noshade novalidate nowrap open playsinline readonly required reversed selected");

    /// <summary>Attributes that look wrong without a value, although it is the same as an empty one.</summary>
    private static readonly FrozenSet<string> Valued = CreateSet("action alt class content href id name placeholder src style title value");

    /// <summary>What a new element closes, if the user left out the end, and where nobody looks any further.</summary>
    private static readonly FrozenDictionary<string, (FrozenSet<string> Closed, FrozenSet<string> Limits)> Closing = CreateClosing(
        ("li", "li", "ul ol menu dir"),
        ("dt dd", "dt dd", "dl"),
        ("option", "option", "select datalist optgroup"),
        ("optgroup", "option optgroup", "select"),
        ("td th", "td th", "tr table"),
        ("tr", "td th tr caption colgroup", "table"),
        ("tbody thead tfoot", "td th tr tbody thead tfoot caption colgroup", "table"),
        ("rt rp rb rtc", "rt rp rb", "ruby"),
        ("body", "head", "html"));

    private static readonly FrozenSet<string> Paragraph = CreateSet("p");

    private static readonly FrozenSet<string> ParagraphLimits =
        CreateSet("applet button caption html marquee object select table td template th foreignobject desc svg math annotation-xml");

    private readonly string _text;
    private readonly TidyWriter _writer;
    private readonly bool _sortsNames;
    private readonly CancellationToken _cancellationToken;
    private readonly List<Node> _nodes = [];
    private readonly List<int> _open = [];
    private readonly Dictionary<string, int> _counts = new(StringComparer.OrdinalIgnoreCase);
    private int _position;

    private HtmlTidier(string text, TidyWriter writer, bool sortsNames, CancellationToken cancellationToken) =>
        (_text, _writer, _sortsNames, _cancellationToken) = (text, writer, sortsNames, cancellationToken);

    private enum NodeKind : byte
    {
        Text,
        Element,
        Comment,
        DocType,

        /// <summary>The end of something that was not open, or the code of a program that makes the page.</summary>
        Other,
    }

    /// <param name="start">Where the text or the tag is in the file.</param>
    private sealed class Node(NodeKind kind, int start, int end, string name = "")
    {
        public NodeKind Kind => kind;

        public int Start => start;

        public int End => end;

        public string Name => name;

        /// <summary>The last node inside of this one, or the node itself.</summary>
        public int Last { get; set; }

        /// <summary>True if it stands apart from the text around it.</summary>
        public bool IsBlock { get; set; }

        /// <summary>True if there is another block in it.</summary>
        public bool HasBlocks { get; set; }

        /// <summary>True for something like "&lt;br>" and "&lt;path/>".</summary>
        public bool IsSingle { get; set; }

        /// <summary>True in a drawing or a formula, where every element can close itself.</summary>
        public bool IsForeign { get; set; }

        public bool HasEnd { get; set; }

        /// <summary>True if there is only the end in the file.</summary>
        public bool HasNoTag { get; set; }

        public bool Is(string other) => name.Equals(other, StringComparison.OrdinalIgnoreCase);
    }

    public static void Run(string text, TidyWriter writer, bool sortsNames, CancellationToken cancellationToken)
    {
        var tidier = new HtmlTidier(text, writer, sortsNames, cancellationToken);
        tidier.Read();
        tidier.Write();
    }

    private static FrozenSet<string> CreateSet(string names) => names.Split(' ').ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static FrozenDictionary<string, (FrozenSet<string>, FrozenSet<string>)> CreateClosing(params (string Names, string Closed, string Limits)[] rules) =>
        rules.SelectMany(rule => rule.Names.Split(' ').Select(name => KeyValuePair.Create(name, (CreateSet(rule.Closed), CreateSet(rule.Limits)))))
            .ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private bool IsAt(string sign, int position) => string.CompareOrdinal(_text, position, sign, 0, sign.Length) == 0;

    /// <summary>Where a sign ends that comes after a position.</summary>
    private int FindEnd(string sign, int position) =>
        position <= _text.Length && _text.IndexOf(sign, position, StringComparison.Ordinal) is >= 0 and var found ? found + sign.Length : _text.Length;

    private bool IsLetter(int position) => position < _text.Length && char.IsAsciiLetter(_text[position]);

    private void Read()
    {
        int textStart = 0;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            int start = _position < _text.Length ? _text.IndexOf('<', _position) : -1;
            if (start < 0) break;
            _position = start + 1;
            NodeKind kind;
            if (IsAt("<!--", start))
            {
                // "<!-->" is a complete comment, too.
                kind = NodeKind.Comment;
                _position = FindEnd("-->", start + 2);
            }
            else if (IsAt("<![CDATA[", start) && IsInDrawing) (kind, _position) = (NodeKind.Other, FindEnd("]]>", start));
            else if (IsAt("<!", start)) (kind, _position) = (NodeKind.DocType, FindEnd(">", start));
            else if (IsAt("<?", start)) (kind, _position) = (NodeKind.Other, FindEnd(IsAt("<?php", start) || IsAt("<?=", start) ? "?>" : ">", start));
            else if (IsAt("<%", start)) (kind, _position) = (NodeKind.Other, FindEnd("%>", start));
            else if (IsAt("</", start) && IsLetter(start + 2)) (kind, _position) = (NodeKind.Other, FindEnd(">", start));
            else if (IsLetter(start + 1)) (kind, _position) = (NodeKind.Element, FindTagEnd(start));
            else continue;

            if (start > textStart) Add(new Node(NodeKind.Text, textStart, start));
            if (kind == NodeKind.Element) Open(start);
            else if (IsAt("</", start)) Close(start);
            else Add(new Node(kind, start, _position) { IsBlock = kind == NodeKind.DocType });
            textStart = _position;
        }

        if (textStart < _text.Length) Add(new Node(NodeKind.Text, textStart, _text.Length));
        Pop(0);
    }

    /// <summary>The end of a tag, which is not in a value in quotes.</summary>
    private int FindTagEnd(int start)
    {
        bool isValue = false;
        for (int i = start + 1; i < _text.Length; i++)
        {
            char c = _text[i];
            if (c == '>') return i + 1;
            if (c is '"' or '\'' && isValue)
            {
                // A quote that is never closed is a mistake, and must not take the rest of the page with it.
                int end = _text.IndexOf(c, i + 1);
                if (end < 0) return FindEnd(">", i);
                i = end;
            }
            else if (c == '<' && i + 1 < _text.Length && _text[i + 1] is '?' or '%')
            {
                i = FindEnd(_text[i + 1] == '?' ? "?>" : "%>", i) - 1;
            }

            isValue = c == '=' || (isValue && Characters.IsSpace(c));
        }

        return _text.Length;
    }

    private void Add(Node node)
    {
        node.Last = _nodes.Count;
        _nodes.Add(node);
        if (node.IsBlock && _open.Count > 0) _nodes[_open[^1]].HasBlocks = true;
    }

    private bool IsOpen(string name) => _counts.GetValueOrDefault(name) > 0;

    private bool IsInDrawing => IsOpen("svg") || IsOpen("math");

    private void Open(int start)
    {
        int nameEnd = start + 1;
        while (nameEnd < _position && !Characters.IsSpace(_text[nameEnd]) && _text[nameEnd] is not ('/' or '>')) nameEnd++;
        string name = Simplify(_text[(start + 1)..nameEnd]);
        if (Closing.TryGetValue(name, out var rule)) CloseImplied(rule.Closed, rule.Limits);
        if (EndsParagraph.Contains(name) && IsOpen("p")) CloseImplied(Paragraph, ParagraphLimits);

        bool isForeign = IsInDrawing || name is "svg" or "math";
        bool closesItself = _text[_position - 1] == '>' && _text[_position - 2] == '/';
        var node = new Node(NodeKind.Element, start, _position, name)
        {
            IsBlock = !Inline.Contains(name) || isForeign, IsForeign = isForeign, IsSingle = closesItself || (Void.Contains(name) && !isForeign),
        };
        Add(node);
        if (node.IsSingle) return;
        if (Raw.Contains(name) && !isForeign) ReadRaw(node);
        else if (node.Is("plaintext"))
        {
            if (_position < _text.Length) Add(new Node(NodeKind.Text, _position, _text.Length));
            _position = _text.Length;
            node.Last = _nodes.Count - 1;
        }
        else
        {
            _open.Add(_nodes.Count - 1);
            _counts[name] = _counts.GetValueOrDefault(name) + 1;
        }
    }

    /// <summary>Goes to the end of an element that contains only text.</summary>
    private void ReadRaw(Node node)
    {
        string sign = "</" + node.Name;
        int end = _position;
        while (true)
        {
            end = _text.IndexOf(sign, end, StringComparison.OrdinalIgnoreCase);
            if (end < 0) end = _text.Length;
            int next = end + sign.Length;
            if (next >= _text.Length || Characters.IsSpace(_text[next]) || _text[next] is '>' or '/') break;
            end = next;
        }

        if (end > _position) Add(new Node(NodeKind.Text, _position, end));
        node.Last = _nodes.Count - 1;
        node.HasEnd = end < _text.Length;
        _position = FindEnd(">", end);
    }

    private void Close(int start)
    {
        int nameEnd = start + 2;
        while (nameEnd < _position && !Characters.IsSpace(_text[nameEnd]) && _text[nameEnd] is not ('/' or '>')) nameEnd++;
        string name = Simplify(_text[(start + 2)..nameEnd]);
        if (!IsOpen(name))
        {
            // Browsers make an empty paragraph of an end without a start, and ignore all others.
            if (name == "p") Add(new Node(NodeKind.Element, start, _position, name) { IsBlock = true, HasEnd = true, HasNoTag = true });
            else Add(new Node(NodeKind.Other, start, _position));
            return;
        }

        int index = _open.FindLastIndex(node => _nodes[node].Is(name));
        _nodes[_open[index]].HasEnd = true;
        Pop(index);
    }

    private void CloseImplied(FrozenSet<string> names, FrozenSet<string> limits)
    {
        if (!names.Any(IsOpen)) return;
        int found = -1;
        for (int i = _open.Count - 1; i >= 0 && _nodes[_open[i]].Name is var name && !limits.Contains(name); i--)
        {
            if (names.Contains(name)) found = i;
        }

        if (found >= 0) Pop(found);
    }

    /// <summary>Ends an element and all that are open in it.</summary>
    private void Pop(int index)
    {
        while (_open.Count > index)
        {
            var node = _nodes[_open[^1]];
            _open.RemoveAt(_open.Count - 1);
            _counts[node.Name]--;
            node.Last = _nodes.Count - 1;
            node.HasEnd |= Optional.Contains(node.Name);
            node.IsBlock |= node.HasBlocks;
            if (node.IsBlock && _open.Count > 0) _nodes[_open[^1]].HasBlocks = true;
        }
    }

    /// <summary>Upper and lower case make no difference in a web page. But some programs use names like "ngClass".</summary>
    private static string Simplify(string name) => name.Any(char.IsAsciiLetterLower) ? name : name.ToLowerInvariant();

    private void Write()
    {
        // The elements around the current node that have blocks in them.
        var around = new Stack<int>();
        for (int i = 0; i < _nodes.Count;)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            while (around.TryPeek(out int outer) && _nodes[outer].Last < i) WriteEnd(_nodes[around.Pop()]);
            int last = around.TryPeek(out int parent) ? _nodes[parent].Last : _nodes.Count - 1;
            var node = _nodes[i];
            _writer.Break();
            if (!node.IsBlock)
            {
                int end = FindRunEnd(i, last);
                WriteRun(i, end);
                i = end + 1;
            }
            else if (node.Kind == NodeKind.DocType)
            {
                WriteDocType(node);
                i++;
            }
            else if (node.HasBlocks)
            {
                _writer.Write(FormatTag(node), node.Start);
                _writer.Indent++;
                around.Push(i++);
            }
            else
            {
                WriteBlock(i, node);
                i = node.Last + 1;
            }
        }

        while (around.TryPop(out int rest)) WriteEnd(_nodes[rest]);

        void WriteEnd(Node node)
        {
            _writer.Indent--;
            _writer.Break();
            if (node.HasEnd) _writer.Write($"</{node.Name}>", node.Start);
            _writer.Break();
        }
    }

    /// <summary>The last node that belongs to the same text.</summary>
    private int FindRunEnd(int first, int last)
    {
        int i = _nodes[first].Last;
        if (StandsApart(first, first, last)) return i;
        while (i < last && !_nodes[i + 1].IsBlock && !StandsApart(i + 1, first, last)) i = _nodes[i + 1].Last;
        return i;
    }

    /// <summary>True for a comment, or the code of a program, that is not in the middle of a text.</summary>
    private bool StandsApart(int index, int first, int last)
    {
        if (_nodes[index].Kind is not (NodeKind.Comment or NodeKind.Other)) return false;
        int before = index - 1, after = index + 1;
        bool startsLine = before < first || IsBlank(before) || StartsNewLine(_nodes[before].Kind == NodeKind.Text ? _nodes[before] : null);
        return startsLine && (after > last || _nodes[after].IsBlock || IsBlank(after) || _nodes[after].Kind is NodeKind.Comment or NodeKind.Other);

        bool StartsNewLine(Node? text) => text is not null && _text.AsSpan(text.Start, text.End - text.Start) is var span && span[(span.TrimEnd().Length)..].Contains('\n');
    }

    private bool IsBlank(int index) => _nodes[index] is { Kind: NodeKind.Text } node && MarkupText.IsBlank(_text.AsSpan(node.Start, node.End - node.Start));

    /// <summary>Writes a block without other blocks in it.</summary>
    private void WriteBlock(int index, Node node)
    {
        _writer.Write(FormatTag(node), node.Start);
        if (node.IsSingle) return;
        string end = node.HasEnd ? $"</{node.Name}>" : "";
        int first = index + 1;
        if (node.Is("script") || node.Is("style"))
        {
            if (first <= node.Last && !IsBlank(first)) WriteCode(node, _nodes[first]);
        }
        else if (Exact.Contains(node.Name) && !node.IsForeign)
        {
            WriteExact(first, node.Last, end);
            return;
        }
        else
        {
            while (first <= node.Last && IsBlank(first)) first++;
            if (first > node.Last)
            {
                // Nothing is in it.
            }
            else if (IsOneLine(first, node.Last))
            {
                WriteRun(first, node.Last);
            }
            else
            {
                _writer.Indent++;
                _writer.Break();
                for (int i = first; i <= node.Last; i++)
                {
                    int runEnd = FindRunEnd(i, node.Last);
                    WriteRun(i, runEnd);
                    _writer.Break();
                    i = runEnd;
                }

                _writer.Indent--;
            }
        }

        _writer.Write(end, node.End);
    }

    /// <summary>True if a text has no line breaks that the user can see, and does not only consist of several elements.</summary>
    private bool IsOneLine(int first, int last)
    {
        bool hasText = false, hasSpace = false, hasBreak = false;
        for (int i = first; i <= last; i = _nodes[i].Last + 1)
        {
            if (StandsApart(i, first, last)) return first == last && !_text.AsSpan(_nodes[i].Start, _nodes[i].End - _nodes[i].Start).Contains('\n');
            if (IsBlank(i))
            {
                hasSpace |= FindContent(i + 1, last) >= 0;
                continue;
            }

            if (hasBreak) return false;
            hasText |= _nodes[i].Kind != NodeKind.Element;
            for (int inner = i; inner <= _nodes[i].Last; inner++)
            {
                if (hasBreak && !IsBlank(inner)) return false;
                hasBreak |= _nodes[inner].Is("br");
            }
        }

        return hasText || !hasSpace;
    }

    /// <summary>The first node that is not only space, or -1.</summary>
    private int FindContent(int first, int last)
    {
        while (first <= last && IsBlank(first)) first++;
        return first <= last ? first : -1;
    }

    /// <summary>Writes a text with the elements in it.</summary>
    private void WriteRun(int first, int last)
    {
        // Spaces at the end are not visible.
        while (last >= first && IsBlank(last)) last--;
        bool hasText = false;
        for (int i = first; i <= last; i = _nodes[i].Last + 1) hasText |= _nodes[i].Kind != NodeKind.Element && !IsBlank(i);

        var open = new Stack<int>();
        bool isStart = true, needsSpace = false;
        for (int i = first; i <= last || open.Count > 0;)
        {
            while (open.TryPeek(out int outer) && _nodes[outer].Last < i)
            {
                WriteSpace();
                open.Pop();
                if (_nodes[outer].HasEnd) _writer.Write($"</{_nodes[outer].Name}>", _nodes[outer].End);
            }

            if (i > last)
            {
                if (open.Count == 0) break;
                i++;
                continue;
            }

            var node = _nodes[i];
            switch (node.Kind)
            {
                case NodeKind.Text:
                    var text = _text.AsSpan(node.Start, node.End - node.Start);
                    int start = 0, end = text.Length;
                    while (start < end && Characters.IsSpace(text[start])) start++;
                    while (end > start && Characters.IsSpace(text[end - 1])) end--;
                    needsSpace |= start > 0 && !isStart;

                    // Without a text around them, elements with a space between them are items of their own.
                    if (start == end)
                    {
                        if (!hasText && open.Count == 0 && needsSpace)
                        {
                            _writer.Break();
                            (isStart, needsSpace) = (true, false);
                        }

                        break;
                    }

                    WriteSpace();
                    _writer.Write(MarkupText.Format(text[start..end], SpaceMode.Collapse, isHtml: true, isValue: false), node.Start + start);
                    (isStart, needsSpace) = (false, end < text.Length && i < last);
                    break;
                case NodeKind.Element when node.Is("br"):
                    _writer.Write(FormatTag(node), node.Start);
                    _writer.Break();
                    (isStart, needsSpace) = (true, false);
                    break;
                case NodeKind.Element:
                    WriteSpace();
                    _writer.Write(FormatTag(node), node.Start);
                    if (!node.IsSingle && node.Last > i) open.Push(i);
                    else
                    {
                        if (!node.IsSingle && node.HasEnd) _writer.Write($"</{node.Name}>", node.End);
                        isStart = false;
                    }

                    break;
                case NodeKind.Comment or NodeKind.Other when StandsApart(i, first, last):
                    _writer.WriteBlock(_text.AsSpan(node.Start, node.End - node.Start), node.Start);
                    break;
                default:
                    WriteSpace();
                    _writer.Write(string.Join(' ', _text[node.Start..node.End].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), node.Start);
                    isStart = false;
                    break;
            }

            i++;

            void WriteSpace()
            {
                if (needsSpace) _writer.Write(" ", i <= last ? _nodes[i].Start : _nodes[last].End);
                if (needsSpace) isStart = true; // A second space is not visible.
                needsSpace = false;
            }
        }
    }

    /// <summary>Writes something in which every space counts.</summary>
    private void WriteExact(int first, int last, string end)
    {
        var result = new StringBuilder();
        var open = new Stack<Node>();
        for (int i = first; i <= last; i++)
        {
            CloseBefore(i);
            var node = _nodes[i];
            var text = _text.AsSpan(node.Start, node.End - node.Start);
            if (node.Kind == NodeKind.Text)
            {
                // A line break at the very start is the only one that is not visible, unless there is another one.
                if (i == first && text[0] == '\n' && !text[1..].StartsWith('\n')) text = text[1..];
                MarkupText.Append(result, text, SpaceMode.Keep, isHtml: true, isValue: false);
            }
            else if (node.Kind != NodeKind.Element) result.Append(text);
            else
            {
                result.Append(FormatTag(node));
                if (!node.IsSingle) open.Push(node);
            }
        }

        CloseBefore(int.MaxValue);
        _writer.WriteRaw(result.Append(end).ToString(), _nodes[Math.Min(first, last)].Start);

        void CloseBefore(int index)
        {
            while (open.TryPeek(out var outer) && outer.Last < index) result.Append(open.Pop().HasEnd ? $"</{outer.Name}>" : "");
        }
    }

    private void WriteCode(Node node, Node code)
    {
        _writer.Indent++;
        _writer.Break();
        string type = ReadAttributes(node).FirstOrDefault(attribute => attribute.Name == "type").Value?.Split(';')[0].Trim().ToLowerInvariant() ?? "";
        if (node.Is("style") && type is "" or "text/css") CssTidier.Run(_text, code.Start, code.End, _writer, _sortsNames, _cancellationToken);
        else if (node.Is("script") && (type is "importmap" or "speculationrules" || type.EndsWith("json", StringComparison.Ordinal)) && IsJson(code))
        {
            JsonTidier.Run(_text, code.Start, code.End, _writer, _sortsNames, _cancellationToken);
        }
        else
        {
            // The lines keep the way they are indented against each other.
            int start = code.Start, end = code.End;
            while (end > start && Characters.IsSpace(_text[end - 1])) end--;
            int content = start;
            while (content < end && Characters.IsSpace(_text[content])) content++;
            int line = _text.LastIndexOf('\n', content, content - start + 1);
            bool hasStart = line < start;
            _writer.WriteBlock(_text.AsSpan(hasStart ? content : line + 1, end - (hasStart ? content : line + 1)), hasStart ? content : line + 1, hasStart);
        }

        _writer.Break();
        _writer.Indent--;
    }

    private bool IsJson(Node code)
    {
        using var source = TextSource.FromString(_text[code.Start..code.End]);
        var problems = new ProblemList();
        JsonCheck.Run(new TextDocument(source), problems, isRelaxed: false, hasManyValues: false, _cancellationToken);
        return problems.Count == 0;
    }

    private void WriteDocType(Node node)
    {
        var words = _text[node.Start..node.End].TrimEnd('>').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words[0].Equals("<!doctype", StringComparison.OrdinalIgnoreCase)) words[0] = "<!DOCTYPE";
        if (words.Length > 1 && words[1].Equals("html", StringComparison.OrdinalIgnoreCase)) words[1] = "html";
        _writer.Write(string.Join(' ', words) + ">", node.Start);
    }

    private string FormatTag(Node node)
    {
        var result = new StringBuilder("<").Append(node.Name);
        var attributes = ReadAttributes(node);
        if (_sortsNames) attributes = attributes.OrderBy(attribute => attribute.Name, StringComparer.Ordinal);
        bool isViewport = node.Is("meta") && attributes.Any(attribute => attribute is { Name: "name", Value: { } about } && about.Equals("viewport", StringComparison.OrdinalIgnoreCase));
        foreach (var (name, value) in attributes)
        {
            result.Append(' ').Append(name);
            string formatted = value is null ? "" : FormatValue(isViewport && name == "content" ? "sizes" : name, value);
            if (formatted.Length == 0 ? !Valued.Contains(name) : Switches.Contains(name)) continue;
            result.Append("=\"").Append(formatted).Append('"');
        }

        // "<br>" and "<br/>" are the same. Elsewhere, only drawings and the elements of some programs can close themselves.
        return result.Append(node.IsSingle && !(Void.Contains(node.Name) && !node.IsForeign) ? "/>" : ">").ToString();
    }

    private static string FormatValue(string name, string value)
    {
        // What another program puts in there has its own rules.
        bool isTemplate = value.Contains("{{") || value.Contains("{%") || value.Contains("<?") || value.Contains("<%");
        if (isTemplate) name = "";
        var mode = SpaceMode.CollapseBreaks;
        switch (name)
        {
            case "class":
                (value, mode) = (value.Trim(), SpaceMode.Collapse);
                break;
            case "style":
                (value, mode) = (WebUtility.HtmlEncode(CssTidier.TidyProperties(WebUtility.HtmlDecode(value))), SpaceMode.Keep);
                break;
            case "media" or "sizes":
                (value, mode) = (CssTidier.TidyCondition(value), SpaceMode.Keep);
                break;
        }

        return MarkupText.Format(MarkupText.TrimBreaks(value), mode, isHtml: true, isValue: true);
    }

    private IEnumerable<(string Name, string? Value)> ReadAttributes(Node node)
    {
        if (node.HasNoTag) yield break;
        int position = node.Start + 1 + node.Name.Length, end = node.End - (_text[node.End - 1] == '>' ? 1 : 0);
        if (node.IsSingle && end > position && _text[end - 1] == '/') end--;
        while (true)
        {
            while (position < end && (Characters.IsSpace(_text[position]) || _text[position] == '/')) position++;
            if (position >= end) yield break;
            int start = position;
            if (IsAt("<?", start) || IsAt("<%", start) || IsAt("{{", start) || IsAt("{%", start))
            {
                // The code of a program that makes the page.
                position = Math.Min(end, FindEnd(IsAt("<?", start) ? "?>" : IsAt("<%", start) ? "%>" : IsAt("{{", start) ? "}}" : "%}", start));
                yield return (_text[start..position], null);
                continue;
            }

            position++;
            while (position < end && !Characters.IsSpace(_text[position]) && _text[position] is not ('=' or '/')) position++;
            string name = Simplify(_text[start..position]);
            if (name.StartsWith("on", StringComparison.OrdinalIgnoreCase)) name = name.ToLowerInvariant(); // Such as "onClick".
            int equals = position;
            while (equals < end && Characters.IsSpace(_text[equals])) equals++;
            if (equals >= end || _text[equals] != '=')
            {
                yield return (name, null);
                continue;
            }

            position = equals + 1;
            while (position < end && Characters.IsSpace(_text[position])) position++;
            if (position >= end)
            {
                yield return (name, "");
                yield break;
            }

            int valueStart = position;
            if (_text[position] is '"' or '\'')
            {
                int close = _text.IndexOf(_text[position], position + 1);
                position = close < 0 || close > end ? end : close + 1;
                yield return (name, _text[(valueStart + 1)..(close < 0 || close > end ? end : close)]);
            }
            else
            {
                while (position < end && !Characters.IsSpace(_text[position])) position++;
                yield return (name, _text[valueStart..position]);
            }
        }
    }
}
