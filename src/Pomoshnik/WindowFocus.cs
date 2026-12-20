using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Pomoshnik;

/// <summary>
/// The foreground window, which is where NVDA's focus is. The agent's Chrome must not take it while he works in
/// another program (background mode); the only exception is an explicit handoff (focus_browser_tab).
/// </summary>
static class WindowFocus
{
    public static IntPtr Foreground() => GetForegroundWindow();

    public static string Title(IntPtr window)
    {
        var buffer = new StringBuilder(512);
        return window != IntPtr.Zero && GetWindowText(window, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "";
    }

    public static int ProcessId(IntPtr window)
    {
        if (window == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(window, out var pid);
        return (int)pid;
    }

    /// <summary>
    /// Gives the foreground back to the window he was in, if the agent's Chrome (browser process agentChromePid)
    /// took it. His own Chrome is a different process and is never touched. Returns true when it had to.
    /// </summary>
    public static bool RestoreIfAgentChromeTook(IntPtr previous, int agentChromePid)
    {
        if (agentChromePid == 0 || previous == IntPtr.Zero || !IsWindow(previous)) return false;
        var now = GetForegroundWindow();
        if (now == previous || ProcessId(now) != agentChromePid || ProcessId(previous) == agentChromePid) return false;
        Logger.Info($"The agent's Chrome took the foreground («{Title(now)}»); giving it back to «{Title(previous)}»");
        return BringToFront(previous);
    }

    /// <summary>Puts a window in front with keyboard focus (restores it if minimized).</summary>
    public static bool BringToFront(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        if (IsIconic(window)) ShowWindow(window, SW_RESTORE);
        // Windows only lets the process that got the last input change the foreground. A synthetic press of an
        // unassigned key counts as input and does nothing in any program (Alt would open Word's key tips or
        // Chrome's menu); our keyboard hook ignores injected keys.
        keybd_event(VK_UNASSIGNED, 0, 0, UIntPtr.Zero);
        keybd_event(VK_UNASSIGNED, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        SetForegroundWindow(window);
        BringWindowToTop(window);
        return GetForegroundWindow() == window;
    }

    /// <summary>
    /// Before the app (a background process) starts a program for him: an injected unassigned key makes this process
    /// the one with the last input, which may pass the foreground on, so the new program's window comes to the front
    /// and NVDA lands on it (without this Windows may only flash it in the taskbar).
    /// </summary>
    public static void AllowNextForeground()
    {
        keybd_event(VK_UNASSIGNED, 0, 0, UIntPtr.Zero);
        keybd_event(VK_UNASSIGNED, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        AllowSetForegroundWindow(ASFW_ANY);
    }

    /// <summary>
    /// A visible top-level window of the agent's Chrome (browser process agentChromePid), preferring the one whose
    /// title starts with the tab title (Chrome titles its window "&lt;active tab title&gt; - Google Chrome").
    /// </summary>
    public static IntPtr FindAgentChromeWindow(int agentChromePid, string tabTitle)
    {
        IntPtr best = IntPtr.Zero, any = IntPtr.Zero;
        if (agentChromePid == 0) return IntPtr.Zero;
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || ProcessId(window) != agentChromePid) return true;
            var className = new StringBuilder(64);
            GetClassName(window, className, className.Capacity);
            var title = Title(window);
            if (className.ToString() != "Chrome_WidgetWin_1" || title.Length == 0) return true;
            if (any == IntPtr.Zero) any = window;
            if (tabTitle.Length > 0 && title.StartsWith(tabTitle.Trim(), StringComparison.OrdinalIgnoreCase)) { best = window; return false; }
            return true;
        }, IntPtr.Zero);
        return best != IntPtr.Zero ? best : any;
    }

    /// <summary>Visible, titled, unowned, non-tool/non-splash top-level windows right now (to spot the window a launched program opens).</summary>
    public static HashSet<IntPtr> TopWindows()
    {
        var set = new HashSet<IntPtr>();
        EnumWindows((window, _) =>
        {
            if (IsRealTopWindow(window)) set.Add(window);
            return true;
        }, IntPtr.Zero);
        return set;
    }

    /// <summary>Fast Win32 enumeration of visible, titled, non-tool top-level windows with their process names (in Z-order).</summary>
    public static IReadOnlyList<(IntPtr Handle, string Title, string ProcessName)> ListWindows()
    {
        var list = new List<(IntPtr Handle, string Title, string ProcessName)>();
        EnumWindows((window, _) =>
        {
            if (!IsRealTopWindow(window)) return true;
            var title = Title(window);
            if (title.Length == 0) return true;
            list.Add((window, title, ProcessNameOf(window)));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>Finds a visible top-level window matching query (substring or NameMatcher.Key against title or process name) and brings it to front.</summary>
    public static bool FocusWindowByQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        var q = query.Trim();
        var cleanQ = q.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? q[..^4] : q;
        var qKey = NameMatcher.Key(cleanQ);

        IntPtr bestHandle = IntPtr.Zero;
        int bestScore = 0;

        foreach (var (handle, title, process) in ListWindows())
        {
            int score = 0;
            if (process.Equals(cleanQ, StringComparison.OrdinalIgnoreCase))
                score = 100;
            else if (qKey.Length > 0 && NameMatcher.Key(process) == qKey)
                score = 95;
            else if (title.Contains(q, StringComparison.OrdinalIgnoreCase) || process.Contains(cleanQ, StringComparison.OrdinalIgnoreCase))
                score = 80;
            else if (qKey.Length >= 2 && (NameMatcher.Key(title).Contains(qKey, StringComparison.Ordinal) ||
                                          NameMatcher.Key(process).Contains(qKey, StringComparison.Ordinal)))
                score = 70;
            else if (qKey.Length >= 3)
            {
                var fuzzy = Math.Max(NameMatcher.Score(cleanQ, title), NameMatcher.Score(cleanQ, process));
                if (fuzzy >= 0.75) score = 50 + (int)(fuzzy * 15);
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestHandle = handle;
            }
        }

        return bestHandle != IntPtr.Zero && BringToFront(bestHandle);
    }

    static bool IsRealTopWindow(IntPtr window)
    {
        if (window == IntPtr.Zero || !IsWindowVisible(window)) return false;
        if (GetWindow(window, GW_OWNER) != IntPtr.Zero) return false;
        if (Title(window).Length == 0) return false;
        return !IsSplashOrTool(window);
    }

    static bool IsSplashOrTool(IntPtr window)
    {
        if (window == IntPtr.Zero) return true;
        if ((GetWindowLong(window, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
        var cls = ClassName(window);
        if (cls.StartsWith("MsoSplash", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IsIconic(window) && GetWindowRect(window, out var rect))
        {
            if (rect.Right - rect.Left < 150 || rect.Bottom - rect.Top < 80) return true;
        }
        return false;
    }

    static string ClassName(IntPtr window)
    {
        var buffer = new StringBuilder(128);
        return window != IntPtr.Zero && GetClassName(window, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "";
    }

    static string ProcessNameOf(IntPtr window)
    {
        var pid = ProcessId(window);
        if (pid == 0) return "";
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch { return ""; }
    }

    static bool ProcessMatchesHint(IntPtr window, string hint)
    {
        var name = ProcessNameOf(window);
        if (name.Length == 0) return false;
        var cleanHint = hint.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? hint[..^4] : hint;
        return name.Equals(cleanHint, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// After the app (a background process) started a program for him: Windows often opens the new window behind the
    /// current one (only flashing it in the taskbar), especially for programs with a splash screen such as Word, whose
    /// window appears seconds later. Waits up to 15 s for a new top-level window and puts it in front, so he and NVDA
    /// land on it. Stops if he moves to another window himself in the meantime.
    /// </summary>
    public static Task? LastFrontTask { get; private set; } // --text waits for it before exiting

    static readonly object FrontGate = new();
    static CancellationTokenSource? _frontCts;

    public static void FrontNewWindowSoon(HashSet<IntPtr> before, string what, string? processHint = null)
    {
        CancellationTokenSource cts;
        lock (FrontGate)
        {
            try { _frontCts?.Cancel(); } catch { }
            _frontCts = cts = new CancellationTokenSource();
        }

        var token = cts.Token;
        var startForeground = GetForegroundWindow();
        var startUtc = DateTime.UtcNow;
        var hint = string.IsNullOrWhiteSpace(processHint) ? null : processHint.Trim();

        LastFrontTask = Task.Run(async () =>
        {
            using (cts)
            try
            {
                bool triedExistingHint = false;
                var deadline = startUtc + TimeSpan.FromSeconds(15);
                while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
                {
                    await Task.Delay(200, token).ConfigureAwait(false);
                    var foreground = GetForegroundWindow();
                    if (foreground != startForeground && foreground != IntPtr.Zero)
                    {
                        // Ignore splash screens, tool windows, or untitled transitional windows so Word/Office can finish loading.
                        if (IsSplashOrTool(foreground) || Title(foreground).Length == 0)
                            continue;

                        if (!before.Contains(foreground))
                        {
                            if (hint == null || ProcessMatchesHint(foreground, hint))
                            {
                                Logger.Info($"{what}: «{Title(foreground)}» came to the front by itself");
                                return;
                            }
                        }
                        else
                        {
                            if (hint != null && ProcessMatchesHint(foreground, hint))
                            {
                                Logger.Info($"{what}: existing «{Title(foreground)}» came to the front");
                                return;
                            }
                            Logger.Info($"{what}: he moved to «{Title(foreground)}» himself; leaving the focus alone");
                            return;
                        }
                    }

                    var fresh = TopWindows().Where(w => !before.Contains(w)).ToList();
                    if (fresh.Count > 0)
                    {
                        await Task.Delay(300, token).ConfigureAwait(false); // let a splash screen hand over to the main window first
                        var now = TopWindows().Where(w => !before.Contains(w)).ToList();
                        var candidates = now.Count > 0 ? now : fresh;
                        var target = hint != null
                            ? candidates.FirstOrDefault(w => ProcessMatchesHint(w, hint))
                            : IntPtr.Zero;
                        if (target == IntPtr.Zero) target = candidates[0];
                        var ok = BringToFront(target);
                        Logger.Info($"{what}: put «{Title(target)}» in front ({(ok ? "ok" : "Windows refused")})");
                        if (ok) return;
                    }

                    if (hint != null && !triedExistingHint && DateTime.UtcNow - startUtc >= TimeSpan.FromMilliseconds(1500))
                    {
                        triedExistingHint = true;
                        var existing = TopWindows().FirstOrDefault(w => ProcessMatchesHint(w, hint) && w != startForeground);
                        if (existing != IntPtr.Zero)
                        {
                            var ok = BringToFront(existing);
                            Logger.Info($"{what}: brought existing {hint} window «{Title(existing)}» to front ({(ok ? "ok" : "Windows refused")})");
                            if (ok) return;
                        }
                    }
                }
                if (!token.IsCancellationRequested)
                    Logger.Info($"{what}: no new window within 15 s");
            }
            catch (OperationCanceledException)
            {
                Logger.Info($"{what}: cancelled (newer window launch started)");
            }
            catch (Exception ex)
            {
                Logger.Error($"{what}: bringing the new window to the front failed", ex);
            }
        });
    }

    /// <summary>Minimizes a window without activating another one (SW_SHOWMINNOACTIVE).</summary>
    public static void MinimizeWithoutFocus(IntPtr window)
    {
        if (window != IntPtr.Zero) ShowWindow(window, SW_SHOWMINNOACTIVE);
    }

    /// <summary>Un-minimizes a window without activating it (SW_SHOWNOACTIVATE); false if it was not minimized.</summary>
    public static bool UnminimizeWithoutFocus(IntPtr window)
    {
        if (window == IntPtr.Zero || !IsIconic(window)) return false;
        ShowWindow(window, SW_SHOWNOACTIVATE);
        return true;
    }

    const int SW_RESTORE = 9;
    const int SW_SHOWNOACTIVATE = 4;
    const int SW_SHOWMINNOACTIVE = 7;
    const byte VK_UNASSIGNED = 0xE8;
    const uint KEYEVENTF_KEYUP = 0x0002;
    const int ASFW_ANY = -1;
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);

    delegate bool EnumWindowsProc(IntPtr window, IntPtr lParam);

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr window);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint command);
    const uint GW_OWNER = 4;
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int count);
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TOOLWINDOW = 0x00000080;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out RECT rect);
    [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
}
