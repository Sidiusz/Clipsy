using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Clipsy.Services;
using ScreenRecorderLib;
using Xunit;
using Xunit.Abstractions;

namespace Clipsy.Tests;

[Collection("Recording")]
public class VideoCaptureTests(ITestOutputHelper output)
{
    // Превью требует чтения с GPU. Проверяем его отдельно от замеров скорости.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task First_frame_after_pause_uses_the_new_region(bool cursor)
    {
        if (Environment.GetEnvironmentVariable("CLIPSY_REGION_TEST") != "1") return;
        var primary = ScreenFreezeService.EnumerateMonitors().Single(m => m.IsPrimary).Bounds;
        const int w = 640, h = 360;
        Assert.True(primary.Width >= w * 2 && primary.Height >= h * 2);
        var initial = new Rectangle(primary.X + 16, primary.Y + 16, w, h);
        var next = new Rectangle(primary.Right - w - 16, primary.Bottom - h - 16, w, h);
        var screen = new ScreenFreezeService();
        var settings = new AppSettings
        {
            VideoResolution = "Original", VideoFramerate = 60, CaptureVideoCursor = cursor,
            UseDirectNvenc = false, MicrophoneEnabled = false
        };
        var directory = Directory.CreateTempSubdirectory("clipsy_region_").FullName;
        var path = Path.Combine(directory, "capture.log");
        try
        {
            using var video = new MemoryStream();
            using var clipsy = new RecordingService();
            var options = clipsy.CreateDisplayOptions(initial, RecorderApi.ClipsyCapture, settings, systemAudio: false);
            options.LogOptions = new LogOptions { IsLogEnabled = true, LogSeverityLevel = LogLevel.Info, LogFilePath = path };
            options.OutputOptions.IsVideoFramePreviewEnabled = true;
            var recorder = clipsy.CreateRecorder(options);
            var first = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumed = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = first;
            recorder.OnFrameRecorded += (_, e) =>
            {
                var target = Volatile.Read(ref pending);
                if (target.Task.IsCompleted) return;
                var image = e.BitmapData;
                if (image == null || image.Width != w || image.Height != h ||
                    image.Data == IntPtr.Zero || image.Stride < w * 4)
                {
                    target.TrySetException(new InvalidOperationException("Missing 640x360 preview."));
                    return;
                }
                var copy = new byte[w * h * 4];
                for (int y = 0; y < h; ++y)
                    Marshal.Copy(image.Data + image.Stride * y, copy, w * 4 * y, w * 4);
                target.TrySetResult(copy);
            };
            recorder.OnRecordingFailed += (_, e) =>
            {
                var failure = new InvalidOperationException(e.Error);
                first.TrySetException(failure);
                resumed.TrySetException(failure);
                finished.TrySetException(failure);
            };
            recorder.OnRecordingComplete += (_, _) => finished.TrySetResult();
            var before = screen.Capture(cursor, ScreenFreezeService.Engine.Wgc);
            recorder.Record(video);
            var timeout = TimeSpan.FromSeconds(20);
            var frame = await first.Task.WaitAsync(timeout);
            clipsy.Pause();
            clipsy.UpdateRegion(next.X, next.Y, w, h);
            // Во время записи выход DXGI занят. Обычный запрос снимка должен
            // перейти на резервный путь без остановки рекордера.
            var paused = screen.Capture(cursor);
            Assert.Equal(SettingsService.Instance.Settings.ModernScreenshotCapture
                ? ScreenFreezeService.Engine.Wgc : ScreenFreezeService.Engine.Gdi, paused.Backend);
            output.WriteLine($"Region cursor={cursor} screenshot during pause={paused.Backend}");
            Volatile.Write(ref pending, resumed);
            clipsy.Resume();
            var second = await resumed.Task.WaitAsync(timeout);
            clipsy.Stop();
            await finished.Task.WaitAsync(timeout);
            // Контрольный снимок WGC может перевести драйвер на встроенный
            // курсор. Берём его после остановки, чтобы не сменить движок записи.
            var after = screen.Capture(cursor, ScreenFreezeService.Engine.Wgc);
            string log = await File.ReadAllTextAsync(path);
            Assert.Contains(": Clipsy Capture", log);
            Assert.DoesNotContain("trying WGC", log);
            CheckPixels("first", initial, before, frame, paused);
            CheckPixels("resumed", next, paused, second, after);
            int distinct = 0;
            for (int i = 0; i < frame.Length; i += 4)
                if (!frame.AsSpan(i, 3).SequenceEqual(second.AsSpan(i, 3))) distinct++;
            Assert.True(distinct > w * h / 50, "The two screen regions look too similar to verify the move.");
        }
        finally { Directory.Delete(directory, recursive: true); }

        void CheckPixels(string label, Rectangle area, ScreenFreezeService.FrozenFrame a,
            byte[] actual, ScreenFreezeService.FrozenFrame b)
        {
            int stable = 0, wrong = 0;
            Assert.Equal(a.VirtualBounds, b.VirtualBounds);
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var index = ((area.Y + y - a.VirtualBounds.Top) * a.PixelWidth + area.X + x - a.VirtualBounds.Left) * 4;
                var expected = a.PixelBytes.AsSpan(index, 3);
                if (!expected.SequenceEqual(b.PixelBytes.AsSpan(index, 3))) continue;
                stable++;
                if (!actual.AsSpan((y * w + x) * 4, 3).SequenceEqual(expected)) wrong++;
            }
            output.WriteLine($"Region {label} {w}x{h} stable={stable} different={wrong}");
            Assert.True(stable >= w * h / 2 && wrong < stable / 100, "Capture in a stable scene with visually distinct regions.");
        }
    }

    // После передачи текстуры в NVENC её нельзя читать до сигнала готовности.
    // Переключаем превью уже при заполненном кольце и снимаем кадр после смены масштаба.
    [Theory]
    [InlineData(RecorderApi.ClipsyCapture)]
    [InlineData(RecorderApi.WindowsGraphicsCapture)]
    public async Task Late_preview_and_snapshot_keep_the_output_size_after_resize(RecorderApi api)
    {
        if (Environment.GetEnvironmentVariable("CLIPSY_REGION_TEST") != "1") return;
        var screen = ScreenFreezeService.EnumerateMonitors().Single(m => m.IsPrimary).Bounds;
        Assert.True(screen.Width >= 1280 && screen.Height >= 720);
        var settings = new AppSettings
        {
            VideoResolution = "720p", VideoFramerate = 60, CaptureVideoCursor = true,
            UseDirectNvenc = Environment.GetEnvironmentVariable("CLIPSY_VIDEO_NVENC") == "1",
            MicrophoneEnabled = false
        };
        var directory = Directory.CreateTempSubdirectory("clipsy_preview_").FullName;
        var path = Path.Combine(directory, "capture.log");
        try
        {
            using var video = new MemoryStream();
            using var clipsy = new RecordingService();
            var firstArea = new Rectangle(screen.Left, screen.Top, 1280, 720);
            var options = clipsy.CreateDisplayOptions(firstArea, api, settings, systemAudio: false);
            options.LogOptions = new LogOptions { IsLogEnabled = true, LogSeverityLevel = LogLevel.Info, LogFilePath = path };
            var recorder = clipsy.CreateRecorder(options);
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var preview = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int phase = 0, frames = 0;
            recorder.OnFrameRecorded += (_, e) =>
            {
                if (Interlocked.Increment(ref frames) >= 15) first.TrySetResult();
                var image = e.BitmapData;
                if (image == null || image.Data == IntPtr.Zero) return;
                if (image.Width != 1280 || image.Height != 720 || image.Stride < 1280 * 4)
                {
                    var error = new InvalidOperationException($"Preview {image.Width}x{image.Height}");
                    preview.TrySetException(error);
                    resized.TrySetException(error);
                }
                else if (Volatile.Read(ref phase) == 0) preview.TrySetResult();
                else resized.TrySetResult();
            };
            recorder.OnRecordingComplete += (_, _) => finished.TrySetResult();
            recorder.OnRecordingFailed += (_, e) =>
            {
                var error = new InvalidOperationException(e.Error);
                foreach (var task in new[] { first, preview, resized, finished }) task.TrySetException(error);
            };
            var timeout = TimeSpan.FromSeconds(15);
            recorder.Record(video);
            await first.Task.WaitAsync(timeout);
            SetPreview(true);
            await preview.Task.WaitAsync(timeout);
            clipsy.Pause();
            CheckSnapshot();
            clipsy.UpdateRegion(screen.Right - 640, screen.Bottom - 360, 640, 360);
            Volatile.Write(ref phase, 1);
            clipsy.Resume();
            await resized.Task.WaitAsync(timeout);
            SetPreview(false);
            // Без задержки между паузой и возобновлением меняем область несколько
            // раз подряд. Старый кадр не должен удерживать заимствованную поверхность.
            for (int i = 0; i < 3; i++)
            {
                await Task.Delay(125);
                clipsy.Pause();
                clipsy.UpdateRegion(screen.Left + i * 8, screen.Top, 640, 360);
                clipsy.Resume();
            }
            await Task.Delay(150);
            CheckSnapshot();
            await Task.Delay(300);
            clipsy.Stop();
            await finished.Task.WaitAsync(timeout);
            string trace = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("trying WGC", trace);
            Assert.DoesNotContain("Display target unavailable", trace);
            var label = settings.UseDirectNvenc ? "NVENC" : "MF";
            var report = Regex.Match(trace, $@"Display encoder {label}: (\d+) direct, (\d+) (?:pooled )?copies");
            Assert.True(report.Success && int.Parse(report.Groups[2].Value) > 0, trace);
            int direct = int.Parse(report.Groups[1].Value);
            if (api == RecorderApi.ClipsyCapture) Assert.True(direct > 6, trace);
            else
            {
                Assert.Equal(0, direct);
                Assert.True(Regex.Matches(trace, ": Windows Graphics Capture").Count >= 4, trace);
            }
            Assert.True(video.Length > 1024);
            output.WriteLine($"{api} {report.Value}, preview and snapshots 1280x720, source 640x360");

            void CheckSnapshot()
            {
                using var snapshot = new MemoryStream();
                Assert.True(recorder.TakeSnapshot(snapshot));
                snapshot.Position = 0;
                using var bitmap = Image.FromStream(snapshot);
                Assert.Equal(new Size(1280, 720), bitmap.Size);
            }

            void SetPreview(bool enabled) => Assert.True(recorder.GetDynamicOptionsBuilder()
                .SetDynamicOutputOptions(new DynamicOutputOptions
                {
                    SourceRect = null, IsVideoCaptureEnabled = null,
                    IsVideoFramePreviewEnabled = enabled, VideoFramePreviewSize = null
                }).Apply());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    // После Resume часы могут остановиться повторно, если поток записи уже
    // вошёл в обработку паузы. Важно проверить и скорость после первого кадра.
    [Theory]
    [InlineData(RecorderApi.ClipsyCapture)]
    [InlineData(RecorderApi.WindowsGraphicsCapture)]
    public async Task Resume_keeps_the_media_clock_running(RecorderApi api)
    {
        if (Environment.GetEnvironmentVariable("CLIPSY_REGION_TEST") != "1") return;
        var screen = ScreenFreezeService.EnumerateMonitors().Single(m => m.IsPrimary).Bounds;
        var settings = new AppSettings
        {
            VideoResolution = "1080p", VideoFramerate = 60, MicrophoneEnabled = false,
            UseDirectNvenc = Environment.GetEnvironmentVariable("CLIPSY_VIDEO_NVENC") == "1"
        };
        using var video = new MemoryStream();
        using var clipsy = new RecordingService();
        var options = clipsy.CreateDisplayOptions(screen, api, settings, systemAudio: false);
        var recorder = clipsy.CreateRecorder(options);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int frames = 0;
        recorder.OnFrameRecorded += (_, _) =>
        {
            if (Interlocked.Increment(ref frames) >= 12) first.TrySetResult();
        };
        recorder.OnRecordingComplete += (_, _) => finished.TrySetResult();
        recorder.OnRecordingFailed += (_, e) =>
        {
            var error = new InvalidOperationException(e.Error);
            first.TrySetException(error);
            finished.TrySetException(error);
        };
        var timeout = TimeSpan.FromSeconds(15);
        recorder.Record(video);
        await first.Task.WaitAsync(timeout);
        foreach (int delay in new[] { 0, 1, 5, 12, 60 })
        {
            clipsy.Pause();
            if (delay > 0) await Task.Delay(delay);
            clipsy.Resume();
            await Task.Delay(100);
        }
        // Не учитываем открытие сессии на первом такте после паузы.
        await Task.Delay(250);
        int start = Volatile.Read(ref frames);
        var time = Stopwatch.StartNew();
        await Task.Delay(1000);
        int count = Volatile.Read(ref frames) - start;
        time.Stop();
        clipsy.Stop();
        await finished.Task.WaitAsync(timeout);
        output.WriteLine($"{api} resumed {count} frames in {time.ElapsedMilliseconds} ms");
        Assert.True(count >= settings.VideoFramerate * time.Elapsed.TotalSeconds * .75,
            $"Slow recording after resume: {count} frames in {time.ElapsedMilliseconds} ms");
        Assert.True(video.Length > 1024);
    }

    [Fact]
    public async Task Compare_ready_video_frames()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("CLIPSY_VIDEO_SECONDS"), out int seconds)) return;
        Assert.InRange(seconds, 2, 60);
        var primary = ScreenFreezeService.EnumerateMonitors().Single(m => m.IsPrimary).Bounds;
        var settings = new AppSettings
        {
            MicrophoneEnabled = false,
            CaptureVideoCursor = Environment.GetEnvironmentVariable("CLIPSY_VIDEO_CURSOR") != "0",
            UseDirectNvenc = Environment.GetEnvironmentVariable("CLIPSY_VIDEO_NVENC") == "1",
            VideoCodec = Environment.GetEnvironmentVariable("CLIPSY_VIDEO_CODEC") ?? "H.264",
            VideoResolution = Environment.GetEnvironmentVariable("CLIPSY_VIDEO_RESOLUTION") ?? "1080p",
            VideoFramerate = int.TryParse(Environment.GetEnvironmentVariable("CLIPSY_VIDEO_FPS"), out int fps) ? fps : 60
        };
        Assert.InRange(settings.VideoFramerate, 10, 240);
        var engines = new[] { RecorderApi.WindowsGraphicsCapture, RecorderApi.ClipsyCapture };
        if (Environment.GetEnvironmentVariable("CLIPSY_VIDEO_ENGINE") is { Length: > 0 } name)
            engines = [engines.Single(api => api.ToString() == name)];
        if (Environment.GetEnvironmentVariable("CLIPSY_VIDEO_REVERSE") == "1") Array.Reverse(engines);
        var directory = Directory.CreateTempSubdirectory("clipsy_frames_").FullName;
        try
        {
            output.WriteLine($"Video {primary.Width}x{primary.Height} to {settings.VideoResolution} fps={settings.VideoFramerate} cursor={settings.CaptureVideoCursor} NVENC={settings.UseDirectNvenc} seconds={seconds} refresh={RecordingService.ResolveFramerate(0)}");
            if (!int.TryParse(Environment.GetEnvironmentVariable("CLIPSY_VIDEO_PAIRS"), out int pairs)) pairs = 1;
            Assert.InRange(pairs, 1, 5);
            for (int i = 0; i < pairs; ++i)
            {
                foreach (var api in engines)
                    await Record(api, primary, settings, directory, seconds, i);
                Array.Reverse(engines);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private async Task Record(RecorderApi api, Rectangle region, AppSettings settings, string directory, int seconds, int pair)
    {
        var log = Path.Combine(directory, $"{pair}_{api}.log");
        using var video = new MemoryStream();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (Environment.GetEnvironmentVariable("CLIPSY_VIDEO_NORMAL_PRIORITY") != "1")
                CapturePriority.BeginRecording();
            using var timing = new RecordingTimerResolution();
            using var clipsy = new RecordingService();
            var options = clipsy.CreateDisplayOptions(region, api, settings, systemAudio: false);
            Assert.False(options.AudioOptions.IsAudioEnabled);
            if (Environment.GetEnvironmentVariable("CLIPSY_VIDEO_SOFTWARE") == "1")
            {
                Assert.False(settings.UseDirectNvenc);
                options.VideoEncoderOptions.IsHardwareEncodingEnabled = false;
            }
            if (Environment.GetEnvironmentVariable("CLIPSY_VIDEO_SILENCE") == "1")
            {
                Assert.False(options.AudioOptions.IsInputDeviceEnabled);
                Assert.False(options.AudioOptions.IsOutputDeviceEnabled);
                options.AudioOptions.IsAudioEnabled = true;
            }
            options.LogOptions = new LogOptions { IsLogEnabled = true, LogSeverityLevel = LogLevel.Info, LogFilePath = log };
            var recorder = clipsy.CreateRecorder(options);
            if (Environment.GetEnvironmentVariable("CLIPSY_VIDEO_NUMBERED") == "1")
            {
                int index = 0;
                var badge = new byte[256 * 32 * 4];
                void MarkNext()
                {
                    // Нижняя строка инверсная. Потеря оверлея или наложение на
                    // чужой кадр обнаружится после декодирования всего ролика.
                    for (int y = 0; y < 32; ++y)
                    for (int x = 0; x < 256; ++x)
                    {
                        int p = (y * 256 + x) * 4;
                        var white = ((index >> (x / 16)) & 1) != (y / 16);
                        badge[p] = badge[p + 1] = badge[p + 2] = white ? (byte)255 : (byte)0;
                        badge[p + 3] = 255;
                    }
                    recorder.SetVideoBadge(badge, 256, 32, 2);
                    ++index;
                }
                MarkNext();
                recorder.OnFrameRecorded += (_, _) => MarkNext();
            }
            recorder.OnStatusChanged += (_, e) => { if (e.Status == RecorderStatus.Recording) started.TrySetResult(); };
            recorder.OnRecordingComplete += (_, _) => finished.TrySetResult();
            recorder.OnRecordingFailed += (_, e) =>
            {
                var error = new InvalidOperationException(e.Error);
                started.TrySetException(error);
                finished.TrySetException(error);
            };
            var timer = Stopwatch.StartNew();
            recorder.Record(video);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
            output.WriteLine($"{api} start {timer.Elapsed.TotalMilliseconds:F1} ms");
            using var process = Process.GetCurrentProcess();
            long start = Stopwatch.GetTimestamp();
            var cpu = process.TotalProcessorTime;
            var duration = Task.Delay(TimeSpan.FromSeconds(seconds));
            if (Environment.GetEnvironmentVariable("CLIPSY_VIDEO_SNAPSHOT") == "1")
            {
                await Task.Delay(500);
                using var snapshot = new MemoryStream();
                Assert.True(recorder.TakeSnapshot(snapshot));
                Assert.True(snapshot.Length > 1024);
                output.WriteLine($"Snapshot {snapshot.Length} bytes");
            }
            await duration;
            var used = process.TotalProcessorTime - cpu;
            long end = Stopwatch.GetTimestamp();
            clipsy.Stop();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
            // Общие часы QPC дают возможность сравнивать внешний рендер точно
            // на отрезке записи. Запуск, завершение и декодирование остаются за его границами.
            output.WriteLine($"Window {api} qpc={start},{end},{Stopwatch.Frequency} cpuTicks={used.Ticks}");
        }
        finally
        {
            CapturePriority.EndRecording();
            if (File.Exists(log))
                foreach (var line in File.ReadLines(log))
                    if (line.Contains("Display ") || line.Contains("NVENC") || line.Contains("ERROR") || line.Contains("trying WGC"))
                        output.WriteLine(line);
        }

        string trace = await File.ReadAllTextAsync(log);
        Assert.True(video.Length > 1024);
        Assert.Equal("ftyp", System.Text.Encoding.ASCII.GetString(video.GetBuffer(), 4, 4));
        output.WriteLine($"{api} MP4 {video.Length} bytes");
        var decoder = Environment.GetEnvironmentVariable("CLIPSY_TEST_DECODER");
        if (Environment.GetEnvironmentVariable("CLIPSY_VIDEO_NUMBERED") == "1")
            Assert.False(string.IsNullOrWhiteSpace(decoder), "CLIPSY_TEST_DECODER is required for numbered frames.");
        if (decoder is { Length: > 0 })
            await VerifyVideo(video, decoder, trace, seconds, settings.VideoFramerate, RecordingService.ResolveOutputSize(
                settings.VideoResolution, region.Width, region.Height));

        Assert.Contains(api == RecorderApi.ClipsyCapture ? ": Clipsy Capture" : ": Windows Graphics Capture", trace);
        Assert.DoesNotContain("trying WGC", trace);
        if (api == RecorderApi.ClipsyCapture && Environment.GetEnvironmentVariable("CLIPSY_VIDEO_BUFFERED") == "1")
            Assert.Contains("Clipsy Capture (buffered WGC)", trace);
        if (Environment.GetEnvironmentVariable("CLIPSY_VIDEO_SOFTWARE") == "1")
            Assert.Contains("Display Media Foundation: hardware transforms disabled", trace);
        if (Environment.GetEnvironmentVariable("CLIPSY_EXPECT_NVENC_FALLBACK") == "1")
        {
            Assert.True(settings.UseDirectNvenc);
            Assert.Contains("Direct NVENC unavailable", trace);
            Assert.Contains("Display Media Foundation:", trace);
            Assert.DoesNotContain("Direct NVENC: ", trace);
        }
        else if (settings.UseDirectNvenc)
        {
            Assert.Contains("Direct NVENC: ", trace);
            var buffers = Regex.Match(trace, @"Direct NVENC H26[45] .*?, (\d+) async textures");
            Assert.True(buffers.Success, trace);
            var (w, h) = RecordingService.ResolveOutputSize(settings.VideoResolution, region.Width, region.Height);
            int expected = settings.VideoFramerate >= 60 && (long)w * h <= 4096 * 1024 ? 10 : 6;
            Assert.Equal(expected, int.Parse(buffers.Groups[1].Value));
            var queue = Regex.Match(trace, @"Direct NVENC queue: avg [\d.,]+ pending, peak (\d+), drain (\d+)");
            Assert.True(queue.Success, trace);
            int peak = int.Parse(queue.Groups[1].Value);
            Assert.InRange(peak, 0, expected);
            Assert.InRange(int.Parse(queue.Groups[2].Value), 0, peak);
        }
        if (Environment.GetEnvironmentVariable("CLIPSY_VIDEO_DIRECT") == "1")
        {
            // Принудительная проверка пути с масштабированием на поддерживаемом GPU.
            var direct = Regex.Match(trace, @"Display encoder (MF|NVENC): (\d+) direct, (\d+) (?:pooled )?copies");
            Assert.True(direct.Success, trace);
            int frames = int.Parse(direct.Groups[2].Value);
            if (api == RecorderApi.ClipsyCapture)
                Assert.True(frames > seconds * settings.VideoFramerate * .9, direct.Value);
            else
                Assert.Equal(0, frames);
            Assert.DoesNotContain("Display target unavailable", trace);
        }
        var cadence = Regex.Match(trace, @"Display direct: (\d+) ticks, (\d+) with fresh input, longest repeat (\d+) ticks");
        Assert.True(cadence.Success);
        int ticks = int.Parse(cadence.Groups[1].Value), fresh = int.Parse(cadence.Groups[2].Value);
        int longest = int.Parse(cadence.Groups[3].Value);
        Assert.True(ticks >= seconds * settings.VideoFramerate * .90, cadence.Value);
        Assert.InRange(fresh, 1, ticks);
        output.WriteLine($"{api} input {fresh}/{ticks} ({100.0 * fresh / ticks:F1}%) longest repeat {longest}");
        // Проверять частоту реальных обновлений можно при непрерывном движении на мониторе.
        if (Environment.GetEnvironmentVariable("CLIPSY_CONTINUOUS_MOTION") == "1")
            Assert.True(fresh >= ticks * .95 && longest <= 3, cadence.Value);
        if (Environment.GetEnvironmentVariable("CLIPSY_FRAME_PROFILE") == "1")
        {
            Assert.Contains("Display ready request", trace);
            Assert.Contains("Display ready age", trace);
            Assert.Contains("Display ready fresh interval", trace);
            Assert.DoesNotContain("timing failed", trace);
        }
    }

    // VerifyVideo.cpp проверяет декодирование в памяти, размер и порядок меток MP4.
    internal static async Task<string> DecodeVideo(Stream video, string exe, bool numbered = false, bool silence = false)
    {
        Assert.True(Path.IsPathFullyQualified(exe) && File.Exists(exe));
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (numbered) info.ArgumentList.Add("--numbered");
        if (silence) info.ArgumentList.Add("--silence");
        using var process = Process.Start(info)!;
        var lines = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        video.Position = 0;
        await video.CopyToAsync(process.StandardInput.BaseStream);
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(); throw; }
        string error = await errors;
        Assert.True(process.ExitCode == 0 && error.Length == 0, error);
        return (await lines).Trim();
    }

    private async Task VerifyVideo(MemoryStream video, string exe, string trace, int seconds, int fps, (int w, int h) size)
    {
        bool numbered = Environment.GetEnvironmentVariable("CLIPSY_VIDEO_NUMBERED") == "1";
        bool silence = Environment.GetEnvironmentVariable("CLIPSY_VIDEO_SILENCE") == "1";
        string decoded = await DecodeVideo(video, exe, numbered, silence);
        output.WriteLine(decoded);
        var match = Regex.Match(decoded, $@"Decoded (\d+) frames {size.w}x{size.h} span=(\d+)ms maxGap=(\d+)us");
        Assert.True(match.Success, decoded);
        if (silence)
        {
            var audio = Regex.Match(decoded, @"Silent PCM (\d+)ms start=(-?\d+)ms end=(-?\d+)ms");
            Assert.True(audio.Success, decoded);
            int videoMs = int.Parse(match.Groups[2].Value) + (int)Math.Round(1000.0 / fps);
            // Allow for priming and the last incomplete AAC packet.
            Assert.InRange(int.Parse(audio.Groups[1].Value) - videoMs, -60, 60);
            Assert.InRange(int.Parse(audio.Groups[2].Value), -60, 60);
            Assert.InRange(int.Parse(audio.Groups[3].Value) - videoMs, -60, 60);
        }
        if (Environment.GetEnvironmentVariable("CLIPSY_CONTINUOUS_MOTION") == "1")
            Assert.InRange(int.Parse(match.Groups[3].Value), 1, 1_500_000 / fps);
        if (numbered)
        {
            var ids = Regex.Match(decoded, @"Numbered invalid=0 reordered=0 duplicates=(\d+) skipped=(\d+) last=(\d+)");
            Assert.True(ids.Success, decoded);
            var nv = Regex.Match(trace, @"Direct NVENC: (\d+) encoded, (\d+) held ticks, (\d+) skipped");
            Assert.Equal(trace.Contains("Direct NVENC: "), nv.Success);
            int skipped = nv.Success ? int.Parse(nv.Groups[3].Value) : 0;
            Assert.Equal(0, int.Parse(ids.Groups[1].Value));
            Assert.InRange(int.Parse(ids.Groups[2].Value), 0, skipped);
            Assert.InRange(int.Parse(ids.Groups[3].Value), (int)(seconds * fps * .95) - 1, (seconds + 1) * fps);
            if (nv.Success) Assert.Equal(nv.Groups[1].Value, match.Groups[1].Value);
        }
        Assert.InRange(int.Parse(match.Groups[2].Value), seconds * 1000 - 250, seconds * 1000 + 1000);
        Assert.InRange(int.Parse(match.Groups[1].Value), (int)(seconds * fps * .95), (seconds + 1) * fps);
    }
}
