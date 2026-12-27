using System.Diagnostics;
using System.Runtime.InteropServices;
using Clipsy.Services;
using Xunit;
using Xunit.Abstractions;
using Engine = Clipsy.Services.ScreenFreezeService.Engine;
using Frame = Clipsy.Services.ScreenFreezeService.FrozenFrame;

namespace Clipsy.Tests;

[Collection("Recording")]
public class FrameCaptureTests(ITestOutputHelper output)
{
    private readonly ScreenFreezeService _screen = new();
    private readonly bool _full = Environment.GetEnvironmentVariable("CLIPSY_FRAME_FULL") == "1";
    private readonly bool _verify = Environment.GetEnvironmentVariable("CLIPSY_FRAME_VERIFY") == "1";

    [Fact]
    public void Reopen_desktop_after_idle()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("CLIPSY_FRAME_REOPEN"), out int n)) return;
        Assert.InRange(n, 1, 50);
        var times = new List<double>();
        try
        {
            _ = Take(Engine.Native, out _);
            for (int i = 0; i < n; ++i)
            {
                if (i == 0 && Environment.GetEnvironmentVariable("CLIPSY_FRAME_REAL_IDLE") == "1")
                    Thread.Sleep(32_000);
                else
                {
                    NativeScreenCaptureService.Release(keepDevices: true);
                    Thread.Sleep(100);
                }
                var frame = Take(Engine.Native, out double elapsed);
                Assert.True(frame.SourceQpc > 0);
                Assert.Equal(frame.Monitors.Sum(m => (long)m.Bounds.Width * m.Bounds.Height), (long)frame.CopiedPixels);
                times.Add(elapsed);
            }
            Summary("Reopen", times);
        }
        finally { NativeScreenCaptureService.Release(); }
    }

    // Время охватывает весь вызов Clipsy, включая выделение памяти, GPU и сборку всех экранов.
    // Не сохраняем снимки. Меняем порядок в каждой паре, чтобы первый движок не получал преимущества.
    [Fact]
    public void Compare_ready_desktop_frames()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("CLIPSY_FRAME_SAMPLES"), out int count)) return;
        Assert.InRange(count, 2, 1000);
        if (!int.TryParse(Environment.GetEnvironmentVariable("CLIPSY_FRAME_INTERVAL_MS"), out int interval))
            interval = 150;
        Assert.InRange(interval, 0, 5000);
        bool continuous = Environment.GetEnvironmentVariable("CLIPSY_CONTINUOUS_MOTION") == "1";
        int fullCopies = 0, partialCopies = 0, unchanged = 0;
        long lastNative = 0, lastWgc = 0;
        var native = new List<double>();
        var wgc = new List<double>();
        var ageNative = new List<double>();
        var ageWgc = new List<double>();
        var strictNative = new List<double>();
        var strictWgc = new List<double>();
        var changedNative = new List<double>();
        var changedWgc = new List<double>();
        var pairedNative = new List<double>();
        var pairedWgc = new List<double>();
        var pairedNativeAge = new List<double>();
        var pairedWgcAge = new List<double>();
        var measurements = new List<(Engine Backend, double Elapsed, double Age, bool Changed, uint Copied)>();
        byte[]? previousNative = null, previousWgc = null;
        try
        {
            var first = Take(Engine.Native, out double cold);
            var reference = Take(Engine.Wgc, out double oldCold);
            output.WriteLine($"Desktop {first.PixelWidth}x{first.PixelHeight}, {first.Monitors.Count} displays, {first.PixelBytes.Length} bytes");
            output.WriteLine($"First call ms WGC={oldCold:F3} Native={cold:F3}");
            Assert.Equal(reference.VirtualBounds, first.VirtualBounds);
            Assert.Equal(reference.Monitors.ToArray(), first.Monitors.ToArray());
            output.WriteLine($"Mode full={_full} verify={_verify} interval={interval}ms samples={count}");
            var copy = first.PixelBytes.ToArray();
            Frame middle, after;
            int attempts = 0;
            if (continuous && !_verify) VerifyMovingSource();
            while (true)
            {
                // Пропускаем переход после закрытия WGC. Время проверки
                // цвета никогда не включается в измеряемую серию.
                Thread.Sleep(100);
                middle = Take(Engine.Native, out _);
                after = Take(Engine.Wgc, out _);
                if (continuous || CompareStable(reference, middle, after)) break;
                Assert.True(++attempts < 3, "Repeat the pixel comparison on a stable scene.");
                reference = after;
            }
            var withPointer = _screen.Capture(true, Engine.Native);
            Assert.NotSame(first.PixelBytes, withPointer.PixelBytes);
            lastNative = withPointer.SourceQpc;
            lastWgc = after.SourceQpc;
            previousNative = middle.PixelBytes;
            previousWgc = after.PixelBytes;
            for (int i = 0; i < count; i++)
            {
                bool a = Sample((i & 1) == 0 ? Engine.Wgc : Engine.Native);
                bool b = Sample((i & 1) == 0 ? Engine.Native : Engine.Wgc);
                if (a && b)
                {
                    pairedNative.Add(native[^1]);
                    pairedWgc.Add(wgc[^1]);
                    pairedNativeAge.Add(ageNative[^1]);
                    pairedWgcAge.Add(ageWgc[^1]);
                }
            }
            Assert.True(first.PixelBytes.AsSpan().SequenceEqual(copy), "Earlier frame was overwritten.");
            // Пишем исходные числа только после серии. Возраст -1 обозначает отсутствие
            // более новой метки. Для независимого пересчёта не нужны изображения.
            output.WriteLine("pair,backend,request_ms,source_age_ms,pixels_changed,native_copied");
            for (int i = 0; i < measurements.Count; ++i)
            {
                var m = measurements[i];
                output.WriteLine(FormattableString.Invariant(
                    $"{i / 2 + 1},{m.Backend},{m.Elapsed:F6},{m.Age:F6},{(m.Changed ? 1 : 0)},{m.Copied}"));
            }
            output.WriteLine($"Copies full={fullCopies} partial={partialCopies} unchanged={unchanged}");
            if (_full) Assert.Equal(count, fullCopies);
            if (continuous)
                Assert.True(pairedNative.Count >= count * .95, $"Only {pairedNative.Count}/{count} pairs changed on both paths.");
            if (_verify)
            {
                output.WriteLine($"Verified {count} full buffers against DXGI, new stamps={strictNative.Count} changed={changedNative.Count} repeats={count - strictNative.Count}");
                return;
            }
            Summary("WGC request", wgc);
            Summary("Native request", native);
            Summary("WGC source to ready", ageWgc);
            Summary("Native source to ready", ageNative);
            Summary("WGC updated", strictWgc);
            Summary("Native updated", strictNative);
            Summary("WGC changed", changedWgc);
            Summary("Native changed", changedNative);
            Summary("WGC paired changed", pairedWgc);
            Summary("Native paired changed", pairedNative);
            Summary("WGC paired age", pairedWgcAge);
            Summary("Native paired age", pairedNativeAge);
            output.WriteLine($"Request p50 ratio {Median(wgc) / Median(native):F3}x");
            if (strictNative.Count > 0 && strictWgc.Count > 0)
                output.WriteLine($"Updated p50 ratio {Median(strictWgc) / Median(strictNative):F3}x");
            if (pairedNative.Count > 0)
                output.WriteLine($"Paired changed p50 ratio {Median(pairedWgc) / Median(pairedNative):F3}x");
        }
        finally { NativeScreenCaptureService.Release(); }

        bool Sample(Engine engine)
        {
            if (interval > 0) Thread.Sleep(interval);
            var frame = Take(engine, out double elapsed, out long now);
            bool custom = engine == Engine.Native;
            (custom ? native : wgc).Add(elapsed);
            if (custom)
            {
                long pixels = frame.Monitors.Sum(m => (long)m.Bounds.Width * m.Bounds.Height);
                if (frame.CopiedPixels >= pixels) fullCopies++;
                else if (frame.CopiedPixels > 0) partialCopies++;
                else unchanged++;
            }
            ref long last = ref (custom ? ref lastNative : ref lastWgc);
            ref byte[]? previous = ref (custom ? ref previousNative : ref previousWgc);
            // Вне замера сравниваем все байты. Обновление метки без изменения
            // изображения не участвует в более строгом парном сравнении.
            bool changed = frame.SourceQpc > last && !frame.PixelBytes.AsSpan().SequenceEqual(previous);
            double age = frame.SourceQpc > last ? Stopwatch.GetElapsedTime(frame.SourceQpc, now).TotalMilliseconds : -1;
            measurements.Add((engine, elapsed, age, changed, frame.CopiedPixels));
            previous = frame.PixelBytes;
            if (changed) (custom ? changedNative : changedWgc).Add(elapsed);
            if (frame.SourceQpc > last)
            {
                Assert.True(frame.SourceQpc <= now);
                last = frame.SourceQpc;
                (custom ? ageNative : ageWgc).Add(age);
                (custom ? strictNative : strictWgc).Add(elapsed);
            }
            if ((custom ? native : wgc).Count <= 3)
                output.WriteLine($"{frame.Backend} {elapsed:F3}ms {frame.CaptureStages}");
            GC.KeepAlive(frame);
            return changed;
        }
    }

    // В движущейся сцене два разнесённых по времени кадра WGC могут
    // отличаться целиком. Проверяем текстуру DXGI дополнительным полным
    // чтением, затем пересоздаём сеанс без диагностики до начала замеров.
    private void VerifyMovingSource()
    {
        const string key = "CLIPSY_FRAME_VERIFY";
        var previous = Environment.GetEnvironmentVariable(key);
        NativeScreenCaptureService.Release();
        try
        {
            Environment.SetEnvironmentVariable(key, "1");
            for (int i = 0; i < 2; i++)
            {
                var frame = Take(Engine.Native, out _);
                Assert.EndsWith($"verified={frame.Monitors.Count}", frame.CaptureStages);
                if (i == 0) Thread.Sleep(30);
            }
            output.WriteLine("Verified two complete DXGI buffers before motion timing.");
        }
        finally
        {
            NativeScreenCaptureService.Release();
            Environment.SetEnvironmentVariable(key, previous);
        }
    }

    private Frame Take(Engine engine, out double elapsed) => Take(engine, out elapsed, out _);

    private Frame Take(Engine engine, out double elapsed, out long ready)
    {
        // Как и CaptureOverlayHost, повышаем приоритет до начала замера.
        CapturePriority.Boost();
        Frame frame;
        try
        {
            long start = Stopwatch.GetTimestamp();
            frame = _screen.Capture(false, engine, !_full);
            ready = Stopwatch.GetTimestamp();
            elapsed = Stopwatch.GetElapsedTime(start, ready).TotalMilliseconds;
        }
        finally { CapturePriority.Restore(); }
        Assert.Equal(engine, frame.Backend);
        if (_verify && engine == Engine.Native)
            Assert.EndsWith($"verified={frame.Monitors.Count}", frame.CaptureStages);
        Assert.Equal(checked(frame.PixelWidth * frame.PixelHeight * 4), frame.PixelBytes.Length);
        return frame;
    }

    private bool CompareStable(Frame before, Frame test, Frame after)
    {
        var a = MemoryMarshal.Cast<byte, uint>(before.PixelBytes);
        var b = MemoryMarshal.Cast<byte, uint>(test.PixelBytes);
        var c = MemoryMarshal.Cast<byte, uint>(after.PixelBytes);
        Assert.Equal(a.Length, b.Length);
        Assert.Equal(b.Length, c.Length);
        int stable = 0, different = 0, transparent = 0;
        for (int i = 0; i < a.Length; ++i)
        {
            if ((b[i] >> 24) != 255) transparent++;
            if (a[i] != c[i]) continue;
            stable++;
            if (a[i] != b[i]) different++;
        }
        output.WriteLine($"Stable WGC endpoints {stable}/{b.Length}, different={different}, transparent={transparent}");
        Assert.Equal(0, transparent);
        int confirmed = 0;
        // При расхождении цветов запрашиваем третью независимую копию.
        // Учитываем точное совпадение с GDI, сохраняя в отчёте исходную разницу WGC.
        if (different > 1000)
        {
            var control = _screen.Capture(false, Engine.Gdi);
            Assert.Equal(test.VirtualBounds, control.VirtualBounds);
            var d = MemoryMarshal.Cast<byte, uint>(control.PixelBytes);
            int strong = 0, matchedWgc = 0;
            for (int i = 0; i < a.Length; ++i)
            {
                if (a[i] != c[i] || a[i] == b[i]) continue;
                if (a[i] == d[i]) matchedWgc++;
                if (b[i] == d[i]) confirmed++;
                for (int shift = 0; shift < 24; shift += 8)
                    if (Math.Abs((int)((a[i] >> shift) & 255) - (int)((b[i] >> shift) & 255)) > 8) { strong++; break; }
            }
            output.WriteLine($"Stable differences delta>8={strong} GDI=WGC {matchedWgc} GDI=Native {confirmed}");
        }
        // В точном режиме нативное ядро уже сверило весь буфер с той же
        // поверхностью. Два разнесённых во времени WGC остаются диагностикой.
        if (_verify) return true;
        // Два одинаковых отсчёта не гарантируют отсутствия движения между ними.
        return stable >= b.Length / 2 && different - confirmed < stable * 0.01;
    }

    private static double Median(List<double> values)
    {
        var ordered = values.Order().ToArray();
        return (ordered[(ordered.Length - 1) / 2] + ordered[ordered.Length / 2]) / 2;
    }

    private void Summary(string name, List<double> values)
    {
        if (values.Count == 0) { output.WriteLine($"{name} n=0"); return; }
        var ordered = values.Order().ToArray();
        double P(double p) => ordered[(int)Math.Ceiling(ordered.Length * p) - 1];
        output.WriteLine($"{name} n={values.Count} p50={Median(values):F3} p95={P(.95):F3} p99={P(.99):F3} max={ordered[^1]:F3} ms");
    }
}
