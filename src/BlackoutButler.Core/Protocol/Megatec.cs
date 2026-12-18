using System.Globalization;
using System.Text.RegularExpressions;

namespace BlackoutButler.Core.Protocol;

/// <summary>Megatec "Q1" protocol — the common language of low-cost UPSes (SVC, Mustek, Powercom, many OEMs).</summary>
public static class MegatecParser
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static readonly Regex Q1Rx = new(
        @"^\((?<in>[\d.]+)\s+(?<fault>[\d.]+)\s+(?<out>[\d.]+)\s+(?<load>\d+)\s+(?<hz>[\d.]+|-+\.?-*)\s+(?<batt>[\d.]+)\s+(?<temp>[\d.]+|-+\.?-*)\s+(?<bits>[01]{8})\s*$",
        RegexOptions.Compiled);

    static readonly Regex FRx = new(@"^#(?<v>[\d.]+)\s+(?<a>[\d.]+)\s+(?<b>[\d.]+)\s+(?<hz>[\d.]+)\s*$", RegexOptions.Compiled);

    internal static double? D(string s) => double.TryParse(s, NumberStyles.Float, Inv, out var v) ? v : null;

    public static bool TryParseStatus(string? reply, DateTime timestampUtc, out UpsStatus? status)
    {
        status = null;
        if (string.IsNullOrWhiteSpace(reply)) return false;
        var m = Q1Rx.Match(reply.Trim());
        if (!m.Success) return false;
        string b = m.Groups["bits"].Value;
        status = new UpsStatus
        {
            TimestampUtc = timestampUtc,
            InputVoltage = D(m.Groups["in"].Value),
            OutputVoltage = D(m.Groups["out"].Value),
            LoadPercent = int.Parse(m.Groups["load"].Value, Inv),
            Frequency = D(m.Groups["hz"].Value),
            BatteryVoltage = D(m.Groups["batt"].Value),
            Temperature = D(m.Groups["temp"].Value),
            OnBattery = b[0] == '1',      // b7 utility fail
            BatteryLow = b[1] == '1',     // b6
            BypassActive = b[2] == '1',   // b5 bypass / boost / buck
            UpsFailed = b[3] == '1',      // b4
            IsStandbyType = b[4] == '1',  // b3
            TestInProgress = b[5] == '1', // b2
            ShutdownActive = b[6] == '1', // b1
            BeeperOn = b[7] == '1',       // b0
            Raw = reply.Trim(),
        };
        return true;
    }

    /// <summary>"F" reply: rated voltage, rated current, nominal battery voltage, rated frequency.</summary>
    public static bool TryParseRatings(string? reply, out (double V, double A, double BattV, double Hz) r)
    {
        r = default;
        if (string.IsNullOrWhiteSpace(reply)) return false;
        var m = FRx.Match(reply.Trim());
        if (!m.Success) return false;
        r = (D(m.Groups["v"].Value) ?? 0, D(m.Groups["a"].Value) ?? 0, D(m.Groups["b"].Value) ?? 0, D(m.Groups["hz"].Value) ?? 0);
        return true;
    }

    /// <summary>"I" reply: '#' + company(15) + ' ' + model(10) + ' ' + version(10). Filler is dropped.</summary>
    public static bool TryParseIdentity(string? reply, out (string Company, string Model, string Firmware) id)
    {
        id = ("", "", "");
        if (string.IsNullOrEmpty(reply) || reply[0] != '#') return false;
        var body = reply[1..];
        if (body.Length >= 37 && body[15] == ' ' && body[26] == ' ')
        {
            id = (Clean(body[..15]), Clean(body.Substring(16, 10)), Clean(body[27..]));
            return true;
        }
        var fw = Regex.Match(body, @"[A-Za-z]?\d+(\.\d+)+");
        id = ("", "", fw.Success ? fw.Value : body.Trim());
        return true;
    }

    static string Clean(string s)
    {
        s = s.Trim();
        return s.Length > 0 && s.All(c => c == s[0]) ? "" : s;
    }

    /// <summary>Megatec Sn: n = .2 .. .9 (tenths of a minute) or 01 .. 10 minutes. Always rounds up.</summary>
    public static string BuildShutdownCommand(int delaySeconds)
    {
        if (delaySeconds < 60) return "S." + Math.Clamp((int)Math.Ceiling(delaySeconds / 6.0), 2, 9).ToString(Inv);
        return "S" + Math.Clamp((int)Math.Ceiling(delaySeconds / 60.0), 1, 10).ToString("00", Inv);
    }

    public static int EffectiveShutdownDelay(int delaySeconds) => delaySeconds < 60
        ? Math.Clamp((int)Math.Ceiling(delaySeconds / 6.0), 2, 9) * 6
        : Math.Clamp((int)Math.Ceiling(delaySeconds / 60.0), 1, 10) * 60;
}

/// <summary>
/// Voltronic "PI" protocol family (QPI/QMOD/QGS/QBV/QRI), used by many online UPSes.
/// Implemented from published protocol documentation; field meanings are the commonly documented ones.
/// </summary>
public static class VoltronicParser
{
    public static bool IsProtocolId(string? reply) => reply != null && Regex.IsMatch(reply.Trim(), @"^\(PI\d{2}");

    /// <summary>QMOD: P power-on, S standby, Y bypass, L line, B battery, T test, F fault, E eco, C converter, D shutdown.</summary>
    public static char? Mode(string? reply)
    {
        var r = reply?.Trim();
        return r is { Length: >= 2 } && r[0] == '(' && char.IsLetter(r[1]) ? r[1] : null;
    }

    static double? F(string[] f, int i) => i < f.Length ? MegatecParser.D(f[i]) : null;

    /// <summary>
    /// Builds a reading from QMOD (state) plus QGS (measurements) and QBV (battery). Any of the
    /// measurement replies may be missing or NAK; the mode alone is enough to protect the PC.
    /// </summary>
    public static UpsStatus? Build(string? qmod, string? qgs, string? qbv, DateTime ts)
    {
        var mode = Mode(qmod);
        if (mode == null) return null;
        var s = new UpsStatus
        {
            TimestampUtc = ts,
            OnBattery = mode is 'B',
            TestInProgress = mode is 'T',
            UpsFailed = mode is 'F',
            BypassActive = mode is 'Y',
            ShutdownActive = mode is 'D',
            Raw = $"{qmod} | {qgs} | {qbv}".Trim(' ', '|'),
        };
        if (qgs is { Length: > 2 } && qgs[0] == '(')
        {
            // (inV inHz outV outHz outA load% +bus -bus +battV -battV temp bits
            var f = qgs[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length >= 11)
            {
                s = s with
                {
                    InputVoltage = F(f, 0),
                    Frequency = F(f, 1),
                    OutputVoltage = F(f, 2),
                    LoadPercent = F(f, 5) is { } l ? (int)l : null,
                    BatteryVoltage = F(f, 8),
                    Temperature = F(f, 10),
                };
            }
        }
        if (qbv is { Length: > 2 } && qbv[0] == '(')
        {
            // (battV packs groups capacity% runtimeMinutes
            var f = qbv[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length >= 5)
            {
                var cap = F(f, 3);
                var rt = F(f, 4);
                s = s with
                {
                    BatteryVoltage = s.BatteryVoltage ?? F(f, 0),
                    ChargePercent = cap is >= 0 and <= 100 ? (int)cap : null,
                    RuntimeSeconds = rt is > 0 and < 9999 ? (int)(rt * 60) : null,
                };
            }
        }
        return s;
    }
}

/// <summary>APC "Smart" serial protocol (single-letter commands, 2400 baud, with APC's smart-signalling cable).</summary>
public static class ApcSmartParser
{
    [Flags]
    public enum Flags : byte
    {
        Calibrating = 0x01, SmartTrim = 0x02, SmartBoost = 0x04, OnLine = 0x08,
        OnBattery = 0x10, Overload = 0x20, BatteryLow = 0x40, ReplaceBattery = 0x80,
    }

    public static bool TryFlags(string? reply, out Flags flags)
    {
        flags = 0;
        if (reply == null) return false;
        reply = reply.Trim();
        if (reply.Length is < 1 or > 2 || !byte.TryParse(reply, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b)) return false;
        flags = (Flags)b;
        return true;
    }

    /// <summary>Runtime reply like "0042:" (minutes).</summary>
    public static int? RuntimeSeconds(string? reply)
    {
        var m = Regex.Match(reply ?? "", @"^(\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60 : null;
    }

    public static UpsStatus Build(Flags f, string? charge, string? runtime, string? inV, string? outV, string? load,
                                  string? hz, string? temp, string? battV, DateTime ts) => new()
    {
        TimestampUtc = ts,
        OnBattery = f.HasFlag(Flags.OnBattery),
        BatteryLow = f.HasFlag(Flags.BatteryLow),
        BypassActive = f.HasFlag(Flags.SmartBoost) || f.HasFlag(Flags.SmartTrim),
        UpsFailed = f.HasFlag(Flags.ReplaceBattery),
        TestInProgress = f.HasFlag(Flags.Calibrating),
        ChargePercent = MegatecParser.D(charge?.Trim() ?? "") is { } c ? (int)Math.Round(c) : null,
        RuntimeSeconds = RuntimeSeconds(runtime),
        InputVoltage = MegatecParser.D(inV?.Trim() ?? ""),
        OutputVoltage = MegatecParser.D(outV?.Trim() ?? ""),
        LoadPercent = MegatecParser.D(load?.Trim() ?? "") is { } l ? (int)Math.Round(l) : null,
        Frequency = MegatecParser.D(hz?.Trim() ?? ""),
        Temperature = MegatecParser.D(temp?.Trim() ?? ""),
        BatteryVoltage = MegatecParser.D(battV?.Trim() ?? ""),
        Raw = $"Q={(byte)f:X2} f={charge} j={runtime}",
    };
}
