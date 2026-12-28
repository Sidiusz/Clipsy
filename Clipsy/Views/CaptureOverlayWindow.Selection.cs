using Clipsy.Drawing;
using Clipsy.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Point = Windows.Foundation.Point;
using Rect = Windows.Foundation.Rect;

namespace Clipsy.Views;

public sealed partial class CaptureOverlayWindow
{
    // ---------- Handles ----------

    private void BuildHandles()
    {
        var accent = ThemeService.GetBrush("ClipsyAccentBrush");
        for (int i = 0; i < 8; i++)
        {
            var r = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Width = HandleSize,
                Height = HandleSize,
                Fill = new SolidColorBrush(Microsoft.UI.Colors.White),
                Stroke = accent,
                StrokeThickness = 1,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            HandlesLayer.Children.Add(r);
            _handleVisuals.Add(r);
        }
    }

    /// <summary>Anchor positions in selection-local coords, clamped so the handle
    /// stays visible when the selection touches a screen edge.</summary>
    private (double X, double Y, HandlePos H)[] GetClampedAnchors()
    {
        double w = _selectionRect.Width, h = _selectionRect.Height;
        var raw = new (double X, double Y, HandlePos H)[]
        {
            (0, 0, HandlePos.TL), (w / 2, 0, HandlePos.T), (w, 0, HandlePos.TR),
            (w, h / 2, HandlePos.R),
            (w, h, HandlePos.BR), (w / 2, h, HandlePos.B), (0, h, HandlePos.BL),
            (0, h / 2, HandlePos.L),
        };
        double rootW = RootGrid.ActualWidth;
        double rootH = RootGrid.ActualHeight;
        double margin = HandleSize / 2 + 2;
        var result = new (double X, double Y, HandlePos H)[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            double rx = _selectionRect.X + raw[i].X;
            double ry = _selectionRect.Y + raw[i].Y;
            rx = System.Math.Clamp(rx, margin, System.Math.Max(margin, rootW - margin));
            ry = System.Math.Clamp(ry, margin, System.Math.Max(margin, rootH - margin));
            result[i] = (rx - _selectionRect.X, ry - _selectionRect.Y, raw[i].H);
        }
        return result;
    }

    private void PositionHandles()
    {
        if (!_hasSelection)
        {
            foreach (var hv in _handleVisuals) hv.Visibility = Visibility.Collapsed;
            return;
        }
        var anchors = GetClampedAnchors();
        // On the same physical pixels as the snapped border, else handles jitter against it while resizing.
        double scale = DpiScale > 0 ? DpiScale : 1.0;
        var visual = SnapRectToPhysicalPixels(_selectionRect);
        for (int i = 0; i < 8; i++)
        {
            double left = _selectionRect.X + anchors[i].X - HandleSize / 2;
            double top = _selectionRect.Y + anchors[i].Y - HandleSize / 2;
            Canvas.SetLeft(_handleVisuals[i], System.Math.Round(left * scale) / scale - visual.X);
            Canvas.SetTop(_handleVisuals[i], System.Math.Round(top * scale) / scale - visual.Y);
            _handleVisuals[i].Visibility = Visibility.Visible;
        }
    }

    private bool TryGetHandle(Point rootPos, out HandlePos handle)
    {
        handle = HandlePos.TL;
        if (!_hasSelection) return false;
        var local = new Point(rootPos.X - _selectionRect.X, rootPos.Y - _selectionRect.Y);
        double half = HandleSize / 2 + HandleHitInflate;
        foreach (var a in GetClampedAnchors())
        {
            if (System.Math.Abs(local.X - a.X) <= half && System.Math.Abs(local.Y - a.Y) <= half)
            {
                handle = a.H;
                return true;
            }
        }
        return false;
    }

    // ---------- Selection / drawing helpers ----------

    private bool IsInsideSelection(Point p)
    {
        return _hasSelection
            && p.X >= _selectionRect.X && p.X <= _selectionRect.X + _selectionRect.Width
            && p.Y >= _selectionRect.Y && p.Y <= _selectionRect.Y + _selectionRect.Height;
    }

    private Point ToCanvas(Point root) => new(root.X - _selectionRect.X, root.Y - _selectionRect.Y);

    private static Rect MakeRect(Point a, Point b)
    {
        double x = System.Math.Min(a.X, b.X);
        double y = System.Math.Min(a.Y, b.Y);
        double w = System.Math.Abs(a.X - b.X);
        double h = System.Math.Abs(a.Y - b.Y);
        return new Rect(x, y, w, h);
    }

    // The selection must stay on the captured frame; pixels outside it don't exist.
    private Rect ClampToRoot(Rect r)
    {
        double gw = RootGrid.ActualWidth, gh = RootGrid.ActualHeight;
        if (!(gw > 0) || !(gh > 0)) return r;
        double left = System.Math.Clamp(r.X, 0, gw), top = System.Math.Clamp(r.Y, 0, gh);
        double right = System.Math.Clamp(r.X + r.Width, 0, gw), bottom = System.Math.Clamp(r.Y + r.Height, 0, gh);
        return new Rect(left, top, System.Math.Max(0, right - left), System.Math.Max(0, bottom - top));
    }

    private Rect ResizeFromHandle(Rect baseRect, HandlePos h, Point pos)
    {
        double left = baseRect.X, top = baseRect.Y, right = baseRect.X + baseRect.Width, bottom = baseRect.Y + baseRect.Height;
        switch (h)
        {
            case HandlePos.TL: left = pos.X; top = pos.Y; break;
            case HandlePos.T:  top = pos.Y; break;
            case HandlePos.TR: right = pos.X; top = pos.Y; break;
            case HandlePos.R:  right = pos.X; break;
            case HandlePos.BR: right = pos.X; bottom = pos.Y; break;
            case HandlePos.B:  bottom = pos.Y; break;
            case HandlePos.BL: left = pos.X; bottom = pos.Y; break;
            case HandlePos.L:  left = pos.X; break;
        }
        if (right < left) (left, right) = (right, left);
        if (bottom < top) (top, bottom) = (bottom, top);
        return ClampToRoot(new Rect(left, top, right - left, bottom - top));
    }

    private void UpdateSelectionVisual()
    {
        if (_selectionRect.Width <= 0 || _selectionRect.Height <= 0)
        {
            SelectionLayer.Visibility = Visibility.Collapsed;
            UpdateDimGeometry(null);
            PositionToolbars();
            return;
        }

        SelectionLayer.Visibility = Visibility.Visible;
        // Position via render transform, not Margin: Margin invalidates the whole
        // RootGrid layout per pointer move (the main FPS killer on 1440p+).
        var visualRect = SnapRectToPhysicalPixels(_selectionRect);
        SelectionTranslate.X = visualRect.X;
        SelectionTranslate.Y = visualRect.Y;

        double pixel = 1.0 / (DpiScale > 0 ? DpiScale : 1.0);
        double halfPixel = pixel / 2.0;
        SelectionBorder.StrokeThickness = pixel;
        Canvas.SetLeft(SelectionBorder, halfPixel);
        Canvas.SetTop(SelectionBorder, halfPixel);
        SelectionBorder.Width = System.Math.Max(0, visualRect.Width - pixel);
        SelectionBorder.Height = System.Math.Max(0, visualRect.Height - pixel);

        PositionHandles();
        UpdateDimGeometry(_selectionRect);
        PositionToolbars();
    }

    private void UpdateDimGeometry(Rect? hole)
    {
        double w = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : RootGrid.Width;
        double h = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : RootGrid.Height;
        if (w <= 0) w = _frame.PixelWidth / DpiScale;
        if (h <= 0) h = _frame.PixelHeight / DpiScale;

        double pixel = 1.0 / (DpiScale > 0 ? DpiScale : 1.0);
        if (!(hole.HasValue && hole.Value.Width > 0 && hole.Value.Height > 0))
        {
            SetBand(DimTop, -pixel, -pixel, w + 2 * pixel, h + 2 * pixel);
            SetBand(DimBottom, 0, 0, 0, 0);
            SetBand(DimLeft, 0, 0, 0, 0);
            SetBand(DimRight, 0, 0, 0, 0);
            return;
        }

        var r = SnapRectToPhysicalPixels(hole.Value);
        double left = System.Math.Clamp(r.X, 0, w);
        double top = System.Math.Clamp(r.Y, 0, h);
        double right = System.Math.Clamp(r.X + r.Width, 0, w);
        double bottom = System.Math.Clamp(r.Y + r.Height, 0, h);

        // Overscan only the outer viewport edges by one physical pixel.
        SetBand(DimTop, -pixel, -pixel, w + 2 * pixel, top + pixel);
        SetBand(DimBottom, -pixel, bottom, w + 2 * pixel, h - bottom + pixel);
        SetBand(DimLeft, -pixel, top, left + pixel, bottom - top);
        SetBand(DimRight, right, top, w - right + pixel, bottom - top);
    }

    private Rect SnapRectToPhysicalPixels(Rect r)
    {
        double scale = DpiScale > 0 ? DpiScale : 1.0;
        double left = System.Math.Round(r.X * scale) / scale;
        double top = System.Math.Round(r.Y * scale) / scale;
        double right = System.Math.Round((r.X + r.Width) * scale) / scale;
        double bottom = System.Math.Round((r.Y + r.Height) * scale) / scale;
        return new Rect(left, top, System.Math.Max(0, right - left), System.Math.Max(0, bottom - top));
    }

    private static void SetBand(Microsoft.UI.Xaml.Shapes.Rectangle band, double x, double y, double w, double h)
    {
        w = System.Math.Max(0, w);
        h = System.Math.Max(0, h);
        if (w <= 0 || h <= 0)
        {
            band.Visibility = Visibility.Collapsed;
            return;
        }

        band.RenderTransform = null;
        band.Width = w;
        band.Height = h;
        Canvas.SetLeft(band, x);
        Canvas.SetTop(band, y);
        band.Visibility = Visibility.Visible;
    }

    // ---------- Per-frame coalescing ----------

    // Pointer events outpace the compositor (high-polling mice); batch selection
    // visual work to one pass per CompositionTarget.Rendering tick.
    private bool _selectionVisualDirty;
    private bool _selectionRenderHooked;

    private void RequestSelectionVisualUpdate()
    {
        _selectionVisualDirty = true;
        if (_selectionRenderHooked) return;
        _selectionRenderHooked = true;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnSelectionRenderTick;
    }

    private void OnSelectionRenderTick(object? sender, object e)
    {
        if (_selectionVisualDirty)
        {
            _selectionVisualDirty = false;
            UpdateSelectionVisual();
            return; // stay hooked while updates keep coming
        }
        // Rehooking costs a frame, which shows as stutter when the pointer pauses for one mid-drag.
        if (_mode is InteractionMode.SelectingNew or InteractionMode.MovingSelection or InteractionMode.ResizingSelection) return;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnSelectionRenderTick;
        _selectionRenderHooked = false;
    }

    // ---------- Toolbars ----------

    // Drag-end corner for "dynamic tool islands" (true = right/bottom).
    private bool _anchorRight = true;
    private bool _anchorBottom = true;

    // Toolbar sizes are stable while dragging; measuring on every pointer
    // move forces extra layout passes. Cached on ShowToolbars.
    private Size _bottomTbSize;
    private Size _rightTbSize;

    private void ShowToolbars()
    {
        BottomToolbar.Visibility = Visibility.Visible;
        RightToolbar.Visibility = Visibility.Visible;
        _bottomTbSize = default;
        _rightTbSize = default;
        PositionToolbars();
    }

    private void HideToolbars()
    {
        BottomToolbar.Visibility = Visibility.Collapsed;
        RightToolbar.Visibility = Visibility.Collapsed;
    }

    private void PositionToolbars()
    {
        if (BottomToolbar.Visibility != Visibility.Visible || !_hasSelection) return;
        if (_bottomTbSize.Width <= 0)
        {
            BottomToolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _bottomTbSize = BottomToolbar.DesiredSize;
        }
        if (_rightTbSize.Width <= 0)
        {
            RightToolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _rightTbSize = RightToolbar.DesiredSize;
        }
        var rootW = RootGrid.ActualWidth;
        var rootH = RootGrid.ActualHeight;

        double bw = _bottomTbSize.Width;
        double bh = _bottomTbSize.Height;
        double rw = _rightTbSize.Width;
        double rh = _rightTbSize.Height;

        double selX = _selectionRect.X;
        double selY = _selectionRect.Y;
        double selR = _selectionRect.X + _selectionRect.Width;
        double selB = _selectionRect.Y + _selectionRect.Height;

        double bx, by, rx, ry;

        // Placement per axis: preferred side outside → opposite side outside →
        // inside the selection. Never lets an island leave the screen.
        double PlaceOutsideOrInside(double prefer, double opposite, double inside, double size, double limit)
        {
            if (prefer >= 8 && prefer + size <= limit - 8) return prefer;
            if (opposite >= 8 && opposite + size <= limit - 8) return opposite;
            return inside;
        }

        if (Clipsy.Services.SettingsService.Instance.Settings.DynamicToolbarIslands)
        {
            // Islands dock to the drag-end corner; flip to the opposite side when
            // there's no room, with inside as last resort.
            bx = _anchorRight ? selR - bw : selX;
            by = PlaceOutsideOrInside(
                prefer:   _anchorBottom ? selB + 12 : selY - bh - 12,
                opposite: _anchorBottom ? selY - bh - 12 : selB + 12,
                inside:   _anchorBottom ? selB - bh - 8 : selY + 8,
                size: bh, limit: rootH);

            rx = PlaceOutsideOrInside(
                prefer:   _anchorRight ? selR + 12 : selX - rw - 12,
                opposite: _anchorRight ? selX - rw - 12 : selR + 12,
                inside:   _anchorRight ? selR - rw - 8 : selX + 8,
                size: rw, limit: rootW);
            ry = _anchorBottom ? selB - rh : selY;
        }
        else
        {
            bx = selX + (_selectionRect.Width - bw) / 2;
            by = PlaceOutsideOrInside(
                prefer:   selB + 12,
                opposite: selY - bh - 12,
                inside:   selB - bh - 8,
                size: bh, limit: rootH);

            ry = selY + (_selectionRect.Height - rh) / 2;
            rx = PlaceOutsideOrInside(
                prefer:   selR + 12,
                opposite: selX - rw - 12,
                inside:   selR - rw - 8,
                size: rw, limit: rootW);
        }

        bx = System.Math.Clamp(bx, 8, System.Math.Max(8, rootW - bw - 8));
        by = System.Math.Clamp(by, 8, System.Math.Max(8, rootH - bh - 8));
        rx = System.Math.Clamp(rx, 8, System.Math.Max(8, rootW - rw - 8));
        ry = System.Math.Clamp(ry, 8, System.Math.Max(8, rootH - rh - 8));

        // Prevent island overlap: slide the horizontal bar past the vertical one,
        // or slide the vertical island up/down if that won't fit.
        if (RectsIntersect(bx, by, bw, bh, rx, ry, rw, rh))
        {
            double leftCand = rx - bw - 8;
            double rightCand = rx + rw + 8;
            bool preferLeft = bx + bw / 2 <= rx + rw / 2;
            if (preferLeft && leftCand >= 8) bx = leftCand;
            else if (rightCand + bw <= rootW - 8) bx = rightCand;
            else if (leftCand >= 8) bx = leftCand;
            else
            {
                double upCand = by - rh - 8;
                double downCand = by + bh + 8;
                bool preferUp = ry + rh / 2 <= by + bh / 2;
                if (preferUp && upCand >= 8) ry = upCand;
                else if (downCand + rh <= rootH - 8) ry = downCand;
                else if (upCand >= 8) ry = upCand;
            }
        }

        Canvas.SetLeft(BottomToolbar, bx);
        Canvas.SetTop(BottomToolbar, by);
        Canvas.SetLeft(RightToolbar, rx);
        Canvas.SetTop(RightToolbar, ry);
    }

    private static bool RectsIntersect(double ax, double ay, double aw, double ah,
                                       double bx, double by, double bw, double bh)
        => ax < bx + bw && bx < ax + aw && ay < by + bh && by < ay + ah;

    private void SelectAll()
    {
        var rect = new Rect(0, 0, RootGrid.ActualWidth, RootGrid.ActualHeight);
        SetSelection(rect);
    }

    private bool SelectMonitorUnderCursor()
    {
        if (!GetCursorPos(out POINT p)) return false;
        foreach (var m in _frame.Monitors)
        {
            if (p.X >= m.Bounds.Left && p.X < m.Bounds.Right
                && p.Y >= m.Bounds.Top && p.Y < m.Bounds.Bottom)
                return SelectMonitor(m);
        }
        return false;
    }

    private bool SelectMonitor(ScreenFreezeService.MonitorInfo monitor)
    {
        var b = _frame.VirtualBounds;
        double gw = RootGrid.ActualWidth, gh = RootGrid.ActualHeight;
        if (gw <= 0 || gh <= 0 || b.Width <= 0 || b.Height <= 0) return false;
        double sx = gw / b.Width, sy = gh / b.Height;
        SetSelection(new Rect(
            (monitor.Bounds.X - b.X) * sx, (monitor.Bounds.Y - b.Y) * sy,
            monitor.Bounds.Width * sx, monitor.Bounds.Height * sy));
        return true;
    }

    // Snap the selection to the monitor under the cursor (double-click empty
    // area); no-op inside an existing selection. Returns true on snap.
    private bool TrySelectMonitorAt(Point pos)
    {
        if (_inOcrMode || _eyedropperActive) return false;
        if (_drawing.Settings.Tool != ToolKind.None) return false;
        if (_hasSelection && IsInsideSelection(pos)) return false;

        var b = _frame.VirtualBounds;
        // Map physical px → RootGrid coords via the grid's own ratio, not
        // GetDpiForWindow/RasterizationScale (they can disagree and misalign).
        double gw = RootGrid.ActualWidth, gh = RootGrid.ActualHeight;
        if (gw <= 0 || gh <= 0 || b.Width <= 0 || b.Height <= 0) return false;
        double sx = gw / b.Width;
        double sy = gh / b.Height;
        foreach (var m in _frame.Monitors)
        {
            double mx = (m.Bounds.X - b.X) * sx;
            double my = (m.Bounds.Y - b.Y) * sy;
            double mw = m.Bounds.Width * sx;
            double mh = m.Bounds.Height * sy;
            if (pos.X >= mx && pos.X <= mx + mw && pos.Y >= my && pos.Y <= my + mh)
                return SelectMonitor(m);
        }
        return false;
    }

    private void ClearSelection()
    {
        _hasSelection = false;
        ResetWindowPick();
        _selectionRect = default;
        HideToolbars();
        UpdateSelectionVisual();
        Hint.Visibility = Visibility.Visible;
        SyncHintToCursor();
    }

    private void SetSelection(Rect rect)
    {
        ResetWindowPick();
        _selectionRect = rect;
        _hasSelection = true;
        Hint.Visibility = Visibility.Collapsed;
        UpdateSelectionVisual();
        ShowToolbars();
    }
}
