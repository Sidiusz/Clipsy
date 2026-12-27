using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Clipsy.Services;
using ScreenRecorderLib;
using Xunit;
using Xunit.Abstractions;

namespace Clipsy.Tests;

[Collection("Recording")]
public class ConcurrentCaptureTests(ITestOutputHelper output)
{
    private readonly record struct Sample(long Time, int Grid, int All);

    // Маленькая деталь целиком помещается между узлами сетки. Параллельно
    // считаем все изменённые пиксели BGRA. Прозрачность рабочего стола не учитываем.
    private static (int Grid, int All) CountRow(ReadOnlySpan<byte> before, ReadOnlySpan<byte> now)
    {
        if (now.SequenceEqual(before)) return default;
        var a = MemoryMarshal.Cast<byte, Vector256<byte>>(before);
        var b = MemoryMarshal.Cast<byte, Vector256<byte>>(now);
        int grid = 0, all = 0;
        for (int i = 0; i < b.Length; ++i)
        {
            var diff = Vector256.Max(a[i], b[i]) - Vector256.Min(a[i], b[i]);
            uint rgb = Vector256.ExtractMostSignificantBits(Vector256.GreaterThan(diff, Vector256.Create((byte)4))) & 0x77777777u;
            // По одному биту на пиксель, даже если изменились сразу три компонента.
            uint bits = (rgb | (rgb >> 1) | (rgb >> 2)) & 0x11111111u;
            all += BitOperations.PopCount(bits);
            grid += (int)(bits & 1u);
        }
        for (int k = b.Length * Vector256<byte>.Count; k < now.Length; k += 4)
        {
            if (Math.Abs(now[k] - before[k]) <= 4 && Math.Abs(now[k + 1] - before[k + 1]) <= 4 &&
                Math.Abs(now[k + 2] - before[k + 2]) <= 4) continue;
            all++;
            if (k % 32 == 0) grid++;
        }
        return (grid, all);
    }

    [Fact]
    public void Preview_changes_include_thin_details_and_ignore_alpha()
    {
        var old = new byte[19 * 4];
        var next = new byte[old.Length];
        Assert.Equal((0, 0), CountRow(old, next));
        next[0] = 4;
        next[3] = 255;
        next[4] = next[5] = 5;
        old[8 * 4 + 2] = 255;
        old[15 * 4 + 1] = 128;
        next[16 * 4 + 2] = 5;
        next[17 * 4 + 3] = 255;
        next[18 * 4] = 255;
        Assert.Equal((2, 5), CountRow(old, next));
        Assert.Equal((2, 5), CountRow(next, old));
    }

    private sealed class Probe : IDisposable
    {
        private readonly RecordingService _service = new();
        private readonly MemoryStream _stream = new();
        private readonly Recorder _recorder;
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private byte[]? _previous;
        private byte[]? _row;
        internal readonly List<Sample> Samples = new();

        public Probe(RecorderApi api, string log)
        {
            var region = ScreenFreezeService.EnumerateMonitors().Single(m => m.IsPrimary).Bounds;
            var options = _service.CreateDisplayOptions(region, api, new AppSettings
            {
                // При одновременной записи WGC драйвер может включить курсор
                // прямо в DXGI. Запрашиваем его явно в обоих потоках.
                VideoResolution = "1080p", VideoFramerate = 60, CaptureVideoCursor = true,
                UseDirectNvenc = false, MicrophoneEnabled = false
            }, systemAudio: false);
            options.LogOptions = new LogOptions { IsLogEnabled = true, LogSeverityLevel = LogLevel.Info, LogFilePath = log };
            options.OutputOptions.IsVideoFramePreviewEnabled = true;
            _recorder = _service.CreateRecorder(options);
            _recorder.OnFrameRecorded += (_, e) =>
            {
                var frame = e.BitmapData;
                if (frame == null || frame.Data == IntPtr.Zero || frame.Stride < frame.Width * 4)
                {
                    Fail("Invalid video preview");
                    return;
                }
                long time = Stopwatch.GetTimestamp();
                // Сохраняем только один предыдущий кадр в памяти. Проверка двух
                // превью выполняется отдельно от замера задержки движков.
                int width = checked(frame.Width * 4);
                _row ??= new byte[width];
                _previous ??= new byte[checked(width * frame.Height)];
                if (_row.Length != width || _previous.Length != checked(width * frame.Height))
                {
                    Fail("Preview dimensions changed");
                    return;
                }
                int grid = 0, all = 0;
                for (int y = 0; y < frame.Height; ++y)
                {
                    Marshal.Copy(frame.Data + y * frame.Stride, _row, 0, width);
                    var previous = _previous.AsSpan(y * width, width);
                    var delta = CountRow(previous, _row);
                    if (y % 8 == 0) grid += delta.Grid;
                    all += delta.All;
                    _row.AsSpan().CopyTo(previous);
                }
                Samples.Add(new Sample(time, grid, all));
                _first.TrySetResult();
            };
            _recorder.OnRecordingComplete += (_, _) => _end.TrySetResult();
            _recorder.OnRecordingFailed += (_, e) => Fail(e.Error);
        }

        private void Fail(string message)
        {
            var error = new InvalidOperationException(message);
            _first.TrySetException(error);
            _end.TrySetException(error);
        }

        public void Start() => _recorder.Record(_stream);
        public Task Ready => _first.Task;
        public Task Stop()
        {
            _recorder.Stop();
            return _end.Task;
        }

        public void Dispose()
        {
            _service.Dispose();
            _stream.Dispose();
        }
    }

    // Событие может пересечь границу интервала. Используем каждое совпадение
    // только один раз, чтобы одно изменение не покрыло несколько пропусков.
    private static int MatchedIntervals(IEnumerable<int> reference, IEnumerable<int> observed)
    {
        var actual = observed.Order().ToArray();
        int index = 0, matched = 0;
        foreach (int expected in reference.Order())
        {
            while (index < actual.Length && actual[index] < expected - 1) index++;
            if (index == actual.Length) break;
            if (actual[index] <= expected + 1) { index++; matched++; }
        }
        return matched;
    }

    [Fact]
    public void Motion_intervals_are_matched_once_with_one_bin_tolerance()
    {
        Assert.Equal(0, MatchedIntervals([0, 1, 2], [4]));
        Assert.Equal(1, MatchedIntervals([0, 1, 2], [1]));
        Assert.Equal(3, MatchedIntervals([7, 1, 3], [4, 0, 6]));
        Assert.Equal(0, MatchedIntervals([], []));
    }

    // В каждом интервале может быть движение даже при потере каждого второго
    // кадра. При частых изменениях проверяем и их число за всё общее окно.
    private static bool CoversMotion(int changedWgc, int totalWgc, int changedClipsy) =>
        changedWgc < .70 * totalWgc || changedClipsy >= .90 * changedWgc;

    [Fact]
    public void Movement_in_every_bin_cannot_hide_half_rate_capture()
    {
        Assert.False(CoversMotion(357, 420, 209));
        Assert.False(CoversMotion(368, 420, 210));
        Assert.True(CoversMotion(345, 420, 373));
        Assert.True(CoversMotion(400, 420, 360));
        Assert.False(CoversMotion(400, 420, 359));
        Assert.True(CoversMotion(20, 420, 18));
    }

    // Два кодировщика и чтение превью нагружают GPU. В замеры задержки этот прогон не входит.
    [Fact]
    public async Task Compare_motion_on_the_same_display_at_the_same_time()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("CLIPSY_COMPARE_MOTION"), out int seconds)) return;
        Assert.InRange(seconds, 3, 30);
        var directory = Directory.CreateTempSubdirectory("clipsy_compare_").FullName;
        string path = Path.Combine(directory, "motion.log");
        try
        {
            CapturePriority.BeginRecording();
            using var timing = new RecordingTimerResolution();
            using var a = new Probe(RecorderApi.WindowsGraphicsCapture, path);
            using var b = new Probe(RecorderApi.ClipsyCapture, path);
            a.Start();
            b.Start();
            await Task.WhenAll(a.Ready, b.Ready).WaitAsync(TimeSpan.FromSeconds(30));
            await Task.Delay(300);
            var start = Stopwatch.GetTimestamp();
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            var end = Stopwatch.GetTimestamp();
            await Task.WhenAll(a.Stop(), b.Stop()).WaitAsync(TimeSpan.FromSeconds(30));
            var log = await File.ReadAllTextAsync(path);
            Assert.Contains(": Windows Graphics Capture", log);
            Assert.Contains(": Clipsy Capture", log);
            Assert.DoesNotContain("trying WGC", log);
            bool strict = Environment.GetEnvironmentVariable("CLIPSY_CONTINUOUS_MOTION") == "1";
            var wgc = Shared(a);
            var native = Shared(b);
            // Считаем оба результата до проверок, чтобы при сбое остались обе оценки.
            bool gridOk = Coverage("grid8", x => x.Grid >= 4);
            bool fullOk = Coverage("full", x => x.All >= 64);
            Assert.True(Math.Min(wgc.Length, native.Length) >= seconds * 60 * .9, "Preview rate below 90% of the 60 fps target.");
            Assert.True(gridOk && fullOk, $"Motion coverage failed: grid8={gridOk}, full={fullOk}. See both 250ms interval reports.");

            Sample[] Shared(Probe probe) => probe.Samples.Where(x => x.Time >= start && x.Time < end).ToArray();

            bool Coverage(string label, Func<Sample, bool> active)
            {
                var left = wgc.Where(active).ToArray();
                var right = native.Where(active).ToArray();
                var expected = Bins(left);
                var actual = Bins(right);
                int matched = MatchedIntervals(expected, actual);
                output.WriteLine($"Motion {label} WGC changed={left.Length}/{wgc.Length} Clipsy changed={right.Length}/{native.Length} sampled before encoding");
                output.WriteLine($"Motion {label} 250ms bins both={expected.Intersect(actual).Count()} onlyWGC={expected.Except(actual).Count()} onlyClipsy={actual.Except(expected).Count()}");
                output.WriteLine($"Motion {label} tolerant matches={matched}/{expected.Count} missed={expected.Count - matched} extra={actual.Count - matched}");
                if (!CoversMotion(left.Length, wgc.Length, right.Length))
                {
                    output.WriteLine($"Motion {label} capture fell below 90% of WGC changes during frequent movement.");
                    return false;
                }
                if (strict && (expected.Count < seconds * 4 * .95 || left.Length < wgc.Length * .95 || right.Length < native.Length * .95))
                {
                    output.WriteLine($"Motion {label} requires continuous changes in at least 95% of previews and WGC intervals.");
                    return false;
                }
                if (expected.Count < 8)
                {
                    output.WriteLine($"Motion {label} inconclusive – too few active WGC intervals to check coverage.");
                    return !strict;
                }
                return matched >= expected.Count * .90;
            }

            HashSet<int> Bins(IEnumerable<Sample> active) =>
                active.Select(x => (int)(4 * Stopwatch.GetElapsedTime(start, x.Time).TotalSeconds)).ToHashSet();
        }
        finally
        {
            CapturePriority.EndRecording();
            Directory.Delete(directory, recursive: true);
        }
    }
}
