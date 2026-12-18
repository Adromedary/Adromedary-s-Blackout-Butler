using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BlackoutButler.App;
using BlackoutButler.Core.Logging;
using BlackoutButler.Win;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace BlackoutButler.UI;

/// <summary>
/// The main window: hosts the HTML interface (Web/index.html, embedded) in WebView2 and connects it to the
/// app through <see cref="Bridge"/>. Protection never depends on this window — it only shows and edits.
/// </summary>
internal sealed class MainWindow : Form
{
    readonly Controller _c;
    readonly Bridge _bridge;
    readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    bool _ready, _stateDirty = true;
    DateTime _lastPush;
    public static bool DevTools { get; set; }

    public MainWindow(Controller c)
    {
        _c = c;
        _bridge = new Bridge(c, this);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = Controller.AppName;
        try { Icon = Icon.ExtractAssociatedIcon(AppPaths.ExePath); } catch { }
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1240, 820);
        MinimumSize = new Size(1000, 660);
        BackColor = Color.FromArgb(244, 245, 247);
        _web.DefaultBackgroundColor = BackColor;
        Controls.Add(_web);

        _c.Changed += OnChanged;
        _c.LearnChanged += OnLearn;
        Load += async (_, _) => await InitAsync();
    }

    void OnChanged() => _stateDirty = true;
    void OnLearn(LearnSession.View v) => Post(new { type = "learn", data = v });

    async Task InitAsync()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewData);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or COMException or FileNotFoundException)
        {
            Log.Warn("WebView2 unavailable: " + ex.Message);
            ShowFallback();
            return;
        }
        var core = _web.CoreWebView2;
        var st = core.Settings;
        st.AreDevToolsEnabled = DevTools;
        st.AreDefaultContextMenusEnabled = DevTools;
        st.IsStatusBarEnabled = false;
        st.AreBrowserAcceleratorKeysEnabled = DevTools;
        st.IsZoomControlEnabled = false;
        st.IsPinchZoomEnabled = false;
        st.IsGeneralAutofillEnabled = false;
        st.IsPasswordAutosaveEnabled = false;
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (e.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                try { Process.Start(new ProcessStartInfo(e.Uri) { UseShellExecute = true }); } catch { }
        };
        core.WebMessageReceived += OnMessage;
        core.NavigateToString(LoadHtml());
    }

    static string LoadHtml()
    {
        using var s = typeof(MainWindow).Assembly.GetManifestResourceStream("BlackoutButler.Web.index.html")
                      ?? throw new InvalidOperationException("UI resource missing");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        int id = 0;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.GetProperty("type").GetString() != "cmd") return;
            id = root.GetProperty("id").GetInt32();
            var name = root.GetProperty("name").GetString()!;
            JsonElement? args = root.TryGetProperty("args", out var a) && a.ValueKind != JsonValueKind.Null ? a.Clone() : null;
            var result = await _bridge.Handle(name, args);
            Post(new { type = "reply", id, ok = true, data = result });
            if (name == "ready") _ready = true;
            _stateDirty = true;
            Push();
        }
        catch (Exception ex)
        {
            Log.Warn($"UI command failed: {ex.Message}");
            Post(new { type = "reply", id, ok = false, error = ex.Message });
        }
    }

    /// <summary>Called 4× a second by the controller.</summary>
    public void Tick()
    {
        if (!_ready || !Visible || WindowState == FormWindowState.Minimized) return;
        if (_stateDirty || (DateTime.UtcNow - _lastPush).TotalMilliseconds >= 1000) Push();
    }

    void Push()
    {
        if (!_ready) return;
        _stateDirty = false;
        _lastPush = DateTime.UtcNow;
        _bridge.RefreshSlowFacts();
        try { Post(new { type = "state", data = _bridge.BuildState() }); }
        catch (Exception ex) { Log.Error("Could not build UI state", ex); }
    }

    void Post(object msg)
    {
        try { _web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(msg, Bridge.Json)); } catch { }
    }

    public void Toast(string text, bool error) => Post(new { type = "toast", text, error });
    public void Navigate(string page) => Post(new { type = "navigate", page });

    /// <summary>Hides the window, lets the user hover over a button for 3 s, and returns where it is inside its window.</summary>
    public async Task<object?> CapturePosition()
    {
        Hide();
        using var tip = new Form
        {
            FormBorderStyle = FormBorderStyle.None, TopMost = true, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            BackColor = Color.FromArgb(25, 27, 32), Size = new Size(360, 58), Opacity = 0.94,
        };
        var l = new Label { Dock = DockStyle.Fill, ForeColor = Color.White, Font = new Font("Segoe UI", 10.5f), TextAlign = ContentAlignment.MiddleCenter };
        tip.Controls.Add(l);
        var wa = Screen.PrimaryScreen!.WorkingArea;
        tip.Location = new Point(wa.Right - tip.Width - 24, wa.Bottom - tip.Height - 24);
        tip.Show();
        for (int i = 3; i > 0; i--) { l.Text = $"Hover over the button and keep still… {i}"; await Task.Delay(1000); }
        tip.Hide();
        var w = WindowTools.WindowUnderCursor(out var screen);
        Show();
        Activate();
        if (w == null || w.Pid == (uint)Environment.ProcessId) return null;
        var p = screen;
        Native.ScreenToClient(w.Handle, ref p);
        return new { x = p.X, y = p.Y, process = w.ProcessName, title = w.Title };
    }

    void ShowFallback()
    {
        Controls.Clear();
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(40), BackColor = Color.White, WrapContents = false };
        panel.Controls.Add(new Label { Text = "Blackout Butler is protecting your PC", Font = new Font("Segoe UI Semibold", 18f), AutoSize = true });
        panel.Controls.Add(new Label
        {
            Text = "This window needs the Microsoft Edge WebView2 Runtime, which isn't installed on this PC.\n" +
                   "Protection keeps working from the tray icon in the meantime.",
            Font = new Font("Segoe UI", 11f), AutoSize = true, MaximumSize = new Size(700, 0), Margin = new Padding(3, 12, 3, 12),
        });
        var link = new LinkLabel { Text = "Download the WebView2 Runtime from Microsoft", Font = new Font("Segoe UI", 11f), AutoSize = true };
        link.LinkClicked += (_, _) => { try { Process.Start(new ProcessStartInfo("https://go.microsoft.com/fwlink/p/?LinkId=2124703") { UseShellExecute = true }); } catch { } };
        panel.Controls.Add(link);
        Controls.Add(panel);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _c.Changed -= OnChanged;
        _c.LearnChanged -= OnLearn;
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        try { _web.Dispose(); } catch { }   // frees the browser process while the window is closed
        base.OnFormClosed(e);
    }
}
