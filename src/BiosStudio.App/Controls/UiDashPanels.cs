using System.Drawing.Drawing2D;
using BiosStudio.App.Theme;

namespace BiosStudio.App.Controls;

/// <summary>
/// Measure helpers shared by the v2 Dashboard and Patch Studio layouts. The v2 pages are built from
/// custom vertical stacks whose heights depend on the available width (wrapping text, wrapping chip rows,
/// wrapping button rows), so every card exposes a deterministic "height for width" function instead of
/// relying on WinForms AutoSize heuristics.
/// </summary>
public static class UiDashLayout
{
    /// <summary>16pt bold face used for overview file names and recipe titles.</summary>
    public static readonly Font Title16Font = new(Ui.UIFont.FontFamily, 16F, FontStyle.Bold);

    /// <summary>Header height of a <see cref="UiCard"/> (mirrors UiCard.HeaderHeight).</summary>
    public static int CardHeaderHeight(UiCard card)
    {
        int h = 0;
        if (!string.IsNullOrEmpty(card.Title))
            h += TextRenderer.MeasureText(card.Title, Ui.CardTitleFont).Height;
        if (!string.IsNullOrEmpty(card.Subtitle))
            h += TextRenderer.MeasureText(card.Subtitle, Ui.SmallFont).Height + (h > 0 ? 2 : 0);
        if (card.HeaderRight != null) h = Math.Max(h, card.HeaderRight.Height);
        if (h > 0) h += 12;
        return h;
    }

    public static int CardInnerWidth(UiCard card, int width)
        => Math.Max(40, width - card.Padding.Left - card.Padding.Right);

    public static int CardHeight(UiCard card, int bodyHeight)
        => card.Padding.Top + CardHeaderHeight(card) + Math.Max(0, bodyHeight) + card.Padding.Bottom;

    /// <summary>
    /// Measures a wrapping label for a given width and stores that width in <see cref="Control.MaximumSize"/>
    /// so the painted wrap matches the measured height. Uses TextRenderer directly so the result never depends
    /// on a previous (possibly narrower) AutoSize pass — labels measured narrow then wide must shrink again.
    /// </summary>
    public static int MeasureWrapped(Label label, int width)
    {
        if (string.IsNullOrEmpty(label.Text)) return 0;
        int w = Math.Max(20, width);
        var max = new Size(w, 0);
        if (label.MaximumSize != max) label.MaximumSize = max;
        var sz = TextRenderer.MeasureText(label.Text, label.Font, new Size(w, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        return Math.Max(label.Font.Height, sz.Height + 2);
    }

    /// <summary>Height of a wrapping <see cref="FlowLayoutPanel"/> for a given width (manual row wrap).</summary>
    public static int FlowHeight(FlowLayoutPanel flow, int width, bool wrap = true)
    {
        int avail = Math.Max(20, width - flow.Padding.Left - flow.Padding.Right);
        int x = 0, y = 0, rowH = 0;
        foreach (Control c in flow.Controls)
        {
            if (!c.Visible) continue;
            int cw = c is Label l && l.AutoSize ? l.PreferredSize.Width : c.Width;
            int ch = c is Label l2 && l2.AutoSize ? l2.PreferredSize.Height : c.Height;
            int mw = c.Margin.Left + c.Margin.Right;
            int mh = c.Margin.Top + c.Margin.Bottom;
            if (wrap && x > 0 && x + mw + cw > avail)
            {
                y += rowH;
                x = 0;
                rowH = 0;
            }
            x += mw + cw;
            rowH = Math.Max(rowH, ch + mh);
        }
        if (x > 0) y += rowH;
        return Math.Max(1, y + flow.Padding.Top + flow.Padding.Bottom);
    }

    /// <summary>Creates a wrapping label with no mnemonic processing.</summary>
    public static Label WrapLabel(string text, Font font, Color fore, Color back)
        => new()
        {
            Text = text ?? "",
            Font = font,
            ForeColor = fore,
            BackColor = back,
            AutoSize = true,
            UseMnemonic = false,
        };
}

/// <summary>
/// Vertical stack of full-width children whose height is computed from the available width.
/// Height is managed by the panel itself (do not dock it Fill); add it to a card's Content with Dock=Top
/// or use it directly as the content of a <see cref="UiScrollPanel"/>.
/// </summary>
public sealed class UiDashStackPanel : Panel
{
    private readonly List<(Control Child, Func<int, int>? Measure)> _items = new();
    private bool _inLayout;
    private bool _needsReflow;
    private int _spacing = 10;

    public int Spacing
    {
        get => _spacing;
        set { if (_spacing == value) return; _spacing = value; Relayout(); }
    }

    public int ItemCount => _items.Count;

    public UiDashStackPanel()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Ui.Bg;
    }

    /// <summary>Adds a child with an optional width -> height measure function.</summary>
    public void Add(Control child, Func<int, int>? measure = null)
    {
        _items.Add((child, measure));
        Controls.Add(child);
    }

    public void AddFixed(Control child, int height) => Add(child, _ => height);

    /// <summary>Removes and disposes every child (used when a card body is rebuilt).</summary>
    public void ClearItems()
    {
        var old = _items.Select(i => i.Child).ToList();
        _items.Clear();
        Controls.Clear();
        foreach (var c in old)
        {
            try { c.Dispose(); } catch { /* teardown */ }
        }
        Relayout();
    }

    private static int MeasureDefault(Control child, int width)
    {
        if (child is UiDashStackPanel s) return s.MeasureHeight(width);
        if (child is UiDashFlexRow f) return f.MeasureHeightForWidth(width);
        if (child is UiDashGridPanel g) return g.MeasureHeightForWidth(width);
        if (child is Label l && l.AutoSize) return UiDashLayout.MeasureWrapped(l, width);
        var ps = child.GetPreferredSize(new Size(width, 0));
        int h = ps.Height > 0 ? ps.Height : child.Height;
        return h;
    }

    private static int MeasureChild(Control child, Func<int, int>? measure, int width)
    {
        if (!child.Visible) return 0;
        int h = measure != null ? measure(width) : MeasureDefault(child, width);
        return Math.Max(0, h);
    }

    /// <summary>Total height this stack needs at the supplied outer width.</summary>
    public int MeasureHeight(int width)
    {
        int inner = Math.Max(20, width - Padding.Left - Padding.Right);
        int y = 0;
        bool first = true;
        foreach (var (child, measure) in _items)
        {
            int h = MeasureChild(child, measure, inner);
            if (h <= 0) continue;
            if (!first) y += _spacing;
            y += h;
            first = false;
        }
        return Math.Max(1, y + Padding.Top + Padding.Bottom);
    }

    public void Relayout() => PerformLayout();

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_inLayout) return;
        int width = ClientSize.Width;
        _inLayout = true;
        try
        {
            if (width <= 0) return;
            int inner = Math.Max(20, width - Padding.Left - Padding.Right);
            int y = Padding.Top;
            bool first = true;
            foreach (var (child, measure) in _items)
            {
                int h = MeasureChild(child, measure, inner);
                if (h <= 0)
                {
                    if (child.Visible) child.SetBounds(Padding.Left, y, inner, 0);
                    continue;
                }
                if (!first) y += _spacing;
                child.SetBounds(Padding.Left, y, inner, h);
                y += h;
                first = false;
            }
            int total = Math.Max(1, y + Padding.Bottom);
            if (Height != total && Dock != DockStyle.Fill)
                Height = total;
            // Setting Height here can trigger the owning scroll panel's layout re-entrantly, which narrows this
            // panel (vertical scrollbar appears) while we are still placing children with the old width. Reflow
            // once more with the settled width instead of leaving the children clipped at the right edge.
            if (ClientSize.Width != width) _needsReflow = true;
        }
        finally
        {
            _inLayout = false;
        }
        if (_needsReflow) ScheduleReflow();
    }

    /// <summary>
    /// A width change that lands while this panel is mid-layout (the owning scroll panel narrows it when the
    /// vertical scrollbar appears) cannot re-enter <see cref="OnLayout"/> immediately; reflow on the next message
    /// loop turn so children (cards, tables) take the settled width instead of being clipped at the right edge.
    /// </summary>
    private void ScheduleReflow()
    {
        if (IsDisposed || Disposing) return;
        if (!IsHandleCreated) return; // OnHandleCreated will call again
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || Disposing) return;
                _needsReflow = false;
                PerformLayout();
            }));
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_needsReflow) ScheduleReflow();
    }
}

/// <summary>
/// Single-row layout: an optional wrapping/filling left control and a row of auto-width right-aligned controls
/// (buttons, chips, counts). Height is the taller of the two sides.
/// </summary>
public sealed class UiDashFlexRow : Panel
{
    private readonly List<Control> _right = new();
    private Func<int, int>? _leftMeasure;
    private bool _inLayout;
    private int _gap = 12;

    public Control? LeftControl { get; private set; }
    public int Gap { get => _gap; set { if (_gap == value) return; _gap = value; Relayout(); } }
    public bool CenterRightVertically { get; set; } = true;

    public UiDashFlexRow()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Ui.Card;
    }

    public void SetLeft(Control child, Func<int, int>? measure = null)
    {
        LeftControl = child;
        _leftMeasure = measure;
        Controls.Add(child);
    }

    public void AddRight(Control child)
    {
        _right.Add(child);
        Controls.Add(child);
    }

    public void ClearRight()
    {
        foreach (var c in _right)
        {
            Controls.Remove(c);
            c.Dispose();
        }
        _right.Clear();
    }

    private int RightWidth()
    {
        int w = 0, n = 0;
        foreach (var c in _right)
        {
            if (!c.Visible) continue;
            if (n > 0) w += _gap;
            w += c.Width;
            n++;
        }
        return w;
    }

    private static int MeasureLeft(Control c, Func<int, int>? measure, int width)
    {
        if (measure != null) return Math.Max(0, measure(width));
        if (c is UiDashStackPanel s) return s.MeasureHeight(width);
        if (c is Label l && l.AutoSize) return UiDashLayout.MeasureWrapped(l, width);
        var ps = c.GetPreferredSize(new Size(width, 0));
        return ps.Height > 0 ? ps.Height : c.Height;
    }

    public int MeasureHeightForWidth(int width)
    {
        int rw = RightWidth();
        int lh = 0;
        if (LeftControl != null && LeftControl.Visible)
        {
            int lw = Math.Max(40, width - rw - (rw > 0 ? _gap : 0));
            lh = MeasureLeft(LeftControl, _leftMeasure, lw);
        }
        int rh = 0;
        foreach (var c in _right)
            if (c.Visible) rh = Math.Max(rh, c.Height);
        return Math.Max(1, Math.Max(lh, rh));
    }

    public void Relayout() => PerformLayout();

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_inLayout) return;
        _inLayout = true;
        try
        {
            int width = ClientSize.Width;
            if (width <= 0) return;
            int rw = RightWidth();
            int rx = Math.Max(0, width - rw);
            foreach (var c in _right)
            {
                if (!c.Visible) continue;
                int y = CenterRightVertically ? Math.Max(0, (Height - c.Height) / 2) : 0;
                c.SetBounds(rx, y, c.Width, c.Height);
                rx += c.Width + _gap;
            }
            if (LeftControl != null && LeftControl.Visible)
            {
                int lw = Math.Max(40, width - rw - (rw > 0 ? _gap : 0));
                int lh = MeasureLeft(LeftControl, _leftMeasure, lw);
                if (lh <= 0) lh = Height;
                LeftControl.SetBounds(0, 0, lw, lh);
            }
        }
        finally
        {
            _inLayout = false;
        }
    }
}

/// <summary>
/// Responsive grid: a fixed number of columns when wide enough, falling back to fewer columns (or a single
/// stacked column) below a width threshold. Children are top-aligned in their cell with their own measured height.
/// </summary>
public sealed class UiDashGridPanel : Panel
{
    private readonly List<(Control Child, Func<int, int>? Measure)> _items = new();
    private bool _inLayout;
    private int _columns = 3;
    private int _narrowColumns = 3;
    private int _narrowBelowWidth = 0;
    private int _gap = 12;

    public UiDashGridPanel()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Ui.Bg;
    }

    public void Configure(int columns, int narrowColumns, int narrowBelowWidth, int gap)
    {
        _columns = Math.Max(1, columns);
        _narrowColumns = Math.Max(1, narrowColumns);
        _narrowBelowWidth = Math.Max(0, narrowBelowWidth);
        _gap = Math.Max(0, gap);
        Relayout();
    }

    public void Add(Control child, Func<int, int>? measure = null)
    {
        _items.Add((child, measure));
        Controls.Add(child);
    }

    public void ClearItems()
    {
        var old = _items.Select(i => i.Child).ToList();
        _items.Clear();
        Controls.Clear();
        foreach (var c in old)
        {
            try { c.Dispose(); } catch { /* teardown */ }
        }
        Relayout();
    }

    public int ItemCount => _items.Count;

    private int ColumnsFor(int width) => width < _narrowBelowWidth ? _narrowColumns : _columns;

    private static int MeasureItem(Control child, Func<int, int>? measure, int width)
    {
        if (!child.Visible) return 0;
        if (measure != null) return Math.Max(0, measure(width));
        if (child is Label l && l.AutoSize) return UiDashLayout.MeasureWrapped(l, width);
        int h = child.Height;
        if (h <= 0) h = child.GetPreferredSize(new Size(width, 0)).Height;
        return Math.Max(0, h);
    }

    public int MeasureHeightForWidth(int width)
    {
        if (_items.Count == 0) return 1;
        int cols = Math.Max(1, ColumnsFor(width));
        int colW = Math.Max(40, (width - _gap * (cols - 1)) / cols);
        int total = 0;
        int rowIndex = 0;
        for (int start = 0; start < _items.Count; start += cols)
        {
            int rowH = 0;
            for (int i = start; i < Math.Min(start + cols, _items.Count); i++)
                rowH = Math.Max(rowH, MeasureItem(_items[i].Child, _items[i].Measure, colW));
            if (rowIndex > 0) total += _gap;
            total += rowH;
            rowIndex++;
        }
        return Math.Max(1, total);
    }

    public void Relayout() => PerformLayout();

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_inLayout) return;
        _inLayout = true;
        try
        {
            int width = ClientSize.Width;
            if (width <= 0 || _items.Count == 0) return;
            int cols = Math.Max(1, ColumnsFor(width));
            int colW = Math.Max(40, (width - _gap * (cols - 1)) / cols);
            int y = 0;
            for (int start = 0; start < _items.Count; start += cols)
            {
                int rowH = 0;
                for (int i = start; i < Math.Min(start + cols, _items.Count); i++)
                {
                    var (child, measure) = _items[i];
                    if (!child.Visible) continue;
                    int h = MeasureItem(child, measure, colW);
                    int col = i - start;
                    child.SetBounds(col * (colW + _gap), y, colW, Math.Max(1, h));
                    rowH = Math.Max(rowH, h);
                }
                y += rowH + _gap;
            }
        }
        finally
        {
            _inLayout = false;
        }
    }
}

/// <summary>Rounded banner surface (info / warning / guard callouts) that keeps its own fill and optional border.</summary>
public sealed class UiDashBanner : Panel
{
    public Color BorderColor { get; set; } = Color.Empty;
    public int Radius { get; set; } = 8;

    public UiDashBanner()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Ui.InfoBg;
        Padding = new Padding(12, 8, 12, 8);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        int rad = Math.Min(Radius, Math.Max(1, Math.Min(r.Width, r.Height) / 2));
        using var path = Ui.RoundedPath(r, rad);
        using (var b = new SolidBrush(BackColor)) g.FillPath(b, path);
        if (BorderColor.A != 0)
            using (var pen = new Pen(BorderColor)) g.DrawPath(pen, path);
    }
}

/// <summary>
/// One "suggested recipe" row: risk chip + title + one-line summary + right-aligned action button.
/// </summary>
public sealed class UiDashSuggestionRow : Panel
{
    private Control? _chip;
    private UiButton? _action;
    private Label? _title;
    private Label? _summary;

    public UiDashSuggestionRow()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Ui.Card;
        Height = 56;
    }

    public void Setup(UiChip chip, string title, string summary, UiButton action)
    {
        _chip = chip;
        _action = action;
        _title = new Label
        {
            Text = title,
            Font = Ui.NameFont,
            ForeColor = Ui.TextHi,
            BackColor = Ui.Card,
            AutoSize = false,
            AutoEllipsis = true,
            UseMnemonic = false,
            TextAlign = ContentAlignment.MiddleLeft,
        };
        _summary = new Label
        {
            Text = summary,
            Font = Ui.SmallFont,
            ForeColor = Ui.Muted,
            BackColor = Ui.Card,
            AutoSize = false,
            AutoEllipsis = true,
            UseMnemonic = false,
            TextAlign = ContentAlignment.MiddleLeft,
        };
        Controls.Add(_chip);
        Controls.Add(_title);
        Controls.Add(_summary);
        Controls.Add(_action);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Ui.Hair);
        e.Graphics.DrawLine(pen, 0, Height - 1, Width, Height - 1);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_chip == null || _action == null || _title == null || _summary == null) return;
        int w = ClientSize.Width;
        if (w <= 0) return;
        _chip.SetBounds(0, Math.Max(0, (Height - _chip.Height) / 2), _chip.Width, _chip.Height);
        int right = _action.Width;
        _action.SetBounds(Math.Max(0, w - right), Math.Max(0, (Height - _action.Height) / 2), _action.Width, _action.Height);
        int x = _chip.Right + 10;
        int midW = Math.Max(40, _action.Left - 10 - x);
        int titleH = Ui.NameFont.Height + 4;
        int sumH = Ui.SmallFont.Height + 2;
        int total = titleH + sumH;
        int y = Math.Max(2, (Height - total) / 2);
        _title.SetBounds(x, y, midW, titleH);
        _summary.SetBounds(x, y + titleH - 1, midW, sumH);
    }
}
