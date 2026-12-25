using ICompare.Core.Checking;
using ICompare.Core.Syntax;
using ICompare.Core.Text;

namespace ICompare.Core.Tidying;

/// <summary>
/// Writes JSON, XML, CSS and HTML files in one and the same layout, so that a comparison shows only what differs in their
/// contents. The files are never changed.
/// </summary>
public static class Tidier
{
    /// <summary>The whole text has to be in memory, more than once.</summary>
    private const long MaxBytes = 100_000_000;

    /// <summary>True if files with this name can be tidied up.</summary>
    public static bool CanTidy(string path) => CanTidy(Languages.Find(path), path);

    internal static bool CanTidy(Language? language, string path) => language?.Name is "JSON" or "XML" or "CSS" or "HTML" && FileCheck.CanCheck(language, path);

    /// <param name="path">Tells which rules the file follows.</param>
    /// <param name="name">What to call the file in a message.</param>
    /// <exception cref="NotSupportedException">The file cannot be tidied up. The message says why.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    internal static TidyText Tidy(
        Language? language, string path, string name, TextDocument document, TidyOptions options, CancellationToken cancellationToken)
    {
        if (!CanTidy(language, path)) throw new NotSupportedException($"{name} is not a JSON, XML, CSS or HTML file.");
        if (FileCheck.Read(document, MaxBytes, cancellationToken) is not { } text) throw new NotSupportedException($"{name} is too large to be tidied up.");
        var (writer, whole) = (new TidyWriter(), new WholeText(text));
        if (text.AsSpan().IsWhiteSpace()) return writer.ToText(whole);
        switch (language!.Name)
        {
            case "JSON":
                // Comments and the like do not matter here, but with other mistakes nobody knows what belongs together.
                ThrowIfBroken(problems => JsonCheck.Run(document, problems, isRelaxed: true, hasManyValues: Path.GetExtension(path).ToLowerInvariant() is ".jsonl" or ".ndjson", cancellationToken));
                JsonTidier.Run(text, 0, text.Length, writer, options.SortsNames, cancellationToken);
                break;
            case "XML":
            case "HTML" when Path.GetExtension(path).Equals(".xhtml", StringComparison.OrdinalIgnoreCase):
                ThrowIfBroken(problems => XmlCheck.Run(document, problems, cancellationToken));
                new XmlTidier(text, writer, options.SortsNames, cancellationToken).Run();
                break;
            case "CSS":
                CssTidier.Run(text, 0, text.Length, writer, options.SortsNames, cancellationToken);
                break;
            default:
                HtmlTidier.Run(text, writer, options.SortsNames, cancellationToken);
                break;
        }

        return writer.ToText(whole);

        void ThrowIfBroken(Action<ProblemList> check)
        {
            var problems = new ProblemList();
            check(problems);
            if (problems.ToSorted() is [var first, ..]) throw new NotSupportedException($"{name} has an error in line {first.Position.Line + 1:N0}, so it cannot be tidied up. {first.Message}");
        }
    }
}
