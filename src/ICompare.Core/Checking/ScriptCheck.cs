using Acornima;
using Acornima.Jsx;

namespace ICompare.Core.Checking;

/// <summary>Finds the first mistake in JavaScript.</summary>
internal static class ScriptCheck
{
    /// <param name="start">Where the code begins in the text. In a web page, there is something before.</param>
    /// <param name="isModule">True if it is a module, false if it is not one, or null to find out.</param>
    public static void Run(WholeText text, int start, int length, bool? isModule, bool hasJsx, ProblemList problems)
    {
        // The one that gets farthest knows best what is wrong.
        ParseError? farthest = null;
        foreach (bool module in isModule is { } known ? [known] : (bool[])[false, true])
        {
            foreach (bool jsx in hasJsx ? [true] : isModule is null ? (bool[])[false, true] : [false])
            {
                if (FindError(module, jsx) is not { } error) return;
                if (farthest is null || error.Index > farthest.Index) farthest = error;

                // Without tags in it, the result would be the same.
                if (error.Index >= start + length || text.Text[error.Index] != '<') break;
            }
        }

        problems.Add(text.GetPosition(Math.Clamp(farthest!.Index, start, start + length)), Improve(farthest.Description));

        ParseError? FindError(bool module, bool jsx)
        {
            try
            {
                if (jsx) Parse(new JsxParser(Configure(new JsxParserOptions())), module);
                else Parse(new Parser(Configure(new ParserOptions())), module);
                return null;
            }
            catch (ParseErrorException e)
            {
                return e.Error as ParseError;
            }
            catch (InsufficientExecutionStackException)
            {
                // The code is nested so deeply that nobody can tell.
                return null;
            }
        }

        void Parse(IParser parser, bool module)
        {
            if (module) parser.ParseModule(text.Text, start, length);
            else parser.ParseScript(text.Text, start, length);
        }
    }

    // Many tools allow more than browsers do, and none of that is broken.
    private static T Configure<T>(T options) where T : ParserOptions => options with
    {
        EcmaVersion = EcmaVersion.Latest, ExperimentalESFeatures = ExperimentalESFeatures.All, AllowReturnOutsideFunction = true, AllowAwaitOutsideFunction = true,
        AllowHashBang = true,
    };

    private static string Improve(string message) => message.EndsWith('.') ? message : message + ".";
}
