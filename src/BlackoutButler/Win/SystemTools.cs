using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Logging;
using Microsoft.Win32;
using static BlackoutButler.Win.Native;

namespace BlackoutButler.Win;

internal static class ShutdownManager
{
    public static bool EnableShutdownPrivilege()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var tok)) return false;
        try
        {
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out var luid)) return false;
            var tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            return AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero)
                   && Marshal.GetLastWin32Error() == 0;
        }
        finally { CloseHandle(tok); }
    }

    public static bool HibernateAvailable()
    {
        var buf = Marshal.AllocHGlobal(256);
        try
        {
            for (int i = 0; i < 256; i++) Marshal.WriteByte(buf, i, 0);
            if (!GetPwrCapabilities(buf)) return false;
            bool s4 = Marshal.ReadByte(buf, 6) != 0;       // SystemS4
            bool file = Marshal.ReadByte(buf, 8) != 0;     // HiberFilePresent
            return s4 && file;
        }
        catch { return false; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>
    /// Hibernate: returns true after the PC wakes up again. If hibernation fails, falls through to shutdown.
    /// Shutdown: forced power-off that no application can veto; if Windows is somehow still running
    /// after <paramref name="escalationSeconds"/>, a kernel-level power-off follows. Does not return.
    /// </summary>
    public static bool Execute(ShutdownMode mode, int escalationSeconds)
    {
        bool priv = EnableShutdownPrivilege();
        Log.Info($"Shutdown privilege enabled: {priv}");

        if (mode == ShutdownMode.Hibernate)
        {
            Log.Info("Hibernating (forced)…");
            if (SetSuspendState(true, true, false))
            {
                Log.Info("Resumed from hibernation");
                return true;
            }
            Log.Warn($"Hibernate failed (error {Marshal.GetLastWin32Error()}); shutting down instead");
        }

        Log.Info("Forced power-off via ExitWindowsEx(POWEROFF|FORCE)");
        bool ok = ExitWindowsEx(EWX_SHUTDOWN | EWX_POWEROFF | EWX_FORCE, SHTDN_REASON_MAJOR_POWER | SHTDN_REASON_MINOR_ENVIRONMENT);
        if (!ok)
        {
            Log.Warn($"ExitWindowsEx failed (error {Marshal.GetLastWin32Error()}); using shutdown.exe /s /f /t 0");
            try
            {
                Process.Start(new ProcessStartInfo("shutdown.exe", "/s /f /t 0 /d u:6:12") { UseShellExecute = false, CreateNoWindow = true });
            }
            catch (Exception ex) { Log.Error("shutdown.exe failed", ex); }
        }

        var t = new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(escalationSeconds));
            Log.Warn($"Windows still running {escalationSeconds}s after shutdown — kernel power-off (NtShutdownSystem)");
            EnableShutdownPrivilege();
            int status = NtShutdownSystem(ShutdownPowerOff);
            Log.Error($"NtShutdownSystem returned 0x{status:X8}");
        }) { IsBackground = false, Name = "Shutdown escalation" };
        t.Start();
        return false;
    }
}

internal static class StartupTask
{
    public const string TaskName = "Blackout Butler";

    static (int code, string output) Schtasks(string args)
    {
        var psi = new ProcessStartInfo("schtasks.exe", args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(15000);
        return (p.ExitCode, o);
    }

    /// <summary>Returns the command the task runs, or null if no task exists.</summary>
    public static string? InstalledCommand()
    {
        try
        {
            var (code, xml) = Schtasks($"/query /tn \"{TaskName}\" /xml");
            if (code != 0) return null;
            var m = Regex.Match(xml, @"<Command>(.*?)</Command>", RegexOptions.Singleline);
            return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim('"') : "";
        }
        catch { return null; }
    }

    public static bool IsInstalledFor(string exe) =>
        string.Equals(InstalledCommand(), exe, StringComparison.OrdinalIgnoreCase);

    public static (bool ok, string message) Install(string exe)
    {
        string user = Environment.UserDomainName + "\\" + Environment.UserName;
        string esc(string s) => System.Security.SecurityElement.Escape(s)!;
        var xml = $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Author>Adromedary</Author>
    <Description>Blackout Butler — UPS monitor and safe shutdown. Starts with admin rights at logon.</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{esc(user)}</UserId>
      <Delay>PT3S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{esc(user)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>4</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>"{esc(exe)}"</Command>
      <Arguments>--tray</Arguments>
      <WorkingDirectory>{esc(Path.GetDirectoryName(exe)!)}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
""";
        var tmp = Path.Combine(Path.GetTempPath(), "BlackoutButler-task.xml");
        File.WriteAllText(tmp, xml, Encoding.Unicode);
        try
        {
            var (code, output) = Schtasks($"/create /tn \"{TaskName}\" /xml \"{tmp}\" /f");
            Log.Info($"Startup task install: exit {code} {output.Trim()}");
            return (code == 0, output.Trim());
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    public static (bool ok, string message) Remove()
    {
        var (code, output) = Schtasks($"/delete /tn \"{TaskName}\" /f");
        Log.Info($"Startup task removal: exit {code} {output.Trim()}");
        return (code == 0, output.Trim());
    }
}

internal sealed record ServiceInfo(string Name, string DisplayName, ServiceControllerStatus Status, ServiceStartMode StartMode);

internal static class ServiceTools
{
    static readonly Regex UpsLike = new(@"(^|[^a-z])ups|ups(mon|ilon)|viewpower|powermaster|winpower", RegexOptions.IgnoreCase);

    /// <summary>Other UPS software services that may hold the COM port (e.g. SVC's "upsMonitor").</summary>
    public static List<ServiceInfo> FindUpsServices()
    {
        var list = new List<ServiceInfo>();
        try
        {
            foreach (var s in ServiceController.GetServices())
            {
                using (s)
                {
                    if (!UpsLike.IsMatch(s.ServiceName) && !UpsLike.IsMatch(s.DisplayName)) continue;
                    try { list.Add(new ServiceInfo(s.ServiceName, s.DisplayName, s.Status, s.StartType)); } catch { }
                }
            }
        }
        catch (Exception ex) { Log.Warn("Service scan failed: " + ex.Message); }
        return list;
    }

    static (int, string) Sc(string args)
    {
        var psi = new ProcessStartInfo("sc.exe", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit(15000);
        return (p.ExitCode, o.Trim());
    }

    public static string StopAndDisable(string name)
    {
        var sb = new StringBuilder();
        try
        {
            using var sc = new ServiceController(name);
            if (sc.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
            }
            sb.Append("stopped");
        }
        catch (Exception ex) { sb.Append("stop failed: " + ex.Message); }
        var (code, _) = Sc($"config \"{name}\" start= disabled");
        sb.Append(code == 0 ? ", disabled" : $", disable failed (sc exit {code})");
        Log.Info($"Service {name}: {sb}");
        return sb.ToString();
    }

    public static string EnableAndStart(string name)
    {
        var (code, _) = Sc($"config \"{name}\" start= auto");
        var msg = code == 0 ? "set to automatic" : $"config failed (sc exit {code})";
        try
        {
            using var sc = new ServiceController(name);
            if (sc.Status == ServiceControllerStatus.Stopped) { sc.Start(); sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20)); }
            msg += ", started";
        }
        catch (Exception ex) { msg += ", start failed: " + ex.Message; }
        Log.Info($"Service {name}: {msg}");
        return msg;
    }
}

internal sealed record PortInfo(string Name, string Device, bool IsBluetooth)
{
    public override string ToString() => IsBluetooth ? $"{Name}  (Bluetooth)" : $"{Name}  ({Device})";
}

internal static class PortCatalog
{
    /// <summary>Serial ports from HKLM\HARDWARE\DEVICEMAP\SERIALCOMM, Bluetooth ones flagged.</summary>
    public static List<PortInfo> List()
    {
        var list = new List<PortInfo>();
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (k != null)
                foreach (var v in k.GetValueNames())
                    if (k.GetValue(v) is string port)
                        list.Add(new PortInfo(port, v.Replace(@"\Device\", ""), v.Contains("Bth", StringComparison.OrdinalIgnoreCase)));
        }
        catch { }
        foreach (var p in System.IO.Ports.SerialPort.GetPortNames())
            if (!list.Any(x => x.Name.Equals(p, StringComparison.OrdinalIgnoreCase)))
                list.Add(new PortInfo(p, "?", false));
        return list.OrderBy(p => p.Name.Length).ThenBy(p => p.Name).ToList();
    }

    /// <summary>Candidates for auto-detect: no Bluetooth ports (opening them can hang for many seconds).</summary>
    public static IReadOnlyList<string> AutoCandidates() =>
        List().Where(p => !p.IsBluetooth)
              .OrderByDescending(p => p.Device.Contains("USB", StringComparison.OrdinalIgnoreCase) || p.Device.Contains("VCP", StringComparison.OrdinalIgnoreCase))
              .Select(p => p.Name).ToList();
}

internal static class SteamLocator
{
    public static string Find()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (k?.GetValue("SteamExe") is string exe && File.Exists(exe.Replace('/', '\\'))) return exe.Replace('/', '\\');
            if (k?.GetValue("SteamPath") is string dir)
            {
                var p = Path.Combine(dir.Replace('/', '\\'), "steam.exe");
                if (File.Exists(p)) return p;
            }
        }
        catch { }
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
        {
            var p = Path.Combine(root, "Steam", "steam.exe");
            if (File.Exists(p)) return p;
        }
        return @"C:\Program Files (x86)\Steam\steam.exe";
    }
}
