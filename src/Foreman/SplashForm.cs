using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Foreman;

/// <summary>
/// The small boot screen shown the moment Foreman starts, while WebView2, the MSC catalog and the
/// schedule load in the background. It closes as soon as the main window has drawn its first screen.
/// </summary>
public sealed class SplashForm : Form
{
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 30 };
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
        Text = Core.AppChannel.Name;
        BackColor = Color.FromArgb(0x0D, 0x0C, 0x09);
        DoubleBuffered = true;
        var scale = DeviceDpi / 96f;
        ClientSize = new Size((int)(460 * scale), (int)(280 * scale));
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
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

    // Blueprint look in Waterbury Screw's black and gold: a gold grid on black, the logo drawn like a part on a print.
    private static readonly Color Ink = Color.FromArgb(0xB7, 0x8B, 0x20);      // the gold on wsmpco.com
    private static readonly Color InkLight = Color.FromArgb(0xD4, 0xA7, 0x3A);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        float s = DeviceDpi / 96f, w = ClientSize.Width, h = ClientSize.Height;
        // Everything below is laid out on a 460 x 280 card in pixels (fonts too) and scaled for the screen.
        g.ScaleTransform(s, s);
        w /= s; h /= s;

        // Black paper with a faint warm light in the top left.
        using (var bg = new SolidBrush(Color.FromArgb(0x0D, 0x0C, 0x09))) g.FillRectangle(bg, 0, 0, w, h);
        using (var glow = new GraphicsPath())
        {
            glow.AddEllipse(-w * 0.35f, -h * 0.75f, w * 1.3f, h * 1.9f);
            using var pg = new PathGradientBrush(glow) { CenterPoint = new PointF(w * 0.3f, h * 0.2f), CenterColor = Color.FromArgb(0x2A, 0x24, 0x16), SurroundColors = new[] { Color.FromArgb(0x0D, 0x0C, 0x09) } };
            g.FillPath(pg, glow);
        }

        // Grid: fine lines every 12, heavier every 60, like drafting paper.
        g.SmoothingMode = SmoothingMode.None;
        using (var fine = new Pen(Color.FromArgb(18, Ink), 1f / s))
        using (var major = new Pen(Color.FromArgb(41, Ink), 1f / s))
        {
            for (float x = 0; x < w; x += 12) g.DrawLine(x % 60 == 0 ? major : fine, x, 0, x, h);
            for (float y = 0; y < h; y += 12) g.DrawLine(y % 60 == 0 ? major : fine, 0, y, w, y);
        }
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // Name and shop.
        using (var nameFont = new Font("Segoe UI", 40f, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var white = new SolidBrush(Color.White))
            g.DrawString("FOREMAN", nameFont, white, 28, 56);
        using var mono = new Font(MonoFamily(), 11f, GraphicsUnit.Pixel);
        using (var gold = new SolidBrush(Ink))
            DrawSpaced(g, "WATERBURY SCREW MACHINE PRODUCTS", mono, gold, 36, 112, 1.5f);

        // The logo, dimensioned like a part on a print.
        float cx = 360, cy = 126, r = 46;
        using (var dash = new Pen(Color.FromArgb(150, InkLight), 1f) { DashPattern = new[] { 12f, 4f, 2f, 4f } })
        {
            g.DrawLine(dash, 302, cy, 448, cy);
            g.DrawLine(dash, cx, 66, cx, 188);
        }
        using (var halo = new GraphicsPath())
        {
            halo.AddEllipse(cx - r - 16, cy - r - 16, (r + 16) * 2, (r + 16) * 2);
            using var hb = new PathGradientBrush(halo) { CenterColor = Color.FromArgb(90, Ink), SurroundColors = new[] { Color.FromArgb(0, Ink) } };
            g.FillPath(hb, halo);
        }
        DrawLogoLines(g, cx, cy, r);
        using (var dim = new Pen(Color.FromArgb(190, InkLight), 1f))
        {
            g.DrawLine(dim, 314, 200, 406, 200); g.DrawLine(dim, 314, 194, 314, 206); g.DrawLine(dim, 406, 194, 406, 206);
            g.DrawLine(dim, 422, 80, 422, 172); g.DrawLine(dim, 416, 80, 428, 80); g.DrawLine(dim, 416, 172, 428, 172);
        }
        using (var light = new SolidBrush(InkLight))
        using (var center = new StringFormat { Alignment = StringAlignment.Center })
        using (var dimFont = new Font(MonoFamily(), 10f, GraphicsUnit.Pixel))
            g.DrawString("Ø 1.938", dimFont, light, new RectangleF(cx - 50, 203, 100, 16), center);

        // What it's doing, and a bar that sweeps across.
        using (var statusFont = new Font(MonoFamily(), 12f, GraphicsUnit.Pixel))
        using (var cream = new SolidBrush(Color.FromArgb(0xE9, 0xDC, 0xB8)))
            g.DrawString("› " + _status, statusFont, cream, 34, 199);
        float barW = 200, barX = 36, barY = 228, barH = 4;
        using (var track = Rounded(new RectangleF(barX, barY, barW, barH), barH / 2))
        using (var trackBrush = new SolidBrush(Color.FromArgb(56, Ink)))
            g.FillPath(trackBrush, track);
        var seg = barW * 0.35f;
        var x0 = barX - seg + (barW + seg) * Ease(_phase);
        var clipBefore = g.Clip;
        g.SetClip(new RectangleF(barX, barY - 1, barW, barH + 2));
        using (var run = Rounded(new RectangleF(x0, barY, seg, barH), barH / 2))
        using (var runBrush = new SolidBrush(Ink))
            g.FillPath(runBrush, run);
        g.Clip = clipBefore;

        // Title block in the corner, like on a print.
        using (var boxFont = new Font(MonoFamily(), 9.5f, GraphicsUnit.Pixel))
        using (var light = new SolidBrush(InkLight))
        using (var line = new Pen(Color.FromArgb(180, Ink), 1f))
        using (var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            string a = "SINCE 1938", b = "REV " + _version.ToUpperInvariant();
            float wa = g.MeasureString(a, boxFont).Width + 12, wb = g.MeasureString(b, boxFont).Width + 12, bh = 22;
            float right = w - 20, top = h - 16 - bh, left = right - wa - wb;
            g.DrawRectangle(line, left, top, wa + wb, bh);
            g.DrawLine(line, left + wa, top, left + wa, top + bh);
            g.DrawString(a, boxFont, light, new RectangleF(left, top, wa, bh), center);
            g.DrawString(b, boxFont, light, new RectangleF(left + wa, top, wb, bh), center);
        }
    }

    /// <summary>
    /// The Waterbury Screw logo (a W made of four links with a pin at each joint) drawn in gold outline, like a part on a print.
    /// The outline is made by drawing the links in gold, then the same links a little thinner in black on top.
    /// </summary>
    private static void DrawLogoLines(Graphics g, float cx, float cy, float r)
    {
        var bg = Color.FromArgb(0x0D, 0x0C, 0x09);
        using (var face = new SolidBrush(bg)) g.FillEllipse(face, cx - r, cy - r, r * 2, r * 2);
        using (var rim = new Pen(Ink, 1.5f)) g.DrawEllipse(rim, cx - r, cy - r, r * 2, r * 2);
        using (var inner = new Pen(Color.FromArgb(180, Ink), 0.6f) { DashPattern = new[] { 5f, 5f } })
            g.DrawEllipse(inner, cx - r + 5, cy - r + 5, (r - 5) * 2, (r - 5) * 2);

        var k = r / 46f;
        PointF P(float x, float y) => new(cx + x * k, cy + y * k);
        var joints = new[] { P(-31.7f, -10), P(-18, 22.3f), P(0, -31.7f), P(18, 22.3f), P(31.7f, -10) }; // left, bottom left, top, bottom right, right

        void Links(Color c, float bar, float pin)
        {
            using var pen = new Pen(c, bar * k) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(pen, joints);
            using var fill = new SolidBrush(c);
            foreach (var j in joints) g.FillEllipse(fill, j.X - pin * k, j.Y - pin * k, pin * 2 * k, pin * 2 * k);
        }
        Links(InkLight, 13.6f, 9.6f);
        Links(bg, 10.8f, 8.2f);

        using var line = new Pen(InkLight, 1.2f);
        foreach (var j in joints) g.DrawEllipse(line, j.X - 4.4f * k, j.Y - 4.4f * k, 8.8f * k, 8.8f * k);
        using var mark = new Pen(InkLight, 1f);
        g.DrawLine(mark, cx - 3, cy, cx + 3, cy);
        g.DrawLine(mark, cx, cy - 3, cx, cy + 3);
    }

    private static string? _mono;
    private static string MonoFamily() => _mono ??= FontFamily.Families.Any(f => f.Name == "Cascadia Mono") ? "Cascadia Mono" : "Consolas";

    /// <summary>Draws text with extra space between the letters, like the lettering on a print.</summary>
    private static void DrawSpaced(Graphics g, string text, Font font, Brush brush, float x, float y, float spacing)
    {
        using var fmt = StringFormat.GenericTypographic;
        foreach (var ch in text)
        {
            var str = ch.ToString();
            g.DrawString(str, font, brush, x, y, fmt);
            x += (ch == ' ' ? g.MeasureString("n", font, PointF.Empty, fmt).Width : g.MeasureString(str, font, PointF.Empty, fmt).Width) + spacing;
        }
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
        if (disposing) { _tick.Dispose(); }
        base.Dispose(disposing);
    }
}
