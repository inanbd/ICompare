using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Merge;

namespace ICompare.App.Controls;

/// <summary>What the user clicked: take one version of a change.</summary>
public sealed class TakeRequestedEventArgs(int hunk, MergeChoice choice) : EventArgs
{
    public int Hunk { get; } = hunk;

    public MergeChoice Choice { get; } = choice;
}

/// <summary>
/// Shows a merge: left, base and right at the top, and the result below, in the same rows. The bar between
/// them can be dragged.
/// </summary>
public sealed class MergeSurface : TextSurface
{
    private const double Gap = 6;
    private const double TakeWidth = 20;
    private const double MinBandRows = 3;

    public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(
        nameof(Caption), typeof(string), typeof(MergeSurface),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>The part of the height above the bar.</summary>
    private double _split = 0.5;
    private bool _isDraggingBar;

    /// <summary>Raised when the user clicks the arrow next to one version of a change.</summary>
    public event EventHandler<TakeRequestedEventArgs>? TakeRequested;

    /// <summary>What the bar above the result says.</summary>
    public string Caption
    {
        get => (string)GetValue(CaptionProperty);
        set => SetValue(CaptionProperty, value);
    }

    private MergeSession Merge => (MergeSession)Session!;

    private double BarHeight => RowHeight + 10;

    private Rect Bar
    {
        get
        {
            double free = Math.Max(0, ActualHeight - BarHeight), minimum = Math.Min(free / 2, MinBandRows * RowHeight);
            return new Rect(0, Math.Round(Math.Clamp(free * _split, minimum, free - minimum)), ActualWidth, BarHeight);
        }
    }

    protected override Band[] ArrangeBands()
    {
        var bar = Bar;
        double width = Math.Max(0, Math.Floor((ActualWidth - 2 * Gap) / 3));
        return
        [
            new Band(new Rect(0, 0, ActualWidth, bar.Top),
            [
                CreatePane(CompareSide.Left, new Rect(0, 0, width, bar.Top), TakeWidth),
                CreatePane(CompareSide.Base, new Rect(width + Gap, 0, width, bar.Top), TakeWidth),
                CreatePane(CompareSide.Right, new Rect(2 * (width + Gap), 0, width, bar.Top), TakeWidth),
            ]),
            new Band(new Rect(0, bar.Bottom, ActualWidth, Math.Max(0, ActualHeight - bar.Bottom)),
            [
                CreatePane(CompareSide.Result, new Rect(0, bar.Bottom, ActualWidth, Math.Max(0, ActualHeight - bar.Bottom)), TakeWidth),
            ]),
        ];
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        var colors = DiffColors.For(this);
        var bar = Bar;
        drawing.DrawRectangle(colors.Gutter, null, bar);
        drawing.DrawRectangle(colors.Gap, null, new Rect(0, bar.Top, bar.Width, 1));
        drawing.DrawRectangle(colors.Gap, null, new Rect(0, bar.Bottom - 1, bar.Width, 1));
        double textTop = bar.Top + (bar.Height - RowHeight) / 2;
        if (Session is not null)
        {
            var text = Format(Caption, colors.Text);
            text.MaxTextWidth = Math.Max(1, bar.Width - 2 * GutterPadding - 2 * TakeWidth);
            text.MaxLineCount = 1;
            text.Trimming = TextTrimming.CharacterEllipsis;
            drawing.DrawText(text, new Point(GutterPadding, textTop + (RowHeight - text.Height) / 2));
        }

        DrawIcon(drawing, "\uE76F", 11, colors.LineNumber, bar.Right - GutterPadding - TakeWidth / 2, textTop); // GripperBarHorizontal
    }

    private MergeHunk? GetHunk(in DiffRow row) => row.Hunk < 0 ? null : Merge.Hunks[row.Hunk];

    /// <summary>True if the colours of a hunk apply to this side.</summary>
    private static bool IsInvolved(MergeHunk hunk, CompareSide side) => hunk.IsOpen || side == CompareSide.Result || hunk.IsTaken(side);

    private protected override Brush? GetBackground(DiffColors colors, DisplayRow row, CompareSide side)
    {
        var hunk = GetHunk(row.Row);
        bool isGap = row.Row.GetLine(side) < 0;

        // A conflict without lines in the result must be visible there too.
        if (hunk is null || !IsInvolved(hunk, side) || (isGap && !(hunk.IsOpen && side == CompareSide.Result))) return isGap ? colors.Gap : null;
        return colors.GetMergeColors(hunk.State).Line;
    }

    private protected override Brush GetHighlight(DiffColors colors, DisplayRow row, CompareSide side) =>
        GetHunk(row.Row) is { } hunk && IsInvolved(hunk, side) ? colors.GetMergeColors(hunk.State).Text : colors.Gap;

    private protected override (string Sign, Brush Brush) GetSign(DiffColors colors, DisplayRow row, CompareSide side)
    {
        if (GetHunk(row.Row) is not { } hunk || !IsInvolved(hunk, side)) return ("", colors.Text);
        string sign = hunk.IsOpen ? "!" : side != CompareSide.Result ? "≠" : (hunk.Kind, hunk.Choice) switch
        {
            // The result says where each line comes from.
            (MergeKind.Both, MergeChoice.Left) => "=",
            (_, MergeChoice.Edited) => "*",
            _ => hunk.GetOrigin(row.Row.ResultLine - Merge.GetResultRange(row.Row.Hunk).Start) switch
            {
                CompareSide.Left => "L",
                CompareSide.Right => "R",
                CompareSide.Base => "B",
                _ => "",
            },
        };
        return (sign, colors.GetMergeColors(hunk.State).Mark);
    }

    private protected override void DrawExtras(DrawingContext drawing, DiffColors colors, Band band, in DiffRow row, long index, double y)
    {
        if (GetHunk(row) is not { } hunk || Session!.Rows.GetHunkRow(row.Hunk) != index) return;
        foreach (var pane in band.Panes)
        {
            if (!CanTake(hunk, pane.Side)) continue;
            bool isTaken = hunk.IsTaken(pane.Side);
            string glyph = isTaken ? "\uE73E" : "\uE74B"; // CheckMark, Download
            DrawIcon(drawing, glyph, 11, isTaken ? colors.GetMergeColors(hunk.State).Mark : colors.Accent, pane.Gutter.X + TakeWidth / 2, y);
        }
    }

    /// <summary>True if taking this version makes sense. Where a side changed nothing, it equals the base.</summary>
    private static bool CanTake(MergeHunk hunk, CompareSide side) => side switch
    {
        CompareSide.Left => hunk.Kind is not (MergeKind.Right or MergeKind.Unchanged),
        CompareSide.Right => hunk.Kind is not (MergeKind.Left or MergeKind.Unchanged),
        CompareSide.Base => true,
        _ => false,
    };

    protected override bool IsExtra(Point position) =>
        FindPane(position) is not { } pane || (pane.Side != CompareSide.Result && position.X < pane.Gutter.X + TakeWidth);

    protected override bool PressExtra(Point position, long row)
    {
        int hunk = Session!.Rows[row].Hunk;
        if (!IsExtra(position) || FindPane(position) is not { } pane || hunk < 0 || Session.Rows.GetHunkRow(hunk) != row) return false;
        if (!CanTake(Merge.Hunks[hunk], pane.Side)) return false;
        TakeRequested?.Invoke(this, new TakeRequestedEventArgs(hunk, pane.Side switch
        {
            CompareSide.Left => MergeChoice.Left,
            CompareSide.Right => MergeChoice.Right,
            _ => MergeChoice.Base,
        }));
        return true;
    }

    internal override bool Press(Point position, int clicks, bool extend)
    {
        _isDraggingBar = Bar.Contains(position);
        return _isDraggingBar || base.Press(position, clicks, extend);
    }

    protected internal override void DragTo(Point position)
    {
        if (!_isDraggingBar)
        {
            base.DragTo(position);
            return;
        }

        _split = Math.Clamp((position.Y - BarHeight / 2) / Math.Max(1, ActualHeight - BarHeight), 0, 1);
        UpdateScrollRange();
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _isDraggingBar = false;
    }

    protected override Cursor GetExtraCursor(Point position) => Bar.Contains(position) ? Cursors.SizeNS : Cursors.Arrow;

    protected override string Describe(DisplayRow row)
    {
        if (GetHunk(row.Row) is not { } hunk) return $"Equal: {row.Result!.Text}";
        string state = hunk.State switch
        {
            MergeState.Open => "Conflict to decide",
            MergeState.Automatic => "Merged automatically",
            _ => "Decided",
        };
        string lines = string.Join(". ", new[] { ("Left", row.Left), ("Base", row.Base), ("Right", row.Right), ("Result", row.Result) }
            .Where(side => side.Item2 is not null).Select(side => $"{side.Item1}: {side.Item2!.Text}"));
        return $"{state}. {lines}";
    }
}
