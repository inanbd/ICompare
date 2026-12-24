namespace ICompare.Core.Servers;

/// <summary>A file on its way from or to a server, so that the user can see that something happens.</summary>
public sealed class Transfer : IDisposable
{
    private static readonly List<Transfer> Active = [];

    private readonly string _verb;
    private readonly string _name;
    private readonly long _size;
    private long _done;

    private Transfer(string verb, string name, long size) => (_verb, _name, _size) = (verb, name, size);

    /// <summary>What is going on at the moment, for people, and which part of it is done. Null if there is nothing.</summary>
    public static (string Text, double Fraction)? Current
    {
        get
        {
            lock (Active)
            {
                if (Active.Count == 0) return null;
                var transfer = Active[0];
                long done = Interlocked.Read(ref transfer._done);
                return ($"{transfer._verb} {transfer._name}, {FormatSize(done)} of {FormatSize(transfer._size)}…", transfer._size == 0 ? 0 : Math.Min(1, (double)done / transfer._size));
            }
        }
    }

    public void Dispose()
    {
        lock (Active) Active.Remove(this);
    }

    internal static Transfer StartDownload(string path, long size) => Start("Downloading", path, size);

    internal static Transfer StartUpload(string path, long size) => Start("Uploading", path, size);

    /// <summary>Counts bytes that have arrived.</summary>
    internal void Add(long bytes) => Interlocked.Add(ref _done, bytes);

    private static Transfer Start(string verb, string path, long size)
    {
        var transfer = new Transfer(verb, path[(path.LastIndexOf('/') + 1)..], size);
        lock (Active) Active.Add(transfer);
        return transfer;
    }

    private static string FormatSize(long bytes) => $"{bytes / (1024.0 * 1024):N1} MB";
}
