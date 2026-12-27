using System.Linq;
using System.Runtime.InteropServices;
using Clipsy.Services;
using ScreenRecorderLib;
using Xunit;

namespace Clipsy.Tests;

[Collection("Recording")]
public class BufferedWindowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Static_window_resizes_resumes_and_finalizes_on_close(bool directNvenc)
    {
        if (Environment.GetEnvironmentVariable("CLIPSY_WINDOW_TEST") != "1") return;
        if (directNvenc && Environment.GetEnvironmentVariable("CLIPSY_VIDEO_NVENC") != "1") return;

        // Keep the test HWND outside the virtual desktop and never activate it.
        int x = GetSystemMetrics(76) + GetSystemMetrics(78) + 128;
        const uint toolNoActivate = 0x08000080, popup = 0x80000000;
        var directory = Directory.CreateTempSubdirectory("clipsy_window_");
        string path = Path.Combine(directory.FullName, "window.mp4");
        string log = Path.Combine(directory.FullName, "window.log");
        nint window = CreateWindowExW(toolNoActivate, "STATIC", "", popup, x, 0, 640, 360, 0, 0, 0, 0);
        try
        {
            Assert.NotEqual(0, window);
            Resize(640);
            using var service = new RecordingService();
            var options = new RecorderOptions
            {
                SourceOptions = new SourceOptions
                {
                    RecordingSources = new List<RecordingSourceBase>
                    {
                        new WindowRecordingSource(window)
                        {
                            IsBorderRequired = false, IsCursorCaptureEnabled = true, Stretch = StretchMode.Uniform,
                        }
                    }
                },
                OutputOptions = new OutputOptions
                {
                    RecorderMode = RecorderMode.Video, SourceRect = null,
                    OutputFrameSize = new ScreenSize(640, 360), Stretch = StretchMode.Uniform,
                },
                VideoEncoderOptions = new VideoEncoderOptions
                {
                    Encoder = new H264VideoEncoder(), Framerate = 120, Bitrate = 4_000_000,
                    UseDirectNvenc = directNvenc,
                    IsFixedFramerate = true, IsHardwareEncodingEnabled = true,
                },
                MouseOptions = new MouseOptions { IsMousePointerEnabled = true, IsMouseClicksDetected = false },
                AudioOptions = new AudioOptions { IsAudioEnabled = false },
                LogOptions = new LogOptions { IsLogEnabled = true, LogSeverityLevel = LogLevel.Info, LogFilePath = log }
            };
            var recorder = service.CreateRecorder(options);
            int callbacks = 0;
            recorder.OnFrameRecorded += (_, _) =>
            {
                // Stall longer than the capture history and force an output gap.
                if (Interlocked.Increment(ref callbacks) == 10) Thread.Sleep(480);
            };
            using var started = new ManualResetEventSlim();
            using var finished = new ManualResetEventSlim();
            string? error = null;
            recorder.OnStatusChanged += (_, e) => { if (e.Status == RecorderStatus.Recording) started.Set(); };
            recorder.OnRecordingComplete += (_, _) => finished.Set();
            recorder.OnRecordingFailed += (_, e) => { error = e.Error; started.Set(); finished.Set(); };
            recorder.Record(path);
            Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
            Assert.Null(error);
            Thread.Sleep(800); // Longer than the legacy stale-session timeout.
            Resize(320);
            Thread.Sleep(750);
            recorder.Pause();
            started.Reset();
            Resize(640);
            recorder.Resume();
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            Thread.Sleep(500);
            Assert.False(finished.IsSet, error);
            Assert.True(DestroyWindow(window));
            window = 0;
            Assert.True(finished.Wait(TimeSpan.FromSeconds(12)), "Closing the source should finalize the MP4.");
            Assert.Null(error);
            Assert.True(RecordingController.Mp4HasIndex(path));
            string trace = File.ReadAllText(log);
            Assert.Contains("Window: Clipsy Capture (buffered WGC)", trace);
            var threads = System.Text.RegularExpressions.Regex.Match(trace,
                @"Window WGC: ([1-9]\d*) received, .*worker ([1-9]\d*), reader ([1-9]\d*)");
            Assert.True(threads.Success, trace);
            Assert.NotEqual(threads.Groups[2].Value, threads.Groups[3].Value);
            if (directNvenc || trace.Contains("Window GPU soft realtime unavailable"))
                Assert.Contains("Display GPU thread priority relative +7", trace);
            else
                Assert.Contains("Display GPU thread priority soft realtime 16: 0x00000000", trace);
            var seconds = System.Text.RegularExpressions.Regex.Matches(trace,
                @"Window second (\d+): (\d+) fresh/(\d+) submitted");
            Assert.NotEmpty(seconds);
            Assert.Equal("0", seconds[0].Groups[1].Value);
            Assert.Equal(callbacks, seconds.Sum(s => int.Parse(s.Groups[3].Value)));
            int expected = callbacks;
            if (directNvenc)
            {
                var result = System.Text.RegularExpressions.Regex.Match(trace,
                    @"Direct NVENC: (\d+) encoded, (\d+) held ticks, (\d+) skipped");
                Assert.True(result.Success, trace);
                Assert.True(int.Parse(result.Groups[2].Value) > 0, trace);
                expected = int.Parse(result.Groups[1].Value);
                Assert.Equal(callbacks, expected + int.Parse(result.Groups[3].Value));
            }
            if (Environment.GetEnvironmentVariable("CLIPSY_TEST_DECODER") is { Length: > 0 } decoder)
            {
                using var file = File.OpenRead(path);
                string decoded = await VideoCaptureTests.DecodeVideo(file, decoder);
                Assert.StartsWith($"Decoded {expected} frames ", decoded);
                var gap = System.Text.RegularExpressions.Regex.Match(decoded, @"maxGap=(\d+)us");
                Assert.True(gap.Success && int.Parse(gap.Groups[1].Value) > 200_000, decoded);
            }
            Assert.DoesNotContain("Restarted Windows Graphics Capture", trace);
            Assert.DoesNotContain("Failed to get mouse data", trace);
            Assert.DoesNotContain("trying DXGI", trace);
            Assert.DoesNotContain("[ERROR]", trace);
        }
        finally
        {
            if (window != 0) DestroyWindow(window);
            directory.Delete(recursive: true);
        }

        void Resize(int width) =>
            Assert.True(SetWindowPos(window, 1, x, 0, width, 360, 0x50)); // SWP_NOACTIVATE | SWP_SHOWWINDOW
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y,
        int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
}
