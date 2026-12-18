# Clipsy recorder patches

This package builds ScreenRecorderLib 6.6.0 from upstream commit
`39ad1e2f1750fa06669b73743dbbaa25371dec21` with recording fixes:

- Clear Windows Graphics Capture's minimum update interval when the operating system supports it. Windows 11 otherwise uses a 16 ms interval that can deliver fewer than 60 fresh frames per second on high-refresh displays.
- Schedule constant-rate capture against the media clock so frame-copy overhead does not accumulate in every frame interval. Variable-rate recording keeps the upstream behavior.
- Preserve captured surfaces when resuming so static content does not stall while waiting for a repaint.
- `Recorder.SetVideoBadge` accepts a premultiplied BGRA bitmap and composites it onto the private output texture before encoding. Corners 0–3 are bottom left, bottom right, top left and top right. An empty array clears the image.
- `RecorderApi.WindowsGraphicsCapture` samples the visible desktop on the encoder's D3D11 device. Open sessions only for monitors inside the crop. Pass a full display straight through, or compose just the requested rectangle when recording a region.
- When downscaling a whole monitor with matching aspect ratio, sample the WGC surface directly into the output-sized texture before releasing the frame. Partial crops, spanned regions and incompatible surfaces keep the native copy.
- Keep bursts in the four-frame WGC pool. Skip samples at least 50 ms old when newer ones are available. Recover up to three missed deadlines before resynchronizing with the media clock. Reuse the resize quad across frames.
- `VideoEncoderOptions.UseDirectNvenc` defaults to false and is available only for H.264 High and H.265 Main. Selecting VP9 or AV1 clears it, including for the intermediate recording. Enabling it selects six WGC buffers, a 75 ms age threshold and up to 12 ms to retry late full-display frames. Retries stop after two misses.
- Direct NVENC uses six registered BGRA textures, asynchronous completion events and the P4 low-latency CBR preset. Media Foundation handles audio and MP4 muxing, and encodes video if opening NVENC fails. The NVIDIA driver DLL loads from System32. The MIT-licensed NVIDIA header is from [nv-codec-headers n12.2.72.0](https://github.com/FFmpeg/nv-codec-headers/blob/n12.2.72.0/include/ffnvcodec/nvEncodeAPI.h).
- The native log distinguishes source timestamps, skipped samples, fresh input ticks and repeated ticks. A fresh timestamp can still show a static image. Submission timings include copying and waiting for queue space; GPU execution is asynchronous.

The package contains rebuilt x64 and ARM64 libraries. Clipsy's normal build restores
the checked-in package from `vendor/packages`; it does not require a C++ toolchain.
The upstream MIT license is included.

## Rebuild

Install Visual Studio C++ v143 tools for x64 and ARM64, ATL, Windows SDK 10.0.26100
or newer, and the .NET Framework 4.8 targeting pack. ARM64 linking also needs the
.NET Framework 4.8.1 SDK's ARM64 import libraries.

Run `vendor/ScreenRecorderLib/rebuild.ps1` from PowerShell. It checks the upstream
commit, applies `capture.patch`, copies the local capture and encoder headers, builds both architectures,
runs the frame pacing tests, and packs the local NuGet dependency. Review the
package hash and changes before committing a rebuilt package.

`test-frame-pacing.ps1` also runs independently with the Microsoft x64 C++ compiler
and Windows SDK. It checks sustained cadence with variable capture/render costs
and recovery after missed deadlines. `CLIPSY_MOTION_TEST=1` opts into an eight-second primary display recording without audio for `Moving_display_delivers_fresh_frames_under_load`. Run only with continuous motion and permission to capture the screen. The test removes its recording and log after analysis.
