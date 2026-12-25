using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using ICompare.App.Integration;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

public partial class FolderCompareView : UserControl
{
    private ShellMenu? _shellMenu;

    public FolderCompareView()
    {
        InitializeComponent();
        Unloaded += (_, _) => CloseShellMenu();
    }

    private FolderCompareViewModel? ViewModel => DataContext as FolderCompareViewModel;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is FolderCompareViewModel old)
        {
            old.PropertyChanged -= OnViewModelChanged;
            old.SynchronizingOffered -= OnSynchronizingOffered;
        }

        if (e.NewValue is FolderCompareViewModel current)
        {
            current.PropertyChanged += OnViewModelChanged;
            current.SynchronizingOffered += OnSynchronizingOffered;
        }
    }

    // After the rows have got the focus, or the menu would close again.
    private void OnSynchronizingOffered(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (IsVisible) SynchronizeMenu.IsSubmenuOpen = true;
    }, DispatcherPriority.Input);

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Let the user move with the keyboard right after a comparison and when coming back from another tab.
        // The rows are not visible before the next layout.
        bool isShown = e.PropertyName == nameof(FolderCompareViewModel.Browser) || (e.PropertyName == nameof(ComparisonViewModel.IsSelected) && ViewModel!.IsSelected);
        if (isShown && !FilterBox.IsKeyboardFocused) Dispatcher.BeginInvoke(() => Surface.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>Asks Windows what Explorer would offer for the selected items, or for one line of that.</summary>
    private void OnSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not MenuItem menu || (menu != ExplorerMenu && menu.Tag is not ShellMenuItem)) return;
        if (menu == ExplorerMenu)
        {
            CloseShellMenu();
            _shellMenu = ShellMenu.Open(ViewModel!.SelectedPaths);
        }

        menu.Items.Clear();
        foreach (var line in _shellMenu?.Read(menu.Tag as ShellMenuItem) ?? []) menu.Items.Add(line.Text.Length == 0 ? new Separator() : CreateMenuItem(line));
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "Windows has no menu for these items", IsEnabled = false });
    }

    private MenuItem CreateMenuItem(ShellMenuItem line)
    {
        // Windows marks the letter for the keyboard in another way than WPF.
        string text = line.Text.Replace("_", "__").Replace("&&", "\0").Replace('&', '_').Replace('\0', '&');
        var item = new MenuItem { Header = text, InputGestureText = line.Shortcut, IsEnabled = line.IsEnabled, IsChecked = line.IsChecked, Tag = line };
        if (line.Submenu != 0)
        {
            item.Items.Add(new MenuItem());
            return item;
        }

        item.Click += (_, _) =>
        {
            ViewModel!.ExpectChanges();
            _shellMenu?.Invoke(line, new WindowInteropHelper(Window.GetWindow(this)!).Handle);

            // Some things are done already, and the window was active all the time.
            _ = ViewModel.CheckForExternalChangesAsync();
        };
        return item;
    }

    private void CloseShellMenu()
    {
        _shellMenu?.Dispose();
        _shellMenu = null;
    }

    private void OnToolbarClick(object sender, RoutedEventArgs e)
    {
        // The same as in text tabs: clicking a button does not take the focus away from the rows.
        if (e.Source is ButtonBase && InputManager.Current.MostRecentInputDevice is MouseDevice) Surface.Focus();
    }

    private void OnDiffsMenuClick(object sender, RoutedEventArgs e)
    {
        var menu = DiffsMenuButton.ContextMenu;
        (menu.PlacementTarget, menu.Placement, menu.IsOpen) = (DiffsMenuButton, PlacementMode.Bottom, true);

        // The rows would take the focus, and close the menu with that.
        e.Handled = true;
    }

    private void OnColumnsButtonClick(object sender, RoutedEventArgs e) => OpenColumnsMenu(PlacementMode.Bottom);

    private void OnColumnsMenuRequested(object? sender, EventArgs e) => OpenColumnsMenu(PlacementMode.MousePoint);

    private void OpenColumnsMenu(PlacementMode placement)
    {
        var menu = ColumnsButton.ContextMenu;
        (menu.PlacementTarget, menu.Placement, menu.IsOpen) = (ColumnsButton, placement, true);
    }

    private void OnPathSubmitted(object sender, RoutedEventArgs e) => Surface.Focus();

    private void OnFilterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Surface.Focus();
        e.Handled = true;
    }

    // Leaving the box applies the filter, also with the Enter key.
    private void OnFilterLostFocus(object sender, KeyboardFocusChangedEventArgs e) => ViewModel?.ApplyFilterCommand.Execute(null);
}
