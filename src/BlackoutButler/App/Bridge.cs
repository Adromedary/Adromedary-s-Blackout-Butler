using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Logging;
using BlackoutButler.Core.Protocol;
using BlackoutButler.Core.Ups;
using BlackoutButler.UI;
using BlackoutButler.Win;
using PowerState = BlackoutButler.Core.Engine.PowerState;

namespace BlackoutButler.App;

/// <summary>
/// The contract between the HTML interface and the app: a JSON "state" pushed to the page every second,
/// and named commands coming back. Runs on the UI thread.
/// </summary>
internal sealed class Bridge(Controller c, MainWindow window)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    // ================================================================== state
    public object BuildState()
    {
        var s = c.Settings;
        var r = c.SimulationActive ? c.Engine.Last : c.LastReal;
        var info = c.Info;
        var history = c.History.Load(200);
        return new
        {
            version = Controller.Version,
            elevated = c.Elevated,
            firstRun = s.WelcomeVersion < Controller.CurrentWelcome,
            status = Status(),
            ups = new
            {
                connected = info != null,
                name = info?.DisplayName,
                protocol = info?.Protocol,
                target = info?.Target,
                firmware = info?.Firmware,
                ratedVA = info?.RatedVA,
                ratedV = info?.RatedVoltage,
                ratedA = info?.RatedCurrent,
                batteryNominal = info?.BatteryNominalVoltage,
                cells = info?.Cells,
                caps = new
                {
                    voltages = Has(UpsCaps.Voltages), load = Has(UpsCaps.Load), batteryVoltage = Has(UpsCaps.BatteryVoltage),
                    charge = Has(UpsCaps.Charge), runtime = Has(UpsCaps.Runtime), temperature = Has(UpsCaps.Temperature),
                    beeper = Has(UpsCaps.Beeper), selfTest = Has(UpsCaps.SelfTest), upsOff = Has(UpsCaps.UpsOff),
                },
                problem = info == null ? c.LinkProblem : null,
                busyPort = c.BusyPort,
                scanning = info == null ? c.Scanning : null,
            },
            reading = r == null || (info == null && !c.SimulationActive) ? null : Reading(r, info),
            battery = new { longest = Longest(history) },
            plan = Plan(s, r),
            chart = c.Chart.Select(p => new { t = new DateTimeOffset(p.Time).ToUnixTimeMilliseconds(), @in = p.InputV, pct = p.Percent, load = p.Load, batt = p.OnBattery }),
            recent = history.AsEnumerable().Reverse().Select(o => new
            {
                start = o.StartUtc.ToLocalTime().ToString("yyyy-MM-ddTHH:mm:ss"),
                duration = (int)Math.Round(o.Duration.TotalSeconds),
                outcome = o.Outcome.ToString(),
                outcomeText = OutcomeText(o.Outcome),
                minPct = o.MinPercent,
                minCell = o.MinCellVoltage,
                maxLoad = o.MaxLoad,
                simulated = o.Simulated,
            }),
            settings = s,
            system = System(),
            presets = PresetsView(),
            learn = c.LearnView,
            paths = new Dictionary<string, string>
            {
                ["Program"] = AppPaths.ExePath, ["Settings"] = AppPaths.SettingsFile, ["Logs"] = AppPaths.LogDir, ["History"] = AppPaths.HistoryFile,
            },
        };

        bool Has(UpsCaps cap) => info?.Caps.HasFlag(cap) == true;
    }

    static InstalledApp? SafeDetect(Preset p) { try { return p.Detect(); } catch { return null; } }

    object? _presets;
    DateTime _presetsTime;
    object PresetsView()
    {
        if (_presets == null || (DateTime.UtcNow - _presetsTime).TotalSeconds > 30)
        {
            _presetsTime = DateTime.UtcNow;
            _presets = Presets.All.Select(p => new { id = p.Id, name = p.Name, hint = p.Hint, icon = p.Icon, installed = SafeDetect(p) != null, recommended = p.Recommended }).ToList();
        }
        return _presets;
    }

    object Status()
    {
        var e = c.Engine;
        var p = c.Settings.Protection;
        bool sim = c.SimulationActive;
        string level, title, detail;
        double? left = e.CountdownRemaining?.TotalSeconds;
        string prefix = sim ? "Test outage: " : "";
        switch (e.State)
        {
            case PowerState.Grace:
                level = "warn"; title = prefix + "Running on battery";
                detail = $"Power cut {(int)(e.OutageElapsed?.TotalSeconds ?? 0)} s ago. Waiting {p.GraceSeconds} s in case it's only a blip.";
                break;
            case PowerState.Countdown:
                level = "alert"; title = prefix + $"Power cut — shutting down in {Math.Ceiling(left ?? 0):0} s";
                detail = sim ? "This is a test — the countdown and your steps are real, the shutdown is not."
                             : "If the power comes back, this cancels by itself. Cancel if you'd rather keep working on battery.";
                break;
            case PowerState.Suppressed:
                level = "warn"; title = prefix + "On battery — shutdown cancelled";
                detail = "You cancelled the shutdown for this power cut. Low battery will still shut the PC down.";
                break;
            case PowerState.PausedOnBattery:
                level = "warn"; title = prefix + "On battery — protection paused";
                detail = "Low battery will still shut the PC down.";
                break;
            case PowerState.RunningActions:
                level = "alert"; title = prefix + (e.ActiveRequest?.Critical == true ? "Battery low — preparing to shut down" : "Preparing to shut down");
                detail = "Closing your apps properly before the shutdown.";
                break;
            case PowerState.ShuttingDown:
                level = "alert"; title = p.Mode == ShutdownMode.Hibernate ? "Hibernating…" : "Shutting down…";
                detail = e.ActiveRequest?.Reason ?? "";
                break;
            case PowerState.DryRunDone:
                level = "sim"; title = (sim ? "Test finished" : "Test mode") + " — the PC would be shutting down now";
                detail = (c.LastDryRunMessage ?? "") + " Nothing was actually shut down.";
                break;
            default:
                if (c.Info == null && !sim)
                {
                    level = "off";
                    title = c.BusyPort != null ? "Your UPS is busy with another program" : "Not connected to a UPS";
                    detail = c.BusyPort != null ? $"Another program has {c.BusyPort} open — usually the UPS maker's own software. Stop it on the My UPS page."
                           : (c.Scanning ?? c.LinkProblem ?? "Looking for your UPS…") + " You're not protected until it's found.";
                }
                else if (e.IsPaused)
                {
                    level = "warn"; title = "Protection paused";
                    detail = "Power cuts won't trigger a countdown right now. Low battery still shuts down.";
                }
                else if (p.DryRun)
                {
                    level = "warn"; title = "Test mode is on";
                    detail = "Everything runs as normal except the final power-off — turn it off on the Protection page when you're done testing.";
                }
                else
                {
                    level = "ok"; title = "You're protected";
                    var plan = PlanTotals(c.Settings);
                    int n = c.Settings.PreShutdownActions.Count(a => a.Enabled);
                    string steps = n == 0 ? "asks your apps to save and quit" : $"runs your {n} step{(n == 1 ? "" : "s")}";
                    detail = $"If the power fails, Blackout Butler waits {p.GraceSeconds} s, counts down {p.CountdownSeconds} s, {steps}, " +
                             $"then {(p.Mode == ShutdownMode.Hibernate ? "hibernates" : "shuts down")} — your PC is safely off about {Controller.Fmt(TimeSpan.FromSeconds(plan.total))} later.";
                }
                break;
        }
        if (sim && level != "off") level = "sim";
        if (!c.Elevated && level == "ok") detail += " (Running without admin rights — some steps may not work.)";
        return new
        {
            level, state = e.State.ToString(), @short = c.StatusShort(), title, detail,
            onBattery = e.IsOnBatteryState, countdownLeft = left, countdownTotal = p.CountdownSeconds,
            actionsProgress = c.ActionsProgress.Length > 0 ? c.ActionsProgress : null,
            paused = e.IsPaused, simulation = sim, dryRun = p.DryRun,
        };
    }

    object Reading(UpsStatus r, UpsInfo? info)
    {
        var flags = new List<object>();
        flags.Add(r.OnBattery ? new { text = "On battery", level = "warn" } : new { text = "On mains", level = "ok" });
        if (r.BatteryLow) flags.Add(new { text = "Battery low", level = "alert" });
        if (r.UpsFailed) flags.Add(new { text = "UPS reports a fault", level = "alert" });
        if (r.BypassActive) flags.Add(new { text = "Bypass / voltage correction active", level = "" });
        if (r.TestInProgress) flags.Add(new { text = "Self-test running", level = "" });
        if (r.ShutdownActive) flags.Add(new { text = "UPS switch-off pending", level = "warn" });
        if (info?.Driver is DriverIds.MegatecSerial or DriverIds.MegatecHid)
            flags.Add(new { text = r.IsStandbyType ? "Standby (offline) UPS" : "Online / line-interactive UPS", level = "" });
        if (r.BeeperOn is { } b) flags.Add(new { text = b ? "Beeper on" : "Beeper muted", level = "" });
        double? watts = info?.RatedVA is { } va && r.LoadPercent is { } l ? va * l / 100.0 * 0.8 : null;
        return new
        {
            age = (DateTime.Now - c.LastSampleTime).TotalSeconds,
            onBattery = r.OnBattery,
            input = r.InputVoltage, output = r.OutputVoltage, freq = r.Frequency, load = r.LoadPercent, watts,
            pct = Battery.Percent(r, info), pctEstimated = Battery.PercentIsEstimate(r),
            cellV = Battery.CellVoltage(r, info), packV = Battery.PackVoltage(r, info),
            runtime = r.RuntimeSeconds, temp = r.Temperature, beeper = r.BeeperOn, flags,
        };
    }

    static object? Longest(IReadOnlyList<OutageRecord> h)
    {
        var o = h.Where(x => !x.Simulated && x.Outcome != OutageOutcome.Blip).OrderByDescending(x => x.Duration).FirstOrDefault();
        return o == null ? null : new { seconds = (int)o.Duration.TotalSeconds, load = o.MaxLoad, minPct = o.MinPercent };
    }

    static (int actionsTypical, int actionsMax, int sweep, int off, int total) PlanTotals(AppSettings s)
    {
        int typical = 0, max = 0;
        foreach (var a in s.PreShutdownActions.Where(a => a.Enabled))
        {
            int d = a.DelayBeforeMs / 1000;
            (int t, int m) = a.Type switch
            {
                ActionType.RunProgram => (a.WaitForProgram ? Math.Min(a.TimeoutSeconds, 3) : 1, a.WaitForProgram ? a.TimeoutSeconds : 1),
                ActionType.WaitForExit => (Math.Min(a.TimeoutSeconds, 5), a.TimeoutSeconds),
                ActionType.CloseApp => (Math.Min(a.TimeoutSeconds, 5), a.TimeoutSeconds),
                ActionType.Wait => ((int)Math.Ceiling(a.WaitSeconds), (int)Math.Ceiling(a.WaitSeconds)),
                _ => (1, 2),
            };
            typical += d + t;
            max += d + m;
        }
        max = Math.Min(max, s.Protection.MaxActionsSeconds);
        typical = Math.Min(typical, max);
        int sweep = s.Protection.CloseRemainingApps ? Math.Min(4, s.Protection.CloseRemainingSeconds) : 0;
        int off = s.Protection.Mode == ShutdownMode.Hibernate ? 15 : 8;
        return (typical, max, sweep, off, s.Protection.GraceSeconds + s.Protection.CountdownSeconds + typical + sweep + off);
    }

    static object Plan(AppSettings s, UpsStatus? r)
    {
        var t = PlanTotals(s);
        return new { actionsTypical = t.actionsTypical, actionsMax = t.actionsMax, sweepTypical = t.sweep, offTypical = t.off, runtime = r?.RuntimeSeconds };
    }

    object System()
    {
        if (_sys == null && !_loading) StartSystemRefresh();
        return _sys ?? new { startup = false, hibernate = false, autoEndTasks = false, services = Array.Empty<object>(), places = Array.Empty<object>() };
    }

    volatile object? _sys;
    volatile bool _loading;
    DateTime _sysTime;

    void StartSystemRefresh()
    {
        _loading = true;
        Task.Run(() =>
        {
            try { _sys = LoadSystem(); }
            catch (Exception ex) { Log.Warn("Could not gather system facts: " + ex.Message); }
            finally { _loading = false; }
        });
    }

    /// <summary>Slow facts (services, ports, startup task) are refreshed at most every 10 s or on demand.</summary>
    object LoadSystem()
    {
        _sysTime = DateTime.UtcNow;
        var places = new List<object>();
        foreach (var p in PortCatalog.List().Where(p => !p.IsBluetooth))
            places.Add(new { driver = "serial", target = p.Name, label = $"{p.Name} — serial ({p.Device})" });
        try
        {
            foreach (var d in Hid.Enumerate().Where(d => !Hid.IsHumanInput(d)).GroupBy(d => d.VidPid).Select(g => g.First()))
            {
                if (Hid.IsPowerDevice(d)) places.Add(new { driver = DriverIds.WindowsPower, target = d.VidPid, label = $"USB {d.VidPid} — {Nz(d.Product, "UPS")} (standard USB UPS)" });
                else if (MegatecHidDriver.IsKnown(d.VendorId, d.ProductId)) places.Add(new { driver = DriverIds.MegatecHid, target = d.VidPid, label = $"USB {d.VidPid} — {Nz(d.Product, "UPS")} (Megatec over USB)" });
            }
        }
        catch { }
        foreach (var p in c.Settings.Connection.LearnedProfiles)
            places.Add(new { driver = DriverIds.LearnedHid, target = p.VidPid, label = $"USB {p.VidPid} — {Nz(p.Name, "UPS")} (learned)" });
        return new
        {
            startup = StartupTask.IsInstalledFor(AppPaths.ExePath),
            hibernate = ShutdownManager.HibernateAvailable(),
            autoEndTasks = WindowsShutdownTweaks.IsAutoEndTasksOn(),
            services = ServiceTools.FindUpsServices().Select(x => new { name = x.Name, display = x.DisplayName, status = x.Status.ToString(), start = x.StartMode.ToString() }),
            places,
        };
    }

    public void InvalidateSystem() { if (!_loading) StartSystemRefresh(); }
    public void RefreshSlowFacts() { if (!_loading && (DateTime.UtcNow - _sysTime).TotalSeconds > 30) StartSystemRefresh(); }

    static string Nz(string? s, string d) => string.IsNullOrWhiteSpace(s) ? d : s;

    static string OutcomeText(OutageOutcome o) => o switch
    {
        OutageOutcome.Blip => "Blip, ignored",
        OutageOutcome.Restored => "Power came back",
        OutageOutcome.RestoredDuringActions => "Came back mid-shutdown",
        OutageOutcome.Shutdown => "Shut down safely",
        OutageOutcome.CriticalShutdown => "Low battery shutdown",
        OutageOutcome.DryRun => "Test",
        OutageOutcome.Interrupted => "Interrupted",
        _ => o.ToString(),
    };

    // ================================================================== commands
    public async Task<object?> Handle(string name, JsonElement? args)
    {
        switch (name)
        {
            case "ready": return null;
            case "saveSettings":
            {
                var s = args!.Value.Deserialize<AppSettings>(Json) ?? throw new InvalidOperationException("Invalid settings");
                s.FirstRunDone = c.Settings.FirstRunDone;
                s.WelcomeVersion = c.Settings.WelcomeVersion;
                c.ApplySettings(s);
                InvalidateSystem();
                return null;
            }
            case "simulate": c.StartSimulation(args?.ValueKind == JsonValueKind.True); return null;
            case "stopSimulation": c.StopSimulation(); return null;
            case "cancel": c.CancelCountdown(); return null;
            case "shutdownNow": c.ShutdownNow(); return null;
            case "pause": c.Pause(args?.ValueKind == JsonValueKind.Number ? TimeSpan.FromMinutes(args.Value.GetInt32()) : null); return null;
            case "resume": c.Resume(); return null;
            case "reconnect": c.Monitor.Resume(); c.Monitor.Enqueue(new UpsCommand(UpsCommandKind.Reconnect)); InvalidateSystem(); return null;
            case "setBeeper": c.Monitor.Enqueue(new UpsCommand(UpsCommandKind.SetBeeper, Flag: args?.ValueKind == JsonValueKind.True)); return null;
            case "selfTest": c.Monitor.Enqueue(new UpsCommand(UpsCommandKind.SelfTest)); return null;
            case "cancelTest": c.Monitor.Enqueue(new UpsCommand(UpsCommandKind.CancelTest)); return null;
            case "stopService":
            case "startService":
            {
                if (!c.Elevated) throw new InvalidOperationException("This needs administrator rights.");
                var svc = args!.Value.GetString()!;
                var msg = await Task.Run(() => name == "stopService" ? ServiceTools.StopAndDisable(svc) : ServiceTools.EnableAndStart(svc));
                InvalidateSystem();
                if (name == "stopService") { c.Monitor.Resume(); c.Monitor.Enqueue(new UpsCommand(UpsCommandKind.Reconnect)); }
                if (msg.Contains("fail")) throw new InvalidOperationException($"{svc}: {msg}");
                return msg;
            }
            case "setStartup":
            {
                if (!c.Elevated) throw new InvalidOperationException("Starting with Windows needs administrator rights — reopen Blackout Butler as admin.");
                bool on = args?.ValueKind == JsonValueKind.True;
                var (ok, msg) = await Task.Run(() => on ? StartupTask.Install(AppPaths.ExePath) : StartupTask.Remove());
                InvalidateSystem();
                if (!ok) throw new InvalidOperationException(msg);
                return null;
            }
            case "listProcesses":
                return WindowTools.TopLevelWindows()
                    .Where(w => w.ProcessName.Length > 0 && w.Pid != (uint)Environment.ProcessId)
                    .GroupBy(w => w.ProcessName, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new { name = g.Key, title = g.First().Title }).ToList();
            case "browseProgram":
            {
                using var d = new OpenFileDialog { Filter = "Programs and scripts|*.exe;*.bat;*.cmd;*.ps1;*.lnk|All files|*.*" };
                return d.ShowDialog(window) == DialogResult.OK ? d.FileName : null;
            }
            case "capturePosition": return await window.CapturePosition();
            case "testActions":
            {
                var list = args!.Value.Deserialize<List<ActionDefinition>>(Json) ?? new();
                bool foreground = list.Any(a => a.Type is ActionType.SendKeys or ActionType.Click && a.ProcessNames.Length == 0 && a.WindowTitleContains.Length == 0);
                if (foreground) { window.Hide(); await Task.Delay(3000); }
                else if (list.Any(a => a.Type is ActionType.SendKeys or ActionType.Click)) { window.WindowState = FormWindowState.Minimized; await Task.Delay(400); }
                var res = await c.TestActions(list);
                window.Show();
                window.WindowState = FormWindowState.Normal;
                window.Activate();
                return res.Select(x => new { name = x.Action.Label.Length > 0 ? x.Action.Label : x.Action.Describe(), ok = x.Ok, message = x.Message }).ToList();
            }
            case "presetActions":
            {
                var p = Presets.Get(args!.Value.GetString()!) ?? throw new InvalidOperationException("Unknown preset");
                return p.Make(SafeDetect(p)).ToList();
            }
            case "getLog":
                return Log.Recent().TakeLast(400).Select(Log.Format).ToList();
            case "openLogs": Open(AppPaths.LogDir); return null;
            case "openHistoryCsv":
                if (!File.Exists(AppPaths.HistoryFile)) throw new InvalidOperationException("No power events recorded yet.");
                Open(AppPaths.HistoryFile); return null;
            case "showLastReport": c.CheckLastShutdown(force: true); return null;
            case "learnStart": c.StartLearn(); return null;
            case "learnSkip": c.LearnSkip(); return null;
            case "learnConfirm": c.LearnConfirm(); return null;
            case "learnCancel": c.LearnCancel(); return null;
            case "learnAccept": c.LearnAccept(); InvalidateSystem(); return null;
            case "finishWelcome":
            {
                var a = args!.Value;
                var presets = a.GetProperty("presets").EnumerateArray().Select(x => x.GetString()!).ToList();
                bool startup = a.GetProperty("startup").GetBoolean();
                int g = a.GetProperty("grace").GetInt32(), cd = a.GetProperty("countdown").GetInt32();
                await Task.Run(() => { }); // keep UI responsive before the (fast) save
                c.FinishWelcome(g, cd, presets, startup);
                InvalidateSystem();
                return null;
            }
            default:
                throw new InvalidOperationException("Unknown command: " + name);
        }
    }

    static void Open(string path)
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(path)!); Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn($"Could not open {path}: {ex.Message}"); }
    }
}
