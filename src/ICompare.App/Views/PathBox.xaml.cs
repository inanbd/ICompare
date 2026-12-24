using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ICompare.App.Views;

/// <summary>A box with the path of a file or folder, and a button to choose another one.</summary>
public partial class PathBox : UserControl
{
    public static readonly DependencyProperty PathProperty = DependencyProperty.Register(
        nameof(Path), typeof(string), typeof(PathBox),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty PathNameProperty = DependencyProperty.Register(
        nameof(PathName), typeof(string), typeof(PathBox));

    public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(
        nameof(Caption), typeof(string), typeof(PathBox));

    public static readonly DependencyProperty BrowseLabelProperty = DependencyProperty.Register(
        nameof(BrowseLabel), typeof(string), typeof(PathBox), new PropertyMetadata("", OnBrowseLabelChanged));

    public static readonly DependencyProperty BrowseCommandProperty = DependencyProperty.Register(
        nameof(BrowseCommand), typeof(ICommand), typeof(PathBox));

    public static readonly DependencyProperty ServerCommandProperty = DependencyProperty.Register(
        nameof(ServerCommand), typeof(ICommand), typeof(PathBox));

    private static readonly DependencyPropertyKey ServerLabelKey = DependencyProperty.RegisterReadOnly(
        nameof(ServerLabel), typeof(string), typeof(PathBox), new PropertyMetadata(""));

    public static readonly DependencyProperty ServerLabelProperty = ServerLabelKey.DependencyProperty;

    public static readonly DependencyProperty SubmitCommandProperty = DependencyProperty.Register(
        nameof(SubmitCommand), typeof(ICommand), typeof(PathBox));

    public static readonly DependencyProperty ExtrasProperty = DependencyProperty.Register(
        nameof(Extras), typeof(object), typeof(PathBox));

    public static readonly RoutedEvent SubmittedEvent = EventManager.RegisterRoutedEvent(
        nameof(Submitted), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(PathBox));

    public PathBox() => InitializeComponent();

    /// <summary>Raised when the user confirmed the path with the Enter key.</summary>
    public event RoutedEventHandler Submitted
    {
        add => AddHandler(SubmittedEvent, value);
        remove => RemoveHandler(SubmittedEvent, value);
    }

    public string Path
    {
        get => (string)GetValue(PathProperty);
        set => SetValue(PathProperty, value);
    }

    /// <summary>What the path is for, for screen readers.</summary>
    public string? PathName
    {
        get => (string?)GetValue(PathNameProperty);
        set => SetValue(PathNameProperty, value);
    }

    /// <summary>Text in front of the box, or null for none.</summary>
    public string? Caption
    {
        get => (string?)GetValue(CaptionProperty);
        set => SetValue(CaptionProperty, value);
    }

    /// <summary>What the button does.</summary>
    public string BrowseLabel
    {
        get => (string)GetValue(BrowseLabelProperty);
        set => SetValue(BrowseLabelProperty, value);
    }

    public ICommand? BrowseCommand
    {
        get => (ICommand?)GetValue(BrowseCommandProperty);
        set => SetValue(BrowseCommandProperty, value);
    }

    /// <summary>Chooses a path on a server.</summary>
    public ICommand? ServerCommand
    {
        get => (ICommand?)GetValue(ServerCommandProperty);
        set => SetValue(ServerCommandProperty, value);
    }

    /// <summary>What the button for servers does.</summary>
    public string ServerLabel => (string)GetValue(ServerLabelProperty);

    /// <summary>What the Enter key does.</summary>
    public ICommand? SubmitCommand
    {
        get => (ICommand?)GetValue(SubmitCommandProperty);
        set => SetValue(SubmitCommandProperty, value);
    }

    /// <summary>What to show between the box and the button.</summary>
    public object? Extras
    {
        get => GetValue(ExtrasProperty);
        set => SetValue(ExtrasProperty, value);
    }

    private static void OnBrowseLabelChanged(DependencyObject element, DependencyPropertyChangedEventArgs e) =>
        element.SetValue(ServerLabelKey, $"{e.NewValue} on a server (SFTP or Windows share)");

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (SubmitCommand is { } command)
        {
            if (!command.CanExecute(null)) return;
            command.Execute(null);
        }

        RaiseEvent(new RoutedEventArgs(SubmittedEvent));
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
