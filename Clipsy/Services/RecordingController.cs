using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Clipsy.Localization;
using Clipsy.Views.Recording;
using Microsoft.UI.Dispatching;
using ScreenRecorderLib;

namespace Clipsy.Services;

/// <summary>Owns the recording session (region border + HUD, RecordingService, stop/save).
/// Singleton: one recording (including its finalizing/saving phase) at a time.</summary>
public sealed class RecordingController
{
    private enum StopMode { Save, SaveAs, Discard }

    private static RecordingController? _current;
    public static RecordingController? Current => _current;

    /// <summary>Capturing right now; hotkeys stop the recording instead of opening the overlay.</summary>
    public static bool IsRecording => _current is { _stopping: false };

    /// <summary>A session exists, possibly still finalizing/saving the previous recording.</summary>
    public static bool IsBusy => _current != null;

    // Codec fallback is only safe before anything worth keeping was recorded.
    private const long FallbackWindowMs = 3000;

    // After Stop, give up on the recorder only once it has neither reported nor written anything this long.
    private const long StallLimitMs = 60_000;

    // Recovery deletes "recording_x.mp4" when "recording_x.mp4.discard" exists next to it.
    private const string DiscardMarker = ".discard";

    private readonly DispatcherQueue _ui;
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Set once the recorder's outcome is claimed (complete, failed, or given up on); whoever claims it handles the temp file.
    private readonly TaskCompletionSource _recorderDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Win32BorderOverlay? _border;
    private RecordingHudWindow? _hud;
    private Win32DrawingOverlay? _drawWin;
    private Win32ResizeOverlay? _resizeWin;
    private RecordingService? _service;
    private bool _h265FallbackAttempted;
    private bool _desktopDuplication;   // Повторный запуск через старый компоновщик.
    private long _startedTick;
    private string _outputFmt = "mp4";   // user-chosen container for the final file
    private string? _transcodeCodec;     // VP9/AV1: recorded as H.264, re-encoded on save (not for GIF)
    private int _x, _y, _w, _h;
    private double _aspect;
    private StopMode _stopMode;
    private bool _stopping;
    private bool _micMuted;
    private bool _drawOn;
    private IntPtr _hudHwnd;
    private (byte R, byte G, byte B) _drawColor = (0xFF, 0x00, 0x00);
    private IntPtr _window;              // window recordings: the recorded window
    private int? _audioPid;              // window recordings: the process whose audio replaces the system mix
    private string? _appAudioPath;
    private string? _mixedTempPath;
    private bool _quick;                 // started by a hotkey: no HUD, no border
    private DispatcherQueueTimer? _windowWatch;

    private RecordingController(DispatcherQueue ui) { _ui = ui; }

    public static bool TryStart(int x, int y, int w, int h, bool quick = false)
        => TryStartCore(c => c.Start(x, y, w, h, quick));

    /// <summary>Records <paramref name="hwnd"/> wherever it goes; with the app-audio setting, only its sound.</summary>
    public static bool TryStartWindow(IntPtr hwnd, bool quick = false)
        => TryStartCore(c => c.StartWindow(hwnd, quick));

    private static bool TryStartCore(Action<RecordingController> start)
    {
        if (_current != null)
        {
            NotificationService.Info("RecordBusy");
            return false;
        }
        var ui = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("Recording must be started from the UI thread.");
        var c = new RecordingController(ui);
        _current = c;
        CapturePriority.BeginRecording();
        // The record-save and mic hotkeys only hold their keys while a recording runs.
        (Microsoft.UI.Xaml.Application.Current as App)?.Hotkey?.SetRecordingHotkeysActive(true);
        try
        {
            start(c);
            return ReferenceEquals(_current, c);
        }
        catch (Exception ex)
        {
            Diagnostics.Log("RecordingController.TryStart", ex);
            try { c.Cleanup(discardTemp: true); }
            catch (Exception cleanupEx) { Diagnostics.Log("RecordingController.TryStart Cleanup", cleanupEx); }
            NotificationService.Error("ErrRecordFailed");
            return false;
        }
    }

    public void StopFromHotkey() => Stop(StopMode.Save);

    /// <summary>Stops and saves (if still recording) and waits for the file to be written. The recorder's
    /// finalizing is always awaited (cut short, the MP4 is unplayable; the stall watchdog bounds it);
    /// <paramref name="timeout"/> bounds only the save/convert after it, which is safe to cut short:
    /// outputs are written under temporary names and the temp recording stays for startup recovery.</summary>
    public async Task StopForExitAsync(TimeSpan timeout)
    {
        if (!_stopping) Stop(StopMode.Save);
        await Task.WhenAny(_finished.Task, _recorderDone.Task);
        await Task.WhenAny(_finished.Task, Task.Delay(timeout));
    }

    private void Start(int x, int y, int w, int h, bool quick)
    {
        _x = x; _y = y; _w = w; _h = h;
        _aspect = (double)w / h;
        _quick = quick;
        PrepareSession();
        if (!quick)
        {
            _border = new Win32BorderOverlay(ThemeService.OverlayAccent);
            _border.Create(x, y, w, h);
            ShowHud(x, y, w, h, windowMode: false);
        }
        StartService(overrideCodec: null);
        if (quick) NotifyQuickStarted(Strings.Get("RecordingScreen"));
    }

    private void StartWindow(IntPtr hwnd, bool quick)
    {
        if (!WindowTargets.Exists(hwnd)) throw new InvalidOperationException("The window to record is gone.");
        var b = WindowTargets.Bounds(hwnd);
        _x = b.X; _y = b.Y; _w = Math.Max(2, b.Width); _h = Math.Max(2, b.Height);
        _window = hwnd;
        _quick = quick;
        PrepareSession();
        _audioPid = ResolveAppAudio(hwnd);
        if (!quick) ShowHud(_x, _y, _w, _h, windowMode: true);
        StartService(overrideCodec: null);
        if (_audioPid != null && _service?.AppAudioFailed == true) NotificationService.Warning("WarnAppAudioUnavailable");
        if (quick) NotifyQuickStarted(WindowTargets.Describe(hwnd).Title);

        // Closing the recorded window ends the recording, saving what was captured.
        _windowWatch = _ui.CreateTimer();
        _windowWatch.Interval = TimeSpan.FromSeconds(1);
        _windowWatch.Tick += (_, _) =>
        {
            if (!_stopping && !WindowTargets.Exists(_window)) Stop(StopMode.Save);
        };
        _windowWatch.Start();
    }

    // App-only audio needs Windows' process loopback to record it and FFmpeg to join it to the video.
    private static int? ResolveAppAudio(IntPtr hwnd)
    {
        if (SettingsService.Instance.Settings.WindowAudio != "app") return null;
        if (!ProcessAudioCapture.IsSupported)
        {
            NotificationService.Warning("WarnAppAudioUnavailable");
            return null;
        }
        if (!FFmpegService.Instance.IsAvailable)
        {
            NotificationService.Warning("WarnAppAudioNeedsFfmpeg");
            return null;
        }
        return WindowTargets.AudioProcessId(hwnd);
    }

    private void NotifyQuickStarted(string what)
    {
        var s = SettingsService.Instance.Settings;
        var stopKey = _window != IntPtr.Zero ? s.HotkeyQuickRecordWindow : s.HotkeyQuickRecordScreen;
        NotificationService.Post(NotificationLevel.Info, Strings.Get("ToastRecordingStarted"),
            string.Format(Strings.Get("ToastRecordingStartedBody"), what, stopKey), ToastCategory.Video);
    }

    private void PrepareSession()
    {
        var settingsService = SettingsService.Instance;
        var settings = settingsService.Settings;
        if (!settings.MicrophoneStateInitialized)
        {
            settings.MicrophoneMuted = true;
            settings.MicrophoneStateInitialized = true;
            settingsService.SaveState();
        }

        // ScreenRecorderLib always writes H.264/H.265 MP4; VP9/AV1 are produced from it on save.
        bool wantsTranscode = settings.VideoCodec is "VP9" or "AV1";
        if (wantsTranscode && !FFmpegService.Instance.IsAvailable)
        {
            NotificationService.Warning("WarnNoFfmpeg");
            wantsTranscode = false;
        }
        _transcodeCodec = wantsTranscode ? settings.VideoCodec : null;
        _outputFmt = settings.VideoFormat ?? "mp4";
        _micMuted = settings.MicrophoneEnabled && settings.MicrophoneMuted;
    }

    private void ShowHud(int x, int y, int w, int h, bool windowMode)
    {
        var settings = SettingsService.Instance.Settings;
        _hud = new RecordingHudWindow();
        _hud.PauseRequested += () => _service?.Pause();
        _hud.ResumeRequested += () => _service?.Resume();
        _hud.StopRequested += () => Stop(StopMode.Save);
        _hud.StopSaveRequested += () => Stop(StopMode.SaveAs);
        _hud.CancelRequested += () => Stop(StopMode.Discard);
        _hud.LockChanged += OnLockChanged;
        _hud.DrawToggled += OnDrawToggled;
        _hud.DrawColorChanged += OnDrawColorChanged;
        _hud.MicMuteToggled += OnMicMuteToggled;

        _hud.InitMic(settings.MicrophoneEnabled, _micMuted);
        if (windowMode) _hud.HideRegionTools();
        _hud.PositionBelowRegion(x, y, w, h);
        _hud.Activate();
        _hud.Start();

        // Exclude the HUD + region border from capture (WDA_EXCLUDEFROMCAPTURE); the draw overlay stays visible.
        try
        {
            Recorder.SetExcludeFromCapture(_hud.Hwnd, true);
            if (_border is { Hwnd: var border } && border != IntPtr.Zero)
                Recorder.SetExcludeFromCapture(border, true);
        }
        catch (Exception ex)
        {
            Diagnostics.Log("SetExcludeFromCapture failed", ex);
        }
    }

    private void StartService(string? overrideCodec)
    {
        _service = new RecordingService();
        _service.RecordingComplete += OnRecordingComplete;
        _service.RecordingFailed += OnRecordingFailed;
        _startedTick = Environment.TickCount64;
        if (_window != IntPtr.Zero) _service.StartWindow(_window, _w, _h, _audioPid, overrideCodec);
        else
        {
            try { _service.Start(_x, _y, _w, _h, overrideCodec, _desktopDuplication); }
            catch (Exception ex) when (_service.UsesDirectDisplay)
            {
                Diagnostics.Log("Direct recording failed to start; using legacy Desktop Duplication", ex);
                DisposeService();
                _desktopDuplication = true;
                StartService(overrideCodec);
                return;
            }
        }
        _appAudioPath = _service.AppAudioPath;
    }

    private void DisposeService()
    {
        if (_service == null) return;
        _service.RecordingComplete -= OnRecordingComplete;
        _service.RecordingFailed -= OnRecordingFailed;
        var temp = _service.TempPath;
        try { _service.Dispose(); } catch (Exception ex) { Diagnostics.Log("Recording service dispose", ex); }
        TryDiscard(temp);
        if (_appAudioPath != null) TryDelete(_appAudioPath);
        _service = null;
    }

    private void Stop(StopMode mode)
    {
        if (_stopping) return;
        Diagnostics.Log($"Recording stop: {mode}");
        _stopping = true;
        _stopMode = mode;
        _hudHwnd = _hud?.Hwnd ?? IntPtr.Zero;
        _windowWatch?.Stop();
        // Saving (GIF encoding above all) must not run boosted over a game.
        CapturePriority.EndRecording();
        try { _hud?.Shutdown(); } catch (Exception ex) { Diagnostics.Log("Recording stop: HUD shutdown", ex); }
        DestroyVisualOverlays();
        try
        {
            if (_service != null) _service.Stop();
            else Cleanup(discardTemp: true);
        }
        catch (Exception ex)
        {
            Diagnostics.Log("Recording stop: service", ex);
            Cleanup(discardTemp: mode == StopMode.Discard);
            return;
        }
        _ = WatchStopAsync();
    }

    // The recorder normally reports within seconds, but finalizing (the MP4 fast-start rewrite of a
    // multi-GB file on a slow or AV-scanned disk) can take minutes: give up only when it stops making
    // progress. Only this phase is watched; the save after it keeps the session busy until done.
    private async Task WatchStopAsync()
    {
        var temp = _service?.TempPath;
        var last = ProbeProgress(temp);
        long lastProgressTick = Environment.TickCount64;
        while (await Task.WhenAny(_recorderDone.Task, Task.Delay(TimeSpan.FromSeconds(5))) != _recorderDone.Task)
        {
            var now = ProbeProgress(temp);
            // Small writes (log lines) don't count; the recorder writes megabytes while finalizing.
            if (now.Size != last.Size || now.Written - last.Written >= 1 << 20)
            {
                last = now;
                lastProgressTick = Environment.TickCount64;
            }
            else if (Environment.TickCount64 - lastProgressTick >= StallLimitMs)
            {
                Diagnostics.Log("Recorder made no progress after Stop; giving up on it.");
                _ui.TryEnqueue(GiveUpOnRecorder);
                return;
            }
        }
    }

    // Temp file size plus the bytes this process wrote: a rewrite in place keeps the size, not the write count.
    private static (long Size, ulong Written) ProbeProgress(string? path)
    {
        long size = -1;
        try
        {
            if (!string.IsNullOrEmpty(path) && new FileInfo(path) is { Exists: true } fi) size = fi.Length;
        }
        catch { }
        ulong written = GetProcessIoCounters(GetCurrentProcess(), out var io) ? io.WriteTransferCount : 0;
        return (size, written);
    }

    // The recorder stalled: release the session without waiting on it, keeping (or discarding) what it wrote.
    private async void GiveUpOnRecorder()
    {
        if (!_recorderDone.TrySetResult()) return; // it reported meanwhile
        var service = _service;
        _service = null;
        if (service != null)
        {
            service.RecordingComplete -= OnRecordingComplete;
            service.RecordingFailed -= OnRecordingFailed;
            // A hung recorder may block in Dispose; never on the UI thread. Give it a while to
            // release the temp file before salvaging it, but don't wait on it forever.
            var dispose = Task.Run(() =>
            {
                try { service.Dispose(); }
                catch (Exception ex) { Diagnostics.Log("Stalled recorder Dispose", ex); }
            });
            await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(15)));
        }
        await SalvageAsync(service?.TempPath, discard: _stopMode == StopMode.Discard, unplayableKey: "ErrRecordStalled");
    }

    /// <summary>Ends the session after the recorder failed or stalled: discards the temp file, saves it as a
    /// rescued recording when it's playable, or else leaves it for startup recovery.</summary>
    private async Task SalvageAsync(string? tempPath, bool discard, string? unplayableKey)
    {
        try
        {
            if (string.IsNullOrEmpty(tempPath) || !File.Exists(tempPath)) return;
            if (discard) TryDiscard(tempPath);
            else if (await Task.Run(() => Mp4HasIndex(tempPath))) await RescueAsync(tempPath);
            else
            {
                Diagnostics.Log("Recording has no index; left for startup recovery");
                if (unplayableKey != null) NotificationService.Error(unplayableKey);
            }
        }
        catch (Exception ex) { Diagnostics.Log("Recording salvage", ex); }
        finally
        {
            try { Cleanup(discardTemp: false); }
            catch (Exception ex) { Diagnostics.Log("Recording salvage Cleanup", ex); }
        }
    }

    // Tear down the topmost border + draw overlay the moment recording stops,
    // else they linger over the Save As dialog until Cleanup runs much later.
    private void DestroyVisualOverlays()
    {
        try { _border?.Destroy(); } catch (Exception ex) { Diagnostics.Log("DestroyVisualOverlays border", ex); }
        try { _drawWin?.Destroy(); } catch (Exception ex) { Diagnostics.Log("DestroyVisualOverlays drawWin", ex); }
        try { _resizeWin?.Destroy(); } catch (Exception ex) { Diagnostics.Log("DestroyVisualOverlays resizeWin", ex); }
        _border = null;
        _drawWin = null;
        _resizeWin = null;
    }

    private void OnMicMuteToggled(bool muted)
    {
        _micMuted = muted;
        _service?.SetMicMuted(muted);
        PersistMicState();
    }

    public void ToggleMic()
    {
        if (!SettingsService.Instance.Settings.MicrophoneEnabled || _stopping) return;
        _micMuted = !_micMuted;
        _service?.SetMicMuted(_micMuted);
        _hud?.SetMicMuted(_micMuted);
        PersistMicState();
    }

    private void PersistMicState()
    {
        var settings = SettingsService.Instance;
        settings.Settings.MicrophoneMuted = _micMuted;
        settings.Settings.MicrophoneStateInitialized = true;
        settings.SaveState();
    }

    private void OnDrawColorChanged(byte r, byte g, byte b)
    {
        _drawColor = (r, g, b);
        _drawWin?.SetColor(r, g, b);
    }

    private void OnLockChanged(bool locked)
    {
        try
        {
            if (!locked)
            {
                if (_resizeWin == null)
                {
                    // The video's frame size is fixed, so resizing keeps its shape.
                    _resizeWin = new Win32ResizeOverlay(ThemeService.OverlayAccent) { AspectRatio = _aspect };
                    _resizeWin.RegionChanged += ApplyRegionChange;
                    _resizeWin.DragFinished += MoveRegionFollowers;
                    _resizeWin.Create(_x, _y, _w, _h);
                    try { Recorder.SetExcludeFromCapture(_resizeWin.Hwnd, true); } catch { }
                }
                _border?.SetVisible(false);
                _resizeWin.MoveTo(_x, _y, _w, _h);
                RaiseHud();
            }
            else
            {
                _resizeWin?.Destroy();
                _resizeWin = null;
                _border?.MoveTo(_x, _y, _w, _h);
                _border?.SetVisible(true);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("Region lock toggle failed", ex);
        }
    }

    private void ApplyRegionChange(int x, int y, int w, int h)
    {
        _x = x;
        _y = y;
        _w = w;
        _h = h;
        try
        {
            _border?.MoveTo(_x, _y, _w, _h);
            _resizeWin?.MoveTo(_x, _y, _w, _h);
            _service?.UpdateRegion(_x, _y, _w, _h);
            // The HUD and drawing layer are slow to move, so they must not run on every mouse move.
            long now = Environment.TickCount64;
            if (now - _followersMovedTick >= FollowerIntervalMs)
            {
                _followersMovedTick = now;
                MoveRegionFollowers();
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("Region update failed", ex);
        }
    }

    private const int FollowerIntervalMs = 50;
    private long _followersMovedTick;

    private void MoveRegionFollowers()
    {
        try
        {
            _hud?.PositionBelowRegion(_x, _y, _w, _h);
            _drawWin?.MoveTo(_x, _y, _w, _h);
            UpdateDrawCutout();
            RaiseHud();
        }
        catch (Exception ex)
        {
            Diagnostics.Log("Region followers update failed", ex);
        }
    }

    private void OnDrawToggled(bool on)
    {
        try
        {
            if (on)
            {
                if (_drawWin == null)
                {
                    _drawWin = new Win32DrawingOverlay();
                    _drawWin.Create(_x, _y, _w, _h);
                    _drawWin.SetColor(_drawColor.R, _drawColor.G, _drawColor.B);
                    _drawWin.SetThickness(3);
                    try { Recorder.SetExcludeFromCapture(_drawWin.Hwnd, false); } catch { }
                }
                _drawWin.SetActive(true);
                _drawOn = true;
                UpdateDrawCutout();
                RaiseHud();
            }
            else
            {
                // Strokes stay when drawing is toggled off; RMB-drag erases them.
                _drawOn = false;
                _drawWin?.SetActive(false);
                _drawWin?.ClearExcludeRect();
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("Draw overlay toggle failed", ex);
        }
    }

    // Overlay swallows clicks via a 1/255 alpha bg; when the HUD tucks inside the region, cut a hole
    // over its current rect (it moves with the region) so its toolbar stays clickable.
    private void UpdateDrawCutout()
    {
        if (_drawOn && _drawWin != null && _hud != null && GetWindowRect(_hud.Hwnd, out RECT hud))
            _drawWin.SetExcludeRect(hud.left, hud.top, hud.right - hud.left, hud.bottom - hud.top);
    }

    // The overlays are topmost too, and every create/move puts them above the HUD, where they would
    // cover its buttons (the HUD tucks inside full-screen regions): raise it back on top.
    private void RaiseHud()
    {
        if (_hud != null)
            SetWindowPos(_hud.Hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    private void OnRecordingComplete(string filePath)
    {
        Diagnostics.Log($"Recording complete: '{filePath}' exists={File.Exists(filePath)} mode={_stopMode} stopping={_stopping}");
        if (!_recorderDone.TrySetResult()) return; // the stop watchdog already gave up on this recorder
        _ui.TryEnqueue(async () =>
        {
            try
            {
                if (!_stopping)
                    Diagnostics.Log("Recorder finished on its own; saving what was recorded.");
                var mode = _stopping ? _stopMode : StopMode.Save;
                await WaitUntilReleasedAsync(filePath, ReleaseWaitMs);
                switch (mode)
                {
                    case StopMode.SaveAs: await OfferSaveAsync(filePath); break;
                    case StopMode.Save: await SilentSaveAsync(filePath); break;
                    default: TryDiscard(filePath); break;
                }
            }
            catch (Exception ex)
            {
                Diagnostics.Log("Recording save", ex);
                await RescueAsync(_mixedTempPath ?? filePath);
            }
            finally
            {
                try { Cleanup(discardTemp: false); }
                catch (Exception ex) { Diagnostics.Log("Recording Cleanup", ex); }
            }
        });
    }

    private void OnRecordingFailed(string error)
    {
        Diagnostics.Log($"Recording failed: {error}");
        _ui.TryEnqueue(async () =>
        {
            // Перезапуск допустим только в начале, иначе можно потерять уже записанное видео.
            bool early = Environment.TickCount64 - _startedTick < FallbackWindowMs;
            if (!_desktopDuplication && !_stopping && early && _service is { UsesDirectDisplay: true })
            {
                _desktopDuplication = true;
                Diagnostics.Log("Direct recording failed right after start; using legacy Desktop Duplication");
                DisposeService();
                try
                {
                    StartService(overrideCodec: _h265FallbackAttempted ? "H.264" : null);
                    _hud?.RestartTimer();
                    return;
                }
                catch (Exception ex) { Diagnostics.Log("Desktop Duplication fallback start failed", ex); }
            }
            if (!_h265FallbackAttempted && !_stopping && early &&
                SettingsService.Instance.Settings.VideoCodec == "H.265" && _service != null)
            {
                _h265FallbackAttempted = true;
                NotificationService.Warning("WarnCodecFallback");
                DisposeService();
                try
                {
                    StartService(overrideCodec: "H.264");
                    _hud?.RestartTimer();
                    return;
                }
                catch (Exception ex)
                {
                    Diagnostics.Log("H.264 fallback start failed", ex);
                }
            }

            if (!_recorderDone.TrySetResult()) return; // the stop watchdog already gave up on this recorder
            NotificationService.Error("ErrRecordRuntime");
            // Only a failure inside the fallback window (nothing worth keeping) or of a cancelled recording
            // discards; later ones (40 minutes in, or while finalizing) keep what was recorded.
            bool discard = early || (_stopping && _stopMode == StopMode.Discard);
            _stopping = true;
            try { _hud?.Shutdown(); } catch (Exception ex) { Diagnostics.Log("OnRecordingFailed HUD shutdown", ex); }
            DestroyVisualOverlays();
            var temp = _service?.TempPath;
            // Release the recorder's handle on the file before inspecting or moving it.
            try { _service?.Dispose(); } catch (Exception ex) { Diagnostics.Log("OnRecordingFailed Dispose", ex); }
            _service = null;
            await SalvageAsync(temp, discard, unplayableKey: null);
        });
    }

    // Joins the app's own audio to the video; on failure the recording is kept with its own audio only.
    internal static async Task<string> AddAppAudioAsync(string video, string? pcm, bool hasAudio, string? destination)
    {
        if (pcm == null || !File.Exists(pcm) || !File.Exists(video)) return video;
        var mixed = Path.Combine(Path.GetDirectoryName(video)!, Path.GetFileNameWithoutExtension(video) + "_app.mp4");
        // Keep the original until FFmpeg has finalized the requested container.
        if (destination != null && await FFmpegService.Instance.AddAppAudioAsync(video, pcm, hasAudio, destination)
            && NonEmpty(destination))
        {
            if (!string.Equals(video, destination, StringComparison.OrdinalIgnoreCase)) TryDiscard(video);
            return destination;
        }
        if (await FFmpegService.Instance.AddAppAudioAsync(video, pcm, hasAudio, mixed) && NonEmpty(mixed))
        {
            TryDiscard(video);
            return mixed;
        }
        Diagnostics.Log("Adding the app audio failed; keeping the recording without it");
        NotificationService.Warning("WarnAppAudioMuxFailed");
        return video;
    }

    private async Task SilentSaveAsync(string tempPath)
    {
        var settings = SettingsService.Instance;
        var folder = settings.GetEffectiveVideoFolder();
        var dest = SaveDialogService.UniquePath(folder, "Clipsy", _outputFmt);
        var actual = await ConvertOrMoveAsync(tempPath, dest, _outputFmt);
        settings.Settings.LastVideoFolder = folder;
        settings.SaveState();
        NotifyVideoSaved(actual, dest, _outputFmt);
        AfterSaveAction.Run(actual, settings.Settings.AfterSaveAction);
    }

    private async Task OfferSaveAsync(string tempPath)
    {
        var settings = SettingsService.Instance;
        var initialDir = settings.GetEffectiveVideoFolder();
        var preferredFmt = _outputFmt;
        var name = SaveDialogService.MakeTimestampName("Clipsy", preferredFmt);
        // Prefer HostWindow over HUD hwnd: HUD is a TOOLWINDOW + NOACTIVATE +
        // click-through window — an invalid modal owner for common dialogs.
        var hwnd = App.Current?.HostWindow?.Hwnd ?? _hudHwnd;

        // MP4/GIF work without FFmpeg; AVI/MKV need it, so offer them only when present.
        bool ffmpeg = FFmpegService.Instance.IsAvailable;
        var filters = new System.Collections.Generic.List<SaveDialogService.SaveFilter> { new("MP4 video (*.mp4)", "*.mp4") };
        if (ffmpeg)
        {
            filters.Add(new("MKV video (*.mkv)", "*.mkv"));
            filters.Add(new("AVI video (*.avi)", "*.avi"));
        }
        filters.Add(new("GIF animation (*.gif)", "*.gif"));
        int preferredIdx = filters.FindIndex(f =>
            SaveDialogService.ExtensionFromPattern(f.Pattern).Equals(preferredFmt, StringComparison.OrdinalIgnoreCase));
        if (preferredIdx > 0)
        {
            var picked = filters[preferredIdx];
            filters.RemoveAt(preferredIdx);
            filters.Insert(0, picked);
        }

        SaveDialogService.SavePickResult? pick;
        try
        {
            pick = await SaveDialogService.PickSaveAsync(hwnd, initialDir, name, filters, "." + filters[0].Pattern[2..]);
        }
        catch (Exception ex)
        {
            // The dialog failing is not the user cancelling: keep the recording.
            Diagnostics.Log("Save As dialog failed; saving to the default folder", ex);
            await SilentSaveAsync(tempPath);
            return;
        }
        if (pick == null)
        {
            TryDiscard(tempPath); // user cancelled Save As = discard
            return;
        }

        // A typed extension we can write picks the format (the dialog already confirmed overwriting
        // that name); otherwise the filter's is appended, and a new name must not replace a file.
        var chosenFmt = SaveDialogService.ExtensionFromPattern(filters[Math.Max(0, pick.FilterIndex - 1)].Pattern);
        var dest = pick.Path;
        var typedFmt = Path.GetExtension(dest).TrimStart('.').ToLowerInvariant();
        if (filters.Any(f => SaveDialogService.ExtensionFromPattern(f.Pattern) == typedFmt))
            chosenFmt = typedFmt;
        else
        {
            dest += "." + chosenFmt;
            if (File.Exists(dest))
                dest = SaveDialogService.UniquePath(Path.GetDirectoryName(dest)!, Path.GetFileNameWithoutExtension(dest), chosenFmt, timestamp: false);
        }

        var actual = await ConvertOrMoveAsync(tempPath, dest, chosenFmt);
        var dir = Path.GetDirectoryName(actual);
        if (!string.IsNullOrEmpty(dir))
        {
            settings.Settings.LastVideoFolder = dir;
            settings.SaveState();
        }
        NotifyVideoSaved(actual, dest, chosenFmt);
        AfterSaveAction.Run(actual, settings.Settings.AfterSaveAction);
    }

    /// <summary>Produces <paramref name="dest"/> from the temp MP4 and removes the temp file.
    /// Returns the path actually written (an .mp4 next to dest when conversion isn't possible).</summary>
    private async Task<string> ConvertOrMoveAsync(string src, string dest, string destFmt)
    {
        var ffmpeg = FFmpegService.Instance;
        if (destFmt == "gif")
        {
            NotificationService.Info("VideoConverting");
            bool ok = ffmpeg.IsAvailable && await ffmpeg.ConvertToGifAsync(src, dest) && NonEmpty(dest);
            if (!ok)
            {
                var (nativeOk, truncated) = await NativeGifEncoder.ConvertMp4ToGifAsync(src, dest);
                ok = nativeOk && NonEmpty(dest);
                if (ok && truncated) NotificationService.Warning("WarnGifTruncated");
            }
            if (!ok) throw new InvalidOperationException("GIF conversion failed.");
            TryDiscard(src);
            return dest;
        }

        bool hasAudio = _service?.HasAudioTrack ?? false;
        string? codec = ffmpeg.IsAvailable ? _transcodeCodec : null;
        if (codec != null)
        {
            NotificationService.Info("VideoConverting");
            // Mix directly into the final encode. Keep the two-step path for recovery
            // if this FFmpeg build cannot combine the streams in one pass.
            if (File.Exists(_appAudioPath) && await ffmpeg.TranscodeAsync(src, dest, codec,
                SettingsService.Instance.Settings.VideoBitrateMbps, rawPcm: _appAudioPath, videoHasAudio: hasAudio)
                && NonEmpty(dest))
            {
                TryDiscard(src);
                return dest;
            }
        }
        var mixed = await AddAppAudioAsync(src, _appAudioPath, hasAudio, codec == null ? dest : null);
        if (mixed == dest) return dest;
        if (mixed != src) _mixedTempPath = mixed;
        src = mixed;
        bool converted = false;
        if (codec != null)
        {
            converted = await ffmpeg.TranscodeAsync(src, dest, codec, SettingsService.Instance.Settings.VideoBitrateMbps) && NonEmpty(dest);
            if (!converted)
            {
                Diagnostics.Log($"{codec} transcode failed; keeping H.264");
                NotificationService.Post(NotificationLevel.Warning, "Clipsy",
                    string.Format(Strings.Get("WarnTranscodeFailed"), codec), ToastCategory.Hint);
            }
        }
        if (!converted && destFmt == "mp4")
        {
            await MoveAsync(src, dest);
            return dest;
        }

        if (!converted && ffmpeg.IsAvailable)
            converted = await ffmpeg.RemuxAsync(src, dest) && NonEmpty(dest);
        if (converted)
        {
            TryDiscard(src);
            return dest;
        }

        // Keep the MP4 rather than putting MP4 bytes behind an .avi/.mkv name.
        // (ffmpeg writes to a temporary name, so a failed conversion never touched dest.)
        var mp4 = SaveDialogService.UniquePath(Path.GetDirectoryName(dest)!, Path.GetFileNameWithoutExtension(dest), "mp4", timestamp: false);
        await MoveAsync(src, mp4);
        return mp4;
    }

    // Off the UI thread. Across volumes File.Move copies straight into dest, so a kill mid-copy
    // would leave a truncated file under the final name: copy to a temporary name, then rename.
    private static Task MoveAsync(string src, string dest) => Task.Run(async () =>
    {
        if (string.Equals(Path.GetPathRoot(Path.GetFullPath(src)), Path.GetPathRoot(Path.GetFullPath(dest)), StringComparison.OrdinalIgnoreCase))
        {
            await RecordingFile.FinalizeAsync(src, dest);
            return;
        }
        var partial = FFmpegService.AvailablePartialPath(dest);
        try
        {
            File.Copy(src, partial, overwrite: true);
            await RecordingFile.FinalizeAsync(partial, dest);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
        TryDiscard(src);
    });

    /// <summary>Last resort after a failed save: move the recording where the user can find it.</summary>
    private static async Task RescueAsync(string tempPath)
    {
        if (!File.Exists(tempPath))
        {
            NotificationService.Error("ErrSaveFailed");
            return;
        }
        try
        {
            var folder = SettingsService.Instance.GetEffectiveVideoFolder();
            var dest = SaveDialogService.UniquePath(folder, "Clipsy", "mp4");
            await MoveAsync(tempPath, dest);
            Diagnostics.Log($"Recording rescued: {dest}");
            NotificationService.VideoKeptAfterFailure(dest);
        }
        catch (Exception ex)
        {
            Diagnostics.Log("Recording rescue failed", ex);
            NotificationService.VideoKeptAfterFailure(tempPath);
        }
    }

    // Under load the recorder reports completion before it closes the file; moving it then fails,
    // and disposing the recorder mid-close leaks the handle until Clipsy exits.
    private const int ReleaseWaitMs = 60_000;

    internal static async Task<bool> WaitUntilReleasedAsync(string path, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int delay = 8;
        while (true)
        {
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                if (sw.ElapsedMilliseconds > 50) Diagnostics.Log($"Recording file released after {sw.ElapsedMilliseconds}ms");
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (IOException) when (sw.ElapsedMilliseconds < timeoutMs) { }
            catch (UnauthorizedAccessException) when (sw.ElapsedMilliseconds < timeoutMs) { }
            catch (Exception ex)
            {
                Diagnostics.Log($"Recording file still in use after {sw.ElapsedMilliseconds}ms: {ex.Message}");
                return false;
            }
            await Task.Delay(delay).ConfigureAwait(false);
            delay = Math.Min(100, delay * 2);
        }
    }

    private static bool NonEmpty(string path) => File.Exists(path) && new FileInfo(path).Length > 0;

    /// <summary>Post the "saved" toast, noting the MP4 fallback when conversion wasn't possible.</summary>
    private static void NotifyVideoSaved(string actualPath, string requestedPath, string requestedFmt)
    {
        long sizeKb = new FileInfo(actualPath).Length / 1024L;
        var fileName = Path.GetFileName(actualPath);
        if (!string.Equals(actualPath, requestedPath, StringComparison.OrdinalIgnoreCase))
            NotificationService.VideoSavedAsMp4(fileName, sizeKb, actualPath, requestedFmt, ffmpegMissing: !FFmpegService.Instance.IsAvailable);
        else
            NotificationService.VideoSaved(fileName, sizeKb, actualPath);
    }

    private void Cleanup(bool discardTemp)
    {
        try
        {
            try { _hud?.Shutdown(); } catch (Exception ex) { Diagnostics.Log("Cleanup hud.Shutdown", ex); }
            try { _hud?.Close(); } catch (Exception ex) { Diagnostics.Log("Cleanup hud.Close", ex); }
            DestroyVisualOverlays();
            var tempPath = _service?.TempPath;
            try { _service?.Dispose(); } catch (Exception ex) { Diagnostics.Log("Cleanup service.Dispose", ex); }
            if (discardTemp && !string.IsNullOrEmpty(tempPath)) TryDiscard(tempPath);
            if (_appAudioPath != null) TryDelete(_appAudioPath);
        }
        finally
        {
            _windowWatch?.Stop();
            _windowWatch = null;
            CapturePriority.EndRecording();
            _hud = null;
            _service = null;
            _stopping = true;
            if (ReferenceEquals(_current, this))
            {
                _current = null;
                (Microsoft.UI.Xaml.Application.Current as App)?.Hotkey?.SetRecordingHotkeysActive(false);
            }
            _recorderDone.TrySetResult();
            _finished.TrySetResult();
        }
    }

    /// <summary>Recordings left in %TEMP% by a crash or kill: playable ones (MP4 with an index) are moved
    /// to the video folder, broken week-old ones are removed. Discarded/already-saved leftovers are deleted.</summary>
    // "name.partial.ext" outputs of a save/convert cut short by exit or a crash; nothing writes
    // them at startup (single instance), and the temp recording itself is recovered separately.
    private static void DeleteLeftoverPartials()
    {
        try
        {
            var dir = SettingsService.Instance.GetEffectiveVideoFolder();
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, "*.partial.*"))
            {
                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext is ".mp4" or ".mkv" or ".avi" or ".webm" or ".gif" or ".mov"
                    && Path.GetFileNameWithoutExtension(file).EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
                    TryDelete(file);
            }
        }
        catch (Exception ex) { Diagnostics.Log("Leftover partial cleanup failed", ex); }
    }

    public static void RecoverOrphanedRecordings()
    {
        Task.Run(() =>
        {
            DeleteLeftoverPartials();
            try
            {
                var dir = RecordingService.TempDirectory;
                if (!Directory.Exists(dir)) return;
                int recovered = 0;
                string? lastPath = null;
                foreach (var file in Directory.GetFiles(dir, "recording_*.mp4"))
                {
                    // Discarded or already saved, but the delete failed back then: never "recover" it.
                    if (File.Exists(file + DiscardMarker))
                    {
                        TryDelete(file);
                        if (!File.Exists(file)) TryDelete(file + DiscardMarker);
                        continue;
                    }
                    var info = new FileInfo(file);
                    if (info.Length == 0) { TryDelete(file); continue; }
                    if (Mp4HasIndex(file))
                    {
                        var dest = SaveDialogService.UniquePath(SettingsService.Instance.GetEffectiveVideoFolder(), "Clipsy_recovered", "mp4");
                        File.Move(file, dest);
                        recovered++;
                        lastPath = dest;
                    }
                    else if (DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromDays(7))
                    {
                        TryDelete(file);
                    }
                }
                foreach (var file in Directory.GetFiles(dir, "palette_*.png")) TryDelete(file);
                foreach (var file in Directory.GetFiles(dir, "recording_*.pcm")) TryDelete(file);
                foreach (var file in Directory.GetFiles(dir, "discard_*")) TryDelete(file);
                foreach (var file in Directory.GetFiles(dir, "*" + DiscardMarker))
                    if (!File.Exists(file[..^DiscardMarker.Length])) TryDelete(file);
                if (recovered > 0 && lastPath != null)
                {
                    Diagnostics.Log($"Recovered {recovered} orphaned recording(s)");
                    App.Current?.HostWindow?.DispatcherQueue.TryEnqueue(() => NotificationService.VideoRecovered(lastPath));
                }
            }
            catch (Exception ex) { Diagnostics.Log("Orphaned recording recovery failed", ex); }
        });
    }

    // An interrupted MP4 has no 'moov' box and can't be played; scan top-level boxes for it.
    internal static bool Mp4HasIndex(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var header = new byte[16];
            long pos = 0;
            while (pos + 8 <= fs.Length)
            {
                fs.Position = pos;
                if (fs.Read(header, 0, 8) < 8) return false;
                long size = (uint)(header[0] << 24 | header[1] << 16 | header[2] << 8 | header[3]);
                string type = System.Text.Encoding.ASCII.GetString(header, 4, 4);
                if (size == 1)
                {
                    if (fs.Read(header, 8, 8) < 8) return false;
                    size = (long)((ulong)header[8] << 56 | (ulong)header[9] << 48 | (ulong)header[10] << 40 | (ulong)header[11] << 32
                         | (ulong)header[12] << 24 | (ulong)header[13] << 16 | (ulong)header[14] << 8 | header[15]);
                }
                if (type == "moov") return true;
                if (size < 8) return false; // size 0 = "to end of file" (unfinished mdat)
                pos += size;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) { Diagnostics.Log($"Delete '{path}' failed: {ex.Message}"); }
    }

    /// <summary>Deletes a temp recording that was discarded or already saved. It is first moved out of
    /// recovery's "recording_*" pattern (or marked), so a delete that fails (AV scan, lock) never
    /// brings it back as Clipsy_recovered at the next start.</summary>
    private static void TryDiscard(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var renamed = Path.Combine(Path.GetDirectoryName(path)!, "discard_" + Path.GetFileName(path));
            File.Move(path, renamed, overwrite: true);
            path = renamed;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"Rename '{path}' for discard failed: {ex.Message}");
            try { File.WriteAllText(path + DiscardMarker, string.Empty); } catch { }
        }
        TryDelete(path);
        if (!File.Exists(path)) TryDelete(path + DiscardMarker);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetProcessIoCounters(IntPtr process, out IO_COUNTERS counters);
}
