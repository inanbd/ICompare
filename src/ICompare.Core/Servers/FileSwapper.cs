using System.Buffers.Binary;
using System.Text;
using Tmds.Ssh;

namespace ICompare.Core.Servers;

/// <summary>
/// Replaces a file on a server with another one in a single step, so that there is never a moment without it. SFTP itself
/// cannot do that, but most servers offer it as an extension. The library does not know it, so this speaks SFTP itself.
/// </summary>
internal sealed class FileSwapper : IDisposable
{
    private const string Extension = "posix-rename@openssh.com";
    private const int MaxMessage = 256 * 1024;
    private const byte Init = 1;
    private const byte Version = 2;
    private const byte Status = 101;
    private const byte Extended = 200;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly RemoteProcess _channel;
    private readonly SemaphoreSlim _gate = new(1);
    private uint _lastId;

    private FileSwapper(RemoteProcess channel) => _channel = channel;

    /// <summary>Returns null if the server does not offer this.</summary>
    public static async Task<FileSwapper?> OpenAsync(SshClient client, CancellationToken cancellationToken)
    {
        FileSwapper? swapper = null;
        try
        {
            swapper = new FileSwapper(await client.ExecuteSubsystemAsync("sftp", cancellationToken).ConfigureAwait(false));
            await swapper.SendAsync([Init, 0, 0, 0, 3], cancellationToken).ConfigureAwait(false);
            byte[] answer = await swapper.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (answer[0] == Version && ReadStrings(answer.AsSpan(5)).Where((_, i) => i % 2 == 0).Contains(Extension)) return swapper;
        }
        catch (Exception e) when (e is SshException or IOException && !client.Disconnected.IsCancellationRequested)
        {
            // Some servers allow only one channel at a time.
        }
        catch
        {
            swapper?.Dispose();
            throw;
        }

        swapper?.Dispose();
        return null;
    }

    /// <returns>What went wrong, or <see cref="SftpError.None"/>.</returns>
    public async Task<SftpError> SwapAsync(string from, string to)
    {
        // Must not be interrupted, because then nobody would know which file is there.
        using var timeout = new CancellationTokenSource(Timeout);
        await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            using var message = new MemoryStream();
            message.WriteByte(Extended);
            Write(message, ++_lastId);
            foreach (string text in new[] { Extension, from, to })
            {
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                Write(message, (uint)bytes.Length);
                message.Write(bytes);
            }

            await SendAsync(message.ToArray(), timeout.Token).ConfigureAwait(false);
            byte[] answer = await ReceiveAsync(timeout.Token).ConfigureAwait(false);
            if (answer.Length < 9 || answer[0] != Status || BinaryPrimitives.ReadUInt32BigEndian(answer.AsSpan(1)) != _lastId) throw new IOException("The server sent an unexpected answer.");
            return (SftpError)BinaryPrimitives.ReadInt32BigEndian(answer.AsSpan(5));
        }
        catch (OperationCanceledException e)
        {
            throw new IOException("The server does not answer.", e);
        }
        finally
        {
            _gate.Release();
        }

        static void Write(MemoryStream message, uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            message.Write(bytes);
        }
    }

    public void Dispose() => _channel.Dispose();

    private static List<string> ReadStrings(ReadOnlySpan<byte> bytes)
    {
        var strings = new List<string>();
        while (bytes.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(bytes) is var length && length <= bytes.Length - 4)
        {
            strings.Add(Encoding.UTF8.GetString(bytes.Slice(4, (int)length)));
            bytes = bytes[(4 + (int)length)..];
        }

        return strings;
    }

    /// <summary>Every message starts with its length.</summary>
    private ValueTask SendAsync(byte[] message, CancellationToken cancellationToken)
    {
        byte[] packet = new byte[4 + message.Length];
        BinaryPrimitives.WriteInt32BigEndian(packet, message.Length);
        message.CopyTo(packet, 4);
        return _channel.WriteAsync(packet, cancellationToken);
    }

    private async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        byte[] length = await ReadAsync(4).ConfigureAwait(false);
        int count = BinaryPrimitives.ReadInt32BigEndian(length);
        return count is >= 5 and <= MaxMessage ? await ReadAsync(count).ConfigureAwait(false) : throw new IOException("The server sent an unexpected answer.");

        async Task<byte[]> ReadAsync(int size)
        {
            byte[] bytes = new byte[size];
            byte[] ignored = new byte[1024];
            for (int done = 0; done < size;)
            {
                var (isError, read) = await _channel.ReadAsync(bytes.AsMemory(done), ignored, cancellationToken).ConfigureAwait(false);
                if (read == 0 && !isError) throw new IOException("The server closed the connection.");
                if (!isError) done += read;
            }

            return bytes;
        }
    }
}
