using BlackoutButler.App;
using BlackoutButler.Core.Engine;

namespace BlackoutButler.UI;

/// <summary>Shown at logon: did the previous shutdown finish cleanly?</summary>
internal sealed class LastShutdownForm : Form
{
    public LastShutdownForm(LastShutdownReport r)
    {
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Blackout Butler — last shutdown";
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(600, 400);
        BackColor = Color.White;
        try { Icon = Icon.ExtractAssociatedIcon(AppPaths.ExePath); } catch { }

        var color = r.Kind switch
        {
            LastShutdownKind.CleanByButler or LastShutdownKind.CleanNormal => Palette.Green,
            LastShutdownKind.Unknown => Palette.Amber,
            _ => Palette.Red,
        };
        var head = new Label
        {
            Dock = DockStyle.Top, Height = 52, BackColor = color, ForeColor = Color.White,
            Font = new Font("Segoe UI Semibold", 14f), Text = "   " + r.Title, TextAlign = ContentAlignment.MiddleLeft,
        };
        var body = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Color.White,
            ScrollBars = ScrollBars.Vertical, Font = new Font("Segoe UI", 10f),
            Text = r.Body.Replace("\n", Environment.NewLine),
        };
        var pad = new Panel { Dock = DockStyle.Fill, Padding = new Padding(18, 14, 18, 8) };
        pad.Controls.Add(body);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(12, 6, 12, 10) };
        var ok = new Button { Text = "OK", AutoSize = true, MinimumSize = new Size(90, 30), DialogResult = DialogResult.OK };
        var logs = new Button { Text = "Open logs", AutoSize = true, MinimumSize = new Size(110, 30) };
        logs.Click += (_, _) => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppPaths.LogDir) { UseShellExecute = true }); } catch { } };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(logs);
        Controls.Add(pad);
        Controls.Add(buttons);
        Controls.Add(head);
        AcceptButton = ok;
        Shown += (_, _) => body.SelectionLength = 0;
    }
}
