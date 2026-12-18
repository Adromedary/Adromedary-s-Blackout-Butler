using System.Collections.Concurrent;
using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Protocol;
using BlackoutButler.Core.Ups;
using Xunit;

namespace BlackoutButler.Tests;

public class DriverTests
{
    static DateTime Now() => DateTime.UtcNow;
    static readonly ConnectionSettings Cfg = new();

    static IUpsDriver? Detect(FakeSerialUps ups) =>
        SerialCandidates.ForPort(ups.Name, Cfg, (_, _, _) => ups, Now).TryOpen();

    [Fact]
    public void Serial_detection_finds_megatec_first()
    {
        var d = Detect(new FakeSerialUps(FakeProtocol.Megatec))!;
        Assert.Equal(DriverIds.MegatecSerial, d.Info.Driver);
        Assert.Equal(880, d.Info.RatedVA);
        Assert.Equal(12, d.Info.Cells);
        Assert.Equal("R1.00.48", d.Info.Firmware);
        Assert.True(d.Info.Caps.HasFlag(UpsCaps.Beeper));
    }

    [Fact]
    public void Serial_detection_falls_through_to_voltronic()
    {
        var ups = new FakeSerialUps(FakeProtocol.Voltronic) { OnBattery = true, Charge = 64 };
        var d = Detect(ups)!;
        Assert.Equal(DriverIds.VoltronicSerial, d.Info.Driver);
        Assert.Contains("PI30", d.Info.Protocol);
        Assert.Equal(24, d.Info.Cells);
        var s = d.Poll()!;
        Assert.True(s.OnBattery);
        Assert.Equal(64, s.ChargePercent);
        Assert.Throws<NotSupportedException>(() => d.SetBeeper(false));
    }

    [Fact]
    public void Serial_detection_falls_through_to_apc_smart()
    {
        var ups = new FakeSerialUps(FakeProtocol.ApcSmart) { Charge = 88 };
        var d = Detect(ups)!;
        Assert.Equal(DriverIds.ApcSmartSerial, d.Info.Driver);
        Assert.Equal("Smart-UPS 1000", d.Info.Model);
        var s = d.Poll()!;
        Assert.False(s.OnBattery);
        Assert.Equal(88, s.ChargePercent);
        Assert.Equal(2520, s.RuntimeSeconds);
        ups.OnBattery = true; ups.LowFlag = true;
        s = d.Poll()!;
        Assert.True(s.OnBattery);
        Assert.True(s.BatteryLow);
    }

    [Fact]
    public void Silent_port_yields_no_driver_and_is_closed()
    {
        var ups = new FakeSerialUps(FakeProtocol.Silent);
        Assert.Null(Detect(ups));
        Assert.False(ups.IsOpen);
    }

    [Fact]
    public void Busy_port_throws_port_busy()
    {
        Assert.Throws<PortBusyException>(() => Detect(new FakeSerialUps { Busy = true }));
    }

    [Fact]
    public void Megatec_driver_commands()
    {
        var ups = new FakeSerialUps();
        var d = Detect(ups)!;
        d.SetBeeper(false);
        Assert.False(ups.Beeper);
        Assert.Single(ups.Sent, "Q");
        d.SetBeeper(false);
        Assert.Single(ups.Sent, "Q");          // no second toggle
        d.ScheduleUpsOff(120);
        Assert.Equal("S02", ups.PendingShutdown);
        d.CancelUpsOff();
        Assert.Null(ups.PendingShutdown);
        d.StartSelfTest();
        Assert.True(ups.Testing);
    }

    [Fact]
    public void Megatec_over_usb_hid_roundtrip()
    {
        var hid = new FakeHid();
        var d = MegatecHidDriver.Probe(hid, Now)!;
        Assert.Equal(DriverIds.MegatecHid, d.Info.Driver);
        Assert.Equal("UPSCO", d.Info.Manufacturer);
        Assert.Equal("MINI800", d.Info.Model);
        Assert.False(d.Poll()!.OnBattery);
        hid.OnBattery = true;
        Assert.True(d.Poll()!.OnBattery);
    }

    [Fact]
    public void Megatec_hid_probe_rejects_non_megatec_device()
    {
        Assert.Null(MegatecHidDriver.Probe(new FakeHid { MegatecMode = false }, Now));
    }

    [Fact]
    public void Windows_power_driver_maps_status()
    {
        WindowsPowerReading r = new(true, 100, null, true, false, false, true);
        var d = new WindowsPowerDriver(() => r, Now, "HID UPS Battery");
        Assert.False(d.Poll()!.OnBattery);
        r = new(false, 18, 420, true, true, false, false);
        var s = d.Poll()!;
        Assert.True(s.OnBattery);
        Assert.True(s.BatteryLow);
        Assert.Equal(18, s.ChargePercent);
        Assert.Equal(420, s.RuntimeSeconds);
        r = new(null, null, null, false, false, false, false);
        Assert.Null(d.Poll());
    }

    [Fact]
    public void Learned_driver_reads_the_flag_bit()
    {
        var hid = new FakeHid { MegatecMode = false, VendorId = 0x0925, ProductId = 0x1234 };
        var p = new LearnedProfile { VendorId = 0x0925, ProductId = 0x1234, Source = LearnSource.Feature, ReportId = 5, ByteIndex = 2, Mask = 0x02, SetMeansBattery = true };
        var d = new LearnedHidDriver(hid, p, Now);
        Assert.False(d.Poll()!.OnBattery);
        hid.OnBattery = true;
        Assert.True(d.Poll()!.OnBattery);
        Assert.Equal("USB 0925:1234", d.Info.Target);
    }
}

public class LearnTests
{
    static Dictionary<string, byte[]> Snap(FakeHid h) => new() { [LearnCandidate.Key('F', 5)] = h.GetFeature(5)! };

    static Dictionary<LearnPhase, List<Dictionary<string, byte[]>>> Record(FakeHid h, bool withReturn = true, double jitter = 0)
    {
        var d = new Dictionary<LearnPhase, List<Dictionary<string, byte[]>>>();
        var rnd = new Random(1);
        void Take(LearnPhase p, bool batt)
        {
            h.OnBattery = batt;
            d[p] = new();
            for (int i = 0; i < 5; i++) { h.InputVolts = 243 + rnd.NextDouble() * jitter; d[p].Add(Snap(h)); }
        }
        Take(LearnPhase.Mains, false);
        Take(LearnPhase.Battery, true);
        if (withReturn) Take(LearnPhase.MainsAgain, false);
        return d;
    }

    [Fact]
    public void Finds_the_status_bit_and_ignores_counters_and_measurements()
    {
        var h = new FakeHid { MegatecMode = false };
        var c = LearnAnalyzer.Analyze(Record(h, jitter: 6));
        Assert.NotEmpty(c);
        var best = c[0];
        Assert.Equal("F:05", best.Source);
        Assert.Equal(2, best.ByteIndex);
        Assert.Equal(0x02, best.Mask);
        Assert.True(best.SetMeansBattery);
        Assert.True(best.ConfirmedOnReturn);
        Assert.DoesNotContain(c, x => x.ByteIndex == 1);          // the counter byte is noise
        Assert.All(c.Where(x => x.ByteIndex == 3), x => Assert.True(x.Score < best.Score));   // the voltage byte loses
    }

    [Fact]
    public void Works_without_the_power_return_phase_but_scores_lower()
    {
        var h = new FakeHid { MegatecMode = false };
        var c = LearnAnalyzer.Analyze(Record(h, withReturn: false));
        Assert.Equal(2, c[0].ByteIndex);
        Assert.False(c[0].ConfirmedOnReturn);
    }

    [Fact]
    public void Nothing_flipping_means_no_candidates()
    {
        var d = new Dictionary<LearnPhase, List<Dictionary<string, byte[]>>>
        {
            [LearnPhase.Mains] = new() { new() { ["F:01"] = new byte[] { 1, 7 } }, new() { ["F:01"] = new byte[] { 1, 7 } } },
            [LearnPhase.Battery] = new() { new() { ["F:01"] = new byte[] { 1, 7 } }, new() { ["F:01"] = new byte[] { 1, 7 } } },
        };
        Assert.Empty(LearnAnalyzer.Analyze(d));
    }

    [Fact]
    public void A_bit_that_does_not_come_back_is_rejected()
    {
        byte[] M(byte v) => new byte[] { 1, v };
        var d = new Dictionary<LearnPhase, List<Dictionary<string, byte[]>>>
        {
            [LearnPhase.Mains] = new() { new() { ["F:01"] = M(0) }, new() { ["F:01"] = M(0) } },
            [LearnPhase.Battery] = new() { new() { ["F:01"] = M(4) }, new() { ["F:01"] = M(4) } },
            [LearnPhase.MainsAgain] = new() { new() { ["F:01"] = M(4) }, new() { ["F:01"] = M(4) } },
        };
        Assert.Empty(LearnAnalyzer.Analyze(d));
    }

    [Fact]
    public void Candidate_becomes_profile()
    {
        var h = new FakeHid { MegatecMode = false };
        var p = LearnAnalyzer.Analyze(Record(h))[0].ToProfile(0x0925, 0x1234, "My UPS");
        Assert.Equal(LearnSource.Feature, p.Source);
        Assert.Equal(5, p.ReportId);
        Assert.Equal("0925:1234", p.VidPid);
    }

    [Fact]
    public void Change_detection_ignores_noisy_bits()
    {
        var h = new FakeHid { MegatecMode = false };
        var calm = Enumerable.Range(0, 4).Select(_ => Snap(h)).ToList();
        var noisy = LearnAnalyzer.NoisyBits(calm);
        Assert.False(LearnAnalyzer.Changed(calm[0], Snap(h), noisy));   // only the counter moved
        h.OnBattery = true;
        Assert.True(LearnAnalyzer.Changed(calm[0], Snap(h), noisy));
    }
}

public class MonitorTests
{
    sealed class Harness : IDisposable
    {
        public readonly ConcurrentQueue<MonitorEvent> Events = new();
        public readonly UpsMonitor M;
        public readonly FakeCatalog Catalog;

        public Harness(params DriverCandidate[] c)
        {
            Catalog = new FakeCatalog(c);
            M = new UpsMonitor(new ConnectionSettings { PollIntervalMs = 500 }, Catalog) { ReconnectDelayMs = 100 };
            M.Event += e => Events.Enqueue(e);
        }

        public T WaitFor<T>(Func<T, bool>? pred = null, int ms = 5000) where T : MonitorEvent
        {
            var until = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < until)
            {
                var hit = Events.OfType<T>().FirstOrDefault(e => pred == null || pred(e));
                if (hit != null) return hit;
                Thread.Sleep(20);
            }
            throw new TimeoutException($"No {typeof(T).Name} within {ms} ms. Got: {string.Join(", ", Events)}");
        }

        public void Clear() { while (Events.TryDequeue(out _)) { } }
        public void Dispose() => M.Dispose();
    }

    static DriverCandidate Serial(FakeSerialUps u) =>
        SerialCandidates.ForPort(u.Name, new ConnectionSettings(), (_, _, _) => u, () => DateTime.UtcNow);

    [Fact]
    public void Skips_silent_and_busy_ports_and_connects()
    {
        var dead = new FakeSerialUps(FakeProtocol.Silent, "COM1");
        var busy = new FakeSerialUps(name: "COM3") { Busy = true };
        var ups = new FakeSerialUps(name: "COM5");
        using var h = new Harness(Serial(dead), Serial(busy), Serial(ups));
        h.M.Start();
        var c = h.WaitFor<ConnectedEvent>();
        Assert.Equal("COM5", c.Info.Target);
        h.WaitFor<PortBusyEvent>(e => e.Port == "COM3");
        h.WaitFor<ScanEvent>(e => e.Message.Contains("COM1"));
        h.WaitFor<SampleEvent>();
    }

    [Fact]
    public void Samples_follow_ups_state()
    {
        var ups = new FakeSerialUps();
        using var h = new Harness(Serial(ups));
        h.M.Start();
        h.WaitFor<SampleEvent>(e => !e.Status.OnBattery);
        ups.OnBattery = true;
        h.WaitFor<SampleEvent>(e => e.Status.OnBattery && e.Status.InputVoltage == 0);
    }

    [Fact]
    public void Commands_run_between_polls_and_report_unsupported()
    {
        var ups = new FakeSerialUps();
        using var h = new Harness(Serial(ups));
        h.M.Start();
        h.WaitFor<ConnectedEvent>();
        Assert.True(h.M.EnqueueAndWait(new UpsCommand(UpsCommandKind.SetBeeper, Flag: false), 3000));
        Assert.False(ups.Beeper);
        h.WaitFor<CommandResultEvent>(e => e.Command == "Beeper" && e.Ok);
        h.M.EnqueueAndWait(new UpsCommand(UpsCommandKind.ScheduleUpsOff, Seconds: 120), 3000);
        Assert.Equal("S02", ups.PendingShutdown);
    }

    [Fact]
    public void Unsupported_command_fails_politely()
    {
        var ups = new FakeSerialUps(FakeProtocol.Voltronic);
        using var h = new Harness(Serial(ups));
        h.M.Start();
        h.WaitFor<ConnectedEvent>();
        h.M.EnqueueAndWait(new UpsCommand(UpsCommandKind.SetBeeper, Flag: false), 3000);
        h.WaitFor<CommandResultEvent>(e => !e.Ok && e.Message.Contains("beeper"));
        h.WaitFor<SampleEvent>();       // still polling afterwards
    }

    [Fact]
    public void Drops_after_silence_and_reconnects()
    {
        var ups = new FakeSerialUps();
        using var h = new Harness(Serial(ups));
        h.M.Start();
        h.WaitFor<ConnectedEvent>();
        ups.Protocol = FakeProtocol.Silent;
        h.WaitFor<DisconnectedEvent>(ms: 10000);
        h.Clear();
        ups.Protocol = FakeProtocol.Megatec;
        h.WaitFor<ConnectedEvent>(ms: 10000);
    }

    [Fact]
    public void Suspend_releases_the_port_and_resume_reconnects()
    {
        var ups = new FakeSerialUps();
        using var h = new Harness(Serial(ups));
        h.M.Start();
        h.WaitFor<ConnectedEvent>();
        h.M.Suspend();
        Assert.False(ups.IsOpen);
        Assert.True(h.M.Suspended);
        h.Clear();
        Thread.Sleep(600);
        Assert.Empty(h.Events.OfType<ConnectedEvent>());
        h.M.Resume();
        h.WaitFor<ConnectedEvent>();
    }

    [Fact]
    public void Nothing_found_reports_once()
    {
        using var h = new Harness(Serial(new FakeSerialUps(FakeProtocol.Silent, "COM1")));
        h.M.Start();
        h.WaitFor<DisconnectedEvent>();
        Thread.Sleep(500);
        Assert.Single(h.Events.OfType<DisconnectedEvent>());
    }

    [Fact]
    public void Usb_and_serial_candidates_mix()
    {
        var hid = new FakeHid();
        using var h = new Harness(
            Serial(new FakeSerialUps(FakeProtocol.Silent, "COM1")),
            new DriverCandidate(DriverIds.MegatecHid, "0665:5161", "USB 0665:5161", () => MegatecHidDriver.Probe(hid, () => DateTime.UtcNow)));
        h.M.Start();
        Assert.Equal(DriverIds.MegatecHid, h.WaitFor<ConnectedEvent>().Info.Driver);
    }

    [Fact]
    public void Simulator_reaches_critical()
    {
        var sim = new OutageSimulator();
        var t = DateTime.UtcNow;
        sim.Start(t, critical: true);
        var real = new UpsStatus { BatteryVoltage = 2.24, InputVoltage = 243, LoadPercent = 19 };
        var c = sim.Make(real, t);
        Assert.True(c.OnBattery);
        Assert.True(c.BatteryLow);
        Assert.Equal(0, c.InputVoltage);
        Assert.True(Battery.Percent(c, new UpsInfo { BatteryNominalVoltage = 24 }) < 20);
    }
}
