using System.Runtime.InteropServices;

namespace ICompare.App.Integration;

/// <summary>One line of a <see cref="ShellMenu"/>.</summary>
/// <param name="Text">Empty for a line between two groups.</param>
/// <param name="Shortcut">The keys that Windows shows after the text.</param>
/// <param name="Submenu">Zero if choosing it does something.</param>
public sealed record ShellMenuItem(string Text, string Shortcut, bool IsEnabled, bool IsChecked, int Command, nint Submenu, int Position);

/// <summary>
/// The menu that Explorer shows for files and folders, with everything that other programs have added to it.
/// It belongs to the thread that opened it.
/// </summary>
public sealed class ShellMenu : IDisposable
{
    // Commands count from here, because Windows uses zero for "nothing".
    private const int FirstCommand = 1;
    private const int LastCommand = 0x7FFF;
    private const int MaxTextLength = 512;

    private static readonly Guid MenuOfItems = new("3981e225-f559-11d3-8e3a-00c04f6837d5");

    // Windows hands out only this one. The newer one, which can fill submenus, is another view of the same object.
    private static readonly Guid FirstMenuInterface = new("000214e4-0000-0000-c000-000000000046");

    private readonly IContextMenu2 _menu;
    private readonly nint _handle = CreatePopupMenu();

    private ShellMenu(IContextMenu2 menu) => _menu = menu;

    /// <summary>Returns null if Windows has no menu for these items together, for example because one does not exist any more.</summary>
    public static ShellMenu? Open(IReadOnlyList<string> paths)
    {
        nint[] items = new nint[paths.Count];
        try
        {
            for (int i = 0; i < items.Length; i++)
            {
                if (SHParseDisplayName(paths[i], 0, out items[i], 0, out _) < 0) return null;
            }

            if (items.Length == 0 || SHCreateShellItemArrayFromIDLists(items.Length, items, out var array) < 0) return null;
            if (array!.BindToHandler(0, MenuOfItems, FirstMenuInterface, out object? found) < 0 || found is not IContextMenu2 menu) return null;
            var result = new ShellMenu(menu);
            if (menu.QueryContextMenu(result._handle, 0, FirstCommand, LastCommand, FillsSubmenus) >= 0) return result;
            result.Dispose();
            return null;
        }
        finally
        {
            foreach (nint item in items) Marshal.FreeCoTaskMem(item);
        }
    }

    /// <param name="parent">The line whose submenu is wanted, or null for the menu itself.</param>
    public IReadOnlyList<ShellMenuItem> Read(ShellMenuItem? parent = null)
    {
        nint menu = parent?.Submenu ?? _handle;

        // Programs fill their submenus only when somebody wants to see them.
        if (parent is not null) _menu.HandleMenuMsg(SubmenuOpens, menu, parent.Position);
        var result = new List<ShellMenuItem>();
        nint buffer = Marshal.AllocCoTaskMem((MaxTextLength + 1) * sizeof(char));
        try
        {
            int count = GetMenuItemCount(menu);
            for (int i = 0; i < count; i++)
            {
                Marshal.WriteInt16(buffer, 0);
                var info = new MenuItemInfo { Size = Marshal.SizeOf<MenuItemInfo>(), Wanted = WantsEverything, Text = buffer, TextLength = MaxTextLength };
                if (!GetMenuItemInfoW(menu, i, true, ref info)) continue;
                bool isSeparator = (info.Type & Separator) != 0;
                string[] text = isSeparator ? [""] : Marshal.PtrToStringUni(buffer)!.Split('\t', 2);

                // Without a text, only the program that added a line could draw it.
                if (!isSeparator && text[0].Trim().Length == 0) continue;
                if (isSeparator && (result.Count == 0 || result[^1].Text.Length == 0)) continue;
                result.Add(new ShellMenuItem(
                    text[0], text.Length > 1 ? text[1] : "", (info.State & Disabled) == 0, (info.State & Checked) != 0, info.Id, info.Submenu, i));
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(buffer);
        }

        if (result.Count > 0 && result[^1].Text.Length == 0) result.RemoveAt(result.Count - 1);
        return result;
    }

    /// <summary>Does what a line says. Windows itself tells the user if something goes wrong.</summary>
    /// <param name="window">The handle of the window that messages belong to.</param>
    public void Invoke(ShellMenuItem item, nint window)
    {
        nint command = item.Command - FirstCommand;
        var info = new Invocation { Size = Marshal.SizeOf<Invocation>(), Mask = HasUnicode, Window = window, Command = command, UnicodeCommand = command, Show = ShowsNormally };
        _menu.InvokeCommand(ref info);
    }

    public void Dispose()
    {
        DestroyMenu(_handle);
        Marshal.FinalReleaseComObject(_menu);
    }

    private const int FillsSubmenus = 0x1000;
    private const int SubmenuOpens = 0x117;
    private const int WantsEverything = 0x1 | 0x2 | 0x4 | 0x40 | 0x100;
    private const int Separator = 0x800;
    private const int Disabled = 0x3;
    private const int Checked = 0x8;
    private const int HasUnicode = 0x4000;
    private const int ShowsNormally = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct MenuItemInfo
    {
        public int Size;
        public int Wanted;
        public int Type;
        public int State;
        public int Id;
        public nint Submenu;
        public nint CheckedPicture;
        public nint UncheckedPicture;
        public nint Data;
        public nint Text;
        public int TextLength;
        public nint Picture;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Invocation
    {
        public int Size;
        public int Mask;
        public nint Window;
        public nint Command;
        public nint Parameters;
        public nint Folder;
        public int Show;
        public int Shortcut;
        public nint Icon;
        public nint Title;
        public nint UnicodeCommand;
        public nint UnicodeParameters;
        public nint UnicodeFolder;
        public nint UnicodeTitle;
        public int X;
        public int Y;
    }

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig]
        int BindToHandler(nint context, in Guid handler, in Guid type, [MarshalAs(UnmanagedType.IUnknown)] out object? result);
    }

    [ComImport, Guid("000214f4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2
    {
        [PreserveSig]
        int QueryContextMenu(nint menu, int position, int firstCommand, int lastCommand, int flags);

        [PreserveSig]
        int InvokeCommand(ref Invocation invocation);

        [PreserveSig]
        int GetCommandString(nint command, int type, nint reserved, nint text, int length);

        [PreserveSig]
        int HandleMenuMsg(int message, nint menu, nint position);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, nint context, out nint item, int wanted, out int attributes);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHCreateShellItemArrayFromIDLists(int count, nint[] items, out IShellItemArray? array);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool DestroyMenu(nint menu);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetMenuItemCount(nint menu);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetMenuItemInfoW(nint menu, int item, bool isPosition, ref MenuItemInfo info);
}
