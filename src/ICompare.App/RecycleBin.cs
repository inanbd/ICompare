using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using ICompare.Core.Folders;
using ICompare.Core.Servers;

namespace ICompare.App;

/// <summary>The Recycle Bin of Windows.</summary>
internal sealed class RecycleBin : IRecycleBin
{
    private const uint Delete = 3;
    private const ushort Silent = 0x4;
    private const ushort NoConfirmation = 0x10;
    private const ushort AllowUndo = 0x40;
    private const ushort NoErrorDialogs = 0x400;
    private const ushort WarnBeforeDestroying = 0x4000;

    /// <summary>Servers, network drives and most USB sticks have no Recycle Bin.</summary>
    public bool IsAvailable(string folder)
    {
        if (ServerPath.Is(folder)) return false;
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).DriveType == DriveType.Fixed;
        }
        catch (ArgumentException)
        {
            return false; // A network path without a drive letter.
        }
    }

    public void Recycle(IReadOnlyList<string> paths)
    {
        if (!Environment.Is64BitProcess) throw new IOException("Deleting works only in the 64-bit version of ICompare.");

        // The shell needs a thread like this, and the caller works on one of the thread pool.
        var thread = new Thread(() =>
        {
            foreach (var group in paths.GroupBy(IsAvailable)) Recycle(group, group.Key);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    public IReadOnlyList<PlanProblem> Restore(IReadOnlyCollection<RecycledItem> items)
    {
        // Every drive has its own bin, with a folder for each user.
        using var user = WindowsIdentity.GetCurrent();
        return [.. items.GroupBy(item => Path.GetPathRoot(item.Path)!, StringComparer.OrdinalIgnoreCase)
            .SelectMany(drive => RecycledFiles.Restore(Path.Join(drive.Key, "$Recycle.Bin", user.User!.Value), [.. drive]))];
    }

    private static void Recycle(IEnumerable<string> paths, bool hasRecycleBin)
    {
        // Even on a drive with a Recycle Bin, a file can be too large for it. Then Windows asks.
        ushort flags = Silent | NoConfirmation | AllowUndo | NoErrorDialogs;
        if (hasRecycleBin) flags |= WarnBeforeDestroying;

        // Each path ends with a zero, and the list with another one.
        nint list = Marshal.StringToHGlobalUni(string.Join('\0', paths) + '\0');
        try
        {
            var operation = new FileOperation { Function = Delete, From = list, Flags = flags };

            // The result is not needed, because the caller checks which files are gone.
            _ = SHFileOperationW(ref operation);
        }
        finally
        {
            Marshal.FreeHGlobal(list);
        }
    }

    // 32-bit Windows packs the fields differently.
    [StructLayout(LayoutKind.Sequential)]
    private struct FileOperation
    {
        public nint Window;
        public uint Function;
        public nint From;
        public nint To;
        public ushort Flags;
        public int AnyAborted;
        public nint NameMappings;
        public nint ProgressTitle;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHFileOperationW(ref FileOperation operation);
}
