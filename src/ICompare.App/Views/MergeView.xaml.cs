using ICompare.App.Controls;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

public partial class MergeView : TextTabView
{
    public MergeView()
    {
        InitializeComponent();
        Connect(Surface, FindBar);
    }

    private void OnTakeRequested(object? sender, TakeRequestedEventArgs e) => (DataContext as MergeViewModel)?.Take(e.Hunk, e.Choice);
}
