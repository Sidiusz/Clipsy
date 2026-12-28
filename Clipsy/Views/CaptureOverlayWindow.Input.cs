using Clipsy.Drawing;
using Clipsy.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;
using Point = Windows.Foundation.Point;
using Rect = Windows.Foundation.Rect;

namespace Clipsy.Views;

public sealed partial class CaptureOverlayWindow
{
    // ---------- Pointer input ----------

    private long _lastClickTick;
    private Point _lastClickPos;
    private Rect[] _moveMonitorBounds = Array.Empty<Rect>();
    private string? _textPreviewMeasureFont;
    private double _textPreviewMeasureSize = -1;
    private double _textPreviewMeasureWidth;
    private double _textPreviewMeasureHeight;
    // The pointer that started the current gesture; a second one (pen + mouse, two fingers)
    // must not feed or end it.
    private uint _gesturePointerId;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_mode != InteractionMode.Idle)
        {
            // Another pointer mid-gesture is ignored; the same one pressing again means its
            // release was missed, so finish that gesture first.
            if (e.Pointer.PointerId != _gesturePointerId)
            {
                e.Handled = true;
                return;
            }
            FinishPointerInteraction(_lastPointerPos);
        }
        _gesturePointerId = e.Pointer.PointerId;
        var cp = e.GetCurrentPoint(RootGrid);
        var pos = cp.Position;
        _lastPointerPos = pos;
        // The first move's history can hold hover samples from before the press.
        _lastStrokeTimestamp = cp.Timestamp;
        bool rmb = cp.Properties.IsRightButtonPressed;
        bool lmb = cp.Properties.IsLeftButtonPressed;

        if (_tempEyedropper && rmb)
        {
            ExitTempEyedropper(pick: false);
            _eyedropperSuppressed = true;
        }
        else if (_eyedropperActive)
        {
            if (lmb)
                ApplyPickedColor(SamplePixel(pos));
            if (_tempEyedropper) ExitTempEyedropper(pick: false);
            else ExitEyedropperMode();
            e.Handled = true;
            return;
        }

        if (_inOcrMode)
        {
            // OCR mode owns the overlay (selection is inside OcrTextBox); ignore
            // clicks elsewhere so they don't paint, move, or open menus.
            return;
        }

        // Move tool: click selects the topmost object under the cursor; clicking
        // the same spot again cycles to the next object beneath it. Drag moves it.
        if (_drawing.Settings.Tool == ToolKind.Move)
        {
            if (lmb) { StartMovePress(pos, e.Pointer); e.Handled = true; }
            return;
        }

        // With a paint tool active the selection is locked: clicks anywhere paint
        // (LMB) or erase (RMB), so drawing outside the rect won't start a new one.
        if (_drawing.Settings.Tool != ToolKind.None)
        {
            if (rmb)
            {
                _mode = InteractionMode.Erasing;
                _drawing.BeginEdit();
                RootGrid.CapturePointer(e.Pointer);
                TryEraseAt(pos);
                e.Handled = true;
                return;
            }
            if (lmb)
            {
                if (IsShapeTool || _drawing.Settings.Tool == ToolKind.Pencil) PositionBrushPreview(pos);
                StartToolPress(pos, e.Pointer);
                e.Handled = true;
                return;
            }
            return;
        }

        if (rmb) return; // let RightTapped surface the overlay context menu

        if (!lmb) return;

        // Only a double-click snaps to the monitor under the cursor.
        long nowTick = Environment.TickCount64;
        bool isDouble = _lastClickTick != 0 && nowTick - _lastClickTick <= GetDoubleClickTime()
            && System.Math.Abs(pos.X - _lastClickPos.X) < 8
            && System.Math.Abs(pos.Y - _lastClickPos.Y) < 8;
        _lastClickTick = nowTick;
        _lastClickPos = pos;
        if (isDouble)
        {
            _lastClickTick = 0; // consume so a triple-click doesn't re-trigger
            // Grab a committed text element to reposition it (no tool active).
            if (TryGrabText(pos, e.Pointer))
            {
                e.Handled = true;
                return;
            }
            if (TrySelectMonitorAt(pos))
            {
                e.Handled = true;
                return;
            }
        }

        if (_hasSelection && TryGetHandle(pos, out var hp))
        {
            _mode = InteractionMode.ResizingSelection;
            _activeHandle = hp;
            // Like a new selection: moving the toolbars every frame is what makes resizing heavy.
            HideToolbars();
            _selectionAtDragStart = _selectionRect;
            _dragStart = pos;
            RootGrid.CapturePointer(e.Pointer);
            return;
        }

        if (_hasSelection && IsInsideSelection(pos))
        {
            _mode = InteractionMode.MovingSelection;
            _moveMonitorBounds = _frame.Monitors.Select(m => ToRoot(m.Bounds)).ToArray();
            _selectionAtDragStart = _selectionRect;
            _dragStart = pos;
            RootGrid.CapturePointer(e.Pointer);
            return;
        }

        _dragStart = pos;
        // A single click never selects a window or creates a region. Wait for
        // a drag regardless of whether a selection already exists.
        _mode = InteractionMode.PendingSelection;
        RootGrid.CapturePointer(e.Pointer);
    }

    private void BeginNewSelection()
    {
        _mode = InteractionMode.SelectingNew;
        _hasSelection = false;
        ResetWindowPick();
        _selectionRect = new Rect(_dragStart.X, _dragStart.Y, 0, 0);
        // Old islands must not linger frozen in place while a new region is dragged.
        HideToolbars();
        UpdateSelectionVisual();
        Hint.Visibility = Visibility.Collapsed;
    }

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_mode != InteractionMode.Idle && e.Pointer.PointerId != _gesturePointerId) return;
        var pos = e.GetCurrentPoint(RootGrid).Position;
        _lastPointerPos = pos;

        if (!_hasSelection && Hint.Visibility == Visibility.Visible)
            UpdateHintProximity(pos);

        // Hold the configured modifier over a draw tool to temporarily eyedrop;
        // releasing it (or clicking) picks the colour and returns to drawing.
        if (!_inOcrMode && _drawing.Settings.Tool != ToolKind.None && _activeTextBox == null)
        {
            bool mod = IsEyedropperModifierDown()
                && !(IsShapeTool && (IsEyedropperModifierKey(VirtualKey.Shift)
                    || IsEyedropperModifierKey(VirtualKey.LeftShift) || IsEyedropperModifierKey(VirtualKey.RightShift)));
            if (!mod) _eyedropperSuppressed = false;
            if (mod && !_eyedropperSuppressed && _mode == InteractionMode.Idle && !_tempEyedropper && !_eyedropperActive)
                EnterTempEyedropper();
            else if (!mod && _tempEyedropper) { ExitTempEyedropper(pick: true); return; }
        }

        if (_eyedropperActive)
        {
            QueueMagnifierUpdate(pos);
            return;
        }
        if (_drawing.Settings.Tool is ToolKind.Pencil or ToolKind.Rectangle or ToolKind.Ellipse or ToolKind.Line or ToolKind.Arrow)
        {
            _textPreview.Visibility = Visibility.Collapsed;
            if (_mode != InteractionMode.DrawingRect) PositionBrushPreview(pos);
        }
        else if (_drawing.Settings.Tool == ToolKind.Text && _activeTextBox == null)
        {
            _pencilPreview.Visibility = Visibility.Collapsed;
            _textPreview.Visibility = Visibility.Visible;
            EnsureTextPreviewMetrics();
            var local = new Point(pos.X - SelectionTranslate.X, pos.Y - SelectionTranslate.Y);
            Canvas.SetLeft(_textPreview, local.X - _textPreviewMeasureWidth / 2);
            Canvas.SetTop(_textPreview, local.Y - _textPreviewMeasureHeight / 2);
        }
        else
        {
            _pencilPreview.Visibility = Visibility.Collapsed;
            _textPreview.Visibility = Visibility.Collapsed;
        }

        switch (_mode)
        {
            case InteractionMode.PendingSelection:
                if (!SelectionGesture.IsDrag(_dragStart, pos)) break;
                BeginNewSelection();
                goto case InteractionMode.SelectingNew;
            case InteractionMode.SelectingNew:
                _selectionRect = MakeRect(_dragStart, pos);
                // Coalesce to one visual update per composition frame, else
                // high-polling mice trigger dozens of layout passes per frame.
                RequestSelectionVisualUpdate();
                break;
            case InteractionMode.MovingSelection:
            {
                _selectionRect = MonitorSelectionBounds.Move(_selectionAtDragStart,
                    _selectionAtDragStart.X + pos.X - _dragStart.X,
                    _selectionAtDragStart.Y + pos.Y - _dragStart.Y,
                    new Rect(0, 0, RootGrid.ActualWidth, RootGrid.ActualHeight),
                    _moveMonitorBounds);
                if (_selectionRect != _selectionAtDragStart) ClearSelectedWindow();
                RequestSelectionVisualUpdate();
                break;
            }
            case InteractionMode.ResizingSelection:
                _selectionRect = ResizeFromHandle(_selectionAtDragStart, _activeHandle, pos);
                if (_selectionRect != _selectionAtDragStart) ClearSelectedWindow();
                RequestSelectionVisualUpdate();
                break;
            case InteractionMode.DrawingStroke:
                AppendStrokeHistory(e, pos);
                break;
            case InteractionMode.DrawingRect:
                UpdateActiveShape(pos, (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0);
                break;
            case InteractionMode.Erasing:
                TryEraseAt(pos);
                break;
            case InteractionMode.MovingText:
                if (_movingText != null)
                {
                    double nx = pos.X - _movingTextGrab.X;
                    double ny = pos.Y - _movingTextGrab.Y;
                    _movingText.Position = new Point(nx, ny);
                    _drawing.InvalidateCommitted();
                }
                break;
            case InteractionMode.MovingElement:
                _drawing.MoveSelected(pos.X - _moveLastPos.X, pos.Y - _moveLastPos.Y);
                _moveLastPos = pos;
                break;
        }
    }

    private void EnsureTextPreviewMetrics()
    {
        string font = _drawing.Settings.TextFont;
        double size = _drawing.Settings.TextSize;
        if (string.Equals(_textPreviewMeasureFont, font, System.StringComparison.Ordinal) &&
            _textPreviewMeasureSize == size)
            return;

        _textPreview.FontSize = size;
        try { _textPreview.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(font); }
        catch { /* keep the current family */ }

        (_textPreviewMeasureWidth, _textPreviewMeasureHeight) =
            MeasureText(_textPreview.Text, size, _textPreview.FontFamily);
        _textPreviewMeasureFont = font;
        _textPreviewMeasureSize = size;
    }

    // ---------- Move committed text (double-click) ----------

    private TextElement? _movingText;
    private Point _movingTextGrab;
    private Point _movingTextStart;

    // ---------- Move tool (any object) ----------

    private System.Collections.Generic.List<DrawElement>? _moveStack;
    private int _moveCycleIndex;
    private Point _moveHitPoint;
    private Point _moveLastPos;
    private Point _moveStartPos;

    private void StartMovePress(Point pos, Pointer pointer)
    {
        const double r = 6.0;
        var hits = _drawing.HitTestAll(pos, r);
        if (hits.Count == 0)
        {
            _drawing.SetSelected(null); // click empty space → deselect
            _moveStack = null;
            return;
        }

        // Same spot as last click → cycle to the next object beneath; new spot →
        // select the topmost.
        bool samePoint = _moveStack != null
            && System.Math.Abs(pos.X - _moveHitPoint.X) < 6
            && System.Math.Abs(pos.Y - _moveHitPoint.Y) < 6;
        if (samePoint && _drawing.Selected != null)
        {
            _moveStack = hits;
            _moveCycleIndex = (_moveCycleIndex + 1) % hits.Count;
        }
        else
        {
            _moveStack = hits;
            _moveCycleIndex = 0;
            _moveHitPoint = pos;
        }

        _drawing.SetSelected(hits[_moveCycleIndex]);
        _mode = InteractionMode.MovingElement;
        _moveLastPos = pos;
        _moveStartPos = pos;
        RootGrid.CapturePointer(pointer);
    }

    private bool TryGrabText(Point pos, Pointer pointer)
    {
        if (_drawing.Settings.Tool != ToolKind.None) return false;
        for (int i = _drawing.Elements.Count - 1; i >= 0; i--)
        {
            if (_drawing.Elements[i] is TextElement te && te.HitTest(pos, 4))
            {
                _mode = InteractionMode.MovingText;
                _movingText = te;
                _movingTextStart = te.Position;
                _movingTextGrab = new Point(pos.X - te.Position.X, pos.Y - te.Position.Y);
                RootGrid.CapturePointer(pointer);
                return true;
            }
        }
        return false;
    }

    private void OnRootPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_mode != InteractionMode.Idle && e.Pointer.PointerId != _gesturePointerId) return;
        var pos = e.GetCurrentPoint(RootGrid).Position;
        _lastPointerPos = pos;
        // Under lag the release event carries the stroke's last samples.
        if (_mode == InteractionMode.DrawingStroke) AppendStrokeHistory(e, pos);
        // Commit the displayed shape. Resampling Shift here could change its
        // proportions/angle after the final preview, especially with queued input.
        FinishPointerInteraction(pos);
        // After the mode reset: releasing capture raises PointerCaptureLost synchronously.
        RootGrid.ReleasePointerCapture(e.Pointer);
    }

    // Win key, UAC or a touch cancel steal capture mid-drag; finish instead of leaving the mode stuck.
    private void OnRootPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_mode == InteractionMode.Idle) return;
        FinishPointerInteraction(_lastPointerPos);
    }

    private void FinishPointerInteraction(Point pos)
    {
        if (_mode == InteractionMode.PendingSelection)
        {
            // No visual or selection state changes for an outside click,
            // including small pointer jitter and capture cancellation.
            if (!SelectionGesture.IsDrag(_dragStart, pos))
            {
                _mode = InteractionMode.Idle;
                return;
            }
            // The release can carry movement for which no move event arrived.
            BeginNewSelection();
        }
        // A drag is not the first click of a double-click, even if the next
        // press lands near where that drag started.
        if (_mode is InteractionMode.SelectingNew or InteractionMode.MovingSelection or InteractionMode.ResizingSelection
            && SelectionGesture.IsDrag(_dragStart, pos))
            _lastClickTick = 0;
        switch (_mode)
        {
            case InteractionMode.SelectingNew:
            {
                var rect = ClampToRoot(MakeRect(_dragStart, pos));
                ResetWindowPick();
                // Dragged back to the start or into a sliver: nothing to crop.
                if (!SelectionGesture.IsUsable(rect))
                {
                    ClearSelection();
                    break;
                }
                _selectionRect = rect;
                _hasSelection = true;
                // Dynamic islands anchor to the corner where the drag ended.
                _anchorRight = pos.X >= _dragStart.X;
                _anchorBottom = pos.Y >= _dragStart.Y;
                UpdateSelectionVisual();
                ShowToolbars();
                ShowSelectedWindowBadge();
                break;
            }
            case InteractionMode.MovingSelection:
                UpdateSelectionVisual();
                break;
            case InteractionMode.ResizingSelection:
                if (!SelectionGesture.IsUsable(_selectionRect)) _selectionRect = _selectionAtDragStart;
                ShowToolbars();
                // Re-anchor to the dragged handle's corner/edge.
                switch (_activeHandle)
                {
                    case HandlePos.TL: _anchorRight = false; _anchorBottom = false; break;
                    case HandlePos.T:  _anchorBottom = false; break;
                    case HandlePos.TR: _anchorRight = true;  _anchorBottom = false; break;
                    case HandlePos.R:  _anchorRight = true;  break;
                    case HandlePos.BR: _anchorRight = true;  _anchorBottom = true;  break;
                    case HandlePos.B:  _anchorBottom = true; break;
                    case HandlePos.BL: _anchorRight = false; _anchorBottom = true;  break;
                    case HandlePos.L:  _anchorRight = false; break;
                }
                UpdateSelectionVisual();
                break;
            case InteractionMode.DrawingStroke:
                FinishStroke();
                break;
            case InteractionMode.DrawingRect:
                FinishActiveShape();
                PositionBrushPreview(pos);
                break;
            case InteractionMode.Erasing:
                _drawing.EndEdit();
                break;
            case InteractionMode.MovingText:
                if (_movingText != null)
                    _drawing.RecordMove(_movingText, _movingText.Position.X - _movingTextStart.X,
                        _movingText.Position.Y - _movingTextStart.Y);
                _movingText = null;
                break;
            case InteractionMode.MovingElement:
                // Keep selection + outline until deselect / tool change; update the
                // cycle anchor so the moved object isn't re-cycled from its old spot.
                if (_drawing.Selected != null)
                    _drawing.RecordMove(_drawing.Selected, _moveLastPos.X - _moveStartPos.X, _moveLastPos.Y - _moveStartPos.Y);
                _moveHitPoint = pos;
                break;
        }

        _mode = InteractionMode.Idle;
    }

    private void OnRootPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!_hasSelection) return;
        int delta = e.GetCurrentPoint(RootGrid).Properties.MouseWheelDelta;
        if (delta == 0) return;
        double step = delta > 0 ? 1.0 : -1.0;

        // Wheel while typing resizes the active text element instead of the
        // brush — same gesture, meaning depends on what the user is doing.
        if (_activeTextBox != null)
        {
            _drawing.Settings.BrushSize = System.Math.Clamp(_drawing.Settings.BrushSize + step, 1.0, 64.0);
            _activeTextBox.FontSize = _drawing.Settings.TextSize;
            ResizeTextEntry(_activeTextBox);
            e.Handled = true;
            return;
        }

        _drawing.Settings.BrushSize = System.Math.Clamp(_drawing.Settings.BrushSize + step, 1.0, 64.0);
        UpdatePreviewForThickness(_drawing.Settings.BrushSize);

        // Refresh the text-tool preview live too — wheeling between letters
        // shouldn't require nudging the cursor for the size hint to update.
        if (_textPreview != null && _drawing.Settings.Tool == ToolKind.Text)
            _textPreview.FontSize = _drawing.Settings.TextSize;

        // Apply the new thickness live to whichever shape the user is currently
        // dragging so the visual matches the cursor preview immediately.
        if (_activeStroke != null)
        {
            _activeStroke.Thickness = _drawing.Settings.PencilThickness;
            _drawing.SetActiveThickness(_drawing.Settings.PencilThickness);
        }
        if (_activeRectVisual != null)
        {
            _activeRectVisual.StrokeThickness = _drawing.Settings.Tool == ToolKind.Ellipse
                ? _drawing.Settings.EllipseThickness
                : _drawing.Settings.RectangleThickness;
            UpdateOutlineVisibility(_activeRectVisual);
        }
        if (_activeLineVisual != null)
            _activeLineVisual.StrokeThickness = _drawing.Settings.LineThickness;
        if (_activeArrowVisual != null)
        {
            _activeArrowVisual.StrokeThickness = _drawing.Settings.LineThickness;
            _activeArrowVisual.Data = BuildArrowGeometry(_activeRectAnchor, _activeArrowEnd, _drawing.Settings.LineThickness);
        }

        e.Handled = true;
    }

    private Point _brushPreviewCenter;

    private void PositionBrushPreview(Point center)
    {
        // The preview lives inside the pixel-snapped selection, while shapes use root coordinates.
        _brushPreviewCenter = center;
        Canvas.SetLeft(_pencilPreview, center.X - SelectionTranslate.X - _pencilPreview.Width / 2);
        Canvas.SetTop(_pencilPreview, center.Y - SelectionTranslate.Y - _pencilPreview.Height / 2);
        _pencilPreview.Visibility = Visibility.Visible;
    }

    private void UpdatePreviewForThickness(double _thickness)
    {
        var d = _drawing.Settings.PreviewDiameter;
        _pencilPreview.Width = d;
        _pencilPreview.Height = d;
        if (_pencilPreview.Visibility == Visibility.Visible) PositionBrushPreview(_brushPreviewCenter);
    }

    private void OnRootRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_inOcrMode)
        {
            // OCR mode owns right-click; never show the overlay context menu.
            e.Handled = true;
            return;
        }
        if (_drawing.Settings.Tool != ToolKind.None)
        {
            // With a tool active every RMB press is an erase, not the menu.
            e.Handled = true;
            return;
        }
        UpdateContextMenuVisibility();
    }

    // ---------- Keyboard ----------

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_activeTextBox != null) return; // typing in textbox; handled by it

        if (IsShiftKey(e.Key) && IsShapeTool)
        {
            if (_mode == InteractionMode.DrawingRect) UpdateActiveShape(_lastPointerPos, constrain: true);
            e.Handled = true;
            return;
        }

        // Pressing the modifier alone over a draw tool enters the temp eyedropper;
        // any other key held with it is a shortcut (Ctrl+Z), so shortcuts win.
        if (!_inOcrMode && _drawing.Settings.Tool != ToolKind.None && IsEyedropperModifierDown())
        {
            if (IsEyedropperModifierKey(e.Key))
            {
                if (!_eyedropperSuppressed && _mode == InteractionMode.Idle) EnterTempEyedropper();
                e.Handled = true;
                return;
            }
            _eyedropperSuppressed = true;
            if (_tempEyedropper) ExitTempEyedropper(pick: false);
        }

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            HandleEscape();
            return;
        }

        var hotkeys = SettingsService.Instance.Settings;
        if (HotkeyService.MatchesBinding(hotkeys.HotkeySelectAll, e.Key))
        {
            e.Handled = true;
            SelectAll();
            return;
        }
        if (HotkeyService.MatchesBinding(hotkeys.HotkeySelectMonitor, e.Key))
        {
            e.Handled = SelectMonitorUnderCursor();
            return;
        }
        if (HotkeyService.MatchesBinding(hotkeys.HotkeyUndo, e.Key))
        {
            e.Handled = true;
            if (_mode == InteractionMode.Idle) _drawing.Undo();
            return;
        }
        if (HotkeyService.MatchesBinding(hotkeys.HotkeyRedo, e.Key))
        {
            e.Handled = true;
            if (_mode == InteractionMode.Idle) _drawing.Redo();
            return;
        }
        if (HotkeyService.MatchesBinding(hotkeys.HotkeyScreenshotSilent, e.Key))
        {
            if (_inOcrMode) return;
            e.Handled = true;
            _ = SaveSilentAsync();
            return;
        }
        if (HotkeyService.MatchesBinding(SaveAsBinding(hotkeys.HotkeyScreenshotSilent), e.Key))
        {
            if (_inOcrMode) return;
            e.Handled = true;
            _ = SaveAsAsync();
            return;
        }
        if (HotkeyService.MatchesBinding(hotkeys.HotkeyCopy, e.Key))
        {
            if (_eyedropperActive) return;
            if (FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox) return;
            e.Handled = true;
            if (_inOcrMode) { _ = CopyOcrTextAsync(); return; }
            _ = CopyAsync();
            return;
        }

        bool ctrl = IsCtrlDown();
        switch (e.Key)
        {
            case VirtualKey.Number1 or VirtualKey.Number2 or VirtualKey.Number3
                 or VirtualKey.Number4 when !ctrl:
                if (HandleToolHotkey(e.Key)) e.Handled = true;
                return;
        }
    }

    // Number keys mirror the toolbar tools; pressing the active tool's key
    // again deselects it, matching the click toggles.
    private bool HandleToolHotkey(VirtualKey key)
    {
        if (!_hasSelection || _inOcrMode || _eyedropperActive) return false;
        if (FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox) return false;
        switch (key)
        {
            case VirtualKey.Number1:
                SetTool(_drawing.Settings.Tool == ToolKind.Pencil ? ToolKind.None : ToolKind.Pencil);
                return true;
            case VirtualKey.Number2:
                SetTool(_drawing.Settings.Tool == ToolKind.Text ? ToolKind.None : ToolKind.Text);
                return true;
            case VirtualKey.Number3:
                SetTool(_drawing.Settings.Tool == _currentShapeTool ? ToolKind.None : _currentShapeTool);
                return true;
            case VirtualKey.Number4:
                _ = EnterOcrModeAsync();
                return true;
        }
        return false;
    }

    private void HandleEscape()
    {
        if (_eyedropperActive)
        {
            ExitEyedropperMode();
            return;
        }
        if (_inOcrMode)
        {
            ExitOcrMode();
            return;
        }
        if (_drawing.Settings.Tool != ToolKind.None)
        {
            SetTool(ToolKind.None);
            return;
        }
        CloseDeferred();
    }

    private static bool IsCtrlDown()
    {
        var state = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
    }

    private bool IsShapeTool => _drawing.Settings.Tool is ToolKind.Rectangle or ToolKind.Ellipse or ToolKind.Line or ToolKind.Arrow;

    private static bool IsShiftKey(VirtualKey key) => key is VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift;

    // ---------- Hold-to-eyedrop ----------

    private bool _tempEyedropper;
    private bool _eyedropperSuppressed;
    private Point _lastPointerPos;

    /// <summary>Save As = the quick-save binding plus Shift (Ctrl+S → Ctrl+Shift+S).</summary>
    internal static string SaveAsBinding(string? quickSave)
        => string.IsNullOrWhiteSpace(quickSave) ? string.Empty : "Shift+" + quickSave;

    private static bool IsEyedropperModifierKey(VirtualKey key)
    {
        var binding = SettingsService.Instance.Settings.EyedropperModifier;
        if (string.Equals(binding, "Ctrl", StringComparison.OrdinalIgnoreCase))
            return key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl;
        if (string.Equals(binding, "Alt", StringComparison.OrdinalIgnoreCase))
            return key is VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu;
        if (string.Equals(binding, "Shift", StringComparison.OrdinalIgnoreCase))
            return key is VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift;
        return Enum.TryParse(binding, ignoreCase: true, out VirtualKey custom) && custom == key;
    }

    private static bool IsEyedropperModifierDown()
    {
        var binding = SettingsService.Instance.Settings.EyedropperModifier;
        VirtualKey key;
        if (string.Equals(binding, "Ctrl", StringComparison.OrdinalIgnoreCase)) key = VirtualKey.Control;
        else if (string.Equals(binding, "Alt", StringComparison.OrdinalIgnoreCase)) key = VirtualKey.Menu;
        else if (string.Equals(binding, "Shift", StringComparison.OrdinalIgnoreCase)) key = VirtualKey.Shift;
        else if (!Enum.TryParse(binding, ignoreCase: true, out key) || key == VirtualKey.None) return false;
        var state = InputKeyboardSource.GetKeyStateForCurrentThread(key);
        return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (IsShiftKey(e.Key) && _mode == InteractionMode.DrawingRect)
            UpdateActiveShape(_lastPointerPos, constrain: false);
        if (!IsEyedropperModifierDown()) _eyedropperSuppressed = false;
        if (_tempEyedropper && !IsEyedropperModifierDown())
        {
            ExitTempEyedropper(pick: true);
            e.Handled = true;
        }
    }

    private void EnterTempEyedropper()
    {
        if (_tempEyedropper || _eyedropperActive) return;
        if (_drawing.Settings.Tool == ToolKind.None || _inOcrMode) return;
        EnsureEyedropperBitmap();
        if (_eyedropperPixels == null) return;
        _tempEyedropper = true;
        _magBitmap ??= new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(128, 128);
        MagBrush.ImageSource = _magBitmap;
        _eyedropperActive = true;
        EyedropperMagnifier.Visibility = Visibility.Visible;
        UpdateMagnifier(_lastPointerPos);
    }

    private void ExitTempEyedropper(bool pick)
    {
        if (!_tempEyedropper) return;
        _tempEyedropper = false;
        if (pick) ApplyPickedColor(SamplePixel(_lastPointerPos));
        _eyedropperActive = false;
        EyedropperMagnifier.Visibility = Visibility.Collapsed;
    }
}
