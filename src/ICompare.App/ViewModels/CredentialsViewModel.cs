using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core.Servers;

namespace ICompare.App.ViewModels;

/// <summary>A server in the list of the settings.</summary>
public sealed class CredentialRow(SavedServer server, bool hasPassword)
{
    private readonly ServerKind _kind = ServerKinds.Find(server.Address);

    public SavedServer Server => server;

    public string Glyph => ServerKinds.GetGlyph(_kind);

    public string Name => ServerKinds.GetText(server);

    public string KindText => ServerKinds.GetName(_kind);

    public string User => server.User.Length > 0 ? server.User : _kind == ServerKind.WindowsShare ? "The current user of Windows" : "Nobody in particular";

    /// <summary>How the user signs in.</summary>
    public string Method => server.KeyFile.Length > 0 ? $"Key file {Path.GetFileName(server.KeyFile)}"
        : hasPassword ? _kind == ServerKind.S3 ? "Secret key saved" : "Password saved"
        : server.User.Length == 0 ? "No password needed" : _kind == ServerKind.S3 ? "Asks for the secret key" : "Asks for the password";

    // Screen readers use this.
    public override string ToString() => $"{Name}, {KindText}, {User}, {Method}";
}

/// <summary>Shows all servers with the way to sign in, and lets the user change them.</summary>
public sealed partial class CredentialsViewModel : ObservableObject
{
    private readonly IDialogs _dialogs;
    private readonly ServerBook _book;

    public CredentialsViewModel(IDialogs dialogs, ServerBook book)
    {
        (_dialogs, _book) = (dialogs, book);
        Load(null);
    }

    public ObservableCollection<CredentialRow> Rows { get; } = [];

    public bool IsEmpty => Rows.Count == 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditCommand), nameof(RemoveCommand))]
    public partial CredentialRow? Selected { get; set; }

    private bool HasSelected => Selected is not null;

    [RelayCommand]
    private void Add() => Ask(null);

    [RelayCommand(CanExecute = nameof(HasSelected))]
    private void Edit()
    {
        if (Selected is { } row) Ask(row.Server);
    }

    [RelayCommand(CanExecute = nameof(HasSelected))]
    private void Remove()
    {
        if (Selected is not { } row) return;
        if (!_dialogs.Confirm($"ICompare will forget how to sign in to {row.Name}, together with the password. Nothing on the server changes.", $"Remove {row.Name}?")) return;
        int place = Rows.IndexOf(row);
        if (Try(() => _book.Forget(row.Server))) Load(null);
        if (Rows.Count > 0) Selected = Rows[Math.Min(place, Rows.Count - 1)];
    }

    private void Ask(SavedServer? server)
    {
        using var question = new CredentialViewModel(server, server is null ? "" : _book.FindPassword(server) ?? "", _book.CanKeepPasswords);
        if (!_dialogs.Ask(question) || question.CreateServer() is not { } changed) return;
        if (Try(() => _book.Save(server, changed, question.Password))) Load(changed);
    }

    private bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _dialogs.ShowError(e.Message);
            Load(Selected?.Server);
            return false;
        }
    }

    private void Load(SavedServer? selected)
    {
        Rows.Clear();
        foreach (var server in _book.Servers) Rows.Add(new CredentialRow(server, _book.FindPassword(server) is { Length: > 0 }));
        Selected = Rows.FirstOrDefault(row => row.Server == selected);
        OnPropertyChanged(nameof(IsEmpty));
    }
}
