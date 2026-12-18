using System.Text.Json;

namespace BlackoutButler.Core.Engine;

public sealed record StepRecord(string Name, bool Ok, string Message);

/// <summary>Written to disk just before Blackout Butler powers the PC off; read back at the next logon.</summary>
public sealed record ShutdownMarker(
    DateTime TimeUtc,
    string Reason,
    bool Critical,
    ShutdownMode Mode,
    DateTime? OutageStartUtc,
    List<StepRecord> Steps,
    int AppsClosed = 0,
    int AppsKilled = 0)
{
    public static void Save(string path, ShutdownMarker m)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        JsonSerializer.Serialize(fs, m, SettingsStore.Options);
        fs.Flush(true);
    }

    public static ShutdownMarker? Load(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<ShutdownMarker>(File.ReadAllText(path), SettingsStore.Options) : null; }
        catch { return null; }
    }
}

/// <summary>A System-log event relevant to how Windows last stopped.</summary>
public sealed record PowerEvent(int Id, string Provider, DateTime TimeUtc, string Detail = "");

public enum LastShutdownKind
{
    /// <summary>Blackout Butler shut down and Windows finished cleanly.</summary>
    CleanByButler,
    /// <summary>Normal shutdown by the user / Windows, finished cleanly.</summary>
    CleanNormal,
    /// <summary>Blackout Butler started a shutdown but power died before Windows finished.</summary>
    UncleanDuringButler,
    /// <summary>Windows stopped without shutting down (power cut, crash, reset button).</summary>
    Unclean,
    /// <summary>Not enough information (event log unreadable).</summary>
    Unknown,
}

public sealed record LastShutdownReport(LastShutdownKind Kind, string Title, string Body, ShutdownMarker? Marker)
{
    public bool IsProblem => Kind is LastShutdownKind.Unclean or LastShutdownKind.UncleanDuringButler;
}

public static class ShutdownReportBuilder
{
    // Microsoft-Windows-Kernel-General 12 = OS started, 13 = OS shutting down (logged at the very end of a clean shutdown).
    // Microsoft-Windows-Kernel-Power 41 = rebooted without cleanly shutting down. EventLog 6008 = previous shutdown was unexpected.
    public const string KernelGeneral = "Microsoft-Windows-Kernel-General";
    public const string KernelPower = "Microsoft-Windows-Kernel-Power";
    public const string EventLogProvider = "EventLog";

    /// <param name="events">Events from the System log, any order, null if the log could not be read.</param>
    /// <param name="bootUtc">When this Windows session started.</param>
    /// <param name="marker">Blackout Butler's marker, if one exists and was not reported yet.</param>
    public static LastShutdownReport Build(IReadOnlyList<PowerEvent>? events, DateTime bootUtc, ShutdownMarker? marker)
    {
        // A marker only belongs to this boot if it was written before the boot and not long before.
        if (marker != null && (marker.TimeUtc > bootUtc.AddMinutes(1) || marker.TimeUtc < bootUtc.AddDays(-14)))
            marker = null;

        // ...and only if Windows hasn't booted in between (then it describes an older shutdown).
        if (marker != null && events != null && events.Any(e => e.Id == 12 && e.Provider == KernelGeneral
                && e.TimeUtc > marker.TimeUtc && e.TimeUtc < bootUtc.AddMinutes(-1)))
            marker = null;

        if (events == null)
        {
            return marker != null
                ? new(LastShutdownKind.Unknown, "Blackout Butler shut the PC down",
                    Describe(marker) + "\n\nThe Windows event log could not be read, so a clean finish can't be confirmed.", marker)
                : new(LastShutdownKind.Unknown, "Last shutdown: unknown", "The Windows event log could not be read.", null);
        }

        // Unclean markers are logged early in *this* boot.
        var window = bootUtc.AddMinutes(-2);
        bool unclean = events.Any(e => e.TimeUtc >= window &&
            ((e.Id == 41 && e.Provider == KernelPower) || (e.Id == 6008 && e.Provider == EventLogProvider)));

        // The last clean-shutdown event before this boot.
        var lastClean = events.Where(e => e.Id == 13 && e.Provider == KernelGeneral && e.TimeUtc <= bootUtc)
                              .OrderByDescending(e => e.TimeUtc).FirstOrDefault();

        if (marker != null)
        {
            bool finished = !unclean && lastClean != null && lastClean.TimeUtc >= marker.TimeUtc.AddSeconds(-5);
            if (finished)
            {
                var secs = (lastClean!.TimeUtc - marker.TimeUtc).TotalSeconds;
                return new(LastShutdownKind.CleanByButler, "Last shutdown was clean ✓",
                    Describe(marker) + $"\n\nWindows finished shutting down {Math.Max(0, secs):0} s later and recorded a normal shutdown.", marker);
            }
            if (unclean)
                return new(LastShutdownKind.UncleanDuringButler, "Last shutdown did NOT finish ⚠",
                    Describe(marker) + "\n\nBut Windows did not finish before power was lost. The battery ran out sooner than expected, or shutdown " +
                    "took too long. Consider a shorter countdown, fewer/faster actions, or a lower 'critical' threshold — and check open downloads.", marker);
            return new(LastShutdownKind.Unknown, "Blackout Butler shut the PC down",
                Describe(marker) + "\n\nWindows did not log its usual 'shutdown complete' event, so a clean finish can't be confirmed.", marker);
        }

        if (unclean)
            return new(LastShutdownKind.Unclean, "Last shutdown was NOT clean ⚠",
                "Windows stopped without shutting down (power cut, crash or reset), and Blackout Butler did not start it. " +
                "If the power failed, check that Blackout Butler was running and connected to the UPS at the time.", null);

        return new(LastShutdownKind.CleanNormal, "Last shutdown was clean ✓",
            lastClean != null ? $"Normal Windows shutdown at {lastClean.TimeUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}." : "Normal Windows shutdown.", null);
    }

    public static string Describe(ShutdownMarker m)
    {
        var lines = new List<string>();
        string verb = m.Mode == ShutdownMode.Hibernate ? "hibernated" : "shut down";
        lines.Add($"Blackout Butler {verb} the PC at {m.TimeUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}.");
        lines.Add("Reason: " + m.Reason + (m.OutageStartUtc is { } s ? $" (power out since {s.ToLocalTime():HH:mm:ss}, {(m.TimeUtc - s).TotalSeconds:0} s)" : ""));
        if (m.Steps.Count > 0)
        {
            lines.Add("");
            lines.Add("Pre-shutdown actions:");
            foreach (var st in m.Steps) lines.Add($"  {(st.Ok ? "✓" : "✗")} {st.Name} — {st.Message}");
        }
        if (m.AppsClosed + m.AppsKilled > 0)
            lines.Add($"Remaining apps: {m.AppsClosed} closed themselves, {m.AppsKilled} had to be ended.");
        return string.Join("\n", lines);
    }
}
