using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Logging;
using Microsoft.Win32;

namespace BlackoutButler.Win;

/// <summary>
/// Does what Windows does at shutdown — tells every app the session is ending so it can save — but
/// on our schedule, then ends whatever is still running. After this, nothing is left to show the
/// "these apps are preventing shutdown" screen.
/// </summary>
internal static class AppSweeper
{
    const uint WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016;
    const uint SMTO_ABORTIFHUNG = 0x2;
    static readonly IntPtr ENDSESSION_CRITICAL = new(0x40000000);

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsProcessCritical(IntPtr hProcess, out bool critical);

    /// <summary>Windows, shell and security processes that must never be asked to quit or be killed.</summary>
    static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "idle", "system", "registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsaiso", "svchost",
        "fontdrvhost", "dwm", "sihost", "ctfmon", "taskhostw", "explorer", "shellexperiencehost", "startmenuexperiencehost",
        "searchhost", "searchapp", "searchui", "textinputhost", "lockapp", "logonui", "userinit", "securityhealthsystray",
        "securityhealthservice", "smartscreen", "applicationframehost", "runtimebroker", "dllhost", "conhost", "audiodg",
        "spoolsv", "msmpeng", "nissrv", "mpdefendercoreservice", "wudfhost", "dashost", "sgrmbroker", "widgets",
        "widgetservice", "useroobebroker", "systemsettingsbroker", "shellhost", "blackoutbutler",
    };

    public sealed record Target(int Pid, string Name, List<IntPtr> Windows);

    /// <summary>User apps in this session that own at least one top-level window.</summary>
    public static List<Target> FindTargets(IEnumerable<int>? onlyPids = null)
    {
        int session = Process.GetCurrentProcess().SessionId;
        int me = Environment.ProcessId;
        var filter = onlyPids?.ToHashSet();
        var byPid = new Dictionary<int, Target>();
        foreach (var w in WindowTools.TopLevelWindows(includeHidden: true))
        {
            int pid = (int)w.Pid;
            if (pid == me || pid <= 4 || (filter != null && !filter.Contains(pid))) continue;
            if (!byPid.TryGetValue(pid, out var t))
            {
                if (Protected.Contains(w.ProcessName) || w.ProcessName.Length == 0) continue;
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (p.SessionId != session) continue;
                    try { if (IsProcessCritical(p.Handle, out bool crit) && crit) continue; } catch { /* no access → not ours to judge; still a candidate */ }
                }
                catch { continue; }
                byPid[pid] = t = new Target(pid, w.ProcessName, new List<IntPtr>());
            }
            t.Windows.Add(w.Handle);
        }
        return byPid.Values.ToList();
    }

    /// <summary>Sends the "session is ending" pair plus WM_CLOSE to each target's windows, in parallel.</summary>
    public static void AskToEnd(IEnumerable<Target> targets)
    {
        Parallel.ForEach(targets, new ParallelOptions { MaxDegreeOfParallelism = 8 }, t =>
        {
            foreach (var h in t.Windows)
            {
                try
                {
                    SendMessageTimeout(h, WM_QUERYENDSESSION, IntPtr.Zero, ENDSESSION_CRITICAL, SMTO_ABORTIFHUNG, 800, out _);
                    SendMessageTimeout(h, WM_ENDSESSION, new IntPtr(1), ENDSESSION_CRITICAL, SMTO_ABORTIFHUNG, 1500, out _);
                    Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                }
                catch { }
            }
        });
    }

    static bool Alive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch { return false; }
    }

    /// <summary>Full sweep. Returns how many apps exited by themselves and how many had to be ended.</summary>
    public static (int closed, int killed, List<string> killedNames) Run(int seconds)
    {
        var targets = FindTargets();
        Log.Info($"Closing remaining apps ({targets.Count}): {string.Join(", ", targets.Select(t => t.Name).Distinct())}");
        if (targets.Count == 0) return (0, 0, new());
        AskToEnd(targets);
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until && targets.Any(t => Alive(t.Pid))) Thread.Sleep(250);

        var left = targets.Where(t => Alive(t.Pid)).ToList();
        var names = new List<string>();
        foreach (var t in left)
        {
            try
            {
                using var p = Process.GetProcessById(t.Pid);
                p.Kill();
                names.Add(t.Name);
            }
            catch (Exception ex) { Log.Warn($"Could not end {t.Name} ({t.Pid}): {ex.Message}"); }
        }
        int closed = targets.Count - left.Count;
        Log.Info($"Apps: {closed} closed themselves, {names.Count} ended" + (names.Count > 0 ? $" ({string.Join(", ", names.Distinct())})" : ""));
        return (closed, names.Count, names);
    }
}

/// <summary>The Windows-wide "don't wait for apps at shutdown" switches.</summary>
internal static class WindowsShutdownTweaks
{
    const string Key = @"Control Panel\Desktop";

    public static bool IsAutoEndTasksOn()
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(Key); return (k?.GetValue("AutoEndTasks") as string) == "1"; }
        catch { return false; }
    }

    public static void Apply(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key, true);
            if (on)
            {
                k.SetValue("AutoEndTasks", "1", RegistryValueKind.String);
                k.SetValue("WaitToKillAppTimeout", "5000", RegistryValueKind.String);
                k.SetValue("HungAppTimeout", "3000", RegistryValueKind.String);
            }
            else
            {
                k.SetValue("AutoEndTasks", "0", RegistryValueKind.String);
                k.DeleteValue("WaitToKillAppTimeout", false);
                k.DeleteValue("HungAppTimeout", false);
            }
            Log.Info($"Windows AutoEndTasks {(on ? "enabled" : "disabled")} (takes effect from the next sign-in)");
        }
        catch (Exception ex) { Log.Error("Could not change AutoEndTasks", ex); }
    }
}

internal static class PowerEventLog
{
    /// <summary>Shutdown/boot events of the last 30 days from the System log, or null if unreadable.</summary>
    public static List<PowerEvent>? Read()
    {
        try
        {
            const long ms = 30L * 24 * 3600 * 1000;
            var q = new EventLogQuery("System", PathType.LogName,
                $"*[System[(EventID=12 or EventID=13 or EventID=41 or EventID=6008 or EventID=1074) and TimeCreated[timediff(@SystemTime) <= {ms}]]]")
            { ReverseDirection = true };
            var list = new List<PowerEvent>();
            using var reader = new EventLogReader(q);
            for (int n = 0; n < 600; n++)
            {
                using var r = reader.ReadEvent();
                if (r == null) break;
                string detail = "";
                if (r.Id == 1074) { try { detail = r.Properties.Count > 0 ? r.Properties[0].Value?.ToString() ?? "" : ""; } catch { } }
                list.Add(new PowerEvent(r.Id, r.ProviderName ?? "", (r.TimeCreated ?? DateTime.Now).ToUniversalTime(), detail));
            }
            return list;
        }
        catch (Exception ex)
        {
            Log.Warn("Could not read the System event log: " + ex.Message);
            return null;
        }
    }

    /// <summary>Start of this Windows session: latest Kernel-General 12, else uptime.</summary>
    public static DateTime BootUtc(IReadOnlyList<PowerEvent>? events)
    {
        var e12 = events?.Where(e => e.Id == 12 && e.Provider == ShutdownReportBuilder.KernelGeneral)
                         .OrderByDescending(e => e.TimeUtc).FirstOrDefault();
        return e12?.TimeUtc ?? DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
    }
}
