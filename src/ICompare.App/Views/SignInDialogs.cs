using System.Windows;
using System.Windows.Threading;
using ICompare.App.ViewModels;
using ICompare.Core.Servers;

namespace ICompare.App.Views;

/// <summary>Asks the user whatever is needed to sign in to a server. Background threads wait here for the answer.</summary>
internal sealed class SignInDialogs(Dispatcher dispatcher) : ISignIn
{
    // Both sides of a comparison can need a server at the same time. Two windows at once would only confuse.
    private readonly Lock _oneAtATime = new();

    public ServerLogin? GetLogin(SignInRequest request) =>
        Show(() => new SignInWindow { DataContext = new SignInViewModel(request, ServerPool.Book.CanKeepPasswords) }, window => window.Login);

    public bool Trusts(ServerIdentity identity) =>
        Show(() => new ServerIdentityWindow { DataContext = new ServerIdentityViewModel(identity) }, window => "yes") is not null;

    public string? Answer(ServerQuestion question) => Show(() => new ServerQuestionWindow(question), window => window.Answer);

    private TResult? Show<TWindow, TResult>(Func<TWindow> create, Func<TWindow, TResult?> getResult) where TWindow : Window where TResult : class
    {
        lock (_oneAtATime)
        {
            return dispatcher.Invoke(() =>
            {
                var window = create();
                window.Owner = FindOwner();
                return window.ShowDialog() == true ? getResult(window) : null;
            });
        }
    }

    /// <summary>The window on top of all others, for example the one in which the user is looking for a file.</summary>
    internal static Window? FindOwner()
    {
        var owner = Application.Current.MainWindow is { IsVisible: true } main ? main : null;
        while (owner?.OwnedWindows.OfType<Window>().LastOrDefault(window => window.IsVisible) is { } owned) owner = owned;
        return owner;
    }
}
