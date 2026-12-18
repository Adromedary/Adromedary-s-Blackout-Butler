using System.Text;
using BlackoutButler.Core.Protocol;

namespace BlackoutButler.Core.Ups;

/// <summary>A connected UPS speaking one protocol. All calls come from the monitor thread.</summary>
public interface IUpsDriver : IDisposable
{
    UpsInfo Info { get; }
    /// <summary>One reading, or null if the UPS didn't answer properly this time.</summary>
    UpsStatus? Poll();
    void SetBeeper(bool on) => throw new NotSupportedException("This UPS can't control its beeper.");
    void StartSelfTest() => throw new NotSupportedException("This UPS has no self-test command.");
    void CancelSelfTest() => throw new NotSupportedException("This UPS has no self-test command.");
    void ScheduleUpsOff(int seconds) => throw new NotSupportedException("This UPS can't switch itself off on command.");
    void CancelUpsOff() => throw new NotSupportedException("This UPS can't switch itself off on command.");
}

public static class DriverIds
{
    public const string MegatecSerial = "megatec-serial";
    public const string VoltronicSerial = "voltronic-serial";
    public const string ApcSmartSerial = "apc-smart-serial";
    public const string MegatecHid = "megatec-usb";
    public const string WindowsPower = "windows-power";
    public const string LearnedHid = "learned-usb";

    public static string Describe(string id) => id switch
    {
        MegatecSerial => "Megatec Q1 (serial / USB-serial cable)",
        VoltronicSerial => "Voltronic PI (serial)",
        ApcSmartSerial => "APC Smart (serial)",
        MegatecHid => "Megatec over USB (HID)",
        WindowsPower => "Standard USB UPS (Windows HID power device)",
        LearnedHid => "Learned USB profile",
        _ => id,
    };
}

// ===================================================================== serial drivers
public sealed class MegatecSerialDriver : IUpsDriver
{
    readonly IUpsLink _link;
    readonly Func<DateTime> _now;
    public UpsInfo Info { get; }

    MegatecSerialDriver(IUpsLink link, UpsInfo info, Func<DateTime> now) { _link = link; Info = info; _now = now; }

    /// <summary>Opens nothing itself; probes an already-open link. Returns null if it isn't a Megatec UPS.</summary>
    public static MegatecSerialDriver? Probe(IUpsLink link, Func<DateTime> now, int timeoutMs = 1500)
    {
        UpsStatus? st = null;
        for (int i = 0; i < 2 && st == null; i++) MegatecParser.TryParseStatus(link.Query("Q1", timeoutMs), now(), out st);
        if (st == null) return null;
        MegatecParser.TryParseRatings(link.Query("F", timeoutMs), out var r);
        MegatecParser.TryParseIdentity(link.Query("I", timeoutMs), out var id);
        var info = new UpsInfo
        {
            Driver = DriverIds.MegatecSerial,
            Protocol = DriverIds.Describe(DriverIds.MegatecSerial),
            Target = link.Name,
            Manufacturer = Nz(id.Company),
            Model = Nz(id.Model),
            Firmware = Nz(id.Firmware),
            RatedVoltage = r.V > 0 ? r.V : null,
            RatedCurrent = r.A > 0 ? r.A : null,
            RatedVA = r.V > 0 && r.A > 0 ? r.V * r.A : null,
            BatteryNominalVoltage = r.BattV > 0 ? r.BattV : null,
            Caps = UpsCaps.Voltages | UpsCaps.Load | UpsCaps.BatteryVoltage | UpsCaps.Temperature | UpsCaps.Beeper |
                   UpsCaps.SelfTest | UpsCaps.UpsOff | UpsCaps.LowBatteryFlag,
        };
        return new MegatecSerialDriver(link, info, now);
    }

    static string? Nz(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    public UpsStatus? Poll() => MegatecParser.TryParseStatus(_link.Query("Q1", 1500), _now(), out var s) ? s : null;

    public void SetBeeper(bool on)
    {
        var before = Poll() ?? throw new IOException("No status reply");
        if (before.BeeperOn != on)
        {
            _link.Send("Q");        // Megatec Q toggles the beeper
            Thread.Sleep(400);
            var after = Poll();
            if (after?.BeeperOn != on) throw new IOException("The UPS did not change its beeper state.");
        }
    }

    public void StartSelfTest() => _link.Send("T");
    public void CancelSelfTest() => _link.Send("CT");
    public void ScheduleUpsOff(int seconds) => _link.Send(MegatecParser.BuildShutdownCommand(seconds));
    public void CancelUpsOff() => _link.Send("C");
    public void Dispose() => _link.Dispose();
}

public sealed class VoltronicSerialDriver : IUpsDriver
{
    readonly IUpsLink _link;
    readonly Func<DateTime> _now;
    bool _qgs = true, _qbv = true;
    public UpsInfo Info { get; }

    VoltronicSerialDriver(IUpsLink link, UpsInfo info, Func<DateTime> now) { _link = link; Info = info; _now = now; }

    public static VoltronicSerialDriver? Probe(IUpsLink link, Func<DateTime> now, int timeoutMs = 1500)
    {
        var pi = link.Query("QPI", timeoutMs);
        if (!VoltronicParser.IsProtocolId(pi)) return null;
        if (VoltronicParser.Mode(link.Query("QMOD", timeoutMs)) == null) return null;
        string? fw = link.Query("QVFW", timeoutMs);
        var qri = link.Query("QRI", timeoutMs);
        double? rv = null, ra = null, bv = null;
        if (qri is { Length: > 2 } && qri[0] == '(')
        {
            var f = qri[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length >= 3) { rv = MegatecParser.D(f[0]); ra = MegatecParser.D(f[1]); bv = MegatecParser.D(f[2]); }
        }
        var info = new UpsInfo
        {
            Driver = DriverIds.VoltronicSerial,
            Protocol = DriverIds.Describe(DriverIds.VoltronicSerial) + $" — {pi!.Trim('(', ' ')}",
            Target = link.Name,
            Firmware = fw is { Length: > 1 } && fw[0] == '(' ? fw.Trim('(', ' ') : null,
            RatedVoltage = rv, RatedCurrent = ra, RatedVA = rv * ra, BatteryNominalVoltage = bv,
            Caps = UpsCaps.Voltages | UpsCaps.Load | UpsCaps.BatteryVoltage | UpsCaps.Charge | UpsCaps.Runtime | UpsCaps.Temperature,
        };
        return new VoltronicSerialDriver(link, info, now);
    }

    public UpsStatus? Poll()
    {
        var mode = _link.Query("QMOD", 1500);
        if (VoltronicParser.Mode(mode) == null) return null;
        string? gs = null, bv = null;
        if (_qgs) { gs = _link.Query("QGS", 1500); if (gs == "NAK") { _qgs = false; gs = null; } }
        if (_qbv) { bv = _link.Query("QBV", 1500); if (bv == "NAK") { _qbv = false; bv = null; } }
        return VoltronicParser.Build(mode, gs, bv, _now());
    }

    public void Dispose() => _link.Dispose();
}

public sealed class ApcSmartDriver : IUpsDriver
{
    readonly IUpsLink _link;
    readonly Func<DateTime> _now;
    public UpsInfo Info { get; }

    ApcSmartDriver(IUpsLink link, UpsInfo info, Func<DateTime> now) { _link = link; Info = info; _now = now; }

    public static ApcSmartDriver? Probe(IUpsLink link, Func<DateTime> now, int timeoutMs = 1500)
    {
        if (link.Query("Y", timeoutMs, appendCr: false)?.Trim() != "SM") return null;   // enter smart mode
        var model = link.Query("\x01", timeoutMs, appendCr: false);
        var fw = link.Query("b", timeoutMs, appendCr: false);
        var info = new UpsInfo
        {
            Driver = DriverIds.ApcSmartSerial,
            Protocol = DriverIds.Describe(DriverIds.ApcSmartSerial),
            Target = link.Name,
            Manufacturer = "APC",
            Model = string.IsNullOrWhiteSpace(model) || model == "NA" ? null : model.Trim(),
            Firmware = string.IsNullOrWhiteSpace(fw) || fw == "NA" ? null : fw.Trim(),
            Caps = UpsCaps.Voltages | UpsCaps.Load | UpsCaps.Charge | UpsCaps.Runtime | UpsCaps.Temperature |
                   UpsCaps.BatteryVoltage | UpsCaps.LowBatteryFlag | UpsCaps.SelfTest,
        };
        return new ApcSmartDriver(link, info, now);
    }

    string? Q(string c) => _link.Query(c, 1500, appendCr: false) is { } r && r != "NA" ? r : null;

    public UpsStatus? Poll()
    {
        if (!ApcSmartParser.TryFlags(Q("Q"), out var f)) return null;
        return ApcSmartParser.Build(f, Q("f"), Q("j"), Q("L"), Q("O"), Q("P"), Q("F"), Q("C"), Q("B"), _now());
    }

    public void StartSelfTest() => _link.Query("W", 1500, appendCr: false);
    public void CancelSelfTest() { }
    public void Dispose() => _link.Dispose();
}

// ===================================================================== USB HID drivers
/// <summary>
/// Megatec Q1 tunnelled through a USB HID chip (Cypress-style, VID 0665 and relatives): the command
/// goes out in 8-byte output reports, the reply comes back in 8-byte input reports.
/// </summary>
public sealed class MegatecHidDriver : IUpsDriver
{
    readonly IHidChannel _dev;
    readonly Func<DateTime> _now;
    public UpsInfo Info { get; }

    /// <summary>USB ids known to carry Megatec over HID (as catalogued by the NUT project). 0001:0000 only, not all of vendor 0001.</summary>
    public static readonly HashSet<ushort> KnownVendors = new() { 0x0665, 0x0001, 0x06DA, 0x0F03, 0x14F0 };

    public static bool IsKnown(ushort vid, ushort pid) => KnownVendors.Contains(vid) && (vid != 0x0001 || pid == 0x0000);

    MegatecHidDriver(IHidChannel dev, UpsInfo info, Func<DateTime> now) { _dev = dev; Info = info; _now = now; }

    public static string? Command(IHidChannel dev, string cmd, int timeoutMs)
    {
        var payload = Encoding.ASCII.GetBytes(cmd + "\r");
        int chunk = Math.Max(8, dev.OutputLength - 1);
        for (int i = 0; i < payload.Length; i += chunk)
        {
            var report = new byte[Math.Max(chunk + 1, dev.OutputLength)];
            Array.Copy(payload, i, report, 1, Math.Min(chunk, payload.Length - i));
            if (!dev.SetOutput(report)) return null;
        }
        var sb = new StringBuilder();
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < until)
        {
            var r = dev.ReadInput(Math.Max(50, (int)(until - DateTime.UtcNow).TotalMilliseconds));
            if (r == null) break;
            for (int i = 1; i < r.Length; i++)
            {
                if (r[i] == '\r') return sb.ToString();
                if (r[i] != 0) sb.Append((char)r[i]);
            }
            if (sb.Length > 256) break;
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    public static MegatecHidDriver? Probe(IHidChannel dev, Func<DateTime> now)
    {
        if (dev.OutputLength < 2) return null;
        UpsStatus? st = null;
        for (int i = 0; i < 2 && st == null; i++) MegatecParser.TryParseStatus(Command(dev, "Q1", 1500), now(), out st);
        if (st == null) return null;
        MegatecParser.TryParseRatings(Command(dev, "F", 1500), out var r);
        MegatecParser.TryParseIdentity(Command(dev, "I", 1500), out var id);
        var info = new UpsInfo
        {
            Driver = DriverIds.MegatecHid,
            Protocol = DriverIds.Describe(DriverIds.MegatecHid),
            Target = $"USB {dev.VendorId:X4}:{dev.ProductId:X4}",
            Manufacturer = string.IsNullOrWhiteSpace(id.Company) ? null : id.Company,
            Model = string.IsNullOrWhiteSpace(id.Model) ? (string.IsNullOrWhiteSpace(dev.Product) ? null : dev.Product) : id.Model,
            Firmware = string.IsNullOrWhiteSpace(id.Firmware) ? null : id.Firmware,
            RatedVoltage = r.V > 0 ? r.V : null,
            RatedCurrent = r.A > 0 ? r.A : null,
            RatedVA = r.V > 0 && r.A > 0 ? r.V * r.A : null,
            BatteryNominalVoltage = r.BattV > 0 ? r.BattV : null,
            Caps = UpsCaps.Voltages | UpsCaps.Load | UpsCaps.BatteryVoltage | UpsCaps.Temperature | UpsCaps.Beeper |
                   UpsCaps.SelfTest | UpsCaps.UpsOff | UpsCaps.LowBatteryFlag,
        };
        return new MegatecHidDriver(dev, info, now);
    }

    public UpsStatus? Poll() => MegatecParser.TryParseStatus(Command(_dev, "Q1", 1500), _now(), out var s) ? s : null;

    public void SetBeeper(bool on)
    {
        var before = Poll() ?? throw new IOException("No status reply");
        if (before.BeeperOn != on) { Command(_dev, "Q", 300); Thread.Sleep(400); }
    }

    public void StartSelfTest() => Command(_dev, "T", 300);
    public void CancelSelfTest() => Command(_dev, "CT", 300);
    public void ScheduleUpsOff(int seconds) => Command(_dev, MegatecParser.BuildShutdownCommand(seconds), 300);
    public void CancelUpsOff() => Command(_dev, "C", 300);
    public void Dispose() => _dev.Dispose();
}

/// <summary>A UPS Windows already understands (USB HID Power Device class: APC, CyberPower, Eaton…).</summary>
public sealed class WindowsPowerDriver(Func<WindowsPowerReading?> read, Func<DateTime> now, string name, string target = "Windows power") : IUpsDriver
{
    public UpsInfo Info { get; } = new()
    {
        Driver = DriverIds.WindowsPower,
        Protocol = DriverIds.Describe(DriverIds.WindowsPower),
        Target = target,
        Model = name,
        Caps = UpsCaps.Charge | UpsCaps.Runtime | UpsCaps.LowBatteryFlag,
    };

    public UpsStatus? Poll()
    {
        var r = read();
        if (r == null || !r.BatteryPresent || r.AcOnline == null) return null;
        return new UpsStatus
        {
            TimestampUtc = now(),
            OnBattery = r.AcOnline == false,
            BatteryLow = r.Critical || (r.AcOnline == false && r.Low),
            ChargePercent = r.Percent,
            RuntimeSeconds = r.AcOnline == false ? r.SecondsLeft : null,
            Raw = $"AC={(r.AcOnline == true ? "on" : "off")} {r.Percent}% {r.SecondsLeft}s",
        };
    }

    public void Dispose() { }
}

/// <summary>A USB UPS taught by Learn mode: one bit in one report says "on battery".</summary>
public sealed class LearnedHidDriver(IHidChannel dev, LearnedProfile profile, Func<DateTime> now) : IUpsDriver
{
    public UpsInfo Info { get; } = new()
    {
        Driver = DriverIds.LearnedHid,
        Protocol = DriverIds.Describe(DriverIds.LearnedHid),
        Target = $"USB {dev.VendorId:X4}:{dev.ProductId:X4}",
        Model = string.IsNullOrWhiteSpace(profile.Name) ? dev.Product : profile.Name,
        Caps = UpsCaps.None,
    };

    byte[]? _lastInput;

    public UpsStatus? Poll()
    {
        byte[]? data = profile.Source switch
        {
            LearnSource.Feature => dev.GetFeature(profile.ReportId),
            LearnSource.InputGet => dev.GetInputReport(profile.ReportId),
            LearnSource.InputStream => DrainInput(),
            _ => null,
        };
        if (data == null || profile.ByteIndex >= data.Length) return null;
        bool set = (data[profile.ByteIndex] & profile.Mask) != 0;
        return new UpsStatus
        {
            TimestampUtc = now(),
            OnBattery = set == profile.SetMeansBattery,
            Raw = Convert.ToHexString(data),
        };
    }

    /// <summary>Interrupt-pipe devices push reports on change; keep the newest one with the right id.</summary>
    byte[]? DrainInput()
    {
        for (int i = 0; i < 16; i++)
        {
            var r = dev.ReadInput(i == 0 ? 300 : 20);
            if (r == null) break;
            if (r.Length > 0 && r[0] == profile.ReportId) _lastInput = r;
        }
        return _lastInput;
    }

    public void Dispose() => dev.Dispose();
}

public enum LearnSource { Feature, InputGet, InputStream }

public sealed record LearnedProfile
{
    public string Name { get; init; } = "";
    public ushort VendorId { get; init; }
    public ushort ProductId { get; init; }
    public LearnSource Source { get; init; }
    public byte ReportId { get; init; }
    public int ByteIndex { get; init; }
    public byte Mask { get; init; }
    public bool SetMeansBattery { get; init; }
    public DateTime LearnedUtc { get; init; }
    public string VidPid => $"{VendorId:X4}:{ProductId:X4}";
}
