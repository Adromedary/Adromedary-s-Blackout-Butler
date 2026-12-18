using BlackoutButler.Core.Protocol;

namespace BlackoutButler.Core.Engine;

public interface IClock { DateTime UtcNow { get; } }
public sealed class SystemClock : IClock { public DateTime UtcNow => DateTime.UtcNow; }

public enum PowerState
{
    /// <summary>No reading yet.</summary>
    Unknown,
    OnMains,
    /// <summary>On battery, inside the silent grace period.</summary>
    Grace,
    /// <summary>On battery, visible countdown running.</summary>
    Countdown,
    /// <summary>On battery, user cancelled this outage. Only critical battery can still trigger.</summary>
    Suppressed,
    /// <summary>On battery while protection is paused. Only critical battery can still trigger.</summary>
    PausedOnBattery,
    /// <summary>Pre-shutdown actions are running.</summary>
    RunningActions,
    /// <summary>Shutdown issued. Final state.</summary>
    ShuttingDown,
    /// <summary>Dry run / simulation reached the point where it would have shut down.</summary>
    DryRunDone,
}

public enum OutageOutcome { Blip, Restored, RestoredDuringActions, Shutdown, CriticalShutdown, DryRun, Interrupted }

public sealed record ShutdownRequest(string Reason, bool Critical, bool RunActions, bool DryRun);

public sealed record OutageRecord(
    DateTime StartUtc, DateTime EndUtc, OutageOutcome Outcome,
    double MinCellVoltage, int MaxLoad, bool Simulated, int MinPercent = -1)
{
    public TimeSpan Duration => EndUtc - StartUtc;
}

/// <summary>
/// The decision maker. Pure logic: it is fed UPS readings and clock ticks and raises events.
/// It never touches Windows, so every path through it is unit-tested.
/// All calls must come from one thread (the UI thread in the app).
/// </summary>
public sealed class PowerEngine
{
    readonly Func<ProtectionSettings> _cfg;
    readonly IClock _clock;

    public PowerEngine(Func<ProtectionSettings> settings, IClock clock)
    {
        _cfg = settings;
        _clock = clock;
    }

    // ---------------------------------------------------------------- observable state
    public PowerState State { get; private set; } = PowerState.Unknown;
    public UpsStatus? Last { get; private set; }
    public UpsInfo? Info { get; private set; }
    public bool LinkUp { get; private set; }
    public DateTime? OutageStartUtc { get; private set; }
    public DateTime? CountdownEndUtc { get; private set; }
    public DateTime? PausedUntilUtc { get; private set; }
    public bool IsPaused => PausedUntilUtc.HasValue && PausedUntilUtc.Value > _clock.UtcNow;
    public bool SimulationActive { get; set; }
    public ShutdownRequest? ActiveRequest { get; private set; }
    public int CriticalStreak { get; private set; }
    public string? CriticalReason { get; private set; }

    public bool IsOnBatteryState => State is PowerState.Grace or PowerState.Countdown or PowerState.Suppressed
        or PowerState.PausedOnBattery or PowerState.RunningActions;

    public TimeSpan? CountdownRemaining =>
        State == PowerState.Countdown && CountdownEndUtc.HasValue
            ? (CountdownEndUtc.Value - _clock.UtcNow) is var t && t > TimeSpan.Zero ? t : TimeSpan.Zero
            : null;

    public TimeSpan? OutageElapsed => OutageStartUtc.HasValue ? _clock.UtcNow - OutageStartUtc.Value : null;

    // ---------------------------------------------------------------- events
    public event Action<PowerState, PowerState, string>? StateChanged;
    public event Action? PowerLost;
    public event Action<TimeSpan, bool>? PowerRestored;            // duration, wasBlip
    public event Action<ShutdownRequest>? RunActionsRequested;     // app runs actions then calls ActionsFinished()
    public event Action<string>? AbortActionsRequested;            // reason
    public event Action<ShutdownRequest>? ShutdownCommitted;       // app powers off (or pretends to, if DryRun)
    public event Action<OutageRecord>? OutageEnded;
    public event Action<string>? Warning;

    // ---------------------------------------------------------------- outage stats
    double _minCell = double.NaN;
    int _minPct = -1;
    int _maxLoad;
    bool _outageSimulated;
    bool _upsFailWarned;

    // ---------------------------------------------------------------- inputs
    public void SetInfo(UpsInfo? i) => Info = i;

    public void OnLinkUp() => LinkUp = true;

    /// <summary>
    /// Communication with the UPS was lost. Timers keep running: the last thing we knew is the
    /// truth until we hear otherwise, and if we were on battery we stay on the safe path.
    /// </summary>
    public void OnLinkLost()
    {
        LinkUp = false;
        if (State == PowerState.Unknown || State == PowerState.OnMains)
            Warning?.Invoke("Lost contact with the UPS.");
        else if (IsOnBatteryState)
            Warning?.Invoke("Lost contact with the UPS while on battery - the countdown continues.");
    }

    public void OnSample(UpsStatus s)
    {
        LinkUp = true;
        Last = s;

        if (s.UpsFailed && !_upsFailWarned) { _upsFailWarned = true; Warning?.Invoke("The UPS reports an internal fault."); }
        if (!s.UpsFailed) _upsFailWarned = false;

        // A UPS self-test can raise the on-battery flag while mains is fine; don't treat that as an outage.
        bool selfTestOnly = s.OnBattery && s.TestInProgress && (s.InputVoltage ?? 0) > 100;
        if (s.OnBattery && !selfTestOnly) HandleBattery(s);
        else HandleMains();

        Tick();
    }

    /// <summary>Call often (e.g. 4x a second). Handles every time-based transition.</summary>
    public void Tick()
    {
        var now = _clock.UtcNow;
        var cfg = _cfg();

        if (PausedUntilUtc.HasValue && PausedUntilUtc.Value <= now)
        {
            PausedUntilUtc = null;
            if (State == PowerState.PausedOnBattery) StartCountdown("Pause ended while on battery");
        }

        switch (State)
        {
            case PowerState.Grace when OutageStartUtc.HasValue && now - OutageStartUtc.Value >= TimeSpan.FromSeconds(cfg.GraceSeconds):
                StartCountdown("Power still out after grace period");
                break;
            case PowerState.Countdown when CountdownEndUtc.HasValue && now >= CountdownEndUtc.Value:
                Request(new ShutdownRequest("On battery for the full countdown", false, true, DryRun));
                break;
        }
    }

    // ---------------------------------------------------------------- user commands
    /// <summary>Cancel this outage's countdown. Critical battery still triggers.</summary>
    public bool UserCancel()
    {
        switch (State)
        {
            case PowerState.Grace:
            case PowerState.Countdown:
                SetState(PowerState.Suppressed, "Cancelled by user");
                CountdownEndUtc = null;
                return true;
            case PowerState.RunningActions:
                AbortActionsRequested?.Invoke("Cancelled by user");
                ActiveRequest = null;
                SetState(PowerState.Suppressed, "Cancelled by user during actions");
                return true;
            default:
                return false;
        }
    }

    public bool UserShutdownNow()
    {
        if (State is not (PowerState.Grace or PowerState.Countdown or PowerState.Suppressed or PowerState.PausedOnBattery))
            return false;
        Request(new ShutdownRequest("Shut down now (user)", false, true, DryRun));
        return true;
    }

    public void Pause(TimeSpan? duration)
    {
        PausedUntilUtc = duration.HasValue ? _clock.UtcNow + duration.Value : DateTime.MaxValue;
        if (State is PowerState.Grace or PowerState.Countdown)
        {
            CountdownEndUtc = null;
            SetState(PowerState.PausedOnBattery, "Protection paused");
        }
    }

    public void Resume()
    {
        PausedUntilUtc = null;
        if (State == PowerState.PausedOnBattery) StartCountdown("Protection resumed while on battery");
    }

    /// <summary>The app finished (or gave up on) the pre-shutdown actions.</summary>
    public void ActionsFinished()
    {
        if (State != PowerState.RunningActions || ActiveRequest == null) return;
        Commit(ActiveRequest);
    }

    /// <summary>Forget the current outage (after resume from hibernate, or when a simulation ends).</summary>
    public void Reset(string reason)
    {
        if (OutageStartUtc.HasValue && State is not (PowerState.ShuttingDown or PowerState.DryRunDone))
            EndOutage(OutageOutcome.Interrupted);
        OutageStartUtc = null;
        CountdownEndUtc = null;
        ActiveRequest = null;
        CriticalStreak = 0;
        CriticalReason = null;
        SetState(PowerState.Unknown, reason);
    }

    // ---------------------------------------------------------------- internals
    bool DryRun => _cfg().DryRun || SimulationActive;

    void HandleMains()
    {
        CriticalStreak = 0;
        CriticalReason = null;
        switch (State)
        {
            case PowerState.Unknown:
                SetState(PowerState.OnMains, "Mains power OK");
                break;
            case PowerState.Grace:
                Restored(OutageOutcome.Blip, "Power back within grace period");
                break;
            case PowerState.Countdown:
            case PowerState.Suppressed:
            case PowerState.PausedOnBattery:
                Restored(OutageOutcome.Restored, "Power restored");
                break;
            case PowerState.RunningActions:
                if (_cfg().AbortIfPowerReturns)
                {
                    AbortActionsRequested?.Invoke("Power restored");
                    ActiveRequest = null;
                    Restored(OutageOutcome.RestoredDuringActions, "Power restored during actions - shutdown aborted");
                }
                break;
            case PowerState.DryRunDone:
                OutageStartUtc = null;
                ActiveRequest = null;
                SetState(PowerState.OnMains, "Power restored after dry run");
                break;
        }
    }

    void HandleBattery(UpsStatus s)
    {
        var cfg = _cfg();
        double cell = Battery.CellVoltage(s, Info) ?? 0;
        int? pct = Battery.Percent(s, Info);

        if (State is PowerState.Unknown or PowerState.OnMains)
        {
            OutageStartUtc = _clock.UtcNow;
            ResetStats();
            _outageSimulated = SimulationActive;
            PowerLost?.Invoke();
            if (IsPaused) SetState(PowerState.PausedOnBattery, "Power lost (protection paused)");
            else if (cfg.GraceSeconds > 0) SetState(PowerState.Grace, "Power lost");
            else StartCountdown("Power lost");
        }

        if (OutageStartUtc.HasValue)
        {
            if (cell > 0) _minCell = double.IsNaN(_minCell) ? cell : Math.Min(_minCell, cell);
            if (pct is { } p) _minPct = _minPct < 0 ? p : Math.Min(_minPct, p);
            _maxLoad = Math.Max(_maxLoad, s.LoadPercent ?? 0);
        }

        // ---- critical battery detection (needs N consecutive readings, filters momentary sag)
        string? why = null;
        if (cfg.UseUpsLowFlag && s.BatteryLow) why = "UPS reports battery low";
        else if (pct is { } p2 && p2 < cfg.CriticalPercent)
            why = $"Battery at {(Battery.PercentIsEstimate(s) ? "≈" : "")}{p2}% (limit {cfg.CriticalPercent}%)";

        if (why == null) { CriticalStreak = 0; CriticalReason = null; return; }
        CriticalStreak++;
        CriticalReason = why;
        if (CriticalStreak < cfg.CriticalSamples) return;

        if (!cfg.CriticalImmediate)
        {
            if (CriticalStreak == cfg.CriticalSamples) Warning?.Invoke($"Critical battery: {why}.");
            return;
        }
        TriggerCritical(why);
    }

    void TriggerCritical(string why)
    {
        var cfg = _cfg();
        switch (State)
        {
            case PowerState.ShuttingDown:
            case PowerState.DryRunDone:
                return;
            case PowerState.RunningActions:
                if (ActiveRequest?.Critical == true) return;
                AbortActionsRequested?.Invoke("Critical battery");
                Commit(new ShutdownRequest($"Critical battery: {why}", true, false, DryRun));
                return;
            default:
                Request(new ShutdownRequest($"Critical battery: {why}", true, cfg.CriticalRunsActions, DryRun));
                return;
        }
    }

    void StartCountdown(string reason)
    {
        CountdownEndUtc = _clock.UtcNow + TimeSpan.FromSeconds(_cfg().CountdownSeconds);
        SetState(PowerState.Countdown, reason);
        if (_cfg().CountdownSeconds == 0) Tick();
    }

    void Request(ShutdownRequest req)
    {
        CountdownEndUtc = null;
        ActiveRequest = req;
        if (req.RunActions)
        {
            SetState(PowerState.RunningActions, req.Reason);
            RunActionsRequested?.Invoke(req);   // app calls ActionsFinished() when done
        }
        else Commit(req);
    }

    void Commit(ShutdownRequest req)
    {
        ActiveRequest = req;
        var outcome = req.DryRun ? OutageOutcome.DryRun : req.Critical ? OutageOutcome.CriticalShutdown : OutageOutcome.Shutdown;
        SetState(req.DryRun ? PowerState.DryRunDone : PowerState.ShuttingDown, req.Reason);
        EndOutage(outcome);
        ShutdownCommitted?.Invoke(req);
    }

    void Restored(OutageOutcome outcome, string reason)
    {
        var dur = OutageElapsed ?? TimeSpan.Zero;
        EndOutage(outcome);
        OutageStartUtc = null;
        CountdownEndUtc = null;
        SetState(PowerState.OnMains, reason);
        PowerRestored?.Invoke(dur, outcome == OutageOutcome.Blip);
    }

    void EndOutage(OutageOutcome outcome)
    {
        if (!OutageStartUtc.HasValue) return;
        OutageEnded?.Invoke(new OutageRecord(OutageStartUtc.Value, _clock.UtcNow, outcome,
            double.IsNaN(_minCell) ? 0 : _minCell, _maxLoad, _outageSimulated, _minPct));
    }

    void ResetStats()
    {
        _minCell = double.NaN;
        _minPct = -1;
        _maxLoad = 0;
        CriticalStreak = 0;
    }

    void SetState(PowerState s, string reason)
    {
        var old = State;
        State = s;
        if (old != s || s == PowerState.Unknown) StateChanged?.Invoke(old, s, reason);
    }
}
