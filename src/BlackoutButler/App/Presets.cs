using BlackoutButler.Core.Engine;
using BlackoutButler.Win;
using Microsoft.Win32;

namespace BlackoutButler.App;

internal static class AppPaths
{
    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlackoutButler");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string LogDir => Path.Combine(DataDir, "logs");
    public static string HistoryFile => Path.Combine(DataDir, "outages.csv");
    public static string MarkerFile => Path.Combine(DataDir, "last-shutdown.json");
    public static string ReportedFile => Path.Combine(DataDir, "last-report.txt");
    public static string WebViewData => Path.Combine(DataDir, "WebView2");
    public static string ExePath => Environment.ProcessPath ?? Application.ExecutablePath;
}

/// <summary>A ready-made set of steps for a common app, with detection of whether it is installed.</summary>
internal sealed record Preset(string Id, string Name, string Hint, string Icon, bool Recommended, Func<InstalledApp?> Detect, Func<InstalledApp?, IEnumerable<ActionDefinition>> Make);

internal sealed record InstalledApp(string Name, string? ExeName, string? ExePath);

internal static class Presets
{
    static ActionDefinition Close(string label, string procs, int timeout = 15) =>
        new() { Type = ActionType.CloseApp, Label = label, ProcessName = procs, TimeoutSeconds = timeout, KillAfterTimeout = true };

    static string Procs(InstalledApp? app, string fallback) =>
        app?.ExeName is { Length: > 0 } exe && !fallback.Split(';').Contains(exe, StringComparer.OrdinalIgnoreCase) ? exe + ";" + fallback : fallback;

    public static IReadOnlyList<Preset> All { get; } = new List<Preset>
    {
        new("steam", "Steam", "Exits Steam cleanly, so downloads and updates resume next time.", "RunProgram", true,
            () => SteamLocator.Find() is var p && File.Exists(p) ? new InstalledApp("Steam", "steam", p) : InstalledApps.Find("Steam"),
            app => new[]
            {
                new ActionDefinition { Type = ActionType.RunProgram, Label = "Ask Steam to exit", Path = app?.ExePath ?? SteamLocator.Find(),
                    Arguments = "-shutdown", WaitForProgram = true, TimeoutSeconds = 10, OnlyIfRunning = "steam" },
                new ActionDefinition { Type = ActionType.WaitForExit, Label = "Wait for Steam to exit", ProcessName = "steam", TimeoutSeconds = 30, KillAfterTimeout = true },
            }),
        new("xdm", "Xtreme Download Manager", "Lets XDM save its downloads, then closes it.", "CloseApp", true,
            () => InstalledApps.Find("Xtreme Download Manager"),
            app => new[] { Close("Close XDM", Procs(app, "xdm-app;xdman;xdm")) }),
        new("idm", "Internet Download Manager", "Closes IDM after it saves its queue.", "CloseApp", true,
            () => InstalledApps.Find("Internet Download Manager"),
            app => new[] { Close("Close IDM", Procs(app, "IDMan")) }),
        new("fdm", "Free Download Manager", "Closes FDM so it saves download progress.", "CloseApp", true,
            () => InstalledApps.Find("Free Download Manager"),
            app => new[] { Close("Close Free Download Manager", Procs(app, "fdm")) }),
        new("qbittorrent", "qBittorrent", "Closes qBittorrent so it saves torrent progress.", "CloseApp", true,
            () => InstalledApps.Find("qBittorrent"),
            app => new[] { Close("Close qBittorrent", Procs(app, "qbittorrent"), 20) }),
        new("epic", "Epic Games Launcher", "Closes the launcher so its downloads pause cleanly.", "CloseApp", true,
            () => InstalledApps.Find("Epic Games Launcher"),
            app => new[] { Close("Close Epic Games Launcher", "EpicGamesLauncher", 20) }),
        new("save", "Save the app in front", "Presses Ctrl+S in whatever window is in front.", "SendKeys", false,
            () => null, _ => new[] { new ActionDefinition { Type = ActionType.SendKeys, Label = "Save the app in front", Keys = "Ctrl+S" } }),
        new("game", "Close the game in front", "Presses Alt+F4 in whatever window is in front.", "SendKeys", false,
            () => null, _ => new[] { new ActionDefinition { Type = ActionType.SendKeys, Label = "Close the game in front", Keys = "Alt+F4" } }),
        new("media", "Pause media", "Sends the Play/Pause media key.", "SendKeys", false,
            () => null, _ => new[] { new ActionDefinition { Type = ActionType.SendKeys, Label = "Pause media", Keys = "MediaPlayPause" } }),
    };

    public static Preset? Get(string id) => All.FirstOrDefault(p => p.Id == id);
}

/// <summary>Reads the "Apps &amp; features" list from the registry (all users + current user, 64- and 32-bit).</summary>
internal static class InstalledApps
{
    static List<(string Name, string? Icon, string? Location)>? _cache;
    static DateTime _cacheTime;

    static List<(string Name, string? Icon, string? Location)> Load()
    {
        if (_cache != null && DateTime.UtcNow - _cacheTime < TimeSpan.FromMinutes(5)) return _cache;
        var list = new List<(string, string?, string?)>();
        foreach (var (hive, path) in new[]
                 {
                     (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                     (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
                     (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                 })
        {
            try
            {
                using var root = hive.OpenSubKey(path);
                if (root == null) continue;
                foreach (var sub in root.GetSubKeyNames())
                {
                    using var k = root.OpenSubKey(sub);
                    if (k?.GetValue("DisplayName") is string name)
                        list.Add((name, k.GetValue("DisplayIcon") as string, k.GetValue("InstallLocation") as string));
                }
            }
            catch { }
        }
        _cache = list;
        _cacheTime = DateTime.UtcNow;
        return list;
    }

    public static InstalledApp? Find(string displayNameContains)
    {
        var hit = Load().FirstOrDefault(a => a.Name.Contains(displayNameContains, StringComparison.OrdinalIgnoreCase));
        if (hit.Name == null) return null;
        string? exe = null, exePath = null;
        if (hit.Icon is { Length: > 0 } icon)
        {
            var p = icon.Split(',')[0].Trim('"', ' ');
            var n = Path.GetFileNameWithoutExtension(p);
            bool uninstaller = n.StartsWith("unins", StringComparison.OrdinalIgnoreCase) || n.Contains("uninst", StringComparison.OrdinalIgnoreCase)
                               || n.Contains("setup", StringComparison.OrdinalIgnoreCase);
            if (p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !uninstaller) { exePath = p; exe = n; }
        }
        return new InstalledApp(hit.Name, exe, exePath);
    }
}
