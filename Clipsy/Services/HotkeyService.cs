using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;

namespace Clipsy.Services;

/// <summary>Global hotkeys via a message-only window on a background STA pump
/// (subclassing the WinUI hwnd's WndProc for WM_HOTKEY is unreliable).</summary>
public sealed class HotkeyService : IDisposable
{
    private const int WM_HOTKEY       = 0x0312;
    private const int WM_QUIT         = 0x0012;
    private const int WM_USER_REREG   = 0x0401;
    private const int WM_USER_RECORDING = 0x0402;
    private const uint MOD_ALT        = 0x0001;
    private const uint MOD_CONTROL    = 0x0002;
    private const uint MOD_SHIFT      = 0x0004;
    private const uint MOD_WIN        = 0x0008;
    private const uint MOD_NOREPEAT   = 0x4000;
    private const int HOTKEY_CAPTURE  = 0xC1170;
    private const int HOTKEY_RECORD   = 0xC1171;
    private const int HOTKEY_MIC      = 0xC1172;
    private const int HOTKEY_QUICK_FIRST = 0xC1180;
    private const int HWND_MESSAGE    = -3;

    private readonly DispatcherQueue _dispatcher;
    private Thread? _thread;
    private IntPtr _hwnd;
    internal IntPtr InputWindow => _hwnd;
    internal volatile RecordingInput? Input;
    private WndProcDelegate? _wndProc;
    private GCHandle _wndProcHandle;
    private volatile bool _running;
    private uint _threadId;

    private Action? _captureCallback;
    private Action? _recordCallback;
    private Action? _micCallback;

    private uint _captureVk;
    private uint _captureMods;
    private uint _recordVk;
    private uint _recordMods;
    private uint _micVk;
    private uint _micMods;

    // Low-level keyboard hook: intercepts the key before any other hotkey
    // handler, so apps that own the binding can't swallow it (ShareX-style).
    private IntPtr _llHook;
    private LowLevelKeyboardProc? _llProc;
    private GCHandle _llProcHandle;
    private bool _captureViaLL;
    private bool _recordViaLL;
    private bool _micViaLL;
    private readonly HotkeyPressState _pressState = new();

    // Always-on shortcuts that act without the overlay (quick screenshot, quick recordings).
    private sealed class QuickKey
    {
        public uint Vk, Mods;
        public Action? Callback;
        public bool ViaLL;
    }
    private QuickKey[] _quick = Array.Empty<QuickKey>();

    // Record-save/mic-toggle only act during a recording; registering them all the
    // time would take those keys away from every other app.
    private volatile bool _recordingHotkeysActive;

    public bool IsCaptureRegistered { get; private set; }

    /// <summary>Raised on the hook thread for every Esc press, wherever focus is, with
    /// whether a modifier was held; the key is never swallowed. Must return immediately.</summary>
    public Action<bool>? EscapePressed { get; set; }

    public HotkeyService(DispatcherQueue uiDispatcher)
    {
        _dispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
    }

    public bool Register(Action captureCallback, string captureBinding,
                         Action? recordCallback = null, string? recordBinding = null,
                         Action? micCallback = null, string? micBinding = null)
    {
        _captureCallback = captureCallback;
        _recordCallback  = recordCallback;
        _micCallback     = micCallback;

        ParseGlobalBinding(captureBinding, out _captureVk, out _captureMods);
        ParseGlobalBinding(recordBinding,  out _recordVk,  out _recordMods);
        ParseGlobalBinding(micBinding,     out _micVk,     out _micMods);

        _running = true;
        var ready = new ManualResetEventSlim(false);
        _thread = new Thread(() => MessageLoop(ready))
        {
            IsBackground = true,
            Name = "Clipsy.HotkeyPump",
            // High priority so the WH_KEYBOARD_LL hook is serviced within the OS
            // hook timeout under load, else typing lags system-wide.
            Priority = ThreadPriority.Highest,
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
        return IsCaptureRegistered;
    }

    /// <summary>Re-register all hotkeys with new bindings without restarting the thread.</summary>
    public void Reregister(string captureBinding, string? recordBinding, string? micBinding = null)
    {
        ParseGlobalBinding(captureBinding, out _captureVk, out _captureMods);
        ParseGlobalBinding(recordBinding,  out _recordVk,  out _recordMods);
        ParseGlobalBinding(micBinding,     out _micVk,     out _micMods);
        // Posted to the window, not the thread: thread messages never reach WndProc.
        if (_hwnd != IntPtr.Zero)
            PostMessageW(_hwnd, WM_USER_REREG, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Replaces the always-on quick hotkeys; an empty binding leaves that one unregistered.</summary>
    public void SetQuickHotkeys(params (string? Binding, Action Callback)[] keys)
    {
        var next = new QuickKey[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            ParseGlobalBinding(keys[i].Binding, out uint vk, out uint mods);
            next[i] = new QuickKey { Vk = vk, Mods = mods, Callback = keys[i].Callback };
        }
        _quick = next;
        if (_hwnd != IntPtr.Zero)
            PostMessageW(_hwnd, WM_USER_REREG, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Registers the record-save and mic-toggle hotkeys while a recording runs, releases them otherwise.</summary>
    public void SetRecordingHotkeysActive(bool active)
    {
        if (_recordingHotkeysActive == active) return;
        _recordingHotkeysActive = active;
        if (_hwnd != IntPtr.Zero)
            PostMessageW(_hwnd, WM_USER_RECORDING, IntPtr.Zero, IntPtr.Zero);
    }

    private void MessageLoop(ManualResetEventSlim ready)
    {
        try
        {
            _threadId = GetCurrentThreadId();
            // Above every Normal/High-class thread a game runs: the hook must answer within
            // the OS timeout even when the CPU is saturated, or Windows skips (and may drop) it.
            SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
            _wndProc = WndProc;
            _wndProcHandle = GCHandle.Alloc(_wndProc);
            string className = "ClipsyHotkeyMsgWnd_" + Guid.NewGuid().ToString("N");
            var hInstance = GetModuleHandle(null);
            var wc = new WNDCLASS
            {
                lpfnWndProc   = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance     = hInstance,
                lpszClassName = className,
            };
            ushort atom = RegisterClassW(ref wc);
            if (atom == 0) { ready.Set(); return; }

            _hwnd = CreateWindowExW(0, className, "ClipsyHotkey", 0, 0, 0, 0, 0,
                new IntPtr(HWND_MESSAGE), IntPtr.Zero, hInstance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) { ready.Set(); return; }

            DoRegister();
            SetTimer(_hwnd, RehookTimerId, 5_000, IntPtr.Zero);
            ready.Set();

            while (_running && GetMessageW(out var msg, IntPtr.Zero, 0, 0))
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("Hotkey pump crash", ex);
            ready.Set();
        }
        finally
        {
            try
            {
                if (_llHook != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(_llHook);
                    _llHook = IntPtr.Zero;
                }
                if (_hwnd != IntPtr.Zero)
                {
                    UnregisterHotKey(_hwnd, HOTKEY_CAPTURE);
                    UnregisterHotKey(_hwnd, HOTKEY_RECORD);
                    UnregisterHotKey(_hwnd, HOTKEY_MIC);
                    for (int i = 0; i < _quick.Length; i++) UnregisterHotKey(_hwnd, HOTKEY_QUICK_FIRST + i);
                    DestroyWindow(_hwnd);
                    _hwnd = IntPtr.Zero;
                }
            }
            catch { }
            if (_llProcHandle.IsAllocated) _llProcHandle.Free();
            if (_wndProcHandle.IsAllocated) _wndProcHandle.Free();
        }
    }

    private void DoRegister()
    {
        UnregisterHotKey(_hwnd, HOTKEY_CAPTURE);
        _captureViaLL = false;
        IsCaptureRegistered = false;

        bool captureHotkey = false;
        if (_captureVk != 0)
        {
            // LL hook beats other apps' hotkeys; RegisterHotKey still fires when an
            // elevated window is focused, which UIPI hides from the hook.
            _captureViaLL = true;
            captureHotkey = RegisterHotKey(_hwnd, HOTKEY_CAPTURE, _captureMods | MOD_NOREPEAT, _captureVk);
        }

        RegisterQuickHotkeys();
        RegisterRecordingHotkeys();

        if (_captureVk != 0)
            IsCaptureRegistered = _llHook != IntPtr.Zero || captureHotkey;
    }

    private void RegisterQuickHotkeys()
    {
        // Unregister the whole id range: the table may have shrunk since the last call.
        for (int i = 0; i < 8; i++) UnregisterHotKey(_hwnd, HOTKEY_QUICK_FIRST + i);
        var quick = _quick;
        for (int i = 0; i < quick.Length; i++)
        {
            var q = quick[i];
            q.ViaLL = false;
            if (q.Vk == 0 || q.Callback == null) continue;
            if (!RegisterHotKey(_hwnd, HOTKEY_QUICK_FIRST + i, q.Mods | MOD_NOREPEAT, q.Vk))
            {
                Diagnostics.Log($"RegisterHotKey(quick {i}) failed err=0x{Marshal.GetLastWin32Error():X}; using LL hook");
                q.ViaLL = true;
            }
        }
    }

    private void RegisterRecordingHotkeys()
    {
        UnregisterHotKey(_hwnd, HOTKEY_RECORD);
        UnregisterHotKey(_hwnd, HOTKEY_MIC);
        _recordViaLL = false;
        _micViaLL    = false;
        bool active = _recordingHotkeysActive;

        if (active && _recordVk != 0 && _recordCallback != null
            && !RegisterHotKey(_hwnd, HOTKEY_RECORD, _recordMods | MOD_NOREPEAT, _recordVk))
        {
            Diagnostics.Log($"RegisterHotKey(record-stop) failed err=0x{Marshal.GetLastWin32Error():X}; using LL hook");
            _recordViaLL = true;
        }

        if (active && _micVk != 0 && _micCallback != null
            && !RegisterHotKey(_hwnd, HOTKEY_MIC, _micMods | MOD_NOREPEAT, _micVk))
        {
            Diagnostics.Log($"RegisterHotKey(mic-toggle) failed err=0x{Marshal.GetLastWin32Error():X}; using LL hook");
            _micViaLL = true;
        }

        SyncLowLevelHook();
    }

    private void SyncLowLevelHook()
    {
        bool need = _captureViaLL || _recordViaLL || _micViaLL || Array.Exists(_quick, q => q.ViaLL);
        if (need && _llHook == IntPtr.Zero)
        {
            _llProc = LowLevelKbProc;
            _llProcHandle = GCHandle.Alloc(_llProc);
            var hMod = GetModuleHandle(null);
            _llHook = SetWindowsHookExW(WH_KEYBOARD_LL, _llProc, hMod, 0);
            if (_llHook == IntPtr.Zero)
            {
                Diagnostics.Log($"SetWindowsHookEx(WH_KEYBOARD_LL) failed err=0x{Marshal.GetLastWin32Error():X}");
                if (_llProcHandle.IsAllocated) _llProcHandle.Free();
                _llProc = null;
            }
        }
        else if (!need && _llHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_llHook);
            _llHook = IntPtr.Zero;
            if (_llProcHandle.IsAllocated) _llProcHandle.Free();
            _llProc = null;
        }
    }

    // Windows silently drops a low-level hook that once timed out (sleep, a frozen process),
    // leaving a dead handle. A missed key-up must not prevent recovery forever.
    private void RefreshLowLevelHook()
    {
        _pressState.ReleaseIfUp(_pressState.HeldKey != 0
            && (GetAsyncKeyState((int)_pressState.HeldKey) & 0x8000) != 0);
        if (_pressState.HeldKey != 0) return;
        if (_llHook == IntPtr.Zero || _llProc == null)
        {
            SyncLowLevelHook();
            return;
        }
        var fresh = SetWindowsHookExW(WH_KEYBOARD_LL, _llProc, GetModuleHandle(null), 0);
        if (fresh == IntPtr.Zero) return;
        UnhookWindowsHookEx(_llHook);
        _llHook = fresh;
    }

    private const int WM_TIMER = 0x0113;
    private static readonly IntPtr RehookTimerId = new(1);

    [DllImport("user32.dll")]
    private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    private volatile uint _keyTime;

    /// <summary>Message time (GetTickCount) of the key event being handled, for latency logs.</summary>
    public uint LastKeyTime => _keyTime;

    [DllImport("user32.dll")]
    private static extern int GetMessageTime();

    private IntPtr LowLevelKbProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode == HC_ACTION)
            {
                var key = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                _keyTime = key.time;
                if (HandleLowLevelKey(wParam.ToInt32(), key.vkCode))
                    return new IntPtr(1); // swallow so the OS shortcut doesn't also fire
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("Hotkey LL hook", ex);
        }
        return CallNextHookEx(_llHook, nCode, wParam, lParam);
    }

    private bool HandleLowLevelKey(int message, uint vk)
    {
        if (message == WM_KEYUP || message == WM_SYSKEYUP)
        {
            _pressState.Release(vk);
            return false;
        }
        if (message != WM_KEYDOWN && message != WM_SYSKEYDOWN) return false;

        uint mods = CurrentModifiers();
        if (vk == VK_ESCAPE) EscapePressed?.Invoke(mods != 0);

        Action? cb;
        bool onUi = true;
        if (_captureViaLL && vk == _captureVk && mods == _captureMods) { cb = _captureCallback; onUi = false; }
        else if (_recordViaLL && vk == _recordVk && mods == _recordMods) cb = _recordCallback;
        else if (_micViaLL && vk == _micVk && mods == _micMods) cb = _micCallback;
        else if (Array.Find(_quick, q => q.ViaLL && q.Vk == vk && q.Mods == mods) is { } quick) cb = quick.Callback;
        else return false;

        // Auto-repeat while held must not retrigger.
        if (!_pressState.TryPress(vk)) return true;
        if (cb == null) return true;
        if (onUi) _dispatcher.TryEnqueue(() => cb());
        else cb(); // capture callback only signals the dedicated capture worker
        return true;
    }

    private static uint CurrentModifiers()
    {
        uint m = 0;
        if ((GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0) m |= MOD_CONTROL;
        if ((GetAsyncKeyState(VK_SHIFT)   & 0x8000) != 0) m |= MOD_SHIFT;
        if ((GetAsyncKeyState(VK_MENU)    & 0x8000) != 0) m |= MOD_ALT;
        if ((GetAsyncKeyState(VK_LWIN) & 0x8000) != 0 || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0) m |= MOD_WIN;
        return m;
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == 0x00FF) Input?.Read(lParam); // WM_INPUT; DefWindowProc owns cleanup
            if (msg == WM_HOTKEY)
            {
                int id = wParam.ToInt32();
                if (id == HOTKEY_CAPTURE)
                {
                    _keyTime = unchecked((uint)GetMessageTime());
                    _captureCallback?.Invoke();
                }
                else if (id == HOTKEY_RECORD)
                {
                    var cb = _recordCallback;
                    if (cb != null) _dispatcher.TryEnqueue(() => cb());
                }
                else if (id == HOTKEY_MIC)
                {
                    var cb = _micCallback;
                    if (cb != null) _dispatcher.TryEnqueue(() => cb());
                }
                else if (id - HOTKEY_QUICK_FIRST is var qi && qi >= 0 && qi < _quick.Length)
                {
                    var cb = _quick[qi].Callback;
                    if (cb != null) _dispatcher.TryEnqueue(() => cb());
                }
                return IntPtr.Zero;
            }
            if (msg == WM_TIMER && wParam == RehookTimerId)
            {
                RefreshLowLevelHook();
                return IntPtr.Zero;
            }
            if (msg == WM_USER_REREG)
            {
                DoRegister();
                return IntPtr.Zero;
            }
            if (msg == WM_USER_RECORDING)
            {
                RegisterRecordingHotkeys();
                return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("Hotkey WndProc", ex);
            return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        _running = false;
        if (_threadId != 0)
            PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        try { _thread?.Join(500); } catch { }
    }

    // ---------- Binding parser ----------

    private static void ParseBinding(string? binding, out uint vk, out uint mods)
    {
        vk = 0; mods = 0;
        if (string.IsNullOrWhiteSpace(binding)) return;
        var parts = binding.Split('+');
        for (int i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].Trim().ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= MOD_CONTROL; break;
                case "shift":                mods |= MOD_SHIFT;   break;
                case "alt":  case "menu":    mods |= MOD_ALT;     break;
                case "win":  case "windows": mods |= MOD_WIN;     break;
                default: mods = 0; return; // unknown modifier: don't silently bind the bare key
            }
        }
        vk = KeyNameToVk(parts[^1].Trim());
    }

    // An invalid global binding is never registered: the LL hook would swallow that key everywhere.
    private static void ParseGlobalBinding(string? binding, out uint vk, out uint mods)
    {
        ParseBinding(binding, out vk, out mods);
        if (vk != 0 && CheckBinding(binding, global: true) != HotkeyProblem.None)
        {
            Diagnostics.Log($"Hotkey '{binding}' rejected as a global hotkey");
            vk = 0; mods = 0;
        }
    }

    /// <summary>The one rule set for every binding (Settings recorder, CLI, settings load).
    /// Esc and the Windows keys are never allowed; global hotkeys without Ctrl/Alt are
    /// limited to keys that don't type anything.</summary>
    public static HotkeyProblem CheckBinding(string? binding, bool global)
    {
        ParseBinding(binding, out uint vk, out uint mods);
        if (vk == 0) return HotkeyProblem.NoKey;
        if (vk == VK_ESCAPE || (mods & MOD_WIN) != 0) return HotkeyProblem.Reserved;
        if (global && (mods & (MOD_CONTROL | MOD_ALT)) == 0 && !IsStandaloneKey(vk)) return HotkeyProblem.NeedsModifier;
        return HotkeyProblem.None;
    }

    public static bool IsValidBinding(string? binding, bool global = false)
        => CheckBinding(binding, global) == HotkeyProblem.None;

    /// <summary>Same key and modifiers, whatever the spelling ("PrintScreen" vs "Snapshot").</summary>
    public static bool SameBinding(string? a, string? b)
    {
        ParseBinding(a, out uint va, out uint ma);
        ParseBinding(b, out uint vb, out uint mb);
        return va != 0 && va == vb && ma == mb;
    }

    /// <summary>Esc and the Windows keys, which can't be bound to anything (e.g. the eyedropper hold key).</summary>
    public static bool IsReservedKey(string? name)
    {
        var n = name?.Trim() ?? string.Empty;
        if (n.Equals("esc", StringComparison.OrdinalIgnoreCase) || n.Equals("win", StringComparison.OrdinalIgnoreCase)
            || n.Equals("windows", StringComparison.OrdinalIgnoreCase)) return true;
        return Enum.TryParse<Windows.System.VirtualKey>(n, ignoreCase: true, out var k)
            && k is Windows.System.VirtualKey.Escape or Windows.System.VirtualKey.LeftWindows or Windows.System.VirtualKey.RightWindows;
    }

    // PrintScreen, Pause, Scroll Lock, F1-F24, media play/stop/next/prev.
    private static bool IsStandaloneKey(uint vk)
        => vk is 0x2C or 0x13 or 0x91 or (>= 0x70 and <= 0x87) or (>= 0xB0 and <= 0xB3);

    public static bool MatchesBinding(string? binding, Windows.System.VirtualKey key)
    {
        ParseBinding(binding, out uint vk, out uint mods);
        return vk != 0 && vk != VK_ESCAPE && (mods & MOD_WIN) == 0
            && vk == (uint)key && mods == CurrentModifiers();
    }

    internal static uint KeyNameToVk(string name)
    {
        if (string.IsNullOrEmpty(name)) return 0;
        switch (name.ToLowerInvariant())
        {
            case "printscreen": case "print screen": case "prtsc": return 0x2C;
            case "esc": return 0x1B;
            case "del": return 0x2E;
            case "ins": return 0x2D;
            case "pgup": return 0x21;
            case "pgdn": return 0x22;
        }
        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0])) return char.ToUpperInvariant(name[0]);
        // Settings stores VirtualKey.ToString(); keys without a name (OEM) are stored as numbers.
        if (Enum.TryParse<Windows.System.VirtualKey>(name, ignoreCase: true, out var key))
        {
            uint v = (uint)key;
            if (v is > 0 and < 0xFF && !IsModifierVk(v)) return v;
        }
        return 0;
    }

    private static bool IsModifierVk(uint vk) =>
        vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5);

    // ---------- Win32 ----------

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int pt_x;
        public int pt_y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WNDCLASS lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint dwExStyle,
        [MarshalAs(UnmanagedType.LPWStr)] string lpClassName,
        [MarshalAs(UnmanagedType.LPWStr)] string lpWindowName,
        uint dwStyle, int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private const int THREAD_PRIORITY_TIME_CRITICAL = 15;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadPriority(IntPtr hThread, int nPriority);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    // ---------- WH_KEYBOARD_LL ----------

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    private const int WH_KEYBOARD_LL = 13;
    private const int HC_ACTION      = 0;
    private const int WM_KEYDOWN     = 0x0100;
    private const int WM_KEYUP       = 0x0101;
    private const int WM_SYSKEYDOWN  = 0x0104;
    private const int WM_SYSKEYUP    = 0x0105;
    private const int VK_ESCAPE      = 0x1B;
    private const int VK_SHIFT       = 0x10;
    private const int VK_CONTROL     = 0x11;
    private const int VK_MENU        = 0x12;
    private const int VK_LWIN        = 0x5B;
    private const int VK_RWIN        = 0x5C;

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}

public enum HotkeyProblem { None, NoKey, Reserved, NeedsModifier }
