using System.Windows;
using System.Windows.Controls;

namespace ICompare.App.Views;

/// <summary>The two boxes with the compared paths, in tabs of every kind.</summary>
public partial class PathBar : UserControl
{
    public static readonly DependencyProperty LeftExtrasProperty = DependencyProperty.Register(
        nameof(LeftExtras), typeof(object), typeof(PathBar));

    public static readonly DependencyProperty RightExtrasProperty = DependencyProperty.Register(
        nameof(RightExtras), typeof(object), typeof(PathBar));

    public PathBar() => InitializeComponent();

    /// <summary>What to show after the left path.</summary>
    public object? LeftExtras
    {
        get => GetValue(LeftExtrasProperty);
        set => SetValue(LeftExtrasProperty, value);
    }

    public object? RightExtras
    {
        get => GetValue(RightExtrasProperty);
        set => SetValue(RightExtrasProperty, value);
    }
}
