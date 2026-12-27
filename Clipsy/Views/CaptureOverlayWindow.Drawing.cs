using System;
using System.Collections.Generic;
using System.Linq;
using Clipsy.Drawing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Point = Windows.Foundation.Point;
using Rect = Windows.Foundation.Rect;

namespace Clipsy.Views;

public sealed partial class CaptureOverlayWindow
{
    // ---------- Drawing tools ----------

    private void StartToolPress(Point pos, Pointer pointer)
    {
        // Drawings live in root DIPs so they stay fixed on screen when the
        // selection rectangle moves or resizes.
        switch (_drawing.Settings.Tool)
        {
            case ToolKind.Pencil:
                _mode = InteractionMode.DrawingStroke;
                _activeStroke = new StrokeElement
                {
                    Points = new List<Point> { pos },
                    Thickness = _drawing.Settings.PencilThickness,
                    Color = _drawing.Settings.Color,
                };
                // Painted into the GPU cache incrementally (O(1) per move).
                _drawing.BeginActiveStroke(_drawing.Settings.Color, _drawing.Settings.PencilThickness, pos);
                RootGrid.CapturePointer(pointer);
                break;
            case ToolKind.Rectangle:
                _mode = InteractionMode.DrawingRect;
                _activeRectAnchor = pos;
                _activeRectVisual = new Microsoft.UI.Xaml.Shapes.Rectangle
                {
                    Stroke = new SolidColorBrush(_drawing.Settings.Color),
                    StrokeThickness = _drawing.Settings.RectangleThickness,
                    Width = 0,
                    Height = 0,
                };
                Canvas.SetLeft(_activeRectVisual, pos.X);
                Canvas.SetTop(_activeRectVisual, pos.Y);
                DrawingCanvas.Children.Add(_activeRectVisual);
                RootGrid.CapturePointer(pointer);
                break;
            case ToolKind.Ellipse:
                _mode = InteractionMode.DrawingRect;
                _activeRectAnchor = pos;
                _activeRectVisual = new Microsoft.UI.Xaml.Shapes.Ellipse
                {
                    Stroke = new SolidColorBrush(_drawing.Settings.Color),
                    StrokeThickness = _drawing.Settings.EllipseThickness,
                    Width = 0,
                    Height = 0,
                };
                Canvas.SetLeft(_activeRectVisual, pos.X);
                Canvas.SetTop(_activeRectVisual, pos.Y);
                DrawingCanvas.Children.Add(_activeRectVisual);
                RootGrid.CapturePointer(pointer);
                break;
            case ToolKind.Line:
                _mode = InteractionMode.DrawingRect;
                _activeRectAnchor = pos;
                _activeLineVisual = new Line
                {
                    Stroke = new SolidColorBrush(_drawing.Settings.Color),
                    StrokeThickness = _drawing.Settings.LineThickness,
                    X1 = pos.X,
                    Y1 = pos.Y,
                    X2 = pos.X,
                    Y2 = pos.Y,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                };
                DrawingCanvas.Children.Add(_activeLineVisual);
                RootGrid.CapturePointer(pointer);
                break;
            case ToolKind.Arrow:
                _mode = InteractionMode.DrawingRect;
                _activeRectAnchor = pos;
                _activeArrowEnd = pos;
                _activeArrowVisual = BuildArrowVisual(pos, pos,
                    new SolidColorBrush(_drawing.Settings.Color),
                    _drawing.Settings.LineThickness);
                DrawingCanvas.Children.Add(_activeArrowVisual);
                RootGrid.CapturePointer(pointer);
                break;
            case ToolKind.Text:
                // Click-to-place: no drag mode, no pointer capture. The TextBox
                // keeps focus until LostFocus / Enter / Esc.
                StartTextEntry(pos);
                break;
        }
    }

    // ---------- Arrow geometry ----------

    private Microsoft.UI.Xaml.Shapes.Path? _activeArrowVisual;
    private Point _activeArrowEnd;

    private static Microsoft.UI.Xaml.Shapes.Path BuildArrowVisual(Point start, Point end, Brush stroke, double thickness)
    {
        return new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = BuildArrowGeometry(start, end, thickness),
            Stroke = stroke,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        };
    }

    private static Geometry BuildArrowGeometry(Point start, Point end, double thickness)
    {
        var geo = new PathGeometry();
        var shaft = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
        shaft.Segments.Add(new LineSegment { Point = end });
        geo.Figures.Add(shaft);

        var (h1, h2) = ArrowHeadPoints(start, end, thickness);
        var head = new PathFigure { StartPoint = h1, IsClosed = false, IsFilled = false };
        head.Segments.Add(new LineSegment { Point = end });
        head.Segments.Add(new LineSegment { Point = h2 });
        geo.Figures.Add(head);
        return geo;
    }

    private static (Point, Point) ArrowHeadPoints(Point a, Point b, double thickness)
        => DrawingController.ArrowHead(a, b, thickness);

    // Drop sub-pixel points (~1.4 px min spacing) to bound stroke size.
    private const double MinStrokePointDistSq = 2.0;
    private ulong _lastStrokeTimestamp;

    // Batches buffered mouse samples into one GPU drawing session/invalidate.
    private void AppendStrokeHistory(PointerRoutedEventArgs e, Point pos)
    {
        var pts = e.GetIntermediatePoints(RootGrid);
        if (pts == null || pts.Count == 0)
        {
            ExtendStroke(pos);
            return;
        }
        // History comes newest-first; appended as-is, a laggy batch is drawn backwards as long chords.
        var batch = new List<Point>(pts.Count);
        foreach (var p in pts.OrderBy(p => p.Timestamp))
        {
            if (p.Timestamp <= _lastStrokeTimestamp) continue;
            _lastStrokeTimestamp = p.Timestamp;
            if (TryAppendStrokePoint(p.Position)) batch.Add(p.Position);
        }
        _drawing.AppendActiveStrokeBatch(batch);
    }

    private void ExtendStroke(Point pos)
    {
        if (!TryAppendStrokePoint(pos)) return;
        _drawing.AppendActiveStroke(pos);
    }

    private bool TryAppendStrokePoint(Point pos)
    {
        if (_activeStroke == null) return false;
        var pts = _activeStroke.Points;
        if (pts.Count > 0)
        {
            var last = pts[^1];
            double dx = pos.X - last.X, dy = pos.Y - last.Y;
            if (dx * dx + dy * dy < MinStrokePointDistSq) return false;
        }
        pts.Add(pos);
        return true;
    }

    private void FinishStroke()
    {
        if (_activeStroke == null) return;
        // Single click → zero-length stroke renders nothing; add a 0.01-px
        // sibling point so the round cap paints a visible dot.
        if (_activeStroke.Points.Count == 1)
        {
            var only = _activeStroke.Points[0];
            _activeStroke.Points.Add(new Point(only.X + 0.01, only.Y + 0.01));
        }
        _drawing.EndActiveStroke(_activeStroke);
        _activeStroke = null;
    }

    private void UpdateActiveShape(Point pos, bool constrain)
    {
        var end = _activeArrowVisual != null || _activeLineVisual != null
            ? ShapeGeometry.LineEnd(_activeRectAnchor, pos, constrain)
            : ShapeGeometry.Corner(_activeRectAnchor, pos, constrain);
        PositionBrushPreview(end);
        if (_activeArrowVisual != null)
        {
            _activeArrowEnd = end;
            _activeArrowVisual.Data = BuildArrowGeometry(_activeRectAnchor, end, _activeArrowVisual.StrokeThickness);
            return;
        }

        if (_activeLineVisual != null)
        {
            _activeLineVisual.X2 = end.X;
            _activeLineVisual.Y2 = end.Y;
            return;
        }

        if (_activeRectVisual == null) return;
        var bounds = new Rect(_activeRectAnchor, end);
        double x = bounds.X, y = bounds.Y, w = bounds.Width, h = bounds.Height;
        Canvas.SetLeft(_activeRectVisual, x);
        Canvas.SetTop(_activeRectVisual, y);
        _activeRectVisual.Width = w;
        _activeRectVisual.Height = h;
        UpdateOutlineVisibility(_activeRectVisual);
    }

    private static void UpdateOutlineVisibility(Shape shape)
        => shape.Visibility = ShapeGeometry.CanDrawOutline(shape.Width, shape.Height, shape.StrokeThickness)
            ? Visibility.Visible : Visibility.Collapsed;

    private void FinishActiveShape()
    {
        if (_activeArrowVisual != null)
        {
            var a = _activeRectAnchor;
            var b = _activeArrowEnd;
            double thickness = _activeArrowVisual.StrokeThickness;
            var color = ShapeColor(_activeArrowVisual);
            DrawingCanvas.Children.Remove(_activeArrowVisual);
            _activeArrowVisual = null;
            if (System.Math.Abs(b.X - a.X) < 1 && System.Math.Abs(b.Y - a.Y) < 1) return;
            _drawing.Add(new LineElement
            {
                Start = a,
                End = b,
                Thickness = thickness,
                EndArrow = true,
                Color = color,
            });
            return;
        }

        if (_activeLineVisual != null)
        {
            double x1 = _activeLineVisual.X1;
            double y1 = _activeLineVisual.Y1;
            double x2 = _activeLineVisual.X2;
            double y2 = _activeLineVisual.Y2;
            double thickness = _activeLineVisual.StrokeThickness;
            var color = ShapeColor(_activeLineVisual);
            DrawingCanvas.Children.Remove(_activeLineVisual);
            _activeLineVisual = null;
            if (System.Math.Abs(x2 - x1) < 1 && System.Math.Abs(y2 - y1) < 1) return;
            _drawing.Add(new LineElement
            {
                Start = new Point(x1, y1),
                End = new Point(x2, y2),
                Thickness = thickness,
                Color = color,
            });
            return;
        }

        if (_activeRectVisual == null) return;
        double x = Canvas.GetLeft(_activeRectVisual);
        double y = Canvas.GetTop(_activeRectVisual);
        double w = _activeRectVisual.Width;
        double h = _activeRectVisual.Height;
        double rectThickness = _activeRectVisual.StrokeThickness;
        var rectColor = ShapeColor(_activeRectVisual);
        bool isEllipse = _activeRectVisual is Ellipse;
        DrawingCanvas.Children.Remove(_activeRectVisual);
        _activeRectVisual = null;
        if (!ShapeGeometry.CanDrawOutline(w, h, rectThickness)) return;

        if (isEllipse)
            _drawing.Add(new EllipseElement
            {
                Bounds = new Rect(x, y, w, h),
                Thickness = rectThickness,
                Color = rectColor,
            });
        else
            _drawing.Add(new RectangleElement
            {
                Bounds = new Rect(x, y, w, h),
                Thickness = rectThickness,
                Color = rectColor,
            });
    }

    private static Windows.UI.Color ShapeColor(Shape? s)
        => (s?.Stroke as SolidColorBrush)?.Color ?? Microsoft.UI.Colors.Red;

    private void TryEraseAt(Point rootPos)
    {
        // Partial-erase pencil strokes (drop points inside the disc); shapes/text
        // removed whole on touch. Shift+RMB removes whole strokes too.
        double r = System.Math.Max(2.0, _drawing.Settings.PencilThickness * 0.5);
        bool shift = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(
            Windows.System.VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down)
            == Windows.UI.Core.CoreVirtualKeyStates.Down;
        if (shift) _drawing.WholeStrokeErase(rootPos, r);
        else _drawing.PartialErase(rootPos, r);
    }

    // ---------- Toolbar / tool selection ----------

    // Quick scale-pop on tool select — confirms the click without delaying it.
    // ScaleX/ScaleY on a transform are dependent animations, hence the flag.
    private static void PopButton(FrameworkElement el)
    {
        if (el == null) return;
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        if (el.RenderTransform is not ScaleTransform st)
        {
            st = new ScaleTransform();
            el.RenderTransform = st;
        }

        var sb = new Storyboard();
        foreach (var prop in new[] { "ScaleX", "ScaleY" })
        {
            var a = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
            a.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = 1.0 });
            a.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(55)),
                Value = 1.12,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            a.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)),
                Value = 1.0,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            });
            Storyboard.SetTarget(a, st);
            Storyboard.SetTargetProperty(a, prop);
            sb.Children.Add(a);
        }
        sb.Begin();
    }

    private void OnMoveClick(object sender, RoutedEventArgs e)
        => SetTool(_drawing.Settings.Tool == ToolKind.Move ? ToolKind.None : ToolKind.Move);

    private void SetTool(ToolKind tool)
    {
        if (tool != ToolKind.None)
            EnsureDrawingSurface();

        _drawing.Settings.Tool = tool;

        // Swap the Style (not inline brushes): the Selected style's own visual
        // states keep amber on PointerOver instead of reverting to grey.
        var selectedStyle = (Microsoft.UI.Xaml.Style)Application.Current.Resources["ClipsyIconButtonSelected"];
        var normalStyle   = (Microsoft.UI.Xaml.Style)Application.Current.Resources["ClipsyIconButton"];

        PencilBtn.Style = tool == ToolKind.Pencil ? selectedStyle : normalStyle;
        TextBtn.Style   = tool == ToolKind.Text   ? selectedStyle : normalStyle;
        if (MoveBtn != null) MoveBtn.Style = tool == ToolKind.Move ? selectedStyle : normalStyle;
        ShapesBtn.Style = tool is ToolKind.Rectangle or ToolKind.Ellipse or ToolKind.Line or ToolKind.Arrow
            ? selectedStyle : normalStyle;

        // Leaving the move tool drops the selection (outline off, element back on
        // its layer via cache rebuild).
        if (tool != ToolKind.Move) _drawing.SetSelected(null);

        // The Shapes icon glyphs are Stroke-based shapes (not FontIcon
        // glyphs that inherit Foreground), so swap their stroke explicitly.
        var shapesActive = tool is ToolKind.Rectangle or ToolKind.Ellipse or ToolKind.Line or ToolKind.Arrow;
        var shapesStroke = Clipsy.Services.ThemeService.GetBrush(
            shapesActive ? "ClipsyAccentBrush" : "ClipsyText2Brush", RootGrid);
        if (ShapeIconRect      != null) ShapeIconRect.Stroke      = shapesStroke;
        if (ShapeIconEllipse   != null) ShapeIconEllipse.Stroke   = shapesStroke;
        if (ShapeIconLine      != null) ShapeIconLine.Stroke      = shapesStroke;
        if (ShapeIconArrowLine != null) ShapeIconArrowLine.Stroke = shapesStroke;
        if (ShapeIconArrowHead != null) ShapeIconArrowHead.Stroke = shapesStroke;

        RectBtn.Visibility = _currentShapeTool == ToolKind.Rectangle ? Visibility.Collapsed : Visibility.Visible;
        EllipseBtn.Visibility = _currentShapeTool == ToolKind.Ellipse ? Visibility.Collapsed : Visibility.Visible;
        LineBtn.Visibility = _currentShapeTool == ToolKind.Line ? Visibility.Collapsed : Visibility.Visible;
        ArrowBtn.Visibility = _currentShapeTool == ToolKind.Arrow ? Visibility.Collapsed : Visibility.Visible;

        ShapeIconRect?.SetValue(UIElement.VisibilityProperty,
            _currentShapeTool is ToolKind.Ellipse or ToolKind.Line or ToolKind.Arrow ? Visibility.Collapsed : Visibility.Visible);
        ShapeIconEllipse?.SetValue(UIElement.VisibilityProperty,
            _currentShapeTool == ToolKind.Ellipse ? Visibility.Visible : Visibility.Collapsed);
        ShapeIconLine?.SetValue(UIElement.VisibilityProperty,
            _currentShapeTool == ToolKind.Line ? Visibility.Visible : Visibility.Collapsed);
        ShapeIconArrow?.SetValue(UIElement.VisibilityProperty,
            _currentShapeTool == ToolKind.Arrow ? Visibility.Visible : Visibility.Collapsed);

        if (tool is ToolKind.Pencil or ToolKind.Rectangle or ToolKind.Ellipse or ToolKind.Line or ToolKind.Arrow)
        {
            UpdatePreviewForThickness(_drawing.Settings.BrushSize);
            if (_textPreview != null) _textPreview.Visibility = Visibility.Collapsed;
        }
        else
        {
            _pencilPreview.Visibility = Visibility.Collapsed;
            // Text preview's per-frame visibility is set in PointerMoved; collapse
            // it explicitly when switching to a non-text tool so it doesn't linger.
            if (_textPreview != null && tool != ToolKind.Text)
                _textPreview.Visibility = Visibility.Collapsed;
        }
    }
}
