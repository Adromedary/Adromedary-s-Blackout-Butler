namespace BlackoutButler.Core.Ups;

public enum LearnPhase { Mains, Battery, MainsAgain }

/// <summary>A bit that reliably flips when the power is cut — a candidate "on battery" flag.</summary>
public sealed record LearnCandidate(string Source, int ByteIndex, byte Mask, bool SetMeansBattery, double Score, bool ConfirmedOnReturn)
{
    public string Describe() =>
        $"{SourceName(Source)}, byte {ByteIndex}, bit {System.Numerics.BitOperations.Log2(Mask)} " +
        $"({(SetMeansBattery ? "1" : "0")} = on battery){(ConfirmedOnReturn ? ", confirmed when power returned" : "")}";

    public static string SourceName(string key) => key.Length > 2 ? key[0] switch
    {
        'F' => $"feature report {key[2..]}",
        'G' => $"input report {key[2..]} (polled)",
        'S' => $"input report {key[2..]} (pushed)",
        _ => key,
    } : key;

    public LearnedProfile ToProfile(ushort vid, ushort pid, string name) => new()
    {
        Name = name,
        VendorId = vid,
        ProductId = pid,
        Source = Source[0] switch { 'F' => LearnSource.Feature, 'G' => LearnSource.InputGet, _ => LearnSource.InputStream },
        ReportId = Convert.ToByte(Source[2..], 16),
        ByteIndex = ByteIndex,
        Mask = Mask,
        SetMeansBattery = SetMeansBattery,
        LearnedUtc = DateTime.UtcNow,
    };

    /// <summary>Source key: kind letter (F feature, G polled input, S pushed input) + ':' + report id in hex.</summary>
    public static string Key(char kind, byte reportId) => $"{kind}:{reportId:X2}";
}

/// <summary>
/// Learn mode's brain. Given snapshots of everything a USB device reports, taken on mains, during a power
/// cut and after power returns, it finds bits that are steady within each phase but differ between
/// mains and battery. Status flags flip one or two bits; measurements (voltages) flip many, so bytes
/// with few changed bits score highest.
/// </summary>
public static class LearnAnalyzer
{
    public const int MinSamplesPerPhase = 2;

    public static List<LearnCandidate> Analyze(IReadOnlyDictionary<LearnPhase, List<Dictionary<string, byte[]>>> snaps)
    {
        var result = new List<LearnCandidate>();
        if (!snaps.TryGetValue(LearnPhase.Mains, out var mains) || !snaps.TryGetValue(LearnPhase.Battery, out var batt)) return result;
        if (mains.Count < MinSamplesPerPhase || batt.Count < MinSamplesPerPhase) return result;
        snaps.TryGetValue(LearnPhase.MainsAgain, out var again);
        again ??= new();

        var sources = mains.SelectMany(s => s.Keys)
            .Where(k => mains.All(s => s.ContainsKey(k)) && batt.All(s => s.ContainsKey(k)))
            .Distinct().ToList();

        foreach (var src in sources)
        {
            int len = mains.Concat(batt).Min(s => s[src].Length);
            for (int b = 0; b < len; b++)
            {
                var flips = new List<(byte mask, bool setOnBattery, bool confirmed)>();
                for (int bit = 0; bit < 8; bit++)
                {
                    byte mask = (byte)(1 << bit);
                    if (!Steady(mains, src, b, mask, out bool onMains)) continue;
                    if (!Steady(batt, src, b, mask, out bool onBatt) || onBatt == onMains) continue;
                    bool confirmed = false;
                    if (again.Count >= MinSamplesPerPhase && again.All(s => s.TryGetValue(src, out var d) && d.Length > b))
                    {
                        if (!Steady(again, src, b, mask, out bool onAgain) || onAgain != onMains) continue;   // didn't come back: not a power flag
                        confirmed = true;
                    }
                    flips.Add((mask, onBatt, confirmed));
                }
                foreach (var f in flips)
                {
                    double score = 1.0;
                    if (f.confirmed) score += 1.0;
                    if (f.setOnBattery) score += 0.3;                 // flags are usually "1 = on battery"
                    score -= 0.4 * (flips.Count - 1);                 // many flipped bits in one byte = a measurement
                    if (src[0] == 'F') score += 0.1;                  // feature reports are steady to poll
                    result.Add(new LearnCandidate(src, b, f.mask, f.setOnBattery, Math.Round(score, 2), f.confirmed));
                }
            }
        }
        return result.OrderByDescending(c => c.Score).ThenBy(c => c.Source).ThenBy(c => c.ByteIndex).ToList();
    }

    static bool Steady(List<Dictionary<string, byte[]>> phase, string src, int b, byte mask, out bool value)
    {
        value = false;
        bool? first = null;
        foreach (var s in phase)
        {
            if (!s.TryGetValue(src, out var d) || d.Length <= b) return false;
            bool v = (d[b] & mask) != 0;
            first ??= v;
            if (v != first) return false;
        }
        value = first ?? false;
        return first != null;
    }

    /// <summary>True if anything at all differs between two snapshots (used to notice the moment power is cut).</summary>
    public static bool Changed(Dictionary<string, byte[]> a, Dictionary<string, byte[]> b, IReadOnlySet<(string, int, byte)>? ignoreNoisy = null)
    {
        foreach (var (k, va) in a)
        {
            if (!b.TryGetValue(k, out var vb)) continue;
            for (int i = 0; i < Math.Min(va.Length, vb.Length); i++)
            {
                byte diff = (byte)(va[i] ^ vb[i]);
                if (diff == 0) continue;
                for (int bit = 0; bit < 8; bit++)
                {
                    byte m = (byte)(1 << bit);
                    if ((diff & m) != 0 && (ignoreNoisy == null || !ignoreNoisy.Contains((k, i, m)))) return true;
                }
            }
        }
        return false;
    }

    /// <summary>Bits that change between snapshots taken while nothing happens (counters, live measurements).</summary>
    public static HashSet<(string, int, byte)> NoisyBits(IReadOnlyList<Dictionary<string, byte[]>> calm)
    {
        var set = new HashSet<(string, int, byte)>();
        for (int i = 1; i < calm.Count; i++)
            foreach (var (k, a) in calm[i - 1])
            {
                if (!calm[i].TryGetValue(k, out var b)) continue;
                for (int j = 0; j < Math.Min(a.Length, b.Length); j++)
                {
                    byte diff = (byte)(a[j] ^ b[j]);
                    for (int bit = 0; bit < 8; bit++) if ((diff & (1 << bit)) != 0) set.Add((k, j, (byte)(1 << bit)));
                }
            }
        return set;
    }
}
