using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ICompare.Core.Servers;

/// <summary>
/// Reads a file on an FTP server from start to end. As long as nobody reads, others can have the connection. Then the
/// rest of the file is asked for later.
/// </summary>
internal sealed partial class FtpReadStream(FtpConnection connection, string path, CancellationToken cancellationToken) : Stream
{
    /// <summary>How much to read before the connection can go to somebody else. Starting again takes a while.</summary>
    private const int MinTurn = 4 * 1024 * 1024;

    private const int BufferSize = 64 * 1024;

    private static readonly TimeSpan MaxRest = TimeSpan.FromMilliseconds(20);

    // Held while something is read, and while somebody else takes the connection away.
    private readonly object _gate = new();
    private FtpSession? _session;
    private Stream? _data;
    private Stream? _buffered;
    private long _length;
    private long _position;
    private long _received;
    private long _turnStart;
    private bool _isAtEnd;
    private bool _isDisposed;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    /// <summary>The length if the server has told it, or what is known to be there.</summary>
    public override long Length => Math.Max(_length, _received);

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    /// <summary>When something was read the last time.</summary>
    public long LastUsed { get; private set; } = Stopwatch.GetTimestamp();

    /// <summary>True if others can have the connection now.</summary>
    public bool CanPause => Stopwatch.GetElapsedTime(LastUsed) > MaxRest || _received - _turnStart >= MinTurn;

    public bool IsFrom(FtpConnection other) => other == connection;

    /// <summary>
    /// Gives the connection back for now, unless somebody is reading. Before that, it reads what will probably be wanted
    /// next. Otherwise two files that are read in turns would need the connection again and again.
    /// </summary>
    /// <param name="cancellationToken">From the one who wants to have the connection.</param>
    public void TryPause(CancellationToken cancellationToken)
    {
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if (_session is not null && !_isAtEnd) ReadAhead(cancellationToken);
            Release();
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    /// <summary>Puts what was read already at the start again.</summary>
    public void PutBack(byte[] start)
    {
        lock (_gate)
        {
            // Somebody else may have had the connection in the meantime. Then more was read ahead, which comes after this.
            var all = new MemoryStream();
            all.Write(start);
            _buffered?.CopyTo(all);
            all.Position = 0;
            (_buffered, _position) = (all, 0);
        }
    }

    /// <summary>Gets the rest of the file, so that the connection is not needed any more.</summary>
    public void ReadToEnd()
    {
        if (_isAtEnd) return;
        var rest = new FileStream(
            Path.Combine(Path.GetTempPath(), $"icompare-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1024 * 1024, FileOptions.DeleteOnClose);
        try
        {
            long start = _position;
            CopyTo(rest);
            rest.Position = 0;
            _buffered = rest;
            _position = start;
        }
        catch
        {
            rest.Dispose();
            throw;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_buffered is not null)
            {
                int available = _buffered.Read(buffer);
                _position += available;
                if (available > 0) return available;
                _buffered.Dispose();
                _buffered = null;
            }

            int count = _isAtEnd ? 0 : ReadFromServer(buffer);
            _position += count;
            return count;
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!disposing || _isDisposed) return;
        _isDisposed = true;
        _buffered?.Dispose();
        lock (_gate) Release();
    }

    private int ReadFromServer(Span<byte> buffer)
    {
        try
        {
            if (_session is null) Start();
            int count;
            using (cancellationToken.Register(_session!.Abort)) count = _data!.Read(buffer);
            LastUsed = Stopwatch.GetTimestamp();
            _received += count;
            if (count > 0) return count;

            // The end of the connection is the end of the file only if the server says so.
            _isAtEnd = true;
            _session.Finish();
            Release();
            return 0;
        }
        catch (Exception e)
        {
            _isAtEnd = true;
            if (e is not FtpException) _session?.Abort();
            Release();
            cancellationToken.ThrowIfCancellationRequested();
            throw e is FtpException ? connection.Explain(e, path)
                : e is IOException && _received == 0 ? e
                : new IOException($"The connection to {connection.Address.DisplayName} was lost while '{path}' was being read.", e);
        }
    }

    private void ReadAhead(CancellationToken other)
    {
        var ahead = new MemoryStream();
        _buffered?.CopyTo(ahead);
        byte[] buffer = new byte[BufferSize];
        try
        {
            while (_received - _turnStart < MinTurn && !other.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                int count = _data!.Read(buffer);
                if (count == 0)
                {
                    _session!.Finish();
                    _isAtEnd = true;
                    break;
                }

                ahead.Write(buffer, 0, count);
                _received += count;
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // Whoever reads the file next will try it again from here, and hear about the problem.
            _session!.Abort();
        }

        ahead.Position = 0;
        _buffered = ahead;
    }

    private void Start()
    {
        while (true)
        {
            _session = connection.Rent(cancellationToken);
            _turnStart = _received;
            LastUsed = Stopwatch.GetTimestamp();
            connection.Register(this, true);
            try
            {
                using (cancellationToken.Register(_session.Abort)) _data = StartAt(_session, _received);
                break;
            }
            catch (IOException e) when (e is not FtpException && _session is { IsBroken: true, WasIdle: true } && !cancellationToken.IsCancellationRequested)
            {
                // The server has closed the connection since it was used the last time.
                Release();
            }
        }

        // Most servers say: Opening connection for file.txt (1234 bytes).
        if (_received == 0 && Size().Match(_session.LastReply.Text) is { Success: true } match) _ = long.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out _length);
    }

    private Stream StartAt(FtpSession session, long offset)
    {
        string command = $"RETR {path}";
        try
        {
            return session.StartDownload(command, offset);
        }
        catch (FtpException e) when (offset > 0 && e.Reply.IsUnknown)
        {
            // This server can only start from the beginning.
            var data = session.StartDownload(command);
            byte[] buffer = new byte[BufferSize];
            while (offset > 0)
            {
                int count = data.Read(buffer, 0, (int)Math.Min(buffer.Length, offset));
                if (count == 0) throw new IOException("The file became shorter while it was being read.");
                offset -= count;
            }

            return data;
        }
    }

    private void Release()
    {
        if (_session is not { } session) return;
        _session = null;
        if (!_isAtEnd && !session.IsBroken) session.Abandon();
        _data = null;
        connection.Register(this, false);
        connection.Return(session);
    }

    [GeneratedRegex(@"\((\d+) bytes\)", RegexOptions.IgnoreCase)]
    private static partial Regex Size();
}
