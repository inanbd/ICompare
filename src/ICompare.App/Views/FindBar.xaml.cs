namespace ICompare.App.Views;

/// <summary>Finds text in all files of a tab.</summary>
public partial class FindBar : SearchBar
{
    public FindBar()
    {
        InitializeComponent();
        Connect(FindBox);
    }
}
