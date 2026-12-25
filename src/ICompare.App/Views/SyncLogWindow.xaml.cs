using System.Windows;

namespace ICompare.App.Views;

/// <summary>Shows what an automatic job has done.</summary>
public partial class SyncLogWindow : Window
{
    public SyncLogWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => RunList.FocusSelected();
    }
}
