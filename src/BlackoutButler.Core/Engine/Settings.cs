using System.Text.Json;
using System.Text.Json.Serialization;
using BlackoutButler.Core.Protocol;
using BlackoutButler.Core.Ups;

namespace BlackoutButler.Core.Engine;

public enum ShutdownMode { Shutdown, Hibernate }

public sealed class ConnectionSettings
{
    /// <summary>"Auto" = find the UPS by itself; "Fixed" = only use <see cref="Driver"/> on <see cref="Target"/>.</summary>
    public string Mode { get; set; } = "Auto";
    /// <summary>"serial", a USB driver id, or "windows-power".</summary>
    public string? Driver { get; set; }
    /// <summary>"COM5" for serial, "0665:5161" for USB.</summary>
    public string? Target { get; set; }
    /// <summary>Where the UPS was last found; tried first next time.</summary>
    public string? LastDriver { get; set; }
    public string? LastTarget { get; set; }
    public int Baud { get; set; } = 2400;
    public bool Dtr { get; set; } = true;
    public int PollIntervalMs { get; set; } = 2000;
    public List<LearnedProfile> LearnedProfiles { get; set; } = new();

    // ---- pre-release (0.x) fields, migrated by Normalize()
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Port { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LastGoodPort { get; set; }
}

public sealed class ProtectionSettings
{
    /// <summary>Silent seconds on battery before the visible countdown starts (generator switch-over gaps).</summary>
    public int GraceSeconds { get; set; } = 5;
    /// <summary>Visible countdown before pre-shutdown actions + shutdown run.</summary>
    public int CountdownSeconds { get; set; } = 30;

    /// <summary>Critical battery skips the countdown and shuts down at once.</summary>
    public bool CriticalImmediate { get; set; } = true;
    /// <summary>Battery % (reported by the UPS, or estimated from voltage) below which the battery is critical.</summary>
    public int CriticalPercent { get; set; } = 20;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? CriticalCellVoltage { get; set; }
    public bool UseUpsLowFlag { get; set; } = true;
    /// <summary>Consecutive readings needed to confirm critical (filters momentary sag).</summary>
    public int CriticalSamples { get; set; } = 3;
    public bool CriticalRunsActions { get; set; } = false;

    public bool AbortIfPowerReturns { get; set; } = true;
    public ShutdownMode Mode { get; set; } = ShutdownMode.Shutdown;
    /// <summary>If Windows is still running this many seconds after the forced shutdown, use the kernel-level power-off.</summary>
    public int EscalationSeconds { get; set; } = 60;
    /// <summary>Everything runs for real except the final power-off.</summary>
    public bool DryRun { get; set; } = false;
    /// <summary>Safety cap on the whole pre-shutdown action list; after it, shutdown proceeds regardless.</summary>
    public int MaxActionsSeconds { get; set; } = 120;
    /// <summary>Before powering off, ask every remaining app to save and exit (like Windows does), then end the ones that don't.</summary>
    public bool CloseRemainingApps { get; set; } = true;
    public int CloseRemainingSeconds { get; set; } = 10;
    /// <summary>Windows setting AutoEndTasks: never show "apps are preventing shutdown", for every shutdown, not just ours.</summary>
    public bool AutoEndTasksEverywhere { get; set; } = false;
}

public sealed class UpsSettings
{
    public bool QuietHoursEnabled { get; set; } = false;
    public string QuietStart { get; set; } = "23:00";
    public string QuietEnd { get; set; } = "08:00";
    /// <summary>Megatec "Sn": UPS cuts its own output after the PC is down and restarts it when mains returns.</summary>
    public bool UpsOffAfterShutdown { get; set; } = false;
    public int UpsOffDelaySeconds { get; set; } = 120;
}

public sealed class UiSettings
{
    public bool ShowCountdownWindow { get; set; } = true;
    public bool AlarmSound { get; set; } = true;
    public bool Notifications { get; set; } = true;
    public bool NotifyBlips { get; set; } = false;
    /// <summary>At logon, show how the previous shutdown went when Blackout Butler did it or when it was not clean.</summary>
    public bool ReportLastShutdown { get; set; } = true;
    /// <summary>Also report ordinary clean shutdowns.</summary>
    public bool ReportNormalShutdowns { get; set; } = false;
}

public enum ActionType { CloseApp, KillProcess, RunProgram, SendKeys, Click, Wait, WaitForExit }
public enum MouseButtonKind { Left, Right, Middle }

public sealed class ActionDefinition
{
    public bool Enabled { get; set; } = true;
    public ActionType Type { get; set; }
    public string Label { get; set; } = "";
    public int DelayBeforeMs { get; set; } = 0;
    /// <summary>Skip this step unless one of these processes (';'-separated) is running. Empty = always run.</summary>
    public string OnlyIfRunning { get; set; } = "";

    /// <summary>Process name(s) without ".exe"; several may be separated by ';'.</summary>
    public string ProcessName { get; set; } = "";
    public string WindowTitleContains { get; set; } = "";

    public int TimeoutSeconds { get; set; } = 15;
    public bool KillAfterTimeout { get; set; } = true;

    public string Path { get; set; } = "";
    public string Arguments { get; set; } = "";
    public bool WaitForProgram { get; set; } = true;
    public bool Hidden { get; set; } = false;

    public string Keys { get; set; } = "";

    public int X { get; set; }
    public int Y { get; set; }
    public bool RelativeToWindow { get; set; } = true;
    public MouseButtonKind Button { get; set; } = MouseButtonKind.Left;
    public bool DoubleClick { get; set; }

    public double WaitSeconds { get; set; } = 2;

    public ActionDefinition Clone() => (ActionDefinition)MemberwiseClone();

    [JsonIgnore]
    public string[] OnlyIfNames => Split(OnlyIfRunning);

    static string[] Split(string s) => s
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p[..^4] : p)
        .ToArray();

    [JsonIgnore]
    public string[] ProcessNames => ProcessName
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p[..^4] : p)
        .ToArray();

    public string Describe()
    {
        string target = ProcessName.Length > 0 ? ProcessName : "";
        if (WindowTitleContains.Length > 0) target += (target.Length > 0 ? " / " : "") + $"\"{WindowTitleContains}\"";
        string s = Type switch
        {
            ActionType.CloseApp => $"Close {Or(target, "?")} gracefully, wait {TimeoutSeconds}s" + (KillAfterTimeout ? ", then kill" : ""),
            ActionType.KillProcess => $"Kill {Or(target, "?")}",
            ActionType.RunProgram => $"Run {System.IO.Path.GetFileName(Path)} {Arguments}".TrimEnd() + (WaitForProgram ? $" (wait ≤{TimeoutSeconds}s)" : ""),
            ActionType.SendKeys => $"Press {Keys} in {Or(target, "foreground window")}",
            ActionType.Click => $"{(DoubleClick ? "Double-click" : "Click")} {Button.ToString().ToLower()} at {X},{Y} " + (RelativeToWindow ? $"in {Or(target, "foreground window")}" : "on screen"),
            ActionType.Wait => $"Wait {WaitSeconds:0.#}s",
            ActionType.WaitForExit => $"Wait ≤{TimeoutSeconds}s for {Or(target, "?")} to exit" + (KillAfterTimeout ? ", then kill" : ""),
            _ => Type.ToString(),
        };
        if (DelayBeforeMs > 0) s = $"[+{DelayBeforeMs / 1000.0:0.#}s] " + s;
        if (OnlyIfRunning.Length > 0) s += $" — only if {OnlyIfRunning} is running";
        return s;
    }

    static string Or(string a, string b) => a.Length > 0 ? a : b;
}

public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 2;
    public ConnectionSettings Connection { get; set; } = new();
    public ProtectionSettings Protection { get; set; } = new();
    public UpsSettings Ups { get; set; } = new();
    public UiSettings Ui { get; set; } = new();
    public List<ActionDefinition> PreShutdownActions { get; set; } = new();
    public List<ActionDefinition> RestoreActions { get; set; } = new();
    public bool FirstRunDone { get; set; }
    /// <summary>Which welcome tour the user has completed (shown again when a release adds a new one).</summary>
    public int WelcomeVersion { get; set; }

    public AppSettings Clone() =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, SettingsStore.Options), SettingsStore.Options)!;

    /// <summary>Clamp everything to sane ranges so a hand-edited file can't break protection.</summary>
    public void Normalize()
    {
        Connection ??= new(); Protection ??= new(); Ups ??= new(); Ui ??= new();
        PreShutdownActions ??= new(); RestoreActions ??= new();
        var c = Connection;
        c.LearnedProfiles ??= new();
        if (c.Port != null)                                   // migrate 0.x "Port"
        {
            if (!c.Port.Equals("Auto", StringComparison.OrdinalIgnoreCase)) { c.Mode = "Fixed"; c.Driver = "serial"; c.Target = c.Port; }
            c.Port = null;
        }
        if (c.LastGoodPort != null) { c.LastDriver ??= "serial"; c.LastTarget ??= c.LastGoodPort; c.LastGoodPort = null; }
        if (c.Mode != "Fixed") c.Mode = "Auto";
        if (Protection.CriticalCellVoltage is { } cv)         // migrate 0.x voltage threshold
        {
            Protection.CriticalPercent = Battery.EstimateFromCell(cv, true);
            Protection.CriticalCellVoltage = null;
        }
        SchemaVersion = 2;
        Connection.Baud = Connection.Baud is 2400 or 4800 or 9600 or 19200 ? Connection.Baud : 2400;
        Connection.PollIntervalMs = Math.Clamp(Connection.PollIntervalMs, 500, 10000);
        var p = Protection;
        p.GraceSeconds = Math.Clamp(p.GraceSeconds, 0, 600);
        p.CountdownSeconds = Math.Clamp(p.CountdownSeconds, 0, 3600);
        p.CriticalPercent = Math.Clamp(p.CriticalPercent, 5, 60);
        p.CriticalSamples = Math.Clamp(p.CriticalSamples, 1, 20);
        p.EscalationSeconds = Math.Clamp(p.EscalationSeconds, 15, 600);
        p.MaxActionsSeconds = Math.Clamp(p.MaxActionsSeconds, 10, 1800);
        p.CloseRemainingSeconds = Math.Clamp(p.CloseRemainingSeconds, 2, 120);
        Ups.UpsOffDelaySeconds = Math.Clamp(Ups.UpsOffDelaySeconds, 12, 600);
        if (!TimeOnly.TryParse(Ups.QuietStart, out _)) Ups.QuietStart = "23:00";
        if (!TimeOnly.TryParse(Ups.QuietEnd, out _)) Ups.QuietEnd = "08:00";
        foreach (var a in PreShutdownActions.Concat(RestoreActions))
        {
            a.Label ??= ""; a.ProcessName ??= ""; a.OnlyIfRunning ??= ""; a.WindowTitleContains ??= ""; a.Path ??= ""; a.Arguments ??= ""; a.Keys ??= "";
            a.DelayBeforeMs = Math.Clamp(a.DelayBeforeMs, 0, 600_000);
            a.TimeoutSeconds = Math.Clamp(a.TimeoutSeconds, 1, 3600);
            a.WaitSeconds = Math.Clamp(a.WaitSeconds, 0, 3600);
        }
    }
}

public static class SettingsStore
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static AppSettings Load(string path, out string? problem)
    {
        problem = null;
        try
        {
            if (!File.Exists(path)) return New();
            var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? New();
            s.Normalize();
            return s;
        }
        catch (Exception ex)
        {
            problem = $"Settings file was unreadable ({ex.Message}); a backup was kept and defaults were loaded.";
            try { File.Copy(path, path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true); } catch { }
            return New();
        }
    }

    static AppSettings New() { var s = new AppSettings(); s.Normalize(); return s; }

    public static void Save(string path, AppSettings s)
    {
        s.Normalize();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, Options));
        if (File.Exists(path)) File.Replace(tmp, path, null);
        else File.Move(tmp, path);
    }
}
