namespace ICompare.App.Views;

public partial class DocumentCompareView : TextTabView
{
    public DocumentCompareView()
    {
        InitializeComponent();
        Connect(Surface, FindBar);
    }
}
