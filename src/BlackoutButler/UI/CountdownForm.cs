using BlackoutButler.App;
using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Protocol;

using PowerState = BlackoutButler.Core.Engine.PowerState;

namespace BlackoutButler.UI;

/// <summary>Always-on-top window shown while a shutdown is pending.</summary>
internal sealed class CountdownForm : Form
{
    readonly Controller _c;
    readonly Panel _header = new() { Dock = DockStyle.Top, Height = 46 };
    readonly Label _title = new() { AutoSize = false, Dock = DockStyle.Fill, ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 13f), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(14, 0, 0, 0) };
    readonly Label _big = new() { AutoSize = false, Font = new Font("Segoe UI Light", 28f), TextAlign = ContentAlignment.MiddleLeft, Height = 74 };
    readonly BarControl _bar = new() { Height = 8, BarColor = Palette.Red };
    readonly Label _detail = new() { AutoSize = false, ForeColor = Palette.Muted, Height = 22 };
    readonly Label _step = new() { AutoSize = false, Height = 22, ForeColor = Palette.Ink };
    readonly Button _cancel = new() { Text = "Cancel this shutdown", Width = 170, Height = 32 };
    readonly Button _now = new() { Text = "Shut down now", Width = 130, Height = 32 };
    readonly Button _close = new() { Text = "Close", Width = 90, Height = 32 };
    readonly Label _hint = new() { AutoSize = false, ForeColor = Palette.Muted, Height = 20, Font = new Font("Segoe UI", 8f), Text = "Closing this window does not cancel the shutdown." };
    readonly System.Windows.Forms.Timer _closer = new() { Interval = 2500 };
    string? _closingMessage;

    public CountdownForm(Controller c)
    {
        _c = c;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Blackout Butler — power failure";
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = true;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 310);
        TopMost = true;
        ShowInTaskbar = true;
        BackColor = Color.White;
        Icon = TrayIcons.For(TrayKind.Alert);

        _header.Controls.Add(_title);
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(18, 10, 18, 12) };
        int y = 6;
        void Place(Control ctl, int h) { ctl.SetBounds(18, y, ClientSize.Width - 36, h); body.Controls.Add(ctl); y += h + 4; }
        Place(_big, 74);
        Place(_bar, 8);
        y += 6;
        Place(_detail, 22);
        Place(_step, 22);
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Height = 46, WrapContents = false };
        buttons.Controls.AddRange(new Control[] { _close, _now, _cancel });
        Place(buttons, 46);
        Place(_hint, 20);
        Controls.Add(body);
        Controls.Add(_header);

        UiFit.Apply(this);
        _cancel.Click += (_, _) => _c.CancelCountdown();
        _now.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Run the pre-shutdown actions and shut down now?", "Blackout Butler",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                _c.ShutdownNow();
        };
        _close.Click += (_, _) => Close();
        _closer.Tick += (_, _) => { _closer.Stop(); Close(); };
    }

    /// <summary>Never steal focus: "press keys in the foreground app" actions must hit the game, not this window.</summary>
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000; /* WS_EX_NOACTIVATE */ return cp; }
    }

    public void CloseSoon(string? message)
    {
        if (IsDisposed) return;
        if (message == null) { Close(); return; }
        _closingMessage = message;
        UpdateView();
        _closer.Stop();
        _closer.Start();
    }

    public void UpdateView()
    {
        if (IsDisposed) return;
        var e = _c.Engine;
        var s = e.Last;
        var p = _c.Settings.Protection;
        string verb = p.Mode == ShutdownMode.Hibernate ? "Hibernating" : "Shutting down";
        string sim = _c.SimulationActive ? "TEST — " : p.DryRun ? "TEST MODE — " : "";

        Color head = Palette.Red;
        _cancel.Visible = _now.Visible = false;
        _close.Visible = true;
        _bar.Visible = false;
        _hint.Visible = false;

        if (_closingMessage != null)
        {
            head = Palette.Green;
            _title.Text = _closingMessage;
            _big.Text = "✓";
            _step.Text = "";
        }
        else switch (e.State)
        {
            case PowerState.Countdown:
                var rem = e.CountdownRemaining ?? TimeSpan.Zero;
                _title.Text = sim + "Power cut — running on battery";
                _big.Text = $"{verb} in {Math.Ceiling(rem.TotalSeconds):0} s";
                _bar.Visible = true;
                _bar.Value = p.CountdownSeconds == 0 ? 100 : (int)(100 - rem.TotalSeconds / p.CountdownSeconds * 100);
                _cancel.Visible = _now.Visible = true;
                _close.Visible = false;
                _hint.Visible = true;
                _step.Text = p.CountdownSeconds > 0 ? "Your shutdown steps run when the countdown ends." : "";
                break;
            case PowerState.RunningActions:
                head = Palette.Red;
                _title.Text = sim + (e.ActiveRequest?.Critical == true ? "Critical battery" : "Power still out");
                _big.Text = "Preparing to shut down…";
                _step.Text = _c.ActionsProgress;
                _cancel.Visible = true;
                _close.Visible = false;
                _hint.Visible = true;
                break;
            case PowerState.ShuttingDown:
                _title.Text = e.ActiveRequest?.Critical == true ? "Critical battery" : "Power still out";
                _big.Text = verb + "…";
                _step.Text = e.ActiveRequest?.Reason ?? "";
                _close.Visible = false;
                break;
            case PowerState.DryRunDone:
                head = Palette.Blue;
                _title.Text = (_c.SimulationActive ? "Test" : "Test mode") + " finished — nothing was shut down";
                _big.Text = $"Would be {verb.ToLower()} now";
                _step.Text = e.ActiveRequest?.Reason ?? "";
                break;
            default:
                head = Palette.Amber;
                _title.Text = _c.StatusShort();
                _big.Text = "";
                _step.Text = "";
                break;
        }
        _header.BackColor = head;

        if (s != null)
        {
            var pct = Battery.Percent(s, _c.Info);
            var dur = e.OutageElapsed;
            var parts = new List<string>();
            if (dur.HasValue) parts.Add($"On battery {Controller.Fmt(dur.Value)}");
            if (pct is { } pc) parts.Add($"Battery {(Battery.PercentIsEstimate(s) ? "≈" : "")}{pc}%");
            if (s.RuntimeSeconds is { } rt) parts.Add($"{Controller.Fmt(TimeSpan.FromSeconds(rt))} left");
            if (s.LoadPercent is { } l) parts.Add($"Load {l}%");
            _detail.Text = string.Join(" · ", parts);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closer.Dispose();
        base.OnFormClosed(e);
    }
}
