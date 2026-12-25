using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.App.Imaging;
using ICompare.App.Reports;
using ICompare.Core;
using ICompare.Core.Images;
using ICompare.Core.Settings;

namespace ICompare.App.ViewModels;

public enum PictureLayout
{
    SideBySide,

    /// <summary>On top of each other. A line that can be moved shows the left picture on its left and the right one on its right.</summary>
    Slider,

    /// <summary>Only the differences are strong, and everything else is pale.</summary>
    Differences,
}

/// <summary>One tab that compares two pictures. It only shows them; the files are never changed.</summary>
public sealed partial class ImageCompareViewModel(IDialogs dialogs, ITabs tabs) : FileTabViewModel(dialogs, tabs)
{
    private CancellationTokenSource? _refresh;
    private (int X, int Y)? _pointer;
    private bool _isOpening;

    public static IReadOnlyList<KeyValuePair<PictureLayout, string>> Layouts { get; } =
    [
        new(PictureLayout.SideBySide, "Side by side"),
        new(PictureLayout.Slider, "Slider"),
        new(PictureLayout.Differences, "Only differences"),
    ];

    /// <summary>The open pictures. Null until there are some.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSession), nameof(LeftFormat), nameof(RightFormat), nameof(HasPages), nameof(Pages))]
    public partial PicturePair? Session { get; private set; }

    [ObservableProperty]
    public partial PictureLayout Layout { get; set; }

    [ObservableProperty]
    public partial bool HighlightDifferences { get; set; } = true;

    /// <summary>Pixels that differ by no more than this count as equal. The largest possible difference is 255.</summary>
    [ObservableProperty]
    public partial int Tolerance { get; set; }

    /// <summary>The page of both files that is shown, counted from 0.</summary>
    [ObservableProperty]
    public partial int Page { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryText), nameof(PositionText), nameof(Area))]
    public partial ImageDifferences? Differences { get; private set; }

    /// <summary>The differences as a picture that can be put on top of the others.</summary>
    [ObservableProperty]
    public partial BitmapSource? Highlight { get; private set; }

    /// <summary>Which of the areas with differences is the current one, or -1.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionText), nameof(Area))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(PreviousCommand))]
    public partial int AreaIndex { get; private set; } = -1;

    public PixelArea? Area => Differences is { } found && AreaIndex >= 0 && AreaIndex < found.Areas.Length ? found.Areas[AreaIndex] : null;

    public override TabKind Kind => TabKind.Image;

    public override bool HasSession => Session is not null;

    public string LeftFormat => Session?.Left.Format ?? "";

    public string RightFormat => Session?.Right.Format ?? "";

    public bool HasPages => Session?.PageCount > 1;

    public IReadOnlyList<string> Pages => [.. Enumerable.Range(1, Session?.PageCount ?? 0).Select(page => $"Page {page}")];

    public override string SummaryText
    {
        get
        {
            if (Session is not { } session || Differences is not { } found) return "";
            string page = session.PageCount > 1 ? "page" : "picture";
            if (session.Left.Bitmap is null) return session.Right.Bitmap is null ? "Both files are empty" : $"The {page} exists only on the right";
            if (session.Right.Bitmap is null) return $"The {page} exists only on the left";
            if (session.AreFilesEqual) return "The files are identical";
            if (session.HaveSamePixels) return "The pictures look the same, but the files differ";
            if (found.PixelCount == 0) return "All differences are within the tolerance";

            double share = 100.0 * found.PixelCount / ((long)session.Diff.Width * session.Diff.Height);
            string pixels = found.PixelCount == 1 ? "1 pixel differs" : share < 0.1 ? $"{found.PixelCount:N0} pixels differ" : $"{share:0.#}% of the pixels differ";
            return found.Areas.Length == 1 ? $"{pixels}, in 1 area" : $"{pixels}, in {found.Areas.Length:N0} areas";
        }
    }

    public override string PositionText
    {
        get
        {
            if (Session is not { } session) return "";
            string text = Area is { } area ? $"Area {AreaIndex + 1:N0} of {Differences!.Areas.Length:N0}   {area.Width} × {area.Height} pixels" : "";
            if (_pointer is not var (x, y) || x < 0 || y < 0 || x >= session.Diff.Width || y >= session.Diff.Height) return text;
            string colors = $"{Describe(session.Left.Pixels.GetColor(x, y))} | {Describe(session.Right.Pixels.GetColor(x, y))}";
            return $"{text}   X {x}, Y {y}   {colors}   Difference {session.Diff.GetLevel(x, y)}".TrimStart();

            static string Describe(uint? color) => color switch
            {
                null => "–",
                >= 0xFF000000 => $"#{color & 0xFFFFFF:X6}",
                _ => $"#{color & 0xFFFFFF:X6} {(color.Value >> 24) * 100 / 255}%",
            };
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        _refresh?.Cancel();
    }

    protected override void UseOptions(SavedComparison saved)
    {
        if (saved.Pictures is not { } options) return;
        Layout = Enum.TryParse(options.Layout, out PictureLayout layout) && Enum.IsDefined(layout) ? layout : default;
        (Tolerance, HighlightDifferences) = (Math.Clamp(options.Tolerance, 0, 255), options.HighlightsDifferences);
    }

    protected override SavedComparison AddOptions(SavedComparison comparison) => comparison with
    {
        Pictures = new SavedPictureOptions(Layout.ToString(), Tolerance, HighlightDifferences),
    };

    /// <summary>Tells which pixel the mouse is over.</summary>
    public void SetPointer((int X, int Y)? pixel)
    {
        if (_pointer == pixel) return;
        _pointer = pixel;
        OnPropertyChanged(nameof(PositionText));
    }

    /// <summary>Makes the area at a pixel the current one, or none if there is no difference.</summary>
    public void PickArea(int x, int y)
    {
        if (Differences is not { } found) return;
        AreaIndex = found.Areas.IndexOf(found.Areas.Where(area => x >= area.X && x < area.Right && y >= area.Y && y < area.Bottom)
            .OrderBy(area => (long)area.Width * area.Height).FirstOrDefault());
    }

    protected override async Task OpenAsync(string left, string right)
    {
        bool areSameFiles = (left, right) == (LeftPath, RightPath) && HasSession;
        var (_, problem) = await LoadAsync(left, right, areSameFiles ? Page : 0);
        if (problem is not null) await ReplaceAsync(problem);
    }

    /// <summary>Shows a page of two files. Returns what the problem is if Windows cannot read them as pictures.</summary>
    private async Task<(bool IsDone, string? Problem)> LoadAsync(string left, string right, int page)
    {
        string? problem = null;
        bool isDone = await RunAsync(async (_, cancellationToken) =>
        {
            try
            {
                int tolerance = Tolerance;
                var (pair, found) = await Task.Run(() =>
                {
                    var pair = PicturePair.Load(left, right, page, cancellationToken);
                    return (pair, pair.Find(tolerance, cancellationToken));
                }, cancellationToken);
                _refresh?.Cancel();
                _isOpening = true;
                (LeftPath, RightPath, Page) = (left, right, page);
                AreaIndex = -1;
                Highlight = null;
                Session = pair;
                (Differences, Highlight) = found;
                OnOpened();
            }
            catch (NotSupportedException e)
            {
                problem = e.Message;
            }
            finally
            {
                _isOpening = false;
            }
        });
        isDone &= problem is null;
        if (isDone && Differences!.Tolerance != Tolerance) Refresh();
        return (isDone, problem);
    }

    partial void OnPageChanged(int value)
    {
        if (!_isOpening && Session is { } session && value != session.Page) ShowPage(value);
    }

    private async void ShowPage(int page)
    {
        if (await LoadAsync(LeftPath, RightPath, page) is (true, _)) return;
        _isOpening = true;
        Page = Session!.Page;
        _isOpening = false;
    }

    partial void OnToleranceChanged(int value) => Refresh();

    /// <summary>Finds the differences again, while the user may still be moving the slider.</summary>
    private async void Refresh()
    {
        if (Session is not { } session) return;
        _refresh?.Cancel();
        var refresh = _refresh = new CancellationTokenSource();
        int tolerance = Tolerance;
        try
        {
            var found = await Task.Run(() => session.Find(tolerance, refresh.Token), refresh.Token);
            if (refresh.IsCancellationRequested) return;
            AreaIndex = -1;
            (Differences, Highlight) = found;
            UpdateCommands();
        }
        catch (OperationCanceledException)
        {
            // The slider is somewhere else already.
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next() => AreaIndex++;

    private bool CanGoNext() => !IsBusy && AreaIndex + 1 < (Differences?.Areas.Length ?? 0);

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private void Previous() => AreaIndex--;

    private bool CanGoPrevious() => !IsBusy && AreaIndex > 0;

    protected override string? ReportScope => null;

    protected override ReportDraft CreateReport(bool showsAll)
    {
        var (session, differences, highlight) = (Session!, Differences!, Highlight!);
        var notes = new List<string>();
        if (session.PageCount > 1) notes.Add($"This is page {session.Page + 1} of {session.PageCount}.");
        if (differences.Tolerance > 0) notes.Add($"Colours that differ by no more than {differences.Tolerance} of 255 are the same.");
        return CreateDraft("Comparison of two pictures", notes, Describe, cancellationToken => PictureReport.Create(session, differences, highlight, cancellationToken));

        // The size of the file is mentioned anyway.
        FileFacts Describe(CompareSide side)
        {
            var picture = session.Get(side);
            return new FileFacts(side == CompareSide.Left ? LeftPath : RightPath, picture.Stamp, string.Join("  ", picture.Format.Split("  ").SkipLast(1)));
        }
    }

    protected override bool IsChangedOnDisk() => Session!.IsChangedOnDisk();

    protected override void UpdateCommands()
    {
        base.UpdateCommands();
        NextCommand.NotifyCanExecuteChanged();
        PreviousCommand.NotifyCanExecuteChanged();
    }
}
