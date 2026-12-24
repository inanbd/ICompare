using System.Windows;
using ICompare.Core.Servers;

namespace ICompare.App.Views;

/// <summary>Passes on a question of a server, for example for a code from a phone.</summary>
public partial class ServerQuestionWindow : Window
{
    private readonly bool _isSecret;

    public ServerQuestionWindow(ServerQuestion question)
    {
        InitializeComponent();
        DataContext = question;
        _isSecret = question.IsSecret;
        (_isSecret ? (UIElement)AnswerBox : SecretBox).Visibility = Visibility.Collapsed;
        Loaded += (_, _) => (_isSecret ? (UIElement)SecretBox : AnswerBox).Focus();
    }

    public string Answer => _isSecret ? SecretBox.Password : AnswerBox.Text;

    private void OnAnswer(object sender, RoutedEventArgs e) => DialogResult = true;
}
