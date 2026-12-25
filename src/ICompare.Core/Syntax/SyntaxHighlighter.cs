using ICompare.Core.Editing;

namespace ICompare.Core.Syntax;

/// <summary>
/// Knows what to show in colour in the documents of a session, and follows every edit. It never makes the user wait:
/// after a change, lines that are far away are guessed first, and looked at in the background.
/// </summary>
public sealed class SyntaxHighlighter : IDisposable
{
    /// <summary>So many lines are looked at at once. That takes a few milliseconds.</summary>
    private const int MaxLinesAtOnce = 4000;

    private readonly ITextSession _session;
    private readonly CancellationTokenSource _closing = new();
    private readonly Dictionary<CompareSide, View> _views = [];

    public SyntaxHighlighter(ITextSession session)
    {
        _session = session;
        foreach (var side in session.Sides)
        {
            // The other file helps if the name of one says nothing, such as that of a temporary file.
            var language = session.Sides.Prepend(side).Select(FindLanguage).FirstOrDefault(found => found is not null);
            if (language is not null) _views[side] = new View(language);
        }
    }

    /// <summary>Raised when lines have to be drawn again, on the thread that asks for the tokens.</summary>
    public event EventHandler? Changed;

    /// <summary>Ends when nothing is guessed any more. For tests.</summary>
    internal Task Completion => Task.WhenAll(_views.Values.Select(view => view.Work));

    public Language? GetLanguage(CompareSide side) => _views.GetValueOrDefault(side)?.Language;

    /// <summary>What is in a line, in the order of the text. Nothing if the language is not known.</summary>
    public IReadOnlyList<SyntaxToken> GetTokens(CompareSide side, int line)
    {
        if (!_views.TryGetValue(side, out var view)) return [];
        var document = _session.GetDocument(side);
        try
        {
            if (view.Shown?.Document != document)
            {
                view.Shown = view.Complete?.Update(document, MaxLinesAtOnce, _closing.Token)
                    ?? (document.LineCount <= MaxLinesAtOnce ? SyntaxMap.Create(document, view.Language, _closing.Token) : SyntaxMap.Guess(document, view.Language));
                if (view.Shown.IsComplete) view.Complete = view.Shown;
                else if (view.Work.IsCompleted) view.Work = CompleteAsync(side, view);
            }

            return view.Shown.GetTokens(line);
        }
        catch (Exception e) when (IsHarmless(e))
        {
            // Whoever draws the text will find out too, and tell the user.
            return [];
        }
    }

    public void Dispose()
    {
        _closing.Cancel();
        Changed = null;
    }

    private Language? FindLanguage(CompareSide side)
    {
        try
        {
            return Language.Find(_session.GetPath(side), _session.GetDocument(side));
        }
        catch (IOException)
        {
            return null;
        }
    }

    private async Task CompleteAsync(CompareSide side, View view)
    {
        try
        {
            while (view.Complete?.Document != _session.GetDocument(side))
            {
                var (document, known) = (_session.GetDocument(side), view.Complete);
                view.Complete = await Task.Run(
                    () => known?.Update(document, cancellationToken: _closing.Token) ?? SyntaxMap.Create(document, view.Language, _closing.Token), _closing.Token);
            }
        }
        catch (Exception e) when (IsHarmless(e))
        {
            return;
        }

        view.Shown = view.Complete;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>True if a file cannot be read, or was closed while it was read.</summary>
    private static bool IsHarmless(Exception e) => e is IOException or OperationCanceledException or ObjectDisposedException;

    /// <summary>One side.</summary>
    private sealed class View(Language language)
    {
        public Language Language => language;

        /// <summary>For the current document, but parts of it may be guessed.</summary>
        public SyntaxMap? Shown { get; set; }

        /// <summary>The last one without guesses. It may be for an earlier version of the document.</summary>
        public SyntaxMap? Complete { get; set; }

        /// <summary>What goes on in the background.</summary>
        public Task Work { get; set; } = Task.CompletedTask;
    }
}
