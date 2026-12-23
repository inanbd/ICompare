using System.Windows.Input;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

public partial class TableCompareView : FileTabView
{
    public TableCompareView()
    {
        InitializeComponent();
        Connect(Surface, nameof(TableCompareViewModel.Session));
        FindBar.Closed += (_, _) => Surface.Focus();
        Surface.HiddenRowsRequested += (_, pair) => ViewModel?.ShowHiddenRows(pair);
        Surface.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, _) => ViewModel?.CopyCellCommand.Execute(null)));
    }

    protected override bool KeepsFocus => FindBar.IsKeyboardFocusWithin;

    private TableCompareViewModel? ViewModel => DataContext as TableCompareViewModel;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape) e.Handled = FindBar.Close();
    }
}
