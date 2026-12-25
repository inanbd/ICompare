using ICompare.Core.Editing;
using ICompare.Core.Syntax;
using ICompare.Core.Text;

namespace ICompare.Core.Tests.Syntax;

public class SyntaxMapTests
{
    private static readonly Language CSharp = Languages.Find("a.cs")!;

    private static TextDocument Create(string text) => new(TextSource.FromString(text));

    /// <summary>Goes through all lines from the start, without a map.</summary>
    private static List<int> GetStates(TextDocument document, Language language)
    {
        var states = new List<int>();
        int state = 0;
        for (int i = 0; i < document.LineCount; i++)
        {
            states.Add(state);
            state = language.Scan(document.GetLineText(i), state, null);
        }

        return states;
    }

    /// <summary>Text with some comments and texts that go over many lines.</summary>
    private static string CreateText(Random random, int lines, int rarity) =>
        string.Concat(Enumerable.Range(0, lines).Select(i => (random.Next(rarity) switch { 0 => "/* a", 1 => "b */", 2 => "x = @\"", 3 => "\"", _ => $"int a{i} = \"b\"; // c" }) + "\n"));

    [Fact]
    public void KnowsTheStartOfEveryLine()
    {
        var random = new Random(5);
        for (int round = 0; round < 40; round++)
        {
            // Large enough for several parts that are read at the same time.
            string text = CreateText(random, 3000, random.Next(4, 3000));
            var document = new TextDocument(TextSource.Open(new MemoryByteSource(System.Text.Encoding.UTF8.GetBytes(text)), null, null, null, default, blockSize: 4096));
            var map = SyntaxMap.Create(document, CSharp);
            Assert.True(map.IsComplete);
            Assert.Equal(GetStates(document, CSharp), map.GetStates());
        }
    }

    [Fact]
    public void FollowsEveryEdit()
    {
        var random = new Random(6);
        string[] inserts = ["/*", "*/", "\"", "", "\n", "a\nb\nc", CreateText(random, 300, 20), "x"];
        for (int round = 0; round < 60; round++)
        {
            var document = Create(CreateText(random, random.Next(1, 1500), random.Next(4, 300)));
            var map = SyntaxMap.Create(document, CSharp);
            for (int step = 0; step < 12; step++)
            {
                int line = random.Next(document.LineCount), end = Math.Min(document.LineCount - 1, line + (random.Next(3) == 0 ? random.Next(200) : 0));
                document = document.ReplaceText(
                    new TextPosition(line, random.Next(document.GetLineText(line).Length + 1)), new TextPosition(end, document.GetLineText(end).Length),
                    inserts[random.Next(inserts.Length)], out _, out _);

                // A guess has a state for every line too, and all tokens can be asked for.
                var guess = map.Update(document, random.Next(200));
                Assert.Equal(document.LineCount, guess.GetStates().Count());
                for (int i = 0; i < document.LineCount; i += 97) Assert.NotNull(guess.GetTokens(i));
                if (guess.IsComplete) Assert.Equal(GetStates(document, CSharp), guess.GetStates());

                var next = map.Update(document);
                Assert.True(next.IsComplete);
                Assert.Equal(GetStates(document, CSharp), next.GetStates());

                // Several edits at once are no problem either.
                if (random.Next(3) > 0) map = next;
            }
        }
    }

    [Fact]
    public void GuessesOnlyWhatIsFarAway()
    {
        var document = Create(string.Concat(Enumerable.Repeat("int a; // b\n", 10_000)));
        var map = SyntaxMap.Create(document, CSharp);
        var typed = document.ReplaceText(new TextPosition(10, 0), new TextPosition(10, 0), "x", out _, out _);
        Assert.True(map.Update(typed, 200).IsComplete);

        // An open comment changes everything after it.
        var opened = document.ReplaceText(new TextPosition(10, 0), new TextPosition(10, 0), "/*", out _, out _);
        var guess = map.Update(opened, 200);
        Assert.False(guess.IsComplete);
        Assert.Equal([new SyntaxToken(0, 11, TokenKind.Comment)], guess.GetTokens(100));
        Assert.Equal(TokenKind.Keyword, guess.GetTokens(9000)[0].Kind);
        Assert.Equal([new SyntaxToken(0, 11, TokenKind.Comment)], map.Update(opened).GetTokens(9000));
        Assert.Equal(TokenKind.Keyword, SyntaxMap.Guess(opened, CSharp).GetTokens(9000)[0].Kind);
    }

    [Fact]
    public void LooksOnlyAtTheStartOfVeryLongLines()
    {
        var document = Create($"/* {new string('x', DisplayRows.MaxLineBytes)} */\nint a;\n");
        var map = SyntaxMap.Create(document, CSharp);
        Assert.Equal(new SyntaxToken(0, DisplayRows.MaxLineBytes, TokenKind.Comment), Assert.Single(map.GetTokens(0)));
        Assert.Equal(new SyntaxToken(0, 3, TokenKind.Keyword), Assert.Single(map.GetTokens(1)));
    }
}
