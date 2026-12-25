using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using ICompare.App.Controls;
using ICompare.App.Integration;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Folders;
using ICompare.Core.Servers;
using ICompare.Core.Tests.Servers;

namespace ICompare.App.Tests;

/// <summary>Files and folders on servers, and the windows that lead there.</summary>
[Collection(nameof(WpfFixture))]
public sealed class ServerTabTests : WindowTests
{
    private readonly TestServer _server = new();
    private readonly TestUser _user;

    public ServerTabTests(WpfFixture wpf) : base(wpf) => _user = TestServer.UseSettings(Folder);

    private string Site => Path.Combine(Folder, "shop");
    private string Published => _server.Address + "/var/www/shop";

    public override void Dispose()
    {
        _server.Dispose();
        ServerPool.SignIn = null;
        base.Dispose();
    }

    /// <summary>A web site on this computer, and the version that was published some time ago.</summary>
    private void WriteSite()
    {
        foreach (bool isNew in new[] { true, false })
        {
            Add("css/site.css", "body { margin: 0; }");
            Add("images/logo.svg", "<svg/>");
            Add("index.html", isNew ? "<h1>Shop</h1>\n<p>New: discounts!</p>\n" : "<h1>Shop</h1>\n", isNew ? 30 : 0);
            Add("js/cart.js", isNew ? "let total = 0;\nlet discount = 0;\n" : "let total = 0;\n", isNew ? 26 : 0);
            Add("robots.txt", "User-agent: *");
            Add(isNew ? "js/discount.js" : "news/2025.html", isNew ? "export default 0.1;\n" : "<h1>News</h1>\n", isNew ? 25 : 0);

            void Add(string name, string text, int hours = 0)
            {
                if (isNew) File.SetLastWriteTimeUtc(Write("shop/" + name, text), TestTree.BaseTime.AddHours(hours));
                else _server.Files.Write("/var/www/shop/" + name, text, hours * 60);
            }
        }
    }

    private Task WithSite(Func<MainWindow, MainViewModel, FolderCompareViewModel, Task> test) => ShowAsync(async (window, viewModel) =>
    {
        WriteSite();
        viewModel.Open(Site, Published);
        await test(window, viewModel, await WaitForAsync<FolderCompareViewModel>(viewModel));
    });

    private static async Task<T> WaitForAsync<T>(MainViewModel viewModel) where T : ComparisonViewModel
    {
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is T { HasSession: true, IsBusy: false } and not FolderCompareViewModel { IsComparing: true });
        return (T)viewModel.SelectedTab!;
    }

    private static FolderItem Find(FolderCompareViewModel tab, string name) =>
        FolderCompareSession.EnumerateItems(tab.Browser!.Session.Root).Single(item => item.Name == name);

    /// <summary>Waits for a window that opens by itself.</summary>
    private static async Task<T> WaitForWindowAsync<T>(T? previous = null) where T : Window
    {
        T? found = null;
        await WpfFixture.WaitUntilAsync(() => (found = Application.Current.Windows.OfType<T>().FirstOrDefault(window => window.IsLoaded && window != previous)) is not null);
        return found!;
    }

    private static void Click(DependencyObject root, string content)
    {
        var button = Find<Button>(root, button => button.Content as string == content);
        Assert.True(button.IsEnabled, $"“{content}” is not possible.");
        ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
    }

    private static T Named<T>(DependencyObject root, string name) where T : FrameworkElement => Find<T>(root, element => element.Name == name);

    private void AssertNoErrors() => Assert.True(Dialogs.Errors.Count == 0, string.Join('\n', Dialogs.Errors));

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task AFolderOnAServerIsMadeLikeTheOneOnThisComputer(string theme) => WithSite(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        tab.Browser!.Select(tab.Browser.FindRow(Find(tab, "index.html")));
        await WpfFixture.SettleAsync();
        Find<FolderSurface>(window).InvalidateVisual();
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "server-folders-" + theme);
        Assert.Equal("2 different, 1 only on the left, 2 only on the right, 3 the same", tab.SummaryText);
        Assert.Equal(("", ""), (tab.LeftDescription, tab.RightDescription));

        // Explorer can only show what is on this computer.
        Assert.True(tab.ShowInExplorerCommand.CanExecute(null));
        tab.Browser.SelectSide(CompareSide.Right);
        Assert.False(tab.ShowInExplorerCommand.CanExecute(null));

        await tab.SynchronizeCommand.ExecuteAsync(SyncMode.MirrorToRight);
        AssertNoErrors();
        var plan = Assert.Single(Dialogs.Plans);
        Assert.Contains("Delete 1 file and 1 folder on the right.", plan.Facts);
        Assert.Contains("will first be copied to this computer", plan.UndoText);
        Assert.Equal((true, false), (plan.IsUndoable, plan.LosesData));
        Assert.Contains($"Replace on right: js{Path.DirectorySeparatorChar}cart.js", Dialogs.Steps.Select(step => step.Replace('/', Path.DirectorySeparatorChar)));
        Assert.Equal("6 the same", tab.SummaryText);
        Assert.DoesNotContain("news/", _server.Files.Read("/var/www/shop").Keys);
        Assert.Equal("export default 0.1;\n", _server.Files.Read("/var/www/shop")["js/discount.js"].Text);
        Assert.Single(_user.Requests);

        // The old versions were downloaded, so everything on the server can be put back.
        await tab.UndoCommand.ExecuteAsync(null);
        AssertNoErrors();
        Assert.Equal("Undone: Make the right side like the left side", tab.Notice);
        Assert.Equal("2 different, 1 only on the left, 2 only on the right, 3 the same", tab.SummaryText);
        Assert.Contains("news/", _server.Files.Read("/var/www/shop").Keys);

        // Without the old versions, the user is warned.
        plan.IsUndoable = false;
        Assert.Contains("There is no Recycle Bin for these files. What is deleted cannot be restored.", plan.Warnings);
        Assert.True(plan.LosesData);
    });

    [Fact]
    public Task AFileOnAServerIsEditedAndSaved() => WithSite(async (window, viewModel, tab) =>
    {
        tab.Browser!.GoTo(Find(tab, "index.html"));
        tab.OpenItemCommand.Execute(null);
        var text = await WaitForAsync<TextCompareViewModel>(viewModel);
        WpfFixture.Capture(window, "server-text");
        Assert.Equal((Published + "/index.html", "index.html"), (text.RightPath, text.Title));
        text.CopyAllToRightCommand.Execute(null);
        await text.SaveCommand.ExecuteAsync(null);
        AssertNoErrors();
        Assert.Contains("discounts!", _server.Files.Read("/var/www/shop")["index.html"].Text);
        await text.CheckForExternalChangesAsync();
        Assert.False(text.IsOutdated);

        // Someone else publishes another version.
        _server.Files.Write("/var/www/shop/index.html", "<h1>Closed</h1>\n", 40 * 60);
        await text.CheckForExternalChangesAsync();
        Assert.True(text.IsOutdated);
        await text.CompareCommand.ExecuteAsync(null);
        Assert.False(text.IsOutdated);
        Assert.Equal("<h1>Closed</h1>", text.Session!.Right.GetLineText(0));

        // The folder notices it too.
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Same(tab, viewModel.SelectedTab);
        await WpfFixture.WaitUntilAsync(() => Find(tab, "index.html").Status == ItemStatus.RightNewer);
        AssertNoErrors();
    });

    [Fact]
    public Task TheUserFindsAFolderAndSignsIn() => ShowAsync(async (window, viewModel) =>
    {
        WriteSite();
        Application.Current.MainWindow = window;
        ServerPool.SignIn = new SignInDialogs(window.Dispatcher);
        ServerPool.Book.Add(@"\\fileserver", "");
        var picking = window.Dispatcher.InvokeAsync(() => new Dialogs().PickOnServer(""));
        var browser = await WaitForWindowAsync<ServerWindow>();
        try
        {
            Named<TextBox>(browser, "AddressBox").Text = $"127.0.0.1:{_server.Port}/var/www/shop/css";
            Assert.False(Named<Button>(browser, "ChooseButton").IsEnabled);
            Click(browser, "Connect");

            var signIn = await WaitForWindowAsync<SignInWindow>();
            Assert.Same(browser, signIn.Owner);
            var button = Named<Button>(signIn, "SignInButton");
            Assert.False(button.IsEnabled);
            Named<TextBox>(signIn, "UserBox").Text = TestServer.User;
            Named<PasswordBox>(signIn, "PasswordBox").Password = "wrong";
            Click(signIn, "Sign in");

            // The password is not sent before the user has agreed that this is the right server. Then it turns out to be wrong.
            var identity = await WaitForWindowAsync<ServerIdentityWindow>();
            Assert.Equal((browser, 0), (identity.Owner, _server.Attempts));
            Assert.True(Named<Button>(identity, "AcceptButton").IsKeyboardFocused);
            WpfFixture.Capture(identity, "server-identity");
            Click(identity, "Yes, connect");
            signIn = await WaitForWindowAsync(signIn);
            Assert.True(Named<PasswordBox>(signIn, "PasswordBox").IsKeyboardFocused);
            Named<PasswordBox>(signIn, "PasswordBox").Password = TestServer.Password;
            Named<CheckBox>(signIn, "RememberBox").IsChecked = true;
            await WpfFixture.SettleAsync();
            WpfFixture.Capture(signIn, "server-sign-in");
            Assert.Contains("does not accept", Named<TextBlock>(signIn, "ProblemText").Text);
            Click(signIn, "Sign in");

            var model = (ServerBrowserViewModel)browser.DataContext;
            await WpfFixture.WaitUntilAsync(() => model.Rows.Count > 0 && !model.IsBusy);
            Assert.Equal((Published + "/css", "Choose this folder"), (model.Address, model.ChooseLabel));
            Assert.Equal([_server.Address["sftp://".Length..], @"\\fileserver"], model.Servers.Select(server => server.Name));
            Assert.True(Named<ListBox>(browser, "FileList").IsKeyboardFocusWithin);
            await model.GoUpCommand.ExecuteAsync(null);
            Assert.Equal(["css", "images", "js", "news", "index.html", "robots.txt"], model.Rows.Select(row => row.Name));
            Assert.Equal(("css", "Choose folder"), (model.SelectedRow!.Name, model.ChooseLabel));
            await WpfFixture.SettleAsync();
            Assert.Equal(model.SelectedRow, (Keyboard.FocusedElement as ListBoxItem)?.DataContext);
            model.SelectedRow = model.Rows[4];
            await WpfFixture.SettleAsync();
            WpfFixture.Capture(browser, "server-window");
            Assert.Equal("Choose file", model.ChooseLabel);
            model.SelectedRow = null;
            Click(browser, "Choose this folder");
            Assert.Equal((Published, true), ((await picking)!.Path, (await picking)!.IsFolder));
            Assert.Equal(TestServer.Password, _user.Passwords[_server.Address]);
        }
        finally
        {
            foreach (var open in Application.Current.Windows.OfType<Window>().Where(open => open != window).ToList()) open.Close();
        }
    });

    [Fact]
    public Task ServersThatWereUsedAreOneClickAway() => ShowAsync(async (_, viewModel) =>
    {
        WriteSite();
        ServerListing.Read(_server.Address);
        ServerPool.Book.Add(@"\\fileserver", "");
        using var model = new ServerBrowserViewModel("");
        await model.StartAsync();
        Assert.Equal([@"\\fileserver", _server.Address["sftp://".Length..]], model.Servers.Select(server => server.Name));
        await model.ConnectToCommand.ExecuteAsync(model.Servers[1]);
        Assert.Equal((_server.Address + TestServer.Home, ServerKind.Sftp, true), (model.Address, model.Kind, model.IsFolderEmpty));

        // A problem with one folder leaves the others where they are.
        model.Address = _server.Address + "/none";
        await model.ConnectCommand.ExecuteAsync(null);
        Assert.Contains("does not exist", model.Problem);
        Assert.Empty(model.Rows);
        Assert.False(model.ChooseCommand.CanExecute(null));
        model.ForgetCommand.Execute(model.Servers[0]);
        Assert.Equal([_server.Address], ServerPool.Book.Servers.Select(server => server.Address));

        // A file ends the search.
        model.Address = Published + "/robots.txt";
        await model.ConnectCommand.ExecuteAsync(null);
        Assert.Equal("robots.txt", model.SelectedRow!.Name);
        await model.OpenRowCommand.ExecuteAsync(null);
        Assert.Equal(Published + "/robots.txt", model.Choice!.Path);
    });

    [Fact]
    public Task ChoosingAFolderOnAServerMakesATabForFolders() => ShowAsync(async (_, viewModel) =>
    {
        WriteSite();
        Dialogs.ServerItem = new ServerItem("shop", Published, true);
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Text);
        viewModel.SelectedTab.BrowseLeftServerCommand.Execute(null);
        var tab = Assert.IsType<FolderCompareViewModel>(viewModel.SelectedTab);
        Assert.Equal(("", Published), (Dialogs.ServerStart, tab.LeftPath));

        // The next search starts where the first one ended.
        tab.BrowseRightServerCommand.Execute(null);
        Assert.Equal((Published, Published), (Dialogs.ServerStart, tab.RightPath));
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Equal("6 the same", tab.SummaryText);
        AssertNoErrors();
    });

    [Fact]
    public Task AMergeGoesToAServer() => ShowAsync(async (_, viewModel) =>
    {
        _server.Files.Write("/data/notes.txt", "one\ntwo\nthree\nfour\n");
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Merge);
        var tab = (MergeViewModel)viewModel.SelectedTab;
        tab.LeftPath = Write("left/notes.txt", "ONE\ntwo\nthree\nfour\n");
        tab.RightPath = Write("right/notes.txt", "one\ntwo\nthree\nFOUR\n");
        Dialogs.ServerItem = new ServerItem("notes.txt", _server.Address + "/data/notes.txt", false);
        tab.BrowseBaseServerCommand.Execute(null);
        await tab.CompareCommand.ExecuteAsync(null);
        await WpfFixture.WaitUntilAsync(() => tab.HasSession && !tab.IsBusy);
        Dialogs.ServerItem = new ServerItem("", _server.Address + "/data", true);
        tab.BrowseOutputServerCommand.Execute(null);
        Assert.Equal(_server.Address + "/data/notes.txt", tab.OutputPath);

        // There is a file with this name, so the user has to agree.
        Dialogs.Confirms = false;
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.Equal(["Replace it with the merged file?"], Dialogs.Questions);
        Assert.StartsWith("one\n", _server.Files.Read("/data")["notes.txt"].Text);
        Dialogs.Confirms = true;
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.Equal("ONE\ntwo\nthree\nFOUR\n", _server.Files.Read("/data")["notes.txt"].Text);
        AssertNoErrors();
    });

    [Fact]
    public Task NotSigningInIsNotAnError() => ShowAsync(async (_, viewModel) =>
    {
        WriteSite();
        _user.Login = _ => null;
        viewModel.Open(Site, Published);
        var tab = viewModel.SelectedTab!;
        await WpfFixture.WaitUntilAsync(() => _user.Requests.Count > 0 && !tab.IsBusy);
        Assert.Equal((tab, false), (viewModel.SelectedTab, tab.HasSession));
        AssertNoErrors();
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task QuestionsAreEasyToUnderstand(string theme) => RunAsync(async () =>
    {
        var login = new ServerLogin("me", "", @"C:\Users\me\.ssh\id_ed25519", IsRemembered: true);
        const string key = "SHA256:hEYDZtCD8JyG7FvU1ZMIzuI6g8pWd+gGMcrG9jhD2Lk";
        Window[] windows =
        [
            new SignInWindow { DataContext = new SignInViewModel(new SignInRequest("server.example.com", login, ServerProtocol.Sftp, "The passphrase of the key is wrong."), true) },
            new SignInWindow { DataContext = new SignInViewModel(new SignInRequest("fileserver", new ServerLogin("", ""), null, null), true) },
            new ServerIdentityWindow { DataContext = new ServerIdentityViewModel(new ServerIdentity("server.example.com", "ssh-ed25519", key, true)) },
            new ServerQuestionWindow(new ServerQuestion("server.example.com", "Two-step verification", "Code from your phone:", false)),
            new SignInWindow { DataContext = new SignInViewModel(new SignInRequest("ftp.example.com", new ServerLogin("", ""), ServerProtocol.Ftp, null), true) },
            new SignInWindow { DataContext = new SignInViewModel(new SignInRequest("s3.example.com", new ServerLogin("", ""), ServerProtocol.S3, null), true) },
            new ServerIdentityWindow { DataContext = new ServerIdentityViewModel(new ServerIdentity("nas.example.com", "SHA-256", string.Join(':', Enumerable.Range(0, 32).Select(i => $"{i * 7:X2}")), false)
                { Certificate = "The server made its certificate itself." }) },
        ];
        string[] names = ["key", "share", "changed", "question", "ftp", "s3", "certificate"];
        for (int i = 0; i < windows.Length; i++)
        {
            var window = windows[i];
            window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
            window.Show();
            try
            {
                await WpfFixture.SettleAsync();
                WpfFixture.Capture(window, $"server-{names[i]}-{theme}");
            }
            finally
            {
                window.Close();
            }
        }

        var model = (SignInViewModel)windows[0].DataContext;
        Assert.True(model.UsesKey && model.IsRemembered && model.CanSignIn);
        Assert.Equal(login with { Password = "secret" }, model.CreateLogin("secret"));
        model.UsesKey = false;
        Assert.Equal(("Password", ""), (model.PasswordLabel, model.CreateLogin("secret").KeyFile));
        Assert.False(((SignInViewModel)windows[1].DataContext).CanSignIn);
    });

    [Fact]
    public void WindowsKeepsPasswords()
    {
        var passwords = new WindowsPasswords("ICompare test:");
        const string server = "sftp://me@test.invalid";
        Assert.Null(passwords.Read(server));
        try
        {
            passwords.Write(server, "me", "pässwörd ✓");
            Assert.Equal("pässwörd ✓", passwords.Read(server));
            passwords.Write(server, "me", "another");
            Assert.Equal("another", passwords.Read(server));
        }
        finally
        {
            passwords.Delete(server);
        }

        Assert.Null(passwords.Read(server));
        passwords.Delete(server);
    }
}
