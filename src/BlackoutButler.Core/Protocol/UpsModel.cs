namespace BlackoutButler.Core.Protocol;

/// <summary>
/// One reading from any UPS, whatever protocol it speaks. Fields a UPS doesn't report are null.
/// Only <see cref="OnBattery"/> is mandatory: it is the one thing every supported UPS can tell us.
/// </summary>
public sealed record UpsStatus
{
    public DateTime TimestampUtc { get; init; }
    public bool OnBattery { get; init; }
    public bool BatteryLow { get; init; }

    public double? InputVoltage { get; init; }
    public double? OutputVoltage { get; init; }
    public double? Frequency { get; init; }
    public int? LoadPercent { get; init; }
    /// <summary>As the UPS reports it: per-cell (≈2.2) or whole pack (≈27). See <see cref="Battery"/>.</summary>
    public double? BatteryVoltage { get; init; }
    /// <summary>Charge reported by the UPS itself (HID / APC / Voltronic). Megatec units don't report it.</summary>
    public int? ChargePercent { get; init; }
    public int? RuntimeSeconds { get; init; }
    public double? Temperature { get; init; }

    public bool BypassActive { get; init; }
    public bool UpsFailed { get; init; }
    public bool TestInProgress { get; init; }
    public bool ShutdownActive { get; init; }
    public bool IsStandbyType { get; init; }
    public bool? BeeperOn { get; init; }

    /// <summary>The raw reply, for diagnostics.</summary>
    public string Raw { get; init; } = "";
}

[Flags]
public enum UpsCaps
{
    None = 0,
    Voltages = 1,
    Load = 2,
    BatteryVoltage = 4,
    Charge = 8,
    Runtime = 16,
    Temperature = 32,
    Beeper = 64,
    SelfTest = 128,
    UpsOff = 256,
    LowBatteryFlag = 512,
}

/// <summary>What we know about the connected UPS. Everything optional except the protocol and where it is.</summary>
public sealed record UpsInfo
{
    /// <summary>Driver id, e.g. "megatec-serial".</summary>
    public string Driver { get; init; } = "";
    /// <summary>Human name of the protocol, e.g. "Megatec Q1 (serial)".</summary>
    public string Protocol { get; init; } = "";
    /// <summary>Where it is: "COM5", "USB 0665:5161", "Windows power".</summary>
    public string Target { get; init; } = "";
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? Firmware { get; init; }
    public double? RatedVoltage { get; init; }
    public double? RatedCurrent { get; init; }
    public double? RatedVA { get; init; }
    public double? BatteryNominalVoltage { get; init; }
    public UpsCaps Caps { get; init; }

    /// <summary>Number of 2 V lead-acid cells implied by the nominal battery voltage (24 V → 12).</summary>
    public int? Cells => BatteryNominalVoltage is > 0 ? Math.Max(1, (int)Math.Round(BatteryNominalVoltage.Value / 2.0)) : null;

    public string DisplayName =>
        string.Join(" ", new[] { Manufacturer, Model }.Where(s => !string.IsNullOrWhiteSpace(s))) is { Length: > 0 } n
            ? n
            : RatedVA is > 0 ? $"{RatedVA:0} VA UPS" : "UPS";
}

public static class Battery
{
    /// <summary>Per-cell voltage, if the UPS reports a battery voltage at all.</summary>
    public static double? CellVoltage(UpsStatus s, UpsInfo? info)
    {
        if (s.BatteryVoltage is not { } v || v <= 0) return null;
        if (v < 3.0) return v;                         // already per cell
        int cells = info?.Cells ?? (v > 40 ? 24 : v > 20 ? 12 : 6);
        return v / cells;
    }

    public static double? PackVoltage(UpsStatus s, UpsInfo? info)
    {
        if (s.BatteryVoltage is not { } v || v <= 0) return null;
        if (v >= 3.0) return v;
        return v * (info?.Cells ?? 12);
    }

    /// <summary>
    /// Battery charge: the UPS's own figure when it reports one, otherwise a rough estimate from voltage.
    /// Lead-acid voltage sags under load, so the scale used on battery is lower than while charging.
    /// </summary>
    public static int? Percent(UpsStatus s, UpsInfo? info)
    {
        if (s.ChargePercent is { } p) return Math.Clamp(p, 0, 100);
        return CellVoltage(s, info) is { } cell ? EstimateFromCell(cell, s.OnBattery) : null;
    }

    public static bool PercentIsEstimate(UpsStatus s) => s.ChargePercent == null;

    public static int EstimateFromCell(double cellVolts, bool onBattery)
    {
        double empty = onBattery ? 1.75 : 2.00;
        double full = onBattery ? 2.05 : 2.25;
        return (int)Math.Round(Math.Clamp((cellVolts - empty) / (full - empty) * 100.0, 0, 100));
    }

    /// <summary>The per-cell voltage (under load) that the estimate maps to a given percentage.</summary>
    public static double CellForPercent(int percent) => 1.75 + Math.Clamp(percent, 0, 100) / 100.0 * 0.30;
}
