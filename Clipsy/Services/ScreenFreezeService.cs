using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Clipsy.Services;

/// <summary>Captures a still of the virtual screen (all monitors) plus
/// per-monitor geometry as a raw image buffer for the XAML pipeline.</summary>
public sealed class ScreenFreezeService
{
    internal enum Engine { Auto, Native, Wgc, Gdi }
    public sealed record MonitorInfo(int Index, Rectangle Bounds, bool IsPrimary);

    public sealed class FrozenFrame
    {
        // Raw opaque top-down BGRA32, tightly packed (stride = Width*4).
        public required byte[] PixelBytes { get; init; }
        public required int PixelWidth { get; init; }
        public required int PixelHeight { get; init; }
        public required Rectangle VirtualBounds { get; init; }
        public required IReadOnlyList<MonitorInfo> Monitors { get; init; }
        internal Engine Backend { get; init; } = Engine.Gdi;
        internal long SourceQpc { get; init; }
        internal uint CopiedPixels { get; init; }
        internal string CaptureStages { get; init; } = "";
        // Recordable windows front to back when the frame was taken (for picking a window).
        public IReadOnlyList<WindowTargets.Target> Windows { get; set; } = Array.Empty<WindowTargets.Target>();
    }

    public FrozenFrame Capture(bool? includeCursor = null) => Capture(includeCursor, Engine.Auto);

    // Для сравнения движков принудительный выбор исключает незаметный переход на резервный.
    internal FrozenFrame Capture(bool? includeCursor, Engine engine, bool incremental = true)
    {
        IntPtr previousDpi = IntPtr.Zero;
        try { previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch { }
        try { return CaptureSelectedBackend(includeCursor, engine, incremental); }
        finally
        {
            if (previousDpi != IntPtr.Zero)
                try { SetThreadDpiAwarenessContext(previousDpi); } catch { }
        }
    }

    private FrozenFrame CaptureSelectedBackend(bool? includeCursor, Engine engine, bool incremental)
    {
        var settings = SettingsService.Instance.Settings;
        bool captureCursor = includeCursor ?? settings.CaptureScreenshotCursor;
        if (engine == Engine.Native) return NativeScreenCaptureService.Capture(captureCursor, incremental);
        if (engine == Engine.Wgc) return ModernScreenCaptureService.Capture(captureCursor);
        if (engine == Engine.Gdi || !settings.ModernScreenshotCapture) return CaptureCore(captureCursor);
        try { return NativeScreenCaptureService.Capture(captureCursor); }
        catch (Exception ex)
        {
            Diagnostics.Log($"Clipsy.Capture unavailable (0x{ex.HResult:X8}), using fallback");
        }
        if (ModernScreenCaptureService.IsSupported)
        {
            try
            {
                return ModernScreenCaptureService.Capture(captureCursor);
            }
            catch (Exception ex)
            {
                Diagnostics.Log("WGC screenshot capture failed; using GDI fallback", ex);
            }
        }
        return CaptureCore(captureCursor);
    }

    private FrozenFrame CaptureCore(bool includeCursor)
    {
        var bounds = GetVirtualScreenBounds();
        var monitors = EnumerateMonitors();

        int w = bounds.Width, h = bounds.Height;
        int stride = w * 4;
        var pixels = GC.AllocateUninitializedArray<byte>(stride * h);
        // GDI+ writes straight into the managed buffer: one full-frame allocation, no copy.
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            using var bmp = new Bitmap(w, h, stride, PixelFormat.Format32bppArgb, handle.AddrOfPinnedObject());
            using var g = Graphics.FromImage(bmp);
            g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighSpeed;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.None;

            g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);

            if (includeCursor)
                DrawCursorOnto(g, bounds.X, bounds.Y);
        }
        finally { handle.Free(); }

        // CopyFromScreen leaves alpha at 0; force opaque so the premultiplied
        // WriteableBitmap shows the frame instead of full transparency.
        ForceOpaque(pixels);

        return new FrozenFrame
        {
            PixelBytes = pixels,
            PixelWidth = w,
            PixelHeight = h,
            VirtualBounds = bounds,
            Monitors = monitors,
        };
    }

    /// <summary>A copy of <paramref name="frame"/> with <paramref name="image"/> drawn over <paramref name="bounds"/>
    /// (physical screen pixels). A larger image is centered: window captures can include invisible borders.</summary>
    public static FrozenFrame WithImageAt(FrozenFrame frame, ScreenshotRenderer.RenderedImage image, Rectangle bounds)
    {
        var pixels = (byte[])frame.PixelBytes.Clone();
        int stride = frame.PixelWidth * 4;
        int offX = Math.Max(0, (image.Width - bounds.Width) / 2);
        int offY = Math.Max(0, (image.Height - bounds.Height) / 2);
        var target = Rectangle.Intersect(
            new Rectangle(bounds.X - frame.VirtualBounds.X, bounds.Y - frame.VirtualBounds.Y,
                Math.Min(bounds.Width, image.Width - offX), Math.Min(bounds.Height, image.Height - offY)),
            new Rectangle(0, 0, frame.PixelWidth, frame.PixelHeight));
        int srcX0 = offX + target.X - (bounds.X - frame.VirtualBounds.X);
        int srcY0 = offY + target.Y - (bounds.Y - frame.VirtualBounds.Y);
        for (int y = 0; y < target.Height; y++)
            Buffer.BlockCopy(image.Bgra, ((srcY0 + y) * image.Width + srcX0) * 4,
                pixels, (target.Y + y) * stride + target.X * 4, target.Width * 4);
        return new FrozenFrame
        {
            PixelBytes = pixels,
            PixelWidth = frame.PixelWidth,
            PixelHeight = frame.PixelHeight,
            VirtualBounds = frame.VirtualBounds,
            Monitors = frame.Monitors,
            Backend = frame.Backend,
            SourceQpc = frame.SourceQpc,
            CopiedPixels = frame.CopiedPixels,
            CaptureStages = frame.CaptureStages,
            Windows = frame.Windows,
        };
    }

    internal static void ForceOpaque(byte[] bgra)
    {
        var px = MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());
        // A whole-desktop frame is tens of MB: SIMD makes this pass several times shorter.
        var mask = new System.Numerics.Vector<uint>(0xFF000000u);
        int i = 0, step = System.Numerics.Vector<uint>.Count;
        for (; i <= px.Length - step; i += step)
            (new System.Numerics.Vector<uint>(px.Slice(i, step)) | mask).CopyTo(px.Slice(i, step));
        for (; i < px.Length; i++) px[i] |= 0xFF000000u;
    }

    public static Rectangle GetVirtualScreenBounds()
    {
        int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        return new Rectangle(x, y, w, h);
    }

    internal static IReadOnlyList<MonitorInfo> EnumerateMonitors(Rectangle? desktop = null)
    {
        // На единственном экране уже известны и размер, и признак основного дисплея.
        // Библиотека сверяет границы с выходом DXGI при открытии и смене конфигурации.
        if (desktop is { X: 0, Y: 0 } bounds && GetSystemMetrics(SM_CMONITORS) == 1)
            return new[] { new MonitorInfo(0, bounds, true) };
        var list = new List<MonitorInfo>();
        int idx = 0;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMon, _, _, _) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                var rect = new Rectangle(
                    mi.rcMonitor.left,
                    mi.rcMonitor.top,
                    mi.rcMonitor.right - mi.rcMonitor.left,
                    mi.rcMonitor.bottom - mi.rcMonitor.top);
                list.Add(new MonitorInfo(idx++, rect, (mi.dwFlags & 1) == 1));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static MonitorInfo? MonitorUnderCursor(IReadOnlyList<MonitorInfo> monitors)
    {
        if (monitors.Count == 0) return null;
        if (GetCursorPos(out var p))
            foreach (var m in monitors)
                if (m.Bounds.Contains(p.X, p.Y)) return m;
        foreach (var m in monitors)
            if (m.IsPrimary) return m;
        return monitors[0];
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CURSORPOINT point);

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int SM_CMONITORS = 80;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    private static void DrawCursorOnto(Graphics g, int originX, int originY)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || (ci.flags & CURSOR_SHOWING) == 0)
            return;
        // ptScreenPos is the hotspot; DrawIconEx wants the top-left corner.
        int hotX = 0, hotY = 0;
        if (GetIconInfo(ci.hCursor, out var ii))
        {
            hotX = ii.xHotspot;
            hotY = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }
        var hdc = g.GetHdc();
        try
        {
            DrawIconEx(hdc,
                ci.ptScreenPos.X - originX - hotX,
                ci.ptScreenPos.Y - originY - hotY,
                ci.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
        }
        finally
        {
            g.ReleaseHdc(hdc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO info);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);

    private const int CURSOR_SHOWING = 0x0001;
    private const uint DI_NORMAL = 0x0003;

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORPOINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public CURSORPOINT ptScreenPos;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO pci);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y,
        IntPtr hIcon, int cx, int cy, uint step, IntPtr brush, uint flags);
}
