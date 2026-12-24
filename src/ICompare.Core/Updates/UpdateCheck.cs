using ICompare.Core.Settings;

namespace ICompare.Core.Updates;

/// <summary>Finds out once a day if there is a newer version.</summary>
/// <param name="current">The version that is running. 0.0.0 stands for one that was never published, which does not ask by itself.</param>
/// <param name="settings">Tells if the user wants it. The last answer is kept in the same folder.</param>
public sealed class UpdateCheck(ReleaseSource source, Version current, SettingsFile settings, TimeProvider? clock = null)
{
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    private readonly JsonFile<LastAnswer> _file = new(settings.GetPath("updates.json"));
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public Version Current => current;

    /// <summary>False for programs that were built for a test, and would only be replaced by an older one.</summary>
    public bool IsPublished => current != new Version(0, 0, 0);

    public bool IsEnabled => settings.Read().ChecksForUpdates;

    /// <summary>When GitHub was asked the last time, or null.</summary>
    public DateTime? LastTimeUtc => _file.Read().TimeUtc;

    /// <exception cref="IOException">The setting cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">The setting cannot be saved.</exception>
    public void SetEnabled(bool isEnabled) => settings.Change(all => all with { ChecksForUpdates = isEnabled });

    /// <summary>
    /// Returns a newer release, or null. Asks GitHub only if the last answer is a day old, and otherwise remembers it, so
    /// that a release is offered again every time the program starts.
    /// </summary>
    /// <exception cref="IOException">GitHub could not be asked. The next call tries again.</exception>
    public async Task<Release?> FindAsync(CancellationToken cancellationToken = default)
    {
        if (!IsPublished || !IsEnabled) return null;
        var last = _file.Read();
        var age = _clock.GetUtcNow().UtcDateTime - last.TimeUtc;

        // The clock of the computer may have been wrong.
        if (age is not { } known || known >= Interval || known < TimeSpan.Zero) return await AskAsync(cancellationToken).ConfigureAwait(false);
        return last.IsPostponed || last.Release is not { } release || release.Version <= current ? null : release;
    }

    /// <summary>Asks GitHub now, because the user wants to know. Returns null if there is nothing newer.</summary>
    /// <exception cref="IOException">GitHub could not be asked.</exception>
    public async Task<Release?> AskAsync(CancellationToken cancellationToken = default)
    {
        var release = await source.FindLatestAsync(cancellationToken).ConfigureAwait(false);

        // It takes GitHub some minutes to build the files after a release was published. Until then, it does not count.
        if (release is { Installer: null } or { Portable: null }) return null;
        Remember(_ => new LastAnswer { TimeUtc = _clock.GetUtcNow().UtcDateTime, Release = release });
        return release?.Version > current ? release : null;
    }

    /// <summary>Does not mention the release again before GitHub is asked the next time.</summary>
    public void Postpone() => Remember(last => last with { IsPostponed = true });

    private void Remember(Func<LastAnswer, LastAnswer> change)
    {
        try
        {
            _file.Change(change);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Then GitHub is asked once more than necessary.
        }
    }

    private sealed record LastAnswer
    {
        public DateTime? TimeUtc { get; init; }

        public Release? Release { get; init; }

        public bool IsPostponed { get; init; }
    }
}
