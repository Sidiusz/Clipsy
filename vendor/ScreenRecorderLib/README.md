# Clipsy recorder patches

This package builds ScreenRecorderLib 6.6.0 from upstream commit
`39ad1e2f1750fa06669b73743dbbaa25371dec21` with recording fixes:

- `RecorderApi.ClipsyCapture` uses the repository's `Clipsy.Capture.dll` for display and region capture. For a full SDR monitor, the native library opens a free-threaded Windows Graphics Capture (WGC) frame pool on the encoder's D3D11 device. Windows supplies the frames and cursor. Clipsy controls sample selection, scaling and the transfer to the encoder. There is no game hook or CPU readback in the recording path.
- Buffered monitor and window sessions start on the first read after encoder initialization. The buffered path leases the current surface through repeats and snapshots. At 60 fps it can keep up to 15 additional BGRA surfaces. At 30 fps it can keep up to eight. The recorder sizes this pool using one eighth of the remaining [local DXGI budget](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_4/ns-dxgi1_4-dxgi_query_video_memory_info), with a minimum of four surfaces in total. Monitors above 4,194,304 pixels and devices without budget information use four.
- Late frames increase the target history to at most three periods or 83 ms. Each second of steady input sheds one extra period gradually. The scheduler can recover up to 15 extra ticks within 250 ms and keeps the recoverable tail of longer stalls on the original media clock. A full display can wait up to 9 ms after an empty poll. Retries stop while catching up or after two misses. Missing source frames can still produce repeated pictures at a constant output rate.
- A single window uses a WGC capture item created for the selected HWND and the cursor provided by WGC. A static window can repeat without restarting the session. Resizing starts a correctly sized pool on the same item, minimizing produces black frames, and restoring or resuming discards stale frames. Closing the window finalizes the recording.
- For single-window Media Foundation capture above 60 fps the recording device requests [DXGI soft realtime priority 16](https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgidevice-setgputhreadpriority). This lets capture and conversion keep up under GPU contention while periodically yielding to other work. Clipsy reapplies the device priority when the process GPU scheduling class changes during recording. If the driver rejects it, Clipsy uses the existing relative +7 priority. Other capture modes retain +7.
- Above 60 fps the WGC worker drains each window's free-threaded pool into a queue of up to 14 GPU surfaces. The recorder selects frames by timestamp and owns all rendering. The window log reports incoming timestamps, queue evictions, peak depth, the longest source interval and both thread IDs. These counters cover the current pool and reset on recreation.
- For these windows the WGC pool allows up to 32 surfaces within the same memory budget. Spare surfaces let Windows continue capture while the GPU is still reading older frames. With Direct NVENC off, the recorder submits pending GPU commands after rendering each frame without waiting for completion.
- Region capture, screenshots and displays where the native pool cannot open use DXGI Desktop Duplication. On a single display Clipsy can combine cropping, pointer composition and scaling into one GPU pass. A repeated image is reusable only if the pointer and requested region also match.
- Unsupported displays, including rotated outputs, non-SDR color spaces and other adapters, can fall back to WGC independently. If a visible pointer is embedded in the desktop surface and the user asked to exclude it, Clipsy also switches to WGC. Capture errors at startup can still use the legacy compositor. Window capture never switches to a monitor.
- The same library also serves the screenshot editor. It returns an independent opaque BGRA buffer and checks desktop updates on each request. After 30 seconds of inactivity the editor closes duplication sessions and releases the frame buffers while keeping the D3D11 devices ready.
- On systems supporting MinUpdateInterval the monitor pool sets the shortest whole-millisecond delay that can skip surplus refreshes, capped at 75% of the output period. At 180 Hz and 60 fps this is 12 ms. If the refresh rate is unknown or below twice the capture rate, the interval is zero. The separate WGC path always requests zero.
- For window recordings above 60 fps, the log summarizes up to the first 60 seconds after capture ends. Second zero starts at the first video timestamp. Each line counts selected WGC frames, submissions and extra MF surfaces. Holds are estimated from repeated inputs and sample durations. Acquisition overrun excludes the planned timer wait. Write latency includes texture preparation and submission. These timings do not measure hardware completion or prove that two decoded images differ.
- For regular MP4 files the Media Foundation input and output declare the same frame rate. This prevents the sink from expanding a long sample into a queue of duplicate frames during capture and finalization.
- Schedule constant-rate capture against the media clock so frame-copy overhead does not accumulate in every frame interval. Variable-rate recording keeps the upstream behavior.
- Preserve the clean DXGI background while paused. Reopen active WGC display sessions on resume so frames queued during the pause stay out of the recording. Region updates, preview readback and manual snapshots share the same frame boundary.
- For SDR video [DuplicateOutput1](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_5/nf-dxgi1_5-idxgioutput5-duplicateoutput1) accepts BGRA8 and RGBA8. The shader writes BGRA8 for both. Release the DXGI frame after copying the clean background. Holding the surface until the next zero-timeout poll yielded about 30 changed frames per second at 60 fps on our 144 Hz test system. CPU screenshots still request BGRA8 only.
- `Recorder.SetVideoBadge` accepts a premultiplied BGRA bitmap and composites it onto the private output texture before encoding. Corners 0–3 are bottom left, bottom right, top left and top right. An empty array clears the image.
- `RecorderApi.WindowsGraphicsCapture` samples the visible desktop on the encoder's D3D11 device. Open sessions only for monitors inside the crop. Pass a full display straight through, or compose just the requested rectangle when recording a region.
- When downscaling a whole monitor with matching aspect ratio, sample the WGC surface directly into the output-sized texture before releasing the frame. Partial crops, spanned regions and incompatible surfaces keep the native copy.
- The separate `RecorderApi.WindowsGraphicsCapture` path skips queued samples older than one output frame interval (capped at 50 ms) when a newer one exists. On a full DXGI display, a missed poll can wait up to 3 ms for a late present. The wait shrinks at high frame rates and stops after two misses or when catching up.
- `VideoEncoderOptions.UseDirectNvenc` defaults to false and is available only for H.264 High and H.265 Main. Selecting VP9 or AV1 clears it, including for the intermediate recording. On the separate WGC path it selects six buffers and up to 12 ms to retry late full-display frames. Retries stop after two misses.
- Direct NVENC submits at most one picture per capture tick. Missed deadlines beyond the capture history extend the sample duration on the requested frame grid. The log counts these extra intervals as held ticks. Each pending picture retains its own timestamps through asynchronous completion. The MP4 can contain longer samples during overload.
- After each NVENC submission, pass completed packets to the MP4 writer in order. When the ring is full, reclaim the oldest slot before rendering directly into it. The queue log reports outstanding pictures after polling and at shutdown.
- Calculate PCM sample counts from adjacent timestamps in 100 ns units. Clear pending audio on pause, handle silent WASAPI packets in the recorder's own buffer and insert missing samples in packet order on short discontinuities.
- Direct NVENC uses asynchronous completion events and the P4 low-latency CBR preset. At 60 fps or faster with up to 4,194,304 output pixels it registers ten BGRA textures. Other modes use six. Media Foundation handles audio and MP4 muxing, and encodes video if opening NVENC fails. The NVIDIA driver DLL loads from System32. The MIT-licensed NVIDIA header is from [nv-codec-headers n12.2.72.0](https://github.com/FFmpeg/nv-codec-headers/blob/n12.2.72.0/include/ffnvcodec/nvEncodeAPI.h).
- For windows above 60 fps, select a frame on each encoder tick from a short history. Use frames at least one interval behind the tick and replace a frame older than two intervals if a newer eligible frame exists. Waiting for late frames on the recording thread can bunch up repeated pictures when the source runs below the output rate.
- For a single display or window the GPU can render directly to a free NVENC input or a reusable D3D11 texture. Media Foundation allocates these textures on demand. The pool normally allows eight. Above 60 fps it allows up to 24 if they fit within 192 MiB, retaining the eight-slot minimum for large frames. [IMFTrackedSample](https://learn.microsoft.com/en-us/windows/win32/api/mfidl/nf-mfidl-imftrackedsample-setallocator) signals when Media Foundation releases each texture. When the high-rate pool is larger than eight slots and every slot is in use, the recorder renders directly into a single-use surface owned by the sample. The private-copy path remains available if the render target cannot be prepared. Unscaled BGRA regions without a visible pointer can be copied straight to the encoder. The clean capture texture remains independent of the video badge.
- The native log distinguishes source timestamps, skipped samples, fresh input ticks and repeated ticks. A fresh timestamp can still show a static image. Submission timings include copying and waiting for queue space. GPU execution is asynchronous. A direct submission avoids the intermediate encoder copy. Desktop acquisition and the codec can still perform their own copies.

The package contains rebuilt x64 and ARM64 libraries. Clipsy's normal build restores
the checked-in package from `vendor/packages`; it does not require a C++ toolchain.
The upstream MIT license is included.

## Rebuild

Install Visual Studio C++ v143 tools for x64 and ARM64, C++/CLI support, ATL, Windows SDK 10.0.26100
or newer, and the .NET Framework 4.8 targeting pack. ARM64 linking also needs the
.NET Framework 4.8.1 SDK's ARM64 import libraries.

Run `vendor/ScreenRecorderLib/rebuild.ps1` from PowerShell. It checks the upstream
commit, applies `capture.patch`, copies the local capture and encoder headers, builds both architectures,
runs the frame pacing tests, and packs the local NuGet dependency. Review the
package hash and changes before committing a rebuilt package.

## Compare ready frames

Run in a fresh PowerShell session at the repository root. The examples use the
actual display. The comparisons below keep screenshots and MP4s in memory,
disable audio, and write timing data to the test output. Start with an SDR
primary monitor. A fallback fails the forced-engine comparisons.

```powershell
dotnet build .\Clipsy.Tests\Clipsy.Tests.csproj -c Release -p:Platform=x64
$test = @('test', '.\Clipsy.Tests\Clipsy.Tests.csproj', '-c', 'Release', '-p:Platform=x64', '--no-build', '--logger', 'console;verbosity=detailed')
$env:CLIPSY_FRAME_SAMPLES = '72'
$env:CLIPSY_FRAME_INTERVAL_MS = '75'
dotnet @test --filter FullyQualifiedName~FrameCaptureTests.Compare_ready_desktop_frames

$env:CLIPSY_VIDEO_SECONDS = '8'
$env:CLIPSY_VIDEO_PAIRS = '2'
$env:CLIPSY_FRAME_PROFILE = '1'
dotnet @test --filter FullyQualifiedName~VideoCaptureTests.Compare_ready_video_frames
```

- The screenshot timer spans the call to `ScreenFreezeService.Capture`. Compare `paired changed` medians, the number of qualifying pairs, tail latencies and source ages. A pair requires both a newer source timestamp and different pixels on each path. The first request is reported separately. Set `CLIPSY_FRAME_FULL=1` for full copies without a prepared buffer. Use `CLIPSY_FRAME_VERIFY=1` in a separate run to verify every output pixel before drawing the cursor against a full copy of the same DXGI surface.
- The video timer starts after frame pacing and ends after a D3D11 event completes on the processed texture before encoding. Only strictly increasing source timestamps after the first frame enter the distribution. A new timestamp can still carry the same pixels. Source age, fresh intervals, repeats, encoder output and actual motion are separate checks. The GPU wait is disabled in normal operation. To repeat without profiling set `CLIPSY_FRAME_PROFILE=0`.
- `CLIPSY_FRAME_PROFILE=2` logs CPU submission timing, source timestamp intervals and sampled peak local video memory for the process. It does not wait for GPU completion. The age is the signed difference between submission and the source timestamp. The log reports the first age separately so a stale initial frame is visible. Use mode 1 only for GPU completion tests since it serializes the pipeline.
- With the test decoder, `CLIPSY_VIDEO_SILENCE=1` requests an AAC track while both audio devices stay disabled. The decoder checks PCM length and track timing, and reads the visible picture size even when HEVC storage uses padded rows.
- Set CLIPSY_VIDEO_BUFFERED=1 to require the native monitor pool on the Clipsy path. CLIPSY_VIDEO_SOFTWARE=1 disables hardware encoder transforms for tests with direct NVENC off. CLIPSY_EXPECT_NVENC_FALLBACK=1 verifies a requested NVENC session on a system where it cannot open. The MF log distinguishes permission to use hardware from explicit confirmation by the encoder.
- Each video pair reverses the previous order. The default comparison uses 1080p, 60 fps, the cursor, H.264 and Media Foundation. Override with `CLIPSY_VIDEO_RESOLUTION`, `CLIPSY_VIDEO_FPS`, `CLIPSY_VIDEO_CURSOR` and `CLIPSY_VIDEO_NVENC`. Select the same scene, resolution, refresh rate, power settings and load for both paths.
- For a single capture path set `CLIPSY_VIDEO_ENGINE` to `ClipsyCapture` or `WindowsGraphicsCapture`. The `Window` log entry contains the recording interval in QPC ticks, QPC frequency and recorder process CPU time in 100 ns units. Disable profiling for FPS comparisons. Use `CLIPSY_VIDEO_DIRECT=1` to require direct submissions on a supported single display with scaling.
- Run `VideoCaptureTests.Late_preview` with `CLIPSY_REGION_TEST=1` to exercise pause, resize, preview and snapshots. For a separate order check, use `CLIPSY_VIDEO_NUMBERED=1` with the test decoder and encoder of choice. The decoder checks the visible counter against skipped and repeated samples. The counter changes every recording tick even if the display stays still.
- For a separate motion check set `CLIPSY_COMPARE_MOTION=15` and run `dotnet @test --filter FullyQualifiedName~ConcurrentCaptureTests`. Both recordings run simultaneously with the pointer enabled. Keep it still while comparing motion. The test counts changes in the original 8-pixel grid (at least 4 samples) and across the entire preview (at least 64 pixels). Both use an absolute change above 4 in any BGR channel. Each check must match at least 90% of active WGC intervals of 250 ms, with a one-interval tolerance and no double counting. Fewer than 8 active WGC intervals are inconclusive. Small details can fall between grid points, so read both results. The extra readback and comparison cost is excluded from the separate timing runs. Use `CLIPSY_CONTINUOUS_MOTION=1` only with continuous visible animation. This enables strict freshness and motion checks.
- `CLIPSY_REGION_TEST=1` enables `VideoCaptureTests.First_frame_after_pause`. Use visibly different top-left and bottom-right regions. `CLIPSY_FRAME_REOPEN=10` enables `FrameCaptureTests.Reopen_desktop_after_idle`. Set `CLIPSY_FRAME_REAL_IDLE=1` to wait for the actual timer on the first cycle.

`vendor/ScreenRecorderLib/test-frame-pacing.ps1 -Hardware -Benchmarks` runs
the synthetic pixel, reconstruction and video checks on WARP and the GPU, then
builds two optional x64 tools. Set `$env:CLIPSY_TEST_DECODER = (Resolve-Path '.\.tools\frame-pacing-tests\VerifyVideo.exe').Path`
before the video comparison for an in-memory Media Foundation decode check.
The independent offscreen D3D11 load tool accepts duration in seconds and
target duty percent, for example `.\.tools\frame-pacing-tests\GpuWorkload.exe 60 90`.
Run it alongside the comparison only if high GPU use is acceptable. Measure
actual GPU utilization separately. This load does not animate the desktop or
establish the frame rate of a game.

Set `CLIPSY_WINDOW_TEST=1` with the test decoder to check separate capture and recorder threads, window resizing, pause, resume and finalization after a forced stall. The decoded frame count must match submissions and the timestamps must preserve the gap. Add `CLIPSY_VIDEO_NVENC=1` to exercise both encoders.

Use `GpuWorkload.exe 30 100 12 2` to benchmark a fixed D3D11 scene for 30 seconds
with 12 passes per frame and up to two frames in flight. It prints QPC timestamps
after GPU completion. Compare the recorder's QPC window with both surrounding
idle intervals. For actual game performance, collect Present events from the
game process while replaying the same scene.

`test-frame-pacing.ps1` also runs independently with the Microsoft x64 C++ compiler
and Windows SDK. It checks sustained cadence with variable capture/render costs
and recovery after missed deadlines. `CLIPSY_MOTION_TEST=1` opts into an eight-second primary display recording without audio for `Moving_display_delivers_fresh_frames_under_load`. Run only with continuous motion and permission to capture the screen. The test removes its recording and log after analysis.
