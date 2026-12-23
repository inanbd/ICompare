namespace ICompare.App.Views;

/// <summary>Finds bytes or text in both files, or goes to an offset.</summary>
public partial class HexFindBar : SearchBar
{
    public HexFindBar()
    {
        InitializeComponent();
        Connect(FindBox);
    }
}
