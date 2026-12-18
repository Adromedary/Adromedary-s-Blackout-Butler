using System.Media;
using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Logging;
using BlackoutButler.Core.Protocol;
using BlackoutButler.Core.Ups;
using BlackoutButler.UI;
using BlackoutButler.Win;
using PowerState = BlackoutButler.Core.Engine.PowerState;

namespace BlackoutButler.App;

internal sealed record ChartPoint(DateTime Time, double? InputV, int? Percent, int? Load, bool OnBattery);

/// <summary>
/// The application: owns settings, the UPS monitor, the decision engine, the tray icon and the windows,
/// and turns engine decisions into actions and shutdowns. Everything runs on the UI thread except serial/USB
/// I/O (monitor thread), the steps (thread pool), Learn mode (worker) and the shutdown call itself.
/// </summary>
internal sealed class Controller : ApplicationContext
{
    public const string AppName = "Blackout Butler";
    public const int CurrentWelcome = 1;

    readonly SynchronizationContext _ui;
    readonly NotifyIcon _tray;
    readonly System.Windows.Forms.Timer _timer;
    readonly ActionRunner _runner = new();
    readonly OutageSimulator _sim = new();
    MainWindow? _main;
    CountdownForm? _countdown;
    LearnSession? _learn;

    CancellationTokenSource? _abortCts;
    Task _actionsTask = Task.CompletedTask;
    bool _actionsStarted;
    List<ActionResult> _lastResults = new();
    DateTime _lastSimSample, _lastAlarm, _lastQuietCheck, _lastBeeperCmd;
    string? _lastBusyNotified;
    bool _exiting;
    TrayKind? _trayKind;
    string? _trayText;

    public AppSettings Settings { get; private set; }
    public PowerEngine Engine { get; }
    public UpsMonitor Monitor { get; }
    public OutageHistory History { get; } = new(AppPaths.HistoryFile);
    public UpsStatus? LastReal { get; private set; }
    public UpsInfo? Info { get; private set; }
    public string? LinkProblem { get; private set; } = "Looking for your UPS…";
    public string? BusyPort { get; private set; }
    public string? Scanning { get; private set; }
    public DateTime LastSampleTime { get; private set; }
    public bool Connected => Info != null;
    public bool SimulationActive => _sim.Active;
    public bool Elevated { get; } = Environment.IsPrivilegedProcess;
    public List<ChartPoint> Chart { get; } = new();
    public string ActionsProgress { get; private set; } = "";
    public string? LastDryRunMessage { get; private set; }
    public LearnSession.View? LearnView => _learn?.Current is { Step: not "idle" } v ? v : null;
    public bool Exiting => _exiting;

    /// <summary>Raised when something worth redrawing changed.</summary>
    public event Action? Changed;
    public event Action<LearnSession.View>? LearnChanged;

    public Controller(bool startHidden)
    {
        _ui = SynchronizationContext.Current ?? throw new InvalidOperationException("No UI synchronization context");
        bool fresh = !File.Exists(AppPaths.SettingsFile);
        Settings = SettingsStore.Load(AppPaths.SettingsFile, out var problem);
        if (fresh) TrySave();

        Engine = new PowerEngine(() => Settings.Protection, new SystemClock());
        Engine.StateChanged += OnStateChanged;
        Engine.RunActionsRequested += OnRunActions;
        Engine.AbortActionsRequested += OnAbortActions;
        Engine.ShutdownCommitted += OnShutdownCommitted;
        Engine.OutageEnded += r => { History.Append(r); Changed?.Invoke(); };
        Engine.PowerRestored += OnPowerRestored;
        Engine.Warning += w => { Log.Warn(w); Notify(AppName, w, ToolTipIcon.Warning); };

        _runner.StepStarted += (i, n, a) => _ui.Post(_ =>
        {
            ActionsProgress = $"Step {i + 1} of {n}: {(a.Label.Length > 0 ? a.Label : a.Describe())}";
            Changed?.Invoke();
        }, null);

        Monitor = new UpsMonitor(Settings.Connection, new WinCatalog());
        Monitor.Event += e => _ui.Post(_ => OnMonitorEvent(e), null);

        _tray = new NotifyIcon { Text = AppName, Visible = true, Icon = TrayIcons.For(TrayKind.Disconnected) };
        _tray.DoubleClick += (_, _) => ShowMain();
        _tray.BalloonTipClicked += (_, _) => ShowMain();
        _tray.ContextMenuStrip = BuildTrayMenu();

        _timer = new System.Windows.Forms.Timer { Interval = 250 };
        _timer.Tick += (_, _) => OnTimer();
        _timer.Start();

        Monitor.Start();
        Log.Info($"{AppName} {Version} started (elevated: {Elevated}). Data: {AppPaths.DataDir}");
        if (!Elevated) Log.Warn("Running without administrator rights — stopping services, keys into admin windows and the startup task won't work.");
        EnsureStartupTaskPath();

        if (!startHidden || Settings.WelcomeVersion < CurrentWelcome) ShowMain();
        if (problem != null) Notify(AppName, problem, ToolTipIcon.Warning);
        CheckLastShutdown(force: false);
    }

    public static string Version => (typeof(Controller).Assembly.GetName().Version ?? new Version(1, 0, 0)).ToString(3);

    // ================================================================== monitor events
    void OnMonitorEvent(MonitorEvent e)
    {
        switch (e)
        {
            case SampleEvent s:
                LastReal = s.Status;
                LastSampleTime = DateTime.Now;
                LinkProblem = null;
                BusyPort = null;
                Scanning = null;
                if (!_sim.Active)
                {
                    Engine.OnSample(s.Status);
                    AddChart(s.Status);
                }
                QuietHoursCheck();
                break;

            case ConnectedEvent c:
                Info = c.Info;
                Engine.SetInfo(c.Info);
                Engine.OnLinkUp();
                LinkProblem = BusyPort = Scanning = null;
                var cn = Settings.Connection;
                if (cn.LastDriver != c.Info.Driver || cn.LastTarget != c.Info.Target)
                {
                    cn.LastDriver = c.Info.Driver;
                    cn.LastTarget = c.Info.Target;
                    TrySave();
                }
                Notify(AppName, $"Connected to {c.Info.DisplayName} ({c.Info.Target}).", ToolTipIcon.Info, quietUnlessWindowHidden: true);
                break;

            case DisconnectedEvent d:
                bool wasUp = Info != null;
                Info = null;
                LinkProblem = d.Reason;
                Scanning = null;
                if (wasUp)
                {
                    Engine.OnLinkLost();
                    Notify(AppName, "Lost contact with the UPS: " + d.Reason, ToolTipIcon.Warning);
                }
                break;

            case ScanEvent sc:
                Scanning = sc.Message;
                break;

            case PortBusyEvent b:
                BusyPort = b.Port;
                LinkProblem = $"{b.Port} is in use by another program";
                if (_lastBusyNotified != b.Port)
                {
                    _lastBusyNotified = b.Port;
                    var svc = ServiceTools.FindUpsServices().FirstOrDefault(x => x.Status == System.ServiceProcess.ServiceControllerStatus.Running);
                    Notify(AppName, $"{b.Port} is busy" + (svc != null ? $" — probably the '{svc.Name}' service. Open Blackout Butler → My UPS to stop it." : "."), ToolTipIcon.Warning);
                }
                break;

            case CommandResultEvent r:
                if (r.Ok) Log.Info($"UPS command {r.Command}: {r.Message}");
                else Log.Warn($"UPS command {r.Command} failed: {r.Message}");
                _main?.Toast(r.Message, !r.Ok);
                break;
        }
        UpdateTray();
        Changed?.Invoke();
    }

    void AddChart(UpsStatus s)
    {
        Chart.Add(new ChartPoint(DateTime.Now, s.InputVoltage, Battery.Percent(s, Info), s.LoadPercent, s.OnBattery));
        var cutoff = DateTime.Now.AddMinutes(-15);
        int drop = Chart.FindIndex(p => p.Time >= cutoff);
        if (drop > 0) Chart.RemoveRange(0, drop);
    }

    // ================================================================== timer
    void OnTimer()
    {
        var now = DateTime.UtcNow;
        if (_sim.Active && (now - _lastSimSample).TotalMilliseconds >= Settings.Connection.PollIntervalMs)
        {
            _lastSimSample = now;
            var s = _sim.Make(LastReal, now);
            Engine.OnSample(s);
            AddChart(s);
        }
        Engine.Tick();
        if (Engine.State == PowerState.Countdown && Settings.Ui.AlarmSound && (now - _lastAlarm).TotalSeconds >= 3)
        {
            _lastAlarm = now;
            SystemSounds.Exclamation.Play();
        }
        _countdown?.UpdateView();
        UpdateTray();
        _main?.Tick();
    }

    void QuietHoursCheck()
    {
        var u = Settings.Ups;
        if (!u.QuietHoursEnabled || LastReal?.BeeperOn is not { } beeper || Info == null || _sim.Active || !Info.Caps.HasFlag(UpsCaps.Beeper)) return;
        var now = DateTime.UtcNow;
        if ((now - _lastQuietCheck).TotalSeconds < 15) return;
        _lastQuietCheck = now;
        bool wantOn = !QuietHours.Contains(u.QuietStart, u.QuietEnd, TimeOnly.FromDateTime(DateTime.Now));
        if (beeper != wantOn && (now - _lastBeeperCmd).TotalSeconds > 60)
        {
            _lastBeeperCmd = now;
            Log.Info(wantOn ? "Quiet hours over: enabling UPS beeper" : "Quiet hours: muting UPS beeper");
            Monitor.Enqueue(new UpsCommand(UpsCommandKind.SetBeeper, Flag: wantOn));
        }
    }

    // ================================================================== engine events
    void OnStateChanged(PowerState from, PowerState to, string reason)
    {
        Log.Info($"State {from} → {to}: {reason}");
        switch (to)
        {
            case PowerState.Countdown:
                Notify(SimulationActive ? "Test outage" : "Power lost",
                    $"Shutting down in {Settings.Protection.CountdownSeconds} s unless the power returns.", ToolTipIcon.Warning);
                if (Settings.Ui.ShowCountdownWindow) ShowCountdown();
                break;
            case PowerState.RunningActions:
            case PowerState.ShuttingDown:
                ShowCountdown();
                break;
            case PowerState.DryRunDone:
                if (Settings.Ui.ShowCountdownWindow) ShowCountdown();
                break;
            case PowerState.OnMains:
            case PowerState.Suppressed:
            case PowerState.PausedOnBattery:
            case PowerState.Unknown:
                _countdown?.CloseSoon(to == PowerState.OnMains ? "Power restored" : null);
                break;
        }
        UpdateTray();
        Changed?.Invoke();
    }

    void OnPowerRestored(TimeSpan duration, bool blip)
    {
        Log.Info($"Power restored after {duration.TotalSeconds:0} s{(blip ? " (blip)" : "")}");
        if (!blip || Settings.Ui.NotifyBlips)
            Notify("Power restored", $"Mains power is back after {Fmt(duration)}.", ToolTipIcon.Info);
    }

    void OnRunActions(ShutdownRequest req)
    {
        _lastResults = new();
        var list = Settings.PreShutdownActions.Where(a => a.Enabled).ToList();
        Log.Info($"Shutdown requested: {req.Reason}{(req.DryRun ? " [TEST]" : "")}");
        if (list.Count == 0)
        {
            _ui.Post(_ => Engine.ActionsFinished(), null);
            return;
        }
        _abortCts = new CancellationTokenSource();
        var abort = _abortCts;
        var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Settings.Protection.MaxActionsSeconds));
        var linked = CancellationTokenSource.CreateLinkedTokenSource(abort.Token, timeout.Token);
        _actionsStarted = true;
        ActionsProgress = "Starting your steps…";
        _actionsTask = RunActions();

        async Task RunActions()
        {
            try { _lastResults = await _runner.RunAsync(list, "pre-shutdown", linked.Token); }
            catch (Exception ex) { Log.Error("Step list crashed", ex); }
            finally
            {
                ActionsProgress = "";
                if (!abort.IsCancellationRequested)
                {
                    if (timeout.IsCancellationRequested) Log.Warn($"Steps exceeded {Settings.Protection.MaxActionsSeconds} s — continuing to shutdown");
                    Engine.ActionsFinished();
                }
                linked.Dispose();
                timeout.Dispose();
            }
        }
    }

    void OnAbortActions(string reason)
    {
        Log.Info($"Stopping the shutdown steps: {reason}");
        _abortCts?.Cancel();
        if (reason == "Power restored" && _actionsStarted && Settings.RestoreActions.Any(a => a.Enabled))
            _actionsTask = RunRestore(_actionsTask);
        _actionsStarted = false;
    }

    async Task RunRestore(Task previous)
    {
        try { await previous; } catch { }
        await Task.Delay(1500);
        try { await _runner.RunAsync(Settings.RestoreActions, "power-restored", CancellationToken.None); }
        catch (Exception ex) { Log.Error("Restore steps crashed", ex); }
        ActionsProgress = "";
        Changed?.Invoke();
    }

    void OnShutdownCommitted(ShutdownRequest req)
    {
        _actionsStarted = false;
        var mode = Settings.Protection.Mode;
        var verb = mode == ShutdownMode.Hibernate ? "hibernate" : "shut down";
        if (req.DryRun)
        {
            LastDryRunMessage = $"Would {verb} now. Reason: {req.Reason}";
            Log.Info("TEST — " + LastDryRunMessage);
            Notify(SimulationActive ? "Test finished" : "Test mode", $"Blackout Butler would {verb} now. Nothing was shut down.", ToolTipIcon.Info);
            _countdown?.UpdateView();
            return;
        }

        Log.Info($"=== {verb.ToUpperInvariant()} === {req.Reason}");
        var steps = (req.RunActions ? _lastResults : new List<ActionResult>())
            .Select(r => new StepRecord(r.Action.Label.Length > 0 ? r.Action.Label : r.Action.Describe(), r.Ok, r.Message)).ToList();
        var marker = new ShutdownMarker(DateTime.UtcNow, req.Reason, req.Critical, mode, Engine.OutageStartUtc, steps);
        try { ShutdownMarker.Save(AppPaths.MarkerFile, marker); } catch (Exception ex) { Log.Error("Could not write shutdown marker", ex); }
        if (Settings.Ups.UpsOffAfterShutdown && Info?.Caps.HasFlag(UpsCaps.UpsOff) == true)
        {
            bool sent = Monitor.EnqueueAndWait(new UpsCommand(UpsCommandKind.ScheduleUpsOff, Seconds: Settings.Ups.UpsOffDelaySeconds), 4000);
            Log.Info($"UPS switch-off command {(sent ? "sent" : "NOT confirmed")} ({MegatecParser.EffectiveShutdownDelay(Settings.Ups.UpsOffDelaySeconds)} s)");
        }
        ShowCountdown();
        int esc = Settings.Protection.EscalationSeconds;
        bool sweep = Settings.Protection.CloseRemainingApps && mode == ShutdownMode.Shutdown;
        int sweepSecs = Settings.Protection.CloseRemainingSeconds;
        Task.Run(() =>
        {
            if (sweep)
            {
                try
                {
                    var (closed, killed, _) = AppSweeper.Run(sweepSecs);
                    ShutdownMarker.Save(AppPaths.MarkerFile, marker with { AppsClosed = closed, AppsKilled = killed });
                }
                catch (Exception ex) { Log.Error("Closing other apps failed — shutting down anyway", ex); }
            }
            bool resumed = ShutdownManager.Execute(mode, esc);
            if (resumed)
                _ui.Post(_ =>
                {
                    if (Settings.Ups.UpsOffAfterShutdown) Monitor.Enqueue(new UpsCommand(UpsCommandKind.CancelUpsOff));
                    try { File.Delete(AppPaths.MarkerFile); } catch { }
                    Engine.Reset("Resumed from hibernation");
                    _countdown?.CloseSoon(null);
                }, null);
        });
    }

    // ================================================================== commands (called by the UI bridge and tray)
    public void ApplySettings(AppSettings s)
    {
        s.Normalize();
        s.Connection.LastDriver = Settings.Connection.LastDriver;
        s.Connection.LastTarget = Settings.Connection.LastTarget;
        if (s.Protection.AutoEndTasksEverywhere != WindowsShutdownTweaks.IsAutoEndTasksOn())
            WindowsShutdownTweaks.Apply(s.Protection.AutoEndTasksEverywhere);
        Settings = s;
        TrySave();
        Monitor.UpdateSettings(s.Connection);
        Log.Info("Settings saved");
        UpdateTray();
        Changed?.Invoke();
    }

    void TrySave()
    {
        try { SettingsStore.Save(AppPaths.SettingsFile, Settings); }
        catch (Exception ex) { Log.Error("Could not save settings", ex); }
    }

    public void FinishWelcome(int grace, int countdown, IEnumerable<string> presetIds, bool startup)
    {
        var s = Settings.Clone();
        s.Protection.GraceSeconds = grace;
        s.Protection.CountdownSeconds = countdown;
        foreach (var id in presetIds)
        {
            if (Presets.Get(id) is not { } p) continue;
            foreach (var a in p.Make(p.Detect()))
                if (!s.PreShutdownActions.Any(x => x.Type == a.Type && x.Label == a.Label)) s.PreShutdownActions.Add(a);
        }
        s.FirstRunDone = true;
        s.WelcomeVersion = CurrentWelcome;
        ApplySettings(s);
        if (startup && Elevated && !StartupTask.IsInstalledFor(AppPaths.ExePath)) StartupTask.Install(AppPaths.ExePath);
        if (!startup && StartupTask.InstalledCommand() != null && Elevated) StartupTask.Remove();
    }

    public void StartSimulation(bool critical)
    {
        if (Engine.State is PowerState.ShuttingDown or PowerState.RunningActions) return;
        Engine.Reset("Test outage started");
        Engine.SimulationActive = true;
        _sim.Start(DateTime.UtcNow, critical);
        _lastSimSample = DateTime.MinValue;
        LastDryRunMessage = null;
        Log.Info($"Test outage started ({(critical ? "critical battery" : "power cut")}) — nothing will actually shut down");
        Changed?.Invoke();
    }

    public void StopSimulation()
    {
        if (!_sim.Active) return;
        _abortCts?.Cancel();
        _sim.Stop();
        Engine.SimulationActive = false;
        Engine.Reset("Test outage ended");
        if (LastReal != null) Engine.OnSample(LastReal with { TimestampUtc = DateTime.UtcNow });
        _countdown?.CloseSoon("Test ended");
        Log.Info("Test outage ended");
        Changed?.Invoke();
    }

    public async Task<List<ActionResult>> TestActions(IReadOnlyList<ActionDefinition> list)
    {
        try { return await _runner.RunAsync(list, "test", CancellationToken.None); }
        finally { ActionsProgress = ""; Changed?.Invoke(); }
    }

    public void CancelCountdown()
    {
        if (Engine.UserCancel()) Notify(AppName, "Shutdown cancelled for this power cut. Low battery will still shut down.", ToolTipIcon.Info);
    }

    public void ShutdownNow() => Engine.UserShutdownNow();

    public void Pause(TimeSpan? d)
    {
        Engine.Pause(d);
        Log.Info(d.HasValue ? $"Protection paused for {d.Value.TotalMinutes:0} min" : "Protection paused until resumed");
        UpdateTray();
        Changed?.Invoke();
    }

    public void Resume()
    {
        Engine.Resume();
        Log.Info("Protection resumed");
        UpdateTray();
        Changed?.Invoke();
    }

    // ================================================================== Learn mode
    public void StartLearn()
    {
        if (_learn != null && !_learn.Current.Done && _learn.Current.Step != "idle") return;
        var session = new LearnSession();
        _learn = session;
        session.Changed += v => _ui.Post(_ => { LearnChanged?.Invoke(v); Changed?.Invoke(); }, null);
        Log.Info("Learn mode started — releasing the UPS connection");
        Task.Run(() =>
        {
            Monitor.Suspend();
            _ui.Post(_ => { Info = null; LinkProblem = "Learning your UPS…"; Changed?.Invoke(); }, null);
            return session.RunAsync();
        });
    }

    public void LearnSkip() => _learn?.Skip();
    public void LearnConfirm() => _learn?.Confirm();

    public void LearnCancel()
    {
        _learn?.Cancel();
        _learn = null;
        Monitor.Resume();
    }

    public void LearnAccept()
    {
        var r = _learn?.Result;
        _learn = null;
        if (r != null)
        {
            var s = Settings.Clone();
            var c = s.Connection;
            c.Mode = "Auto";
            c.LastDriver = r.Driver;
            c.LastTarget = r.Target;
            if (r.Baud is { } b) c.Baud = b;
            if (r.Dtr is { } d) c.Dtr = d;
            if (r.Profile != null)
            {
                c.LearnedProfiles.RemoveAll(p => p.VendorId == r.Profile.VendorId && p.ProductId == r.Profile.ProductId);
                c.LearnedProfiles.Add(r.Profile);
            }
            Settings = s;
            TrySave();
            Monitor.UpdateSettings(s.Connection);
            Log.Info("Learn mode result saved: " + r.Summary);
        }
        Monitor.Resume();
        Changed?.Invoke();
    }

    // ================================================================== last-shutdown report
    public void CheckLastShutdown(bool force)
    {
        if (!force && !Settings.Ui.ReportLastShutdown) return;
        Task.Run(() =>
        {
            var events = PowerEventLog.Read();
            var boot = PowerEventLog.BootUtc(events);
            string bootKey = boot.ToString("O");
            if (!force)
            {
                try { if (File.Exists(AppPaths.ReportedFile) && File.ReadAllText(AppPaths.ReportedFile).Trim() == bootKey) return; } catch { }
            }
            var marker = ShutdownMarker.Load(AppPaths.MarkerFile)
                         ?? (force ? ShutdownMarker.Load(AppPaths.MarkerFile + ".reported") : null);
            var report = ShutdownReportBuilder.Build(events, boot, marker);
            Log.Info($"Last shutdown: {report.Kind} — {report.Title}");
            try
            {
                File.WriteAllText(AppPaths.ReportedFile, bootKey);
                if (File.Exists(AppPaths.MarkerFile)) File.Move(AppPaths.MarkerFile, AppPaths.MarkerFile + ".reported", true);
            }
            catch { }
            bool show = force || report.Marker != null || report.IsProblem || Settings.Ui.ReportNormalShutdowns;
            if (!show) return;
            _ui.Post(_ =>
            {
                Notify(report.Title, report.Marker != null ? "Blackout Butler handled the last power failure." : report.Body.Split('\n')[0],
                    report.IsProblem ? ToolTipIcon.Warning : ToolTipIcon.Info);
                var f = new LastShutdownForm(report);
                f.Show();
                f.Activate();
            }, null);
        });
    }

    // ================================================================== windows & tray
    public void ShowMain(string? page = null)
    {
        if (_main == null || _main.IsDisposed)
        {
            _main = new MainWindow(this);
            _main.FormClosed += (_, _) => _main = null;
        }
        _main.Show();
        if (_main.WindowState == FormWindowState.Minimized) _main.WindowState = FormWindowState.Normal;
        _main.Activate();
        if (page != null) _main.Navigate(page);
    }

    public MainWindow? Main => _main;

    void ShowCountdown()
    {
        if (_countdown == null || _countdown.IsDisposed)
        {
            _countdown = new CountdownForm(this);
            _countdown.FormClosed += (_, _) => _countdown = null;
        }
        _countdown.UpdateView();
        if (!_countdown.Visible) _countdown.Show();   // shown without taking focus
        _countdown.TopMost = true;
    }

    ContextMenuStrip BuildTrayMenu()
    {
        var m = new ContextMenuStrip();
        var status = new ToolStripMenuItem("…") { Enabled = false };
        var open = new ToolStripMenuItem("Open Blackout Butler", null, (_, _) => ShowMain()) { Font = new Font(m.Font, FontStyle.Bold) };
        var cancel = new ToolStripMenuItem("Cancel this shutdown", null, (_, _) => CancelCountdown());
        var now = new ToolStripMenuItem("Shut down now", null, (_, _) => ShutdownNow());
        var pause = new ToolStripMenuItem("Pause protection");
        pause.DropDownItems.Add("For 15 minutes", null, (_, _) => Pause(TimeSpan.FromMinutes(15)));
        pause.DropDownItems.Add("For 1 hour", null, (_, _) => Pause(TimeSpan.FromHours(1)));
        pause.DropDownItems.Add("Until I resume", null, (_, _) => Pause(null));
        var resume = new ToolStripMenuItem("Resume protection", null, (_, _) => Resume());
        var beeper = new ToolStripMenuItem("UPS beeper", null, (_, _) =>
        {
            if (LastReal?.BeeperOn is { } b) Monitor.Enqueue(new UpsCommand(UpsCommandKind.SetBeeper, Flag: !b));
        });
        var sim = new ToolStripMenuItem("Test with a fake outage", null, (_, _) => { if (_sim.Active) StopSimulation(); else StartSimulation(false); });
        var exit = new ToolStripMenuItem("Exit", null, (_, _) => ExitApp());
        m.Items.AddRange(new ToolStripItem[] { status, new ToolStripSeparator(), open, cancel, now, new ToolStripSeparator(), pause, resume, beeper, sim, new ToolStripSeparator(), exit });
        m.Opening += (_, _) =>
        {
            status.Text = StatusShort();
            cancel.Visible = Engine.State is PowerState.Grace or PowerState.Countdown or PowerState.RunningActions;
            now.Visible = Engine.State is PowerState.Grace or PowerState.Countdown or PowerState.Suppressed or PowerState.PausedOnBattery;
            pause.Visible = !Engine.IsPaused;
            resume.Visible = Engine.IsPaused;
            beeper.Visible = Info?.Caps.HasFlag(UpsCaps.Beeper) == true;
            beeper.Enabled = LastReal?.BeeperOn != null;
            beeper.Text = LastReal?.BeeperOn == false ? "Unmute UPS beeper" : "Mute UPS beeper";
            sim.Text = _sim.Active ? "Stop the test outage" : "Test with a fake outage";
        };
        return m;
    }

    public string StatusShort()
    {
        string s = Engine.State switch
        {
            PowerState.Unknown => Info == null ? (LinkProblem ?? "Not connected") : "Starting…",
            PowerState.OnMains => Engine.IsPaused ? "Protection paused" : Settings.Protection.DryRun ? "Test mode" : "Protected",
            PowerState.Grace => "On battery",
            PowerState.Countdown => $"Shutting down in {Math.Ceiling(Engine.CountdownRemaining?.TotalSeconds ?? 0):0} s",
            PowerState.Suppressed => "On battery — cancelled",
            PowerState.PausedOnBattery => "On battery — paused",
            PowerState.RunningActions => "Closing apps…",
            PowerState.ShuttingDown => "Shutting down…",
            PowerState.DryRunDone => "Test finished",
            _ => Engine.State.ToString(),
        };
        if (Info == null && Engine.State == PowerState.OnMains && !_sim.Active) s = "Not connected";
        return _sim.Active ? "Test: " + s : s;
    }

    void UpdateTray()
    {
        var kind = Info == null && !_sim.Active ? TrayKind.Disconnected
            : Engine.State switch
            {
                PowerState.Countdown or PowerState.RunningActions or PowerState.ShuttingDown => TrayKind.Alert,
                PowerState.Grace or PowerState.Suppressed or PowerState.PausedOnBattery or PowerState.DryRunDone => TrayKind.Battery,
                _ => Engine.IsPaused ? TrayKind.Paused : TrayKind.Mains,
            };
        var text = $"{AppName}\n{StatusShort()}";
        if (LastReal != null && Info != null)
        {
            var pct = Battery.Percent(LastReal, Info);
            text += $"\n{(LastReal.InputVoltage is { } iv ? $"In {iv:0} V · " : "")}{(LastReal.LoadPercent is { } l ? $"Load {l}% · " : "")}" +
                    $"Battery {(pct is { } p ? (Battery.PercentIsEstimate(LastReal) ? "≈" : "") + p + "%" : "?")}";
        }
        if (text.Length > 127) text = text[..127];
        if (kind != _trayKind) { _trayKind = kind; _tray.Icon = TrayIcons.For(kind); }
        if (text != _trayText) { _trayText = text; _tray.Text = text; }
    }

    public void Notify(string title, string text, ToolTipIcon icon, bool quietUnlessWindowHidden = false)
    {
        if (!Settings.Ui.Notifications) return;
        if (quietUnlessWindowHidden && _main != null && _main.Visible) return;
        try { _tray.ShowBalloonTip(5000, title, text, icon); } catch { }
    }

    void EnsureStartupTaskPath()
    {
        Task.Run(() =>
        {
            var cmd = StartupTask.InstalledCommand();
            if (cmd is { Length: > 0 } && !string.Equals(cmd, AppPaths.ExePath, StringComparison.OrdinalIgnoreCase) && Elevated)
            {
                Log.Info($"Startup task pointed at {cmd}; updating to {AppPaths.ExePath}");
                StartupTask.Install(AppPaths.ExePath);
            }
        });
    }

    public void ExitApp(bool confirm = true)
    {
        if (confirm && MessageBox.Show(
                "Exit Blackout Butler?\n\nYour PC won't be shut down safely if the power fails while it's closed.",
                AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        _exiting = true;
        Log.Info("Exiting");
        ExitThread();
    }

    protected override void ExitThreadCore()
    {
        _exiting = true;
        _timer.Stop();
        _abortCts?.Cancel();
        _learn?.Cancel();
        _tray.Visible = false;
        _tray.Dispose();
        try { Monitor.Dispose(); } catch { }
        _countdown?.Close();
        _main?.Close();
        base.ExitThreadCore();
    }

    public static string Fmt(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s" : $"{t.Seconds} s";
}
