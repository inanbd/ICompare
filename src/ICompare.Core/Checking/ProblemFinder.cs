using ICompare.Core.Editing;
using ICompare.Core.Syntax;
using ICompare.Core.Text;

namespace ICompare.Core.Checking;

/// <summary>A mistake in one of the documents of a session.</summary>
public sealed record SideProblem(CompareSide Side, TextProblem Problem);

/// <summary>
/// Knows the mistakes in the documents of a session. It looks for them in the background, and again when the user stops
/// typing.
/// </summary>
public sealed class ProblemFinder : IDisposable
{
    /// <summary>Checking a file of this size takes a few seconds. Larger ones are checked only when the user asks for it.</summary>
    private const long MaxBytes = 100_000_000;

    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(500);

    private readonly ITextSession _session;
    private readonly TimeSpan _pause;
    private readonly CancellationTokenSource _closing = new();
    private readonly List<View> _views = [];

    /// <param name="pause">How long to wait after an edit.</param>
    public ProblemFinder(ITextSession session, TimeSpan? pause = null)
    {
        (_session, _pause) = (session, pause ?? TypingPause);
        foreach (var side in session.Sides)
        {
            if (IsMissing(side)) continue;

            // The other file helps if the name of one says nothing, such as that of a temporary file.
            var found = session.Sides.Prepend(side).Select(other => (Path: session.GetPath(other), Language: FindLanguage(other))).FirstOrDefault(other => other.Language is not null);
            if (found.Language is { } language && FileCheck.CanCheck(language, found.Path)) _views.Add(new View(side, language, found.Path));
        }

        _views.Sort((one, other) => one.Order.CompareTo(other.Order));
        session.Changed += OnSessionChanged;
        Follow();
    }

    /// <summary>Raised when a document has been checked, on the thread that made this object.</summary>
    public event EventHandler? Changed;

    /// <summary>All mistakes: those on the left first, and those in the result of a merge last. While the user types, they are not up to date.</summary>
    public IReadOnlyList<SideProblem> Problems { get; private set; } = [];

    /// <summary>Ends when nothing is left to check. For tests.</summary>
    internal Task Completion => Task.WhenAll(_views.Select(view => view.Work));

    /// <summary>The mistakes in a line. None if the text was edited after the last check, because they can be at other places now.</summary>
    public IEnumerable<TextProblem> GetProblems(CompareSide side, int line) =>
        _views.Find(view => view.Side == side) is { } found && found.Checked == _session.GetDocument(side) ? found.Problems.Where(problem => problem.Position.Line == line) : [];

    public void Dispose()
    {
        _session.Changed -= OnSessionChanged;
        _closing.Cancel();
        Changed = null;
    }

    private bool IsMissing(CompareSide side)
    {
        string path = _session.GetPath(side);

        // The result of a merge can be there without a file.
        return NoFile.Is(path) || (path.Length == 0 && side != CompareSide.Result);
    }

    private Language? FindLanguage(CompareSide side)
    {
        try
        {
            return IsMissing(side) ? null : Language.Find(_session.GetPath(side), _session.GetDocument(side));
        }
        catch (IOException)
        {
            return null;
        }
    }

    private void OnSessionChanged(object? sender, EventArgs e) => Follow();

    private void Follow()
    {
        foreach (var view in _views)
        {
            var document = _session.GetDocument(view.Side);
            if (view.Checked == document || document.Primary.Bytes.Length > MaxBytes) continue;
            if (view.Work.IsCompleted) view.Work = FollowAsync(view);
            else if (view.Current != document) view.Stop?.Cancel();
        }
    }

    private async Task FollowAsync(View view)
    {
        bool isTyping = view.Checked is not null;
        while (_session.GetDocument(view.Side) is var document && document != view.Checked)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
            (view.Current, view.Stop) = (document, stop);
            try
            {
                if (isTyping) await Task.Delay(_pause, stop.Token);
                view.Problems = await Task.Run(() => FileCheck.Check(view.Language, view.Path, document, stop.Token), stop.Token);
                view.Checked = document;
            }
            catch (OperationCanceledException) when (!_closing.IsCancellationRequested)
            {
                // There is a newer text now.
                isTyping = true;
                continue;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // Whoever draws the text will find out too, and tell the user.
                return;
            }
            finally
            {
                view.Stop = null;
            }

            // Without a window, both sides can get here at the same time.
            lock (_views) Problems = [.. _views.SelectMany(other => other.Problems.Select(problem => new SideProblem(other.Side, problem)))];
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>One document.</summary>
    /// <param name="path">Tells which rules the file follows.</param>
    private sealed class View(CompareSide side, Language language, string path)
    {
        public CompareSide Side => side;

        public Language Language => language;

        public string Path => path;

        /// <summary>From left to right, and then down.</summary>
        public int Order => side switch { CompareSide.Left => 0, CompareSide.Base => 1, CompareSide.Right => 2, _ => 3 };

        /// <summary>What the problems belong to.</summary>
        public TextDocument? Checked { get; set; }

        public IReadOnlyList<TextProblem> Problems { get; set; } = [];

        /// <summary>What is checked at the moment.</summary>
        public TextDocument? Current { get; set; }

        /// <summary>Ends the check that is going on, because there is a newer text.</summary>
        public CancellationTokenSource? Stop { get; set; }

        public Task Work { get; set; } = Task.CompletedTask;
    }
}
