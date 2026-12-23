using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ICompare.Core.Integration;
using Microsoft.Win32.SafeHandles;

namespace ICompare.App.Integration;

/// <summary>
/// Lets one window receive the comparisons that Explorer starts, so that they open there as tabs instead of
/// in a window each. Only programs of the same user can connect.
/// </summary>
internal sealed class WindowChannel : IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The first window can take a while to appear on a slow computer.</summary>
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReceiveTimeout = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _closing = new();
    private readonly NamedPipeServerStream _pipe;

    private WindowChannel(NamedPipeServerStream pipe) => _pipe = pipe;

    /// <summary>One channel for each time a user is signed in.</summary>
    public static string DefaultName
    {
        get
        {
            using var user = WindowsIdentity.GetCurrent();
            using var process = Process.GetCurrentProcess();
            return $"ICompare-{user.User}-{process.SessionId}";
        }
    }

    /// <summary>Makes this program the one that receives comparisons. Returns null if another one already does.</summary>
    public static WindowChannel? TryOpen(string name)
    {
        try
        {
            return new WindowChannel(new NamedPipeServerStream(
                name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Hands a comparison to the program that receives them. Returns false if it is missing or busy.</summary>
    /// <exception cref="UnauthorizedAccessException">That program runs as administrator and this one does not, or the other way round.</exception>
    public static async Task<bool> TrySendAsync(string name, StartRequest request)
    {
        using var timeout = new CancellationTokenSource(SendTimeout);
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(ConnectTimeout, timeout.Token).ConfigureAwait(false);

            // Only the program that the user has just started may come to the front, so it passes that on.
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint receiver)) AllowSetForegroundWindow(receiver);

            await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n"), timeout.Token).ConfigureAwait(false);
            return await pipe.ReadAsync(new byte[1], timeout.Token).ConfigureAwait(false) == 1;
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Receives comparisons until the channel is closed. Handles each one on the calling thread.</summary>
    public async Task ReceiveAsync(Action<StartRequest> handle)
    {
        while (!_closing.IsCancellationRequested)
        {
            try
            {
                await _pipe.WaitForConnectionAsync(_closing.Token);
                await ReceiveOneAsync(handle);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or ObjectDisposedException)
            {
                // The sender gave up, and opens a window of its own.
            }

            try
            {
                _pipe.Disconnect();
            }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                // It was not connected.
            }
        }
    }

    private async Task ReceiveOneAsync(Action<StartRequest> handle)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        timeout.CancelAfter(ReceiveTimeout);
        using var reader = new StreamReader(_pipe, Encoding.UTF8, leaveOpen: true);
        if (await reader.ReadLineAsync(timeout.Token) is not { } line || JsonSerializer.Deserialize<StartRequest>(line) is not { } request) return;
        handle(request);
        await _pipe.WriteAsync(new byte[1], timeout.Token);

        // Disconnecting before the sender has read the answer would throw it away, so wait until it hangs up.
        await reader.ReadLineAsync(timeout.Token);
    }

    public void Dispose()
    {
        _closing.Cancel();
        _pipe.Dispose();
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
