using System.Windows.Input;
using ICompare.App.Controls;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>What the views of tabs with text have in common: the clipboard and the find bar.</summary>
public abstract class TextTabView : FileTabView
{
    private FindBar _findBar = null!;

    private TextTabViewModel? ViewModel => DataContext as TextTabViewModel;

    protected override bool KeepsFocus => _findBar.IsKeyboardFocusWithin;

    /// <summary>Must be called once the elements of the view exist.</summary>
    protected void Connect(TextSurface surface, FindBar findBar)
    {
        Connect(surface, nameof(TextTabViewModel.Editor));
        _findBar = findBar;
        findBar.Closed += (_, _) => surface.Focus();
        surface.HiddenLinesRequested += (_, row) => ViewModel?.ShowHiddenLines(row);
        surface.CommandBindings.Add(new CommandBinding(ApplicationCommands.Cut, (_, _) => ViewModel?.CutSelection()));
        surface.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, _) => ViewModel?.CopySelection()));
        surface.CommandBindings.Add(new CommandBinding(ApplicationCommands.Paste, (_, _) => ViewModel?.Paste()));
        surface.CommandBindings.Add(new CommandBinding(ApplicationCommands.SelectAll, (_, _) => ViewModel?.Editor?.SelectAll()));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape) e.Handled = _findBar.Close();
    }
}
