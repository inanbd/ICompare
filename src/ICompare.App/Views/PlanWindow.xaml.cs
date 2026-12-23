using System.Windows;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>Shows what is about to be copied and deleted, and asks whether to do it.</summary>
public partial class PlanWindow : Window
{
    public PlanWindow()
    {
        InitializeComponent();

        // Pressing Enter without reading must not destroy anything that cannot be restored.
        Loaded += (_, _) => (DataContext is PlanPreview { LosesData: true } ? CancelButton : AcceptButton).Focus();
    }

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;
}
