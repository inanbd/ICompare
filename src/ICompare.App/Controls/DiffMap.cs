using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ICompare.App.Controls;

/// <summary>A narrow strip that shows where in the file the differences are. Click or drag to go there.</summary>
public sealed class DiffMap : FrameworkElement
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(Overview), typeof(DiffMap),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSourceChanged));

    public static readonly DependencyProperty TopRowProperty = DependencyProperty.Register(
        nameof(TopRow), typeof(double), typeof(DiffMap),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty ViewportRowsProperty = DependencyProperty.Register(
        nameof(ViewportRows), typeof(double), typeof(DiffMap),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public DiffMap() => DiffColors.RedrawOnChange(this);

    public Overview? Source
    {
        get => (Overview?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>The first row that is visible next to the strip.</summary>
    public double TopRow
    {
        get => (double)GetValue(TopRowProperty);
        set => SetValue(TopRowProperty, value);
    }

    public double ViewportRows
    {
        get => (double)GetValue(ViewportRowsProperty);
        set => SetValue(ViewportRowsProperty, value);
    }

    /// <summary>Pixels per row. A file that fits on screen is not stretched, so its marks sit next to their rows.</summary>
    private double Scale => ActualHeight / Math.Max(Source!.RowCount, ViewportRows);

    private static void OnSourceChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var map = (DiffMap)element;
        if (e.OldValue is Overview old) old.Changed -= map.OnRowsChanged;
        if (e.NewValue is Overview current) current.Changed += map.OnRowsChanged;
    }

    private void OnRowsChanged(object? sender, EventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext drawing)
    {
        var colors = DiffColors.For(this);
        drawing.DrawRectangle(colors.Gutter, null, new Rect(RenderSize));
        if (Source is not { } rows || ActualHeight < 1) return;

        // Differences that count must not be covered by those that do not.
        double scale = Scale;
        if (rows.HasUnimportant) DrawFrom(hunk => hunk);
        DrawFrom(rows.FindImportant);

        // Conflicts matter most, so other changes must not hide them.
        double end = 0;
        foreach (int hunk in rows.UrgentHunks)
        {
            if ((rows.GetHunkRow(hunk) + rows.GetHunkRowCount(hunk)) * scale >= end) end = Draw(hunk, end);
        }

        double viewTop = TopRow * scale;
        double viewHeight = Math.Max(4, Math.Min(ViewportRows, rows.RowCount) * scale);
        drawing.DrawRectangle(colors.CurrentRow, new Pen(colors.Accent, 1),
            new Rect(0.5, Math.Min(viewTop, ActualHeight - viewHeight) + 0.5, Math.Max(0, ActualWidth - 1), Math.Max(0, viewHeight - 1)));

        // Works per pixel and not per difference, because there can be millions of them.
        void DrawFrom(Func<int, int> find)
        {
            int drawn = -1;
            for (double y = 0; y < ActualHeight;)
            {
                int hunk = find(rows.FindHunkAfter((long)Math.Floor(y / scale) - 1));
                if (hunk >= 0 && hunk == drawn) hunk = hunk + 1 < rows.HunkCount ? find(hunk + 1) : -1;
                if (hunk < 0) break;
                drawn = hunk;
                y = Draw(hunk, y);
            }
        }

        // Returns where the mark ends.
        double Draw(int hunk, double minimum)
        {
            double top = Math.Max(minimum, Math.Floor(rows.GetHunkRow(hunk) * scale));
            double height = Math.Max(2, Math.Ceiling(rows.GetHunkRowCount(hunk) * scale));
            drawing.DrawRectangle(rows.GetMark(colors, hunk), null, new Rect(3, top, Math.Max(0, ActualWidth - 6), height));
            return top + height;
        }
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
        if (Source is null || ActualHeight < 1) return;
        double row = e.GetPosition(this).Y / Scale - ViewportRows / 2;
        TopRow = Math.Clamp(row, 0, Math.Max(0, Source.RowCount - ViewportRows));
    }
}
