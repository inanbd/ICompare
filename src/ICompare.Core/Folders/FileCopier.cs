using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ICompare.Core.Folders;

/// <summary>Copies a file with its date and attributes. On Windows, a copy can be cancelled in the middle.</summary>
internal static class FileCopier
{
    private const uint FailIfExists = 1;
    private const uint Continue = 0;
    private const uint Cancel = 1;
    private const int RequestAborted = 1235;
    private const int AccessDenied = 5;

    private delegate uint ProgressRoutine(
        long size, long transferred, long streamSize, long streamTransferred, uint stream, uint reason, nint source, nint target, nint data);

    /// <param name="copied">Called with the number of bytes copied since the last call.</param>
    public static void Copy(string source, string target, Action<long> copied, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            File.Copy(source, target);
            copied(new FileInfo(target).Length);
            return;
        }

        long last = 0;
        ProgressRoutine routine = (_, transferred, _, _, _, _, _, _, _) =>
        {
            copied(transferred - last);
            last = transferred;
            return cancellationToken.IsCancellationRequested ? Cancel : Continue;
        };
        bool done = CopyFileExW(ToLongPath(source), ToLongPath(target), routine, 0, 0, FailIfExists);
        int error = Marshal.GetLastPInvokeError();
        GC.KeepAlive(routine);
        if (done) return;

        if (error == RequestAborted) throw new OperationCanceledException(cancellationToken);
        string message = $"{new Win32Exception(error).Message} ('{source}')";
        throw error == AccessDenied
            ? new UnauthorizedAccessException(message)
            : new IOException(message, unchecked((int)0x80070000) | error);
    }

    /// <summary>Windows limits paths to 260 characters unless they start like this. .NET's own methods do the same.</summary>
    private static string ToLongPath(string path) =>
        path.Length < 260 || path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
        : @"\\?\" + path;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileExW(string source, string target, ProgressRoutine routine, nint data, nint cancel, uint flags);
}
