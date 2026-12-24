using System.IO;
using System.Windows;
using ICompare.Core.Settings;

namespace ICompare.App.Integration;

/// <summary>The theme of all windows. The choice is remembered.</summary>
public sealed class Appearance(SettingsFile file)
{
    public Theme Theme { get; private set; } = file.Read().Theme;

    /// <summary>Shows the theme that was chosen before.</summary>
    public void Apply()
    {
        Application.Current.ThemeMode = Theme switch
        {
            Theme.Light => ThemeMode.Light,
            Theme.Dark => ThemeMode.Dark,
            _ => ThemeMode.System,
        };
    }

    /// <summary>Changes the theme at once.</summary>
    /// <exception cref="IOException">It cannot be remembered.</exception>
    /// <exception cref="UnauthorizedAccessException">It cannot be remembered.</exception>
    public void Choose(Theme theme)
    {
        Theme = theme;
        Apply();
        file.Change(settings => settings with { Theme = theme });
    }
}
