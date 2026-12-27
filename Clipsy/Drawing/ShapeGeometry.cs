using Windows.Foundation;

namespace Clipsy.Drawing;

internal static class ShapeGeometry
{
    // The stroke is inset on both sides. A zero-width path can render as a dot or strip.
    public static bool CanDrawOutline(double width, double height, double thickness)
        => width >= 2 && height >= 2 && width > thickness && height > thickness;

    public static Point Corner(Point start, Point end, bool proportional)
    {
        if (!proportional) return end;
        double dx = end.X - start.X, dy = end.Y - start.Y;
        // Shrink with either axis and keep the starting corner fixed.
        double side = Math.Min(Math.Abs(dx), Math.Abs(dy));
        return new Point(start.X + (dx < 0 ? -side : side), start.Y + (dy < 0 ? -side : side));
    }

    public static Rect Bounds(Point start, Point end, bool proportional)
        => new(start, Corner(start, end, proportional));

    public static Point LineEnd(Point start, Point end, bool snapAngle)
    {
        if (!snapAngle) return end;
        double dx = end.X - start.X, dy = end.Y - start.Y;
        double length = Math.Sqrt(dx * dx + dy * dy);
        const double step = Math.PI / 12; // 15 degrees
        double angle = Math.Round(Math.Atan2(dy, dx) / step, MidpointRounding.AwayFromZero) * step;
        return new Point(start.X + length * Math.Cos(angle), start.Y + length * Math.Sin(angle));
    }
}
