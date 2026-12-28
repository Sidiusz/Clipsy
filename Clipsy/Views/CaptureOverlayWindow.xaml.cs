using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using IOPath = System.IO.Path;
using Clipsy.Drawing;
using Clipsy.Localization;
using Clipsy.Services;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using WinRT.Interop;
using Point = Windows.Foundation.Point;
using Rect = Windows.Foundation.Rect;

namespace Clipsy.Views;

// Partial class split by concern: .Input/.Selection/.Drawing/.Text/.Flyouts/
// .ColorPicker/.Actions/.Ocr (+ this file: ctor, window setup, win32 interop).
public sealed partial class CaptureOverlayWindow : Window
{
    private enum InteractionMode { Idle, PendingSelection, SelectingNew, MovingSelection, ResizingSelection, DrawingStroke, DrawingRect, Erasing, PlacingText, MovingText, MovingElement }
    private enum HandlePos { TL, T, TR, R, BR, B, BL, L }

    private const double HandleSize = 10.0;
    private const double HandleHitInflate = 6.0;

    private ScreenFreezeService.FrozenFrame _frame;
    private WriteableBitmap? _desktopBitmap;
    private static readonly byte[] BlankPixels = new byte[64 * 1024];
    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private readonly DrawingController _drawing;
    private CanvasControl? _committedLayer;
    private readonly List<Microsoft.UI.Xaml.Shapes.Rectangle> _handleVisuals = new();
    private readonly Ellipse _pencilPreview;
    private readonly TextBlock _textPreview;

    private InteractionMode _mode = InteractionMode.Idle;
    private int _session;
    private bool _hasSelection;
    private Rect _selectionRect;
    private Rect _selectionAtDragStart;
    private Point _dragStart;
    private HandlePos _activeHandle;

    private StrokeElement? _activeStroke;
    private Shape? _activeRectVisual;
    private Line? _activeLineVisual;
    private Point _activeRectAnchor;
    private TextBox? _activeTextBox;

    // OCR state
    private bool _inOcrMode;
    private bool _ocrPanelDragging;
    private Point _ocrPanelDragOffset;

    private ToolKind _currentShapeTool = ToolKind.Rectangle;
    private readonly List<(Rect bounds, Microsoft.UI.Xaml.Shapes.Rectangle box)> _ocrVisuals = new();
    private readonly List<OcrWord> _ocrWordsRaw = new();
    private readonly List<Rect> _ocrWordsDip = new();
    private DispatcherTimer? _scanTimer;
    private DispatcherTimer? _hoverTimer;
    private double _scanProgress;
    private double _scanDir = 1.0;

    internal static CaptureOverlayWindow CreateWarmWindow()
    {
        // Build the window without retaining a desktop image or arming a reveal.
        var frame = new ScreenFreezeService.FrozenFrame
        {
            PixelBytes = Array.Empty<byte>(), PixelWidth = 0, PixelHeight = 0,
            VirtualBounds = ScreenFreezeService.GetVirtualScreenBounds(),
            Monitors = Array.Empty<ScreenFreezeService.MonitorInfo>(),
        };
        return new CaptureOverlayWindow(frame, warmOnly: true);
    }

    public CaptureOverlayWindow(ScreenFreezeService.FrozenFrame frame, bool warmOnly = false)
    {
        _frame = frame;
        InitializeComponent();

        InitializeColorPicker();
        TextTools.PointerPressed += (_, e) => e.Handled = true;
        TextDragHandle.PointerCaptureLost += (_, _) => _draggingActiveText = false;

        this.SystemBackdrop = null;

        ThemeService.Register(RootGrid);

        _hwnd = WindowNative.GetWindowHandle(this);
        _appWindow = GetAppWindowForCurrentWindow();
        // Hide before the window shows: DWM cloak + WS_EX_LAYERED alpha 0
        // suppress the black first-frame erase before the first XAML paint.
        try
        {
            int cloak = 1;
            DwmSetWindowAttribute(_hwnd, DWMWA_CLOAK, ref cloak, sizeof(int));
            SetWindowLong(_hwnd, GWL_EXSTYLE, WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED);
            SetLayeredWindowAttributes(_hwnd, 0, 0, LWA_ALPHA);
        }
        catch { }
        ConfigureAsOverlay();
        DisableDwmDecorations();
        // Presenter/style changes can leave a 1px non-client inset. Re-fit the
        // actual client surface after the final WS_POPUP/SWP_FRAMECHANGED state.
        var initialBounds = _frame.VirtualBounds;
        SetOverlayClientBounds(OffscreenX, OffscreenY,
            initialBounds.Width, initialBounds.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        // Load the frozen frame synchronously so the first composed frame
        // already shows the snapshot, not black-then-desktop.
        if (!warmOnly) TryLoadFrozenImage();
        else if (initialBounds.Width > 0 && initialBounds.Height > 0)
            _desktopBitmap = new WriteableBitmap(initialBounds.Width, initialBounds.Height);

        _drawing = new DrawingController();
        ApplyLocalization();
        PositionHintOnPrimaryScreen();
        BuildHandles();
        _pencilPreview = new Ellipse
        {
            Width = 12,
            Height = 12,
            Stroke = new SolidColorBrush(Microsoft.UI.Colors.White),
            StrokeThickness = 1,
            Fill = new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        CursorPreviewLayer.Children.Add(_pencilPreview);

        // Translucent "A" the size of the current text font so the user can
        // see what the text tool will look like before clicking to commit it.
        _textPreview = new TextBlock
        {
            Text = "A",
            Foreground = new SolidColorBrush(Color.FromArgb(160, 255, 255, 255)),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 18,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        CursorPreviewLayer.Children.Add(_textPreview);

        OverlayMenu.Opening += (_, _) =>
        {
            if (SelectScreenMenu.Items.Count == 0) BuildScreenMenu();
        };
        HookMenuHoverReset();
        Activated += OnActivated;
        Closed += OnOverlayClosed;
        _appWindow.Closing += OnOverlayAppWindowClosing;
        _appWindow.Changed += OnOverlayAppWindowChanged;
        RootGrid.SizeChanged += OnRootGridSizeChanged;
        RootGrid.Loaded += (_, _) => RootGrid.XamlRoot.Changed += (_, _) => SyncXamlSizeToWindowDpi();
        if (warmOnly) _closed = true;
        else ArmReveal();

        SetTool(ToolKind.None);
    }

    internal IntPtr Hwnd => _hwnd;

    /// <summary>On screen in the current session (read from the hook thread).</summary>
    internal bool IsRevealed => _revealed;

    /// <summary>Cancel requested from outside the window (Esc pressed while another app has the focus).</summary>
    internal void CancelFromOutside()
    {
        if (!_closed) CloseDeferred();
    }

    private bool _allowClose;

    /// <summary>Really closes the window (drops the reusable instance); Alt+F4 only cancels.</summary>
    internal void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    // Alt+F4 (or any system close) would destroy the reusable instance, and before the reveal
    // crash on the pending first-frames handler; treat it as Cancel unless the app is exiting.
    private void OnOverlayAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose || CaptureOverlayHost.IsShuttingDown) return;
        args.Cancel = true;
        if (!_closed) CloseDeferred();
    }

    private void EnsureDrawingSurface()
    {
        if (_committedLayer != null)
            return;

        var canvas = new CanvasControl
        {
            IsHitTestVisible = false,
            ClearColor = Microsoft.UI.Colors.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        _committedLayer = canvas;
        CommittedLayerHost.Children.Add(canvas);
        _drawing.AttachCanvas(canvas);
    }

    private void ReleaseDrawingSurface()
    {
        var canvas = _committedLayer;
        _drawing.DetachCanvas();
        if (canvas == null)
            return;

        try { canvas.RemoveFromVisualTree(); } catch { }
        try { CommittedLayerHost.Children.Remove(canvas); } catch { }
        _committedLayer = null;
    }

    // Re-cloaks and re-arms the cloak→reveal handshake; used by ctor and reuse.
    private int _composedCount;
    private bool _revealedByWatchdog;
    private bool _waitingForPresentation;
    private bool _placedWhileCloaked;
    private void ArmReveal(bool placedWhileCloaked = false)
    {
        _placedWhileCloaked = placedWhileCloaked;
        _cloaked = true;
        _revealed = false;
        _revealedByWatchdog = false;
        _waitingForPresentation = false;
        try
        {
            int cloak = 1;
            DwmSetWindowAttribute(_hwnd, DWMWA_CLOAK, ref cloak, sizeof(int));
            if (!placedWhileCloaked)
            {
                SetWindowLong(_hwnd, GWL_EXSTYLE, WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED);
                SetLayeredWindowAttributes(_hwnd, 0, 0, LWA_ALPHA);
            }
        }
        catch { }
        _composedCount = 0;
        _refitCount = 0;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnFirstFrames;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnFirstFrames;
        _ = WatchForStalledRevealAsync(_session);
    }

    // Rendering is a pre-paint callback. The bitmap can still be in the GPU queue.
    private void OnFirstFrames(object? s, object e)
    {
        if (_closed) return;
        _composedCount++;
        if (_composedCount < 2) return;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnFirstFrames;
        if (_placedWhileCloaked)
        {
            _cloaked = false;
            _ = RevealAfterCompositionAsync(_session);
        }
        else Uncloak();
    }

    private async Task RevealAfterCompositionAsync(int session)
    {
        if (session != _session || _closed || _revealed || _waitingForPresentation) return;
        _waitingForPresentation = true;
        try
        {
            // Leave the XAML render callback before submitting the image visual.
            await Task.Yield();
            if (session != _session || _closed || _revealed) return;
            SyncHintToCursor();
            if (FrozenImage.Source == null)
            {
                CloseDeferred();
                return;
            }
            var image = ElementCompositionPreview.GetElementVisual(FrozenImage);
            var compositor = image.Compositor;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var animation = compositor.CreateScalarKeyFrameAnimation();
            animation.InsertKeyFrame(1, 1);
            animation.Duration = TimeSpan.FromMilliseconds(1);
            // The compositor completes this batch on its own clock, after the
            // image reaches full opacity. A UI-thread commit alone can run ahead.
            using var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) => completed.TrySetResult();
            try { image.StartAnimation("Opacity", animation); }
            finally { batch.End(); }
            await completed.Task.WaitAsync(TimeSpan.FromMilliseconds(450));
            if (session != _session || _closed || _revealed) return;
            Marshal.ThrowExceptionForHR(await Task.Run(DwmFlush));
            if (session == _session && !_closed && !_revealed) CompleteReveal();
        }
        catch (Exception ex)
        {
            if (session != _session || _closed || _revealed) return;
            Diagnostics.Log("Overlay composition failed", ex);
            CloseDeferred();
        }
    }

    // ---------- Window reuse ----------
    // One instance reused across captures — the XAML ctor costs ~80 ms.

    internal void PrepareForReuse(ScreenFreezeService.FrozenFrame frame)
    {
        bool resetPending = _frame.PixelWidth != 0;
        _frame = frame;
        _closed = false;
        _session++;
        if (resetPending) ResetForReuse();
        _revealed = false;
        TryLoadFrozenImage();
        // A reused HWND already has the final presenter and borders. Place it once,
        // behind DWM's cloak, so the first paint already has the destination DPI.
        int cloak = 1;
        bool placed = DwmSetWindowAttribute(_hwnd, DWMWA_CLOAK, ref cloak, sizeof(int)) == 0;
        if (placed)
        {
            StripLayered();
            var b = frame.VirtualBounds;
            SetOverlayClientBounds(b.X, b.Y, b.Width, b.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            SyncXamlSizeToWindowDpi();
            UpdateDimGeometry(null);
        }
        else ConfigureAsOverlay();
        // Monitors, language and bindings may have changed since the window was built.
        ApplyLocalization();
        PositionHintOnPrimaryScreen();
        ArmReveal(placed);
    }

    private static readonly ScreenFreezeService.FrozenFrame EmptyFrame = new()
    {
        PixelBytes = Array.Empty<byte>(),
        PixelWidth = 0,
        PixelHeight = 0,
        VirtualBounds = default,
        Monitors = Array.Empty<ScreenFreezeService.MonitorInfo>(),
    };

    // Hides + fully resets, keeping the instance alive for the next capture.
    internal void HideAndReset()
    {
        HideForClose();
        try { ShowWindow(_hwnd, SW_HIDE); } catch { }
        // Closed before it was revealed (slow first frames under load): the pending reveal
        // must not uncloak and focus the hidden window, which would swallow the keyboard.
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnFirstFrames;
        _cloaked = false;
        _revealed = true;
        _session++;
        ResetForReuse();
        // Don't keep the last screenshot (tens of MB, and private) alive while idle in the tray.
        FrozenImage.Source = null;
        _frame = EmptyFrame;
        // Retain only blank storage. Forcing a generation-2 collection after every
        // capture stalls the UI and unrelated image encoders.
        if (_desktopBitmap != null)
        {
            using var buffer = _desktopBitmap.PixelBuffer.AsStream();
            for (long left = buffer.Length; left > 0; left -= BlankPixels.Length)
                buffer.Write(BlankPixels, 0, (int)Math.Min(left, BlankPixels.Length));
            _desktopBitmap.Invalidate();
        }
    }

    // Returns every interaction surface to its just-opened state.
    private void ResetForReuse()
    {
        SelectScreenMenu.Items.Clear();
        SelectWindowMenu.Items.Clear();
        if (_inOcrMode) ExitOcrMode();
        if (_tempEyedropper) ExitTempEyedropper(pick: false);
        if (_eyedropperActive) ExitEyedropperMode();
        if (_activeTextBox != null) CancelText();

        RemoveActiveDrawingVisuals();
        // A gesture cut short can strand a preview shape that no field points to any more.
        for (int i = DrawingCanvas.Children.Count - 1; i >= 0; i--)
        {
            if (DrawingCanvas.Children[i] is not TextBox) DrawingCanvas.Children.RemoveAt(i);
        }
        _drawing.ClearAll();
        ReleaseDrawingSurface();
        _movingText = null;
        _draggingActiveText = false;
        _mode = InteractionMode.Idle;

        if (_selectionRenderHooked)
        {
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnSelectionRenderTick;
            _selectionRenderHooked = false;
        }
        _selectionVisualDirty = false;

        _hasSelection = false;
        ResetWindowPick();
        _selectionRect = default;
        _selectionAtDragStart = default;
        _lastClickTick = 0;
        _anchorRight = true;
        _anchorBottom = true;

        SelectionLayer.Visibility = Visibility.Collapsed;
        HideToolbars();
        SetTool(ToolKind.None);

        try { ColorFlyout?.Hide(); } catch { }
        if (ShapesFlyout != null) ShapesFlyout.Visibility = Visibility.Collapsed;
        if (FontsFlyout != null) FontsFlyout.Visibility = Visibility.Collapsed;
        _shapesClickHandled = false;
        _textClickHandled = false;
        if (_hoverTimer != null) { _hoverTimer.Stop(); _hoverTimer = null; }

        // New capture → eyedropper must resample; drop the aliased buffer.
        _eyedropperPixels = null;

        Hint.Visibility = Visibility.Visible;
    }

    private void RemoveActiveDrawingVisuals()
    {
        _drawing.CancelActiveStroke();
        if (_activeRectVisual != null) DrawingCanvas.Children.Remove(_activeRectVisual);
        if (_activeLineVisual != null) DrawingCanvas.Children.Remove(_activeLineVisual);
        if (_activeArrowVisual != null) DrawingCanvas.Children.Remove(_activeArrowVisual);
        _activeStroke = null;
        _activeRectVisual = null;
        _activeLineVisual = null;
        _activeArrowVisual = null;
    }

    private (string Language, string? SelectAll, string? Copy, string? Save)? _appliedLabels;

    private void ApplyLocalization()
    {
        var s = SettingsService.Instance.Settings;
        var labels = (Strings.Lang, s.HotkeySelectAll, s.HotkeyCopy, s.HotkeyScreenshotSilent);
        if (_appliedLabels == labels) return;

        HintText.Text = Strings.Get("HintSelectArea");
        HintFullScreenLabel.Text = Strings.Get("HintFullScreen");
        HintCancelLabel.Text = Strings.Get("HintCancel");
        FontFilterBox.PlaceholderText = Strings.Get("FilterPlaceholder");

        ToolTipService.SetToolTip(RecordBtn,     Strings.Get("TipRecord"));
        ToolTipService.SetToolTip(ScreenshotBtn, Strings.Get("TipScreenshot"));
        ToolTipService.SetToolTip(CopyBtn,       Strings.Get("TipCopy"));
        ToolTipService.SetToolTip(CancelBtn,     Strings.Get("TipCancel"));

        ToolTipService.SetToolTip(ColorBtn, Strings.Get("TipColor"));
        ToolTipService.SetToolTip(PencilBtn, Strings.Get("TipPencil"));
        ToolTipService.SetToolTip(EllipseBtn, Strings.Get("TipEllipse"));
        ToolTipService.SetToolTip(LineBtn,    Strings.Get("TipLine"));
        if (ArrowBtn != null) ToolTipService.SetToolTip(ArrowBtn, Strings.Get("TipArrow"));
        ToolTipService.SetToolTip(TextBtn,    Strings.Get("TipText"));
        ToolTipService.SetToolTip(TextDragHandle, Strings.Get("TipMoveText"));
        ToolTipService.SetToolTip(TextAlignLeft, Strings.Get("TipAlignLeft"));
        ToolTipService.SetToolTip(TextAlignCenter, Strings.Get("TipAlignCenter"));
        ToolTipService.SetToolTip(TextAlignRight, Strings.Get("TipAlignRight"));
        ToolTipService.SetToolTip(ShapesBtn,  Strings.Get("TipShapes"));
        ToolTipService.SetToolTip(OcrBtn,     Strings.Get("TipOcr"));
        if (MoveBtn != null) ToolTipService.SetToolTip(MoveBtn, Strings.Get("TipMove"));

        ToolTipService.SetToolTip(OcrSelectAllBtn, Strings.Get("TipOcrSelectAll"));
        ToolTipService.SetToolTip(OcrCopyBtn,      Strings.Get("TipOcrCopy"));
        ToolTipService.SetToolTip(OcrTranslateBtn, Strings.Get("TipOcrTranslate"));
        ToolTipService.SetToolTip(TranslateSwapBtn, Strings.Get("TipTranslateSwap"));
        ToolTipService.SetToolTip(TranslateServiceBtn, Strings.Get("TipTranslateService"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TranslateServiceBtn, Strings.Get("TipTranslateService"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TranslateSwapBtn, Strings.Get("TipTranslateSwap"));
        ToolTipService.SetToolTip(OcrExitBtn,      Strings.Get("TipOcrExit"));

        OcrPanelTitle.Text       = Strings.Get("OcrRecognized").ToUpperInvariant();
        TranslatePanelTitle.Text = Strings.Get("TrTranslation").ToUpperInvariant();

        SelectScreenMenu.Text = Strings.Get("MenuSelectScreen");
        SelectWindowMenu.Text = Strings.Get("MenuSelectWindow");
        MenuSelectAll.Text    = Strings.Get("MenuSelectAll");
        MenuDeselect.Text     = Strings.Get("MenuDeselect");
        MenuCopy.Text         = Strings.Get("MenuCopy");
        MenuSave.Text         = Strings.Get("MenuSave");
        MenuSaveAs.Text       = Strings.Get("MenuSaveAs");
        MenuClear.Text        = Strings.Get("MenuClear");
        MenuCancel.Text       = Strings.Get("MenuCancel");

        // Shortcut hints follow the user's bindings, not the defaults.
        MenuSelectAll.KeyboardAcceleratorTextOverride = s.HotkeySelectAll;
        MenuCopy.KeyboardAcceleratorTextOverride      = s.HotkeyCopy;
        MenuSave.KeyboardAcceleratorTextOverride      = s.HotkeyScreenshotSilent;
        MenuSaveAs.KeyboardAcceleratorTextOverride    = FormatSaveAsBinding(s.HotkeyScreenshotSilent);
        HintSelectAllKeys.Children.Clear();
        foreach (var part in (s.HotkeySelectAll ?? string.Empty).Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            HintSelectAllKeys.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["ClipsyKbd"],
                Child = new TextBlock { Text = part.Trim(), Style = (Style)Application.Current.Resources["ClipsyMono"] },
            });
        }
        _appliedLabels = labels;
    }

    // "Ctrl+S" → "Ctrl+Shift+S": Shift goes right before the key, as users write it.
    private static string FormatSaveAsBinding(string? quickSave)
    {
        if (string.IsNullOrWhiteSpace(quickSave)) return string.Empty;
        int i = quickSave.LastIndexOf('+');
        return i < 0 ? "Shift+" + quickSave : quickSave[..(i + 1)] + "Shift+" + quickSave[(i + 1)..];
    }

    private void SyncHintToCursor()
    {
        var b = _frame.VirtualBounds;
        if (b.Width <= 0 || b.Height <= 0) return;
        var pos = GetCursorPos(out var p)
            ? new Point((p.X - b.X) * RootGrid.ActualWidth / b.Width,
                        (p.Y - b.Y) * RootGrid.ActualHeight / b.Height)
            : new Point(-1000, -1000);
        UpdateHintProximity(pos);
    }

    private void UpdateHintProximity(Point pos)
    {
        const double fadeStart = 112, fullyHidden = 16;
        var origin = Hint.ActualOffset;
        double x = pos.X - origin.X, y = pos.Y - origin.Y;
        double dx = Math.Max(0, Math.Max(-x, x - Hint.ActualWidth));
        double dy = Math.Max(0, Math.Max(-y, y - Hint.ActualHeight));
        double distance = Math.Sqrt(dx * dx + dy * dy);
        // Squaring the approach makes the last half of the fade happen near the edge.
        double approach = Math.Clamp((fadeStart - distance) / (fadeStart - fullyHidden), 0, 1);
        double opacity = 1 - approach * approach;
        if (Hint.Opacity != opacity) Hint.Opacity = opacity;
    }

    private void PositionHintOnPrimaryScreen()
    {
        try
        {
            var b = _frame.VirtualBounds;
            var primary = _frame.Monitors.FirstOrDefault(m => m.IsPrimary);
            // Explicit size is set synchronously on resize; ActualWidth lags until the next layout pass.
            double rootW = RootGrid.Width > 0 ? RootGrid.Width : RootGrid.ActualWidth;
            double rootH = RootGrid.Height > 0 ? RootGrid.Height : RootGrid.ActualHeight;
            if (primary == null || !(rootW > 0) || !(rootH > 0) || b.Width <= 0 || b.Height <= 0)
            {
                Hint.Margin = new Thickness(0, 72, 0, 0);
                return;
            }
            // Margins box the primary monitor; HorizontalAlignment=Center centers the pill in it.
            double sx = rootW / b.Width, sy = rootH / b.Height;
            double left = (primary.Bounds.X - b.X) * sx;
            double right = Math.Max(0, rootW - (primary.Bounds.X - b.X + primary.Bounds.Width) * sx);
            double topY = (primary.Bounds.Y - b.Y) * sy + 72;
            Hint.Margin = new Thickness(left, topY, right, 0);
        }
        catch { Hint.Margin = new Thickness(0, 72, 0, 0); }
    }

    private AppWindow GetAppWindowForCurrentWindow()
    {
        var id = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
        return AppWindow.GetFromWindowId(id);
    }

    private void ConfigureAsOverlay()
    {
        if (_appWindow.Presenter is OverlappedPresenter op)
        {
            op.SetBorderAndTitleBar(false, false);
            op.IsResizable = false;
            op.IsMaximizable = false;
            op.IsMinimizable = false;
            op.IsAlwaysOnTop = true;
        }
        _appWindow.IsShownInSwitchers = false;

        var b = _frame.VirtualBounds;

        // First present is off-screen (-32000) so the black erase is unseen;
        // Uncloak() moves it into place. These APIs take physical pixels.
        _appWindow.MoveAndResize(new RectInt32(OffscreenX, OffscreenY, b.Width, b.Height));
        SetOverlayClientBounds(OffscreenX, OffscreenY, b.Width, b.Height,
            SWP_NOACTIVATE | SWP_SHOWWINDOW);

        SyncXamlSizeToWindowDpi();
        UpdateDimGeometry(null);
    }

    // XAML sizes are DIPs of the window's current DPI. The window adopts the DPI of the monitor it
    // mostly covers, which changes when it moves from the off-screen spot onto the desktop.
    private void SyncXamlSizeToWindowDpi()
    {
        if (_frame == null) return;
        var b = _frame.VirtualBounds;
        if (b.Width <= 0 || b.Height <= 0) return;
        // XAML lays out in its own scale, which can lag the window's DPI until XamlRoot.Changed.
        var dpiScale = Content?.XamlRoot?.RasterizationScale ?? GetDpiForWindow(_hwnd) / 96.0;
        if (dpiScale <= 0) dpiScale = 1.0;
        double w = b.Width / dpiScale, h = b.Height / dpiScale;
        SetIfChanged(RootGrid, FrameworkElement.WidthProperty, w);
        SetIfChanged(RootGrid, FrameworkElement.HeightProperty, h);
        SetIfChanged(FrozenImage, FrameworkElement.WidthProperty, w);
        SetIfChanged(FrozenImage, FrameworkElement.HeightProperty, h);
    }

    // Width/Height start as NaN (auto); NaN compares unequal to everything, so test it explicitly.
    private static void SetIfChanged(FrameworkElement element, DependencyProperty property, double value)
    {
        var current = (double)element.GetValue(property);
        if (double.IsNaN(current) || Math.Abs(current - value) > 0.01) element.SetValue(property, value);
    }

    private void SetOverlayClientBounds(int clientX, int clientY, int clientWidth, int clientHeight, uint flags)
    {
        int outerX = clientX, outerY = clientY;
        int outerWidth = clientWidth, outerHeight = clientHeight;
        for (int pass = 0; pass < 2; pass++)
        {
            SetWindowPos(_hwnd, HWND_TOPMOST, outerX, outerY, outerWidth, outerHeight, flags);
            if (!GetClientRect(_hwnd, out var client)) return;
            var origin = new WIN32POINT();
            if (!ClientToScreen(_hwnd, ref origin)) return;

            int width = client.right - client.left;
            int height = client.bottom - client.top;
            int dx = clientX - origin.X;
            int dy = clientY - origin.Y;
            int dw = clientWidth - width;
            int dh = clientHeight - height;
            if (dx == 0 && dy == 0 && dw == 0 && dh == 0) return;

            outerX += dx;
            outerY += dy;
            outerWidth += dw;
            outerHeight += dh;
        }
        SetWindowPos(_hwnd, HWND_TOPMOST, outerX, outerY, outerWidth, outerHeight, flags);
    }

    private void DisableDwmDecorations()
    {
        try
        {
            // Cloak until the first XAML composition lands, else DWM shows the
            // default opaque surface (black flash) for one frame.
            int cloak = 1;
            DwmSetWindowAttribute(_hwnd, DWMWA_CLOAK, ref cloak, sizeof(int));

            int donotround = 1;
            DwmSetWindowAttribute(_hwnd, 33, ref donotround, sizeof(int));

            int ncDisabled = 1;
            DwmSetWindowAttribute(_hwnd, 2, ref ncDisabled, sizeof(int));

            int borderColor = unchecked((int)DWMWA_COLOR_NONE);
            DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));

            // Set window style to remove all borders. Keep WS_EX_LAYERED —
            // it is what suppresses the black first-frame erase.
            SetWindowLong(_hwnd, GWL_STYLE, WS_POPUP);
            SetWindowLong(_hwnd, GWL_EXSTYLE, WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED);

            // Force Windows to recalculate the non-client area after style changes.
            // Without SWP_FRAMECHANGED the old border geometry stays active and blocks hits.
            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Clipsy] Overlay DWM disable failed: {ex.Message}");
        }
    }

    private void OnActivated(object sender, WindowActivatedEventArgs e)
    {
        if (_closed) return;
        if (e.WindowActivationState == WindowActivationState.Deactivated)
        {
            OnOverlayDeactivated();
            return;
        }

        if (FrozenImage.Source == null && _frame.PixelWidth > 0) TryLoadFrozenImage();
        // Focus can come back after another app took it; keep the user's text entry.
        if (_activeTextBox != null) _activeTextBox.Focus(FocusState.Programmatic);
        else RootGrid.Focus(FocusState.Programmatic);
        RefreshOverlayVisuals();

        if (string.Equals(
                Environment.GetEnvironmentVariable("CLIPSY_DRAW_SURFACE_TEST"),
                "1",
                StringComparison.Ordinal))
        {
            EnsureDrawingSurface();
            _drawing.Add(new RectangleElement
            {
                Bounds = new Rect(20, 20, 80, 50),
                Color = Microsoft.UI.Colors.Red,
                Thickness = 2,
            });
            DispatcherQueue.TryEnqueue(() =>
            {
                _drawing.ClearAll();
                ReleaseDrawingSurface();
            });
        }
    }

    // Another app can take the foreground mid-gesture (a game grabbing focus under load)
    // without a PointerCaptureLost; finish the gesture so the selection and toolbars
    // aren't left half-built, and drop the hold-to-eyedrop whose key-up we won't see.
    private void OnOverlayDeactivated()
    {
        if (_tempEyedropper) ExitTempEyedropper(pick: false);
        _eyedropperSuppressed = false;
        if (_mode == InteractionMode.Idle) return;
        FinishPointerInteraction(_lastPointerPos);
        try { RootGrid.ReleasePointerCaptures(); } catch { }
    }

    // Re-applies the current selection, dim hole, handles and toolbars, and repaints
    // the drawings. Activation used to reset the dim to "nothing selected".
    private void RefreshOverlayVisuals()
    {
        if (_mode != InteractionMode.Idle) return; // an active drag keeps updating itself
        if (_hasSelection) UpdateSelectionVisual();
        else UpdateDimGeometry(null);
        if (_revealed) _drawing.InvalidateCommitted();
    }

    // A game switching display mode or the DPI can move or resize the overlay while it's
    // open; put it back over the frozen frame so the selection and toolbars stay on screen.
    private int _refitCount;
    private void OnOverlayAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidPositionChange && !args.DidSizeChange) return;
        if (!_revealed || _closed) return;
        DispatcherQueue.TryEnqueue(RefitToFrame);
    }

    private void RefitToFrame()
    {
        if (!_revealed || _closed || _frame is not { PixelWidth: > 0 } || !IsWindowVisible(_hwnd)) return;
        var b = _frame.VirtualBounds;
        var origin = new WIN32POINT();
        if (!GetClientRect(_hwnd, out var client) || !ClientToScreen(_hwnd, ref origin)) return;
        bool fits = origin.X == b.X && origin.Y == b.Y
            && client.right - client.left == b.Width && client.bottom - client.top == b.Height;
        if (!fits)
        {
            // Don't fight the system forever if it keeps overriding the placement.
            if (++_refitCount > 8) return;
            Diagnostics.LogInBackground($"Overlay moved while open to {origin.X},{origin.Y} " +
                $"{client.right - client.left}x{client.bottom - client.top}; restoring {b.X},{b.Y} {b.Width}x{b.Height}");
            SetOverlayClientBounds(b.X, b.Y, b.Width, b.Height, SWP_NOACTIVATE | SWP_NOZORDER);
        }
        SyncXamlSizeToWindowDpi();
        RefreshOverlayVisuals();
    }

    private bool _cloaked = true;
    private volatile bool _revealed;
    private bool _closed;
    private const int DWMWA_CLOAK = 13;
    private const int DWMWA_BORDER_COLOR = 34;
    private const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;

    private void Uncloak()
    {
        if (!_cloaked) return;
        _cloaked = false;
        // Move into place but stay cloaked: the move makes DWM repaint the
        // redirection surface black until the next present. Reveal a few ticks later.
        var b = _frame.VirtualBounds;
        SetOverlayClientBounds(b.X, b.Y, b.Width, b.Height, SWP_NOACTIVATE);
        SyncXamlSizeToWindowDpi();
        PositionHintOnPrimaryScreen();
        int ticksAfterMove = 0;
        int session = _session;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnPostMoveTick;
        void OnPostMoveTick(object? s, object e)
        {
            // Dismissed or reopened meanwhile: this reveal belongs to a capture that's gone.
            if (session != _session || _closed || _waitingForPresentation)
            {
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnPostMoveTick;
                return;
            }
            ticksAfterMove++;
            if (ticksAfterMove == 2)
            {
                StripLayered();
                return;
            }
            if (ticksAfterMove < 3) return;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnPostMoveTick;
            _ = RevealAfterCompositionAsync(session);
        }
    }

    private void StripLayered()
    {
        if ((GetWindowLong(_hwnd, GWL_EXSTYLE) & WS_EX_LAYERED) == 0) return;
        // Strip WS_EX_LAYERED while cloaked: a full-screen layered window takes
        // DWM's slow path and caps FPS on high-refresh monitors.
        SetWindowLong(_hwnd, GWL_EXSTYLE, WS_EX_TOPMOST | WS_EX_TOOLWINDOW);
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    private void CompleteReveal()
    {
        if (_revealed) return;
        int cloak = 0;
        Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(_hwnd, DWMWA_CLOAK, ref cloak, sizeof(int)));
        // Shown with NOACTIVATE, so grab foreground/focus explicitly once visible.
        Activate();
        ForceForeground(_hwnd);
        RootGrid.Focus(FocusState.Programmatic);
        _revealed = true;
        // Force a GPU redraw now the window is visible: a ClearAll invalidate
        // issued while hidden is dropped, leaving last capture's drawings.
        _drawing?.InvalidateCommitted();
        CaptureOverlayHost.OnRevealed(this, _revealedByWatchdog);
    }

    // If XAML ticks stall, finish positioning but still wait for the compositor.
    private async Task WatchForStalledRevealAsync(int session)
    {
        await Task.Delay(450);
        if (_revealed || _closed || _waitingForPresentation || session != _session) return;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnFirstFrames;
        _revealedByWatchdog = true;
        _cloaked = false;
        var b = _frame.VirtualBounds;
        SetOverlayClientBounds(b.X, b.Y, b.Width, b.Height, SWP_NOACTIVATE);
        SyncXamlSizeToWindowDpi();
        PositionHintOnPrimaryScreen();
        StripLayered();
        await RevealAfterCompositionAsync(session);
    }

    // Cloak instantly before Close(): tearing down while visible paints the
    // black redirection surface for a frame (the flash on cancel/save).
    internal void HideForClose()
    {
        _closed = true;
        try
        {
            int cloak = 1;
            DwmSetWindowAttribute(_hwnd, DWMWA_CLOAK, ref cloak, sizeof(int));
        }
        catch { }
    }

    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateDimGeometry(_hasSelection ? _selectionRect : null);
        if (!_hasSelection) PositionHintOnPrimaryScreen();
    }

    // WinUI 3 retains the Window after Close; null heavy fields so they collect.
    private void OnOverlayClosed(object sender, WindowEventArgs e)
    {
        _closed = true;
        // A reveal still pending (closed before the first frames) must not run on the torn-down window.
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnFirstFrames;
        _session++;
        _scanTimer?.Stop();
        _hoverTimer?.Stop();
        if (_selectionRenderHooked)
        {
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnSelectionRenderTick;
            _selectionRenderHooked = false;
        }

        _eyedropperPixels = null;

        try
        {
            FrozenImage.Source = null;
            MagBrush.ImageSource = null;
            _magBitmap = null;
            DrawingCanvas.Children.Clear();
            CursorPreviewLayer.Children.Clear();
            // Win2D is created lazily; release the GPU surface if drawing was used.
            try { ReleaseDrawingSurface(); } catch { }
            RootGrid.Children.Clear();
            this.Content = null;
        }
        catch { }

        _frame = null!;
    }

    private void TryLoadFrozenImage()
    {
        try
        {
            // Raw BGRA straight into the WriteableBitmap; BitmapImage decodes async.
            var wb = _desktopBitmap;
            if (wb == null || wb.PixelWidth != _frame.PixelWidth || wb.PixelHeight != _frame.PixelHeight)
                wb = _desktopBitmap = new WriteableBitmap(_frame.PixelWidth, _frame.PixelHeight);
            using (var dst = wb.PixelBuffer.AsStream())
                dst.Write(_frame.PixelBytes, 0, _frame.PixelBytes.Length);
            wb.Invalidate();
            FrozenImage.Source = wb;
            SyncXamlSizeToWindowDpi();
        }
        catch (Exception ex)
        {
            FrozenImage.Source = null;
            Diagnostics.Log("FrozenImage sync load failed", ex);
        }
    }

    // Derive capture scale from the frozen frame and actual XAML surface.
    private double DpiScale
    {
        get
        {
            double logicalWidth = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : RootGrid.Width;
            if (logicalWidth > 0 && _frame != null && _frame.PixelWidth > 0)
                return _frame.PixelWidth / logicalWidth;
            return Content?.XamlRoot?.RasterizationScale ?? 1.0;
        }
    }

    // ---------- Win32 interop ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct CLIENTRECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32POINT { public int X, Y; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out CLIENTRECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref WIN32POINT lpPoint);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern uint GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, uint dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    // AttachThreadInput bypasses the foreground lock that makes a bare
    // SetForegroundWindow fail, so the overlay reliably gets keyboard focus.
    private static void ForceForeground(IntPtr hwnd)
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            uint fgThread = GetWindowThreadProcessId(fg, out _);
            uint thisThread = GetCurrentThreadId();
            bool attached = fgThread != 0 && fgThread != thisThread
                && AttachThreadInput(fgThread, thisThread, true);
            SetForegroundWindow(hwnd);
            BringWindowToTop(hwnd);
            if (attached) AttachThreadInput(fgThread, thisThread, false);
            if (GetForegroundWindow() != hwnd) Diagnostics.LogInBackground("Overlay did not get foreground; keys go to the previous window");
        }
        catch { SetForegroundWindow(hwnd); }
    }

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint LWA_ALPHA = 0x00000002;

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    private const int SW_HIDE = 0;

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    // Off-screen warm-up position for the first (black-erase) present.
    private const int OffscreenX = -32000;
    private const int OffscreenY = -32000;
    private const uint SWP_NOACTIVATE   = 0x0010;
    private const uint SWP_SHOWWINDOW   = 0x0040;
    private const uint SWP_NOMOVE       = 0x0002;
    private const uint SWP_NOSIZE       = 0x0001;
    private const uint SWP_NOZORDER     = 0x0004;
    private const uint SWP_FRAMECHANGED = 0x0020;
}
