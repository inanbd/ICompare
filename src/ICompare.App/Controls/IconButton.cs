using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace ICompare.App.Controls;

/// <summary>A toolbar button that shows an icon and uses its label as tooltip and accessible name.</summary>
public sealed class IconButton : Button
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(IconButton), new PropertyMetadata("", (d, e) => ((IconButton)d)._icon.Text = (string)e.NewValue));

    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(IconButton), new PropertyMetadata("", OnLabelChanged));

    private readonly TextBlock _icon = new() { FontSize = 15 };

    static IconButton() => ToolTipService.ShowOnDisabledProperty.OverrideMetadata(typeof(IconButton), new FrameworkPropertyMetadata(true));

    public IconButton()
    {
        // Subclasses do not pick up the theme's Button style by themselves.
        SetResourceReference(StyleProperty, typeof(Button));
        _icon.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        Content = _icon;
        Padding = new Thickness(8, 6, 8, 6);
        Margin = new Thickness(0, 0, 4, 0);
        BorderBrush = Brushes.Transparent;
        Background = Brushes.Transparent;
        Focusable = true;
    }

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    private static void OnLabelChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var button = (IconButton)element;
        button.ToolTip = e.NewValue;
        AutomationProperties.SetName(button, ((string)e.NewValue).Split(" (")[0]);
    }
}
