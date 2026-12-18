using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Ups;

namespace BlackoutButler.Win;

/// <summary>
/// Where to look for a UPS on Windows, in order: where it was last time, learned USB profiles, standard
/// USB power devices (Windows' own UPS driver), Megatec-over-USB chips, then serial / USB-serial ports.
/// </summary>
internal sealed class WinCatalog : IDriverCatalog
{
    static DateTime Now() => DateTime.UtcNow;

    public IEnumerable<DriverCandidate> Candidates(ConnectionSettings cfg)
    {
        var list = cfg.Mode == "Fixed" ? Fixed(cfg).ToList() : Auto(cfg).ToList();
        // Last good connection first.
        return list.OrderByDescending(c => Matches(c, cfg.LastDriver, cfg.LastTarget)).ToList();
    }

    static bool Matches(DriverCandidate c, string? driver, string? target) =>
        target != null && string.Equals(c.Target, target, StringComparison.OrdinalIgnoreCase) &&
        (driver == null || c.Driver == driver || (c.Driver == "serial" && driver.EndsWith("-serial")));

    IEnumerable<DriverCandidate> Fixed(ConnectionSettings cfg)
    {
        if (cfg.Target == null && cfg.Driver != DriverIds.WindowsPower) yield break;
        if (cfg.Driver == "serial") { yield return SerialCandidates.ForPort(cfg.Target!, cfg, Link, Now); yield break; }
        if (cfg.Driver == DriverIds.WindowsPower) { yield return WinPower("Windows power"); yield break; }
        var devs = SafeEnumerate();
        foreach (var c in UsbCandidates(cfg, devs).Where(c => string.Equals(c.Target, cfg.Target, StringComparison.OrdinalIgnoreCase)))
            yield return c;
    }

    IEnumerable<DriverCandidate> Auto(ConnectionSettings cfg)
    {
        var devs = SafeEnumerate();
        foreach (var c in UsbCandidates(cfg, devs)) yield return c;
        foreach (var port in PortCatalog.AutoCandidates()) yield return SerialCandidates.ForPort(port, cfg, Link, Now);
    }

    static IUpsLink Link(string port, int baud, bool dtr) => new SerialUpsLink(port, baud, dtr);

    static List<Core.Ups.HidDeviceInfo> SafeEnumerate()
    {
        try { return Hid.Enumerate().Where(d => !Hid.IsHumanInput(d)).ToList(); }
        catch { return new(); }
    }

    static IEnumerable<DriverCandidate> UsbCandidates(ConnectionSettings cfg, List<Core.Ups.HidDeviceInfo> devs)
    {
        // 1. Learned profiles.
        foreach (var p in cfg.LearnedProfiles)
            foreach (var d in devs.Where(d => d.VendorId == p.VendorId && d.ProductId == p.ProductId))
            {
                var dev = d; var prof = p;
                yield return new DriverCandidate(DriverIds.LearnedHid, d.VidPid, $"USB {d.VidPid} (learned)", () =>
                    Hid.Open(dev) is { } ch ? new LearnedHidDriver(ch, prof, Now) : null);
            }

        // 2. Standard HID power devices: Windows' built-in UPS driver already reads them.
        var power = devs.FirstOrDefault(Hid.IsPowerDevice);
        if (power != null)
            yield return WinPower(string.IsNullOrWhiteSpace(power.Product) ? "USB UPS" : power.Product, power.VidPid);

        // 3. Megatec tunnelled over USB HID.
        foreach (var d in devs.Where(d => MegatecHidDriver.IsKnown(d.VendorId, d.ProductId) && !Hid.IsPowerDevice(d))
                              .GroupBy(d => d.VidPid).Select(g => g.First()))
        {
            var dev = d;
            yield return new DriverCandidate(DriverIds.MegatecHid, d.VidPid, $"USB {d.VidPid} (Megatec over USB)", () =>
            {
                var ch = Hid.Open(dev);
                if (ch == null) return null;
                var drv = MegatecHidDriver.Probe(ch, Now);
                if (drv == null) ch.Dispose();
                return drv;
            });
        }
    }

    static DriverCandidate WinPower(string name, string target = "Windows power") =>
        new(DriverIds.WindowsPower, target, $"{name} (Windows UPS driver)",
            () => WindowsPower.Read() is { BatteryPresent: true } ? new WindowsPowerDriver(WindowsPower.Read, Now, name, target) : null);
}
