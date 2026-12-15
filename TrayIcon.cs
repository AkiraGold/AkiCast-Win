using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace AkiCastWin;

/// <summary>Shell_NotifyIcon tray; top-level window receives TaskbarCreated.</summary>
internal sealed class TrayIcon : IDisposable
{
    private const uint WM_USER = 0x0400;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_ENDSESSION = 0x0011;
    private const uint WM_RBUTTONUP = 0x0204;
    private const uint WM_CONTEXTMENU = 0x007B;
    private const uint WM_NULL = 0x0000;
    private const uint CallbackMessage = WM_USER + 1;

    private const uint NIM_ADD = 0;
    private const uint NIM_DELETE = 2;
    private const uint NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_GUID = 0x00000010;
    private const uint NOTIFYICON_VERSION_4 = 4;

    private const uint MF_SEPARATOR = 0x0800;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_BOTTOMALIGN = 0x0020;
    private const uint TPM_RETURNCMD = 0x0100;

    private IntPtr _hwnd;
    private IntPtr _icon;
    private bool _disposed;

    private static readonly Guid TrayGuid = new("3f7a2b8e-5c1d-4e9a-8b6f-1a2c3d4e5f60");

    private static TrayIcon? _instance;
    private static readonly uint TaskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    private static readonly WndProcDelegate Proc = WndProc;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public uint CbSize;
        public WinRect Monitor;
        public WinRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 8)]
    private struct NotifyIconData
    {
        public uint CbSize;
        public IntPtr Hwnd;
        public uint Uid;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr HIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid BalloonGuid;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NotifyIconIdentifier
    {
        public uint CbSize;
        public IntPtr Hwnd;
        public uint Uid;
        public Guid GuidItem;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint CbSize;
        public uint Style;
        public IntPtr WndProc;
        public int ClsExtra;
        public int WndExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Brush;
        public string? MenuName;
        public string ClassName;
        public IntPtr IconSm;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint msg, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WndClassEx wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName,
        uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr itemId, string? itemName);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hWnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out WinPoint point);

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier data, out WinRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref WinRect rect, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? windowName);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    public TrayIcon()
    {
        var instance = GetModuleHandle(null);
        var wc = new WndClassEx
        {
            CbSize = (uint)Marshal.SizeOf<WndClassEx>(),
            Style = 0,
            WndProc = Marshal.GetFunctionPointerForDelegate(Proc),
            Instance = instance,
            Cursor = LoadCursor(IntPtr.Zero, (IntPtr)32512), // IDC_ARROW
            MenuName = null,
            ClassName = "AkiCastWinTrayWindow"
        };
        if (RegisterClassEx(ref wc) == 0)
        {
            throw new InvalidOperationException($"RegisterClassEx failed ({Marshal.GetLastWin32Error()})");
        }

        _hwnd = CreateWindowEx(0, wc.ClassName, "AkiCast", 0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException($"CreateWindowEx failed ({Marshal.GetLastWin32Error()})");
        }
        _instance = this;

        _icon = LoadTrayIcon();
        if (!AddIcon())
        {
            throw new InvalidOperationException($"Shell_NotifyIcon(NIM_ADD) failed ({Marshal.GetLastWin32Error()})");
        }
        AppLog.Write("tray icon added");
    }

    private bool AddIcon()
    {
        var data = new NotifyIconData
        {
            CbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            Hwnd = _hwnd,
            Uid = 1,
            Flags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_GUID,
            CallbackMessage = CallbackMessage,
            HIcon = _icon,
            Tip = "AkiCast",
            BalloonGuid = TrayGuid
        };
        // NIM_ADD may fail if icon lingers (e.g. after TaskbarCreated); fall back to MODIFY.
        bool ok = Shell_NotifyIcon(NIM_ADD, ref data) || Shell_NotifyIcon(1 /* NIM_MODIFY */, ref data);
        if (ok)
        {
            data.Version = NOTIFYICON_VERSION_4;
            Shell_NotifyIcon(NIM_SETVERSION, ref data);
        }
        return ok;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _instance = null;
        if (_hwnd != IntPtr.Zero)
        {
            var data = new NotifyIconData
            {
                CbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
                Hwnd = _hwnd,
                Uid = 1,
                Flags = NIF_GUID,
                BalloonGuid = TrayGuid
            };
            Shell_NotifyIcon(NIM_DELETE, ref data);
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
    }

    internal static IntPtr FindTrayWindow() => FindWindow("AkiCastWinTrayWindow", null);

    internal static void ActivateExisting()
    {
        var hwnd = FindTrayWindow();
        if (hwnd != IntPtr.Zero)
        {
            SendMessage(hwnd, CallbackMessage, UIntPtr.Zero, (IntPtr)WM_LBUTTONDBLCLK);
        }
    }

    internal static (int X, int Y, int Width, int Height) GetPopupPlacement(int logicalWidth, int logicalHeight)
    {
        var trayRect = GetTrayRect();
        var monitor = MonitorFromRect(ref trayRect, 2); // MONITOR_DEFAULTTONEAREST
        var info = new MonitorInfo { CbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfo(monitor, ref info);
        uint dpiX = 96, dpiY = 96;
        GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out dpiX, out dpiY);
        double scale = dpiX / 96.0;
        var work = info.Work;
        int w = Math.Min((int)Math.Round(logicalWidth * scale), Math.Max(0, work.Right - work.Left));
        int h = Math.Min((int)Math.Round(logicalHeight * scale), Math.Max(0, work.Bottom - work.Top));
        int gap = (int)Math.Round(8 * scale);
        int centerX = (trayRect.Left + trayRect.Right) / 2;
        int x = Math.Clamp(centerX - w / 2, work.Left, Math.Max(work.Left, work.Right - w));
        int y;
        if (trayRect.Top >= work.Bottom - 2)
        {
            y = trayRect.Top - h - gap;
        }
        else if (trayRect.Bottom <= work.Top + 2)
        {
            y = trayRect.Bottom + gap;
        }
        else
        {
            y = trayRect.Top - h - gap;
        }
        int maxY = Math.Max(work.Top, work.Bottom - h);
        y = Math.Clamp(y, work.Top, maxY);
        return (x, y, w, h);
    }

    private static WinRect GetTrayRect()
    {
        var byHandle = new NotifyIconIdentifier
        {
            CbSize = (uint)Marshal.SizeOf<NotifyIconIdentifier>(),
            Hwnd = _instance?._hwnd ?? IntPtr.Zero,
            Uid = 1
        };
        if (Shell_NotifyIconGetRect(ref byHandle, out var rect) == 0)
        {
            return rect;
        }
        var byGuid = new NotifyIconIdentifier
        {
            CbSize = (uint)Marshal.SizeOf<NotifyIconIdentifier>(),
            GuidItem = TrayGuid
        };
        if (Shell_NotifyIconGetRect(ref byGuid, out rect) == 0)
        {
            return rect;
        }
        GetCursorPos(out var pt);
        return new WinRect { Left = pt.X, Top = pt.Y, Right = pt.X, Bottom = pt.Y };
    }

    private static IntPtr LoadTrayIcon()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(path))
        {
            var h = LoadImage(IntPtr.Zero, path, 1 /* IMAGE_ICON */, 0, 0, 0x00000010 /* LR_LOADFROMFILE */);
            if (h != IntPtr.Zero) return h;
        }
        return LoadIcon(IntPtr.Zero, (IntPtr)32512); // IDI_APPLICATION
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam)
    {
        if (msg == TaskbarCreatedMessage)
        {
            _instance?.AddIcon();
            return IntPtr.Zero;
        }
        if (msg == WM_ENDSESSION)
        {
            ((App)Application.Current).ExitApp();
            return IntPtr.Zero;
        }
        if (msg == CallbackMessage)
        {
            uint mouse = (uint)(lParam.ToInt64() & 0xFFFF);
            var app = (App)Application.Current;
            if (mouse == WM_LBUTTONUP || mouse == WM_LBUTTONDBLCLK) app.TogglePopup();
            else if (mouse == WM_RBUTTONUP || mouse == WM_CONTEXTMENU) ShowContextMenu(hWnd);
            return IntPtr.Zero;
        }
        if (msg == 0x0010) // WM_CLOSE
        {
            return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static void ShowContextMenu(IntPtr hWnd)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        AppendMenu(menu, 0, (UIntPtr)1, "Open AkiCast");
        AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);
        AppendMenu(menu, 0, (UIntPtr)2, "Quit");
        GetCursorPos(out var pt);
        SetForegroundWindow(hWnd);
        uint cmd = TrackPopupMenu(menu,
            TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN,
            pt.X, pt.Y, 0, hWnd, IntPtr.Zero);
        PostMessage(hWnd, WM_NULL, UIntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);
        var app = (App)Application.Current;
        if (cmd == 1) app.ShowPopup();
        else if (cmd == 2) app.ExitApp();
    }
}
