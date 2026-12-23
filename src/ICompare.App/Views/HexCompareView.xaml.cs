using System.Windows.Input;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

public partial class HexCompareView : FileTabView
{
    public HexCompareView()
    {
        InitializeComponent();
        Connect(Surface, nameof(HexCompareViewModel.Session));
        FindBar.Closed += (_, _) => Surface.Focus();
        Surface.HiddenBytesRequested += (_, cell) => ViewModel?.ShowHiddenBytes(cell);
        Surface.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, _) => ViewModel?.CopyBytesCommand.Execute(null)));
    }

    protected override bool KeepsFocus => FindBar.IsKeyboardFocusWithin;

    private HexCompareViewModel? ViewModel => DataContext as HexCompareViewModel;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape) e.Handled = FindBar.Close();
    }
}
