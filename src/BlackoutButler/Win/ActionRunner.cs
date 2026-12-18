using System.Diagnostics;
using System.Text;
using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Logging;
using static BlackoutButler.Win.Native;

namespace BlackoutButler.Win;

internal sealed record ActionResult(ActionDefinition Action, bool Ok, string Message);

/// <summary>Runs a list of pre-shutdown / restore actions in order. Every step is logged; failures never stop the list.</summary>
internal sealed class ActionRunner
{
    public event Action<int, int, ActionDefinition>? StepStarted;   // index, total, action

    public async Task<List<ActionResult>> RunAsync(IReadOnlyList<ActionDefinition> actions, string listName, CancellationToken ct)
    {
        var results = new List<ActionResult>();
        var enabled = actions.Where(a => a.Enabled).ToList();
        Log.Info($"Running {enabled.Count} {listName} action(s)");
        for (int i = 0; i < enabled.Count; i++)
        {
            if (ct.IsCancellationRequested) { Log.Info($"{listName} actions cancelled"); break; }
            var a = enabled[i];
            StepStarted?.Invoke(i, enabled.Count, a);
            ActionResult r;
            try
            {
                if (a.DelayBeforeMs > 0) await Task.Delay(a.DelayBeforeMs, ct);
                r = await Task.Run(() => RunOne(a, ct), ct);
            }
            catch (OperationCanceledException) { Log.Info($"{listName} actions cancelled"); break; }
            catch (Exception ex) { r = new ActionResult(a, false, ex.Message); }
            results.Add(r);
            if (r.Ok) Log.Info($"  ✓ {a.Describe()} — {r.Message}");
            else Log.Warn($"  ✗ {a.Describe()} — {r.Message}");
        }
        return results;
    }

    public static ActionResult RunOne(ActionDefinition a, CancellationToken ct)
    {
        if (a.OnlyIfNames.Length > 0 && !a.OnlyIfNames.Any(n => Process.GetProcessesByName(n).Length > 0))
            return new ActionResult(a, true, $"skipped — {a.OnlyIfRunning} is not running");
        return RunCore(a, ct);
    }

    static ActionResult RunCore(ActionDefinition a, CancellationToken ct) => a.Type switch
    {
        ActionType.CloseApp => CloseApp(a, ct),
        ActionType.KillProcess => Kill(a),
        ActionType.RunProgram => Run(a, ct),
        ActionType.SendKeys => Keys(a),
        ActionType.Click => Click(a),
        ActionType.Wait => Wait(a, ct),
        ActionType.WaitForExit => WaitForExit(a, ct),
        _ => new ActionResult(a, false, "Unknown action type"),
    };

    // ------------------------------------------------------------------ helpers
    static List<Process> Procs(ActionDefinition a)
    {
        var list = new List<Process>();
        foreach (var n in a.ProcessNames) list.AddRange(Process.GetProcessesByName(n));
        if (a.WindowTitleContains.Length > 0)
        {
            var pids = WindowTools.TopLevelWindows(true).Where(w => WindowTools.Matches(w, a)).Select(w => (int)w.Pid).ToHashSet();
            if (a.ProcessNames.Length == 0)
                foreach (var pid in pids) { try { list.Add(Process.GetProcessById(pid)); } catch { } }
            else list = list.Where(p => pids.Contains(p.Id)).ToList();
        }
        return list;
    }

    static bool AllExited(List<Process> ps)
    {
        foreach (var p in ps) { try { if (!p.HasExited) return false; } catch { } }
        return true;
    }

    static bool WaitAll(List<Process> ps, int seconds, CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (AllExited(ps)) return true;
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(250);
        }
        return AllExited(ps);
    }

    static int KillAll(List<Process> ps)
    {
        int n = 0;
        foreach (var p in ps)
        {
            try { if (!p.HasExited) { p.Kill(); n++; } } catch (Exception ex) { Log.Warn($"Kill {p.ProcessName} ({p.Id}) failed: {ex.Message}"); }
        }
        return n;
    }

    // ------------------------------------------------------------------ actions
    static ActionResult CloseApp(ActionDefinition a, CancellationToken ct)
    {
        var ps = Procs(a);
        if (ps.Count == 0) return new(a, true, "not running");
        var pids = ps.Select(p => (uint)p.Id).ToHashSet();
        int posted = 0;
        foreach (var w in WindowTools.TopLevelWindows(includeHidden: true).Where(w => pids.Contains(w.Pid)))
            if (PostMessage(w.Handle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) posted++;
        int half = Math.Max(1, a.TimeoutSeconds / 2);
        if (WaitAll(ps, half, ct)) return new(a, true, $"closed gracefully ({posted} window(s) asked)");
        // Apps that hide to the tray on close (XDM) still save and quit on "session ending".
        AppSweeper.AskToEnd(AppSweeper.FindTargets(ps.Select(p => p.Id)));
        if (WaitAll(ps, Math.Max(1, a.TimeoutSeconds - half), ct)) return new(a, true, "closed after the session-ending signal");
        if (!a.KillAfterTimeout) return new(a, false, $"still running after {a.TimeoutSeconds}s");
        int k = KillAll(ps);
        return new(a, true, $"did not close in {a.TimeoutSeconds}s — killed {k} process(es) (it had been told to save first)");
    }

    static ActionResult Kill(ActionDefinition a)
    {
        var ps = Procs(a);
        if (ps.Count == 0) return new(a, true, "not running");
        int k = KillAll(ps);
        return new(a, true, $"killed {k} process(es)");
    }

    static ActionResult WaitForExit(ActionDefinition a, CancellationToken ct)
    {
        var ps = Procs(a);
        if (ps.Count == 0) return new(a, true, "not running");
        if (WaitAll(ps, a.TimeoutSeconds, ct)) return new(a, true, "exited");
        if (!a.KillAfterTimeout) return new(a, false, $"still running after {a.TimeoutSeconds}s");
        int k = KillAll(ps);
        return new(a, true, $"still running after {a.TimeoutSeconds}s — killed {k} process(es)");
    }

    static ActionResult Run(ActionDefinition a, CancellationToken ct)
    {
        var path = Environment.ExpandEnvironmentVariables(a.Path.Trim().Trim('"'));
        var args = Environment.ExpandEnvironmentVariables(a.Arguments);
        if (path.Length == 0) return new(a, false, "no program set");

        // Launch as the normal desktop user, so tools like "steam -shutdown" talk to the user's
        // (non-elevated) Steam instead of starting a second, elevated copy.
        if (UserLauncher.TryStartAsDesktopUser(path, args, a.Hidden, out var handle, out var why))
        {
            try
            {
                if (!a.WaitForProgram) return new(a, true, "started (as desktop user)");
                var until = DateTime.UtcNow.AddSeconds(a.TimeoutSeconds);
                while (DateTime.UtcNow < until)
                {
                    if (WaitForSingleObject(handle, 250) == 0)
                    {
                        GetExitCodeProcess(handle, out var code);
                        return new(a, true, $"finished, exit code {code}");
                    }
                    ct.ThrowIfCancellationRequested();
                }
                return new(a, true, $"still running after {a.TimeoutSeconds}s — continuing");
            }
            finally { CloseHandle(handle); }
        }

        Log.Warn($"Could not start as desktop user ({why}); starting normally");
        var psi = new ProcessStartInfo(path, args)
        {
            UseShellExecute = true,
            WindowStyle = a.Hidden ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
            WorkingDirectory = SafeDir(path),
        };
        using var p = Process.Start(psi);
        if (p == null) return new(a, true, "handed to shell");
        if (!a.WaitForProgram) return new(a, true, "started");
        if (WaitAll(new List<Process> { p }, a.TimeoutSeconds, ct))
            return new(a, true, $"finished, exit code {SafeExit(p)}");
        return new(a, true, $"still running after {a.TimeoutSeconds}s — continuing");
    }

    static string SafeDir(string path)
    {
        try { var d = Path.GetDirectoryName(path); return string.IsNullOrEmpty(d) ? Environment.CurrentDirectory : d; }
        catch { return Environment.CurrentDirectory; }
    }

    static string SafeExit(Process p) { try { return p.ExitCode.ToString(); } catch { return "?"; } }

    static ActionResult Keys(ActionDefinition a)
    {
        if (!KeyCombo.TryParse(a.Keys, out var chords, out var err)) return new(a, false, err ?? "bad keys");
        var w = WindowTools.FindTarget(a);
        if (w == null) return new(a, true, "target window not found — skipped");
        if (!WindowTools.ForceForeground(w.Handle))
            Log.Warn($"Could not bring \"{w.Title}\" to the front; sending keys anyway");
        Thread.Sleep(150);
        foreach (var c in chords)
        {
            InputSim.Chord(c);
            Thread.Sleep(120);
        }
        return new(a, true, $"sent to {w.ProcessName} \"{Trim(w.Title)}\"");
    }

    static ActionResult Click(ActionDefinition a)
    {
        GetCursorPos(out var saved);
        int x = a.X, y = a.Y;
        string where = "screen";
        if (a.RelativeToWindow)
        {
            var w = WindowTools.FindTarget(a);
            if (w == null) return new(a, true, "target window not found — skipped");
            WindowTools.ForceForeground(w.Handle);
            Thread.Sleep(150);
            var p = new POINT(a.X, a.Y);
            ClientToScreen(w.Handle, ref p);
            (x, y) = (p.X, p.Y);
            where = $"{w.ProcessName} \"{Trim(w.Title)}\"";
        }
        InputSim.Click(x, y, a.Button, a.DoubleClick);
        Thread.Sleep(80);
        SetCursorPos(saved.X, saved.Y);
        return new(a, true, $"clicked at screen {x},{y} in {where}");
    }

    static ActionResult Wait(ActionDefinition a, CancellationToken ct)
    {
        ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(a.WaitSeconds));
        ct.ThrowIfCancellationRequested();
        return new(a, true, "done");
    }

    static string Trim(string s) => s.Length > 40 ? s[..40] + "…" : s;
}

/// <summary>
/// Starts a program with the token of the desktop shell (explorer.exe), i.e. as the logged-in user
/// without admin rights, even though Blackout Butler itself runs elevated.
/// </summary>
internal static class UserLauncher
{
    public static bool TryStartAsDesktopUser(string path, string args, bool hidden, out IntPtr process, out string why)
    {
        process = IntPtr.Zero;
        why = "";
        IntPtr shellProc = IntPtr.Zero, shellToken = IntPtr.Zero, dup = IntPtr.Zero;
        try
        {
            if (!Environment.IsPrivilegedProcess) { why = "not elevated"; return false; }
            var shell = GetShellWindow();
            if (shell == IntPtr.Zero) { why = "no shell window"; return false; }
            GetWindowThreadProcessId(shell, out var pid);
            shellProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (shellProc == IntPtr.Zero) { why = "OpenProcess failed"; return false; }
            if (!OpenProcessToken(shellProc, TOKEN_DUPLICATE, out shellToken)) { why = "OpenProcessToken failed"; return false; }
            const uint access = TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID;
            if (!DuplicateTokenEx(shellToken, access, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out dup)) { why = "DuplicateTokenEx failed"; return false; }

            var si = new STARTUPINFO { cb = System.Runtime.InteropServices.Marshal.SizeOf<STARTUPINFO>() };
            if (hidden) { si.dwFlags = (int)STARTF_USESHOWWINDOW; si.wShowWindow = 0; }
            var cmd = new StringBuilder($"\"{path}\" {args}".TrimEnd());
            string? cwd = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(cwd) || !Directory.Exists(cwd)) cwd = null;
            if (!CreateProcessWithTokenW(dup, 0, null, cmd, CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero, cwd, ref si, out var pi))
            {
                why = $"CreateProcessWithTokenW error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}";
                return false;
            }
            CloseHandle(pi.hThread);
            process = pi.hProcess;
            return true;
        }
        catch (Exception ex) { why = ex.Message; return false; }
        finally
        {
            if (dup != IntPtr.Zero) CloseHandle(dup);
            if (shellToken != IntPtr.Zero) CloseHandle(shellToken);
            if (shellProc != IntPtr.Zero) CloseHandle(shellProc);
        }
    }
}
