using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.Core.Folders;

namespace ICompare.App.ViewModels;

/// <summary>A column that the user can add to the lists of folders, or take away.</summary>
public sealed class ColumnChoice(FolderCompareViewModel owner, FolderColumn column) : ObservableObject
{
    public FolderColumn Column => column;

    public string Text => FolderTexts.Name(column);

    public bool IsShown
    {
        get => owner.Columns.Contains(column);
        set
        {
            if (value != IsShown) owner.ShowColumn(column, value);
        }
    }

    internal void Refresh() => OnPropertyChanged(nameof(IsShown));
}
