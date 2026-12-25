using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Tidying;

namespace ICompare.Core.Tests.Tidying;

/// <summary>What JSON, XML, CSS and HTML files look like when they are tidied up.</summary>
public sealed class TidierTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private async Task<string> TidyAsync(string name, string text, bool sortsNames = false)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        using var session = await TextCompareSession.OpenAsync(path, path, CompareOptions.Default);
        using var tidied = await session.TidyAsync(new TidyOptions(sortsNames), CompareOptions.Default);
        Assert.True(tidied.Diff.IsIdentical);
        return string.Join('\n', Enumerable.Range(0, tidied.Left.LineCount).Select(line => tidied.Left.GetLineText(line)));
    }

    /// <summary>Checks the result, and that tidying up twice changes nothing more.</summary>
    private async Task CheckAsync(string name, string text, string expected, bool sortsNames = false)
    {
        expected = expected.ReplaceLineEndings("\n");
        Assert.Equal(expected, await TidyAsync(name, text, sortsNames));
        Assert.Equal(expected, await TidyAsync(name, expected, sortsNames));
    }

    private async Task<bool> AreSameAsync(string name, string left, string right, bool sortsNames = false) =>
        await TidyAsync(name, left, sortsNames) == await TidyAsync(name, right, sortsNames);

    [Fact]
    public Task JsonHasOneItemInEachLine() => CheckAsync("a.json", """{"name":"Lamp","price":12.50,"tags":["a","b"],"empty":{},"none":[ ],"size":{"h":2,"w":null}}""", """
        {
          "name": "Lamp",
          "price": 12.50,
          "tags": [
            "a",
            "b"
          ],
          "empty": {},
          "none": [],
          "size": {
            "h": 2,
            "w": null
          }
        }
        """);

    [Theory]
    [InlineData("""["é"]""", """["\u00e9"]""", true)]
    [InlineData("""["a/b"]""", """["a\/b"]""", true)]
    [InlineData("""["\t"]""", """["\u0009"]""", true)]
    [InlineData("""["\ud83d\ude00"]""", """["😀"]""", true)]
    [InlineData("""["\ud83d"]""", """["\ud83e"]""", false)]
    [InlineData("""["a "]""", """["a"]""", false)]
    [InlineData("""["A"]""", """["a"]""", false)]
    [InlineData("[1.0]", "[1]", false)]
    [InlineData("[1]", "[\"1\"]", false)]
    [InlineData("""{"a":1,"b":2}""", """{"b":2,"a":1}""", false)]
    [InlineData("[1,2]", "[\r\n\t1,\r\n\t2\r\n]\r\n", true)]
    public async Task JsonIsTheSameIfAProgramReadsTheSame(string left, string right, bool isSame) => Assert.Equal(isSame, await AreSameAsync("a.json", left, right));

    [Fact]
    public async Task JsonCanBeSorted()
    {
        Assert.True(await AreSameAsync("a.json", """{"b":[{"y":1,"x":[2,1]}],"a":2}""", """{"a":2,"b":[{"x":[2,1],"y":1}]}""", sortsNames: true));
        Assert.False(await AreSameAsync("a.json", "[1,2]", "[2,1]", sortsNames: true)); // The order of a list means something.
    }

    [Fact]
    public Task JsonKeepsComments() => CheckAsync("tsconfig.json", "// All\n{\"a\":1,/* one */\"b\":[1,// first\n2,],}", """
        // All
        {
          "a": 1,
          /* one */
          "b": [
            1, // first
            2
          ]
        }
        """);

    [Fact]
    public Task EveryLineOfJsonLinesIsTidiedUp() => CheckAsync("a.jsonl", "{\"a\":1}\n{\"a\":[]}\n", """
        {
          "a": 1
        }
        {
          "a": []
        }
        """);

    [Fact]
    public Task CssHasOnePropertyInEachLine() => CheckAsync("a.css",
        "/* Colours */.a,.b>c{color:#FF0000;margin:0 .5em;background:url(a.png)}@media (min-width:600px){.a:hover{color:Red!important}}", """
        /* Colours */
        .a,
        .b > c {
          color: #f00;
          margin: 0 0.5em;
          background: url("a.png");
        }

        @media (min-width: 600px) {
          .a:hover {
            color: Red !important;
          }
        }
        """);

    [Theory]
    [InlineData("a{color:#ABCDEF}", "a { color: #abcdef; }", true)]
    [InlineData("a{content:'x'}", "a{content:\"x\"}", true)]
    [InlineData("a{width:calc(1px + 2px)}", "a{width:calc(1px  +  2px)}", true)]
    [InlineData("a b{}", "a  b{}", true)]
    [InlineData("a b{}", "ab{}", false)]
    [InlineData("a .b{}", "a.b{}", false)]
    [InlineData("a :hover{}", "a:hover{}", false)]
    [InlineData("a{margin:-1px}", "a{margin:1px}", false)]
    [InlineData("a{margin:1px 2px}", "a{margin:2px 1px}", false)]
    [InlineData(".A{}", ".a{}", false)]
    [InlineData("a{content:' '}", "a{content:'  '}", false)]
    [InlineData(".a,.b{}", ".b,.a{}", false)]
    public async Task CssIsTheSameIfABrowserSeesTheSame(string left, string right, bool isSame) => Assert.Equal(isSame, await AreSameAsync("a.css", left, right));

    [Fact]
    public async Task SelectorsCanBeSortedButNotProperties()
    {
        Assert.True(await AreSameAsync("a.css", ".b,.a{color:red}", ".a,.b{color:red}", sortsNames: true));
        Assert.False(await AreSameAsync("a.css", "a{margin:0;margin-top:1px}", "a{margin-top:1px;margin:0}", sortsNames: true));
    }

    [Fact]
    public Task XmlHasOneElementInEachLine() => CheckAsync("a.xml",
        """<?xml version="1.0"?><shop xmlns="urn:x"><!-- all --><item id='1' b="2"><name>Lamp &#38; more</name><empty></empty></item><p>Some <b>bold</b> text</p></shop>""", """
        <?xml version="1.0"?>
        <shop xmlns="urn:x">
          <!-- all -->
          <item id="1" b="2">
            <name>Lamp &amp; more</name>
            <empty/>
          </item>
          <p>Some <b>bold</b> text</p>
        </shop>
        """);

    [Theory]
    [InlineData("<a b='1'  c='2' />", "<a b=\"1\" c=\"2\"></a>", true)]
    [InlineData("<a>&#233;</a>", "<a>é</a>", true)]
    [InlineData("<a><b/><c/></a>", "<a>\r\n    <b/>\r\n    <c/>\r\n</a>", true)]
    [InlineData("<a x=\"1\" xmlns=\"urn:x\"/>", "<a xmlns=\"urn:x\" x=\"1\"/>", true)]
    [InlineData("<a b=\"1\" c=\"2\"/>", "<a c=\"2\" b=\"1\"/>", false)]
    [InlineData("<a><b/><c/></a>", "<a><c/><b/></a>", false)]
    [InlineData("<a>one two</a>", "<a>onetwo</a>", false)]
    [InlineData("<a>one <b>two</b></a>", "<a>one<b>two</b></a>", false)]
    [InlineData("<a xml:space=\"preserve\"> <b/></a>", "<a xml:space=\"preserve\"><b/></a>", false)]
    [InlineData("<a>&lt;b/&gt;</a>", "<a><b/></a>", false)]
    public async Task XmlIsTheSameIfAProgramReadsTheSame(string left, string right, bool isSame) => Assert.Equal(isSame, await AreSameAsync("a.xml", left, right));

    [Fact]
    public async Task AttributesCanBeSortedButNotElements()
    {
        Assert.True(await AreSameAsync("a.xml", "<a b=\"1\" c=\"2\"/>", "<a c=\"2\" b=\"1\"/>", sortsNames: true));
        Assert.False(await AreSameAsync("a.xml", "<a><b/><c/></a>", "<a><c/><b/></a>", sortsNames: true));
        Assert.True(await AreSameAsync("a.html", "<a b=\"1\" c=\"2\">x</a>", "<a c=\"2\" b=\"1\">x</a>", sortsNames: true));
    }

    [Fact]
    public Task HtmlHasOneBlockInEachLine() => CheckAsync("a.html",
        """
        <!doctype HTML><html><head><title>Shop</title><style>a{color:red}</style><script>if(a<b)c()</script></head><body class="b  a"><p>One<p>Two <b>bold</b>,<br>three<ul><li>a<li>b</ul><pre>  x
           y</pre><img alt=x src='a.png'></body></html>
        """, """
        <!DOCTYPE html>
        <html>
          <head>
            <title>Shop</title>
            <style>
              a {
                color: red;
              }
            </style>
            <script>
              if(a<b)c()
            </script>
          </head>
          <body class="b a">
            <p>One</p>
            <p>
              Two <b>bold</b>,<br>
              three
            </p>
            <ul>
              <li>a</li>
              <li>b</li>
            </ul>
            <pre>  x
           y</pre>
            <img alt="x" src="a.png">
          </body>
        </html>
        """);

    [Theory]
    [InlineData("<ul><li>a<li>b</ul>", "<ul>\n  <li>a</li>\n  <li>b</li>\n</ul>", true)]
    [InlineData("<P CLASS=x>a</P>", "<p class=\"x\">a</p>", true)]
    [InlineData("<p>a &amp; b</p>", "<p>\n  a &#38; b\n</p>", true)]
    [InlineData("<p>one\ntwo   three</p>", "<p>one two three</p>", true)]
    [InlineData("<input disabled>", "<input disabled=\"\" />", true)]
    [InlineData("<a style=\"color:red;margin:0\">x</a>", "<a style=\"color: red; margin: 0;\">x</a>", true)]
    [InlineData("<b>a</b><i>b</i>", "<b>a</b> <i>b</i>", false)]
    [InlineData("<p>a&nbsp;b</p>", "<p>a b</p>", false)]
    [InlineData("<pre>a  b</pre>", "<pre>a b</pre>", false)]
    [InlineData("<a href=\"X\">x</a>", "<a href=\"x\">x</a>", false)]
    [InlineData("<p>a</p>", "<div>a</div>", false)]
    public async Task HtmlIsTheSameIfABrowserShowsTheSame(string left, string right, bool isSame) => Assert.Equal(isSame, await AreSameAsync("a.html", left, right));

    [Theory]
    [InlineData("a.json", "")]
    [InlineData("a.json", " \n")]
    [InlineData("a.css", "")]
    [InlineData("a.xml", "\n\n")]
    [InlineData("a.html", "")]
    [InlineData("a.css", "}}}")]
    [InlineData("a.html", "<")]
    [InlineData("a.html", "</p><!--")]
    [InlineData("a.html", "<a href=\"")]
    [InlineData("a.html", "<script>")]
    [InlineData("a.html", "<table><p>x</table>")]
    public async Task NothingIsTooStrangeOrEmpty(string name, string text)
    {
        string tidied = await TidyAsync(name, text);
        Assert.Equal(string.IsNullOrWhiteSpace(text), tidied.Length == 0);
        Assert.Equal(tidied, await TidyAsync(name, tidied));
    }

    [Theory]
    [InlineData("a.json", "{\"a\":1,\n\"b\"}", 2)]
    [InlineData("a.xml", "<a>\n<b>\n</a>", 3)]
    [InlineData("a.xhtml", "<html><br></html>", 1)]
    public async Task BrokenFilesStayAsTheyAre(string name, string text, int line)
    {
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => TidyAsync(name, text));
        Assert.StartsWith($"{name} has an error in line {line}, so it cannot be tidied up. ", error.Message);
    }

    [Theory]
    [InlineData("a.json", true)]
    [InlineData("a.JSONC", true)]
    [InlineData("a.svg", true)]
    [InlineData("a.csproj", true)]
    [InlineData("a.htm", true)]
    [InlineData("a.css", true)]
    [InlineData("a.scss", false)]
    [InlineData("a.js", false)]
    [InlineData("a.cs", false)]
    [InlineData("a.txt", false)]
    public void KnowsWhatCanBeTidiedUp(string path, bool expected) => Assert.Equal(expected, Tidier.CanTidy(path));

    [Fact]
    public async Task DeepAndUnfinishedFilesAreNoProblem()
    {
        string json = new string('[', 5_000) + new string(']', 5_000);
        Assert.Equal(9_998, (await TidyAsync("a.json", json)).Count(c => c == '\n'));
        await TidyAsync("a.html", string.Concat(Enumerable.Repeat("<div>", 5_000)));
        await TidyAsync("a.css", "a{b:url(");
        await TidyAsync("a.css", string.Concat(Enumerable.Repeat("a{", 5_000)));
    }
}
