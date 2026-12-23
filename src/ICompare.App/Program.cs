namespace ICompare.App;

internal static class Program
{
    /// <summary>Usage: ICompare.exe [left file or folder] [right file or folder]</summary>
    [STAThread]
    private static void Main(string[] args)
    {
        var app = new App();
        app.InitializeComponent();
        app.ShowMainWindow(args);
        app.Run();
    }
}
