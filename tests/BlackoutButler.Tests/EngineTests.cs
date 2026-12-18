using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Protocol;
using Xunit;

namespace BlackoutButler.Tests;

sealed class FakeClock : IClock
{
    public DateTime UtcNow { get; set; } = new(2026, 12, 14, 1, 0, 0, DateTimeKind.Utc);
    public void Advance(double seconds) => UtcNow = UtcNow.AddSeconds(seconds);
}

/// <summary>Drives the engine like the app does: a reading every 2 s and ticks in between.</summary>
sealed class Rig
{
    public readonly FakeClock Clock = new();
    public readonly ProtectionSettings Cfg = new();
    public readonly PowerEngine E;
    public readonly List<string> Events = new();
    public readonly List<OutageRecord> Outages = new();
    public ShutdownRequest? Committed;
    public ShutdownRequest? ActionsRequested;
    public int AbortCount;
    public bool AutoFinishActions = true;

    public Rig(Action<ProtectionSettings>? configure = null)
    {
        configure?.Invoke(Cfg);
        E = new PowerEngine(() => Cfg, Clock);
        E.SetInfo(new UpsInfo { BatteryNominalVoltage = 24, RatedVoltage = 220, RatedCurrent = 4 });
        E.StateChanged += (o, n, r) => Events.Add($"{o}->{n}: {r}");
        E.PowerLost += () => Events.Add("LOST");
        E.PowerRestored += (d, blip) => Events.Add(blip ? "BLIP" : "RESTORED");
        E.RunActionsRequested += r => { ActionsRequested = r; Events.Add("ACTIONS"); if (AutoFinishActions) E.ActionsFinished(); };
        E.AbortActionsRequested += r => { AbortCount++; Events.Add("ABORT:" + r); };
        E.ShutdownCommitted += r => { Committed = r; Events.Add("COMMIT"); };
        E.OutageEnded += o => Outages.Add(o);
    }

    public UpsStatus S(bool battery, double cell = 2.24, bool low = false, int load = 19) => new()
    {
        TimestampUtc = Clock.UtcNow, OnBattery = battery, BatteryLow = low, InputVoltage = battery ? 0 : 243,
        OutputVoltage = 220, LoadPercent = load, Frequency = 50.2, BatteryVoltage = cell, Temperature = 44, BeeperOn = true,
    };

    public void Feed(bool battery, double cell = 2.24, bool low = false) => E.OnSample(S(battery, cell, low));

    /// <summary>Run for N seconds with a sample every 2 s and ticks every 0.25 s.</summary>
    public void Run(double seconds, bool battery, double cell = 2.10, bool low = false)
    {
        double t = 0;
        while (t < seconds - 1e-9)
        {
            Clock.Advance(0.25);
            t += 0.25;
            if (Math.Abs(t % 2.0) < 1e-9) Feed(battery, cell, low);
            else E.Tick();
        }
    }
}

public class EngineTests
{
    [Fact]
    public void First_mains_reading_goes_OnMains()
    {
        var r = new Rig();
        r.Feed(false);
        Assert.Equal(PowerState.OnMains, r.E.State);
        Assert.Null(r.Committed);
    }

    [Fact]
    public void Short_blip_inside_grace_is_silent()
    {
        var r = new Rig();
        r.Feed(false);
        r.Feed(true, 2.10);
        Assert.Equal(PowerState.Grace, r.E.State);
        r.Run(4, battery: true);
        Assert.Equal(PowerState.Grace, r.E.State);
        r.Feed(false);                       // back at 4 s, inside the 5 s grace
        Assert.Equal(PowerState.OnMains, r.E.State);
        Assert.Contains("BLIP", r.Events);
        Assert.Single(r.Outages);
        Assert.Equal(OutageOutcome.Blip, r.Outages[0].Outcome);
        Assert.Null(r.Committed);
    }

    [Fact]
    public void Full_outage_shuts_down_after_grace_plus_countdown()
    {
        var r = new Rig();
        r.Feed(false);
        var start = r.Clock.UtcNow;
        r.Feed(true, 2.10);
        r.Run(5.0, battery: true);
        Assert.Equal(PowerState.Countdown, r.E.State);
        Assert.InRange(r.E.CountdownRemaining!.Value.TotalSeconds, 29.0, 30.0);
        r.Run(29.75, battery: true);
        Assert.Null(r.Committed);
        r.Run(0.5, battery: true);
        Assert.NotNull(r.Committed);
        Assert.Equal(PowerState.ShuttingDown, r.E.State);
        Assert.False(r.Committed!.Critical);
        Assert.True(r.Committed.RunActions);
        Assert.InRange((r.Clock.UtcNow - start).TotalSeconds, 35.0, 35.5);
        Assert.Equal(OutageOutcome.Shutdown, r.Outages.Single().Outcome);
    }

    [Fact]
    public void Generator_switchover_of_20s_cancels_countdown()
    {
        var r = new Rig();
        r.Feed(false);
        r.Feed(true);
        r.Run(20, battery: true);
        Assert.Equal(PowerState.Countdown, r.E.State);
        r.Run(2, battery: false);
        Assert.Equal(PowerState.OnMains, r.E.State);
        Assert.Contains("RESTORED", r.Events);
        Assert.Null(r.Committed);
        Assert.Equal(OutageOutcome.Restored, r.Outages.Single().Outcome);
    }

    [Fact]
    public void Zero_grace_starts_countdown_immediately()
    {
        var r = new Rig(c => c.GraceSeconds = 0);
        r.Feed(false);
        r.Feed(true);
        Assert.Equal(PowerState.Countdown, r.E.State);
    }

    [Fact]
    public void Zero_grace_and_zero_countdown_shuts_down_on_first_battery_reading()
    {
        var r = new Rig(c => { c.GraceSeconds = 0; c.CountdownSeconds = 0; });
        r.Feed(false);
        r.Feed(true);
        Assert.NotNull(r.Committed);
    }

    [Fact]
    public void Critical_voltage_needs_consecutive_readings_then_skips_countdown_and_actions()
    {
        var r = new Rig();
        r.Feed(false);
        r.Feed(true, 1.75);
        Assert.Null(r.Committed);
        r.Feed(true, 2.00);                  // recovers -> streak resets
        r.Feed(true, 1.75);
        r.Feed(true, 1.75);
        Assert.Null(r.Committed);
        r.Feed(true, 1.75);                  // third in a row
        Assert.NotNull(r.Committed);
        Assert.True(r.Committed!.Critical);
        Assert.False(r.Committed.RunActions);
        Assert.Null(r.ActionsRequested);
        Assert.Equal(OutageOutcome.CriticalShutdown, r.Outages.Single().Outcome);
    }

    [Fact]
    public void Ups_low_flag_triggers_critical()
    {
        var r = new Rig();
        r.Feed(false);
        for (int i = 0; i < 3; i++) r.Feed(true, 2.05, low: true);
        Assert.True(r.Committed?.Critical);
        Assert.Contains("battery low", r.Committed!.Reason);
    }

    [Fact]
    public void Low_flag_ignored_when_option_off()
    {
        var r = new Rig(c => c.UseUpsLowFlag = false);
        r.Feed(false);
        for (int i = 0; i < 5; i++) r.Feed(true, 2.05, low: true);
        Assert.Null(r.Committed);
    }

    [Fact]
    public void Critical_checkbox_off_only_warns()
    {
        var r = new Rig(c => c.CriticalImmediate = false);
        string? warning = null;
        r.E.Warning += w => warning = w;
        r.Feed(false);
        for (int i = 0; i < 4; i++) r.Feed(true, 1.70);
        Assert.Null(r.Committed);
        Assert.NotNull(warning);
        Assert.Equal(PowerState.Grace, r.E.State);
    }

    [Fact]
    public void Critical_can_run_actions_when_configured()
    {
        var r = new Rig(c => c.CriticalRunsActions = true);
        r.Feed(false);
        for (int i = 0; i < 3; i++) r.Feed(true, 1.70);
        Assert.NotNull(r.ActionsRequested);
        Assert.True(r.Committed!.Critical);
    }

    [Fact]
    public void Momentary_sag_on_power_loss_does_not_trigger_critical()
    {
        // Real unit dropped from 2.21 to 2.00 V/cell within seconds of the outage.
        var r = new Rig();
        r.Feed(false);
        r.Feed(true, 2.10);
        r.Feed(true, 2.03);
        r.Feed(true, 2.00);
        Assert.Null(r.Committed);
        Assert.Equal(0, r.E.CriticalStreak);
    }

    [Fact]
    public void User_cancel_suppresses_until_mains_but_critical_still_fires()
    {
        var r = new Rig();
        r.Feed(false);
        r.Feed(true);
        r.Run(10, battery: true);
        Assert.True(r.E.UserCancel());
        Assert.Equal(PowerState.Suppressed, r.E.State);
        r.Run(120, battery: true);
        Assert.Null(r.Committed);
        r.Run(6, battery: true, cell: 1.70);
        Assert.True(r.Committed?.Critical);
    }

    [Fact]
    public void Cancel_then_power_back_then_new_outage_counts_down_again()
    {
        var r = new Rig();
        r.Feed(false);
        r.Feed(true);
        r.Run(10, battery: true);
        r.E.UserCancel();
        r.Run(2, battery: false);
        Assert.Equal(PowerState.OnMains, r.E.State);
        r.Run(2, battery: true);
        Assert.Equal(PowerState.Grace, r.E.State);
        r.Run(40, battery: true);
        Assert.NotNull(r.Committed);
    }

    [Fact]
    public void Power_return_during_actions_aborts_shutdown()
    {
        var r = new Rig { AutoFinishActions = false };
        r.Feed(false);
        r.Feed(true);
        r.Run(36, battery: true);
        Assert.Equal(PowerState.RunningActions, r.E.State);
        r.Run(2, battery: false);
        Assert.Equal(1, r.AbortCount);
        Assert.Equal(PowerState.OnMains, r.E.State);
        r.E.ActionsFinished();               // late completion must be ignored
        Assert.Null(r.Committed);
        Assert.Equal(OutageOutcome.RestoredDuringActions, r.Outages.Single().Outcome);
    }

    [Fact]
    public void Power_return_during_actions_continues_when_abort_disabled()
    {
        var r = new Rig(c => c.AbortIfPowerReturns = false) { AutoFinishActions = false };
        r.Feed(false);
        r.Feed(true);
        r.Run(36, battery: true);
        r.Run(2, battery: false);
        Assert.Equal(PowerState.RunningActions, r.E.State);
        r.E.ActionsFinished();
        Assert.NotNull(r.Committed);
    }

    [Fact]
    public void Critical_during_slow_actions_cuts_them_short()
    {
        var r = new Rig { AutoFinishActions = false };
        r.Feed(false);
        r.Feed(true);
        r.Run(36, battery: true);
        Assert.Equal(PowerState.RunningActions, r.E.State);
        r.Run(6, battery: true, cell: 1.70);
        Assert.Equal(1, r.AbortCount);
        Assert.True(r.Committed?.Critical);
        Assert.Equal(PowerState.ShuttingDown, r.E.State);
    }

    [Fact]
    public void Link_loss_during_countdown_keeps_counting()
    {
        var r = new Rig();
        r.Feed(false);
        r.Feed(true);
        r.Run(10, battery: true);
        r.E.OnLinkLost();
        for (int i = 0; i < 160; i++) { r.Clock.Advance(0.25); r.E.Tick(); }
        Assert.NotNull(r.Committed);
    }

    [Fact]
    public void Link_loss_on_mains_never_shuts_down()
    {
        var r = new Rig();
        r.Feed(false);
        r.E.OnLinkLost();
        for (int i = 0; i < 1000; i++) { r.Clock.Advance(0.25); r.E.Tick(); }
        Assert.Null(r.Committed);
        Assert.Equal(PowerState.OnMains, r.E.State);
    }

    [Fact]
    public void Pause_blocks_countdown_until_it_expires()
    {
        var r = new Rig();
        r.Feed(false);
        r.E.Pause(TimeSpan.FromSeconds(60));
        r.Feed(true);
        Assert.Equal(PowerState.PausedOnBattery, r.E.State);
        r.Run(58, battery: true);
        Assert.Null(r.Committed);
        r.Run(4, battery: true);
        Assert.Equal(PowerState.Countdown, r.E.State);      // fresh, full countdown after pause
        r.Run(31, battery: true);
        Assert.NotNull(r.Committed);
    }

    [Fact]
    public void Pause_does_not_block_critical()
    {
        var r = new Rig();
        r.Feed(false);
        r.E.Pause(null);
        r.Run(6, battery: true, cell: 1.70);
        Assert.True(r.Committed?.Critical);
    }

    [Fact]
    public void Pausing_mid_countdown_and_resuming_restarts_countdown()
    {
        var r = new Rig();
        r.Feed(false);
        r.Feed(true);
        r.Run(20, battery: true);
        r.E.Pause(null);
        Assert.Equal(PowerState.PausedOnBattery, r.E.State);
        r.Run(100, battery: true);
        r.E.Resume();
        Assert.Equal(PowerState.Countdown, r.E.State);
        Assert.InRange(r.E.CountdownRemaining!.Value.TotalSeconds, 29.5, 30);
    }

    [Fact]
    public void Shut_down_now_from_countdown()
    {
        var r = new Rig();
        r.Feed(false);
        Assert.False(r.E.UserShutdownNow());       // not on battery: refused
        r.Feed(true);
        r.Run(6, battery: true);
        Assert.True(r.E.UserShutdownNow());
        Assert.NotNull(r.Committed);
        Assert.True(r.Committed!.RunActions);
    }

    [Fact]
    public void Dry_run_never_reaches_ShuttingDown_and_recovers_on_mains()
    {
        var r = new Rig(c => c.DryRun = true);
        r.Feed(false);
        r.Feed(true);
        r.Run(40, battery: true);
        Assert.Equal(PowerState.DryRunDone, r.E.State);
        Assert.True(r.Committed!.DryRun);
        Assert.Equal(OutageOutcome.DryRun, r.Outages.Single().Outcome);
        r.Run(2, battery: false);
        Assert.Equal(PowerState.OnMains, r.E.State);
    }

    [Fact]
    public void Simulation_forces_dry_run_and_flags_record()
    {
        var r = new Rig();
        r.Feed(false);
        r.E.SimulationActive = true;
        r.Feed(true);
        r.Run(40, battery: true);
        Assert.True(r.Committed!.DryRun);
        Assert.True(r.Outages.Single().Simulated);
    }

    [Fact]
    public void Commit_happens_exactly_once()
    {
        var r = new Rig();
        int commits = 0;
        r.E.ShutdownCommitted += _ => commits++;
        r.Feed(false);
        r.Feed(true);
        r.Run(40, battery: true);
        r.Run(20, battery: true, cell: 1.6);    // critical after commit must not re-commit
        r.Run(10, battery: false);
        Assert.Equal(1, commits);
        Assert.Equal(PowerState.ShuttingDown, r.E.State);
    }

    [Fact]
    public void Reset_after_hibernate_resume_restarts_cleanly()
    {
        var r = new Rig(c => c.Mode = ShutdownMode.Hibernate);
        r.Feed(false);
        r.Feed(true);
        r.Run(40, battery: true);
        Assert.Equal(PowerState.ShuttingDown, r.E.State);
        r.E.Reset("Resumed from hibernate");
        Assert.Equal(PowerState.Unknown, r.E.State);
        r.Feed(false);
        Assert.Equal(PowerState.OnMains, r.E.State);
    }

    [Fact]
    public void Outage_record_tracks_min_voltage_and_max_load()
    {
        var r = new Rig();
        r.Feed(false);
        r.E.OnSample(r.S(true, 2.10, load: 18));
        r.E.OnSample(r.S(true, 2.00, load: 25));
        r.E.OnSample(r.S(true, 2.05, load: 20));
        r.Run(2, battery: false);
        var o = r.Outages.Single();
        Assert.Equal(2.00, o.MinCellVoltage, 3);
        Assert.Equal(25, o.MaxLoad);
    }

    [Fact]
    public void Self_test_with_mains_present_is_not_an_outage()
    {
        var r = new Rig();
        r.Feed(false);
        // on-battery + test bits, mains still 243 V
        r.E.OnSample(r.S(true, 2.1) with { InputVoltage = 243, TestInProgress = true });
        Assert.Equal(PowerState.OnMains, r.E.State);
        // a real outage during a test (mains gone) still counts
        r.E.OnSample(r.S(true, 2.1) with { TestInProgress = true });
        Assert.Equal(PowerState.Grace, r.E.State);
    }

    [Fact]
    public void Critical_uses_reported_percent_when_available()
    {
        var r = new Rig();
        r.Feed(false);
        for (int i = 0; i < 3; i++) r.E.OnSample(new UpsStatus { TimestampUtc = r.Clock.UtcNow, OnBattery = true, ChargePercent = 25 });
        Assert.Null(r.Committed);
        for (int i = 0; i < 3; i++) r.E.OnSample(new UpsStatus { TimestampUtc = r.Clock.UtcNow, OnBattery = true, ChargePercent = 15 });
        Assert.True(r.Committed?.Critical);
        Assert.Contains("15%", r.Committed!.Reason);
        Assert.DoesNotContain("≈", r.Committed.Reason);
    }

    [Fact]
    public void Ups_with_only_an_on_battery_flag_still_protects()
    {
        // Learned USB profile: nothing but OnBattery is known.
        var r = new Rig();
        r.E.SetInfo(new UpsInfo());
        r.E.OnSample(new UpsStatus { TimestampUtc = r.Clock.UtcNow, OnBattery = false });
        for (int i = 0; i < 160; i++)
        {
            r.Clock.Advance(0.25);
            if (i % 8 == 0) r.E.OnSample(new UpsStatus { TimestampUtc = r.Clock.UtcNow, OnBattery = true });
            else r.E.Tick();
        }
        Assert.NotNull(r.Committed);
        Assert.False(r.Committed!.Critical);
        Assert.Equal(-1, r.Outages.Single().MinPercent);
    }
}
