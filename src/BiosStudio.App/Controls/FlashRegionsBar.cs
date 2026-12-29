using System.Drawing.Drawing2D;
using BiosStudio.App.Theme;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.App.Controls;

/// <summary>
/// Proportional colour-coded SPI / ROM Flash Regions visualization bar supporting
/// Intel IFD (Descriptor/BIOS/ME/GbE/PDR/EC), AMD EFS/$PSP/$BHD, and Legacy BootBlock + Holes.
/// v2 styling: 8px rounded segments with 2px gaps, labels only when a segment is wide enough, and a
/// dot + name + size legend below. Public API kept: <see cref="SetRegions"/>, <see cref="ColorForRegion"/>,
/// <see cref="RegionSelected"/> (the dashboard view instantiates this control).
/// </summary>
public sealed class FlashRegionsBar : Control
{
    private const int BarH = 8;
    private const int Gap = 2;

    private IReadOnlyList<FlashRegion> _regions = Array.Empty<FlashRegion>();
    private int _totalSize;
    private readonly List<(RectangleF Rect, FlashRegion Region)> _segments = new();
    private FlashRegion? _hovered;
    private FlashRegion? _selected;

    public event Action<FlashRegion?>? RegionSelected;

    public FlashRegionsBar()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Height = 76;
        Cursor = Cursors.Hand;
        TabStop = false;
        AccessibleRole = AccessibleRole.Graphic;
    }

    public void SetRegions(IReadOnlyList<FlashRegion> regions, int totalImageSize)
    {
        _regions = regions ?? Array.Empty<FlashRegion>();
        _totalSize = Math.Max(1, totalImageSize);
        _hovered = null;
        _selected = null;
        RebuildSegments();
        Invalidate();
    }

    public static Color ColorForRegion(FlashRegionKind kind) => kind switch
    {
        FlashRegionKind.FlashDescriptor    => Color.FromArgb(148, 130, 238), // violet
        FlashRegionKind.Bios               => Color.FromArgb(79, 195, 247),  // cyan
        FlashRegionKind.IntelMe            => Color.FromArgb(255, 167, 89),  // orange
        FlashRegionKind.Gbe                => Color.FromArgb(105, 219, 124), // green
        FlashRegionKind.PlatformData       => Color.FromArgb(196, 154, 108), // warm tan
        FlashRegionKind.EmbeddedController => Color.FromArgb(236, 120, 180), // rose
        FlashRegionKind.AmdEfs             => Color.FromArgb(148, 130, 238), // violet
        FlashRegionKind.AmdPspDirectory    => Color.FromArgb(255, 138, 128), // coral
        FlashRegionKind.AmdBiosDirectory   => Color.FromArgb(79, 195, 247),  // cyan
        FlashRegionKind.BootBlock          => Color.FromArgb(255, 107, 107), // crimson
        FlashRegionKind.Microcode          => Color.FromArgb(255, 212, 96),  // gold
        FlashRegionKind.Nvram              => Color.FromArgb(102, 217, 232), // teal
        FlashRegionKind.RomHole            => Color.FromArgb(170, 140, 220), // lavender
        _                                  => Color.FromArgb(125, 132, 146),  // slate
    };

    private static string ShortName(FlashRegion reg) =>
        reg.Name.Replace(" Region", "").Replace(" (IFD)", "");

    private static string ShortSize(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.##} MB";
        if (bytes >= 1024 * 1024 / 10) return $"{bytes / 1024.0:0} KB";
        return $"{bytes:N0} B";
    }

    private int PadX => UiScale.Px(this, 2);
    private int TrackY => UiScale.Px(this, 8);
    private int TrackH => UiScale.Px(this, BarH);
    private int LabelRowH => UiScale.Px(this, 18);
    private int ChipRowH => UiScale.Px(this, 18);

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        RebuildSegments();
    }

    private void RebuildSegments()
    {
        _segments.Clear();
        int barX = PadX, barY = TrackY, barW = Math.Max(40, Width - PadX * 2), barH = TrackH;
        if (_regions.Count == 0) return;

        var ordered = _regions.Where(r => r.Length > 0).OrderBy(r => r.Offset).ToList();
        if (ordered.Count == 0) return;

        // Proportional widths with a small visual minimum so tiny 4KB IFD/EFS regions remain clickable.
        float minW = UiScale.Px(this, 14);
        var weights = ordered.Select(r => Math.Max(minW, (float)r.Length / _totalSize * barW)).ToArray();
        float sumW = weights.Sum();
        float scale = sumW > barW ? barW / sumW : 1f;

        int gap = UiScale.Px(this, Gap);
        float x = barX;
        for (int i = 0; i < ordered.Count; i++)
        {
            float w = Math.Max(gap + 3f, weights[i] * scale);
            if (i == ordered.Count - 1 && x + w > barX + barW)
                w = Math.Max(gap + 3f, barX + barW - x);
            float rw = Math.Max(3f, w - gap);
            _segments.Add((new RectangleF(x, barY, rw, barH), ordered[i]));
            x += w;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int padX = PadX;
        int barY = TrackY, barH = TrackH;
        var track = new Rectangle(padX, barY, Math.Max(40, Width - padX * 2), barH);
        int radius = Math.Max(2, barH / 2);
        using (var tp = Ui.RoundedPath(track, radius))
        using (var tb = new SolidBrush(Ui.Input))
        using (var tpen = new Pen(Ui.Hair))
        {
            g.FillPath(tb, tp);
            g.DrawPath(tpen, tp);
        }

        int labelRowY = track.Bottom + UiScale.Px(this, 3);
        int legendY = labelRowY + LabelRowH + UiScale.Px(this, 2);

        if (_segments.Count == 0)
        {
            TextRenderer.DrawText(g, "Flat / unpartitioned flash image (no Intel IFD, AMD EFS or discrete BootBlock boundaries)",
                Ui.SmallFont, new Rectangle(padX, labelRowY, Math.Max(40, Width - padX * 2), Math.Max(18, Height - labelRowY - 2)), Ui.Dim,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            return;
        }

        int segRadius = Math.Max(2, barH / 2);
        foreach (var (rect, reg) in _segments)
        {
            Color baseCol = ColorForRegion(reg.Kind);
            bool isHov = ReferenceEquals(reg, _hovered);
            bool isSel = ReferenceEquals(reg, _selected);
            Color fill = isSel ? baseCol : isHov ? ControlPaint.Light(baseCol, 0.18f) : Color.FromArgb(215, baseCol);

            var rInt = Rectangle.Round(rect);
            if (rInt.Width < 2) continue;

            using var path = Ui.RoundedPath(rInt, segRadius);
            using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            if (isSel || isHov)
            {
                using var p = new Pen(Ui.TextHi, isSel ? 1.5f : 1f);
                g.DrawPath(p, path);
            }
        }

        // Segment labels below the bar, only where the segment is wide enough to carry one.
        g.SmoothingMode = SmoothingMode.Default;
        int minLabelW = UiScale.Px(this, 58);
        foreach (var (rect, reg) in _segments)
        {
            var rInt = Rectangle.Round(rect);
            if (rInt.Width < minLabelW) continue;
            string label = ShortName(reg);
            var lr = new Rectangle(rInt.X + 1, labelRowY, rInt.Width - 2, LabelRowH);
            if (lr.Right > Width - padX) lr.Width = Math.Max(10, Width - padX - lr.X);
            bool hot = ReferenceEquals(reg, _hovered) || ReferenceEquals(reg, _selected);
            TextRenderer.DrawText(g, label, Ui.SmallFont, lr, hot ? Ui.Text : Ui.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }

        // Legend chips: dot + kind name + total size, wrapped across rows.
        var totals = new Dictionary<FlashRegionKind, long>();
        var order = new List<FlashRegionKind>();
        foreach (var r in _regions)
        {
            if (!totals.ContainsKey(r.Kind)) { totals[r.Kind] = 0; order.Add(r.Kind); }
            totals[r.Kind] += Math.Max(0, r.Length);
        }

        int lx = padX, ly = legendY;
        int dot = UiScale.Px(this, 8);
        int chipGap = UiScale.Px(this, 16);
        int maxX = Width - padX;
        foreach (var kind in order)
        {
            string label = $"{kind}  {ShortSize(totals[kind])}";
            var textW = TextRenderer.MeasureText(g, label, Ui.SmallFont, new Size(4000, ChipRowH), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
            int chipW = dot + UiScale.Px(this, 5) + textW;
            if (lx > padX && lx + chipW > maxX)
            {
                lx = padX;
                ly += ChipRowH + UiScale.Px(this, 2);
            }
            if (ly + ChipRowH > Height - 1) break;

            Color c = ColorForRegion(kind);
            using (var b = new SolidBrush(c))
                g.FillEllipse(b, lx, ly + (ChipRowH - dot) / 2f, dot, dot);
            int tx = lx + dot + UiScale.Px(this, 5);
            TextRenderer.DrawText(g, label, Ui.SmallFont, new Rectangle(tx, ly, Math.Max(10, maxX - tx), ChipRowH), Ui.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            lx += chipW + chipGap;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        FlashRegion? hit = null;
        foreach (var (rect, reg) in _segments)
        {
            if (rect.Contains(e.Location)) { hit = reg; break; }
        }
        if (!ReferenceEquals(hit, _hovered))
        {
            _hovered = hit;
            Invalidate();
            if (hit != null)
            {
                string ro = hit.IsReadOnly ? " [Read-Only]" : "";
                string tipText = $"{hit.Name}{ro}\nOffset: 0x{hit.Offset:X8} .. 0x{hit.EndOffset:X8}  ({hit.Length:N0} B)";
                if (!string.IsNullOrEmpty(hit.Notes)) tipText += "\n" + hit.Notes;
                UiTip.Set(this, tipText);
            }
            else
            {
                UiTip.Set(this, "");
            }
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hovered != null) { _hovered = null; Invalidate(); }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        foreach (var (rect, reg) in _segments)
        {
            if (rect.Contains(e.Location))
            {
                _selected = reg;
                Invalidate();
                RegionSelected?.Invoke(reg);
                return;
            }
        }
    }
}
