using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Clipsy.Localization;

namespace Clipsy.Services;

public sealed record InputOptions(bool Enabled = false, bool Keys = true, bool Hold = true,
    bool Clicks = true, bool Direction = true, bool Delta = true, bool Speed = true,
    int Scale = 100, int Opacity = 90, double Duration = 1.5, int History = 8,
    int Style = 0, int Corner = 0)
{
    internal InputOptions Normalized() => this with
    {
        Scale = Math.Clamp(Scale, 50, 200), Opacity = Math.Clamp(Opacity, 10, 100),
        Duration = Math.Clamp(Duration, .1, 5), History = Math.Clamp(History, 1, 16),
        Style = Style == 1 ? 1 : 0, Corner = Math.Clamp(Corner, 0, 3)
    };
}

internal readonly record struct MouseReading(long X, long Y, double Speed, int Buttons);
internal readonly record struct InputRow(string Text, bool Active, MouseReading? Mouse = null, string? HoldTime = null);
internal readonly record struct BadgeImage(byte[] Pixels, int Width, int Height);

internal sealed class InputHistory(InputOptions options)
{
    private sealed class Press(int key, string text, long start)
    {
        public readonly int Key = key;
        public readonly string Text = text;
        public readonly long Start = start;
        public long? End;
    }

    private readonly List<Press> _rows = [];
    private readonly Dictionary<int, Press> _down = [];
    private long _dx, _dy;
    private double _distance;
    private static bool Modifier(int key) => key is 16 or 17 or 18 or 91 or 92 or >= 160 and <= 165;

    public void Key(int key, string label, bool down, long now)
    {
        if (!down)
        {
            if (_down.Remove(key, out var held)) held.End = now;
            return;
        }
        if (_down.ContainsKey(key)) return;
        if (!Modifier(key))
        {
            var mods = _down.Values.Where(p => Modifier(p.Key)).ToArray();
            foreach (var mod in mods) _rows.Remove(mod);
            if (mods.Length > 0) label = string.Join(" + ", mods.Select(m => m.Text).Distinct().Append(label));
        }
        var press = new Press(key, label, now);
        _down.Add(key, press);
        _rows.Add(press);
        if (_rows.Count > options.History)
            _rows.RemoveAt(Math.Max(0, _rows.FindIndex(p => p.End.HasValue)));
    }

    public void Move(int x, int y)
    {
        _dx += x;
        _dy += y;
        _distance += Math.Sqrt((double)x * x + (double)y * y);
    }

    public InputRow[] Snapshot(long now, long elapsed)
    {
        _rows.RemoveAll(p => p.End is long end && now - end >= options.Duration * 1000);
        var result = new List<InputRow>();
        foreach (var p in _rows)
        {
            long ms = (p.End ?? now) - p.Start;
            string? time = options.Hold && ms >= 250 ? $"{ms / 1000d:0.0} {Strings.Get("InputSeconds")}" : null;
            result.Add(new(p.Text, !p.End.HasValue, HoldTime: time));
        }
        if (options.Direction || options.Delta || options.Speed)
        {
            int buttons = 0;
            for (int i = 0; i < 5; i++)
                if (_down.ContainsKey(256 + i)) buttons |= 1 << i;
            result.Add(new("", false, new MouseReading(_dx, _dy, _distance * 1000 / Math.Max(1, elapsed), buttons)));
        }
        _dx = _dy = 0;
        _distance = 0;
        return result.ToArray();
    }
}

internal static class InputPainter
{
    private static void DrawDirection(Graphics g, float x, float y, float size, Brush ink, PointF delta)
    {
        if (delta.IsEmpty)
        {
            float radius = size * .11f;
            g.FillEllipse(ink, x - radius, y - radius, radius * 2, radius * 2);
            return;
        }

        // Both raw mouse input and the bitmap have positive Y pointing down.
        var state = g.Save();
        g.TranslateTransform(x, y);
        g.RotateTransform(MathF.Atan2(delta.Y, delta.X) * (180f / MathF.PI));
        g.ScaleTransform(size / 20, size / 20);
        using var pen = new Pen(ink, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLine(pen, -8, 0, 8, 0);
        g.DrawLines(pen, new PointF[] { new(2, -6), new(8, 0), new(2, 6) });
        g.Restore(state);
    }

    private static void DrawMouse(Graphics g, float x, float y, float h, Brush ink, int buttons)
    {
        // A 16 x 22 vector icon, independent of installed symbol fonts.
        var state = g.Save();
        g.TranslateTransform(x, y);
        g.ScaleTransform(h / 22, h / 22);
        using var pen = new Pen(ink, 1.6f);
        using var outline = new GraphicsPath();
        outline.AddArc(1, 1, 14, 14, 180, 180);
        outline.AddArc(1, 7, 14, 14, 0, 180);
        outline.CloseFigure();
        g.DrawPath(pen, outline);
        g.DrawLine(pen, 1, 10, 15, 10);
        g.DrawLine(pen, 8, 1, 8, 10);
        g.SetClip(outline, CombineMode.Intersect);
        if ((buttons & 1) != 0) g.FillRectangle(ink, 1, 1, 6, 9);
        if ((buttons & 2) != 0) g.FillRectangle(ink, 9, 1, 6, 9);
        if ((buttons & 4) != 0) g.FillEllipse(ink, 5, 4, 6, 5);
        if ((buttons & 8) != 0) g.FillRectangle(ink, 1, 12, 5, 3);
        if ((buttons & 16) != 0) g.FillRectangle(ink, 1, 16, 5, 3);
        g.Restore(state);
    }

    public static BadgeImage Draw(InputOptions options, InputRow[] rows)
    {
        if (rows.Length == 0) return new([], 0, 0);
        float scale = options.Scale / 100f;
        bool light = options.Style == 1;
        int height = (int)Math.Round(34 * scale);
        int gap = (int)Math.Round(5 * scale);
        int pad = (int)(10 * scale);
        using var font = new Font("Segoe UI", 16 * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var measure = Graphics.FromHwnd(IntPtr.Zero);
        int TextWidth(string text) => (int)Math.Ceiling(measure.MeasureString(text, font).Width) + 2 * pad;
        int iconWidth = height * 3 / 4;
        int arrowWidth = height * 4 / 5;
        // Reserve fixed slots in font units. Only the number itself scales for unusually large values.
        int Slot(float em) => (int)Math.Ceiling(em * font.Size);
        int deltaLabel = Slot(1.1f), axisWidth = Slot(2.7f), comma = Slot(.4f);
        int speedWidth = Slot(3.5f), unitWidth = Slot(2.2f);
        int mouseWidth = 2 * pad + iconWidth + (options.Direction ? arrowWidth : 0)
            + (options.Delta ? deltaLabel + 2 * axisWidth + comma : 0)
            + (options.Speed ? speedWidth + unitWidth + (options.Delta ? pad : 0) : 0);
        var widths = rows.Select(r => r.Mouse.HasValue ? mouseWidth : TextWidth(r.Text)).ToArray();
        var totals = rows.Select((r, i) => widths[i] + (r.HoldTime is { } time ? gap + TextWidth(time) : 0)).ToArray();
        int w = totals.Max(), h = rows.Length * (height + gap) - gap;
        using var bitmap = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var background = new SolidBrush(light ? Color.WhiteSmoke : Color.FromArgb(30, 33, 41));
            Brush ink = light ? Brushes.Black : Brushes.White;
            using var format = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var numbers = new StringFormat(StringFormat.GenericTypographic)
            {
                LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap
            };
            void DrawBlock(int x, int y, int width, string text, MouseReading? mouse = null)
            {
                // Keep antialiasing inside the same bounds even when a timer extends the bitmap.
                g.SetClip(new Rectangle(x, y, width, height));
                int d = height / 2;
                using var path = new GraphicsPath();
                path.AddArc(x, y, d, d, 180, 90);
                path.AddArc(x + width - d, y, d, d, 270, 90);
                path.AddArc(x + width - d, y + height - d, d, d, 0, 90);
                path.AddArc(x, y + height - d, d, d, 90, 90);
                path.CloseFigure();
                g.FillPath(background, path);
                if (mouse is MouseReading reading)
                {
                    x += pad;
                    DrawMouse(g, x, y + height * .17f, height * .66f, ink, reading.Buttons);
                    x += iconWidth;
                    if (options.Direction)
                    {
                        DrawDirection(g, x + height * .28f, y + height * .5f, height * .56f, ink, new(reading.X, reading.Y));
                        x += arrowWidth;
                    }
                    void Field(string value, int slot, bool right = false)
                    {
                        float length = g.MeasureString(value, font, int.MaxValue, numbers).Width;
                        var state = g.Save();
                        g.TranslateTransform(x + (right ? Math.Max(0, slot - length) : 0), y + height / 2f);
                        if (length > slot) g.ScaleTransform(slot / length, 1);
                        g.DrawString(value, font, ink, PointF.Empty, numbers);
                        g.Restore(state);
                        x += slot;
                    }
                    if (options.Delta)
                    {
                        Field("Δ", deltaLabel);
                        Field($"{reading.X:+0;-0;0}", axisWidth, true);
                        Field(",", comma);
                        Field($"{reading.Y:+0;-0;0}", axisWidth, true);
                        x += pad;
                    }
                    if (options.Speed)
                    {
                        Field($"{reading.Speed:0}", speedWidth, true);
                        Field(Strings.Get("InputSpeedUnit"), unitWidth, true);
                    }
                    return;
                }
                g.DrawString(text, font, ink, new RectangleF(x + pad, y, width, height), format);
            }
            for (int i = 0; i < rows.Length; i++)
            {
                int x = (options.Corner & 1) == 0 ? 0 : w - totals[i], y = i * (height + gap);
                var row = rows[i];
                DrawBlock(x, y, widths[i], row.Text, row.Mouse);
                if (row.HoldTime is { } time)
                    DrawBlock(x + widths[i] + gap, y, totals[i] - widths[i] - gap, time);
            }
        }
        var bytes = GC.AllocateUninitializedArray<byte>(w * h * 4);
        var bits = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, bitmap.PixelFormat);
        try { Marshal.Copy(bits.Scan0, bytes, 0, bytes.Length); }
        finally { bitmap.UnlockBits(bits); }
        if (options.Opacity < 100)
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(bytes[i] * options.Opacity / 100);
        return new(bytes, w, h);
    }
}
