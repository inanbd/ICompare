using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using ICompare.App.Controls;
using ICompare.App.Integration;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core.Folders;
using ICompare.Core.Integration;
using ICompare.Core.Servers;
using ICompare.Core.Settings;
using ICompare.Core.Tests.Servers;

namespace ICompare.App.Tests;

/// <summary>The tab of the settings with all sign-ins, and servers of every kind in the windows of the program.</summary>
[Collection(nameof(WpfFixture))]
public sealed class CredentialTests : WindowTests
{
    private readonly TestUser _user;

    public CredentialTests(WpfFixture wpf) : base(wpf) => _user = TestServer.UseSettings(Folder);

    private static ServerBook Book => ServerPool.Book;

    public override void Dispose()
    {
        ServerPool.SignIn = null;
        base.Dispose();
    }

    private static T Named<T>(DependencyObject root, string name) where T : FrameworkElement => Find<T>(root, element => element.Name == name);

    private static async Task ClickAsync(Button button)
    {
        Assert.True(button.IsEnabled, $"“{button.Content}” is not possible.");
        ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
        await WpfFixture.SettleAsync();
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task AllSignInsCanBeSeenAndChangedInTheSettings(string theme) => RunAsync(async () =>
    {
        Book.Save(null, new SavedServer(@"\\fileserver", @"HOME\me", Folder: "projects"), "a");
        Book.Save(null, new SavedServer("s3://EXAMPLEKEY@s3.amazonaws.com", "EXAMPLEKEY", Folder: "/website"), "b");
        Book.Save(null, new SavedServer("davs://me@cloud.example.com", "me", Folder: "/remote.php/webdav"), "c");
        Book.Save(null, new SavedServer("ftp://mirror.example.com", ""), "");
        Book.Save(null, new SavedServer("ftps://web12@ftp.example.com", "web12"), "");
        Book.Save(null, new SavedServer("sftp://me@server.example.com:2222", "me", @"C:\Users\me\.ssh\id_ed25519", "/var/www"), "");
        var settings = new SettingsViewModel(Dialogs, new Appearance(new SettingsFile(Path.Combine(Folder, "theme.json"))),
            new ExplorerMenu(@"C:\none.exe", @"Software\ICompare tests\Classes"), new GitTool(@"C:\none.exe"), Settings, Update);
        var window = new SettingsWindow { DataContext = settings, ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light };
        window.Show();
        try
        {
            var credentials = settings.Credentials;
            Find<TabControl>(window).SelectedItem = Named<TabItem>(window, "CredentialsTab");
            Assert.False(credentials.EditCommand.CanExecute(null));
            credentials.Selected = credentials.Rows[3];
            await WpfFixture.SettleAsync();
            WpfFixture.Capture(window, "settings-credentials-" + theme);
            Assert.Equal(
            [
                "server.example.com:2222/var/www, SFTP, me, Key file id_ed25519",
                "ftp.example.com, FTPS, web12, Asks for the password",
                "mirror.example.com, FTP, Nobody in particular, No password needed",
                "https://cloud.example.com/remote.php/webdav, WebDAV, me, Password saved",
                "website, S3, EXAMPLEKEY, Secret key saved",
                @"\\fileserver\projects, Windows share, HOME\me, Password saved",
            ], credentials.Rows.Select(row => row.ToString()));

            // Nothing changes if the user only looks.
            var before = Book.Servers.ToList();
            foreach (var row in credentials.Rows.ToList())
            {
                Dialogs.Answer = question => Assert.True(question.CanAccept);
                credentials.Selected = credentials.Rows.Single(other => other.Server == row.Server);
                await ClickAsync(Named<Button>(window, "EditButton"));
            }

            Assert.Equal(before, Book.Servers);
            Assert.Equal(["a", "b", "c"], _user.Passwords.Values.Order());

            Dialogs.Answer = question =>
            {
                var credential = (CredentialViewModel)question;
                Assert.Equal((ServerKind.WebDav, "https://cloud.example.com/remote.php/webdav", "me", "c"), (credential.Kind, credential.Address, credential.User, credential.Password));
                (credential.Address, credential.User, credential.Password) = ("http://nas:5005/files/", "you", "new");
                Assert.Contains("not encrypted", credential.Warning);
            };
            credentials.Selected = credentials.Rows[3];
            credentials.EditCommand.Execute(null);
            Assert.Equal(new SavedServer("dav://you@nas:5005", "you", Folder: "/files"), Book.Servers[3]);
            Assert.Equal((Book.Servers[3], "http://nas:5005/files"), (credentials.Selected!.Server, credentials.Selected.Name));
            Assert.Equal(["a", "b", "new"], _user.Passwords.Values.Order());

            await ClickAsync(Named<Button>(window, "RemoveButton"));
            Assert.Equal("Remove http://nas:5005/files?", Dialogs.Questions[^1]);
            Assert.Equal((5, "website"), (Book.Servers.Count, credentials.Selected!.Name));
            Assert.Equal(["a", "b"], _user.Passwords.Values.Order());
            Dialogs.Confirms = false;
            credentials.RemoveCommand.Execute(null);
            Assert.Equal(5, credentials.Rows.Count);

            Dialogs.Answer = question => (((CredentialViewModel)question).Address, ((CredentialViewModel)question).User) = ("new.example.com", "root");
            await ClickAsync(Named<Button>(window, "AddButton"));
            Assert.Equal((new SavedServer("sftp://root@new.example.com", "root"), 6), (Book.Servers[0], credentials.Rows.Count));
            Assert.Empty(Dialogs.Errors);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task AServerIsFilledInAndTested(string theme) => RunAsync(async () =>
    {
        using var server = new TestDavServer();
        server.Files.CreateFolder("/files");
        using var credential = new CredentialViewModel(null, "", true);
        var window = new CredentialWindow { DataContext = credential, ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light };
        window.Show();
        try
        {
            await WpfFixture.SettleAsync();
            Assert.False(Named<Button>(window, "AcceptButton").IsEnabled);
            Assert.Equal("", credential.Problem);
            Named<TextBox>(window, "AddressBox").Text = $"http://127.0.0.1:{server.Port}/files";
            Named<TextBox>(window, "UserBox").Text = TestServer.User;
            await WpfFixture.SettleAsync();
            Assert.Equal(ServerKind.WebDav, Named<ComboBox>(window, "KindBox").SelectedValue);
            Assert.Contains("not encrypted", Named<TextBlock>(window, "WarningText").Text);

            var (hidden, plain, result) = (Named<PasswordBox>(window, "PasswordBox"), Named<TextBox>(window, "PlainBox"), Named<TextBlock>(window, "ResultText"));
            await ClickAsync(Named<Button>(window, "TestButton"));
            Assert.Contains("Enter the password", credential.Result);
            hidden.Password = "wrong";
            Assert.Equal("", credential.Result);
            await credential.TestCommand.ExecuteAsync(null);
            await WpfFixture.SettleAsync();
            Assert.Contains("does not accept this user name or password", result.Text);
            Assert.False(credential.HasWorked);

            // The eye shows what is in the box, and it can be changed there too.
            var eye = Named<IconButton>(window, "RevealButton");
            Assert.Equal((Visibility.Visible, Visibility.Collapsed), (hidden.Visibility, plain.Visibility));
            await ClickAsync(eye);
            await WpfFixture.SettleAsync();
            Assert.Equal((Visibility.Collapsed, Visibility.Visible, "wrong", "Hide the password"), (hidden.Visibility, plain.Visibility, plain.Text, eye.Label));
            plain.Text = TestServer.Password;
            await credential.TestCommand.ExecuteAsync(null);
            await WpfFixture.SettleAsync();
            Assert.Equal(("The connection works.", true), (result.Text, credential.HasWorked));
            WpfFixture.Capture(window, "credential-" + theme);
            await ClickAsync(eye);
            Assert.Equal((TestServer.Password, "Show the password"), (hidden.Password, eye.Label));
            Assert.Equal(new SavedServer(server.Address.ToString(), TestServer.User, Folder: "/files"), credential.CreateServer());

            // Every kind has its own fields.
            Named<TextBox>(window, "AddressBox").Text = "bucket";
            credential.Kind = ServerKind.S3;
            Assert.Equal(("Access key", "Secret key", false), (credential.UserLabel, credential.PasswordLabel, credential.AllowsKeys));
            Assert.Equal(new SavedServer("s3://me@s3.amazonaws.com", "me", Folder: "/bucket"), credential.CreateServer());
            credential.Address = "http://nas:9000/bucket";
            Assert.Equal((ServerKind.S3, "s3+http://me@nas:9000"), (credential.Kind, credential.CreateServer()!.Address));
            credential.Address = "server.example.com";
            credential.Kind = ServerKind.Sftp;
            credential.PrefersKey = true;
            Assert.False(credential.CanAccept);
            credential.KeyFile = "\"C:\\my key\"";
            Assert.Equal(new SavedServer("sftp://me@server.example.com", "me", @"C:\my key"), credential.CreateServer());
            await WpfFixture.SettleAsync();
            WpfFixture.Capture(window, "credential-key-" + theme);
            credential.User = "me:secret";
            Assert.Contains("cannot contain", credential.Problem);
            credential.User = "";
            Assert.False(credential.CanAccept);
            credential.Kind = ServerKind.Ftp;
            Assert.True(credential.CanAccept);
            credential.Address = "two words";
            Assert.Contains("not a valid address", credential.Problem);
            credential.Address = @"\\fileserver\projects\2026";
            Assert.Equal((ServerKind.WindowsShare, new SavedServer(@"\\fileserver", "", Folder: @"projects\2026")), (credential.Kind, credential.CreateServer()));
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [InlineData(ServerKind.Ftp)]
    [InlineData(ServerKind.Ftps)]
    [InlineData(ServerKind.WebDav)]
    [InlineData(ServerKind.S3)]
    public Task FoldersOnEveryKindOfServerAreFoundAndPublished(ServerKind kind) => ShowAsync(async (window, viewModel) =>
    {
        using var certificate = TestCertificate.Create("localhost");
        using IDisposable server = kind switch
        {
            ServerKind.Ftp => new TestFtpServer(),
            ServerKind.Ftps => new TestFtpServer { Certificate = certificate },
            ServerKind.WebDav => new TestDavServer(TestDavServer.Kind.Simple, certificate),
            _ => new TestStorage(certificate),
        };
        var address = server switch
        {
            TestFtpServer ftp => ftp.Address,
            TestDavServer web => web.Address,
            _ => ((TestStorage)server).Address,
        };
        if (server is TestFtpServer { Files: var files }) files.Write("/files/old.txt", "old");
        if (server is TestDavServer { Files: var pages }) pages.Write("/files/old.txt", "old");
        if (server is TestStorage storage) storage.Files["files/old.txt"] = new([1, 2, 3], DateTime.UtcNow, []);

        // The user chooses the kind, and enters the rest as in a browser.
        using var browser = new ServerBrowserViewModel("") { Kind = kind, Address = $"{address.DisplayName}/files" };
        await browser.ConnectCommand.ExecuteAsync(null);
        Assert.Equal("", browser.Problem);
        Assert.Equal(["old.txt"], browser.Rows.Select(row => row.Name));
        Assert.Equal((address.Protocol, kind == ServerKind.Ftp ? 0 : 1), (Assert.Single(_user.Requests).Protocol, _user.Identities.Count));
        Assert.Equal((kind, ServerKinds.GetName(kind)), (browser.Servers.Single().Kind, browser.Servers.Single().KindText));
        browser.ChooseCommand.Execute(null);
        Assert.Equal($"{address}/files", browser.Choice!.Path);

        File.SetLastWriteTimeUtc(Write("site/index.html", "<h1>Hello</h1>"), TestTree.BaseTime);
        File.SetLastWriteTimeUtc(Write("site/css/site.css", "body {}"), TestTree.BaseTime);
        viewModel.Open(Path.Combine(Folder, "site"), browser.Choice.Path);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false });
        var tab = (FolderCompareViewModel)viewModel.SelectedTab!;
        await tab.SynchronizeCommand.ExecuteAsync(SyncMode.MirrorToRight);
        Assert.Empty(Dialogs.Errors);
        Assert.Equal("2 the same", tab.SummaryText);
        await tab.UndoCommand.ExecuteAsync(null);
        Assert.Equal("3 only on the left, 1 only on the right", tab.SummaryText); // The folder counts too.
        Assert.Empty(Dialogs.Errors);
        Assert.Single(_user.Requests);
        WpfFixture.Capture(window, $"server-{kind}".ToLowerInvariant());
    });
}
