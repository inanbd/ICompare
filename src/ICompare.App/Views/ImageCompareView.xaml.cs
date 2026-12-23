using ICompare.App.ViewModels;

namespace ICompare.App.Views;

public partial class ImageCompareView : FileTabView
{
    public ImageCompareView()
    {
        InitializeComponent();
        Connect(Surface, nameof(ImageCompareViewModel.Session));
        Surface.PointerMoved += (_, pixel) => ViewModel?.SetPointer(pixel);
        Surface.Picked += (_, pixel) => ViewModel?.PickArea(pixel.X, pixel.Y);
    }

    private ImageCompareViewModel? ViewModel => DataContext as ImageCompareViewModel;
}
