using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace Clipsy.Services;

internal static class NativeScreenCaptureService
{
    private const string Library = "Clipsy.Capture.dll";

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Rect(Rectangle r)
    {
        public readonly int Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameInfo
    {
        public long Acquired, Mapped, LatestPresent;
        public uint Updated, Outputs, Copied, Verified;
    }

    [DllImport(Library, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static extern unsafe int ClipsyGrab(in Rect desktop, Rect* monitors, int count, int cursor,
        byte* pixels, int capacity, ulong prepared, out FrameInfo info);

    [DllImport(Library, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static extern unsafe int ClipsyPrepare(byte* pixels, int capacity, out ulong key);

    [DllImport(Library, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static extern void ClipsyReleaseDesktop(int keepDevices);

    // После простоя закрываем сеанс и освобождаем изображения. Таймер не читает экран.
    private const int IdleMs = 30_000;
    private static readonly Timer Idle = new(_ => SuspendIfIdle());
    private static readonly object Gate = new();
    private static long _lastRequest;
    private static bool _loaded;
    private static bool _preparing;
    private static byte[]? _spare;
    private static ulong _key;

    // Заготавливаем один независимый буфер из последней текстуры без курсора.
    // На новом запросе DXGI проверяет изменения. Любой сбой или смена экрана
    // аннулирует ключ, и ядро перезаписывает каждую строку.
    private static unsafe void Prepare(int length)
    {
        try
        {
            var pixels = GC.AllocateUninitializedArray<byte>(length);
            lock (Gate)
            {
                if (!_loaded) return;
                fixed (byte* data = pixels)
                    if (ClipsyPrepare(data, pixels.Length, out _key) == 0) _spare = pixels;
            }
        }
        catch (Exception ex) { Diagnostics.Log("Clipsy.Capture buffer preparation failed", ex); }
        finally { lock (Gate) _preparing = false; }
    }

    private static void SuspendIfIdle()
    {
        lock (Gate)
        {
            // При смене таймера предыдущее задание уже могло попасть в очередь.
            if (!_loaded) return;
            long remaining = IdleMs - (Environment.TickCount64 - _lastRequest);
            if (remaining > 0) Idle.Change(remaining, Timeout.Infinite);
            else Release(keepDevices: true);
        }
    }

    internal static void Release(bool keepDevices = false)
    {
        lock (Gate)
        {
            if (!_loaded) return;
            Idle.Change(Timeout.Infinite, Timeout.Infinite);
            ClipsyReleaseDesktop(keepDevices ? 1 : 0);
            _spare = null;
            _loaded = keepDevices;
        }
    }

    internal static unsafe ScreenFreezeService.FrozenFrame Capture(bool includeCursor, bool incremental = true)
    {
        var bounds = ScreenFreezeService.GetVirtualScreenBounds();
        var monitors = ScreenFreezeService.EnumerateMonitors(bounds);
        if (bounds.Width <= 0 || bounds.Height <= 0 || monitors.Count is < 1 or > 64)
            throw new InvalidOperationException("No monitors are available for capture.");

        Rect desktop = new(bounds);
        Rect* screens = stackalloc Rect[monitors.Count];
        for (int i = 0; i < monitors.Count; i++) screens[i] = new(monitors[i].Bounds);
        // После возврата буфер остаётся у редактора, ядро не хранит его адрес.
        int length = checked(bounds.Width * bounds.Height * 4);
        byte[] pixels;
        FrameInfo info;
        long start = Stopwatch.GetTimestamp();
        lock (Gate)
        {
            bool prepared = incremental && _spare?.Length == length;
            pixels = prepared ? _spare! : GC.AllocateUninitializedArray<byte>(length);
            _spare = null;
            fixed (byte* data = pixels)
            {
                int hr = ClipsyGrab(in desktop, screens, monitors.Count, includeCursor ? 1 : 0,
                    data, pixels.Length, prepared ? _key : 0, out info);
                Marshal.ThrowExceptionForHR(hr);
            }
            _loaded = true;
            _lastRequest = Environment.TickCount64;
            Idle.Change(IdleMs, Timeout.Infinite);
            if (incremental && !_preparing)
                _preparing = ThreadPool.UnsafeQueueUserWorkItem(static n => Prepare(n), length, preferLocal: false);
        }
        var ready = Stopwatch.GetTimestamp();
        return new ScreenFreezeService.FrozenFrame
        {
            PixelBytes = pixels, PixelWidth = bounds.Width, PixelHeight = bounds.Height,
            VirtualBounds = bounds, Monitors = monitors, SourceQpc = info.LatestPresent,
            Backend = ScreenFreezeService.Engine.Native, CopiedPixels = info.Copied,
            CaptureStages = $"outputs={info.Updated}/{info.Outputs} acquire={Ms(start, info.Acquired):F2}ms " +
                $"map={Ms(info.Acquired, info.Mapped):F2}ms copy={Ms(info.Mapped, ready):F2}ms pixels={info.Copied} verified={info.Verified}"
        };

        static double Ms(long a, long b) => Stopwatch.GetElapsedTime(a, b).TotalMilliseconds;
    }
}
