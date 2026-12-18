using System.Drawing.Drawing2D;

namespace BlackoutButler.UI;

internal enum TrayKind { Mains, Battery, Alert, Disconnected, Paused }

internal static class Palette
{
    public static readonly Color Ink = Color.FromArgb(28, 28, 32);
    public static readonly Color Muted = Color.FromArgb(105, 108, 118);
    public static readonly Color Line = Color.FromArgb(222, 224, 230);
    public static readonly Color Panel = Color.FromArgb(247, 248, 250);
    public static readonly Color Green = Color.FromArgb(30, 142, 62);
    public static readonly Color Amber = Color.FromArgb(214, 128, 0);
    public static readonly Color Red = Color.FromArgb(200, 40, 40);
    public static readonly Color Grey = Color.FromArgb(120, 124, 132);
    public static readonly Color Blue = Color.FromArgb(46, 104, 196);
    public static readonly Color Bolt = Color.FromArgb(255, 205, 40);
}

/// <summary>Tray icons drawn at runtime: a rounded tile in the state colour with a lightning bolt.</summary>
internal static class TrayIcons
{
    static readonly Dictionary<TrayKind, Icon> Cache = new();

    public static Icon For(TrayKind k)
    {
        if (Cache.TryGetValue(k, out var i)) return i;
        var c = k switch
        {
            TrayKind.Mains => Palette.Green,
            TrayKind.Battery => Palette.Amber,
            TrayKind.Alert => Palette.Red,
            TrayKind.Paused => Palette.Blue,
            _ => Palette.Grey,
        };
        int sz = SystemInformation.SmallIconSize.Width >= 20 ? 32 : 16;
        using var bmp = new Bitmap(sz, sz);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = sz / 16f;
            using var tile = RoundRect(new RectangleF(0.5f * s, 0.5f * s, 15 * s, 15 * s), 3.5f * s);
            using (var b = new SolidBrush(c)) g.FillPath(b, tile);
            var bolt = new[]
            {
                new PointF(9.2f, 1.8f), new PointF(3.8f, 9.0f), new PointF(7.4f, 9.0f),
                new PointF(6.4f, 14.2f), new PointF(12.2f, 6.6f), new PointF(8.4f, 6.6f),
            }.Select(p => new PointF(p.X * s, p.Y * s)).ToArray();
            using (var b = new SolidBrush(k == TrayKind.Mains || k == TrayKind.Paused ? Color.White : Palette.Bolt)) g.FillPolygon(b, bolt);
            if (k == TrayKind.Disconnected)
                using (var p = new Pen(Color.White, 1.6f * s)) g.DrawLine(p, 2.5f * s, 13.5f * s, 13.5f * s, 2.5f * s);
        }
        var h = bmp.GetHicon();
        i = (Icon)Icon.FromHandle(h).Clone();
        Win.Native.DestroyIcon(h);
        Cache[k] = i;
        return i;
    }

    public static GraphicsPath RoundRect(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

/// <summary>Simple horizontal bar (load / battery estimate).</summary>
internal sealed class BarControl : Control
{
    int _value;
    public int Value { get => _value; set { _value = Math.Clamp(value, 0, 100); Invalidate(); } }
    public Color BarColor { get; set; } = Palette.Blue;

    public BarControl()
    {
        DoubleBuffered = true;
        Height = 8;
        BackColor = Color.White;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var bg = new SolidBrush(Palette.Line);
        using var path = TrayIcons.RoundRect(new RectangleF(0, 0, Width - 1, Height - 1), (Height - 1) / 2f);
        e.Graphics.FillPath(bg, path);
        if (_value <= 0) return;
        float w = Math.Max(Height, (Width - 1) * _value / 100f);
        using var fg = new SolidBrush(BarColor);
        using var p2 = TrayIcons.RoundRect(new RectangleF(0, 0, w, Height - 1), (Height - 1) / 2f);
        e.Graphics.FillPath(fg, p2);
    }
}

/// <summary>
/// Makes every button grow to fit its text (keeping its designed size as the minimum), so nothing is
/// clipped at 125–200 % display scaling or with larger system fonts.
/// </summary>
internal static class UiFit
{
    public static void Apply(Control root)
    {
        foreach (Control c in root.Controls)
        {
            if (c is Button b && !b.AutoSize)
            {
                b.MinimumSize = new Size(Math.Max(b.MinimumSize.Width, b.Width), Math.Max(b.MinimumSize.Height, b.Height));
                b.AutoSize = true;
                b.AutoSizeMode = AutoSizeMode.GrowOnly;
                b.Padding = new Padding(Math.Max(b.Padding.Left, 6), b.Padding.Top, Math.Max(b.Padding.Right, 6), b.Padding.Bottom);
            }
            else if (c is CheckBox or RadioButton) c.AutoSize = true;
            Apply(c);
        }
    }
}
