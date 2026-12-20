using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.Win32;

namespace AkiCastWin;

/// <summary>Tray-resident: window on demand; lives via OnExplicitShutdown until Quit.</summary>
public partial class App : Application
{
    private TrayIcon? _tray;
    private MainWindow? _window;
    private Mutex? _mutex;
    private bool _popupVisible;
    private DateTime _autoHiddenAt = DateTime.MinValue;
    private IntPtr _winEventHook;

    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint threadId, uint eventTime);

    private static readonly WinEventDelegate WinEventProc = OnForegroundChanged;

    public Poller SharedPoller { get; private set; } = null!;

    public Poller EnsurePoller() => SharedPoller ??= new Poller();

    public App()
    {
        InitializeComponent();
    }

    internal static string Version { get; } =
        System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(App).Assembly)
            ?.InformationalVersion ?? "unknown";

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        // UAC prompt + firewall rule (UDP inbound). Must run before the single-instance mutex.
        if (FirewallAccess.HandleElevatedInstallAndEnsure())
        {
            Exit();
            return;
        }

        _mutex = new Mutex(true, @"Local\AkiCastWin.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            TrayIcon.ActivateExisting();
            Exit();
            return;
        }

        Current.DispatcherShutdownMode = Microsoft.UI.Xaml.DispatcherShutdownMode.OnExplicitShutdown;
        RegisterAutostart();
        try
        {
            _tray = new TrayIcon();
        }
        catch (Exception ex)
        {
            AppLog.Write($"tray failed: {ex.Message}");
            _tray = null;
        }
        if (_tray is null)
        {
            // Without a tray icon the window could never be reopened.
            ShowPopup();
        }
    }

    public void ShowPopup()
    {
        try
        {
            if (_window is null)
            {
                AppLog.Write("showpopup: creating window");
                _window = new MainWindow();
                _window.Closed += (_, _) => { _window = null; _popupVisible = false; };

                AppLog.Write("showpopup: window created");
                SharedPoller.PropertyChanged += OnPollerChanged;
            }
            PositionPopup();
            _window.AppWindow.Show();
            _window.Activate();
            _popupVisible = true;
            _autoHiddenAt = DateTime.MinValue;
            AppLog.Write("showpopup: shown");
            if (_winEventHook == IntPtr.Zero)
            {
                _winEventHook = SetWinEventHook(3, 3, IntPtr.Zero, WinEventProc, 0, 0, 0); // EVENT_SYSTEM_FOREGROUND
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"showpopup failed: {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
            _popupVisible = false;
            _window = null;
        }
    }

    internal IntPtr PopupHwnd() => _window is null ? IntPtr.Zero : MainWindow.FindOwnWindow();

    internal double ContentWidthDip()
    {
        if (_window is null) return 460;
        var hwnd = PopupHwnd();
        uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96;
        if (dpi == 0) dpi = 96;
        double w = _window.AppWindow.ClientSize.Width * 96.0 / dpi;
        return w > 0 ? w : 460;
    }

    private double DefaultOuterLogical()
    {
        if (_window is null) return 0;
        double measuredH = _window.MeasureContentHeight();
        var hwnd = PopupHwnd();
        uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96;
        if (dpi == 0) dpi = 96;
        double borderLogical = (_window.AppWindow.Size.Height - _window.AppWindow.ClientSize.Height) * 96.0 / dpi;
        double def = measuredH + borderLogical;
        return def;
    }

    private void PositionPopup()
    {
        if (_window is null) return;
        double defaultOuter = DefaultOuterLogical();
        int logicalH = Math.Clamp((int)Math.Ceiling(defaultOuter), 240, 4000);
        var (x, y, w, h) = TrayIcon.GetPopupPlacement(460, logicalH);
        AppLog.Write($"showpopup: placement {x},{y} {w}x{h} defaultH={defaultOuter:F0}");
        _window.AppWindow.Move(new Windows.Graphics.PointInt32(x, y));
        _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(w, h));
        _window.ApplyPopupChrome();
    }

    internal void RefitPopup() => RefitToContent();

    private void RefitToContent()
    {
        if (!_popupVisible || _window is null) return;
        double def = DefaultOuterLogical();
        var hwnd = PopupHwnd();
        uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96;
        if (dpi == 0) dpi = 96;
        double cur = _window.AppWindow.Size.Height * 96.0 / dpi;
        if (Math.Abs(cur - def) <= 1) return;
        AppLog.Write($"refit: cur={cur:F0} default={def:F0}");
        PositionPopup();
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private void OnPollerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_popupVisible || _window is null) return;
        if (e.PropertyName == nameof(Poller.IsStreaming))
        {
            _window.DispatcherQueue.TryEnqueue(() =>
            {
                if (_popupVisible) PositionPopup();
            });
        }
        else
        {
            _window.DispatcherQueue.TryEnqueue(RefitToContent);
        }
    }

    public void TogglePopup()
    {
        if (_popupVisible)
        {
            HidePopup();
            return;
        }
        if ((DateTime.UtcNow - _autoHiddenAt).TotalMilliseconds < 600)
        {
            // Tray click deactivated the popup itself; don't reopen.
            _autoHiddenAt = DateTime.MinValue;
            return;
        }
        ShowPopup();
    }

    public void HidePopup()
    {
        if (_window is null) return;
        _popupVisible = false;
        _window.AppWindow.Hide();
    }

    private static void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint threadId, uint eventTime)
    {
        var app = (App)Microsoft.UI.Xaml.Application.Current;
        if (!app._popupVisible) return;
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == MainWindow.FindOwnWindow()) return;
        app._popupVisible = false;
        app._autoHiddenAt = DateTime.UtcNow;
        app._window?.AppWindow.Hide();
        AppLog.Write("popup auto-hidden on foreground change");
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmod, WinEventDelegate lpfn, uint idProcess, uint idThread, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    public void ExitApp()
    {
        AppLog.Write("quit");
        if (_winEventHook != IntPtr.Zero)
        {
            UnhookWinEvent(_winEventHook);
            _winEventHook = IntPtr.Zero;
        }
        // Gone from the screen first: ending the stream cleanly takes a moment.
        HidePopup();
        _tray?.Dispose();
        _tray = null;
        try { SharedPoller?.Shutdown(); } catch (Exception ex) { AppLog.Write($"quit: {ex.Message}"); }
        _window?.Close();
        Exit();
    }

    private static void RegisterAutostart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            var exe = Environment.ProcessPath;
            if (key is not null && !string.IsNullOrEmpty(exe))
            {
                key.SetValue("AkiCastWin", $"\"{exe}\"");
            }
        }
        catch
        {
        }
    }
}
