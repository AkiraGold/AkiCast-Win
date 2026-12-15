using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.System;

namespace AkiCastWin;

/// <summary>Borderless tray popup; dismissal hides, never quits.</summary>
public sealed partial class MainWindow : Window
{
    private bool _toolStyled;

    public MainWindow()
    {
        InitializeComponent();

        AppLog.Write("mw ctor: after init");
        AppWindow.SetIcon("Assets/AppIcon.ico");
        AppWindow.Resize(new Windows.Graphics.SizeInt32(470, 780));

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
            presenter.SetBorderAndTitleBar(false, false);
        }
        AppLog.Write("mw ctor: after presenter");
        ApplyToolWindowStyle();

        ((App)Application.Current).EnsurePoller();
        RootFrame.Navigate(typeof(MainPage));
        AppLog.Write("mw ctor: after navigate");
        Activated += (_, _) =>
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
            }
            ApplyToolWindowStyle();
            if (_toolStyled) return;
            _toolStyled = true;
            AppLog.Write("mw: borderless+toolwindow applied on first activation");
        };
        RootFrame.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape)
            {
                ((App)Application.Current).HidePopup();
            }
        };
    }

    internal void ApplyPopupChrome()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
        }
        ApplyToolWindowStyle();
    }

    internal void ApplyToolWindowStyle()
    {
        var hwnd = FindOwnWindow();
        if (hwnd == IntPtr.Zero) return;
        long exStyle = GetWindowLongPtr(hwnd, -20); // GWL_EXSTYLE
        SetWindowLongPtr(hwnd, -20, (IntPtr)(exStyle | 0x80)); // WS_EX_TOOLWINDOW: no taskbar/Alt-Tab entry
        long style = GetWindowLongPtr(hwnd, -16); // GWL_STYLE
        SetWindowLongPtr(hwnd, -16, (IntPtr)(style & ~0x00CF0000L));
        uint borderColor = 0xFFFFFFFE; // DWM_COLOR_NONE
        int hr = DwmSetWindowAttribute(hwnd, 34, ref borderColor, sizeof(uint)); // DWMWA_BORDER_COLOR
        AppLog.Write($"dwm border hr=0x{hr:X8} styleBefore=0x{style:X}");
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0020); // FRAMECHANGED|NOMOVE|NOSIZE|NOZORDER
        var margins = new WinMargins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        int hrFrame = DwmExtendFrameIntoClientArea(hwnd, ref margins);
        AppLog.Write($"dwm extend frame hr=0x{hrFrame:X8}");
    }

    internal double MeasureContentHeight()
    {
        return (RootFrame.Content as MainPage)?.MeasurePopupHeight() ?? 400;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinMargins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, uint attribute, ref uint pvAttribute, uint cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref WinMargins margins);

    internal static IntPtr FindOwnWindow()
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == (uint)Environment.ProcessId)
            {
                var cls = new StringBuilder(256);
                GetClassName(h, cls, 256);
                if (cls.ToString() == "WinUIDesktopWin32WindowClass")
                {
                    found = h;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern long GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern long SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
