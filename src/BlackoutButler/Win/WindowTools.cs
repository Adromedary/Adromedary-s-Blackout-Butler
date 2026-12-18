using System.Diagnostics;
using System.Text;
using BlackoutButler.Core.Engine;
using static BlackoutButler.Win.Native;

namespace BlackoutButler.Win;

internal sealed record WindowInfo(IntPtr Handle, uint Pid, string ProcessName, string Title);

internal static class WindowTools
{
    public static string TitleOf(IntPtr h)
    {
        int n = GetWindowTextLength(h);
        if (n <= 0) return "";
        var sb = new StringBuilder(n + 1);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string ProcessNameOf(uint pid)
    {
        try { using var p = Process.GetProcessById((int)pid); return p.ProcessName; }
        catch { return ""; }
    }

    /// <summary>Visible, titled, top-level, non-tool windows ("real" app windows).</summary>
    public static List<WindowInfo> TopLevelWindows(bool includeHidden = false)
    {
        var list = new List<WindowInfo>();
        var names = new Dictionary<uint, string>();
        EnumWindows((h, _) =>
        {
            if (!includeHidden && !IsWindowVisible(h)) return true;
            if (GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;
            if ((GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            var title = TitleOf(h);
            if (!includeHidden && title.Length == 0) return true;
            GetWindowThreadProcessId(h, out var pid);
            if (!names.TryGetValue(pid, out var pn)) names[pid] = pn = ProcessNameOf(pid);
            list.Add(new WindowInfo(h, pid, pn, title));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static bool Matches(WindowInfo w, ActionDefinition a)
    {
        var names = a.ProcessNames;
        if (names.Length > 0 && !names.Any(n => string.Equals(n, w.ProcessName, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (a.WindowTitleContains.Length > 0 && w.Title.IndexOf(a.WindowTitleContains, StringComparison.OrdinalIgnoreCase) < 0)
            return false;
        return true;
    }

    /// <summary>Finds the target window for an action; with no process/title given it is the foreground window.</summary>
    public static WindowInfo? FindTarget(ActionDefinition a)
    {
        if (a.ProcessNames.Length == 0 && a.WindowTitleContains.Length == 0)
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return null;
            GetWindowThreadProcessId(fg, out var pid);
            // Never aim "foreground window" input at Blackout Butler itself.
            if (pid == (uint)Environment.ProcessId) return null;
            return new WindowInfo(fg, pid, ProcessNameOf(pid), TitleOf(fg));
        }
        var all = TopLevelWindows();
        var hits = all.Where(w => w.Pid != (uint)Environment.ProcessId && Matches(w, a)).ToList();
        if (hits.Count == 0)
        {
            // Minimised-to-tray apps keep hidden windows; try those last.
            hits = TopLevelWindows(includeHidden: true).Where(w => w.Title.Length > 0 && Matches(w, a)).ToList();
        }
        return hits.FirstOrDefault();
    }

    /// <summary>
    /// Brings a window to the foreground despite Windows' focus-stealing rules: restore it, attach
    /// to the current foreground thread's input queue, tap ALT, then SetForegroundWindow.
    /// </summary>
    public static bool ForceForeground(IntPtr h)
    {
        if (h == IntPtr.Zero || !IsWindow(h)) return false;
        if (GetForegroundWindow() == h) return true;
        if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
        else if (!IsWindowVisible(h)) ShowWindow(h, SW_SHOW);

        var fg = GetForegroundWindow();
        uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        uint me = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
        try
        {
            InputSim.TapAlt();
            SetForegroundWindow(h);
            BringWindowToTop(h);
        }
        finally
        {
            if (attached) AttachThreadInput(me, fgThread, false);
        }
        for (int i = 0; i < 10 && GetForegroundWindow() != h; i++) Thread.Sleep(30);
        return GetForegroundWindow() == h;
    }

    public static WindowInfo? WindowUnderCursor(out POINT screen)
    {
        GetCursorPos(out screen);
        var h = WindowFromPoint(screen);
        if (h == IntPtr.Zero) return null;
        var root = GetAncestor(h, GA_ROOT);
        if (root != IntPtr.Zero) h = root;
        GetWindowThreadProcessId(h, out var pid);
        return new WindowInfo(h, pid, ProcessNameOf(pid), TitleOf(h));
    }
}

internal static class InputSim
{
    static readonly HashSet<ushort> Extended = new()
    {
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0x6F, 0x90,
        0xAD, 0xAE, 0xAF, 0xB0, 0xB1, 0xB2, 0xB3,
    };

    static INPUT Key(ushort vk, bool up)
    {
        uint flags = up ? KEYEVENTF_KEYUP : 0;
        if (Extended.Contains(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, 0), dwFlags = flags } },
        };
    }

    static void Send(params INPUT[] inputs)
    {
        uint sent = SendInput((uint)inputs.Length, inputs, System.Runtime.InteropServices.Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
            throw new InvalidOperationException($"SendInput delivered {sent}/{inputs.Length} events (input blocked or secure desktop active).");
    }

    public static void TapAlt()
    {
        try { Send(Key(0x12, false), Key(0x12, true)); } catch { /* best effort */ }
    }

    public static void Chord(KeyCombo.Chord c)
    {
        var seq = new List<INPUT>();
        foreach (var m in c.Modifiers) seq.Add(Key(m, false));
        seq.Add(Key(c.Key, false));
        seq.Add(Key(c.Key, true));
        foreach (var m in c.Modifiers.Reverse()) seq.Add(Key(m, true));
        Send(seq.ToArray());
    }

    public static void Click(int x, int y, Core.Engine.MouseButtonKind button, bool dbl)
    {
        (uint down, uint up) = button switch
        {
            Core.Engine.MouseButtonKind.Right => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            Core.Engine.MouseButtonKind.Middle => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        };
        SetCursorPos(x, y);
        Thread.Sleep(40);
        INPUT M(uint f) => new() { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = f } } };
        Send(M(down), M(up));
        if (dbl) { Thread.Sleep(60); Send(M(down), M(up)); }
    }
}
