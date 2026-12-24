using System.IO;
using System.Windows;

namespace ICompare.App.Views;

/// <summary>Shows the licences of ICompare and of the libraries in it, because the program can be a single file without anything next to it.</summary>
public partial class LicencesWindow : Window
{
    public LicencesWindow()
    {
        InitializeComponent();
        LicencesBox.Text = $"{Read("LICENSE")}\n\n{Read("THIRD-PARTY-NOTICES.txt")}";
    }

    private static string Read(string name)
    {
        using var reader = new StreamReader(typeof(LicencesWindow).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd().Trim();
    }
}
