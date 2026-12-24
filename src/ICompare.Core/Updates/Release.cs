namespace ICompare.Core.Updates;

/// <summary>A file that belongs to a release.</summary>
/// <param name="Sha256">What the hash of its contents must be, in upper case.</param>
public sealed record ReleaseFile(Uri Address, long Size, string Sha256);

/// <summary>A published version of the program.</summary>
/// <param name="Notes">What has changed, as plain text.</param>
/// <param name="Page">Where the user can read about it and download it.</param>
/// <param name="Installer">Null if it does not exist, or not yet.</param>
/// <param name="Portable">The program as one file that runs without being installed. Null if it does not exist, or not yet.</param>
public sealed record Release(Version Version, string Notes, Uri Page, ReleaseFile? Installer, ReleaseFile? Portable);
