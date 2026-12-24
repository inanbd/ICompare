using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using ICompare.Core.Updates;
using Microsoft.Win32;

namespace ICompare.App.Integration;

/// <summary>Puts a new version in the place of the running one.</summary>
public interface IInstallation
{
    /// <summary>The file of a release that suits this copy of the program, or null.</summary>
    ReleaseFile? GetFile(Release release);

    /// <summary>Where to save that file.</summary>
    /// <exception cref="IOException">The program cannot be replaced.</exception>
    string CreateTarget();

    /// <summary>
    /// Starts the update. If this returns true, the program must end now, and the new version starts afterwards.
    /// If the user did not allow it, nothing has changed.
    /// </summary>
    Task<bool> StartAsync(string file);
}

/// <summary>How this copy of the program came to the computer: with the installer, or as a file that somebody has saved.</summary>
/// <param name="program">The full path of the running program.</param>
/// <param name="programs">The registry key where Windows lists installed programs, which tests replace.</param>
public sealed class Installation(string program, string programs = @"Software\Microsoft\Windows\CurrentVersion\Uninstall") : IInstallation
{
    /// <summary>The name that the installer has for ICompare. It is the "AppId" in installer/ICompare.iss.</summary>
    private const string Id = "{6E3C1C0B-6B0F-4D53-9E0C-2B8A3F5B7D41}_is1";
    private const string DownloadFolder = "ICompare-update-";

    private static readonly TimeSpan PollingTime = TimeSpan.FromMilliseconds(100);

    /// <summary>The program to start after this one has ended, or null.</summary>
    public string? Successor { get; private set; }

    public bool IsInstalled => IsListed(Registry.CurrentUser) || IsForAllUsers;

    private bool IsForAllUsers => IsListed(Registry.LocalMachine);

    public ReleaseFile? GetFile(Release release) => IsInstalled ? release.Installer : release.Portable;

    public string CreateTarget()
    {
        if (IsInstalled) return Path.Combine(Directory.CreateTempSubdirectory(DownloadFolder).FullName, ReleaseSource.InstallerName);
        try
        {
            return ProgramFile.CreateReplacement(program);
        }
        catch (UnauthorizedAccessException e)
        {
            throw new IOException($"ICompare is not allowed to change files in '{Path.GetDirectoryName(program)}'. Download the new version from GitHub instead.", e);
        }
    }

    public async Task<bool> StartAsync(string file)
    {
        if (!IsInstalled)
        {
            ProgramFile.Replace(program, file);
            Successor = program;
            return true;
        }

        // The installer says when it is ready, and then waits for this program to end. Before that, Windows may ask
        // for an administrator, and the user can still refuse.
        string signal = $"ICompare-update-{Guid.NewGuid():N}";
        using var isReady = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, signal, out _, CreateSharedAccess());
        string users = IsForAllUsers ? "/ALLUSERS" : "/CURRENTUSER";
        var start = new ProcessStartInfo(file, $"/SILENT /NORESTART {users} /ready={signal} /program={Environment.ProcessId}") { UseShellExecute = true };
        using var installer = Process.Start(start) ?? throw new IOException("The installer did not start.");
        while (!isReady.WaitOne(0))
        {
            if (installer.HasExited) return false;
            await Task.Delay(PollingTime);
        }

        return true;
    }

    // The administrator that Windows asks for can be another user.
    private static EventWaitHandleSecurity CreateSharedAccess()
    {
        var security = new EventWaitHandleSecurity();
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        security.AddAccessRule(new EventWaitHandleAccessRule(everyone, EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize, AccessControlType.Allow));
        security.AddAccessRule(new EventWaitHandleAccessRule(WindowsIdentity.GetCurrent().User!, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        return security;
    }

    /// <summary>Deletes what earlier updates have left, in the background.</summary>
    public void CleanUp() => Task.Run(async () =>
    {
        // The program that was replaced has only just ended.
        for (int i = 0; i < 10 && !ProgramFile.CleanUp(program); i++) await Task.Delay(TimeSpan.FromSeconds(1));
        foreach (var folder in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(DownloadFolder + "*"))
        {
            // Another window may be downloading into a new one.
            if (DateTime.UtcNow - folder.CreationTimeUtc < TimeSpan.FromHours(1)) continue;
            try
            {
                folder.Delete(recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The next start tries again.
            }
        }
    });

    private bool IsListed(RegistryKey root)
    {
        using var key = root.OpenSubKey($@"{programs}\{Id}");
        return key?.GetValue("InstallLocation") is string folder
            && string.Equals(Path.TrimEndingDirectorySeparator(folder), Path.GetDirectoryName(program), StringComparison.OrdinalIgnoreCase);
    }
}
