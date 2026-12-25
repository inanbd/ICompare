using ICompare.Core.Syntax;
using ICompare.Core.Text;

namespace ICompare.Core.Tests.Syntax;

public class LanguageTests
{
    private static readonly Dictionary<TokenKind, char> Letters = new()
    {
        [TokenKind.Comment] = 'c', [TokenKind.Keyword] = 'k', [TokenKind.Text] = 't', [TokenKind.Number] = 'n',
        [TokenKind.Name] = 'N', [TokenKind.Attribute] = 'a', [TokenKind.Directive] = 'd',
    };

    /// <summary>Writes the kind of every token below its characters, and checks that the state is the same without tokens.</summary>
    private static string Scan(Language language, string text)
    {
        var result = new List<string>();
        var tokens = new TokenList();
        int state = 0;
        foreach (string line in text.Split('\n'))
        {
            char[] kinds = [.. line.Select(c => c == '\t' ? '\t' : ' ')];
            int next = language.Scan(line, state, tokens), end = 0;
            foreach (var token in tokens.Take())
            {
                Assert.True(token.Start >= end && token.Length > 0 && token.End <= line.Length, $"{language.Name}: {token} in: {line}");
                end = token.End;
                kinds.AsSpan(token.Start, token.Length).Fill(Letters[token.Kind]);
            }

            Assert.True(next >= 0, $"{language.Name}: {next} after: {line}");
            Assert.True(next == language.Scan(line, state, null), $"{language.Name}: another state without tokens after: {line}\nof:\n{text}");
            Assert.True(next == 0 || language.HasState, $"{language.Name}: {next} after: {line}");
            state = next;
            result.Add(new string(kinds).TrimEnd());
        }

        return string.Join('\n', result);
    }

    /// <param name="lines">Lines of code. Below each of them are the first letters of what its characters are.</param>
    private static void AssertTokens(string file, string lines)
    {
        string[] all = lines.ReplaceLineEndings("\n").Split('\n');
        string[] code = [.. all.Where((_, i) => i % 2 == 0)];
        var language = Languages.Find(file);
        Assert.NotNull(language);
        string[] kinds = Scan(language, string.Join('\n', code)).Split('\n');
        Assert.Equal(string.Join('\n', all), string.Join('\n', code.SelectMany((line, i) => (string[])[line, kinds[i]])));
    }

    [Fact]
    public void KnowsCSharp() =>
        AssertTokens("a.cs", """"""
            #region Don't mind the "quote
            ddddddd
            public int Add(int a, char b = '"') => a + 0x1F + 1_000.5e-3m; /* one */ return;
            kkkkkk kkk     kkk    kkkk     ttt         nnnn   nnnnnnnnnnn  ccccccccc kkkkkk
            var x = $"{(a ? "yes" : $"{b}")} {{" + @"C:\" + obj.@class.default;
            kkk     tttttttttttttttttttttttttttt   tttttt
            var y = @"first ""line""
            kkk     tttttttttttttttt
              " + "\"";
            ttt   tttt
            string raw = """
            kkkkkk       ttt
              a "" b /* no comment
            tttttttttttttttttttttt
              """"; /* a
            tttttt  cccc
             // b */ null
            cccccccc kkkk
            'a' + '\u0041' + don't
            ttt   tttttttt
            """""");

    [Fact]
    public void KnowsTheTemplatesAndExpressionsOfJavaScript() =>
        AssertTokens("a.ts", """
            const a = `x ${b ? `y${1}` : '}'} z` / 2 / 3; // c
            kkkkk     ttttt    ttttntt   ttttttt   n   n  cccc
            return /[/'"]\/`/gi.test(s) ? `one
            kkkkkk tttttttttttt           tttt
            two ${list.map(i => {
            tttttt
              return `<li>${i}</li>`; /* } */
              kkkkkk ttttttt ttttttt  ccccccc
            })} three` + 1;
              tttttttt   n
            @Component({ $kind: 'it\'s' })
            dddddddddd          ttttttt
            """);

    [Fact]
    public void KnowsWebPages() =>
        AssertTokens("a.html", """
            <!DOCTYPE html>
            ddddddddddddddd
            <p class="a > b" id=x hidden>Tom &amp; Jerry & co 1 < 2</p><br/>
            NN aaaaa ttttttt aa t aaaaaaN    nnnnn                 NNNNNNNNN
            <!-- <b>
            cccccccc
            --> <style>a:hover { color: #fff; }
            ccc NNNNNNNNNNNNNN   aaaaa  nnnn
            /* a */ </style><script
            ccccccc NNNNNNNNNNNNNNN
              src='a.js'>let a = `</div>
              aaa ttttttNkkk     ttttttt
            `; // </script>
            t  cccNNNNNNNNN
            let me <Script>let it = '</script>'
                   NNNNNNNNkkk      tNNNNNNNNN
            """);

    [Fact]
    public void KnowsXml() =>
        AssertTokens("App.csproj", """
            <?xml version="1.0"?><!DOCTYPE a [
            dddddddddddddddddddddddddddddddddd
              <!ELEMENT a (b)>
            dddddddddddddddddd
            ]><a:b.c x:Name="it's
            ddNNNNNN aaaaaa ttttt
            two"/><script>if (a) 'b</script>
            ttttNNNNNNNNNN         NNNNNNNNN
            <![CDATA[ <a> ]] ]]>&#160;
            ttttttttttttttttttttnnnnnn
            """);

    [Fact]
    public void KnowsPhpInWebPages() =>
        AssertTokens("a.php", """
            <a href="<?= $url ?>" x>1</a><?php // done ?>
            NN aaaa tddd aaaa ddt aN NNNNddddd ccccccccdd
            <script>let a = '<?php echo "?>"; ?>';</script>
            NNNNNNNNkkk     tddddd kkkk tttt  ddttNNNNNNNNN
            <?php #[Attribute]
            ddddd
            /* ?> */ FOREACH ($a as $b) { $c = <<<EOT
            cccccccc kkkkkkk  aa kk aa    aa   tttttt
              it's text
            ttttttttttt
              EOT . 'a'; # end
            ttttt   ttt  ccccc
            """);

    [Fact]
    public void KnowsStyles() =>
        AssertTokens("a.scss", """
            @media (min-width: 100px) { a:hover, .b { margin: 0 -1.5em !important; background: url(//x/y) } }
            kkkkkk             nnnnn    NNNNNNN  NN   aaaaaa  n nnnnnn kkkkkkkkkk  aaaaaaaaaa      ttttt
            $size: 10px; // it's
            aaaaa  nnnn  ccccccc
            #id > li[type="a b"],
            NNN N NNNNNNNNtttttN
            b { transition: a 1s, /* x
            N   aaaaaaaaaa    nn  cccc
            */ b 2s; grid: "a"
            cc   nn  aaaa  ttt
            }

            """);

    [Fact]
    public void KnowsPython() =>
        AssertTokens("a.py", """"""
            @cache
            dddddd
            def f(a=1.5): # it's
            kkk     nnn   cccccc
                """One 'line'
                ttttttttttttt
                # no comment""" + 'a\'b' or x.is
            ttttttttttttttttttt   tttttt kk
                s = 'one \
                    tttttt
            two' in s
            tttt kk
            """""");

    [Fact]
    public void KnowsShell() =>
        AssertTokens("run.sh", """
            #!/bin/sh
            ccccccccc
            if [ "$a#b" = 'it is' ]; then echo a#b ${c} \' $((1 << N)) # d
            kk   tttttt   ttttttt    kkkk kkkk     aaa        n        ccc
            cat <<-'EOF' | wc -l
                tttttttt
              it's $a
            ttttttttt
            	EOF
            tttt
            echo 'a
            kkkk tt
            b' done
            tt kkkk
            """);

    [Fact]
    public void KnowsYaml() =>
        AssertTokens("a.yaml", """
            %YAML 1.2
            ddddddddd
            name: 'it''s' # c
            NNNN  ttttttt ccc
            - run: | # script
              NNN  d cccccccc
                if: true
                tttttttt


              "on": [push, yes, 1.5, 2 b, &x *y]
              NNNN         kkk  nnn       dd dd
            url: http://a#b
            NNN
            text: "one
            NNNN  tttt
            two": 1
            tttt  n
            """);

    [Fact]
    public void KnowsMarkdown() =>
        AssertTokens("README.md", """
            # Title `a`
            NNNNNNNNNNN
            1. See [this](http://a) and ``a`b`` <!-- c
            kk            aaaaaaaa      ttttttt cccccc
            d --> `
            ccccc
            ```js
            ttttt
            ~~~
            ttt
            ```
            ttt
            - a
            k
            """);

    [Fact]
    public void KnowsOtherSettingsFiles()
    {
        AssertTokens("a.ini", """
            ; it's
            cccccc
            [a.b]
            kkkkk
            key = 'value ; 1
            NNN
            """);
        AssertTokens("a.toml", """
            [a."b"] # c
            kkkkkkk
            list = [ # c
            NNNN     ccc
              [1, true],
               n  kkkk
            ]

            s = '''a
            N   tttt
            b = 1''' # c
            tttttttt ccc
            """);
        AssertTokens("b.toml", """
              '''a name='b'>''', # c
              ttttttttttttttttt  ccc
            """);
        AssertTokens("a.json", """
            { "a": [1.5e+3, true, "b"], // c
              NNN   nnnnnn  kkkk  ttt   cccc
              "c\"" : null }
              NNNNN   kkkk
            """);
    }

    [Fact]
    public void KnowsWhatOtherLanguagesDoDifferently()
    {
        AssertTokens("a.rs", """
            let c: &'a str = r#"a"b"#; /* /* */ */ '\'' b'"'
            kkk        kkk     tttttt  ccccccccccc tttt  ttt
            """);
        AssertTokens("a.cpp", """
            #include <a/b.h> // c
            dddddddd ttttttt cccc
            auto s = R"x(")"
            kkkk      tttttt
            )y" )x" + 1;
            ttttttt   n
            """);
        AssertTokens("a.lua", """
            a[b[1]] = [[x --[[
                n     tttttttt
            ]] --[==[ ]]
            tt ccccccccc
            ]==] end
            cccc kkk
            """);
        AssertTokens("a.sql", """
            SELECT 'it''s', "a" FROM t -- c
            kkkkkk ttttttt  ttt kkkk   cccc
            Where a = 'one
            kkkkk     tttt
            two'
            tttt
            """);
        AssertTokens("a.ps1", """"""
            <# a
            cccc
            #> If ($a.If -eq "`"""b") { Get-Item } # c
            cc kk  aa        ttttttt               ccc
            $x = @"
            aa   tt
            it's "@
            ttttttt
            "@ + 'a'
            tt   ttt
            """""");
        AssertTokens("a.bat", """
            @REM it's
             cccccccc
            :: a
            cccc
            set a=%b% & rem c
            kkk   aaa   ccccc
            """);
        AssertTokens("a.vb", """
            If a = "b""c" Then ' it's
            kk     tttttt kkkk cccccc
            #If DEBUG
            ddd
            """);
        AssertTokens("a.pas", """
            { a
            ccc
            b } Begin s := 'it''s'; // c
            ccc kkkkk      ttttttt  cccc
            """);
        AssertTokens("a.go", """
            x := `a\` + '\n' // c
                 tttt   tttt cccc
            y := `
                 t
            `
            t
            """);
        AssertTokens("a.rb", """
            =begin
            cccccc
            =end
            cccc
            a << b; c = <<~SQL
                        tttttt
             it's
            ttttt
             SQL
            tttt
            @x = 1
            aa   n
            """);
        AssertTokens("b.rb", """
            work =~ /^#{wrap}/ # c
                               ccc
            """);
        AssertTokens("a.pl", """
            =head1 It's
            ccccccccccc
            =cut
            cccc
            my $a = "b"; # c
            kk aa   ttt  ccc
            """);
        AssertTokens("b.pl", """
            $a{$"} = $'; # c
            aa           ccc
            """);
        AssertTokens("Makefile", """
            a: b # c
                 ccc
            	echo $(HOME)
            	     aaaaaa
            """);
    }

    [Theory]
    [InlineData("C:\\a\\Program.cs", "C#")]
    [InlineData("/home/a.b/Dockerfile", "Dockerfile")]
    [InlineData("app.config.OLD", "XML")]
    [InlineData("a.json.bak~", "JSON")]
    [InlineData("package-lock.json", "JSON")]
    [InlineData("view.blade.php", "PHP")]
    [InlineData("sftp://host/a/.editorconfig", "INI")]
    [InlineData("NUL", null)]
    [InlineData("notes.txt", null)]
    [InlineData("cs", null)]
    [InlineData("", null)]
    public void FindsTheLanguageByTheName(string path, string? name) => Assert.Equal(name, Languages.Find(path)?.Name);

    [Theory]
    [InlineData("#!/usr/bin/env python3\n", "Python")]
    [InlineData("#!/bin/bash", "Shell")]
    [InlineData("<?xml version=\"1.0\"?>", "XML")]
    [InlineData("<!doctype HTML>", "HTML")]
    [InlineData("Hello", null)]
    public void FindsTheLanguageByTheFirstLine(string text, string? name) =>
        Assert.Equal(name, Language.Find("file", new TextDocument(TextSource.FromString(text)))?.Name);

    [Fact]
    public void AllLanguagesSurviveAnyText()
    {
        string[] pieces =
        [
            "\"", "'", "`", "\"\"\"", "'''", "/*", "*/", "//", "#", "<!--", "-->", "<", ">", "</", "/>", "<?php", "?>", "<?", "<script>", "</script>", "<style>",
            "</style>", "{", "}", "${", "(", ")", "[", "]", "=", ":", ";", ",", " ", " ", " ", "\t", "\\", "/", "@", "$", "%", "&", "&lt;", "|", "-", "--", "- ",
            "a", "if", "rem", "R\"x(", ")x\"", "r#\"", "\"#", "[[", "]]", "--[==[", "]==]", "<<EOF", "<<<EOF", "<<~EOF", "EOF", "=begin", "=end", "=cut", "(*", "*)",
            "<#", "#>", "@\"", "$\"", "$@\"", "\"@", "1", "0x1", ".5", "1e-5", "é", "漢", "😀", "\0", "\uD83D", "#if", "#region", "url(", "```", "~~~", "|", "\\\"",
        ];
        var random = new Random(3);
        foreach (var language in Languages.All)
        {
            for (int round = 0; round < 400; round++)
            {
                Scan(language, string.Join('\n', Enumerable.Range(0, 6).Select(_ => string.Concat(Enumerable.Range(0, random.Next(12)).Select(_ => pieces[random.Next(pieces.Length)])))));
            }
        }
    }
}
