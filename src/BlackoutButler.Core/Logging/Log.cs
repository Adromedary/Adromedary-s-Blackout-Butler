using System.Globalization;
using System.Text;
using BlackoutButler.Core.Engine;

namespace BlackoutButler.Core.Logging;

public enum LogLevel { Info, Warn, Error }
public sealed record LogEntry(DateTime Time, LogLevel Level, string Message);

/// <summary>Daily log files (kept 30 days) plus an in-memory ring for the UI.</summary>
public static class Log
{
    static readonly object Gate = new();
    static string? _dir;
    static readonly LinkedList<LogEntry> Ring = new();
    const int RingSize = 1000;

    public static event Action<LogEntry>? Logged;
    public static string? Directory => _dir;

    public static void Init(string dir, int keepDays = 30)
    {
        _dir = dir;
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            foreach (var f in System.IO.Directory.GetFiles(dir, "*.log"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-keepDays)) File.Delete(f);
        }
        catch { /* best effort */ }
    }

    public static void Info(string msg) => Write(LogLevel.Info, msg);
    public static void Warn(string msg) => Write(LogLevel.Warn, msg);
    public static void Error(string msg, Exception? ex = null) => Write(LogLevel.Error, ex == null ? msg : $"{msg}: {ex}");

    public static IReadOnlyList<LogEntry> Recent()
    {
        lock (Gate) return Ring.ToList();
    }

    static void Write(LogLevel level, string msg)
    {
        var e = new LogEntry(DateTime.Now, level, msg);
        lock (Gate)
        {
            Ring.AddLast(e);
            while (Ring.Count > RingSize) Ring.RemoveFirst();
            if (_dir != null)
            {
                try
                {
                    File.AppendAllText(System.IO.Path.Combine(_dir, e.Time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log"),
                        Format(e) + Environment.NewLine, Encoding.UTF8);
                }
                catch { /* disk full / locked - never crash protection over logging */ }
            }
        }
        try { Logged?.Invoke(e); } catch { }
    }

    public static string Format(LogEntry e) =>
        $"{e.Time:yyyy-MM-dd HH:mm:ss} [{e.Level.ToString().ToUpperInvariant(),-5}] {e.Message}";
}

/// <summary>Outage history as a CSV file the user can open in Excel.</summary>
public sealed class OutageHistory(string path)
{
    const string Header = "start_local,end_local,duration_s,outcome,min_cell_v,max_load_pct,simulated,min_battery_pct";
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    public string Path { get; } = path;

    public void Append(OutageRecord r)
    {
        lock (this)
        {
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                bool newFile = !File.Exists(Path);
                using var w = new StreamWriter(Path, append: true, Encoding.UTF8);
                if (newFile) w.WriteLine(Header);
                w.WriteLine(string.Join(",",
                    r.StartUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", Inv),
                    r.EndUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", Inv),
                    ((int)Math.Round(r.Duration.TotalSeconds)).ToString(Inv),
                    r.Outcome,
                    r.MinCellVoltage.ToString("0.00", Inv),
                    r.MaxLoad.ToString(Inv),
                    r.Simulated ? "yes" : "no",
                    r.MinPercent.ToString(Inv)));
            }
            catch (Exception ex) { Log.Error("Could not write outage history", ex); }
        }
    }

    public IReadOnlyList<OutageRecord> Load(int max = 500)
    {
        var list = new List<OutageRecord>();
        try
        {
            if (!File.Exists(Path)) return list;
            foreach (var line in File.ReadLines(Path).Skip(1))
            {
                var f = line.Split(',');
                if (f.Length < 7) continue;
                if (!DateTime.TryParseExact(f[0], "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.AssumeLocal, out var s)) continue;
                if (!DateTime.TryParseExact(f[1], "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.AssumeLocal, out var e)) continue;
                if (!Enum.TryParse<OutageOutcome>(f[3], out var o)) continue;
                double.TryParse(f[4], NumberStyles.Float, Inv, out var v);
                int.TryParse(f[5], NumberStyles.Integer, Inv, out var l);
                int pct = f.Length >= 8 && int.TryParse(f[7], NumberStyles.Integer, Inv, out var mp) ? mp : -1;
                list.Add(new OutageRecord(s.ToUniversalTime(), e.ToUniversalTime(), o, v, l, f[6] == "yes", pct));
            }
        }
        catch (Exception ex) { Log.Error("Could not read outage history", ex); }
        return list.Count > max ? list.Skip(list.Count - max).ToList() : list;
    }
}
