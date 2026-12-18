using System.Collections.Concurrent;
using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Logging;
using BlackoutButler.Core.Protocol;

namespace BlackoutButler.Core.Ups;

public abstract record MonitorEvent;
public sealed record SampleEvent(UpsStatus Status) : MonitorEvent;
public sealed record ConnectedEvent(UpsInfo Info) : MonitorEvent;
public sealed record DisconnectedEvent(string Reason) : MonitorEvent;
public sealed record PortBusyEvent(string Port) : MonitorEvent;
public sealed record ScanEvent(string Message) : MonitorEvent;
public sealed record CommandResultEvent(string Command, bool Ok, string Message) : MonitorEvent;

public enum UpsCommandKind { SetBeeper, SelfTest, CancelTest, ScheduleUpsOff, CancelUpsOff, Reconnect }
public sealed record UpsCommand(UpsCommandKind Kind, bool Flag = false, int Seconds = 0, ManualResetEventSlim? Done = null);

/// <summary>A way to reach a UPS: "try Megatec/Voltronic/APC on COM5", "Megatec over USB 0665:5161"…</summary>
public sealed record DriverCandidate(string Driver, string Target, string Label, Func<IUpsDriver?> TryOpen);

/// <summary>Platform layer: lists candidates in the order they should be tried.</summary>
public interface IDriverCatalog
{
    IEnumerable<DriverCandidate> Candidates(ConnectionSettings cfg);
}

/// <summary>
/// Owns the UPS connection on a dedicated thread: finds the UPS (any supported protocol), polls it,
/// runs queued commands between polls, reconnects after failures, and can step aside for Learn mode.
/// Events are raised on the monitor thread; the app marshals them to the UI thread.
/// </summary>
public sealed class UpsMonitor : IDisposable
{
    readonly IDriverCatalog _catalog;
    readonly ConcurrentQueue<UpsCommand> _commands = new();
    readonly AutoResetEvent _wake = new(false);
    Thread? _thread;
    volatile bool _stop, _suspended;
    volatile ConnectionSettings _cfg;
    IUpsDriver? _driver;
    int _failures;
    string? _lastReason;

    public event Action<MonitorEvent>? Event;
    public UpsInfo? Info { get; private set; }
    public bool Suspended => _suspended;
    public int ReconnectDelayMs { get; set; } = 5000;
    public int FailuresBeforeDisconnect { get; set; } = 3;

    public UpsMonitor(ConnectionSettings cfg, IDriverCatalog catalog)
    {
        _cfg = cfg;
        _catalog = catalog;
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "UPS monitor" };
        _thread.Start();
    }

    public void UpdateSettings(ConnectionSettings cfg)
    {
        var old = _cfg;
        _cfg = cfg;
        if (cfg.Mode != old.Mode || cfg.Driver != old.Driver || cfg.Target != old.Target || cfg.Baud != old.Baud || cfg.Dtr != old.Dtr)
            Enqueue(new UpsCommand(UpsCommandKind.Reconnect));
    }

    public void Enqueue(UpsCommand cmd) { _commands.Enqueue(cmd); _wake.Set(); }

    public bool EnqueueAndWait(UpsCommand cmd, int timeoutMs)
    {
        using var done = new ManualResetEventSlim(false);
        Enqueue(cmd with { Done = done });
        return done.Wait(timeoutMs);
    }

    /// <summary>Release the UPS (ports, USB handles) so Learn mode can use them. Blocks until released.</summary>
    public void Suspend(int timeoutMs = 5000)
    {
        _suspended = true;
        EnqueueAndWait(new UpsCommand(UpsCommandKind.Reconnect), timeoutMs);
    }

    public void Resume()
    {
        _suspended = false;
        _lastReason = null;
        _wake.Set();
    }

    void Raise(MonitorEvent e)
    {
        try { Event?.Invoke(e); } catch (Exception ex) { Log.Error("Monitor event handler failed", ex); }
    }

    void Run()
    {
        while (!_stop)
        {
            try
            {
                if (_suspended)
                {
                    Drop(null);
                    WaitOrCommand(1000);
                    continue;
                }
                if (_driver == null && !TryConnect())
                {
                    WaitOrCommand(ReconnectDelayMs);
                    continue;
                }
                DrainCommands();
                if (_driver == null) continue;

                var st = _driver.Poll();
                if (st != null)
                {
                    _failures = 0;
                    Raise(new SampleEvent(st));
                }
                else
                {
                    _failures++;
                    Log.Warn($"No valid reading from {Info?.Target} ({_failures}/{FailuresBeforeDisconnect})");
                    if (_failures >= FailuresBeforeDisconnect) Drop("The UPS stopped answering");
                }
            }
            catch (Exception ex)
            {
                Log.Error("UPS communication error", ex);
                Drop("Communication error: " + ex.Message);
            }
            WaitOrCommand(_cfg.PollIntervalMs);
        }
        Drop(null);
    }

    void WaitOrCommand(int ms)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!_stop)
        {
            var left = until - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return;
            if (_wake.WaitOne(left))
            {
                if (_stop) return;
                if (!_commands.IsEmpty)
                {
                    DrainCommands();
                    if (_driver == null) return;     // reconnect requested
                }
                else if (!_suspended && _driver == null) return;   // resumed
            }
        }
    }

    void DrainCommands()
    {
        while (_commands.TryDequeue(out var cmd))
        {
            try { Execute(cmd); }
            catch (NotSupportedException ex) { Raise(new CommandResultEvent(cmd.Kind.ToString(), false, ex.Message)); }
            catch (Exception ex)
            {
                Log.Error($"UPS command {cmd.Kind} failed", ex);
                Raise(new CommandResultEvent(cmd.Kind.ToString(), false, ex.Message));
            }
            finally { cmd.Done?.Set(); }
        }
    }

    void Execute(UpsCommand cmd)
    {
        if (cmd.Kind == UpsCommandKind.Reconnect)
        {
            Drop(_suspended ? null : "Reconnecting");
            return;
        }
        var d = _driver;
        if (d == null) { Raise(new CommandResultEvent(cmd.Kind.ToString(), false, "UPS not connected")); return; }
        switch (cmd.Kind)
        {
            case UpsCommandKind.SetBeeper:
                d.SetBeeper(cmd.Flag);
                Raise(new CommandResultEvent("Beeper", true, cmd.Flag ? "Beeper enabled" : "Beeper muted"));
                if (d.Poll() is { } after) Raise(new SampleEvent(after));
                break;
            case UpsCommandKind.SelfTest:
                d.StartSelfTest();
                Raise(new CommandResultEvent("SelfTest", true, "Battery self-test started"));
                break;
            case UpsCommandKind.CancelTest:
                d.CancelSelfTest();
                Raise(new CommandResultEvent("CancelTest", true, "Self-test cancel sent"));
                break;
            case UpsCommandKind.ScheduleUpsOff:
                d.ScheduleUpsOff(cmd.Seconds);
                Log.Info($"UPS told to switch its output off in ~{cmd.Seconds} s");
                Raise(new CommandResultEvent("UpsOff", true, $"UPS will switch its output off in about {MegatecParser.EffectiveShutdownDelay(cmd.Seconds)} s"));
                break;
            case UpsCommandKind.CancelUpsOff:
                d.CancelUpsOff();
                Raise(new CommandResultEvent("CancelUpsOff", true, "Pending UPS switch-off cancelled"));
                break;
        }
    }

    bool TryConnect()
    {
        var cfg = _cfg;
        var tried = new List<string>();
        foreach (var c in _catalog.Candidates(cfg))
        {
            if (_stop || _suspended) return false;
            tried.Add(c.Label);
            Raise(new ScanEvent($"Trying {c.Label}…"));
            IUpsDriver? d = null;
            try
            {
                d = c.TryOpen();
                if (d == null) continue;
                var st = d.Poll();
                if (st == null) { d.Dispose(); continue; }
                _driver = d;
                _failures = 0;
                _lastReason = null;
                Info = d.Info;
                Log.Info($"Connected: {d.Info.Protocol} on {d.Info.Target} — {d.Info.DisplayName}" +
                         (d.Info.Firmware != null ? $", firmware {d.Info.Firmware}" : ""));
                Raise(new ConnectedEvent(d.Info));
                Raise(new SampleEvent(st));
                return true;
            }
            catch (PortBusyException pb)
            {
                d?.Dispose();
                Raise(new PortBusyEvent(pb.Port));
            }
            catch (Exception ex)
            {
                d?.Dispose();
                Log.Warn($"{c.Label}: {ex.Message}");
            }
        }
        RaiseDisconnectedOnce(tried.Count == 0
            ? "No UPS connection found — is the UPS's USB/serial cable plugged in?"
            : $"No UPS answered ({tried.Count} place{(tried.Count == 1 ? "" : "s")} checked)");
        return false;
    }

    void RaiseDisconnectedOnce(string reason)
    {
        if (_lastReason == reason) return;
        _lastReason = reason;
        Log.Warn(reason);
        Raise(new DisconnectedEvent(reason));
    }

    void Drop(string? reason)
    {
        if (_driver == null) return;
        try { _driver.Dispose(); } catch { }
        _driver = null;
        Info = null;
        _failures = 0;
        if (reason != null)
        {
            Log.Warn("UPS connection dropped: " + reason);
            _lastReason = reason;
            Raise(new DisconnectedEvent(reason));
        }
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        _thread?.Join(4000);
        _wake.Dispose();
    }
}

/// <summary>
/// Serial ports: on each port try Megatec, then Voltronic, then APC Smart. Platform-neutral so it can be
/// tested; the Windows layer adds USB HID candidates and supplies the port list.
/// </summary>
public static class SerialCandidates
{
    public static DriverCandidate ForPort(string port, ConnectionSettings cfg, Func<string, int, bool, IUpsLink> linkFactory, Func<DateTime> now) =>
        new("serial", port, $"{port} (serial protocols)", () =>
        {
            var link = linkFactory(port, cfg.Baud, cfg.Dtr);
            link.Open();
            try
            {
                if (MegatecSerialDriver.Probe(link, now) is { } m) return m;
                if (VoltronicSerialDriver.Probe(link, now) is { } v) return v;
                if (cfg.Baud == 2400 && ApcSmartDriver.Probe(link, now) is { } a) return a;
            }
            catch { link.Dispose(); throw; }
            link.Dispose();
            return null;
        });

    /// <summary>Preferred (last good) first, then the rest.</summary>
    public static IEnumerable<string> Order(IEnumerable<string> ports, string? preferred) =>
        ports.OrderByDescending(p => string.Equals(p, preferred, StringComparison.OrdinalIgnoreCase));
}
