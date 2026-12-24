using System.Windows;
using System.Windows.Controls;

namespace ICompare.App.Views;

/// <summary>Lets the user choose between all rows and only the differences. The data context is the tab.</summary>
public partial class RowFilter : UserControl
{
    public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(
        nameof(Caption), typeof(string), typeof(RowFilter), new PropertyMetadata("Diffs"));

    public RowFilter() => InitializeComponent();

    /// <summary>What the differences are called.</summary>
    public string Caption
    {
        get => (string)GetValue(CaptionProperty);
        set => SetValue(CaptionProperty, value);
    }
}
