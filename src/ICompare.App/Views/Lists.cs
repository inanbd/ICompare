using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ICompare.App.Views;

internal static class Lists
{
    /// <summary>Puts the focus on the selected item, so that the arrow keys go on from there.</summary>
    public static void FocusSelected(this ListBox list)
    {
        ListBoxItem? item = null;
        if (list.SelectedItem is { } selected)
        {
            list.ScrollIntoView(selected);
            list.UpdateLayout();
            item = list.ItemContainerGenerator.ContainerFromItem(selected) as ListBoxItem;
        }

        ((UIElement?)item ?? list).Focus();
    }

    /// <summary>True if an item was clicked, and not the scroll bar, a heading or the space below.</summary>
    public static bool HasItemAt(this ListBox list, MouseButtonEventArgs e) => ItemsControl.ContainerFromElement(list, (DependencyObject)e.OriginalSource) is ListBoxItem;
}
