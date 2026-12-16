using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Foreman;

/// <summary>
/// The small boot screen shown the moment Foreman starts, while WebView2, the MSC catalog and the
/// schedule load in the background. It closes as soon as the main window has drawn its first screen.
/// </summary>
public sealed class SplashForm : Form
{
    private static readonly Color Gold = Color.FromArgb(0xD9, 0xB1, 0x4E);
    private static readonly Color GoldLight = Color.FromArgb(0xF7, 0xE3, 0xA3);
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 30 };
    private readonly Image? _logo;
    private readonly string _version;
    private float _phase;
    private string _status = "Starting up…";

    public SplashForm(string version)
    {
        _version = version;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = false; // only the real window goes on the taskbar
        TopMost = true;
        Text = "Foreman";
        BackColor = Color.FromArgb(0x16, 0x13, 0x0C);
        DoubleBuffered = true;
        var scale = DeviceDpi / 96f;
        ClientSize = new Size((int)(460 * scale), (int)(280 * scale));
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        try { _logo = new Icon(Icon ?? SystemIcons.Application, 256, 256).ToBitmap(); } catch { _logo = null; }
        _tick.Tick += (_, _) => { _phase = (_phase + 0.018f) % 1f; Invalidate(); };
        _tick.Start();
    }

    /// <summary>Short line under the name, e.g. "Loading the MSC catalog…".</summary>
    public void SetStatus(string text)
    {
        if (IsDisposed) return;
        _status = text;
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        using var path = Rounded(new Rectangle(0, 0, Width, Height), (int)(18 * DeviceDpi / 96f));
        Region = new Region(path);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        float s = DeviceDpi / 96f, w = ClientSize.Width, h = ClientSize.Height;

        // Warm dark background with a soft glow behind the name.
        using (var bg = new LinearGradientBrush(new PointF(0, 0), new PointF(0, h), Color.FromArgb(0x2B, 0x23, 0x10), Color.FromArgb(0x0E, 0x0C, 0x08)))
            g.FillRectangle(bg, 0, 0, w, h);
        using (var glow = new GraphicsPath())
        {
            glow.AddEllipse(w * 0.1f, -h * 0.25f, w * 0.8f, h * 0.9f);
            using var pg = new PathGradientBrush(glow) { CenterColor = Color.FromArgb(70, 0xD9, 0xB1, 0x4E), SurroundColors = new[] { Color.FromArgb(0, 0xD9, 0xB1, 0x4E) } };
            g.FillPath(pg, glow);
        }

        // Logo and name.
        var logoSize = 64 * s;
        if (_logo is not null) g.DrawImage(_logo, (w - logoSize) / 2, 40 * s, logoSize, logoSize);
        using (var nameFont = new Font("Segoe UI Semibold", 30f, FontStyle.Bold, GraphicsUnit.Point))
        using (var nameBrush = new LinearGradientBrush(new RectangleF(0, 112 * s, w, 50 * s), GoldLight, Gold, LinearGradientMode.Vertical))
        using (var center = new StringFormat { Alignment = StringAlignment.Center })
        {
            g.DrawString("Foreman", nameFont, nameBrush, new RectangleF(0, 110 * s, w, 60 * s), center);
            using var small = new Font("Segoe UI", 9.5f, GraphicsUnit.Point);
            using var dim = new SolidBrush(Color.FromArgb(0xC8, 0xBF, 0xA8));
            g.DrawString(_status, small, dim, new RectangleF(0, 178 * s, w, 24 * s), center);
        }

        // Thin loading bar that sweeps across.
        float barW = 220 * s, barX = (w - barW) / 2, barY = 214 * s, barH = 4 * s;
        using (var track = Rounded(new RectangleF(barX, barY, barW, barH), barH / 2))
        using (var trackBrush = new SolidBrush(Color.FromArgb(50, 255, 255, 255)))
            g.FillPath(trackBrush, track);
        var seg = barW * 0.35f;
        var x = barX - seg + (barW + seg) * Ease(_phase);
        var clip = g.Clip;
        g.SetClip(new RectangleF(barX, barY - 1, barW, barH + 2));
        using (var run = Rounded(new RectangleF(x, barY, seg, barH), barH / 2))
        using (var runBrush = new SolidBrush(Gold))
            g.FillPath(runBrush, run);
        g.Clip = clip;

        using (var tiny = new Font("Segoe UI", 8f, GraphicsUnit.Point))
        using (var faint = new SolidBrush(Color.FromArgb(0x8A, 0x7E, 0x62)))
        using (var center = new StringFormat { Alignment = StringAlignment.Center })
            g.DrawString($"Waterbury Screw Machine Products  ·  Version {_version}", tiny, faint, new RectangleF(0, h - 34 * s, w, 20 * s), center);
    }

    private static float Ease(float t) => t < 0.5f ? 2 * t * t : 1 - MathF.Pow(-2 * t + 2, 2) / 2;

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        var d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tick.Dispose(); _logo?.Dispose(); }
        base.Dispose(disposing);
    }
}
