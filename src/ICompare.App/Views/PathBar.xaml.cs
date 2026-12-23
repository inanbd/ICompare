using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>The two boxes with the compared paths, in tabs of every kind.</summary>
public partial class PathBar : UserControl
{
    public static readonly DependencyProperty LeftExtrasProperty = DependencyProperty.Register(
        nameof(LeftExtras), typeof(object), typeof(PathBar));

    public static readonly DependencyProperty RightExtrasProperty = DependencyProperty.Register(
        nameof(RightExtras), typeof(object), typeof(PathBar));

    public PathBar() => InitializeComponent();

    /// <summary>Raised when the user started a comparison with the Enter key.</summary>
    public event EventHandler? Submitted;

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

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not ComparisonViewModel viewModel || !viewModel.CompareCommand.CanExecute(null)) return;
        viewModel.CompareCommand.Execute(null);
        Submitted?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e) => ShowEnd((TextBox)sender);

    private void OnTextBoxResized(object sender, SizeChangedEventArgs e) => ShowEnd((TextBox)sender);

    /// <summary>The last name matters most, so show the end of a path that does not fit.</summary>
    private void ShowEnd(TextBox box)
    {
        if (box.IsKeyboardFocused) return;
        Dispatcher.BeginInvoke(() => box.ScrollToHorizontalOffset(double.MaxValue), DispatcherPriority.Loaded);
    }
}
