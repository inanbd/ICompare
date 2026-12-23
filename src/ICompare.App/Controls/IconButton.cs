using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace ICompare.App.Controls;

/// <summary>A flat toolbar button. Its label is the tooltip and the accessible name. Styled in App.xaml.</summary>
public sealed class IconButton : Button
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(IconButton), new PropertyMetadata(""));

    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(IconButton), new PropertyMetadata("", OnLabelChanged));

    static IconButton() => ToolTipService.ShowOnDisabledProperty.OverrideMetadata(typeof(IconButton), new FrameworkPropertyMetadata(true));

    /// <summary>The icon, as a character of the Segoe icon fonts. Content can add text after it.</summary>
    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    /// <summary>What the button does, optionally with its shortcut in brackets.</summary>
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
