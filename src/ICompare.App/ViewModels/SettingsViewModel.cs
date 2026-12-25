using System.IO;
using System.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.App.Integration;
using ICompare.Core.Integration;
using ICompare.Core.Servers;
using ICompare.Core.Settings;
using ICompare.Core.Syntax;

namespace ICompare.App.ViewModels;

/// <summary>Changes the theme, looks for new versions, and turns the connections to Explorer and Git on and off. Every change takes effect at once.</summary>
public sealed partial class SettingsViewModel(IDialogs dialogs, Appearance appearance, ExplorerMenu explorer, GitTool git, SettingsFile settings, UpdateViewModel update) : ObservableObject
{
    // True while the properties are set to what is really the case, and not by the user.
    private bool _isShowing;
    private bool _isChangingGit;

    [ObservableProperty]
    public partial Theme Theme { get; set; } = appearance.Theme;

    public UpdateViewModel Update => update;

    public CredentialsViewModel Credentials { get; } = new(dialogs, ServerPool.Book);

    /// <summary>True to ask how to compare the contents of selected files.</summary>
    [ObservableProperty]
    public partial bool AsksHowToCompare { get; set; } = settings.Read().Contents.IsAsked;

    /// <summary>True to show code in colour.</summary>
    [ObservableProperty]
    public partial bool ColoursCode { get; set; } = settings.Read().ColoursCode;

    /// <summary>True to look for mistakes in open files.</summary>
    [ObservableProperty]
    public partial bool FindsProblems { get; set; } = settings.Read().FindsProblems;

    /// <summary>A few lines that have something in every colour.</summary>
    public static string CodeExample =>
        """
        #nullable enable
        /// Adds up all prices.
        [Pure]
        public decimal GetTotal(Order order)
        {
            var rate = order.Country == "DE" ? 0.19m : 0; // Taxes
            return order.Items.Sum(item => item.Price) * (1 + rate);
        }
        """.ReplaceLineEndings("\n");

    /// <summary>The names of all languages that can be shown in colour, and what their files are called. No line may end inside of a name.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> CodeLanguages { get; } =
        [.. Languages.All.OrderBy(language => language.Name, StringComparer.OrdinalIgnoreCase).Select(language => KeyValuePair.Create(language.Name, string.Join("  ", language.Endings).Replace("++", "+\u2060+")))];

    [ObservableProperty]
    public partial bool IsInExplorer { get; set; }

    [ObservableProperty]
    public partial string ExplorerText { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsGitTool { get; set; }

    /// <summary>False if Git is missing or its settings cannot be read.</summary>
    [ObservableProperty]
    public partial bool CanUseGit { get; private set; }

    [ObservableProperty]
    public partial string GitText { get; private set; } = "";

    /// <summary>Finds out what is turned on now.</summary>
    public async Task LoadAsync()
    {
        ShowExplorer();
        await ShowGitAsync();
    }

    partial void OnThemeChanged(Theme value)
    {
        try
        {
            appearance.Choose(value);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            dialogs.ShowError($"The theme will not be remembered. {e.Message}");
        }
    }

    partial void OnAsksHowToCompareChanged(bool value) => Change(all => all with { Contents = all.Contents with { IsAsked = value } });

    partial void OnColoursCodeChanged(bool value) => Change(all => all with { ColoursCode = value });

    partial void OnFindsProblemsChanged(bool value) => Change(all => all with { FindsProblems = value });

    private void Change(Func<UserSettings, UserSettings> change)
    {
        try
        {
            settings.Change(change);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            dialogs.ShowError($"The setting will not be remembered. {e.Message}");
        }
    }

    partial void OnIsInExplorerChanged(bool value)
    {
        if (_isShowing) return;
        try
        {
            if (value) explorer.Enable();
            else explorer.Disable();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            dialogs.ShowError(e.Message);
        }

        ShowExplorer();
    }

    partial void OnIsGitToolChanged(bool value)
    {
        if (!_isShowing && !_isChangingGit) ChangeGit();
    }

    private async void ChangeGit()
    {
        _isChangingGit = true;
        try
        {
            // The user can click again while Git is at work.
            bool isWanted;
            do
            {
                isWanted = IsGitTool;
                await (isWanted ? git.EnableAsync() : git.DisableAsync());
            }
            while (isWanted != IsGitTool);
        }
        catch (IOException e)
        {
            dialogs.ShowError(e.Message);
        }

        await ShowGitAsync();
        _isChangingGit = false;
    }

    private void ShowExplorer()
    {
        _isShowing = true;
        IsInExplorer = explorer.IsEnabled;
        _isShowing = false;
        ExplorerText = explorer.UsesOtherCopy
            ? "The menu starts a copy of ICompare in another folder. Turn this on to use this one."
            : "Select two files or folders and choose “Compare in ICompare”. Or choose “Select left side to compare” on one, and then “Compare with …” on another."
                + (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? " Windows 11 lists them under “Show more options”." : "");
    }

    private async Task ShowGitAsync()
    {
        GitStatus? status = null;
        string? problem = null;
        try
        {
            status = await git.GetStatusAsync();
        }
        catch (IOException e)
        {
            // The settings of Git may be damaged, and then it is better to leave them alone.
            problem = e.Message;
        }

        _isShowing = true;
        IsGitTool = status?.IsEnabled == true;
        _isShowing = false;
        CanUseGit = status?.IsInstalled == true;
        GitText = status switch
        {
            null => problem!,
            { IsInstalled: false } => "Git was not found on this computer.",
            { UsesOtherCopy: true } => "Git is set up for another version or folder of ICompare. Turn this on to use this one.",
            { IsEnabled: false, DiffTool: { } diff, MergeTool: { } merge } when diff != merge =>
                $"Git uses “{diff}” and “{merge}” now. They will be used again when you turn this off.",
            { IsEnabled: false } when (status.DiffTool ?? status.MergeTool) is { } tool => $"Git uses “{tool}” now. It will be used again when you turn this off.",
            _ => "“git difftool” shows one changed file after the other, and “git difftool -d” shows all of them in a folder comparison. "
                + "When a merge has conflicts, “git mergetool” opens each file that needs a decision.",
        };
    }
}
