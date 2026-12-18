using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Logging;
using BlackoutButler.Core.Protocol;
using BlackoutButler.Core.Ups;
using BlackoutButler.Win;

namespace BlackoutButler.App;

/// <summary>What Learn mode found and how to connect to it from now on.</summary>
internal sealed record LearnResult(string Summary, string Driver, string Target, int? Baud = null, bool? Dtr = null, LearnedProfile? Profile = null);

/// <summary>
/// Guided discovery for a UPS that wasn't recognised:
///   1. unplug / replug the UPS's USB cable → we see exactly which device it is;
///   2. try every known protocol on it;
///   3. if none fits: record what it reports on mains, during a short power cut, and after → find the flag.
/// Runs on a worker thread; <see cref="Changed"/> reports progress for the UI.
/// </summary>
internal sealed class LearnSession
{
    public sealed record View(string Step, string Title, string Text, int Percent, bool CanSkip, bool CanConfirm, string ConfirmLabel,
                              bool Done, bool Success, string? Detail);

    public event Action<View>? Changed;
    public LearnResult? Result { get; private set; }
    public View Current { get; private set; } = new("idle", "", "", 0, false, false, "", false, false, null);

    readonly CancellationTokenSource _cts = new();
    readonly ManualResetEventSlim _skip = new(false), _confirm = new(false);
    static DateTime Now() => DateTime.UtcNow;

    public void Cancel() => _cts.Cancel();
    public void Skip() => _skip.Set();
    public void Confirm() => _confirm.Set();

    void Show(string step, string title, string text, int pct, bool canSkip = false, bool canConfirm = false, string confirm = "",
              bool done = false, bool success = false, string? detail = null)
    {
        Current = new View(step, title, text, pct, canSkip, canConfirm, confirm, done, success, detail);
        Log.Info($"Learn: {title} — {text}");
        try { Changed?.Invoke(Current); } catch { }
    }

    public Task RunAsync() => Task.Run(() =>
    {
        try { Run(_cts.Token); }
        catch (OperationCanceledException) { Show("cancelled", "Learning cancelled", "Nothing was changed.", 0, done: true); }
        catch (Exception ex)
        {
            Log.Error("Learn mode failed", ex);
            Show("failed", "Something went wrong", ex.Message, 0, done: true);
        }
    });

    static (HashSet<string> hid, HashSet<string> com) Devices()
    {
        var hid = Hid.Enumerate().Where(d => !Hid.IsHumanInput(d)).Select(d => d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var com = PortCatalog.List().Where(p => !p.IsBluetooth).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (hid, com);
    }

    bool Wait(ManualResetEventSlim ev, int ms, CancellationToken ct)
    {
        int signalled = WaitHandle.WaitAny(new[] { ev.WaitHandle, ct.WaitHandle }, ms);
        ct.ThrowIfCancellationRequested();
        return signalled == 0;
    }

    void Run(CancellationToken ct)
    {
        // ---------------------------------------------------------------- 1. unplug
        var before = Devices();
        Show("unplug", "Unplug the UPS's USB cable", "Pull the data cable (USB or serial) between the UPS and this PC. Leave the UPS itself powered on.",
             5, canSkip: true, confirm: "It's already unplugged");
        var t0 = DateTime.UtcNow;
        while (true)
        {
            if (Wait(_skip, 500, ct)) { _skip.Reset(); break; }
            var now = Devices();
            if (before.hid.Except(now.hid).Any() || before.com.Except(now.com).Any()) break;
            if (DateTime.UtcNow - t0 > TimeSpan.FromMinutes(3)) { Show("failed", "No device was unplugged", "Nothing disappeared in 3 minutes.", 0, done: true); return; }
        }

        // ---------------------------------------------------------------- 2. plug back in
        var baseline = Devices();
        Show("plug", "Now plug it back in", "Reconnect the cable. Windows may take a few seconds to set it up.", 15);
        t0 = DateTime.UtcNow;
        List<string> newHid, newCom;
        while (true)
        {
            Wait(_skip, 500, ct);
            var now = Devices();
            newHid = now.hid.Except(baseline.hid).ToList();
            newCom = now.com.Except(baseline.com).ToList();
            if (newHid.Count + newCom.Count > 0) break;
            if (DateTime.UtcNow - t0 > TimeSpan.FromMinutes(3))
            {
                Show("failed", "No new device appeared",
                     "Windows didn't see any device arrive. Check the cable, try another USB port, or install the USB-serial driver that came with the UPS.", 0, done: true);
                return;
            }
        }
        Thread.Sleep(2500);   // let Windows finish installing drivers
        ct.ThrowIfCancellationRequested();

        // ---------------------------------------------------------------- 3. identify
        Show("identify", "Found a new device — identifying it", "Trying every protocol Blackout Butler knows…", 30);
        foreach (var port in newCom)
        {
            foreach (int baud in new[] { 2400, 9600, 4800, 19200 })
                foreach (bool dtr in new[] { true, false })
                {
                    ct.ThrowIfCancellationRequested();
                    Show("identify", "Found a new serial port: " + port, $"Trying {baud} baud, DTR {(dtr ? "on" : "off")}…", 30);
                    try
                    {
                        var cfg = new ConnectionSettings { Baud = baud, Dtr = dtr };
                        using var d = SerialCandidates.ForPort(port, cfg, (p, b, t) => new SerialUpsLink(p, b, t), Now).TryOpen();
                        if (d?.Poll() != null)
                        {
                            Result = new LearnResult($"{d.Info.DisplayName} on {port} — {d.Info.Protocol}, {baud} baud", "serial", port, baud, dtr);
                            Show("success", "Recognised your UPS", Result.Summary, 100, done: true, success: true);
                            return;
                        }
                    }
                    catch (PortBusyException) { Show("failed", $"{port} is in use", "Another program holds this port — stop the UPS's own software first (UPS page).", 0, done: true); return; }
                    catch { }
                }
        }
        if (newCom.Count > 0 && newHid.Count == 0)
        {
            Show("failed", "Serial UPS not recognised",
                 $"The UPS appeared as {string.Join(", ", newCom)} but didn't answer the Megatec, Voltronic or APC protocols at any speed. " +
                 "It may need its own software. Please open an issue on GitHub with the UPS model.", 0, done: true);
            return;
        }

        var infos = Hid.Enumerate().Where(d => newHid.Contains(d.Path, StringComparer.OrdinalIgnoreCase)).ToList();
        if (infos.FirstOrDefault(Hid.IsPowerDevice) is { } pd && WindowsPower.Read() is { BatteryPresent: true })
        {
            Result = new LearnResult($"{(pd.Product.Length > 0 ? pd.Product : "USB UPS")} — standard USB power device, read through Windows' own UPS driver",
                                     DriverIds.WindowsPower, pd.VidPid);
            Show("success", "Recognised your UPS", Result.Summary, 100, done: true, success: true);
            return;
        }

        var channels = new List<(HidDeviceInfo info, HidChannel ch)>();
        try
        {
            foreach (var d in infos.GroupBy(i => i.Path).Select(g => g.First()))
            {
                try { if (Hid.Open(d) is { } ch) channels.Add((d, ch)); } catch { }
            }
            if (channels.Count == 0)
            {
                Show("failed", "Couldn't open the device", "Windows didn't allow access to the new USB device.", 0, done: true);
                return;
            }
            foreach (var (info, ch) in channels.Where(c => c.ch.OutputLength >= 2))
            {
                Show("identify", $"Found USB device {info.VidPid}", "Trying Megatec over USB…", 35);
                if (MegatecHidDriver.Probe(ch, Now) is { } m)
                {
                    Result = new LearnResult($"{m.Info.DisplayName} — Megatec over USB ({info.VidPid})", DriverIds.MegatecHid, info.VidPid);
                    Show("success", "Recognised your UPS", Result.Summary, 100, done: true, success: true);
                    return;
                }
            }

            LearnBits(channels, ct);
        }
        finally
        {
            foreach (var (_, ch) in channels) ch.Dispose();
        }
    }

    // ==================================================================== bit learning
    sealed class Recorder(List<(HidDeviceInfo info, HidChannel ch)> channels)
    {
        readonly Dictionary<int, Dictionary<byte, byte[]>> _pushed = new();

        /// <summary>One snapshot per channel (key = channel index) plus "W" = Windows' AC flag.</summary>
        public Dictionary<int, Dictionary<string, byte[]>> Snap()
        {
            var all = new Dictionary<int, Dictionary<string, byte[]>>();
            for (int i = 0; i < channels.Count; i++)
            {
                var ch = channels[i].ch;
                var s = new Dictionary<string, byte[]>();
                foreach (var id in ch.FeatureReportIds) if (ch.GetFeature(id) is { } f) s[LearnCandidate.Key('F', id)] = f;
                foreach (var id in ch.InputReportIds) if (ch.GetInputReport(id) is { } g) s[LearnCandidate.Key('G', id)] = g;
                if (!_pushed.TryGetValue(i, out var latest)) _pushed[i] = latest = new();
                for (int k = 0; k < 12; k++)
                {
                    var r = ch.ReadInput(k == 0 ? 60 : 15);
                    if (r == null) break;
                    latest[r[0]] = r;
                }
                foreach (var (id, r) in latest) s[LearnCandidate.Key('S', id)] = r;
                all[i] = s;
            }
            var w = WindowsPower.Read();
            all[-1] = new() { ["W:00"] = new[] { (byte)(w?.AcOnline == true ? 1 : 0) } };
            return all;
        }
    }

    void LearnBits(List<(HidDeviceInfo info, HidChannel ch)> channels, CancellationToken ct)
    {
        var rec = new Recorder(channels);
        var phases = new Dictionary<LearnPhase, List<Dictionary<int, Dictionary<string, byte[]>>>>();

        List<Dictionary<int, Dictionary<string, byte[]>>> Record(LearnPhase p, string title, int pctFrom)
        {
            var list = new List<Dictionary<int, Dictionary<string, byte[]>>>();
            for (int i = 0; i < 12; i++)
            {
                ct.ThrowIfCancellationRequested();
                Show(p.ToString().ToLowerInvariant(), title, "Recording what the UPS reports… keep everything as it is.", pctFrom + i);
                list.Add(rec.Snap());
                Thread.Sleep(500);
            }
            phases[p] = list;
            return list;
        }

        Record(LearnPhase.Mains, "Learning how your UPS looks on mains power", 40);
        var noisy = channels.Select((_, i) => i).Append(-1)
            .ToDictionary(i => i, i => LearnAnalyzer.NoisyBits(phases[LearnPhase.Mains].Select(s => s.GetValueOrDefault(i) ?? new()).ToList()));
        var mainsRef = phases[LearnPhase.Mains][^1];

        bool ChangedFrom(Dictionary<int, Dictionary<string, byte[]>> reference, Dictionary<int, Dictionary<string, byte[]>> now) =>
            now.Any(kv => reference.TryGetValue(kv.Key, out var r) && LearnAnalyzer.Changed(r, kv.Value, noisy[kv.Key]));

        // ---- cut
        _confirm.Reset();
        Show("cut", "Now cut the power to the UPS", "Pull the UPS's power cord from the wall (or switch off its socket). Your PC keeps running on the battery. " +
             "Keep it out for about 15 seconds.", 55, canConfirm: true, confirm: "I've cut the power");
        var t0 = DateTime.UtcNow;
        while (true)
        {
            if (Wait(_confirm, 300, ct)) { _confirm.Reset(); break; }
            if (ChangedFrom(mainsRef, rec.Snap())) break;
            if (DateTime.UtcNow - t0 > TimeSpan.FromMinutes(2)) { Show("failed", "No change seen", "The UPS reported nothing different. It may not report power loss over this connection.", 0, done: true); return; }
        }
        Thread.Sleep(3000);
        Record(LearnPhase.Battery, "Power cut detected — learning the battery state", 60);
        var battRef = phases[LearnPhase.Battery][^1];

        // ---- restore
        _confirm.Reset();
        Show("restore", "Plug the UPS back into the wall", "Restore the power now.", 75, canConfirm: true, confirm: "Power is back");
        t0 = DateTime.UtcNow;
        while (true)
        {
            if (Wait(_confirm, 300, ct)) { _confirm.Reset(); break; }
            if (ChangedFrom(battRef, rec.Snap())) break;
            if (DateTime.UtcNow - t0 > TimeSpan.FromMinutes(2)) break;
        }
        Thread.Sleep(3000);
        Record(LearnPhase.MainsAgain, "Power restored — confirming", 80);

        // ---- analyse
        Show("analyze", "Working out which signal means 'on battery'…", "", 95);
        Dictionary<LearnPhase, List<Dictionary<string, byte[]>>> For(int ch) => phases.ToDictionary(
            p => p.Key, p => p.Value.Select(s => s.GetValueOrDefault(ch) ?? new Dictionary<string, byte[]>()).ToList());

        var best = channels.Select((c, i) => (c, cands: LearnAnalyzer.Analyze(For(i))))
                           .SelectMany(x => x.cands.Select(cd => (x.c, cd)))
                           .OrderByDescending(x => x.cd.Score).ToList();
        var win = LearnAnalyzer.Analyze(For(-1)).FirstOrDefault();

        if (best.Count > 0)
        {
            var (c, cd) = best[0];
            var name = c.info.Product.Length > 0 ? c.info.Product : $"USB UPS {c.info.VidPid}";
            var profile = cd.ToProfile(c.info.VendorId, c.info.ProductId, name);
            Result = new LearnResult($"{name} ({c.info.VidPid}): {cd.Describe()}", DriverIds.LearnedHid, c.info.VidPid, Profile: profile);
            var others = best.Count > 1 ? $"{best.Count - 1} weaker candidate(s) ignored." : null;
            Show("success", "Learned your UPS",
                 "Blackout Butler now knows when this UPS is on battery. It can't read battery level or voltages from it, " +
                 "so the countdown is your protection — keep it well under your battery's runtime.", 100, done: true, success: true,
                 detail: Result.Summary + (others != null ? "\n" + others : ""));
            return;
        }
        if (win is { ConfirmedOnReturn: true })
        {
            Result = new LearnResult("Windows itself reports the power state of this UPS", DriverIds.WindowsPower, "Windows power");
            Show("success", "Recognised your UPS", Result.Summary, 100, done: true, success: true);
            return;
        }
        Show("failed", "Couldn't find a power signal",
             "The UPS's USB data didn't change in a way that clearly means 'on battery'. It may only report power loss to its own software. " +
             "Please open an issue on GitHub with the model and the log file.", 0, done: true);
    }
}
