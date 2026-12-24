using System.ComponentModel;
using System.IO;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.App.Integration;
using ICompare.Core.Updates;

namespace ICompare.App.ViewModels;

public enum UpdateStep
{
    None,

    /// <summary>There is a new version, and the user can take it.</summary>
    Offered,
    Downloading,

    /// <summary>The download is all right, and the program is about to be replaced.</summary>
    Starting,
}

/// <summary>Tells about a new version once a day, and replaces the program if the user wants it.</summary>
public sealed partial class UpdateViewModel(IDialogs dialogs, ReleaseSource source, UpdateCheck check, IInstallation installation) : ObservableObject
{
    /// <summary>How often to look if a day has gone by, because the program can run for weeks.</summary>
    private static readonly TimeSpan Rhythm = TimeSpan.FromHours(1);

    private CancellationTokenSource? _downloading;

    /// <summary>The version of the running program.</summary>
    public static Version RunningVersion { get; } = Assembly.GetExecutingAssembly().GetName().Version is { } version ? new Version(version.Major, version.Minor, version.Build) : new Version(0, 0, 0);

    /// <summary>Lets the user save changes. Returns false if the user wants to stay.</summary>
    public Func<Task<bool>>? ConfirmClosing { get; set; }

    /// <summary>Raised when the program must end, so that the new version can start.</summary>
    public event EventHandler? Closing;

    /// <summary>The new version, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    public partial Release? Release { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsVisible), nameof(IsOffered), nameof(IsDownloading), nameof(IsStarting))]
    [NotifyCanExecuteChangedFor(nameof(UpdateCommand), nameof(CheckNowCommand))]
    public partial UpdateStep Step { get; private set; }

    [ObservableProperty]
    public partial double Progress { get; private set; }

    /// <summary>What went wrong, or empty.</summary>
    [ObservableProperty]
    public partial string Problem { get; private set; } = "";

    /// <summary>What the last search brought, for the settings.</summary>
    [ObservableProperty]
    public partial string Answer { get; private set; } = "";

    public bool IsVisible => Step != UpdateStep.None;

    public bool IsOffered => Step == UpdateStep.Offered;

    public bool IsDownloading => Step == UpdateStep.Downloading;

    public bool IsStarting => Step == UpdateStep.Starting;

    public string Title => Step switch
    {
        UpdateStep.Offered when check.IsPublished => $"ICompare {Release?.Version} is available. You have {check.Current}.",
        UpdateStep.Offered => $"ICompare {Release?.Version} is available.",
        UpdateStep.Downloading => $"Downloading ICompare {Release?.Version}…",
        UpdateStep.Starting => $"Starting ICompare {Release?.Version}…",
        _ => "",
    };

    public string VersionText => check.IsPublished ? $"This is ICompare {check.Current}." : "This copy of ICompare was built for a test, so it only looks for new versions when you ask.";

    /// <summary>True to ask GitHub once a day.</summary>
    public bool IsEnabled
    {
        get => check.IsEnabled;
        set
        {
            try
            {
                check.SetEnabled(value);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                dialogs.ShowError(e.Message);
            }

            OnPropertyChanged();
        }
    }

    /// <summary>Looks for a new version now, and then once a day for as long as the program runs.</summary>
    public async void Watch(CancellationToken cancellationToken)
    {
        using var clock = new PeriodicTimer(Rhythm);
        try
        {
            do await FindAsync(cancellationToken);
            while (await clock.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
        }
    }

    /// <summary>Shows a new version if a day has gone by, or if it was not taken the last time.</summary>
    internal async Task FindAsync(CancellationToken cancellationToken = default)
    {
        if (Step != UpdateStep.None) return;
        try
        {
            Offer(await check.FindAsync(cancellationToken));
        }
        catch (IOException)
        {
            // Without a connection nobody misses it. It tries again in an hour.
        }
    }

    [RelayCommand(CanExecute = nameof(CanCheckNow))]
    private async Task CheckNowAsync()
    {
        Answer = "Looking for a new version…";
        try
        {
            var release = await check.AskAsync();
            Offer(release);
            Answer = release is null ? "You have the latest version." : $"ICompare {release.Version} is available. Close this window to see what is new.";
        }
        catch (IOException e)
        {
            Answer = e.Message;
        }
    }

    private bool CanCheckNow() => Step is UpdateStep.None or UpdateStep.Offered;

    private void Offer(Release? release)
    {
        if (release is null || installation.GetFile(release) is null) return;
        (Release, Problem, Step) = (release, "", UpdateStep.Offered);
    }

    [RelayCommand(CanExecute = nameof(IsOffered))]
    private async Task UpdateAsync()
    {
        using var downloading = _downloading = new CancellationTokenSource();
        (Step, Progress, Problem) = (UpdateStep.Downloading, 0, "");
        string? file = null;
        try
        {
            file = installation.CreateTarget();
            await source.DownloadAsync(installation.GetFile(Release!)!, file, new Progress<double>(value => Progress = value), downloading.Token);
            if (ConfirmClosing is null || await ConfirmClosing())
            {
                Step = UpdateStep.Starting;
                if (await installation.StartAsync(file))
                {
                    Closing?.Invoke(this, EventArgs.Empty);
                    return;
                }

                Problem = "The new version was not installed.";
            }
        }
        catch (OperationCanceledException)
        {
            // The user has stopped it.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            Problem = e.Message;
        }
        finally
        {
            _downloading = null;
        }

        Delete(file);
        Step = UpdateStep.Offered;
    }

    private static void Delete(string? file)
    {
        try
        {
            if (file is not null) File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // It is only a waste of space.
        }
    }

    [RelayCommand]
    private void Cancel() => _downloading?.Cancel();

    /// <summary>Does not mention the new version again before tomorrow.</summary>
    [RelayCommand]
    private void Postpone()
    {
        check.Postpone();
        Step = UpdateStep.None;
    }

    [RelayCommand]
    private void OpenPage() => dialogs.OpenPage(Release!.Page);
}
