using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ICompare.Core.Syntax;

namespace ICompare.App.Controls;

/// <summary>Shows a few lines of code the way a comparison does.</summary>
public sealed class CodePreview : FrameworkElement
{
    private const double FontSize = 13;
    private const double Margins = 10;

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(CodePreview),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FileNameProperty = DependencyProperty.Register(
        nameof(FileName), typeof(string), typeof(CodePreview), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsColouredProperty = DependencyProperty.Register(
        nameof(IsColoured), typeof(bool), typeof(CodePreview), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public CodePreview() => DiffColors.RedrawOnChange(this);

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>Tells which language it is.</summary>
    public string FileName
    {
        get => (string)GetValue(FileNameProperty);
        set => SetValue(FileNameProperty, value);
    }

    public bool IsColoured
    {
        get => (bool)GetValue(IsColouredProperty);
        set => SetValue(IsColouredProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var text = Format(Brushes.Black);
        return new Size(text.WidthIncludingTrailingWhitespace + 2 * Margins, text.Height + 2 * Margins);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var colors = DiffColors.For(this);
        var text = Format(colors.Text);
        if (IsColoured)
        {
            foreach (var (start, token) in Languages.GetTokens(FileName, Text)) text.SetForegroundBrush(colors.GetText(token.Kind), start + token.Start, token.Length);
        }

        drawing.PushClip(new RectangleGeometry(new Rect(RenderSize)));
        drawing.DrawRectangle(colors.Background, null, new Rect(RenderSize));
        drawing.DrawText(text, new Point(Margins, Margins));
        drawing.Pop();
    }

    private FormattedText Format(Brush brush) => new(
        Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(RowSurface.CodeFonts), FontSize, brush, null, TextFormattingMode.Display,
        VisualTreeHelper.GetDpi(this).PixelsPerDip)
    {
        LineHeight = 18,
    };
}
