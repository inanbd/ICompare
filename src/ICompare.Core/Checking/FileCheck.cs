using ICompare.Core.Syntax;
using ICompare.Core.Text;

namespace ICompare.Core.Checking;

/// <summary>Finds mistakes in JSON, XML, CSS, JavaScript and HTML files.</summary>
public static class FileCheck
{
    /// <summary>Larger files have to be read as a whole for some languages, and that would need too much memory.</summary>
    private const long MaxBytesAtOnce = 20_000_000;

    /// <summary>What shows that a file is only made into a web page later, by another program.</summary>
    private static readonly string[] TemplateSigns = ["{%", "<%", "<?php", "<?=", "{{#", "{{/", "{{-", "{{end", "{{define", "{{template", "{{block", "{{if", "{{range", "@{", "@model "];

    /// <summary>JSON files that may have comments, because the programs that read them allow it.</summary>
    private static readonly string[] RelaxedNames =
        ["tsconfig", "jsconfig", "appsettings", ".eslintrc", ".babelrc", ".swcrc", "devcontainer.", "global.json", "angular.json", "deno.json", "tslint.json", "nx.json", "turbo.json", "launchsettings.json"];

    /// <summary>Endings of files that look like one of the languages, but follow other rules.</summary>
    private static readonly string[] OtherEndings = [".json5", ".vue", ".svelte", ".cshtml", ".razor", ".vbhtml", ".aspx", ".ascx", ".master", ".jsp", ".ejs", ".hbs", ".mustache"];

    /// <summary>True if mistakes can be found in a file with this name.</summary>
    public static bool CanCheck(string path) => CanCheck(Languages.Find(path), path);

    internal static bool CanCheck(Language? language, string path) =>
        language?.Name is "JSON" or "XML" or "CSS" or "JavaScript" or "HTML" && !OtherEndings.Any(ending => path.EndsWith(ending, StringComparison.OrdinalIgnoreCase));

    /// <summary>Finds mistakes, from top to bottom. There can be more after the last one.</summary>
    /// <param name="path">Tells which rules the file follows.</param>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public static IReadOnlyList<TextProblem> Check(string path, TextDocument document, CancellationToken cancellationToken = default) =>
        Language.Find(path, document) is { } language ? Check(language, path, document, cancellationToken) : [];

    internal static IReadOnlyList<TextProblem> Check(Language language, string path, TextDocument document, CancellationToken cancellationToken)
    {
        if (!CanCheck(language, path)) return [];
        var problems = new ProblemList();
        string name = Path.GetFileName(path), ending = Path.GetExtension(path).ToLowerInvariant();
        switch (language.Name)
        {
            case "JSON":
                if (ending == ".map" && document.GetLineText(0, 10).StartsWith(")]}", StringComparison.Ordinal)) break;
                JsonCheck.Run(document, problems, IsRelaxed(path, name, ending), ending is ".jsonl" or ".ndjson", cancellationToken);
                break;
            case "XML":
            case "HTML" when ending == ".xhtml":
                // Endings like ".config" are used for other files too.
                if (ending != ".xml" && !StartsWithTag(document)) break;
                XmlCheck.Run(document, problems, cancellationToken);
                break;
            default:
                if (Read(document, MaxBytesAtOnce, cancellationToken) is not { } text) break;
                if (language.Name == "JavaScript")
                {
                    // Such code has types in it.
                    if (text.AsSpan(0, Math.Min(text.Length, 2000)).Contains("@flow", StringComparison.Ordinal)) break;
                    ScriptCheck.Run(new WholeText(text), 0, text.Length, ending switch { ".mjs" => true, ".cjs" => false, _ => null }, ending == ".jsx", problems);
                    break;
                }

                if (TemplateSigns.Any(sign => text.Contains(sign, StringComparison.Ordinal))) break;
                if (language.Name == "CSS") CssCheck.Run(new WholeText(text), 0, text.Length, problems, cancellationToken);
                else HtmlCheck.Run(new WholeText(text), problems, cancellationToken);
                break;
        }

        return problems.ToSorted();
    }

    private static bool IsRelaxed(string path, string name, string ending) =>
        ending is ".jsonc" or ".code-workspace" || RelaxedNames.Any(start => name.StartsWith(start, StringComparison.OrdinalIgnoreCase))
        || Path.GetFileName(Path.GetDirectoryName(path)) is ".vscode" or ".devcontainer";

    private static bool StartsWithTag(TextDocument document)
    {
        for (int line = 0; line < Math.Min(document.LineCount, 100); line++)
        {
            string text = document.GetLineText(line, 1000).TrimStart();
            if (text.Length > 0) return text[0] == '<';
        }

        return false;
    }

    /// <summary>The whole text, or null if there is too much of it.</summary>
    internal static string? Read(TextDocument document, long maxBytes, CancellationToken cancellationToken)
    {
        long size = 0;
        foreach (var chunk in Diff.LineChunk.Split(document))
        {
            var lines = chunk.Piece.Source.Lines;
            size += lines.GetBounds(chunk.FirstLine + chunk.Count - 1).End - lines.GetBounds(chunk.FirstLine).Start;
            if (size > maxBytes) return null;
        }

        using var reader = new DocumentReader(document, cancellationToken);
        return reader.ReadToEnd();
    }
}
