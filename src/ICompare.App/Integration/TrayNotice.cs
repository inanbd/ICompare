using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace ICompare.App.Integration;

/// <summary>A message of Windows with a symbol next to the clock, for as long as the message matters.</summary>
internal sealed class TrayNotice : IDisposable
{
    private const int Add = 0, Delete = 2;
    private const int HasMessage = 1, HasIcon = 2, HasTip = 4, HasInfo = 0x10;
    private const int WarningInfo = 2;

    /// <summary>The number of our own message, and what it can be about.</summary>
    private const int Callback = 0x8001, LeftButtonUp = 0x202, RightButtonUp = 0x205, InfoClicked = 0x405;

    private readonly HwndSource _window;
    private readonly Data _data;

    /// <param name="title">Windows shows up to 63 characters.</param>
    /// <param name="text">Windows shows up to 255 characters.</param>
    public TrayNotice(string title, string text)
    {
        // The symbol needs a window that gets its messages, but nobody has to see it.
        _window = new HwndSource(new HwndSourceParameters("ICompare", 0, 0) { WindowStyle = 0 });
        _window.AddHook(OnMessage);
        ExtractIconEx(Environment.ProcessPath!, 0, out _, out nint icon, 1);
        _data = new Data
        {
            Size = Marshal.SizeOf<Data>(),
            Window = _window.Handle,
            Id = 1,
            Flags = HasMessage | HasIcon | HasTip | HasInfo,
            Message = Callback,
            Icon = icon,
            Tip = Shorten($"ICompare: {title}", 127),
            Info = Shorten(text, 255),
            InfoTitle = Shorten(title, 63),
            InfoFlags = WarningInfo,
        };
        Shell_NotifyIcon(Add, in _data);
    }

    public event EventHandler? Clicked;

    public void Dispose()
    {
        Shell_NotifyIcon(Delete, in _data);
        if (_data.Icon != 0) DestroyIcon(_data.Icon);
        _window.Dispose();
    }

    private static string Shorten(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    private nint OnMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == Callback && (int)lParam is LeftButtonUp or RightButtonUp or InfoClicked) Clicked?.Invoke(this, EventArgs.Empty);
        return 0;
    }

    /// <summary>What Windows calls NOTIFYICONDATAW.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Data
    {
        public int Size;
        public nint Window;
        public int Id;
        public int Flags;
        public int Message;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;
        public int State;
        public int StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Info;
        public int Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string InfoTitle;
        public int InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(int message, in Data data);

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ExtractIconEx(string file, int index, out nint large, out nint small, int count);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);
}
