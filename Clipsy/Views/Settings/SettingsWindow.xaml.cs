using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Clipsy.Localization;
using Clipsy.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using System.Runtime.InteropServices;
using WinRT.Interop;

namespace Clipsy.Views.Settings;

public sealed partial class SettingsWindow : Window
{
    // Pool-of-one: a warmed hidden spare plus the visible window. Showing a
    // freshly-warmed window is flash-free; reusing one after hide is not.
    private static SettingsWindow? _spare;
    private static SettingsWindow? _open;

    private readonly IntPtr _hwnd;
    private AppWindow? _appWindow;
    private AppSettings _draft;
    private AppSettings _initial = new();
    private AppSettings? _loadedSettings;
    private readonly ObservableCollection<HotkeyRow> _hotkeyRows = new();
    private readonly HashSet<string> _dirty = new();
    private Button? _listeningButton;
    private string? _listeningKey;
    private bool _setupDone;
    // True until Load() applies the initial draft, so handlers firing during
    // InitializeComponent don't MarkChanged() before the tree is populated.
    private bool _loading = true;
    private bool _allowClose;
    private bool _closePromptActive;
    private bool _windowClosed;

    // Tessdata language management
    private readonly HashSet<string> _tessSelectedCodes = new();
    private readonly Dictionary<string, CancellationTokenSource> _tessDownloadCts = new();
    private readonly Dictionary<string, CancellationTokenSource> _ppOcrDownloadCts = new();

    // FFmpeg download
    private CancellationTokenSource? _ffmpegCts;

    // Autostart lives in the registry, not AppSettings; tracked separately.
    private bool _initialAutostart;

    // The slider range depends on resolution, so a stored bitrate outside it (set via CLI)
    // is kept until the user actually moves the slider.
    private bool _bitrateTouched;

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _notifyTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _revealFallback;
    private bool _revealed = true;
    private int _revealFrames;

    // Sidebar tip rotation: a shuffled queue of tip keys cycled on a timer with
    // a fade swap. Not tied to the active tab — purely ambient.
    private static readonly string[] _tipKeys =
    {
        "TipDoubleClick",
        "TipShiftAngle",
        "TipModifierEyedropper",
        "TipRightClick",
        "TipRightErase",
        "TipSelectAll",
        "TipSelectMonitor",
        "TipOcrEngine",
        "TipTranslate",
        "TipCopySaveKeys",
        "TipClearDrawings",
        "TipMicToggle",
        "TipSilentSave",
        "TipGifSize",
        "TipFfmpeg",
    };
    private static readonly Random _tipRng = new();
    private readonly List<int> _tipOrder = new();
    private int _tipPos = -1;
    private int _currentTipKeyIndex;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _tipTimer;

    private static readonly Dictionary<string, string> _paramToCategory = new()
    {
        ["lang"] = "general",
        ["theme"] = "general",
        ["ocr"] = "ocr",
        ["ss-folder"] = "general",
        ["vid-folder"] = "general",
        ["remember"] = "general",
        ["autostart"] = "general",
        ["ss-format"] = "capture",
        ["jpg-q"] = "capture",
        ["ss-cursor"] = "capture",
        ["modern-capture"] = "capture",
        ["dyn-islands"] = "capture",
        ["eyedropper-mod"] = "capture",
        ["eyedropper-copy"] = "capture",
        ["after-save"] = "general",
        ["update-int"] = "general",
        ["auto-dl"] = "general",
        ["notif"] = "notifications",
        ["notif-duration"] = "notifications",
        ["translate-svc"]  = "ocr",
        ["translate-from"] = "ocr",
        ["translate-to"]   = "ocr",
        ["codec"] = "video",
        ["resolution"] = "video",
        ["framerate"] = "video",
        ["vid-cursor"] = "video",
        ["direct-nvenc"] = "video",
        ["input-display"] = "debug",
        ["debug-unlocked"] = "debug",
        ["bitrate"] = "video",
        ["vid-format"] = "video",
        ["mic-enabled"] = "video",
        ["window-audio"] = "video",
        ["mic-device"] = "video",
        ["gif-color"] = "gif",
        ["gif-fps"] = "gif",
        ["gif-dither"] = "gif",
        // hk-* dynamic, mapped to hotkeys category
    };

    public SettingsWindow()
    {
        InitializeComponent();
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
                _debugPresses = 0;
        };
        ThemeService.Register(Content as FrameworkElement);
        _hwnd = WindowNative.GetWindowHandle(this);
        if (!SetWindowSubclass(_hwnd, SizeHook, 1, 0))
            Diagnostics.Log("SettingsWindow: could not install minimum size handler");
        _draft = SettingsService.Instance.Settings.Clone();
        HotkeyList.ItemsSource = _hotkeyRows;
        PresetToggles();
        ConnectInputPreview();

        try
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
        }
        catch (Exception ex)
        {
            Diagnostics.Log("SettingsWindow.SetTitleBar", ex);
        }

        // Tool-window so the off-screen warm render never flashes a taskbar button.
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_hwnd));
        _appWindow.Closing += OnAppWindowClosing;
        try
        {
            int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
            SetWindowLong(_hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW);
        }
        catch { }

        Closed += (_, _) =>
        {
            _windowClosed = true;
            StopInputPreview();
            _appWindow.Closing -= OnAppWindowClosing;
            _tipTimer?.Stop();
            _notifyTimer?.Stop();
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRevealFrame;
            _revealFallback?.Stop();
            foreach (var cts in _tessDownloadCts.Values) cts.Cancel();
            _tessDownloadCts.Clear();
            foreach (var cts in _ppOcrDownloadCts.Values) cts.Cancel();
            _ppOcrDownloadCts.Clear();
            _ffmpegCts?.Cancel();
            SettingsService.Instance.SettingsChanged -= OnGlobalSettingsChanged;
            UpdateManager.StateChanged -= RenderUpdateStatus;
            if (_open == this) _open = null;
            if (_spare == this) _spare = null;
        };

        UpdateManager.StateChanged += RenderUpdateStatus;
        RenderUpdateStatus();

        // Keep the warmed-but-hidden spare's strings/colors in sync with changes
        // from the open window, else reopening flashes the stale language/theme.
        SettingsService.Instance.SettingsChanged += OnGlobalSettingsChanged;

        // Re-apply nav CheckStates once the tree is live (initial pass runs while
        // most radios are still null and before the theme is applied).
        if (Content is FrameworkElement rootFe)
        {
            rootFe.Loaded += (_, _) =>
            {
                SnapNavVisuals();
                if (_combosHooked) return;
                _combosHooked = true;
                foreach (var combo in FindDescendants<ComboBox>(rootFe))
                    combo.DropDownClosed += OnComboDropDownClosed;
            };
        }
    }

    private bool _combosHooked;

    // A focused closed ComboBox changes its value on mouse wheel; drop focus so the wheel scrolls the page.
    private void OnComboDropDownClosed(object? sender, object e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            foreach (var nav in NavList.Children)
                if (nav is RadioButton { IsChecked: true } rb) { rb.Focus(FocusState.Programmatic); return; }
        });
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in FindDescendants<T>(child)) yield return nested;
        }
    }

    // Re-localize + re-tint a hidden/open window when settings change elsewhere.
    // Guarded on _setupDone so the spare isn't touched before its tree is built.
    private void OnGlobalSettingsChanged()
    {
        if (!_setupDone) return;
        try
        {
            if (_displayLanguage != Strings.Lang) ApplyLocalization();
            RefreshNavIcons();
            ApplyTitleBarColors();
        }
        catch (Exception ex) { Diagnostics.Log("SettingsWindow.OnGlobalSettingsChanged", ex); }
    }

    // One-time heavy init: title bar theming, content Load, nav. Runs during
    // warm-up so the window is fully built before it's ever shown.
    private void SetupOnce()
    {
        if (_setupDone) return;
        _setupDone = true;
        try
        {
            _appWindow!.Title = Strings.Get("TraySettings");
            _appWindow.Resize(new SizeInt32(WinW, WinH));
            ApplyTitleBarColors();

            Load();
            ApplyLocalization();
            ThemeService.ApplyTo(Content as FrameworkElement);
            VersionLabel.Text = Strings.Get("VersionPrefix") + GetVersion();
            BuildDateLabel.Text = GetBuildDate();
            foreach (var rb in NavList.Children.OfType<RadioButton>())
                if (rb.IsChecked == true) { OnNavChecked(rb, new RoutedEventArgs()); break; }
        }
        catch (Exception ex) { Diagnostics.Show("SettingsWindow.SetupOnce", ex); }
    }

    private void ApplyTitleBarColors()
    {
        try
        {
            var tb = _appWindow!.TitleBar;
            bool light = ThemeService.ResolveTheme(SettingsService.Instance.Settings.Theme) == ElementTheme.Light;
            static Windows.UI.Color C(uint rgb) => Windows.UI.Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            var transparent = Windows.UI.Color.FromArgb(0, 0, 0, 0);
            tb.ButtonBackgroundColor = transparent;
            tb.ButtonInactiveBackgroundColor = transparent;
            tb.ButtonForegroundColor = light ? C(0x4A4D55) : C(0xB5BAC1);
            tb.ButtonInactiveForegroundColor = light ? C(0x9A9EA6) : C(0x80848E);
            tb.ButtonHoverBackgroundColor = light ? C(0xE3E5E8) : C(0x35373C);
            tb.ButtonHoverForegroundColor = light ? C(0x111214) : C(0xF2F3F5);
            tb.ButtonPressedBackgroundColor = light ? C(0xD6D8DC) : C(0x404249);
            tb.ButtonPressedForegroundColor = light ? C(0x111214) : C(0xF2F3F5);
        }
        catch (Exception ex) { Diagnostics.Log("SettingsWindow.ThemeTitleBar", ex); }
    }

    // Composite the XAML once off-screen without activating (Show(false)) so the
    // swapchain is warm and the later Reveal appears instantly, no black frame.
    private void Warm()
    {
        SetupOnce();
        try
        {
            _appWindow!.MoveAndResize(new RectInt32(OffScreen, OffScreen, WinW, WinH));
            _appWindow.Show(false);
        }
        catch (Exception ex) { Diagnostics.Log("SettingsWindow.Warm", ex); }
    }

    // Bring this already-warm window on-screen, centered, focused.
    private void Reveal()
    {
        ArmReveal();
        try
        {
            // SaveState can change values without a SettingsChanged notification.
            var live = SettingsService.Instance.Settings;
            if (_loadedSettings?.HasSameValues(live) != true || _initialAutostart != AutostartService.IsEnabled())
            {
                _draft = live.Clone();
                Load();
            }
            // Promote tool-window → app window so it shows in taskbar/Alt+Tab.
            // The taskbar button re-evaluates only while hidden, so toggle around it.
            try
            {
                _appWindow?.Hide();
                int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
                ex = (ex & ~WS_EX_TOOLWINDOW) | WS_EX_APPWINDOW;
                SetWindowLong(_hwnd, GWL_EXSTYLE, ex);
            }
            catch (Exception ex) { Diagnostics.Log("SettingsWindow.Reveal promote", ex); }
            PlaceOnCursorMonitor();
            Activate();
            SetForegroundWindow(_hwnd);
            StartTipRotation();
            MaybeShowChangelogAfterUpdate();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, MaybeShowOcrOffer);
        }
        catch (Exception ex)
        {
            CompleteReveal();
            Diagnostics.Show("SettingsWindow.Reveal", ex);
        }
    }

    private void ArmReveal()
    {
        _revealed = false;
        _revealFrames = 0;
        SetCloak(true);
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRevealFrame;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnRevealFrame;
        _revealFallback?.Stop();
        _revealFallback = DispatcherQueue.CreateTimer();
        _revealFallback.Interval = TimeSpan.FromMilliseconds(450);
        _revealFallback.IsRepeating = false;
        _revealFallback.Tick += (_, _) => CompleteReveal();
        _revealFallback.Start();
    }

    private void OnRevealFrame(object? sender, object e)
    {
        if (_revealed) return;
        if (++_revealFrames >= 2) CompleteReveal();
    }

    private void CompleteReveal()
    {
        if (_revealed) return;
        _revealed = true;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRevealFrame;
        _revealFallback?.Stop();
        SetCloak(false);
        // Keep a live spare while this XAML window closes. Building it synchronously
        // inside ShowOrActivate would block both the first paint and the first click.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Prewarm);
    }

    private void SetCloak(bool on)
    {
        try
        {
            int value = on ? 1 : 0;
            DwmSetWindowAttribute(_hwnd, DWMWA_CLOAK, ref value, sizeof(int));
        }
        catch { }
    }

    // Sizes are DIPs; move onto the target monitor first so the window adopts its DPI, then size.
    private void PlaceOnCursorMonitor()
    {
        if (_appWindow == null) return;
        GetCursorPos(out var pt);
        var work = DisplayArea.GetFromPoint(new PointInt32(pt.X, pt.Y), DisplayAreaFallback.Primary).WorkArea;
        _appWindow.Move(new PointInt32(work.X + 16, work.Y + 16));
        double scale = Math.Max(1.0, GetDpiForWindow(_hwnd) / 96.0);
        int w = Math.Min((int)Math.Round(WinW * scale), work.Width);
        int h = Math.Min((int)Math.Round(WinH * scale), work.Height);
        _appWindow.MoveAndResize(new RectInt32(work.X + (work.Width - w) / 2, work.Y + (work.Height - h) / 2, w, h));
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);

    private const int OffScreen = -32000;
    private const int WinW = 940, WinH = 640;
    private const int MinWinW = 900, MinWinH = 600;

    private delegate nint SubclassProc(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nint data);
    private static readonly SubclassProc SizeHook = LimitWindowSize;
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public POINT MonitorStart, MonitorEnd, WorkStart, WorkEnd; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo { public POINT Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack; }

    private static unsafe nint LimitWindowSize(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nint data)
    {
        if (message == 0x0082) RemoveWindowSubclass(hwnd, SizeHook, id); // WM_NCDESTROY
        var result = DefSubclassProc(hwnd, message, wParam, lParam);
        if (message != 0x0024 || lParam == 0) return result; // WM_GETMINMAXINFO

        double scale = Math.Max(1, GetDpiForWindow(hwnd) / 96d);
        int width = (int)Math.Ceiling(MinWinW * scale), height = (int)Math.Ceiling(MinWinH * scale);
        var monitor = new MonitorInfo { Size = sizeof(MonitorInfo) };
        if (GetMonitorInfoW(MonitorFromWindow(hwnd, 2), ref monitor))
        {
            width = Math.Min(width, monitor.WorkEnd.X - monitor.WorkStart.X);
            height = Math.Min(height, monitor.WorkEnd.Y - monitor.WorkStart.Y);
        }
        var info = (MinMaxInfo*)lParam;
        info->MinTrack.X = Math.Max(info->MinTrack.X, width);
        info->MinTrack.Y = Math.Max(info->MinTrack.Y, height);
        return result;
    }

    // A small work area or forced snap can still leave less room than the minimum.
    private void OnBodySizeChanged(object sender, SizeChangedEventArgs e)
    {
        SettingsBody.Width = Math.Max(880, e.NewSize.Width);
        SettingsBody.Height = Math.Max(540, e.NewSize.Height);
    }
    private const int GWL_EXSTYLE      = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW  = 0x00040000;
    private const int DWMWA_CLOAK       = 13;
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetWindowLong(IntPtr h, int n);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowLong(IntPtr h, int n, int v);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // Warm a spare hidden instance (off the user's critical path). Show(false)
    // doesn't steal focus, so this is safe to call any time.
    public static void Prewarm()
    {
        if (_spare != null || CaptureOverlayHost.IsShuttingDown) return;
        try { var w = new SettingsWindow(); w.Warm(); _spare = w; }
        catch (Exception ex) { Diagnostics.Show("SettingsWindow.Prewarm", ex); }
    }

    public static void ShowOrActivate()
    {
        try
        {
            // A window closed from outside must not be reused: every later open would throw.
            if (_open is { _windowClosed: true }) _open = null;
            if (_spare is { _windowClosed: true }) _spare = null;
            if (_open != null)
            {
                if (_open._appWindow?.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
                _open.Activate();
                _open.BringToFront();
                return;
            }
            if (_spare == null) Prewarm();
            _open = _spare;
            _spare = null;
            _open?.Reveal();
        }
        catch (Exception ex) { Diagnostics.Show("SettingsWindow.ShowOrActivate", ex); }
    }

    private void BringToFront() => SetForegroundWindow(_hwnd);

    /// <summary>Shows the Updates row in Settings and starts the download as if its button was pressed.</summary>
    public static void OpenUpdatesAndDownload()
    {
        ShowOrActivate();
        if (_open is not { } w) return;
        w.NavGeneral.IsChecked = true;
        // Low priority: the pane has to be laid out before it can scroll to the row.
        w.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            w.LblUpdates.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true, VerticalAlignmentRatio = 0.3 });
            UpdateManager.PrimaryAction();
        });
    }

    private static string GetVersion()
    {
        return UpdateService.CurrentVersion();
    }

    // Seed toggles pre-load (before they enter the visual tree) so they snap
    // without the knob-slide; Load() re-applies the same values, no animation.
    private void PresetToggles()
    {
        _initialAutostart = AutostartService.IsEnabled();
        RememberFolderSwitch.IsChecked   = _draft.RememberLastFolder;
        AutostartSwitch.IsChecked        = _initialAutostart;
        ScreenshotCursorSwitch.IsChecked = _draft.CaptureScreenshotCursor;
        PresetModernCapture();
        DynamicIslandsSwitch.IsChecked   = _draft.DynamicToolbarIslands;
        EyedropperCopyHexSwitch.IsChecked = _draft.CopyEyedropperHexToClipboard;
        VideoCursorSwitch.IsChecked      = _draft.CaptureVideoCursor;
        DirectNvencSwitch.IsChecked      = _draft.UseDirectNvenc;
        MicEnabledSwitch.IsChecked       = _draft.MicrophoneEnabled;
        WindowAudioSwitch.IsChecked      = _draft.WindowAudio == "app";
        GifDitherSwitch.IsChecked        = _draft.GifDither;
        NotifyMasterSwitch.IsChecked     = _draft.NotificationsEnabled;
        NotifyScreenshotSwitch.IsChecked = _draft.NotifyScreenshotSaved;
        NotifyVideoSwitch.IsChecked      = _draft.NotifyVideoSaved;
        NotifyClipboardSwitch.IsChecked  = _draft.NotifyClipboard;
        NotifyErrorsSwitch.IsChecked     = _draft.NotifyErrors;
        NotifyUpdateSwitch.IsChecked     = _draft.NotifyUpdateAvailable;
        NotifyHintsSwitch.IsChecked      = _draft.NotifyHints;
        AutoDownloadSwitch.IsChecked     = _draft.AutoDownloadUpdates;
    }

    private void Load()
    {
        _loading = true;
        _loadedSettings = _draft.Clone();
        if (!_draft.DebugUnlocked && NavDebug.IsChecked == true) NavGeneral.IsChecked = true;
        NavDebug.Visibility = _draft.DebugUnlocked ? Visibility.Visible : Visibility.Collapsed;
        LoadInputOptions(_draft.InputDisplay);
        SelectComboByTag(LangBox, _draft.Language);
        SelectSegment(_draft.Theme, ThemeBtnAuto, ThemeBtnDark, ThemeBtnLight);
        SelectComboByTag(OcrEngineBox, _draft.OcrEngine);
        _tessSelectedCodes.Clear();
        // Every installed language is used for OCR; persisted codes merged in
        // for forward-compat with older configs.
        foreach (var c in _draft.TesseractLanguages.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            _tessSelectedCodes.Add(c);
        foreach (var lang in TessdataService.Catalog)
            if (TessdataService.IsInstalled(lang.Code))
                _tessSelectedCodes.Add(lang.Code);
        UpdateOcrEngineSections();
        SelectComboByTag(TranslateServiceBox, _draft.TranslateService);
        if (TranslateFromBox.Items.Count != 0)
        {
            SelectComboByTag(TranslateFromBox, _draft.TranslateFrom);
            SelectComboByTag(TranslateToBox, _draft.TranslateTo);
        }
        ScreenshotFolderBox.Text = string.IsNullOrEmpty(_draft.ScreenshotFolder)
            ? SettingsService.Instance.DefaultScreenshotFolder
            : _draft.ScreenshotFolder!;
        VideoFolderBox.Text = string.IsNullOrEmpty(_draft.VideoFolder)
            ? SettingsService.Instance.DefaultVideoFolder
            : _draft.VideoFolder!;
        MirrorDisplayedFolders();
        RememberFolderSwitch.IsChecked = _draft.RememberLastFolder;
        _initialAutostart = AutostartService.IsEnabled();
        AutostartSwitch.IsChecked = _initialAutostart;

        SelectComboByTag(ScreenshotFormatBox, _draft.ScreenshotFormat);
        ScreenshotCursorSwitch.IsChecked = _draft.CaptureScreenshotCursor;
        PresetModernCapture();
        DynamicIslandsSwitch.IsChecked   = _draft.DynamicToolbarIslands;
        EyedropperCopyHexSwitch.IsChecked = _draft.CopyEyedropperHexToClipboard;
        SelectComboByTag(VideoFormatBox, _draft.VideoFormat);
        VideoCursorSwitch.IsChecked = _draft.CaptureVideoCursor;
        DirectNvencSwitch.IsChecked = _draft.UseDirectNvenc;

        JpgQualitySlider.Minimum = 50;
        JpgQualitySlider.Maximum = 100;
        JpgQualitySlider.Value = System.Math.Clamp(_draft.JpgQuality, 50, 100);
        JpgQualityLabel.Text = ((int)JpgQualitySlider.Value).ToString();
        UpdateJpgQualityRowVisibility();

        SelectComboByTag(AfterSaveBox, _draft.AfterSaveAction);
        LoadEyedropperModifier();
        SelectComboByTag(UpdateIntervalBox, _draft.UpdateInterval);
        AutoDownloadSwitch.IsChecked = _draft.AutoDownloadUpdates;

        NotifyMasterSwitch.IsChecked     = _draft.NotificationsEnabled;
        NotifyScreenshotSwitch.IsChecked = _draft.NotifyScreenshotSaved;
        NotifyVideoSwitch.IsChecked      = _draft.NotifyVideoSaved;
        NotifyClipboardSwitch.IsChecked  = _draft.NotifyClipboard;
        NotifyErrorsSwitch.IsChecked     = _draft.NotifyErrors;
        NotifyUpdateSwitch.IsChecked     = _draft.NotifyUpdateAvailable;
        NotifyHintsSwitch.IsChecked      = _draft.NotifyHints;
        NotifyDurationSlider.Value = System.Math.Clamp(_draft.NotificationDurationSeconds, 1, 30);
        UpdateNotifyDurationLabel();
        UpdateNotifySubPanelState();

        SelectRadio(_draft.VideoCodec, RadioCodecH264, RadioCodecH265, RadioCodecVp9, RadioCodecAv1);
        UpdateDirectNvencAvailability();
        SelectSegment(_draft.VideoResolution, ResBtn480p, ResBtn720p, ResBtn1080p, ResBtn1440p, ResBtnOriginal);
        // A framerate with no button (e.g. 24 via CLI) shows none selected and is kept by Collect().
        foreach (var btn in FrameRateButtons)
            btn.IsChecked = string.Equals(btn.Tag as string, _draft.VideoFramerate.ToString(), StringComparison.Ordinal);
        UpdateBitrateBounds(_draft.VideoResolution);
        BitrateSlider.Value = System.Math.Clamp(_draft.VideoBitrateMbps, (int)BitrateSlider.Minimum, (int)BitrateSlider.Maximum);
        _bitrateTouched = false;
        UpdateBitrateLabel();

        MicEnabledSwitch.IsChecked = _draft.MicrophoneEnabled;
        WindowAudioSwitch.IsChecked = _draft.WindowAudio == "app";
        PopulateMicDevices(_draft.MicrophoneDevice);
        UpdateMicDevicePanelVisibility();

        GifColorSlider.Minimum = 16;
        GifColorSlider.Maximum = 256;
        GifColorSlider.Value = System.Math.Clamp(_draft.GifColors, 16, 256);
        GifColorLabel.Text = ((int)GifColorSlider.Value).ToString();

        GifFpsSlider.Minimum = 5;
        GifFpsSlider.Maximum = 30;
        GifFpsSlider.Value = System.Math.Clamp(_draft.GifFps, 5, 30);
        GifFpsLabel.Text = ((int)GifFpsSlider.Value).ToString();

        GifDitherSwitch.IsChecked = _draft.GifDither;

        if (_hotkeyRows.Count != 0) BuildHotkeyRows();
        UpdateFfmpegSection();

        _initial = _draft.Clone();
        _dirty.Clear();
        _loading = false;
        UpdateDirtyVisuals();
    }

    private static void SelectComboByTag(ComboBox box, string tag)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }
        // Unknown value (settings from a newer or dev build): select nothing rather than silently change it.
        box.SelectedIndex = -1;
    }

    private static string ComboTagOr(ComboBox box, string current)
    {
        var tag = SelectedComboTag(box);
        return tag.Length == 0 ? current : tag;
    }

    // Mirror displayed defaults back into the draft so the _initial snapshot
    // matches Collect(), else the folder rows falsely mark dirty.
    private void MirrorDisplayedFolders()
    {
        _draft.ScreenshotFolder = ScreenshotFolderBox.Text;
        _draft.VideoFolder      = VideoFolderBox.Text;
    }

    private static string SelectedComboTag(ComboBox box)
    {
        return (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
    }

    private void Collect()
    {
        _draft.InputDisplay = ReadInputOptions();
        _draft.Language = ComboTagOr(LangBox, _draft.Language);
        _draft.Theme = SelectedSegmentTag(ThemeBtnAuto, ThemeBtnDark, ThemeBtnLight);
        _draft.OcrEngine = ComboTagOr(OcrEngineBox, _draft.OcrEngine);
        _draft.TesseractLanguages = string.Join(",", _tessSelectedCodes);
        _draft.TranslateService = ComboTagOr(TranslateServiceBox, _draft.TranslateService);
        _draft.TranslateFrom    = ComboTagOr(TranslateFromBox, _draft.TranslateFrom);
        _draft.TranslateTo      = ComboTagOr(TranslateToBox, _draft.TranslateTo);
        _draft.ScreenshotFolder = ScreenshotFolderBox.Text;
        _draft.VideoFolder = VideoFolderBox.Text;
        _draft.RememberLastFolder = RememberFolderSwitch.IsChecked == true;
        _draft.ScreenshotFormat = ComboTagOr(ScreenshotFormatBox, _draft.ScreenshotFormat);
        _draft.CaptureScreenshotCursor = ScreenshotCursorSwitch.IsChecked == true;
        _draft.ModernScreenshotCapture = ModernCaptureSwitch.IsChecked == true;
        _draft.DynamicToolbarIslands = DynamicIslandsSwitch.IsChecked == true;
        _draft.VideoFormat = ComboTagOr(VideoFormatBox, _draft.VideoFormat);
        _draft.CaptureVideoCursor = VideoCursorSwitch.IsChecked == true;
        _draft.JpgQuality = (int)JpgQualitySlider.Value;
        _draft.AfterSaveAction = ComboTagOr(AfterSaveBox, _draft.AfterSaveAction);
        _draft.EyedropperModifier = GetEyedropperModifierBinding();
        _draft.CopyEyedropperHexToClipboard = EyedropperCopyHexSwitch.IsChecked == true;
        _draft.UpdateInterval = ComboTagOr(UpdateIntervalBox, _draft.UpdateInterval);
        _draft.AutoDownloadUpdates = AutoDownloadSwitch.IsChecked == true;

        _draft.NotificationsEnabled   = NotifyMasterSwitch.IsChecked    == true;
        _draft.NotificationDurationSeconds = (int)System.Math.Round(NotifyDurationSlider.Value);
        _draft.NotifyScreenshotSaved  = NotifyScreenshotSwitch.IsChecked == true;
        _draft.NotifyVideoSaved       = NotifyVideoSwitch.IsChecked     == true;
        _draft.NotifyClipboard        = NotifyClipboardSwitch.IsChecked == true;
        _draft.NotifyErrors           = NotifyErrorsSwitch.IsChecked    == true;
        _draft.NotifyUpdateAvailable  = NotifyUpdateSwitch.IsChecked    == true;
        _draft.NotifyHints            = NotifyHintsSwitch.IsChecked     == true;

        _draft.VideoCodec = SelectedRadioTag(RadioCodecH264, RadioCodecH265, RadioCodecVp9, RadioCodecAv1);
        UpdateDirectNvencAvailability();
        _draft.UseDirectNvenc = DirectNvencSwitch.IsChecked == true;
        _draft.VideoResolution = SelectedSegmentTag(ResBtn480p, ResBtn720p, ResBtn1080p, ResBtn1440p, ResBtnOriginal);
        foreach (var btn in FrameRateButtons)
            if (btn.IsChecked == true && int.TryParse(btn.Tag as string, out var vfps)) _draft.VideoFramerate = vfps;
        if (_bitrateTouched) _draft.VideoBitrateMbps = (int)BitrateSlider.Value;

        _draft.MicrophoneEnabled = MicEnabledSwitch.IsChecked == true;
        _draft.WindowAudio = WindowAudioSwitch.IsChecked == true ? "app" : "system";
        if (!_draft.MicrophoneEnabled) _draft.MicrophoneMuted = true;
        _draft.MicrophoneDevice  = (MicDeviceBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

        _draft.GifColors = (int)GifColorSlider.Value;
        _draft.GifFps = (int)GifFpsSlider.Value;
        _draft.GifDither = GifDitherSwitch.IsChecked == true;

        foreach (var row in _hotkeyRows)
        {
            ApplyHotkey(row.Key, row.Binding);
        }
    }

    private static void SelectSegment(string tag, params ToggleButton[] btns)
    {
        bool any = false;
        foreach (var btn in btns)
        {
            bool match = string.Equals(btn.Tag as string, tag, StringComparison.OrdinalIgnoreCase);
            btn.IsChecked = match;
            if (match) any = true;
        }
        if (!any && btns.Length > 0) btns[0].IsChecked = true;
    }

    private static string SelectedSegmentTag(params ToggleButton[] btns)
    {
        foreach (var btn in btns)
            if (btn.IsChecked == true) return (btn.Tag as string) ?? string.Empty;
        return btns.Length > 0 ? (btns[0].Tag as string) ?? string.Empty : string.Empty;
    }

    private void UpdateDirectNvencAvailability()
    {
        bool supported = _draft.SupportsDirectNvenc();
        DirectNvencSwitch.IsEnabled = supported;
        DirectNvencBlocked.Visibility = supported ? Visibility.Collapsed : Visibility.Visible;
        if (!supported)
        {
            DirectNvencSwitch.IsChecked = false;
            DirectNvencBlocked.Text = string.Format(Strings.Get("DirectNvencBlocked"), _draft.VideoCodec);
        }
    }

    private static void SelectRadio(string tag, params RadioButton[] radios)
    {
        bool any = false;
        foreach (var r in radios)
        {
            if (string.Equals(r.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                r.IsChecked = true;
                any = true;
                break;
            }
        }
        if (!any && radios.Length > 0) radios[0].IsChecked = true;
    }

    private static string SelectedRadioTag(params RadioButton[] radios)
    {
        foreach (var r in radios)
            if (r.IsChecked == true) return (r.Tag as string) ?? string.Empty;
        return radios.Length > 0 ? (radios[0].Tag as string) ?? string.Empty : string.Empty;
    }

    private static string GetBuildDate()
    {
        try
        {
            var loc = System.Reflection.Assembly.GetEntryAssembly()?.Location;
            if (!string.IsNullOrEmpty(loc))
                return string.Format(Strings.Get("LblBuilt"), File.GetLastWriteTime(loc).ToString("d MMM yyyy"));
        }
        catch { }
        return string.Empty;
    }

    private async void OnScreenshotFolderPick(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync(ScreenshotFolderBox.Text);
        if (!string.IsNullOrEmpty(path)) ScreenshotFolderBox.Text = path;
    }

    private async void OnVideoFolderPick(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync(VideoFolderBox.Text);
        if (!string.IsNullOrEmpty(path)) VideoFolderBox.Text = path;
    }

    private System.Threading.Tasks.Task<string?> PickFolderAsync(string initialDir)
        => SaveDialogService.PickFolderAsync(_hwnd, initialDir, Strings.Get("DlgSelectFolder"));

    private void OnThemeSegmentClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton clicked) return;
        foreach (var btn in new[] { ThemeBtnAuto, ThemeBtnDark, ThemeBtnLight })
            btn.IsChecked = btn == clicked;
        MarkChanged();
    }

    private void OnScreenshotFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateJpgQualityRowVisibility();
        if (!_loading) MarkChanged();
    }

    private void UpdateJpgQualityRowVisibility()
    {
        if (JpgQualityRow == null || ScreenshotFormatBox == null) return;
        var tag = SelectedComboTag(ScreenshotFormatBox);
        var visibility = tag == "jpg" ? Visibility.Visible : Visibility.Collapsed;
        JpgQualityRow.Visibility = visibility;
        JpgQualitySeparator.Visibility = visibility;
    }

    private void OnJpgQualityChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (JpgQualityLabel != null) JpgQualityLabel.Text = ((int)JpgQualitySlider.Value).ToString();
        if (!_loading) MarkChanged();
    }

    private void OnNotifyDurationChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        UpdateNotifyDurationLabel();
        if (!_loading) MarkChanged();
    }

    private void UpdateNotifyDurationLabel()
    {
        if (NotifyDurationLabel == null || NotifyDurationSlider == null) return;
        int seconds = (int)System.Math.Round(NotifyDurationSlider.Value);
        NotifyDurationLabel.Text = string.Format(Strings.Get("NotifyDurationValue"), seconds);
    }

    // ============== Change tracking ==============

    private void OnAnyControlChanged(object sender, SelectionChangedEventArgs e) => MarkChanged();
    private void OnAnyControlChanged(object sender, RoutedEventArgs e) => MarkChanged();

    private void OnAnyTextChanged(object sender, TextChangedEventArgs e) => MarkChanged();
    private void OnAnyToggleChanged(object sender, RoutedEventArgs e) => MarkChanged();

    private void PresetModernCapture()
    {
        ModernCaptureSwitch.IsChecked = _draft.ModernScreenshotCapture;
        UpdateLegacyCaptureWarning();
    }

    private void UpdateLegacyCaptureWarning()
    {
        bool modern = ModernCaptureSwitch.IsChecked == true;
        LegacyCaptureWarning.Visibility = modern ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnModernCaptureToggled(object sender, RoutedEventArgs e)
    {
        if (ModernCaptureSwitch.IsChecked != true && !await ConfirmLegacyCaptureAsync())
            ModernCaptureSwitch.IsChecked = true;
        UpdateLegacyCaptureWarning();
        MarkChanged();
    }

    private async Task<bool> ConfirmLegacyCaptureAsync()
    {
        var dlg = new ContentDialog
        {
            Title = Strings.Get("ConfirmLegacyCaptureTitle"),
            Content = new TextBlock { Text = Strings.Get("ConfirmLegacyCaptureBody"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Strings.Get("BtnTurnOff"),
            CloseButtonText = Strings.Get("BtnKeepOn"),
            PrimaryButtonStyle = (Style)Application.Current.Resources["ClipsyButtonDanger"],
            CloseButtonStyle = (Style)Application.Current.Resources["ClipsyButtonSuccess"],
            // A default button gets the accent style, which would override the green one.
            DefaultButton = ContentDialogButton.None,
            XamlRoot = Content.XamlRoot,
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    private void OnAutostartToggled(object sender, RoutedEventArgs e)
    {
        // Defer apply until Save so the change participates in dirty tracking
        // and can be discarded by Close → "discard?" prompt.
        MarkChanged();
    }

    private void OnNotifyMasterToggled(object sender, RoutedEventArgs e)
    {
        UpdateNotifySubPanelState();
        MarkChanged();
    }

    private void UpdateNotifySubPanelState()
    {
        bool on = NotifyMasterSwitch.IsChecked == true;
        NotifySubPanel.Opacity = on ? 1.0 : 0.4;
        NotifySubPanel.IsHitTestVisible = on;
    }

    private void MarkChanged()
    {
        if (_loading) return;
        Collect();
        ComputeDirty();
        UpdateDirtyVisuals();
    }

    private void ComputeDirty()
    {
        _dirty.Clear();
        if (_draft.Language != _initial.Language) _dirty.Add("lang");
        if (_draft.InputDisplay != _initial.InputDisplay) _dirty.Add("input-display");
        if (_draft.DebugUnlocked != _initial.DebugUnlocked) _dirty.Add("debug-unlocked");
        if (_draft.Theme != _initial.Theme) _dirty.Add("theme");
        if (_draft.OcrEngine != _initial.OcrEngine) _dirty.Add("ocr");
        if (_draft.TesseractLanguages != _initial.TesseractLanguages) _dirty.Add("ocr");
        if (_draft.TranslateService != _initial.TranslateService) _dirty.Add("translate-svc");
        if (_draft.TranslateFrom    != _initial.TranslateFrom)    _dirty.Add("translate-from");
        if (_draft.TranslateTo      != _initial.TranslateTo)      _dirty.Add("translate-to");
        if (_draft.ScreenshotFolder != _initial.ScreenshotFolder) _dirty.Add("ss-folder");
        if (_draft.VideoFolder != _initial.VideoFolder) _dirty.Add("vid-folder");
        if (_draft.RememberLastFolder != _initial.RememberLastFolder) _dirty.Add("remember");
        if ((AutostartSwitch.IsChecked == true) != _initialAutostart) _dirty.Add("autostart");
        if (_draft.ScreenshotFormat != _initial.ScreenshotFormat) _dirty.Add("ss-format");
        if (_draft.CaptureScreenshotCursor != _initial.CaptureScreenshotCursor) _dirty.Add("ss-cursor");
        if (_draft.ModernScreenshotCapture != _initial.ModernScreenshotCapture) _dirty.Add("modern-capture");
        if (_draft.DynamicToolbarIslands != _initial.DynamicToolbarIslands) _dirty.Add("dyn-islands");
        if (_draft.VideoFormat != _initial.VideoFormat) _dirty.Add("vid-format");
        if (_draft.CaptureVideoCursor != _initial.CaptureVideoCursor) _dirty.Add("vid-cursor");
        if (_draft.UseDirectNvenc != _initial.UseDirectNvenc) _dirty.Add("direct-nvenc");
        if (_draft.JpgQuality != _initial.JpgQuality) _dirty.Add("jpg-q");
        if (_draft.AfterSaveAction != _initial.AfterSaveAction) _dirty.Add("after-save");
        if (_draft.EyedropperModifier != _initial.EyedropperModifier) _dirty.Add("eyedropper-mod");
        if (_draft.CopyEyedropperHexToClipboard != _initial.CopyEyedropperHexToClipboard) _dirty.Add("eyedropper-copy");
        if (_draft.UpdateInterval != _initial.UpdateInterval) _dirty.Add("update-int");
        if (_draft.AutoDownloadUpdates != _initial.AutoDownloadUpdates) _dirty.Add("auto-dl");
        if (_draft.NotificationsEnabled  != _initial.NotificationsEnabled  ||
            _draft.NotifyScreenshotSaved != _initial.NotifyScreenshotSaved ||
            _draft.NotifyVideoSaved      != _initial.NotifyVideoSaved      ||
            _draft.NotifyClipboard       != _initial.NotifyClipboard       ||
            _draft.NotifyErrors          != _initial.NotifyErrors          ||
            _draft.NotifyUpdateAvailable != _initial.NotifyUpdateAvailable ||
            _draft.NotifyHints           != _initial.NotifyHints)
            _dirty.Add("notif");
        if (_draft.NotificationDurationSeconds != _initial.NotificationDurationSeconds)
            _dirty.Add("notif-duration");
        if (_draft.VideoCodec != _initial.VideoCodec) _dirty.Add("codec");
        if (_draft.VideoResolution != _initial.VideoResolution) _dirty.Add("resolution");
        if (_draft.VideoFramerate != _initial.VideoFramerate) _dirty.Add("framerate");
        if (_draft.VideoBitrateMbps != _initial.VideoBitrateMbps) _dirty.Add("bitrate");
        if (_draft.GifColors != _initial.GifColors) _dirty.Add("gif-color");
        if (_draft.GifFps != _initial.GifFps) _dirty.Add("gif-fps");
        if (_draft.GifDither != _initial.GifDither) _dirty.Add("gif-dither");
        if (_draft.HotkeyCapture != _initial.HotkeyCapture) _dirty.Add("hk-capture");
        if (_draft.HotkeyScreenshotSilent != _initial.HotkeyScreenshotSilent) _dirty.Add("hk-save-silent");
        if (_draft.HotkeyCopy != _initial.HotkeyCopy) _dirty.Add("hk-copy");
        if (_draft.HotkeyUndo != _initial.HotkeyUndo) _dirty.Add("hk-undo");
        if (_draft.HotkeyRedo != _initial.HotkeyRedo) _dirty.Add("hk-redo");
        if (_draft.HotkeyApplyText != _initial.HotkeyApplyText) _dirty.Add("hk-apply-text");
        if (_draft.HotkeyNewLine != _initial.HotkeyNewLine) _dirty.Add("hk-new-line");
        if (_draft.HotkeySelectAll != _initial.HotkeySelectAll) _dirty.Add("hk-select-all");
        if (_draft.HotkeySelectMonitor != _initial.HotkeySelectMonitor) _dirty.Add("hk-select-monitor");
        if (_draft.HotkeyRecordSilentSave != _initial.HotkeyRecordSilentSave) _dirty.Add("hk-record-save");
        if (_draft.HotkeyMicToggle != _initial.HotkeyMicToggle) _dirty.Add("hk-mic-toggle");
        if (_draft.HotkeyQuickScreenshot != _initial.HotkeyQuickScreenshot) _dirty.Add("hk-quick-screenshot");
        if (_draft.HotkeyQuickRecordWindow != _initial.HotkeyQuickRecordWindow) _dirty.Add("hk-record-window");
        if (_draft.HotkeyQuickRecordScreen != _initial.HotkeyQuickRecordScreen) _dirty.Add("hk-record-screen");
        if (_draft.MicrophoneEnabled != _initial.MicrophoneEnabled) _dirty.Add("mic-enabled");
        if (_draft.WindowAudio != _initial.WindowAudio) _dirty.Add("window-audio");
        if (_draft.MicrophoneDevice  != _initial.MicrophoneDevice)  _dirty.Add("mic-device");
    }

    private void UpdateDirtyVisuals()
    {
        bool any = _dirty.Count > 0;
        FooterStatusText.Text = any ? Strings.Get("NotifyUnsaved") : string.Empty;
        BtnSave.IsEnabled = any;

        SetLabel(LblLanguage, "LblLanguage", _dirty.Contains("lang"));
        SetLabel(LblTheme, "LblTheme", _dirty.Contains("theme"));
        SetLabel(LblOcrEngine, "LblOcrEngine", _dirty.Contains("ocr"));
        SetLabel(LblTranslateService, "LblTranslateService",
            _dirty.Contains("translate-svc") || _dirty.Contains("translate-from") || _dirty.Contains("translate-to"));
        SetLabel(LblScreenshotFolder, "LblScreenshotFolder", _dirty.Contains("ss-folder"));
        SetLabel(LblVideoFolder, "LblVideoFolder", _dirty.Contains("vid-folder"));
        SetLabel(LblRememberFolder, "LblRememberFolder", _dirty.Contains("remember"));
        SetLabel(LblAutostart, "LblAutostart", _dirty.Contains("autostart"));
        SetLabel(LblScreenshotFormat, "LblScreenshotFormat", _dirty.Contains("ss-format"));
        SetLabel(LblScreenshotCursor, "LblScreenshotCursor", _dirty.Contains("ss-cursor"));
        SetLabel(LblModernCapture, "LblModernCapture", _dirty.Contains("modern-capture"));
        SetLabel(LblDynamicIslands, "LblDynamicIslands", _dirty.Contains("dyn-islands"));
        SetLabel(LblEyedropperMod, "LblEyedropperMod", _dirty.Contains("eyedropper-mod"));
        SetLabel(LblEyedropperCopyHex, "LblEyedropperCopyHex", _dirty.Contains("eyedropper-copy"));
        SetLabel(LblVideoFormat, "LblVideoFormat", _dirty.Contains("vid-format"));
        SetLabel(LblVideoCursor, "LblVideoCursor", _dirty.Contains("vid-cursor"));
        SetLabel(LblDirectNvenc, "LblDirectNvenc", _dirty.Contains("direct-nvenc"));
        SetLabel(LblWindowAudio, "LblWindowAudio", _dirty.Contains("window-audio"));
        SetLabel(LblJpgQuality, "LblJpgQuality", _dirty.Contains("jpg-q"));
        SetLabel(LblAfterSave, "LblAfterSave", _dirty.Contains("after-save"));
        SetLabel(LblUpdates, "LblUpdates", _dirty.Contains("update-int"));
        SetLabel(LblAutoDownload, "LblAutoDownload", _dirty.Contains("auto-dl"));
        SetLabel(LblNotifyMaster, "LblNotifyMaster", _dirty.Contains("notif"));
        SetLabel(LblNotifyDuration, "LblNotifyDuration", _dirty.Contains("notif-duration"));
        SetLabel(LblCodec, "LblCodec", _dirty.Contains("codec"));
        SetLabel(LblResolution, "LblResolution", _dirty.Contains("resolution"));
        SetLabel(LblVideoFps, "LblVideoFps", _dirty.Contains("framerate"));
        SetLabel(LblBitrate, "LblBitrate", _dirty.Contains("bitrate"));
        SetLabel(LblGifColors, "LblGifColors", _dirty.Contains("gif-color"));
        SetLabel(LblGifFps, "LblGifFps", _dirty.Contains("gif-fps"));
        SetLabel(LblGifDither, "LblGifDither", _dirty.Contains("gif-dither"));

        SetNavLabel(NavGeneralLabel, "TabGeneral", "general");
        SetNavLabel(NavCaptureLabel, "TabCapture", "capture");
        SetNavLabel(NavVideoLabel,   "TabVideo",   "video");
        SetNavLabel(NavOcrLabel,     "TabOcr",     "ocr");
        SetNavLabel(NavGifLabel,     "TabGif",     "gif");
        SetNavLabel(NavHotkeysLabel, "TabHotkeys", "hotkeys");
        SetNavLabel(NavNotificationsLabel, "TabNotifications", "notifications");
        SetNavLabel(NavInfoLabel,    "TabInfo",    "info");
        SetNavLabel(NavDebugLabel, "TabDebug", "debug");
    }

    private static void SetLabel(TextBlock lbl, string stringKey, bool dirty)
    {
        if (lbl == null) return;
        var baseText = Strings.Get(stringKey);
        WriteDirtyLabel(lbl, baseText, dirty);
    }

    private void SetNavLabel(TextBlock lbl, string stringKey, string category)
    {
        if (lbl == null) return;
        var baseText = Strings.Get(stringKey);
        bool catDirty = false;
        foreach (var k in _dirty)
        {
            var c = k.StartsWith("hk-") ? "hotkeys" : _paramToCategory.GetValueOrDefault(k, string.Empty);
            if (c == category) { catDirty = true; break; }
        }
        lbl.Text = baseText;
        SetNavDot(lbl, catDirty);
    }

    // Own column, always reserved: a dot inside the text wrapped onto a second line for long names.
    private static void SetNavDot(TextBlock lbl, bool dirty)
    {
        if (lbl.Parent is not Grid row) return;
        TextBlock? dot = null;
        foreach (var child in row.Children)
            if (child is TextBlock t && (t.Tag as string) == NavDotTag) { dot = t; break; }
        if (dot == null)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(NavDotWidth) });
            dot = new TextBlock
            {
                Tag = NavDotTag,
                Text = "●",
                FontSize = 10,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(dot, row.ColumnDefinitions.Count - 1);
            row.Children.Add(dot);
        }
        dot.Foreground = ThemeService.GetBrush("ClipsyWarningBrush", lbl);
        dot.Opacity = dirty ? 1 : 0;
    }

    private const string NavDotTag = "nav-dirty-dot";
    internal const double NavDotWidth = 14;

    private static void WriteDirtyLabel(TextBlock lbl, string baseText, bool dirty)
    {
        lbl.Inlines.Clear();
        lbl.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = baseText });
        if (dirty)
        {
            var warn = ThemeService.GetBrush("ClipsyWarningBrush", lbl);
            lbl.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = "\u00A0\u00A0●", // no-break: the dot never wraps alone
                Foreground = warn,
            });
        }
    }

    // ============== Notification ==============

    private void ShowNotification(string messageKey, string kind = "success")
        => ShowNotificationText(Strings.Get(messageKey), kind);

    private void ShowNotificationText(string text, string kind)
    {
        NotifyMessage.Text = text;
        string glyph;
        string brushKey;
        switch (kind)
        {
            case "error":   glyph = ""; brushKey = "ClipsyDangerBrush"; break;
            case "warning": glyph = ""; brushKey = "ClipsyWarningBrush"; break;
            case "info":    glyph = ""; brushKey = "ClipsyAccentBrush"; break;
            default:        glyph = ""; brushKey = "ClipsySuccessBrush"; break;
        }
        NotifyIcon.Glyph = glyph;
        try
        {
            var brush = (Brush)Application.Current.Resources[brushKey];
            NotifyIcon.Foreground = brush;
            NotifyAccentBar.Background = brush;
        }
        catch { }
        NotifyBanner.Visibility = Visibility.Visible;

        _notifyTimer?.Stop();
        _notifyTimer = DispatcherQueue.CreateTimer();
        _notifyTimer.Interval = TimeSpan.FromSeconds(3);
        _notifyTimer.IsRepeating = false;
        _notifyTimer.Tick += (_, _) => { NotifyBanner.Visibility = Visibility.Collapsed; };
        _notifyTimer.Start();
    }

    // ============== Sidebar tip rotation ==============

    private void StartTipRotation()
    {
        if (_tipTimer != null || _tipKeys.Length == 0) return;
        ReshuffleTips(-1);
        AdvanceTip(animate: false);
        _tipTimer = DispatcherQueue.CreateTimer();
        _tipTimer.Interval = TimeSpan.FromSeconds(8);
        _tipTimer.IsRepeating = true;
        _tipTimer.Tick += (_, _) => AdvanceTip(animate: true);
        _tipTimer.Start();
    }

    // Fisher-Yates shuffle. avoidFirst keeps the same tip from showing twice in
    // a row across a cycle boundary.
    private void ReshuffleTips(int avoidFirst)
    {
        _tipOrder.Clear();
        for (int i = 0; i < _tipKeys.Length; i++) _tipOrder.Add(i);
        for (int i = _tipOrder.Count - 1; i > 0; i--)
        {
            int j = _tipRng.Next(i + 1);
            (_tipOrder[i], _tipOrder[j]) = (_tipOrder[j], _tipOrder[i]);
        }
        if (avoidFirst >= 0 && _tipOrder.Count > 1 && _tipOrder[0] == avoidFirst)
            (_tipOrder[0], _tipOrder[1]) = (_tipOrder[1], _tipOrder[0]);
        _tipPos = -1;
    }

    private string CurrentTipText()
    {
        var key = _tipKeys[_currentTipKeyIndex];
        return key == "TipModifierEyedropper"
            ? string.Format(Strings.Get(key), SettingsService.Instance.Settings.EyedropperModifier)
            : Strings.Get(key);
    }

    private void AdvanceTip(bool animate)
    {
        if (LblTip == null) return;
        _tipPos++;
        if (_tipPos >= _tipOrder.Count)
        {
            ReshuffleTips(_currentTipKeyIndex);
            _tipPos = 0;
        }
        _currentTipKeyIndex = _tipOrder[_tipPos];
        var text = CurrentTipText();

        if (!animate)
        {
            LblTip.Text = text;
            LblTip.Opacity = 1;
            return;
        }

        var fadeOut = new DoubleAnimation
        {
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(220)),
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(fadeOut, LblTip);
        Storyboard.SetTargetProperty(fadeOut, "Opacity");
        var sbOut = new Storyboard();
        sbOut.Children.Add(fadeOut);
        sbOut.Completed += (_, _) =>
        {
            LblTip.Text = text;
            var fadeIn = new DoubleAnimation
            {
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(220)),
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(fadeIn, LblTip);
            Storyboard.SetTargetProperty(fadeIn, "Opacity");
            var sbIn = new Storyboard();
            sbIn.Children.Add(fadeIn);
            sbIn.Begin();
        };
        sbOut.Begin();
    }

    // ============== Save / Reset / Updates ==============

    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            Collect();
            // Apply only what the user edited here, so runtime state saved while the
            // window was open (last folder, mic, update stamps) isn't reverted.
            var merged = SettingsService.Instance.Settings.Clone();
            merged.ApplyChanges(_initial, _draft);
            if (!SettingsService.Instance.Replace(merged))
            {
                ShowNotification("NotifySaveFailed", "error");
                return;
            }
            // Same snapshot as Load(): stored values plus the displayed default folders.
            _draft = SettingsService.Instance.Settings.Clone();
            MirrorDisplayedFolders();
            bool wantAutostart = AutostartSwitch.IsChecked == true;
            if (wantAutostart != _initialAutostart)
            {
                AutostartService.SetEnabled(wantAutostart);
                _initialAutostart = AutostartService.IsEnabled();
                AutostartSwitch.IsChecked = _initialAutostart;
            }
            _initial = _draft.Clone();
            _dirty.Clear();
            ThemeService.ApplyTo(Content as FrameworkElement);
            // Replace already notified this window and the warm spare synchronously.
            UpdateDirtyVisuals();
            // Theme may have changed: re-tint nav icons once ActualTheme settles.
            DispatcherQueue.TryEnqueue(RefreshNavIcons);
            ShowNotification("NotifySaved", "success");
        }
        catch (Exception ex)
        {
            Diagnostics.Log("SettingsWindow.OnSave", ex);
            ShowNotification("NotifySaveFailed", "error");
        }
    }

    private async void OnClose(object sender, RoutedEventArgs e)
    {
        if (_dirty.Count > 0 && !await ConfirmDiscardChanges()) return;
        _allowClose = true;
        Close();
    }

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (_allowClose || _windowClosed || _dirty.Count == 0) return;
        e.Cancel = true;
        if (_closePromptActive) return;
        _closePromptActive = true;
        try
        {
            if (await ConfirmDiscardChanges())
            {
                _allowClose = true;
                Close();
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("SettingsWindow.OnAppWindowClosing", ex);
        }
        finally { _closePromptActive = false; }
    }

    private async void OnReset(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmReset()) return;
        // Persist defaults immediately, not just the UI draft. Runtime state and
        // autostart (a registry choice, not a preference here) are left as they are.
        if (!SettingsService.Instance.ResetToDefaults())
        {
            ShowNotification("NotifySaveFailed", "error");
            return;
        }
        _draft = SettingsService.Instance.Settings.Clone();
        Load();
        ThemeService.ApplyTo(Content as FrameworkElement);
        ApplyTitleBarColors();
        ApplyLocalization();
        DispatcherQueue.TryEnqueue(RefreshNavIcons);
        ShowNotification("NotifyReset", "info");
    }

    private Task<bool> ConfirmDiscardChanges() =>
        ShowConfirmAsync(Strings.Get("ConfirmDiscardTitle"), Strings.Get("ConfirmDiscardBody"));

    private Task<bool> ConfirmReset() =>
        ShowConfirmAsync(Strings.Get("ConfirmResetTitle"), Strings.Get("ConfirmResetBody"));

    private async Task<bool> ShowConfirmAsync(string title, string body)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = body,
            PrimaryButtonText = Strings.Get("BtnConfirm"),
            CloseButtonText = Strings.Get("BtnCancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
        };
        var result = await dlg.ShowAsync();
        return result == ContentDialogResult.Primary;
    }

    // The same button checks, then downloads/installs, so the result shows where the user clicked.
    private void OnCheckUpdates(object sender, RoutedEventArgs e)
    {
        var phase = UpdateManager.Phase;
        if (UpdateManager.Info != null && (phase is UpdatePhase.Available or UpdatePhase.Ready
                || (phase == UpdatePhase.Failed && UpdateManager.DownloadFailed)))
            UpdateManager.PrimaryAction();
        else
            _ = UpdateManager.CheckAsync(true);
    }

    private void RenderCheckButton()
    {
        var info = UpdateManager.Info;
        var phase = UpdateManager.Phase;
        string current = UpdateService.CurrentVersion();
        string text = Strings.Get("BtnCheckNow"), glyph = "\uE72C";
        string? status = null, statusBrush = null;
        bool primary = false, enabled = true;
        switch (phase)
        {
            case UpdatePhase.Checking:
                text = Strings.Get("UpdChecking");
                enabled = false;
                break;
            case UpdatePhase.UpToDate:
                status = string.Format(Strings.Get("UpdLatestInstalled"), current);
                statusBrush = "ClipsySuccessBrush";
                break;
            case UpdatePhase.Available when info != null:
                text = string.Format(Strings.Get("UpdBtnDownloadVer"), info.Version);
                glyph = "\uE896";
                primary = true;
                status = string.Format(Strings.Get("UpdAvailableRow"), info.Version, current);
                statusBrush = "ClipsyAccentBrush";
                break;
            case UpdatePhase.Downloading when info != null:
                text = $"{(int)(UpdateManager.Progress * 100)}%";
                glyph = "\uE896";
                enabled = false;
                status = string.Format(Strings.Get("UpdDownloadingTitle"), info.Version);
                break;
            case UpdatePhase.Ready when info != null:
                text = Strings.Get("UpdBtnInstallShort");
                glyph = "\uE896";
                primary = true;
                status = string.Format(Strings.Get("UpdReady"), info.Version);
                statusBrush = "ClipsyAccentBrush";
                break;
            case UpdatePhase.Failed when UpdateManager.DownloadFailed && info != null:
                text = Strings.Get("UpdBtnReleasePage");
                glyph = "\uE8A7";
                status = string.Format(Strings.Get("UpdDownloadFailed"), info.Version);
                statusBrush = "ClipsyDangerBrush";
                break;
            case UpdatePhase.Failed:
                text = Strings.Get("UpdBtnRetry");
                status = Strings.Get("UpdateCheckFailed");
                statusBrush = "ClipsyDangerBrush";
                break;
        }
        BtnCheckNowText.Text = text;
        BtnCheckNowIcon.Glyph = glyph;
        BtnCheckNow.IsEnabled = enabled;
        BtnCheckNow.Style = (Style)Application.Current.Resources[primary ? "ClipsyButtonPrimary" : "ClipsyButtonGhost"];
        UpdRowStatus.Visibility = status == null ? Visibility.Collapsed : Visibility.Visible;
        UpdRowStatus.Text = status ?? string.Empty;
        if (statusBrush != null) UpdRowStatus.Foreground = ThemeService.GetBrush(statusBrush, UpdRowStatus);
        else UpdRowStatus.ClearValue(TextBlock.ForegroundProperty);
    }

    private void OnOpenChangelog(object sender, RoutedEventArgs e)
        => ChangelogWindow.ShowWindow();

    // First Settings open after an update auto-shows the changelog once.
    private void MaybeShowChangelogAfterUpdate()
    {
        var current = UpdateService.CurrentVersion();
        var s = SettingsService.Instance.Settings;
        if (s.LastChangelogVersion == current) return;
        s.LastChangelogVersion = current;
        SettingsService.Instance.SaveState();
        ChangelogWindow.ShowWindow();
    }

    private const int OcrOfferLockSeconds = 5;
    private bool _ocrOfferOpen;

    // Asked once, here rather than in a toast: the choice deserves a read, so "keep" unlocks after a countdown.
    private async void MaybeShowOcrOffer()
    {
        if (_ocrOfferOpen || !OcrEngineMigration.OfferPending || Content?.XamlRoot == null) return;
        _ocrOfferOpen = true;
        try
        {
            string keep = Strings.Get("OcrOfferKeep");
            int left = OcrOfferLockSeconds;
            var dlg = new ContentDialog
            {
                Title = Strings.Get("OcrOfferTitle"),
                Content = new TextBlock { Text = OcrEngineMigration.OfferBody(), TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = Strings.Get("OcrOfferSwitch"),
                SecondaryButtonText = $"{keep} ({left})",
                IsSecondaryButtonEnabled = false,
                PrimaryButtonStyle = (Style)Application.Current.Resources["ClipsyButtonPrimary"],
                SecondaryButtonStyle = (Style)Application.Current.Resources["ClipsyButton"],
                // A default button gets the accent style, which would override these.
                DefaultButton = ContentDialogButton.None,
                XamlRoot = Content.XamlRoot,
            };
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1);
            timer.Tick += (_, _) =>
            {
                if (--left > 0)
                {
                    dlg.SecondaryButtonText = $"{keep} ({left})";
                    return;
                }
                timer.Stop();
                dlg.SecondaryButtonText = keep;
                dlg.IsSecondaryButtonEnabled = true;
            };
            // Esc can't skip the countdown either; after it, Esc keeps the current engine.
            dlg.Closing += (_, e) =>
            {
                if (e.Result == ContentDialogResult.None && left > 0) e.Cancel = true;
            };
            timer.Start();
            var result = await dlg.ShowAsync();
            timer.Stop();
            if (result == ContentDialogResult.Primary) _ = OcrEngineMigration.SwitchAsync();
            else OcrEngineMigration.Decline();
        }
        catch (Exception ex) { Diagnostics.Log("SettingsWindow.OcrOffer", ex); }
        finally { _ocrOfferOpen = false; }
    }

    private void OnUpdateActionClick(object sender, RoutedEventArgs e)
        => UpdateManager.PrimaryAction();

    // Banner above every pane, so a pending update can't be missed at the bottom of General.
    private void RenderUpdateStatus()
    {
        try
        {
            RenderCheckButton();
            var info = UpdateManager.Info;
            var phase = UpdateManager.Phase;
            bool failedDownload = phase == UpdatePhase.Failed && UpdateManager.DownloadFailed;
            if (info == null || !(phase is UpdatePhase.Available or UpdatePhase.Downloading or UpdatePhase.Ready || failedDownload))
            {
                UpdateBanner.Visibility = Visibility.Collapsed;
                return;
            }

            UpdateBanner.Visibility = Visibility.Visible;
            UpdWhatsNewBtn.Content = Strings.Get("UpdBtnWhatsNew");
            UpdProgress.Visibility = phase == UpdatePhase.Downloading ? Visibility.Visible : Visibility.Collapsed;
            UpdProgress.Value = System.Math.Clamp(UpdateManager.Progress * 100.0, 0, 100);
            UpdActionBtn.Visibility = phase == UpdatePhase.Downloading ? Visibility.Collapsed : Visibility.Visible;
            string youHave = string.Format(Strings.Get("UpdYouHave"), UpdateService.CurrentVersion());
            switch (phase)
            {
                case UpdatePhase.Available:
                    UpdBannerTitle.Text = string.Format(Strings.Get("UpdAvailable"), info.Version);
                    UpdBannerSub.Text = youHave;
                    UpdActionBtn.Content = Strings.Get("UpdBtnDownload");
                    break;
                case UpdatePhase.Downloading:
                    UpdBannerTitle.Text = string.Format(Strings.Get("UpdDownloadingTitle"), info.Version);
                    UpdBannerSub.Text = $"{(int)(UpdateManager.Progress * 100)}%";
                    break;
                case UpdatePhase.Ready:
                    UpdBannerTitle.Text = string.Format(Strings.Get("UpdReady"), info.Version);
                    UpdBannerSub.Text = Strings.Get("UpdReadyHint");
                    UpdActionBtn.Content = Strings.Get("UpdBtnInstall");
                    break;
                default:
                    UpdBannerTitle.Text = string.Format(Strings.Get("UpdDownloadFailed"), info.Version);
                    UpdBannerSub.Text = Strings.Get("UpdFailedHint");
                    UpdActionBtn.Content = Strings.Get("UpdBtnReleasePage");
                    break;
            }
        }
        catch (Exception ex) { Diagnostics.Log("SettingsWindow.RenderUpdateStatus", ex); }
    }

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb) return;
        if (PaneGeneral is null) return;
        var key = rb.Tag as string;
        if (key == "ocr" && TranslateFromBox.Items.Count == 0)
        {
            bool loading = _loading;
            _loading = true;
            try
            {
                BuildTessLangRows();
                BuildPpOcrModelRows();
                BuildTranslateLangDropdowns();
                SelectComboByTag(TranslateFromBox, _draft.TranslateFrom);
                SelectComboByTag(TranslateToBox, _draft.TranslateTo);
            }
            finally { _loading = loading; }
        }
        if (key == "hotkeys" && _hotkeyRows.Count == 0) BuildHotkeyRows();
        if (key != "info") _debugPresses = 0;
        if (key == "debug")
            DebugBuildInfo.Text = $"Clipsy {GetVersion()} ({RuntimeInformation.ProcessArchitecture})\n{RuntimeInformation.OSDescription}\n{RuntimeInformation.FrameworkDescription}";

        PaneGeneral.Visibility = key == "general" ? Visibility.Visible : Visibility.Collapsed;
        PaneCapture.Visibility = key == "capture" ? Visibility.Visible : Visibility.Collapsed;
        PaneVideo.Visibility   = key == "video"   ? Visibility.Visible : Visibility.Collapsed;
        PaneOcr.Visibility     = key == "ocr"     ? Visibility.Visible : Visibility.Collapsed;
        PaneGif.Visibility     = key == "gif"     ? Visibility.Visible : Visibility.Collapsed;
        PaneHotkeys.Visibility       = key == "hotkeys"       ? Visibility.Visible : Visibility.Collapsed;
        PaneNotifications.Visibility = key == "notifications" ? Visibility.Visible : Visibility.Collapsed;
        PaneInfo.Visibility          = key == "info"          ? Visibility.Visible : Visibility.Collapsed;
        PaneDebug.Visibility         = key == "debug"         ? Visibility.Visible : Visibility.Collapsed;
        if (key == "debug") RenderInputPreview();
        else StopInputPreview();

        SnapNavVisuals();

        FrameworkElement? shown = key switch
        {
            "general"       => PaneGeneral,
            "capture"       => PaneCapture,
            "video"         => PaneVideo,
            "ocr"           => PaneOcr,
            "gif"           => PaneGif,
            "hotkeys"       => PaneHotkeys,
            "notifications" => PaneNotifications,
            "info"          => PaneInfo,
            "debug"         => PaneDebug,
            _               => null,
        };
        if (shown != null)
        {
            SnapToggles(shown);
            FadeInPane(shown);
        }

        RefreshNavIcons();
    }

    // Re-tint sidebar icons (imperatively colored) for the current selection +
    // theme; must run on every theme change or their brushes go stale grey.
    private void RefreshNavIcons()
    {
        string? key = null;
        foreach (var rb in NavList.Children.OfType<RadioButton>())
            if (rb?.IsChecked == true) { key = rb.Tag as string; break; }

        try
        {
            var accent = ThemeService.GetBrush("ClipsyAccentBrush", Content as FrameworkElement);
            var dim = ThemeService.GetBrush("ClipsyText2Brush", Content as FrameworkElement);
            IconNavGeneral.Foreground = key == "general" ? accent : dim;
            IconNavCapture.Foreground = key == "capture" ? accent : dim;
            IconNavVideo.Foreground   = key == "video"   ? accent : dim;
            IconNavOcr.Foreground     = key == "ocr"     ? accent : dim;
            IconNavGif.Foreground     = key == "gif"     ? accent : dim;
            IconNavHotkeys.Foreground       = key == "hotkeys"       ? accent : dim;
            IconNavNotifications.Foreground = key == "notifications" ? accent : dim;
            IconNavInfo.Foreground          = key == "info"          ? accent : dim;
            IconNavDebug.Foreground         = key == "debug"         ? accent : dim;
        }
        catch { }
    }

    // Force nav radios' CheckStates: markup IsChecked isn't always applied, and
    // the style Foreground resolves against the app theme until a state re-applies.
    private void SnapNavVisuals()
    {
        foreach (var rb in NavList.Children.OfType<RadioButton>())
        {
            if (rb == null) continue;
            VisualStateManager.GoToState(rb, rb.IsChecked == true ? "Checked" : "Unchecked", false);
        }
    }

    // Snap toggles in a freshly-revealed pane to their final state with no
    // transition — storyboards deferred while the pane was Collapsed else replay.
    private static void SnapToggles(DependencyObject root)
    {
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is RadioButton rb)
            {
                // RadioButton keeps Checked/Unchecked in its own CheckStates group.
                bool on = rb.IsChecked == true;
                VisualStateManager.GoToState(rb, on ? "Unchecked" : "Checked", false);
                VisualStateManager.GoToState(rb, on ? "Checked" : "Unchecked", false);
            }
            else if (child is ToggleButton tb)
            {
                bool on = tb.IsChecked == true;
                // Flip to the opposite state then back, both transition-less, to
                // force an instant re-apply (GoToState no-ops if already in state).
                VisualStateManager.GoToState(tb, on ? "Normal" : "Checked", false);
                VisualStateManager.GoToState(tb, on ? "Checked" : "Normal", false);
            }
            SnapToggles(child);
        }
    }

    // Quick fade-in when a settings pane becomes visible — softens the
    // section switch without delaying it. Opacity only (composition prop).
    private static void FadeInPane(FrameworkElement pane)
    {
        var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(120)),
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
            {
                EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut,
            },
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, pane);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
        var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        sb.Children.Add(fade);
        sb.Begin();
    }
}
