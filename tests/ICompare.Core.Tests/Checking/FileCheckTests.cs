using System.Text;
using System.Text.Json;
using ICompare.Core.Checking;
using ICompare.Core.Text;

namespace ICompare.Core.Tests.Checking;

public class FileCheckTests
{
    /// <summary>What is found, as "line:column message", both counted from 1.</summary>
    private static string[] Check(string name, string text)
    {
        using var source = TextSource.FromString(text);
        return [.. FileCheck.Check(name, new TextDocument(source)).Select(problem => $"{problem.Position.Line + 1}:{problem.Position.Column + 1} {problem.Message}")];
    }

    [Theory]
    [InlineData("a.json", "{\"a\": [1, -2.5e+3, \"x\\u00e4\\n\", true, false, null, {}, []]}")]
    [InlineData("a.json", " \"only a text\" \n")]
    [InlineData("tsconfig.build.json", "// Comments\n{ /* and */ \"a\": [1, 2,], }")]
    [InlineData(".vscode/settings.json", "{ // yes\n}")]
    [InlineData("a.jsonc", "{\n  // yes\n  \"a\": 1,\n}")]
    [InlineData("a.jsonl", "{\"a\": 1}\n{\"a\": 2}\n\n[3]")]
    [InlineData("a.json5", "{a: 'x'}")]
    [InlineData("a.xml", "<?xml version=\"1.0\" encoding=\"utf-16\"?>\n<!DOCTYPE a [<!ENTITY b \"c\">]>\n<a x='1'>&b;&amp;<![CDATA[<]]></a>")]
    [InlineData("a.xml", "<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.0 Strict//EN\" \"http://www.w3.org/TR/xhtml1/DTD/xhtml1-strict.dtd\"><html>&nbsp;</html>")]
    [InlineData("a.xml", "<!DOCTYPE a SYSTEM \"own.dtd\"><a>&own;</a>")]
    [InlineData("nginx.config", "server { listen 80; }")]
    [InlineData("a.css", "@charset \"utf-8\";\n@import url(foo.css);\n/* c */ a:hover, b::before { color: red; background: url(data:image/png;base64,AAA=) }\n<!-- -->")]
    [InlineData("a.css", "@media (min-width: 1px) { a { color: red } @supports (a: b) { c { --x: { a: b }; --y:; *zoom: 1 } } }\n@font-face { src: url( \"a;b\" ) ; }")]
    [InlineData("a.css", ".a { color: red; &:hover { color: blue } .b & { margin: 0 } > p:not(.c) { width: calc(1px + (2px * 3)) } }\na[href=\"}\"] {}\n.\\31 0 {}")]
    [InlineData("a.css", ".a {\n  transition:\n    color 1s,\n    margin 2s;\n  grid-template-areas:\n    \"a b\"\n    \"c d\";\n  content: \"a\\\n b\"\n}")]
    [InlineData("a.css", "a {\n  color: red;\n  b:hover,\n  c:focus { margin: 0 }\n}")]
    [InlineData("a.css", ".a { {{ color }} }\n{% if x %}{")]
    [InlineData("a.js", "#!/usr/bin/env node\nconst a = async () => { await b?.c ?? `x${1}`; };\nreturn 5;")]
    [InlineData("a.js", "import a from 'a';\nexport default class { #x = 1; static { } }\nawait a();")]
    [InlineData("a.js", "const a = <div className=\"b\">{c}</div>;")]
    [InlineData("a.jsx", "export const A = () => <><B {...c} /></>;")]
    [InlineData("a.js", "// @flow\nconst a: number = 1;")]
    [InlineData("a.js", "")]
    [InlineData("a.ts", "const a: = ;")]
    [InlineData("a.html", "<!DOCTYPE html>\n<title>a < b</title><p>One<p>Two<br><img src=a.png><ul><li>x<li>y</ul><table><tr><td>1<td>2</table>")]
    [InlineData("a.html", "<div><!-- <b> --><svg viewBox='0 0 1 1'><path d='M0 0'/><style>a{}</style></svg><textarea></div></textarea><my-part/><input disabled /></div>")]
    [InlineData("a.html", "<script>if (a < b) document.write('<div>');</script><script type=\"text/x-template\"><div></script><script type=module>import a from 'a'</script>")]
    [InlineData("a.html", "<script>var x = {{ value }};</script><p>1 < 2 & 3</p><!--[if IE]><div><![endif]-->")]
    [InlineData("a.html", "{% if a %}<div class=\"a\">{% else %}<div>{% endif %}</div>")]
    [InlineData("a.html", "<a href=x>1</a><p><a href=y>2</a></p><p><button><p>x</p></button></p>")]
    [InlineData("a.vue", "<template><div></template>")]
    [InlineData("a.txt", "{")]
    public void FilesInOrderAreNotReported(string name, string text) => Assert.Empty(Check(name, text));

    [Theory]
    [InlineData("{\"a\": 1\n \"b\": 2}", "1:8 A comma is missing.")]
    [InlineData("[1 2\n3]", "1:3 A comma is missing.", "1:5 A comma is missing.")]
    [InlineData("{\"a\": 1,\n}", "1:8 There is a comma after the last item.")]
    [InlineData("[1,,2,]", "1:4 There is a comma too many.", "1:6 There is a comma after the last item.")]
    [InlineData("{\"a\" 1}", "1:5 A colon is missing after “a”.")]
    [InlineData("{\"a\" = 1}", "1:5 A colon is missing after “a”.")]
    [InlineData("{\"a\": }", "1:6 “a” has no value.")]
    [InlineData("{\"a\"}", "1:5 “a” has no value.")]
    [InlineData("{\"a\": , \"b\": 1}", "1:7 “a” has no value.")]
    [InlineData("{a: 'b'}", "1:2 “a” needs double quotes.", "1:5 Texts need double quotes instead of single ones.")]
    [InlineData("{\"a\": True, \"b\": yes, \"c\": 01, \"d\": 1., \"e\": .5, \"f\": +1, \"g\": 0x1F}", "1:7 “True” must be written in small letters.",
        "1:18 “yes” needs double quotes, or it is not a value.", "1:28 “01” is not a valid number.", "1:37 “1.” is not a valid number.",
        "1:46 “.5” is not a valid number.", "1:55 “+1” is not a valid number.", "1:64 “0x1F” is not a valid number.")]
    [InlineData("{\"path\": \"C:\\Users\"}", "1:13 “\\U” means nothing in JSON. A backslash in a text must be written as \\\\.")]
    [InlineData("[\"\\u12x\"]", "1:3 “\\u” needs four digits from 0 to F.")]
    [InlineData("[\"a\tb\"]", "1:4 A tab in a text must be written as \\t.")]
    [InlineData("{\"a\": \"b,\n \"c\": 1}", "1:7 This text has no closing quote.", "1:10 A comma is missing.")]
    [InlineData("{\n \"a\": [1, 2\n}", "3:1 This } does not fit to the [ in line 2.")]
    [InlineData("{\n \"a\": {\n  \"b\": 1\n}\n", "5:1 The { in line 1 is never closed.")]
    [InlineData("{}\n}", "2:1 This } closes nothing.")]
    [InlineData("{} {}", "1:4 The JSON ends before this. There can be only one value.")]
    [InlineData("{\n// one\n// two\n\"a\": 1 }", "2:1 Comments are not allowed in JSON. Many programs cannot read them.")]
    [InlineData("  ", "1:3 There is no JSON in this file.")]
    [InlineData("{\"a\": 1 § 2}", "1:9 “§” is not expected here.")]
    public void FindsMistakesInJson(string text, params string[] expected) => Assert.Equal(expected, Check("a.json", text));

    [Theory]
    [InlineData("<a>\n <b></a>", "2:7 The 'b' start tag on line 2 position 3 does not match the end tag of 'a'.")]
    [InlineData("<a>\n&x;</a>", "2:2 Reference to undeclared entity 'x'.")]
    [InlineData("<a b=1/>", "1:6 '1' is an unexpected token. The expected token is '\"' or '''.")]
    [InlineData("text", "1:1 Data at the root level is invalid.")]
    [InlineData("<a><b>\n\n", "3:1 Unexpected end of file has occurred. The following elements are not closed: b, a.")]
    [InlineData("<a/>\n<b/>", "2:2 There are multiple root elements.")]
    public void FindsTheFirstMistakeInXml(string text, string expected) => Assert.Equal([expected], Check("a.xml", text));

    [Fact]
    public void XmlCannotFillTheMemory()
    {
        string entities = string.Concat(Enumerable.Range(1, 9).Select(i => $"<!ENTITY a{i} \"{string.Concat(Enumerable.Repeat($"&a{i - 1};", 20))}\">"));
        Assert.Single(Check("a.xml", $"<!DOCTYPE a [<!ENTITY a0 \"abcdefghij\">{entities}]><a>&a9;</a>"));
    }

    [Theory]
    [InlineData("a {\n  color: red\n  margin: 0;\n}", "2:13 A ; is missing.")]
    [InlineData("a { color red; }", "1:5 “color red” has no value. It needs a : and what comes after it.")]
    [InlineData("a { color: ; }", "1:5 “color” has no value.")]
    [InlineData("a { color: red;\nb { margin: 0 }", "1:3 This { is never closed.")]
    [InlineData("a { color: red }\n}\nb {}", "2:1 This } closes nothing.")]
    [InlineData("a { width: calc(1px + 2px; }\nb { }", "1:16 This ( is never closed.")]
    [InlineData("a { content: \"x; }\nb { }", "1:14 This text has no closing quote.", "1:3 This { is never closed.")]
    [InlineData("/* one\na {}", "1:1 This comment never ends.")]
    [InlineData("a {\n // one\n color: red;\n}", "2:2 // does not start a comment in CSS. Use /* and */ instead.")]
    [InlineData("a {}\nb", "2:1 “b” has no block in { }.")]
    [InlineData("a {\n  color: red\n  b { margin: 0 }\n}", "2:13 A ; is missing.")]
    [InlineData("a { 1px: 2 }", "1:5 “1px” is not the name of a property.")]
    public void FindsMistakesInCss(string text, params string[] expected) => Assert.Equal(expected.Order(StringComparer.Ordinal), Check("a.css", text).Order(StringComparer.Ordinal));

    [Theory]
    [InlineData("function a() {\n  b(1;\n}", "2:6 Unexpected token ';'.")]
    [InlineData("const a = {\n  b: 1\n  c: 2\n};", "3:3 Unexpected identifier 'c'.")]
    [InlineData("if (a) {\n  b();\n", "3:1 Unexpected end of input.")]
    [InlineData("let a = 1;\nlet a = 2;", "2:5 Identifier 'a' has already been declared.")]
    [InlineData("let a = 'b;\n", "1:9 Invalid or unexpected token.")]
    [InlineData("import a from 'a';\nlet b = ;", "2:9 Unexpected token ';'.")]
    [InlineData("const a = <div><b></div>;", "1:25 Unterminated JSX contents.")]
    public void FindsTheFirstMistakeInScripts(string text, string expected) => Assert.Equal([expected], Check("a.js", text));

    [Theory]
    [InlineData("<div>\n<p>a</p>", "1:1 <div> is never closed.")]
    [InlineData("<p>a</p></div>", "1:9 </div> closes nothing.")]
    [InlineData("<div><span>a</div>", "1:6 <span> is not closed before </div> in line 1.")]
    [InlineData("<b><i>a</b></i>", "1:4 <i> is not closed before </b> in line 1.")]
    [InlineData("<p>a\n<div>b</div>\n</p>", "3:1 </p> closes nothing, because <div> in line 2 ended the paragraph.")]
    [InlineData("<a href=1>x\n<a href=2>y</a>", "1:1 <a> is not closed before the next <a> in line 2.")]
    [InlineData("<br></br>", "1:5 <br> has no end, so there must be no </br>.")]
    [InlineData("<div/>a", "1:1 <div /> does not close itself in HTML. It needs </div>.")]
    [InlineData("<div class=\"a>b</div>\n<div class=\"c\"></div>", "1:12 The quote of “class” is not closed.")]
    [InlineData("<a href=\"x>y</a>", "1:9 The quote of “href” is not closed.")]
    [InlineData("<div\n<b>a</b></div>", "1:1 <div has no >.")]
    [InlineData("<div><b>a</b</div>", "1:10 </b has no >.")]
    [InlineData("<img src=a class=b SRC=c>", "1:20 “SRC” is there twice, and only the first one counts.")]
    [InlineData("a <!-- b", "1:3 This comment never ends.")]
    [InlineData("<script>\nif (a {\n</script>", "2:7 Unexpected token '{'.")]
    [InlineData("<b></b><style>a {\n  color red }</style>", "2:3 “color red” has no value. It needs a : and what comes after it.")]
    [InlineData("<script type=\"application/ld+json\">{ \"a\": 1,\n\"b\" 2 }</script>", "2:4 A colon is missing after “b”.")]
    [InlineData("<script>a()", "1:1 <script> is never closed.")]
    public void FindsMistakesInHtml(string text, params string[] expected) => Assert.Equal(expected.Order(StringComparer.Ordinal), Check("a.html", text).Order(StringComparer.Ordinal));

    [Fact]
    public void StopsAfterManyMistakes() => Assert.Equal(100, Check("a.json", $"[{string.Concat(Enumerable.Repeat("x, ", 5000))}1]").Length);

    [Fact]
    public void AgreesWithTheParserOfDotNetAboutJson()
    {
        var random = new Random(11);
        string[] parts = ["{", "}", "[", "]", ",", ":", "\"a\"", "\"\\u12aF\"", "\"\\x\"", "1", "-1.5e3", "01", "true", "nul", " ", "\n", "/", "\"", "\\", "\t", "é"];
        string[] whole = ["{\"a\": [1, 2, {\"b\": null}], \"c\": {}}", "[[], [true, -0.1E-2, \"\\\"\"], {\"x\": {\"y\": []}}]", "{\"a\":1,\n\"b\":\"\",\"c\":[{}]}"];
        int valid = 0;
        for (int round = 0; round < 60_000; round++)
        {
            var text = new StringBuilder(whole[random.Next(whole.Length)]);
            for (int i = random.Next(3); i > 0; i--)
            {
                int start = random.Next(text.Length);
                if (random.Next(2) == 0) text.Remove(start, random.Next(1, Math.Min(4, text.Length - start + 1)));
                if (random.Next(2) == 0) text.Insert(Math.Min(start, text.Length), parts[random.Next(parts.Length)]);
                if (text.Length == 0) text.Append(' ');
            }

            bool isValid = true;
            try
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text.ToString()));
                while (reader.Read())
                {
                }
            }
            catch (JsonException)
            {
                isValid = false;
            }

            if (isValid) valid++;
            string[] found = Check("a.json", text.ToString());
            Assert.True(found.Length == 0 == isValid, $"{text}\n{string.Join('\n', found)}");
        }

        Assert.InRange(valid, 10_000, 50_000);
    }

    [Theory]
    [InlineData("a.css")]
    [InlineData("a.html")]
    [InlineData("a.js")]
    [InlineData("a.xml")]
    [InlineData("a.json")]
    public void NothingMakesItFail(string name)
    {
        var random = new Random(12);
        const string Signs = "<>/='\"{}()[];:,.!-*\\@#&? \n\nabpAz1";
        string[] words = ["<p>", "</p>", "<div ", "<script>", "</script>", "<style>", "<!--", "-->", "url(", "/*", "*/", "a{b:c}", "--x:", "&amp;", "<svg>", "//"];
        for (int round = 0; round < 5000; round++)
        {
            string text = string.Concat(Enumerable.Range(0, random.Next(40)).Select(_ => random.Next(4) == 0 ? words[random.Next(words.Length)] : Signs[random.Next(Signs.Length)].ToString()));
            using var source = TextSource.FromString(text);
            var document = new TextDocument(source);
            foreach (var (position, message) in FileCheck.Check(name, document))
            {
                Assert.NotEmpty(message);
                Assert.InRange(position.Line, 0, document.LineCount - 1);
                Assert.InRange(position.Column, 0, document.GetLineText(position.Line).Length + 1);
            }
        }
    }

    [Theory]
    [InlineData("a.json", "[", 200_000)]
    [InlineData("a.json", "{\"a\":", 200_000)]
    [InlineData("a.js", "(", 200_000)]
    [InlineData("a.js", "[", 200_000)]
    [InlineData("a.js", "a=>{", 200_000)]
    [InlineData("a.js", "<a>", 100_000)]
    [InlineData("a.js", "`${", 100_000)]
    [InlineData("a.css", "a{", 200_000)]
    [InlineData("a.css", "@media(", 100_000)]
    [InlineData("a.html", "<div>", 100_000)]
    [InlineData("a.html", "<p><b>", 50_000)]
    [InlineData("a.html", "</div>", 100_000)]
    [InlineData("a.html", "<svg><a", 50_000)]
    [InlineData("a.xml", "<a>", 200_000)]
    public Task SurvivesDeepNesting(string name, string part, int count) =>
        Task.Run(() => Check(name, string.Concat(Enumerable.Repeat(part, count)))).WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public void ReadsDocumentsOfAnyShape()
    {
        var random = new Random(13);
        foreach (var format in new[] { TextFormat.Utf8, new TextFormat(Encoding.Unicode, true) })
        {
            foreach (int longest in new[] { 10, 5000, 200_000 })
            {
                var lines = Enumerable.Range(0, longest == 10 ? 5000 : 40).Select(_ => string.Concat(Enumerable.Range(0, random.Next(longest)).Select(_ => "aé€😀"[random.Next(3)] + (random.Next(9) == 0 ? "😀" : ""))));
                string text = string.Join('\n', lines);
                using var source = TextSource.FromBytes(format.Encoding.GetBytes(text), format);
                using var whole = new DocumentReader(new TextDocument(source), default);
                Assert.Equal(text, whole.ReadToEnd());
                using var single = new DocumentReader(new TextDocument(source), default);
                Assert.Equal(text[..Math.Min(text.Length, 50_000)], string.Concat(Enumerable.Range(0, Math.Min(text.Length, 50_000)).Select(_ => (char)single.Read())));
            }
        }
    }
}
