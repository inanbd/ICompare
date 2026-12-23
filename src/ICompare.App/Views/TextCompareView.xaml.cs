namespace ICompare.App.Views;

public partial class TextCompareView : TextTabView
{
    public TextCompareView()
    {
        InitializeComponent();
        Connect(Surface, FindBar);
    }
}
