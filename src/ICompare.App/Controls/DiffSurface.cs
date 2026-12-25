using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ICompare.Core;
using ICompare.Core.Diff;

namespace ICompare.App.Controls;

/// <summary>Shows two files next to each other, with arrows between them that copy a difference.</summary>
public sealed class DiffSurface : TextSurface
{
    private const double CenterWidth = 48;

    public static readonly DependencyProperty CopyToLeftCommandProperty = DependencyProperty.Register(
        nameof(CopyToLeftCommand), typeof(ICommand), typeof(DiffSurface));

    public static readonly DependencyProperty CopyToRightCommandProperty = DependencyProperty.Register(
        nameof(CopyToRightCommand), typeof(ICommand), typeof(DiffSurface));

    public ICommand? CopyToLeftCommand
    {
        get => (ICommand?)GetValue(CopyToLeftCommandProperty);
        set => SetValue(CopyToLeftCommandProperty, value);
    }

    public ICommand? CopyToRightCommand
    {
        get => (ICommand?)GetValue(CopyToRightCommandProperty);
        set => SetValue(CopyToRightCommandProperty, value);
    }

    protected override Band[] ArrangeBands()
    {
        double width = Math.Max(0, Math.Floor((ActualWidth - CenterWidth) / 2));
        return
        [
            new Band(new Rect(RenderSize),
            [
                CreatePane(CompareSide.Left, new Rect(0, 0, width, ActualHeight)),
                CreatePane(CompareSide.Right, new Rect(width + CenterWidth, 0, width, ActualHeight)),
            ]),
        ];
    }

    private protected override Brush? GetBackground(DiffColors colors, DisplayRow row, CompareSide side) => row.Row.GetLine(side) < 0
        ? colors.Gap
        : row.IsUnimportant ? colors.Unimportant
        : row.Row.Kind switch
        {
            RowKind.Changed => colors.Changed,
            RowKind.LeftOnly => colors.LeftOnly,
            RowKind.RightOnly => colors.RightOnly,
            _ => null,
        };

    private protected override Brush GetHighlight(DiffColors colors, DisplayRow row, CompareSide side) => colors.ChangedText;

    private protected override (string Sign, Brush Brush) GetSign(DiffColors colors, DisplayRow row, CompareSide side) => (row.Row.Kind switch
    {
        RowKind.Equal => "",
        RowKind.LeftOnly => "−",
        RowKind.RightOnly => "+",
        _ => "≠",
    }, row.IsUnimportant ? colors.UnimportantMark : colors.GetMark(row.Row.Kind));

    private protected override void DrawExtras(DrawingContext drawing, DiffColors colors, Band band, in DiffRow row, long index, double y)
    {
        if (row.Hunk < 0 || Session!.Rows.GetHunkRow(row.Hunk) != index) return;
        double left = band.Panes[0].Area.Right;
        if (Session.GetObstacle(CompareSide.Right) is null) DrawIcon(drawing, "\uE72A", 11, colors.Accent, left + CenterWidth * 0.25, y); // Forward
        if (Session.GetObstacle(CompareSide.Left) is null) DrawIcon(drawing, "\uE72B", 11, colors.Accent, left + CenterWidth * 0.75, y); // Back
    }

    protected override bool IsExtra(Point position) => FindPane(position) is null;

    protected override bool PressExtra(Point position, long row)
    {
        int hunk = Session!.Rows[row].Hunk;
        if (!IsExtra(position) || hunk < 0 || Session.Rows.GetHunkRow(hunk) != row) return false;
        var command = position.X < GetPane(CompareSide.Left).Area.Right + CenterWidth / 2 ? CopyToRightCommand : CopyToLeftCommand;
        if (command?.CanExecute(hunk) == true) command.Execute(hunk);
        return true;
    }

    protected override string Describe(DisplayRow row) => (row.IsUnimportant ? "Unimportant. " : "") + row.Row.Kind switch
    {
        RowKind.Equal => $"Equal: {row.Left!.Text}",
        RowKind.LeftOnly => $"Left only: {row.Left!.Text}",
        RowKind.RightOnly => $"Right only: {row.Right!.Text}",
        _ => $"Changed. Left: {row.Left!.Text}. Right: {row.Right!.Text}",
    };
}
