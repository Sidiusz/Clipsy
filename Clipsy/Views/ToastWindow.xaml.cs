using System;
using System.Runtime.InteropServices;
using Clipsy.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace Clipsy.Views;

public sealed partial class ToastWindow : Window
{
    private static readonly Color s_green = Color.FromArgb(0xFF, 0x23, 0xA5, 0x5A);
    private static readonly Color s_red   = Color.FromArgb(0xFF, 0xF2, 0x3F, 0x42);
    private static readonly Color s_blue  = Color.FromArgb(0xFF, 0x3B, 0x82, 0xF6);
    private static readonly Color s_amber = Color.FromArgb(0xFF, 0xF0, 0xB2, 0x32);

    private const int ToastW      = 380;
    private const int MinH        = 50;
    private const int ToastGap    = 8;
    private const int ToastMargin = 16;
    private const int FadeInMs     = 220;
    private const int FadeOutMs    = 160;
    private const int RepositionMs = 180;

    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private Action? _action1;
    private Action? _action2;
    private Action? _action3;
    private bool _persistent;
    private int _dismissSeconds;
    private DispatcherTimer? _dismissTimer;
    private EventHandler<object>? _renderHandler;
    private bool _isHovered;
    private bool _isFadingOut;
    private bool _isInUse;
    private bool _isPrewarmed;
    private bool _revealPending;
    private int _targetX, _targetY, _currentX, _currentY, _w, _h, _offscreenX;

    internal bool IsInUse => _isInUse;
    internal event EventHandler? Dismissed;

    public ToastWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_hwnd));

        ConfigureWindow();
        ThemeService.Register(Content as FrameworkElement);
        Closed += OnWindowClosed;
    }

    private void OnWindowClosed(object? sender, WindowEventArgs e)
    {
        _dismissTimer?.Stop();
        _dismissTimer = null;
        StopRenderHandler();
    }

    // ── Public API ──────────────────────────────────────────────

    internal void Prewarm()
    {
        if (_isPrewarmed)
            return;

        _isPrewarmed = true;
        Cloak(true);
        _appWindow.MoveAndResize(new RectInt32(-32000, -32000, ToastW, 72));
        _appWindow.Show(false);
    }

    internal void ShowToast(ToastService.ToastOptions opts, int stackOffsetPx)
    {
        Prewarm();
        StopRenderHandler();
        _dismissTimer?.Stop();
        _dismissTimer = null;

        _action1 = opts.Action1Callback;
        _action2 = opts.Action2Callback;
        _action3 = opts.Action3Callback;
        _persistent = opts.Persistent;
        _dismissSeconds = opts.DismissSeconds;
        _isHovered = false;
        _isFadingOut = false;
        _isInUse = true;

        ApplyOptions(opts);
        CalculateSlot(stackOffsetPx);

        _currentX = _offscreenX;
        _currentY = _targetY;
        SetWindowPos(_hwnd, HWND_TOPMOST, _currentX, _currentY, _w, _h, SWP_NOACTIVATE);
        RevealWhenRendered();
        StartDismissTimer();
    }

    // New text/size needs a fresh XAML frame; uncloaking earlier shows the black surface under load.
    private void RevealWhenRendered()
    {
        StopRenderHandler();
        _revealPending = true;
        int ticks = 0;
        var start = DateTime.UtcNow;
        _renderHandler = (_, _) =>
        {
            if (++ticks < 3 && (DateTime.UtcNow - start).TotalMilliseconds < 300) return;
            StopRenderHandler();
            Cloak(false);
            AnimateTo(_targetX, _targetY, FadeInMs, EaseOutCubic);
        };
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += _renderHandler;
    }

    internal void PositionAtSlot(int stackOffsetPx)
    {
        if (!_isInUse || _isFadingOut)
            return;

        CalculateSlot(stackOffsetPx);
        if (_revealPending) return; // the reveal animates to the new slot
        AnimateTo(_targetX, _targetY, RepositionMs, EaseOutCubic);
    }

    /// <summary>This toast's height plus the gap to the one above it.</summary>
    internal int StackExtentPx { get; private set; }

    private void CalculateSlot(int stackOffsetPx)
    {
        double scale = DpiScale();
        _w = (int)(ToastW * scale);
        _h = ComputeHeightPx(scale);
        int gap = (int)(ToastGap * scale);
        int margin = (int)(ToastMargin * scale);

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(MonitorFromWindow(_hwnd, MONITOR_DEFAULTTOPRIMARY), ref mi);

        _targetX = mi.rcWork.right - _w - margin;
        _targetY = mi.rcWork.bottom - _h - margin - stackOffsetPx;
        StackExtentPx = _h + gap;
        _offscreenX = mi.rcWork.right;
    }

    private int ComputeHeightPx(double scale)
    {
        try
        {
            CardBorder.Measure(new Size(ToastW, double.PositiveInfinity));
            double h = CardBorder.DesiredSize.Height;
            if (h >= MinH) return (int)Math.Ceiling(h * scale);
        }
        catch { }
        int fallback = string.IsNullOrEmpty(BodyText.Text)
            ? 56
            : (BodyText.Text.Length > 60 ? 92 : 72);
        return (int)(fallback * scale);
    }

    // ── Animation (animates the WINDOW position via Win32) ──────

    private void BeginFadeOut()
    {
        if (_isFadingOut || !_isInUse)
            return;

        _isFadingOut = true;
        _dismissTimer?.Stop();
        _dismissTimer = null;
        AnimateTo(_offscreenX, _currentY, FadeOutMs, EaseInQuad, Recycle);
    }

    private void Recycle()
    {
        StopRenderHandler();
        Cloak(true);
        _isInUse = false;
        _isFadingOut = false;
        SetWindowDisplayAffinity(_hwnd, WDA_NONE);
        _action1 = null;
        _action2 = null;
        _action3 = null;
        _persistent = false;
        _dismissSeconds = 0;
        SetWindowPos(_hwnd, IntPtr.Zero, -32000, -32000, _w, _h, SWP_NOACTIVATE | SWP_NOZORDER);
        Dismissed?.Invoke(this, EventArgs.Empty);
    }

    private void AnimateTo(
        int toX,
        int toY,
        int durationMs,
        Func<double, double> easing,
        Action? onComplete = null)
    {
        StopRenderHandler();

        int fromX = _currentX;
        int fromY = _currentY;
        var startTime = DateTime.UtcNow;
        // Z-order is set once on show; re-asserting HWND_TOPMOST every frame fights fullscreen apps.
        const int flags = SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOSENDCHANGING | SWP_ASYNCWINDOWPOS;

        _renderHandler = (_, _) =>
        {
            double elapsed = (DateTime.UtcNow - startTime).TotalMilliseconds;
            double t = Math.Min(elapsed / durationMs, 1.0);
            double eased = easing(t);
            _currentX = (int)Math.Round(fromX + (toX - fromX) * eased);
            _currentY = (int)Math.Round(fromY + (toY - fromY) * eased);
            SetWindowPos(_hwnd, IntPtr.Zero, _currentX, _currentY, _w, _h, flags);
            if (t >= 1.0)
            {
                _currentX = toX;
                _currentY = toY;
                StopRenderHandler();
                onComplete?.Invoke();
            }
        };
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += _renderHandler;
    }

    private void StopRenderHandler()
    {
        _revealPending = false;
        if (_renderHandler != null)
        {
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= _renderHandler;
            _renderHandler = null;
        }
    }

    private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);
    private static double EaseInQuad(double t)   => t * t;

    // ── Hover pause ──────────────────────────────────────────────

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isHovered = true;
        _dismissTimer?.Stop();
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isHovered = false;
        StartDismissTimer();
    }

    // ── Setup ────────────────────────────────────────────────────

    private void ConfigureWindow()
    {
        if (_appWindow.Presenter is OverlappedPresenter op)
        {
            op.SetBorderAndTitleBar(false, false);
            op.IsResizable   = false;
            op.IsMaximizable = false;
            op.IsMinimizable = false;
            op.IsAlwaysOnTop = true;
        }
        _appWindow.IsShownInSwitchers = false;

        var style = (uint)GetWindowLong(_hwnd, GWL_STYLE);
        style &= ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU);
        style |= WS_POPUP;
        SetWindowLong(_hwnd, GWL_STYLE, unchecked((int)style));

        int exStyle = GetWindowLong(_hwnd, GWL_EXSTYLE);
        exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED;
        SetWindowLong(_hwnd, GWL_EXSTYLE, exStyle);
        SetLayeredWindowAttributes(_hwnd, 0, 255, LWA_ALPHA);

        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        int borderColor = unchecked((int)DWMWA_COLOR_NONE);
        DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
    }

    private void ApplyOptions(ToastService.ToastOptions opts)
    {
        // Kept out of Clipsy's own recordings only: any excluded window, even a hidden one,
        // makes NVIDIA's overlay refuse to record the desktop.
        SetWindowDisplayAffinity(_hwnd, RecordingController.IsBusy ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
        CardBorder.BorderBrush = ThemeService.GetBrush("ClipsyBorderBrush", CardBorder);
        BodyText.Text = string.Empty;
        BodyText.Visibility = Visibility.Collapsed;
        ResetActionButton(Action1Btn);
        ResetActionButton(Action2Btn);
        ResetActionButton(Action3Btn);

        Color accent = opts.Category switch
        {
            ToastCategory.Screenshot => s_green,
            ToastCategory.Video      => s_green,
            ToastCategory.Clipboard  => s_green,
            ToastCategory.Error      => s_red,
            ToastCategory.Update     => s_blue,
            ToastCategory.Prompt     => s_blue,
            _                        => s_amber,
        };

        AccentBar.Fill = new SolidColorBrush(accent);

        if (opts.Category == ToastCategory.Update)
            CardBorder.BorderBrush = new SolidColorBrush(s_blue);

        TitleText.Text = opts.Title;

        if (!string.IsNullOrEmpty(opts.Body))
        {
            BodyText.Text = opts.Body;
            BodyText.Visibility = Visibility.Visible;
        }

        SetupActionButton(Action1Btn, opts.Action1Icon, opts.Action1Tooltip, isPrimary: false);
        SetupActionButton(Action2Btn, opts.Action2Icon, opts.Action2Tooltip, isPrimary: opts.Action2IsPrimary);
        SetupActionButton(Action3Btn, opts.Action3Icon, opts.Action3Tooltip, isPrimary: false);
    }

    private static void ResetActionButton(Button btn)
    {
        btn.Content = null;
        btn.Style = (Style)Application.Current.Resources["ClipsyToastButton"];
        btn.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(btn, null);
    }

    private static void SetupActionButton(Button btn, string? icon, string? tooltip, bool isPrimary)
    {
        // Toast windows are pooled: an earlier primary button must not stay orange.
        btn.Style = (Style)Application.Current.Resources[isPrimary ? "ClipsyToastButtonPrimary" : "ClipsyToastButton"];
        if (string.IsNullOrEmpty(icon)) return;

        btn.Content = new FontIcon { Glyph = icon, FontSize = 13 };
        if (!string.IsNullOrEmpty(tooltip))
            ToolTipService.SetToolTip(btn, tooltip);
        btn.Visibility = Visibility.Visible;
    }

    private void StartDismissTimer()
    {
        // Persistent toasts (update prompt) stay until the user acts on them.
        if (_persistent) return;
        _dismissTimer?.Stop();
        _dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Clamp(_dismissSeconds > 0 ? _dismissSeconds : 5, 1, 30)) };
        _dismissTimer.Tick += (_, _) => Dismiss();
        _dismissTimer.Start();
    }

    private void Dismiss()
    {
        _dismissTimer?.Stop();
        if (_isHovered) return;
        BeginFadeOut();
    }

    // ── Button handlers ──────────────────────────────────────────

    private void OnAction1Click(object sender, RoutedEventArgs e)
    {
        BeginFadeOut();
        try { _action1?.Invoke(); } catch (Exception ex) { Diagnostics.Log("ToastWindow.Action1", ex); }
    }

    private void OnAction2Click(object sender, RoutedEventArgs e)
    {
        BeginFadeOut();
        try { _action2?.Invoke(); } catch (Exception ex) { Diagnostics.Log("ToastWindow.Action2", ex); }
    }

    private void OnAction3Click(object sender, RoutedEventArgs e)
    {
        BeginFadeOut();
        try { _action3?.Invoke(); } catch (Exception ex) { Diagnostics.Log("ToastWindow.Action3", ex); }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => BeginFadeOut();

    // ── Helpers ──────────────────────────────────────────────────

    private void Cloak(bool on)
    {
        int value = on ? 1 : 0;
        DwmSetWindowAttribute(_hwnd, DWMWA_CLOAK, ref value, sizeof(int));
    }

    // Toasts show on the primary monitor; while parked off-screen the window has the nearest monitor's DPI.
    private double DpiScale()
    {
        if (GetDpiForMonitor(MonitorFromWindow(_hwnd, MONITOR_DEFAULTTOPRIMARY), 0, out uint dpi, out _) != 0 || dpi == 0)
            dpi = GetDpiForWindow(_hwnd);
        if (dpi == 0) dpi = GetDpiForSystem();
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }

    // ── Win32 ────────────────────────────────────────────────────

    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private const int GWL_STYLE   = -16;
    private const int GWL_EXSTYLE = -20;

    private const uint WS_POPUP       = 0x80000000;
    private const uint WS_CAPTION     = 0x00C00000;
    private const uint WS_THICKFRAME  = 0x00040000;
    private const uint WS_MINIMIZEBOX = 0x00020000;
    private const uint WS_MAXIMIZEBOX = 0x00010000;
    private const uint WS_SYSMENU     = 0x00080000;

    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED    = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint LWA_ALPHA       = 0x00000002;

    private const int SWP_NOMOVE         = 0x0002;
    private const int SWP_NOSIZE         = 0x0001;
    private const int SWP_NOZORDER       = 0x0004;
    private const int SWP_NOACTIVATE     = 0x0010;
    private const int SWP_FRAMECHANGED   = 0x0020;
    private const int SWP_NOSENDCHANGING = 0x0400;
    private const int SWP_ASYNCWINDOWPOS = 0x4000;

    private const int DWMWA_CLOAK = 13;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;
    private const int MONITOR_DEFAULTTOPRIMARY       = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int  cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")] private static extern int    GetWindowLong(IntPtr h, int n);
    [DllImport("user32.dll")] private static extern int    SetWindowLong(IntPtr h, int n, int v);
    private const uint WDA_NONE = 0x00;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    [DllImport("user32.dll")] private static extern bool   SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    [DllImport("user32.dll")] private static extern bool   SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool   SetWindowPos(IntPtr h, IntPtr z, int x, int y, int cx, int cy, int flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, int flags);
    [DllImport("shcore.dll")] private static extern int    GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern bool   GetMonitorInfo(IntPtr hMon, ref MONITORINFO mi);
    [DllImport("user32.dll")] private static extern uint   GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern uint   GetDpiForSystem();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
}
