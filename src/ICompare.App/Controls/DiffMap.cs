using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ICompare.App.Controls;

/// <summary>A narrow strip that shows where in the file the differences are. Click or drag to go there.</summary>
public sealed class DiffMap : DiffElement
{
    public static readonly DependencyProperty ViewportRowsProperty = DependencyProperty.Register(
        nameof(ViewportRows), typeof(double), typeof(DiffMap),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double ViewportRows
    {
        get => (double)GetValue(ViewportRowsProperty);
        set => SetValue(ViewportRowsProperty, value);
    }

    /// <summary>Pixels per row. A file that fits on screen is not stretched, so its marks sit next to their rows.</summary>
    private double Scale => ActualHeight / Math.Max(Session!.Rows.RowCount, ViewportRows);

    protected override void OnRender(DrawingContext drawing)
    {
        var colors = DiffColors.For(this);
        drawing.DrawRectangle(colors.Gutter, null, new Rect(RenderSize));
        if (Session is not { } session || ActualHeight < 1) return;

        // Work per pixel and not per difference, because there can be millions of them.
        var rows = session.Rows;
        double scale = Scale;
        int drawn = -1;
        for (double y = 0; y < ActualHeight;)
        {
            int hunk = rows.FindHunkAfter((long)Math.Floor(y / scale) - 1);
            if (hunk < 0) break;
            if (hunk == drawn && ++hunk == session.Diff.Hunks.Length) break;
            drawn = hunk;
            long first = rows.GetHunkRow(hunk);
            double top = Math.Max(y, Math.Floor(first * scale));
            double height = Math.Max(2, Math.Ceiling(rows.GetHunkRowCount(hunk) * scale));
            drawing.DrawRectangle(colors.GetMark(DiffColors.GetKind(session.Diff.Hunks[hunk])), null, new Rect(3, top, Math.Max(0, ActualWidth - 6), height));
            y = top + height;
        }

        double viewTop = TopRow * scale;
        double viewHeight = Math.Max(4, Math.Min(ViewportRows, rows.RowCount) * scale);
        drawing.DrawRectangle(colors.CurrentRow, new Pen(colors.Accent, 1),
            new Rect(0.5, Math.Min(viewTop, ActualHeight - viewHeight) + 0.5, Math.Max(0, ActualWidth - 1), Math.Max(0, viewHeight - 1)));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        CaptureMouse();
        GoTo(e);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured) GoTo(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();

    private void GoTo(MouseEventArgs e)
    {
        if (Session is null || ActualHeight < 1) return;
        double row = e.GetPosition(this).Y / Scale - ViewportRows / 2;
        TopRow = Math.Clamp(row, 0, Math.Max(0, Session.Rows.RowCount - ViewportRows));
    }
}
