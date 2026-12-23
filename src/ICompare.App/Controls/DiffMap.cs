using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ICompare.Core;
using ICompare.Core.Editing;
using ICompare.Core.Merge;

namespace ICompare.App.Controls;

/// <summary>A narrow strip that shows where in the file the differences are. Click or drag to go there.</summary>
public sealed class DiffMap : FrameworkElement
{
    public static readonly DependencyProperty EditorProperty = DependencyProperty.Register(
        nameof(Editor), typeof(TextEditor), typeof(DiffMap),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnEditorChanged));

    public static readonly DependencyProperty TopRowProperty = DependencyProperty.Register(
        nameof(TopRow), typeof(double), typeof(DiffMap),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty ViewportRowsProperty = DependencyProperty.Register(
        nameof(ViewportRows), typeof(double), typeof(DiffMap),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public DiffMap() => DiffColors.RedrawOnChange(this);

    public TextEditor? Editor
    {
        get => (TextEditor?)GetValue(EditorProperty);
        set => SetValue(EditorProperty, value);
    }

    /// <summary>The first row that is visible in the text.</summary>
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

    private ITextSession? Session => Editor?.Session;

    /// <summary>Pixels per row. A file that fits on screen is not stretched, so its marks sit next to their rows.</summary>
    private double Scale => ActualHeight / Math.Max(Session!.Rows.RowCount, ViewportRows);

    private static void OnEditorChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var map = (DiffMap)element;
        if (e.OldValue is TextEditor old) old.Session.Changed -= map.OnSessionChanged;
        if (e.NewValue is TextEditor current) current.Session.Changed += map.OnSessionChanged;
    }

    private void OnSessionChanged(object? sender, EventArgs e) => InvalidateVisual();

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
            if (hunk == drawn && ++hunk == rows.HunkCount) break;
            drawn = hunk;
            y = Draw(hunk, y);
        }

        // Conflicts matter most, so other changes must not hide them.
        if (session is MergeSession { OpenCount: > 0 } merge)
        {
            double end = 0;
            for (int i = 0; i < merge.Hunks.Length; i++)
            {
                if (merge.Hunks[i].IsOpen && (rows.GetHunkRow(i) + rows.GetHunkRowCount(i)) * scale >= end) end = Draw(i, end);
            }
        }

        double viewTop = TopRow * scale;
        double viewHeight = Math.Max(4, Math.Min(ViewportRows, rows.RowCount) * scale);
        drawing.DrawRectangle(colors.CurrentRow, new Pen(colors.Accent, 1),
            new Rect(0.5, Math.Min(viewTop, ActualHeight - viewHeight) + 0.5, Math.Max(0, ActualWidth - 1), Math.Max(0, viewHeight - 1)));

        // Returns where the mark ends.
        double Draw(int hunk, double minimum)
        {
            double top = Math.Max(minimum, Math.Floor(rows.GetHunkRow(hunk) * scale));
            double height = Math.Max(2, Math.Ceiling(rows.GetHunkRowCount(hunk) * scale));
            drawing.DrawRectangle(colors.GetMark(session, hunk), null, new Rect(3, top, Math.Max(0, ActualWidth - 6), height));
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
        if (Session is null || ActualHeight < 1) return;
        double row = e.GetPosition(this).Y / Scale - ViewportRows / 2;
        TopRow = Math.Clamp(row, 0, Math.Max(0, Session.Rows.RowCount - ViewportRows));
    }
}
