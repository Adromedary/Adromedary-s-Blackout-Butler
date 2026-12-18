using BlackoutButler.Core.Protocol;

namespace BlackoutButler.Core.Engine;

/// <summary>
/// Parses key text such as "Ctrl+Shift+P", "Alt+F4" or a sequence "Ctrl+S, Alt+F4" into Windows
/// virtual-key codes. Platform neutral so it can be tested; the app turns codes into SendInput calls.
/// </summary>
public static class KeyCombo
{
    public sealed record Chord(IReadOnlyList<ushort> Modifiers, ushort Key, string Text);

    static readonly Dictionary<string, ushort> Mods = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["shift"] = 0x10, ["alt"] = 0x12, ["win"] = 0x5B, ["windows"] = 0x5B,
    };

    static readonly Dictionary<string, ushort> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = 0x0D, ["return"] = 0x0D, ["esc"] = 0x1B, ["escape"] = 0x1B, ["space"] = 0x20, ["tab"] = 0x09,
        ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["ins"] = 0x2D,
        ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pgup"] = 0x21, ["pagedown"] = 0x22, ["pgdn"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27, ["pause"] = 0x13, ["printscreen"] = 0x2C,
        ["mediaplaypause"] = 0xB3, ["mediastop"] = 0xB2, ["medianext"] = 0xB0, ["mediaprev"] = 0xB1,
        ["volumemute"] = 0xAD, ["apps"] = 0x5D, ["menu"] = 0x5D,
    };

    public static bool TryParse(string text, out List<Chord> chords, out string? error)
    {
        chords = new();
        error = null;
        if (string.IsNullOrWhiteSpace(text)) { error = "No keys given."; return false; }
        foreach (var raw in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = raw.Split('+', StringSplitOptions.TrimEntries);
            var mods = new List<ushort>();
            ushort? key = null;
            for (int i = 0; i < parts.Length; i++)
            {
                var p = parts[i];
                if (p.Length == 0) { error = $"Empty key in \"{raw}\"."; return false; }
                bool last = i == parts.Length - 1;
                if (!last)
                {
                    if (!Mods.TryGetValue(p, out var m)) { error = $"\"{p}\" is not a modifier (use Ctrl, Shift, Alt, Win)."; return false; }
                    if (!mods.Contains(m)) mods.Add(m);
                    continue;
                }
                if (TryKey(p, out var k)) key = k;
                else if (Mods.TryGetValue(p, out var lone)) key = lone;   // e.g. just "Alt"
                else { error = $"Unknown key \"{p}\"."; return false; }
            }
            if (key == null) { error = $"No key in \"{raw}\"."; return false; }
            chords.Add(new Chord(mods, key.Value, raw));
        }
        return chords.Count > 0;
    }

    static bool TryKey(string p, out ushort vk)
    {
        vk = 0;
        if (p.Length == 1)
        {
            char c = char.ToUpperInvariant(p[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') { vk = c; return true; }
            return false;
        }
        if ((p[0] == 'F' || p[0] == 'f') && int.TryParse(p.AsSpan(1), out int f) && f is >= 1 and <= 24)
        {
            vk = (ushort)(0x70 + f - 1);
            return true;
        }
        return Named.TryGetValue(p, out vk);
    }
}

public static class QuietHours
{
    /// <summary>True if local time t lies in [start, end), handling windows that cross midnight.</summary>
    public static bool Contains(string start, string end, TimeOnly t)
    {
        if (!TimeOnly.TryParse(start, out var s) || !TimeOnly.TryParse(end, out var e)) return false;
        if (s == e) return false;
        return s < e ? t >= s && t < e : t >= s || t < e;
    }
}

/// <summary>
/// Produces synthetic UPS readings for "Simulate outage" so the whole flow can be rehearsed
/// without unplugging anything. The battery sags over time like the real unit did.
/// </summary>
public sealed class OutageSimulator
{
    public bool Active { get; private set; }
    public bool Critical { get; private set; }
    DateTime _start;

    public void Start(DateTime nowUtc, bool critical)
    {
        Active = true;
        Critical = critical;
        _start = nowUtc;
    }

    public void Stop() { Active = false; Critical = false; }

    public UpsStatus Make(UpsStatus? real, DateTime nowUtc)
    {
        double t = (nowUtc - _start).TotalSeconds;
        double cell = Critical ? 1.74 : Math.Max(1.85, 2.10 - 0.004 * t);
        bool reportsCharge = real?.ChargePercent != null;
        return new UpsStatus
        {
            TimestampUtc = nowUtc,
            OnBattery = true,
            BatteryLow = Critical,
            InputVoltage = real?.InputVoltage != null ? 0 : null,
            OutputVoltage = real?.OutputVoltage,
            Frequency = real?.Frequency,
            LoadPercent = real?.LoadPercent,
            Temperature = real?.Temperature,
            BatteryVoltage = real?.BatteryVoltage != null ? (real.BatteryVoltage < 3 ? cell : cell * 12) : (reportsCharge ? null : cell),
            ChargePercent = reportsCharge ? (Critical ? 8 : Math.Max(30, 100 - (int)(t / 2))) : null,
            RuntimeSeconds = real?.RuntimeSeconds != null ? (Critical ? 60 : 900) : null,
            BeeperOn = real?.BeeperOn,
            Raw = "simulated",
        };
    }
}
