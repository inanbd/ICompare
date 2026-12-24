using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace ICompare.App.Controls;

/// <summary>One of several toolbar buttons next to each other, of which one is always on. Styled in App.xaml.</summary>
public sealed class SegmentButton : RadioButton
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(ImageSource), typeof(SegmentButton), new PropertyMetadata(null));

    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(SegmentButton), new PropertyMetadata("", OnLabelChanged));

    /// <summary>Stands before the content.</summary>
    public ImageSource? Icon
    {
        get => (ImageSource?)GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    /// <summary>What the button does, as its tooltip and its name for screen readers.</summary>
    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    private static void OnLabelChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var button = (SegmentButton)element;
        button.ToolTip = e.NewValue;
        AutomationProperties.SetName(button, (string)e.NewValue);
    }
}
