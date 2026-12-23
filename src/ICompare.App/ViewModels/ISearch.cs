using System.Windows.Input;

namespace ICompare.App.ViewModels;

/// <summary>What all find bars can do.</summary>
public interface ISearch
{
    /// <summary>Raised when the find box should get the keyboard focus.</summary>
    event EventHandler? FocusRequested;

    bool IsOpen { get; }

    ICommand Close { get; }

    ICommand FindNext { get; }

    ICommand FindPrevious { get; }
}
