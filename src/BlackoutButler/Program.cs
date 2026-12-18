using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using BlackoutButler.App;
using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Logging;
using BlackoutButler.Core.Ups;
using BlackoutButler.UI;
using BlackoutButler.Win;

namespace BlackoutButler;

internal static class Program
{
    const string MutexName = @"Local\BlackoutButler.SingleInstance";
    const string ShowEventName = @"Local\BlackoutButler.Show";
    const string ExitEventName = @"Local\BlackoutButler.Exit";

    [STAThread]
    static int Main(string[] args)
    {
        bool Has(string a) => args.Contains(a, StringComparer.OrdinalIgnoreCase);

        // ---- one-shot commands used by the installer / for diagnostics
        int st = Array.FindIndex(args, a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase));
        if (st >= 0) return SelfTest(st + 1 < args.Length ? args[st + 1] : Path.Combine(AppPaths.DataDir, "selftest.txt"));
        if (Has("--exit")) return SignalExit();
        if (Has("--install-task")) { Log.Init(AppPaths.LogDir); return StartupTask.Install(AppPaths.ExePath).ok ? 0 : 1; }
        if (Has("--uninstall-cleanup")) return UninstallCleanup();

        // ---- normal start: elevate once (a declined UAC prompt still runs, with fewer features)
        if (!Environment.IsPrivilegedProcess && !Has("--no-elevate"))
        {
            try
            {
                Process.Start(new ProcessStartInfo(AppPaths.ExePath, string.Join(" ", args.Append("--no-elevate"))) { UseShellExecute = true, Verb = "runas" });
                return 0;
            }
            catch (Win32Exception) { }
        }

        using var mutex = new Mutex(true, MutexName, out bool first);
        if (!first)
        {
            try { using var ev = EventWaitHandle.OpenExisting(ShowEventName); ev.Set(); } catch { }
            return 0;
        }
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        using var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);

        Log.Init(AppPaths.LogDir);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error("UI exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Fatal exception", e.ExceptionObject as Exception);
        ApplicationConfiguration.Initialize();
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        MainWindow.DevTools = Has("--devtools");

        var controller = new Controller(startHidden: Has("--tray"));
        var ui = SynchronizationContext.Current!;
        new Thread(() =>
        {
            var handles = new WaitHandle[] { showEvent, exitEvent };
            while (true)
            {
                int which = WaitHandle.WaitAny(handles);
                if (which == 0) ui.Post(_ => controller.ShowMain(), null);
                else { ui.Post(_ => { Log.Info("Asked to exit (installer/update)"); controller.ExitApp(confirm: false); }, null); return; }
            }
        }) { IsBackground = true, Name = "Instance signals" }.Start();

        Application.Run(controller);
        GC.KeepAlive(mutex);
        return 0;
    }

    /// <summary>Asks a running instance to exit and waits until it has (used by the installer before replacing files).</summary>
    static int SignalExit()
    {
        try { using var ev = EventWaitHandle.OpenExisting(ExitEventName); ev.Set(); }
        catch (WaitHandleCannotBeOpenedException) { return 0; }
        for (int i = 0; i < 50; i++)
        {
            if (!Mutex.TryOpenExisting(MutexName, out var m)) return 0;
            m.Dispose();
            Thread.Sleep(200);
        }
        return 1;
    }

    static int UninstallCleanup()
    {
        Log.Init(AppPaths.LogDir);
        SignalExit();
        StartupTask.Remove();
        var s = SettingsStore.Load(AppPaths.SettingsFile, out _);
        if (s.Protection.AutoEndTasksEverywhere) WindowsShutdownTweaks.Apply(false);
        Log.Info("Uninstall cleanup done");
        return 0;
    }

    /// <summary>Headless diagnostics: talks to the UPS read-only and writes a report. Changes nothing.</summary>
    static int SelfTest(string reportPath)
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        int problems = 0;
        W($"Blackout Butler {Controller.Version} self-test  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        W($"Elevated: {Environment.IsPrivilegedProcess}  ·  {Environment.OSVersion}  ·  {AppPaths.ExePath}");
        W("");
        W("Serial ports:");
        foreach (var p in PortCatalog.List()) W($"  {p}");
        W("USB HID devices (keyboards/mice/consumer controls hidden):");
        try
        {
            foreach (var d in Hid.Enumerate().Where(d => !Hid.IsHumanInput(d)))
                W($"  {d.VidPid}  page 0x{d.UsagePage:X4}/0x{d.Usage:X4}  {d.Manufacturer} {d.Product}" +
                  (Hid.IsPowerDevice(d) ? "  ← standard USB UPS" : MegatecHidDriver.IsKnown(d.VendorId, d.ProductId) ? "  ← Megatec-over-USB candidate" : ""));
        }
        catch (Exception ex) { W("  (failed: " + ex.Message + ")"); }
        var wp = WindowsPower.Read();
        W($"Windows power status: AC {(wp?.AcOnline switch { true => "online", false => "OFFLINE", _ => "unknown" })}, battery present {wp?.BatteryPresent}, {wp?.Percent}%");
        W("");
        W("UPS-related services:");
        var svcs = ServiceTools.FindUpsServices();
        if (svcs.Count == 0) W("  (none)");
        foreach (var s in svcs) W($"  {s.Name} — {s.DisplayName} — {s.Status} — {s.StartMode}");
        W("");
        W($"Startup task: {StartupTask.InstalledCommand() ?? "(not installed)"}");
        W($"Hibernate available: {ShutdownManager.HibernateAvailable()}  ·  Windows AutoEndTasks: {WindowsShutdownTweaks.IsAutoEndTasksOn()}");
        var settings = SettingsStore.Load(AppPaths.SettingsFile, out var prob);
        if (prob != null) { W("  " + prob); problems++; }
        W($"Settings: {AppPaths.SettingsFile} — grace {settings.Protection.GraceSeconds}s, countdown {settings.Protection.CountdownSeconds}s, " +
          $"low battery {settings.Protection.CriticalPercent}%, mode {settings.Protection.Mode}, test mode {settings.Protection.DryRun}, connection {settings.Connection.Mode} (last: {settings.Connection.LastDriver} {settings.Connection.LastTarget})");
        foreach (var a in settings.PreShutdownActions) W($"  {(a.Enabled ? "[x]" : "[ ]")} {a.Describe()}");
        var pev = PowerEventLog.Read();
        var boot = PowerEventLog.BootUtc(pev);
        var rep = ShutdownReportBuilder.Build(pev, boot, ShutdownMarker.Load(AppPaths.MarkerFile) ?? ShutdownMarker.Load(AppPaths.MarkerFile + ".reported"));
        W($"Last shutdown: {rep.Kind} — {rep.Title}");
        W("");

        W("UPS detection (read-only, up to 20 s):");
        var events = new List<string>();
        int samples = 0;
        using (var mon = new UpsMonitor(settings.Connection, new WinCatalog()))
        {
            mon.Event += e =>
            {
                lock (events)
                {
                    if (e is SampleEvent s)
                    {
                        if (samples++ < 3) events.Add($"  reading: onBattery={s.Status.OnBattery} in={s.Status.InputVoltage} out={s.Status.OutputVoltage} load={s.Status.LoadPercent} batt={s.Status.BatteryVoltage} charge={s.Status.ChargePercent} raw=[{s.Status.Raw}]");
                    }
                    else events.Add("  " + e);
                }
            };
            mon.Start();
            for (int i = 0; i < 40 && samples < 3; i++) Thread.Sleep(500);
        }
        lock (events) foreach (var e in events) W(e);
        if (samples == 0) { W("  !! no readings from any UPS"); problems++; }
        W("");
        W(problems == 0 ? "RESULT: OK" : $"RESULT: {problems} problem(s)");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        File.WriteAllText(reportPath, sb.ToString(), Encoding.UTF8);
        return problems == 0 ? 0 : 1;
    }
}
