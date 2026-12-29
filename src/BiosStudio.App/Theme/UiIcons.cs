using System.Drawing.Drawing2D;
using System.Runtime.CompilerServices;

namespace BiosStudio.App.Theme;

/// <summary>
/// Line-icon set (16×16 design grid, 1.5-unit round stroke).
/// New API: <see cref="Paint"/> draws any glyph in any colour/size (vector, so it stays crisp at 16–48 px and any DPI),
/// <see cref="Has"/> / <see cref="Names"/> enumerate available glyph names, <see cref="Render"/> returns a bitmap.
/// The legacy <c>Bitmap</c> fields (OpenRom, SaveRom, …) are kept so un-migrated views still compile.
/// </summary>
public static class UiIcons
{
    private const float Design = 16f;
    private const float SW = 1.5f;

    /// <summary>Neutral ink used by the legacy bitmap fields (readable on light and dark surfaces).</summary>
    public static readonly Color LegacyInk = Color.FromArgb(255, 128, 138, 152);

    private static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        p.AddArc(x, y, r * 2, r * 2, 180, 90);
        p.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
        p.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
        p.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
        p.CloseFigure();
        return p;
    }

    private static readonly Dictionary<string, Action<Graphics, Pen>> Glyphs = BuildGlyphs();

    private static Dictionary<string, Action<Graphics, Pen>> BuildGlyphs()
    {
        var d = new Dictionary<string, Action<Graphics, Pen>>(StringComparer.OrdinalIgnoreCase);

        // ---------- Legacy glyphs (ported 1:1 from the original bitmap set) ----------
        d["open-rom"] = (g, p) =>
        {
            g.DrawPolygon(p, [new Pointd(3, 12.6), new Pointd(3, 4.9), new Pointd(6.3, 4.9), new Pointd(7.7, 6.5), new Pointd(13, 6.5), new Pointd(13, 12.6)]);
            g.DrawLine(p, 3, 12.6F, 13, 12.6F);
        };
        d["folder"] = d["open-rom"];

        d["unwrap"] = (g, p) =>
        {
            g.DrawLines(p, [new Pointd(3, 6.5), new Pointd(8, 3.2), new Pointd(13, 6.5), new Pointd(13, 11.8), new Pointd(8, 13.5), new Pointd(3, 11.8), new Pointd(3, 6.5)]);
            g.DrawLine(p, 8, 3.2F, 8, 13.5F);
            g.DrawLine(p, 3, 6.5F, 8, 8.8F);
            g.DrawLine(p, 13, 6.5F, 8, 8.8F);
        };

        d["save-rom"] = (g, p) =>
        {
            using var outer = RoundRect(4.4F, 4.4F, 7.2F, 7.2F, 1.4F);
            g.DrawPath(p, outer);
            g.DrawRectangle(p, 6.9F, 6.9F, 2.2F, 2.2F);
            foreach (float t in new[] { 6.6F, 9.4F })
            {
                g.DrawLine(p, t, 2.7F, t, 4.4F);
                g.DrawLine(p, t, 11.6F, t, 13.3F);
                g.DrawLine(p, 2.7F, t, 4.4F, t);
                g.DrawLine(p, 11.6F, t, 13.3F, t);
            }
        };

        d["save"] = (g, p) =>
        {
            g.DrawLines(p, [new Pointd(3, 3), new Pointd(10.6, 3), new Pointd(13, 5.4), new Pointd(13, 13), new Pointd(3, 13), new Pointd(3, 3)]);
            g.DrawLines(p, [new Pointd(5.6, 3), new Pointd(5.6, 6.6), new Pointd(10.2, 6.6), new Pointd(10.2, 3)]);
            g.DrawRectangle(p, 5.4F, 9.2F, 5.2F, 3.8F);
        };

        d["terminal"] = (g, p) =>
        {
            using var outer = RoundRect(2.4F, 3.4F, 11.2F, 9.2F, 1.5F);
            g.DrawPath(p, outer);
            g.DrawLines(p, [new Pointd(5, 6.4), new Pointd(7.2, 8.1), new Pointd(5, 9.8)]);
            g.DrawLine(p, 8.2F, 9.8F, 11.2F, 9.8F);
        };

        d["doc"] = (g, p) =>
        {
            g.DrawPolygon(p, [new Pointd(4.6, 2.9), new Pointd(9.8, 2.9), new Pointd(11.7, 4.9), new Pointd(11.7, 13.1), new Pointd(4.6, 13.1)]);
            g.DrawLines(p, [new Pointd(9.8, 2.9), new Pointd(9.8, 4.9), new Pointd(11.7, 4.9)]);
            g.DrawLine(p, 6.5F, 7.2F, 9.9F, 7.2F);
            g.DrawLine(p, 6.5F, 9.1F, 9.9F, 9.1F);
            g.DrawLine(p, 6.5F, 11F, 8.5F, 11F);
        };
        d["file"] = d["doc"];

        d["undo"] = (g, p) =>
        {
            g.DrawBezier(p, 12F, 10.8F, 12.6F, 5.6F, 8.4F, 3.4F, 5.2F, 5.4F);
            g.DrawLines(p, [new Pointd(3.4, 3.2), new Pointd(5.2, 5.4), new Pointd(7.6, 4.9)]);
        };

        d["search"] = (g, p) =>
        {
            g.DrawEllipse(p, 3.4F, 3.4F, 6.8F, 6.8F);
            g.DrawLine(p, 9.4F, 9.4F, 12.9F, 12.9F);
        };

        d["shield"] = (g, p) =>
        {
            g.DrawPolygon(p, [new Pointd(8, 2.4), new Pointd(12.6, 4.2), new Pointd(12.2, 9.2), new Pointd(8, 13.4), new Pointd(3.8, 9.2), new Pointd(3.4, 4.2)]);
        };

        d["back"] = (g, p) =>
        {
            g.DrawLine(p, 13F, 8F, 3.4F, 8F);
            g.DrawLines(p, [new Pointd(7, 4.4), new Pointd(3.4, 8), new Pointd(7, 11.6)]);
        };

        d["forward"] = (g, p) =>
        {
            g.DrawLine(p, 3F, 8F, 12.6F, 8F);
            g.DrawLines(p, [new Pointd(9, 4.4), new Pointd(12.6, 8), new Pointd(9, 11.6)]);
        };

        d["eye"] = (g, p) =>
        {
            g.DrawBezier(p, 2.6F, 8F, 6F, 3.6F, 10F, 3.6F, 13.4F, 8F);
            g.DrawBezier(p, 2.6F, 8F, 6F, 12.4F, 10F, 12.4F, 13.4F, 8F);
            g.DrawEllipse(p, 6.4F, 6.4F, 3.2F, 3.2F);
        };

        d["extract"] = (g, p) =>
        {
            g.DrawLine(p, 8, 3F, 8, 9.4F);
            g.DrawLines(p, [new Pointd(5.3, 7), new Pointd(8, 9.7), new Pointd(10.7, 7)]);
            g.DrawLines(p, [new Pointd(3.2, 10.6), new Pointd(3.2, 13), new Pointd(12.8, 13), new Pointd(12.8, 10.6)]);
        };
        d["download"] = d["extract"];

        d["upload"] = (g, p) =>
        {
            g.DrawLine(p, 8, 9.8F, 8, 3.4F);
            g.DrawLines(p, [new Pointd(5.3, 6.1), new Pointd(8, 3.4), new Pointd(10.7, 6.1)]);
            g.DrawLines(p, [new Pointd(3.2, 10.6), new Pointd(3.2, 13), new Pointd(12.8, 13), new Pointd(12.8, 10.6)]);
        };

        d["replace"] = (g, p) =>
        {
            g.DrawArc(p, 3.6F, 3.6F, 8.8F, 8.8F, 40F, 280F);
            g.DrawLines(p, [new Pointd(10.4, 2.6), new Pointd(12.6, 5.6), new Pointd(9, 6.6)]);
        };

        d["insert"] = (g, p) =>
        {
            using var outer = RoundRect(3F, 3F, 10F, 10F, 2F);
            g.DrawPath(p, outer);
            g.DrawLine(p, 8F, 5.5F, 8F, 10.5F);
            g.DrawLine(p, 5.5F, 8F, 10.5F, 8F);
        };

        d["delete"] = (g, p) =>
        {
            using var outer = RoundRect(3F, 3F, 10F, 10F, 2F);
            g.DrawPath(p, outer);
            g.DrawLine(p, 6.2F, 6.2F, 9.8F, 9.8F);
            g.DrawLine(p, 9.8F, 6.2F, 6.2F, 9.8F);
        };

        d["sliders"] = (g, p) =>
        {
            float[] ys = { 4.4F, 8F, 11.6F };
            float[] knob = { 6.2F, 10.2F, 5.4F };
            for (int i = 0; i < 3; i++)
            {
                g.DrawLine(p, 3F, ys[i], knob[i] - 2.7F, ys[i]);
                g.DrawLine(p, knob[i] + 2.7F, ys[i], 13F, ys[i]);
                g.DrawEllipse(p, knob[i] - 2.4F, ys[i] - 2.4F, 4.8F, 4.8F);
            }
        };
        d["customize"] = d["sliders"];
        d["settings"] = d["sliders"];

        d["microcode"] = (g, p) =>
        {
            using var chip = RoundRect(2.4F, 4.4F, 5.8F, 7.2F, 1.3F);
            g.DrawPath(p, chip);
            g.DrawRectangle(p, 4.3F, 7F, 2F, 2F);
            foreach (float t in new[] { 6.4F, 9.6F })
            {
                g.DrawLine(p, 1F, t, 2.4F, t);
                g.DrawLine(p, 8.2F, t, 9.6F, t);
            }
            g.DrawLine(p, 10.4F, 5.6F, 14.4F, 5.6F);
            g.DrawLines(p, [new Pointd(12.9, 4.1), new Pointd(14.4, 5.6), new Pointd(12.9, 7.1)]);
            g.DrawLine(p, 13.9F, 10.4F, 9.9F, 10.4F);
            g.DrawLines(p, [new Pointd(11.4, 8.9), new Pointd(9.9, 10.4), new Pointd(11.4, 11.9)]);
        };

        d["bolt"] = (g, p) =>
        {
            g.DrawPolygon(p, [new Pointd(9, 2.4), new Pointd(4.4, 8.6), new Pointd(7.8, 8.6), new Pointd(7, 13.6), new Pointd(11.6, 7.4), new Pointd(8.2, 7.4)]);
        };

        d["copy"] = (g, p) =>
        {
            using var r1 = RoundRect(5.2F, 5.2F, 7.4F, 7.8F, 1.2F);
            g.DrawPath(p, r1);
            g.DrawLines(p, [new Pointd(5.2, 10.6), new Pointd(3.4, 10.6), new Pointd(3.4, 3.4), new Pointd(10.4, 3.4), new Pointd(10.4, 5.2)]);
        };

        // ---------- New glyphs (design brief §2) ----------
        d["dashboard"] = (g, p) =>
        {
            using (var a = RoundRect(2.5F, 2.5F, 4.5F, 4.5F, 1.1F)) g.DrawPath(p, a);
            using (var b = RoundRect(9F, 2.5F, 4.5F, 4.5F, 1.1F)) g.DrawPath(p, b);
            using (var c = RoundRect(2.5F, 9F, 4.5F, 4.5F, 1.1F)) g.DrawPath(p, c);
            using (var e = RoundRect(9F, 9F, 4.5F, 4.5F, 1.1F)) g.DrawPath(p, e);
        };
        d["home"] = d["dashboard"];

        d["tree"] = (g, p) =>
        {
            g.DrawLine(p, 3.2F, 4.2F, 3.2F, 11.8F);
            g.DrawLine(p, 3.2F, 4.2F, 5.4F, 4.2F);
            g.DrawLine(p, 3.2F, 8.0F, 5.4F, 8.0F);
            g.DrawLine(p, 3.2F, 11.8F, 5.4F, 11.8F);
            using (var a = RoundRect(5.6F, 2.9F, 7.6F, 2.6F, 0.8F)) g.DrawPath(p, a);
            using (var b = RoundRect(5.6F, 6.7F, 5.8F, 2.6F, 0.8F)) g.DrawPath(p, b);
            using (var c = RoundRect(5.6F, 10.5F, 6.8F, 2.6F, 0.8F)) g.DrawPath(p, c);
        };

        d["grid"] = (g, p) =>
        {
            using var outer = RoundRect(2.4F, 3F, 11.2F, 10F, 1.5F);
            g.DrawPath(p, outer);
            g.DrawLine(p, 2.4F, 6.4F, 13.6F, 6.4F);
            g.DrawLine(p, 6.6F, 6.4F, 6.6F, 13F);
        };
        d["table"] = d["grid"];

        d["image"] = (g, p) =>
        {
            using var outer = RoundRect(2.4F, 3.2F, 11.2F, 9.6F, 1.6F);
            g.DrawPath(p, outer);
            g.DrawEllipse(p, 4.8F, 5.0F, 2.2F, 2.2F);
            g.DrawLines(p, [new Pointd(3.4, 11.6), new Pointd(6.4, 8.6), new Pointd(8.4, 10.2), new Pointd(10.2, 8.8), new Pointd(12.8, 11.4)]);
        };

        d["chip"] = (g, p) =>
        {
            using var outer = RoundRect(4.2F, 4.2F, 7.6F, 7.6F, 1.4F);
            g.DrawPath(p, outer);
            g.DrawRectangle(p, 6.5F, 6.5F, 3F, 3F);
            foreach (float t in new[] { 5.6F, 8F, 10.4F })
            {
                g.DrawLine(p, 4.2F, t, 2.4F, t);
                g.DrawLine(p, 11.8F, t, 13.6F, t);
                g.DrawLine(p, t, 4.2F, t, 2.4F);
                g.DrawLine(p, t, 11.8F, t, 13.6F);
            }
        };

        d["layers"] = (g, p) =>
        {
            g.DrawPolygon(p, [new Pointd(8, 2.4), new Pointd(13.4, 5.4), new Pointd(8, 8.4), new Pointd(2.6, 5.4)]);
            g.DrawLines(p, [new Pointd(2.6, 8.4), new Pointd(8, 11.4), new Pointd(13.4, 8.4)]);
            g.DrawLines(p, [new Pointd(2.6, 11.0), new Pointd(8, 13.8), new Pointd(13.4, 11.0)]);
        };

        d["wrench"] = (g, p) =>
        {
            g.DrawLine(p, 3.2F, 12.8F, 9.0F, 7.0F);
            g.DrawPolygon(p, [new Pointd(8.4, 6.2), new Pointd(9.6, 3.4), new Pointd(12.8, 2.8), new Pointd(13.2, 6.0), new Pointd(10.4, 7.2)]);
        };
        d["hammer"] = d["wrench"];

        d["sun"] = (g, p) =>
        {
            g.DrawEllipse(p, 5.4F, 5.4F, 5.2F, 5.2F);
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4;
                float cx = 8, cy = 8;
                float x1 = cx + (float)Math.Cos(a) * 4.9F, y1 = cy + (float)Math.Sin(a) * 4.9F;
                float x2 = cx + (float)Math.Cos(a) * 6.3F, y2 = cy + (float)Math.Sin(a) * 6.3F;
                g.DrawLine(p, x1, y1, x2, y2);
            }
        };

        d["moon"] = (g, p) =>
        {
            g.DrawBezier(p, 10.8F, 2.6F, 5.6F, 3.4F, 4.2F, 9.8F, 10.2F, 12.9F);
            g.DrawBezier(p, 10.2F, 12.9F, 7.0F, 11.6F, 6.4F, 6.8F, 10.8F, 2.6F);
        };

        d["chevron-right"] = (g, p) => g.DrawLines(p, [new Pointd(6.0, 3.6), new Pointd(10.4, 8.0), new Pointd(6.0, 12.4)]);
        d["chevron-down"] = (g, p) => g.DrawLines(p, [new Pointd(3.6, 6.0), new Pointd(8.0, 10.4), new Pointd(12.4, 6.0)]);
        d["arrow-right"] = (g, p) =>
        {
            g.DrawLine(p, 3F, 8F, 13F, 8F);
            g.DrawLines(p, [new Pointd(9.2, 4.2), new Pointd(13, 8), new Pointd(9.2, 11.8)]);
        };

        d["play"] = (g, p) => g.DrawPolygon(p, [new Pointd(5.0, 3.2), new Pointd(12.6, 8.0), new Pointd(5.0, 12.8)]);

        d["clock"] = (g, p) =>
        {
            g.DrawEllipse(p, 2.6F, 2.6F, 10.8F, 10.8F);
            g.DrawLines(p, [new Pointd(8, 4.8), new Pointd(8, 8.2), new Pointd(10.8, 9.8)]);
        };
        d["history"] = d["clock"];

        d["info"] = (g, p) =>
        {
            g.DrawEllipse(p, 2.6F, 2.6F, 10.8F, 10.8F);
            g.DrawLine(p, 8F, 7.4F, 8F, 11.2F);
            g.DrawLine(p, 8F, 4.9F, 8F, 5.1F);
        };

        d["check"] = (g, p) => g.DrawLines(p, [new Pointd(3.0, 8.4), new Pointd(6.5, 11.8), new Pointd(13.0, 4.4)]);
        d["x"] = (g, p) =>
        {
            g.DrawLine(p, 4.2F, 4.2F, 11.8F, 11.8F);
            g.DrawLine(p, 11.8F, 4.2F, 4.2F, 11.8F);
        };
        d["close"] = d["x"];

        d["plus"] = (g, p) =>
        {
            g.DrawLine(p, 8F, 3.2F, 8F, 12.8F);
            g.DrawLine(p, 3.2F, 8F, 12.8F, 8F);
        };
        d["minus"] = (g, p) => g.DrawLine(p, 3.2F, 8F, 12.8F, 8F);

        d["lock"] = (g, p) =>
        {
            using var body = RoundRect(3.4F, 7.4F, 9.2F, 6F, 1.4F);
            g.DrawPath(p, body);
            g.DrawArc(p, 5.0F, 2.6F, 6.0F, 6.4F, 180, 180);
            g.DrawLine(p, 5.0F, 5.8F, 5.0F, 7.4F);
            g.DrawLine(p, 11.0F, 5.8F, 11.0F, 7.4F);
        };
        d["unlock"] = d["lock"];

        d["warning"] = (g, p) =>
        {
            g.DrawPolygon(p, [new Pointd(8, 2.8), new Pointd(13.8, 13.0), new Pointd(2.2, 13.0)]);
            g.DrawLine(p, 8F, 6.4F, 8F, 9.8F);
            g.DrawLine(p, 8F, 11.4F, 8F, 11.6F);
        };

        d["filter"] = (g, p) =>
        {
            g.DrawPolygon(p, [new Pointd(3.0, 4.2), new Pointd(13.0, 4.2), new Pointd(9.4, 8.4), new Pointd(9.4, 12.8), new Pointd(6.6, 11.6), new Pointd(6.6, 8.4)]);
        };

        d["external"] = (g, p) =>
        {
            g.DrawLines(p, [new Pointd(6.2, 3.2), new Pointd(12.8, 3.2), new Pointd(12.8, 9.8)]);
            g.DrawLine(p, 12.8F, 3.2F, 6.6F, 9.4F);
            g.DrawLines(p, [new Pointd(9.4, 3.2), new Pointd(3.2, 3.2), new Pointd(3.2, 12.8), new Pointd(12.8, 12.8), new Pointd(12.8, 6.6)]);
        };

        d["edit"] = (g, p) =>
        {
            g.DrawPolygon(p, [new Pointd(3.2, 12.8), new Pointd(3.8, 9.8), new Pointd(10.4, 3.2), new Pointd(12.8, 5.6), new Pointd(6.2, 12.2)]);
            g.DrawLine(p, 9.2F, 4.4F, 11.6F, 6.8F);
        };

        return d;
    }

    /// <summary>True when a glyph with this name exists (case-insensitive).</summary>
    public static bool Has(string? name) => !string.IsNullOrWhiteSpace(name) && Glyphs.ContainsKey(name);

    /// <summary>All glyph names accepted by <see cref="Paint"/>.</summary>
    public static IEnumerable<string> Names => Glyphs.Keys;

    /// <summary>
    /// Draws the named glyph centred inside <paramref name="bounds"/> in <paramref name="color"/>.
    /// Vector-drawn at the target size (crisp at any DPI / size); unknown names are ignored.
    /// <paramref name="strokeWidth"/> is the desired stroke in device pixels; 0 = scale with the icon (1.5/16). 
    /// </summary>
    public static void Paint(Graphics g, string? name, Rectangle bounds, Color color, float strokeWidth = 0f)
    {
        if (string.IsNullOrWhiteSpace(name) || !Glyphs.TryGetValue(name, out var body)) return;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        float scale = Math.Min(bounds.Width, bounds.Height) / Design;
        if (scale <= 0f) return;

        var state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TranslateTransform(bounds.X + (bounds.Width - Design * scale) / 2f, bounds.Y + (bounds.Height - Design * scale) / 2f);
            g.ScaleTransform(scale, scale);
            float sw = strokeWidth > 0f ? strokeWidth / scale : SW;
            using var p = new Pen(color, sw)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            body(g, p);
        }
        finally
        {
            g.Restore(state);
        }
    }

    /// <summary>Alias of <see cref="Paint"/> for callers that prefer the longer name.</summary>
    public static void PaintIcon(Graphics g, string? name, Rectangle bounds, Color color, float strokeWidth = 0f)
        => Paint(g, name, bounds, color, strokeWidth);

    /// <summary>Renders a glyph to a transparent bitmap of <paramref name="size"/>×<paramref name="size"/>.</summary>
    public static Bitmap Render(string name, int size, Color color)
    {
        int s = Math.Max(4, size);
        var bmp = new Bitmap(s, s);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        Paint(g, name, new Rectangle(0, 0, s, s), color);
        return bmp;
    }

    // ---------- Legacy bitmap fields (un-migrated views still reference these) ----------

    public static readonly Bitmap OpenRom = Render("open-rom", 16, LegacyInk);
    public static readonly Bitmap Unwrap = Render("unwrap", 16, LegacyInk);
    public static readonly Bitmap SaveRom = Render("save-rom", 16, LegacyInk);
    public static readonly Bitmap Terminal = Render("terminal", 16, LegacyInk);
    public static readonly Bitmap Doc = Render("doc", 16, LegacyInk);
    public static readonly Bitmap Undo = Render("undo", 16, LegacyInk);
    public static readonly Bitmap Search = Render("search", 16, LegacyInk);
    public static readonly Bitmap Shield = Render("shield", 16, LegacyInk);
    public static readonly Bitmap Back = Render("back", 16, LegacyInk);
    public static readonly Bitmap Forward = Render("forward", 16, LegacyInk);
    public static readonly Bitmap Eye = Render("eye", 16, LegacyInk);
    public static readonly Bitmap Extract = Render("extract", 16, LegacyInk);
    public static readonly Bitmap Replace = Render("replace", 16, LegacyInk);
    public static readonly Bitmap Insert = Render("insert", 16, LegacyInk);
    public static readonly Bitmap Delete = Render("delete", 16, LegacyInk);
    public static readonly Bitmap Customize = Render("sliders", 16, LegacyInk);
    public static readonly Bitmap Microcode = Render("microcode", 16, LegacyInk);
    public static readonly Bitmap Bolt = Render("bolt", 16, LegacyInk);
    public static readonly Bitmap Copy = Render("copy", 16, LegacyInk);

    private readonly struct Pointd
    {
        public readonly float X, Y;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Pointd(double x, double y) { X = (float)x; Y = (float)y; }

        public static implicit operator PointF(Pointd d) => new(d.X, d.Y);
        public static implicit operator Point(Pointd d) => new((int)d.X, (int)d.Y);
    }
}
