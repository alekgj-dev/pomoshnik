using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pomoshnik;

/// <summary>
/// Low-level keyboard hook (WH_KEYBOARD_LL) watching the push-to-talk key (Right Ctrl).
/// Keys are never swallowed: every event is passed on with CallNextHookEx, so NVDA still sees Ctrl.
/// Must be installed on a thread with a message loop (the WinForms UI thread). The events are posted to that
/// thread so the hook itself returns at once (Windows silently removes low-level hooks that are too slow).
/// </summary>
sealed class KeyboardHook : IDisposable
{
    const int WH_KEYBOARD_LL = 13;
    const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    const int LLKHF_INJECTED = 0x10;

    readonly int _virtualKey;
    readonly HookProc _proc; // keep a reference so the delegate is not garbage collected
    IntPtr _hook;
    SynchronizationContext? _ui;
    bool _isDown;
    DateTime _downSince;

    /// <summary>Push-to-talk key went down (auto-repeat filtered out).</summary>
    public event Action? KeyDown;
    /// <summary>Push-to-talk key went up.</summary>
    public event Action? KeyUp;
    /// <summary>Another key was pressed while the push-to-talk key is held (it is being used as a modifier).</summary>
    public event Action? OtherKeyWhileDown;

    public KeyboardHook(Keys key)
    {
        _virtualKey = (int)key;
        _proc = HookCallback;
    }

    public void Install()
    {
        _ui = SynchronizationContext.Current ?? _ui;
        using var module = Process.GetCurrentProcess().MainModule!;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(module.ModuleName), 0);
        if (_hook == IntPtr.Zero)
            throw new InvalidOperationException($"SetWindowsHookEx failed: {Marshal.GetLastWin32Error()}");
    }

    /// <summary>Clears stuck key-down state (e.g. after sleep or UAC secure desktop).</summary>
    public void ResetKeyState()
    {
        _isDown = false;
        _downSince = DateTime.MinValue;
    }

    /// <summary>Unhooks (if currently installed) and installs the low-level keyboard hook again.</summary>
    public void Reinstall()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
        ResetKeyState();
        Install();
    }

    IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                if (_isDown && DateTime.UtcNow - _downSince > TimeSpan.FromSeconds(60) && GetAsyncKeyState(_virtualKey) >= 0)
                {
                    Logger.Warn("Keyboard hook: push-to-talk key appeared stuck (>60 s and not physically down); resetting state");
                    _isDown = false;
                    _downSince = DateTime.MinValue;
                }

                var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                bool injected = (data.flags & LLKHF_INJECTED) != 0; // e.g. keys typed by the desktop agent
                int msg = (int)wParam;
                bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
                bool up = msg is WM_KEYUP or WM_SYSKEYUP;

                if (!injected && data.vkCode == _virtualKey)
                {
                    if (down && !_isDown) { _isDown = true; _downSince = DateTime.UtcNow; Raise(KeyDown); }
                    else if (up && _isDown) { _isDown = false; _downSince = DateTime.MinValue; Raise(KeyUp); }
                }
                else if (!injected && down && _isDown)
                {
                    Raise(OtherKeyWhileDown);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Keyboard hook handler failed", ex);
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    void Raise(Action? handler)
    {
        if (handler == null) return;
        if (_ui != null) _ui.Post(_ => handler(), null);
        else handler();
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
    }

    delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT
    {
        public int vkCode, scanCode, flags, time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")]
    static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int vKey);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandle(string lpModuleName);
}
