using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using ICompare.Core.Servers;

namespace ICompare.App.Integration;

/// <summary>
/// Keeps passwords in the Credential Manager of Windows, which encrypts them for the current user. They can be seen and
/// removed in the Control Panel, under "Windows credentials".
/// </summary>
/// <param name="prefix">The start of every name there, which tests replace.</param>
public sealed class WindowsPasswords(string prefix = "ICompare:") : IPasswordStore
{
    private const int Generic = 1;
    private const int ThisComputer = 2;
    private const int NotFound = 1168;

    public string? Read(string server)
    {
        if (!CredReadW(prefix + server, Generic, 0, out nint found)) return null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(found)!;
            return credential.Password == 0 ? "" : Marshal.PtrToStringUni(credential.Password, credential.PasswordSize / sizeof(char));
        }
        finally
        {
            CredFree(found);
        }
    }

    public void Write(string server, string user, string password)
    {
        nint copy = Marshal.StringToHGlobalUni(password);
        try
        {
            var credential = new Credential
            {
                Type = Generic, Target = prefix + server, Persistence = ThisComputer, User = user, Password = copy, PasswordSize = password.Length * sizeof(char),
            };
            if (!CredWriteW(credential, 0)) throw new IOException(new Win32Exception().Message);
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(copy);
        }
    }

    /// <exception cref="IOException">The password is still there.</exception>
    public void Delete(string server)
    {
        if (CredDeleteW(prefix + server, Generic, 0)) return;
        var error = new Win32Exception();
        if (error.NativeErrorCode != NotFound) throw new IOException(error.Message);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private sealed class Credential
    {
        public int Flags;
        public int Type;
        public string? Target;
        public string? Comment;
        public long LastWritten;
        public int PasswordSize;
        public nint Password;
        public int Persistence;
        public int AttributeCount;
        public nint Attributes;
        public string? Alias;
        public string? User;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string target, int type, int flags, out nint credential);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(Credential credential, int flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string target, int type, int flags);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(nint buffer);
}
