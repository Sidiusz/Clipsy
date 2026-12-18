using System.Runtime.InteropServices;
using ScreenRecorderLib;
using Clipsy.Localization;

namespace Clipsy.Services;

// Raw mouse counts also work in games that lock the desktop pointer.
internal sealed class RecordingInput(HotkeyService pump, Recorder recorder, InputOptions options) : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Device(ushort usage, nint target)
    {
        public ushort Page = 1, Usage = usage;
        public uint Flags = target == 0 ? 1u : 0x100u; // REMOVE / INPUTSINK
        public nint Target = target;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(Device[] devices, uint count, uint size);
    [DllImport("user32.dll")]
    private static extern unsafe uint GetRawInputData(nint handle, uint command, byte* data, ref uint size, uint header);

    private readonly object _gate = new();
    private InputHistory? _history;
    private System.Threading.Timer? _timer;
    private long _last;
    private bool _disposed;
    private InputRow[] _previous = [];
    private readonly object _paint = new();
    private bool Mouse => options.Clicks || options.Delta || options.Speed || options.Direction;

    private bool Register(nint target)
    {
        List<Device> devices = [];
        if (options.Keys) devices.Add(new(6, target));
        if (Mouse) devices.Add(new(2, target));
        return devices.Count > 0 && RegisterRawInputDevices(devices.ToArray(), (uint)devices.Count, (uint)Marshal.SizeOf<Device>());
    }

    public void SetActive(bool active)
    {
        lock (_gate)
        {
            if (_disposed || active == (_history != null)) return;
            if (active)
            {
                if (pump.InputWindow == 0 || !Register(pump.InputWindow)) return;
                _history = new(options);
                _last = Environment.TickCount64;
                pump.Input = this;
                _timer = new(Tick, _history, 0, 50);
            }
            else
            {
                if (pump.Input == this)
                {
                    pump.Input = null;
                    Register(0);
                }
                _timer?.Dispose();
                _history = null;
                _previous = [];
                recorder.SetVideoBadge([], 0, 0, 0);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            SetActive(false);
            _disposed = true;
        }
    }

    private void Tick(object? state)
    {
        if (!Monitor.TryEnter(_paint)) return;
        try
        {
            InputRow[] rows;
            lock (_gate)
            {
                if (_history == null || state != _history) return;
                long now = Environment.TickCount64;
                rows = _history.Snapshot(now, now - _last);
                _last = now;
                if (rows.SequenceEqual(_previous)) return;
            }
            var image = InputPainter.Draw(options, rows);
            lock (_gate)
            {
                if (state != _history) return;
                recorder.SetVideoBadge(image.Pixels, image.Width, image.Height, options.Corner);
                _previous = rows;
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("Input display disabled", ex);
            Dispose();
        }
        finally { Monitor.Exit(_paint); }
    }

    public unsafe void Read(nint handle)
    {
        const uint header = 24; // RAWINPUTHEADER on x64 / ARM64
        uint size = 64;
        byte* buffer = stackalloc byte[64];
        uint length = GetRawInputData(handle, 0x10000003, buffer, ref size, header);
        if (length > 64 || length < header + 16) return;
        byte* data = buffer + header;
        long now = Environment.TickCount64;
        lock (_gate)
        {
            if (_history is not { } history) return;
            if (*(uint*)buffer == 1 && options.Keys)
            {
                int vk = *(ushort*)(data + 6);
                if (vk is 0 or >= 255) return;
                bool extended = (data[2] & 2) != 0;
                vk = vk switch
                {
                    16 => data[0] == 54 ? 161 : 160, 17 => extended ? 163 : 162,
                    18 => extended ? 165 : 164, _ => vk
                };
                string name = vk switch
                {
                    160 or 161 => "Shift", 162 or 163 => "Ctrl", 164 or 165 => "Alt",
                    91 or 92 => "Win", >= 48 and <= 57 => ((char)vk).ToString(),
                    186 => ";", 187 => "=", 188 => ",", 189 => "-", 190 => ".", 191 => "/",
                    192 => "`", 219 => "[", 220 => "\\", 221 => "]", 222 => "'",
                    _ => ((Windows.System.VirtualKey)vk).ToString()
                };
                history.Key(vk, name, (data[2] & 1) == 0, now);
            }
            else if (*(uint*)buffer == 0 && length >= header + 24)
            {
                if ((data[0] & 1) == 0) history.Move(*(int*)(data + 12), *(int*)(data + 16));
                if (!options.Clicks) return;
                int buttons = *(ushort*)(data + 4);
                for (int i = 0; i < 5; i++, buttons >>= 2)
                {
                    if ((buttons & 1) != 0) history.Key(256 + i, Strings.Get($"InputMouse{i + 1}"), true, now);
                    if ((buttons & 2) != 0) history.Key(256 + i, "", false, now);
                }
            }
        }
    }
}
