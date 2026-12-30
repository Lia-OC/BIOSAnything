using System.Drawing.Drawing2D;

namespace BiosStudio.App.Theme;

/// <summary>DPI helpers: scale design pixels (96 dpi) by the control's current DeviceDpi.</summary>
public static class UiScale
{
    public static float F(Control c) => c.DeviceDpi <= 0 ? 1f : c.DeviceDpi / 96f;
    public static int Px(Control c, double v) => (int)Math.Round(v * (c.DeviceDpi <= 0 ? 1d : c.DeviceDpi / 96d));
}

/// <summary>
/// Tooltip helper for the custom controls and shell. ToolTips are owned per top-level form (and disposed with it)
/// so closing/replacing a shell window never leaves dead controls in a shared tooltip; controls that are not yet
/// parented to a form have their text applied as soon as they get a parent/handle.
/// </summary>
public static class UiTip
{
    private static readonly Dictionary<Form, ToolTip> ByForm = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, string> Pending = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, object> Subscribed = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, object> DisposeHooked = new();

    public static void Set(Control c, string? text)
    {
        if (c.IsDisposed || c.Disposing) return;
        string t = text ?? "";
        var form = c.FindForm();
        if (form != null)
        {
            Apply(form, c, t);
            return;
        }

        Pending.Remove(c);
        Pending.Add(c, t);
        Subscribed.GetValue(c, ctl =>
        {
            ctl.ParentChanged += (s, _) => Flush((Control)s!);
            ctl.HandleCreated += (s, _) => Flush((Control)s!);
            ctl.VisibleChanged += (s, _) => Flush((Control)s!);
            return new object();
        });
    }

    private static void Flush(Control c)
    {
        if (c.IsDisposed || c.Disposing) return;
        if (!Pending.TryGetValue(c, out var t)) return;
        var form = c.FindForm();
        if (form == null) return;
        Apply(form, c, t);
    }

    private static void Apply(Form form, Control c, string text)
    {
        if (c.IsDisposed || c.Disposing) return;
        try
        {
            if (!ByForm.TryGetValue(form, out var tip))
            {
                tip = new ToolTip { AutoPopDelay = 12000, InitialDelay = 450, ReshowDelay = 150, ShowAlways = true };
                ByForm[form] = tip;
                form.FormClosed += (_, _) =>
                {
                    try { tip.Dispose(); } catch { /* form teardown */ }
                    ByForm.Remove(form);
                };
            }
            tip.SetToolTip(c, text);
            HookDispose(c);
        }
        catch { /* no message loop yet / control torn down */ }
    }

    /// <summary>
    /// ToolTip.SetToolTip keeps a strong entry per control in its internal table and disposing a control does not
    /// remove it; the per-form ToolTip lives for the whole form lifetime, so every short-lived control that had a
    /// tooltip (recipe rows/headers, dashboard chips) would otherwise be retained until the form closes (QC F3).
    /// Detach the control from every live ToolTip once it is disposed.
    /// </summary>
    private static void HookDispose(Control c)
    {
        try
        {
            DisposeHooked.GetValue(c, ctl =>
            {
                ctl.Disposed += OnControlDisposed;
                return new object();
            });
        }
        catch { /* control torn down mid-registration */ }
    }

    private static void OnControlDisposed(object? sender, EventArgs e)
    {
        if (sender is not Control c) return;
        try
        {
            foreach (var tip in ByForm.Values.ToArray())
                tip.SetToolTip(c, null);
        }
        catch { /* tooltip/form already torn down */ }
    }
}

/// <summary>Shared paint helpers.</summary>
public static class UiPaint
{
    /// <summary>
    /// Resolves the effective opaque background behind a control: walks up transparent parents
    /// (e.g. a control inside a transparent FlowLayoutPanel or a UiCard) so custom OnPaint clears
    /// with a real colour instead of transparent/black.
    /// </summary>
    public static Color Backdrop(Control c)
    {
        for (Control? p = c.Parent; p != null; p = p.Parent)
            if (p.BackColor.A == 255) return p.BackColor;
        return Ui.Bg;
    }
}

public enum UiButtonVariant { Primary, Secondary, Ghost, Danger }
public enum UiChipKind { Neutral, Accent, Success, Warning, Danger, Info }

// =====================================================================================================
// UiButton — Primary / Secondary / Ghost / Danger, optional glyph, radius 6, focus ring, hover/press.
// =====================================================================================================
public sealed class UiButton : Button
{
    private bool _hover, _down;
    private UiButtonVariant _variant = UiButtonVariant.Secondary;
    private string? _glyph;
    private bool _small;
    private bool _autoFit;
    private string? _tipShown;

    public UiButtonVariant Variant
    {
        get => _variant;
        set
        {
            if (_variant == value) return;
            _variant = value;
            Invalidate();
        }
    }

    /// <summary>Optional glyph name from <see cref="UiIcons"/> (e.g. "folder", "save", "undo", "search").</summary>
    public string? Glyph
    {
        get => _glyph;
        set { if (_glyph == value) return; _glyph = value; if (_autoFit) FitWidth(); Invalidate(); }
    }

    /// <summary>28px compact button instead of the default 34px.</summary>
    public bool Small
    {
        get => _small;
        set
        {
            if (_small == value) return;
            _small = value;
            Height = UiScale.Px(this, value ? UiMetrics.ButtonSmallHeight : UiMetrics.ButtonHeight);
            if (_autoFit) FitWidth();
            Invalidate();
        }
    }

    /// <summary>When true the button sizes its own width to fit text + glyph (recomputed on text/font changes).</summary>
    public bool AutoFit
    {
        get => _autoFit;
        set { _autoFit = value; if (value) FitWidth(); }
    }

    public UiButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Font = Ui.UIFont;
        Height = UiScale.Px(this, UiMetrics.ButtonHeight);
        Cursor = Cursors.Hand;
        TabStop = true;
        BackColor = Color.Transparent;
        TextAlign = ContentAlignment.MiddleCenter;
        UseMnemonic = true;
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        if (_autoFit) FitWidth();
        _tipShown = null;
        Invalidate();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if (_autoFit) FitWidth();
        Invalidate();
    }

    public void FitWidth()
    {
        Width = Math.Max(UiScale.Px(this, 40), GetPreferredSize(Size.Empty).Width);
    }

    private static readonly Color DangerFill = Color.FromArgb(0xB4, 0x23, 0x18);
    private static readonly Color DangerFillHover = Color.FromArgb(0x9A, 0x1C, 0x13);
    private static readonly Color DangerFillDown = Color.FromArgb(0x7F, 0x17, 0x10);

    private Size MeasureContent(Graphics? g)
    {
        int icon = UiScale.Px(this, _small ? 15 : 16);
        int gap = string.IsNullOrEmpty(Text) || string.IsNullOrEmpty(_glyph) ? 0 : UiScale.Px(this, 7);
        int padX = UiScale.Px(this, _small ? 10 : 14);
        int textW = 0, textH = 0;
        if (!string.IsNullOrEmpty(Text))
        {
            var sz = g != null
                ? TextRenderer.MeasureText(g, Text, Font, new Size(4000, 4000), TextFormatFlags.SingleLine)
                : TextRenderer.MeasureText(Text, Font, new Size(4000, 4000), TextFormatFlags.SingleLine);
            textW = sz.Width;
            textH = sz.Height;
        }
        int glyphW = string.IsNullOrEmpty(_glyph) ? 0 : icon;
        int h = Math.Max(UiScale.Px(this, _small ? UiMetrics.ButtonSmallHeight : UiMetrics.ButtonHeight), Math.Max(textH, icon) + UiScale.Px(this, 8));
        return new Size(padX * 2 + glyphW + gap + textW, h);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var s = MeasureContent(null);
        if (proposedSize.Width > 0) s.Width = Math.Max(s.Width, proposedSize.Width);
        if (proposedSize.Height > 0) s.Height = Math.Max(s.Height, proposedSize.Height);
        return s;
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _down = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));

        Color fill, fore, border = Color.Empty;
        bool hasFill = true, hasBorder = false;

        switch (_variant)
        {
            case UiButtonVariant.Primary:
                fill = _down ? Ui.AccentDown : _hover ? Ui.AccentHot : Ui.Accent;
                fore = Ui.OnAccent;
                break;
            case UiButtonVariant.Danger:
                fill = _down ? DangerFillDown : _hover ? DangerFillHover : DangerFill;
                fore = Color.White;
                break;
            case UiButtonVariant.Ghost:
                fill = _down ? Ui.Sel : _hover ? Ui.HoverBg : Color.Empty;
                hasFill = _hover || _down;
                fore = Ui.Text;
                break;
            default:
                fill = _down ? Ui.Sel : _hover ? Ui.BtnHot : Ui.BtnFace;
                fore = Ui.Text;
                border = Ui.Border;
                hasBorder = true;
                break;
        }

        if (!Enabled)
        {
            switch (_variant)
            {
                case UiButtonVariant.Primary:
                    fill = Ui.Mix(Ui.Accent, Ui.Card, 0.70);
                    fore = Ui.Mix(Ui.OnAccent, Ui.Card, 0.42);
                    break;
                case UiButtonVariant.Danger:
                    fill = Ui.Mix(DangerFill, Ui.Card, 0.62);
                    fore = Ui.Mix(Color.White, Ui.Card, 0.40);
                    break;
                case UiButtonVariant.Ghost:
                    hasFill = false;
                    fore = Ui.Dim;
                    break;
                default:
                    fill = Ui.BtnFace;
                    fore = Ui.Dim;
                    border = Ui.Hair;
                    hasBorder = true;
                    break;
            }
        }

        var r = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        using var path = Ui.RoundedPath(r, UiScale.Px(this, UiMetrics.RadiusControl));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (hasFill)
            using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        if (hasBorder)
            using (var pen = new Pen(border)) g.DrawPath(pen, path);

        // ---- content (glyph + text) ----
        int icon = UiScale.Px(this, _small ? 15 : 16);
        bool hasGlyph = !string.IsNullOrEmpty(_glyph);
        bool hasText = !string.IsNullOrEmpty(Text);
        var textSize = hasText
            ? TextRenderer.MeasureText(g, Text, Font, new Size(4000, 4000), TextFormatFlags.SingleLine)
            : Size.Empty;
        int gap = hasGlyph && hasText ? UiScale.Px(this, 7) : 0;
        int contentW = (hasGlyph ? icon : 0) + gap + (hasText ? textSize.Width : 0);
        int padX = UiScale.Px(this, _small ? 10 : 14);
        int x = TextAlign is ContentAlignment.MiddleLeft or ContentAlignment.TopLeft or ContentAlignment.BottomLeft
            ? padX
            : Math.Max(padX, (Width - contentW) / 2);

        if (hasGlyph)
        {
            var ir = new Rectangle(x, (Height - icon) / 2, icon, icon);
            UiIcons.Paint(g, _glyph, ir, fore);
            x += icon + gap;
        }
        if (hasText)
        {
            var textRect = new Rectangle(x, 0, Math.Max(0, Width - x - (padX - 2)), Height);
            TextRenderer.DrawText(g, Text, Font, textRect, fore,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }

        // tooltip when the label does not fit
        if (hasText && !ReferenceEquals(_tipShown, Text) && textSize.Width > Math.Max(0, Width - padX * 2 - (hasGlyph ? icon + gap : 0)))
        {
            _tipShown = Text;
            UiTip.Set(this, Text.Replace("&&", "&"));
        }

        // focus ring (2px, drawn inside)
        if (Focused && Enabled)
        {
            var fr = Rectangle.Inflate(r, -1, -1);
            using var fp = Ui.RoundedPath(fr, Math.Max(2, UiScale.Px(this, UiMetrics.RadiusControl) - 1));
            using var pen = new Pen(Ui.FocusRing, 2f);
            g.DrawPath(pen, fp);
        }
    }
}

// =====================================================================================================
// UiChip — pill badge: label + optional dot, semantic kind, auto width, 24px height.
// =====================================================================================================
public sealed class UiChip : Control
{
    private UiChipKind _kind = UiChipKind.Neutral;
    private bool _showDot;

    public UiChipKind Kind
    {
        get => _kind;
        set { if (_kind == value) return; _kind = value; Invalidate(); }
    }

    public bool ShowDot
    {
        get => _showDot;
        set { if (_showDot == value) return; _showDot = value; if (AutoFit) FitWidth(); Invalidate(); }
    }

    /// <summary>Auto-size width to the label (default true).</summary>
    public bool AutoFit { get; set; } = true;

    /// <summary>Longest width before the label is ellipsised (0 = unlimited).</summary>
    public int MaxWidth { get; set; }

    public string Label { get => Text; set => Text = value ?? ""; }

    public UiChip()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Font = Ui.BadgeFont;
        Height = UiScale.Px(this, UiMetrics.ChipHeight);
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        AccessibleName = Text;
        if (AutoFit) FitWidth();
        Invalidate();
    }

    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); if (AutoFit) FitWidth(); Invalidate(); }

    public void FitWidth()
    {
        int w = GetPreferredSize(Size.Empty).Width;
        if (MaxWidth > 0) w = Math.Min(w, UiScale.Px(this, MaxWidth));
        Width = w;
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        int padX = UiScale.Px(this, 10);
        int textW = string.IsNullOrEmpty(Text) ? 0 : TextRenderer.MeasureText(Text, Font, new Size(4000, 200), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
        int dot = _showDot ? UiScale.Px(this, 13) : 0;
        int h = UiScale.Px(this, UiMetrics.ChipHeight);
        return new Size(padX * 2 + dot + textW, h);
    }

    internal static (Color Fg, Color Bg) KindColors(UiChipKind kind) => kind switch
    {
        UiChipKind.Accent => (Ui.Accent, Ui.AccentSoft),
        UiChipKind.Success => (Ui.Safe, Ui.SafeBg),
        UiChipKind.Warning => (Ui.Warning, Ui.WarningBg),
        UiChipKind.Danger => (Ui.Critical, Ui.CriticalBg),
        UiChipKind.Info => (Ui.Accent, Ui.InfoBg),
        _ => (Ui.Muted, Ui.HoverBg),
    };

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var (fg, bg) = KindColors(_kind);
        var r = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        using var path = Ui.RoundedPath(r, Height / 2);
        using (var b = new SolidBrush(bg)) g.FillPath(b, path);
        using (var pen = new Pen(Ui.Mix(fg, bg, 0.70))) g.DrawPath(pen, path);

        int padX = UiScale.Px(this, 10);
        int x = padX;
        if (_showDot)
        {
            int d = UiScale.Px(this, 6);
            using var db = new SolidBrush(fg);
            g.FillEllipse(db, x, (Height - d) / 2f, d, d);
            x += UiScale.Px(this, 13);
        }
        var tr = new Rectangle(x, 0, Math.Max(0, Width - x - padX + 2), Height);
        TextRenderer.DrawText(g, Text, Font, tr, fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }
}

// =====================================================================================================
// UiCard — rounded surface with optional Title / Subtitle / HeaderRight and a Content panel.
// =====================================================================================================
public sealed class UiCard : Panel
{
    private string _title = "";
    private string _subtitle = "";
    private Control? _headerRight;
    private readonly Panel _content = new();
    private int _radius = UiMetrics.RadiusCard;

    public string Title
    {
        get => _title;
        set { _title = value ?? ""; PerformLayout(); Invalidate(); }
    }

    public string Subtitle
    {
        get => _subtitle;
        set { _subtitle = value ?? ""; PerformLayout(); Invalidate(); }
    }

    /// <summary>Control docked to the right of the card header (e.g. a UiChip, a Ghost UiButton or a count label).</summary>
    public Control? HeaderRight
    {
        get => _headerRight;
        set
        {
            if (ReferenceEquals(_headerRight, value)) return;
            if (_headerRight != null) Controls.Remove(_headerRight);
            _headerRight = value;
            if (value != null)
            {
                Controls.Add(value);
                value.BringToFront();
            }
            PerformLayout();
            Invalidate();
        }
    }

    /// <summary>Panel that fills the card below the header. Add card body controls here.</summary>
    public Panel Content => _content;

    public int Radius
    {
        get => _radius;
        set { _radius = Math.Max(0, value); Invalidate(); }
    }

    /// <summary>Compact card (16px padding instead of 20px).</summary>
    public bool Compact
    {
        get => _compact;
        set
        {
            _compact = value;
            base.Padding = new Padding(value ? 16 : 20);
            PerformLayout();
            Invalidate();
        }
    }
    private bool _compact;

    public UiCard()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Ui.Card;
        base.Padding = new Padding(20);
        _content.BackColor = Ui.Card;
        _content.Location = new Point(20, 20);
        _content.Size = new Size(100, 100);
        _content.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        Controls.Add(_content);
        AccessibleRole = AccessibleRole.Pane;
    }

    protected override void OnPaddingChanged(EventArgs e)
    {
        base.OnPaddingChanged(e);
        PerformLayout();
        Invalidate();
    }

    private int HeaderHeight(Graphics? g)
    {
        int h = 0;
        if (!string.IsNullOrEmpty(_title))
            h += (g != null ? TextRenderer.MeasureText(g, _title, Ui.CardTitleFont) : TextRenderer.MeasureText(_title, Ui.CardTitleFont)).Height;
        if (!string.IsNullOrEmpty(_subtitle))
            h += (g != null ? TextRenderer.MeasureText(g, _subtitle, Ui.SmallFont) : TextRenderer.MeasureText(_subtitle, Ui.SmallFont)).Height + (h > 0 ? UiScale.Px(this, 2) : 0);
        if (_headerRight != null) h = Math.Max(h, _headerRight.Height);
        if (h > 0) h += UiScale.Px(this, 12);
        return h;
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        var pad = Padding;
        int left = pad.Left, right = pad.Right;
        int top = pad.Top, bottom = pad.Bottom;
        base.OnLayout(levent);
        if (Width <= 0 || Height <= 0) return;

        int headerH = HeaderHeight(null);
        int contentTop = top + headerH;
        _content.SetBounds(left, contentTop, Math.Max(0, Width - left - right), Math.Max(0, Height - contentTop - bottom));

        if (_headerRight != null)
        {
            int hh = _headerRight.Height;
            int titleBlockH = 0;
            if (!string.IsNullOrEmpty(_title)) titleBlockH += TextRenderer.MeasureText(_title, Ui.CardTitleFont).Height;
            if (!string.IsNullOrEmpty(_subtitle)) titleBlockH += TextRenderer.MeasureText(_subtitle, Ui.SmallFont).Height + 2;
            if (titleBlockH == 0) titleBlockH = hh;
            int y = top + Math.Max(0, (Math.Min(titleBlockH, headerH) - hh) / 2);
            _headerRight.Location = new Point(Width - right - _headerRight.Width, y);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var r = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        using var path = Ui.RoundedPath(r, UiScale.Px(this, _radius));
        using (var b = new SolidBrush(Ui.Card)) g.FillPath(b, path);
        using (var pen = new Pen(Ui.Border)) g.DrawPath(pen, path);

        var pad = Padding;
        int left = pad.Left, top = pad.Top, right = pad.Right;
        int availW = Math.Max(0, Width - left - right - (_headerRight != null ? _headerRight.Width + 12 : 0));
        int y = top;
        if (!string.IsNullOrEmpty(_title))
        {
            int h = TextRenderer.MeasureText(_title, Ui.CardTitleFont).Height;
            TextRenderer.DrawText(g, _title, Ui.CardTitleFont, new Rectangle(left, y, availW, h), Ui.TextHi,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            y += h;
        }
        if (!string.IsNullOrEmpty(_subtitle))
        {
            int h = TextRenderer.MeasureText(_subtitle, Ui.SmallFont).Height;
            TextRenderer.DrawText(g, _subtitle, Ui.SmallFont, new Rectangle(left, y + 2, availW, h), Ui.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }
}

// =====================================================================================================
// UiSectionHeader — sentence-case section title + optional right-aligned caption.
// =====================================================================================================
public sealed class UiSectionHeader : Control
{
    private string _title = "";
    private string _caption = "";
    private string? _glyph;

    public string Title
    {
        get => _title;
        set { _title = value ?? ""; Invalidate(); }
    }

    public string Caption
    {
        get => _caption;
        set { _caption = value ?? ""; Invalidate(); }
    }

    /// <summary>Optional 16px glyph drawn before the title (Accent colour).</summary>
    public string? Glyph
    {
        get => _glyph;
        set { _glyph = value; Invalidate(); }
    }

    public UiSectionHeader()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Font = Ui.HdrFont;
        Height = UiScale.Px(this, 32);
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int x = 0;
        if (!string.IsNullOrEmpty(_glyph))
        {
            int icon = UiScale.Px(this, 16);
            UiIcons.Paint(g, _glyph, new Rectangle(0, (Height - icon) / 2, icon, icon), Ui.Accent);
            x = icon + UiScale.Px(this, 8);
        }
        int capW = 0;
        if (!string.IsNullOrEmpty(_caption))
        {
            var cs = TextRenderer.MeasureText(g, _caption, Ui.SmallFont, new Size(4000, Height), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            capW = Math.Min(cs.Width + 4, Math.Max(0, Width / 2));
            TextRenderer.DrawText(g, _caption, Ui.SmallFont, new Rectangle(Width - capW, 0, capW, Height), Ui.Muted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
        var tr = new Rectangle(x, 0, Math.Max(0, Width - x - (capW > 0 ? capW + UiScale.Px(this, 12) : 0)), Height);
        TextRenderer.DrawText(g, _title, Font, tr, Ui.TextHi,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

// =====================================================================================================
// UiNavButton — left navigation rail item (20px glyph + label; selected = AccentSoft + 3px Accent bar).
// =====================================================================================================
public sealed class UiNavButton : Button
{
    private bool _selected, _hover, _down;
    private string? _glyph;
    private bool _autoA11y = true;
    private bool _dimmed;

    public bool Selected
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; Invalidate(); }
    }

    /// <summary>
    /// Paints the item with disabled colours / no hover feedback but keeps it interactive so its tooltip
    /// ("Open a ROM first") still shows (Windows tooltips do not show on truly disabled controls).
    /// The owner is expected to ignore clicks while Dimmed.
    /// </summary>
    public bool Dimmed
    {
        get => _dimmed;
        set
        {
            if (_dimmed == value) return;
            _dimmed = value;
            TabStop = !value;
            AccessibleDescription = value ? "Open a ROM first" : null;
            Invalidate();
        }
    }

    public string? Glyph
    {
        get => _glyph;
        set { _glyph = value; Invalidate(); }
    }

    /// <summary>Display label; also updates <see cref="Control.AccessibleName"/> to "Navigate to &lt;label&gt;".</summary>
    public string Label
    {
        get => Text;
        set { Text = value ?? ""; }
    }

    public UiNavButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Font = Ui.UIFont;
        Height = UiScale.Px(this, UiMetrics.NavItemHeight);
        Cursor = Cursors.Hand;
        TabStop = true;
        BackColor = Color.Transparent;
        AccessibleRole = AccessibleRole.PushButton;
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        if (_autoA11y) AccessibleName = "Navigate to " + Text.Replace("&", "");
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _down = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int inset = UiScale.Px(this, 8);
        var r = new Rectangle(inset, UiScale.Px(this, 2), Math.Max(1, Width - inset * 2), Math.Max(1, Height - UiScale.Px(this, 4)));
        using var path = Ui.RoundedPath(r, UiScale.Px(this, 8));

        if (_selected)
        {
            using var b = new SolidBrush(Ui.AccentSoft);
            g.FillPath(b, path);
        }
        else if ((_hover || _down) && !_dimmed && Enabled)
        {
            using var b = new SolidBrush(_down ? Ui.Sel : Ui.HoverBg);
            g.FillPath(b, path);
        }

        if (_selected)
        {
            int barW = UiScale.Px(this, 3);
            int barX = r.X + UiScale.Px(this, 1);
            int barY = r.Y + UiScale.Px(this, 10);
            int barH = Math.Max(4, r.Height - UiScale.Px(this, 20));
            using var bp = Ui.RoundedPath(new Rectangle(barX, barY, barW, barH), barW);
            using var bb = new SolidBrush(Ui.Accent);
            g.FillPath(bb, bp);
        }

        bool active = Enabled && !_dimmed;
        int icon = UiScale.Px(this, 20);
        int iconX = r.X + UiScale.Px(this, 14);
        var iconColor = _selected ? Ui.Accent : (_hover && active ? Ui.Text : Ui.Muted);
        var textColor = _selected ? Ui.Accent : Ui.Text;
        if (!active)
        {
            iconColor = Ui.Dim;
            textColor = Ui.Dim;
            if (_selected && _dimmed)
            {
                // keep a hint of selection without looking active
                iconColor = Ui.Mix(Ui.Dim, Ui.Accent, 0.35);
                textColor = Ui.Mix(Ui.Dim, Ui.Accent, 0.35);
            }
        }
        if (!string.IsNullOrEmpty(_glyph))
            UiIcons.Paint(g, _glyph, new Rectangle(iconX, (Height - icon) / 2, icon, icon), iconColor);

        int textX = iconX + icon + UiScale.Px(this, 12);
        var tr = new Rectangle(textX, 0, Math.Max(0, Width - textX - UiScale.Px(this, 8)), Height);
        TextRenderer.DrawText(g, Text, _selected ? Ui.NameFont : Font, tr, textColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

        if (Focused && Enabled)
        {
            var fr = Rectangle.Inflate(r, -1, -1);
            using var fp = Ui.RoundedPath(fr, UiScale.Px(this, 7));
            using var pen = new Pen(Ui.FocusRing, 2f);
            g.DrawPath(pen, fp);
        }
    }
}

// =====================================================================================================
// UiTileButton — dashboard quick-action tile: 24px icon, title, one-line description.
// =====================================================================================================
public sealed class UiTileButton : Button
{
    private string _title = "";
    private string _description = "";
    private string? _glyph = "bolt";
    private bool _hover, _down;

    public string? Glyph
    {
        get => _glyph;
        set { _glyph = value; Invalidate(); }
    }

    public string Title
    {
        get => _title;
        set
        {
            _title = value ?? "";
            if (!string.Equals(Text, _title, StringComparison.Ordinal)) Text = _title;
            UpdateA11y();
            Invalidate();
        }
    }

    public string Description
    {
        get => _description;
        set { _description = value ?? ""; UpdateA11y(); Invalidate(); }
    }

    public UiTileButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Font = Ui.UIFont;
        Height = UiScale.Px(this, 84);
        MinimumSize = new Size(UiScale.Px(this, 160), UiScale.Px(this, 72));
        Cursor = Cursors.Hand;
        TabStop = true;
        BackColor = Color.Transparent;
        AccessibleRole = AccessibleRole.PushButton;
        Text = "";
    }

    private void UpdateA11y()
    {
        AccessibleName = string.IsNullOrEmpty(_description) ? _title : _title + " — " + _description;
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        if (string.IsNullOrEmpty(_title) || !string.Equals(Text, _title, StringComparison.Ordinal))
        {
            _title = Text ?? "";
            UpdateA11y();
        }
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _down = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int radius = UiScale.Px(this, UiMetrics.RadiusCard);
        var r = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        using var path = Ui.RoundedPath(r, radius);
        Color fill = !Enabled ? Ui.Card : _down ? Ui.Sel : _hover ? Ui.CardHover : Ui.Card;
        using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        using (var pen = new Pen(Enabled && _hover ? Ui.Accent : Ui.Border)) g.DrawPath(pen, path);

        int pad = UiScale.Px(this, 16);
        int icon = UiScale.Px(this, 24);
        int titleH = TextRenderer.MeasureText(g, _title, Ui.CardTitleFont).Height;
        bool hasDesc = !string.IsNullOrEmpty(_description);
        int descH = hasDesc ? TextRenderer.MeasureText(g, _description, Ui.SmallFont).Height : 0;
        int contentH = titleH + (hasDesc ? UiScale.Px(this, 2) + descH : 0);
        int top = Math.Max(UiScale.Px(this, 10), (Height - contentH) / 2);

        var iconRect = new Rectangle(pad, top + Math.Max(0, (titleH - icon) / 2), icon, icon);
        UiIcons.Paint(g, _glyph, iconRect, Enabled ? Ui.Accent : Ui.Dim);

        int tx = pad + icon + UiScale.Px(this, 12);
        int tw = Math.Max(0, Width - tx - pad);
        TextRenderer.DrawText(g, _title, Ui.CardTitleFont, new Rectangle(tx, top, tw, titleH), Enabled ? Ui.TextHi : Ui.Dim,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if (hasDesc)
        {
            TextRenderer.DrawText(g, _description, Ui.SmallFont, new Rectangle(tx, top + titleH + UiScale.Px(this, 2), tw, descH), Enabled ? Ui.Muted : Ui.Dim,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        if (Focused && Enabled)
        {
            var fr = Rectangle.Inflate(r, -1, -1);
            using var fp = Ui.RoundedPath(fr, Math.Max(2, radius - 1));
            using var pen = new Pen(Ui.FocusRing, 2f);
            g.DrawPath(pen, fp);
        }
    }
}

// =====================================================================================================
// UiToggle — switch-styled CheckBox (36×20 rounded switch + label). Keeps Checked/CheckedChanged.
// =====================================================================================================
public sealed class UiToggle : CheckBox
{
    private bool _hover;

    public UiToggle()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Font = Ui.UIFont;
        ForeColor = Ui.Text;
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        TabStop = true;
        AutoSize = false; // UiToggle sizes itself from its label (see FitToText)
        Size = new Size(UiScale.Px(this, 36), UiScale.Px(this, 24));
        FitToText();
    }

    /// <summary>Re-measures the switch + label and updates Size (called automatically on Text/Font changes).</summary>
    public void FitToText()
    {
        var s = Measure(Size.Empty);
        if (Size != s) Size = s;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        FitToText();
    }

    private Size Measure(Size proposed)
    {
        int sw = UiScale.Px(this, 36);
        int gap = UiScale.Px(this, 8);
        int textW = string.IsNullOrEmpty(Text) ? 0 : TextRenderer.MeasureText(Text, Font, new Size(4000, 200), TextFormatFlags.SingleLine).Width;
        int h = Math.Max(UiScale.Px(this, 20) + 4, Font.Height + UiScale.Px(this, 4));
        var s = new Size(sw + (textW > 0 ? gap + textW : 0) + UiScale.Px(this, 2), h);
        if (proposed.Width > 0) s.Width = Math.Min(s.Width, proposed.Width);
        return s;
    }

    public override Size GetPreferredSize(Size proposedSize) => Measure(proposedSize);

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        FitToText();
        Invalidate();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        FitToText();
        Invalidate();
    }

    protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int sw = UiScale.Px(this, 36), sh = UiScale.Px(this, 20);
        int sy = (Height - sh) / 2;
        var track = new Rectangle(0, sy, sw, sh);
        using var tp = Ui.RoundedPath(track, sh / 2);

        Color offTrack = Ui.IsDark ? Ui.Mix(Ui.Border, Ui.Dim, 0.30) : Ui.Mix(Ui.Border, Ui.Dim, 0.28);
        Color onTrack = Enabled ? Ui.Accent : Ui.Mix(Ui.Accent, Ui.Card, 0.55);
        Color trackColor = Checked ? onTrack : offTrack;
        if (!Enabled && !Checked) trackColor = Ui.Mix(offTrack, Ui.Card, 0.45);
        if (_hover && Enabled && !Checked) trackColor = Ui.Mix(offTrack, Ui.Text, 0.08);

        using (var b = new SolidBrush(trackColor)) g.FillPath(b, tp);
        if (!Checked)
            using (var pen = new Pen(Ui.Mix(trackColor, Ui.Text, 0.18))) g.DrawPath(pen, tp);

        int knob = sh - UiScale.Px(this, 4);
        int kx = Checked ? sw - UiScale.Px(this, 2) - knob : UiScale.Px(this, 2);
        Color knobColor = Enabled ? Color.White : Ui.Mix(Color.White, Ui.Panel, 0.35);
        using (var kb = new SolidBrush(knobColor))
            g.FillEllipse(kb, kx, sy + UiScale.Px(this, 2), knob, knob);

        int tx = sw + UiScale.Px(this, 8);
        var tr = new Rectangle(tx, 0, Math.Max(0, Width - tx), Height);
        TextRenderer.DrawText(g, Text, Font, tr, Enabled ? Ui.Text : Ui.Dim,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

        if (Focused && Enabled)
        {
            using var fp = Ui.RoundedPath(new Rectangle(0, 1, Math.Max(1, Width - 1), Height - 3), UiScale.Px(this, 6));
            using var pen = new Pen(Ui.FocusRing, 2f);
            g.DrawPath(pen, fp);
        }
    }
}

// =====================================================================================================
// UiSearchBox — rounded input with search glyph, placeholder and optional clear (×) button.
// Exposes Text (mirrored), TextChanged, KeyDown, Inner TextBox, PlaceholderText.
// =====================================================================================================
public sealed class UiSearchBox : Panel
{
    private readonly TextBox _inner = new();
    private string? _glyph = "search";
    private bool _focused;
    private bool _clearable = true;
    private bool _overClear;
    private const int ClearSize = 20;

    public TextBox Inner => _inner;

    public string PlaceholderText
    {
        get => _inner.PlaceholderText;
        set => _inner.PlaceholderText = value ?? "";
    }

    public string? Glyph
    {
        get => _glyph;
        set { _glyph = value; Invalidate(); }
    }

    public bool Clearable
    {
        get => _clearable;
        set { _clearable = value; PerformLayout(); Invalidate(); }
    }

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string Text
    {
        get => _inner.Text;
        set => _inner.Text = value ?? "";
    }

    public UiSearchBox()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Ui.Input;
        Font = Ui.UIFont;
        base.Padding = new Padding(10, 0, 8, 0);
        Height = UiScale.Px(this, 34);
        Size = new Size(280, UiScale.Px(this, 34));
        TabStop = false;

        _inner.BorderStyle = BorderStyle.None;
        _inner.BackColor = Ui.Input;
        _inner.ForeColor = Ui.Text;
        _inner.Font = Ui.UIFont;
        _inner.PlaceholderText = "";
        _inner.TabStop = true;
        _inner.AccessibleRole = AccessibleRole.Text;
        _inner.TextChanged += (_, _) =>
        {
            OnTextChanged(EventArgs.Empty);
            Invalidate();
        };
        _inner.KeyDown += (_, e) =>
        {
            OnKeyDown(e);
            if (!e.Handled && e.KeyCode == Keys.Escape && _inner.Text.Length > 0)
            {
                _inner.Text = "";
                e.SuppressKeyPress = true;
                e.Handled = true;
            }
        };
        _inner.GotFocus += (_, _) => { _focused = true; Invalidate(); };
        _inner.LostFocus += (_, _) => { _focused = false; _overClear = false; Invalidate(); };
        Controls.Add(_inner);
    }

    /// <summary>Sets the accessible name on both the host panel and the inner text box.</summary>
    public void SetAccessible(string name)
    {
        AccessibleName = name;
        _inner.AccessibleName = name;
    }

    public new bool Focus() => _inner.Focus();

    private Rectangle ClearRect()
    {
        int cs = UiScale.Px(this, ClearSize);
        return new Rectangle(Width - UiScale.Px(this, 8) - cs, (Height - cs) / 2, cs, cs);
    }

    private bool ShowClear => _clearable && _inner.Text.Length > 0;

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        int left = Padding.Left + UiScale.Px(this, 16) + UiScale.Px(this, 6);
        int right = ShowClear ? UiScale.Px(this, 8) + UiScale.Px(this, ClearSize) + UiScale.Px(this, 2) : Padding.Right;
        int w = Math.Max(20, Width - left - right);
        int h = Math.Max(14, _inner.PreferredHeight);
        _inner.SetBounds(left, Math.Max(0, (Height - h) / 2), w, h);
    }

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        PerformLayout();
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool over = ShowClear && ClearRect().Contains(e.Location);
        if (over != _overClear)
        {
            _overClear = over;
            Cursor = over ? Cursors.Hand : Cursors.IBeam;
            Invalidate();
        }
        else if (Cursor != (over ? Cursors.Hand : Cursors.IBeam))
        {
            Cursor = over ? Cursors.Hand : Cursors.IBeam;
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_overClear) { _overClear = false; Invalidate(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (ShowClear && ClearRect().Contains(e.Location))
        {
            _overClear = false;
            _inner.Text = "";
            _inner.Focus();
        }
        else
        {
            _inner.Focus();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var r = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        using var path = Ui.RoundedPath(r, UiScale.Px(this, UiMetrics.RadiusControl));
        using (var b = new SolidBrush(_inner.BackColor)) g.FillPath(b, path);
        using (var pen = new Pen(_focused ? Ui.Accent : Ui.Border, _focused ? 1.6f : 1f)) g.DrawPath(pen, path);

        int icon = UiScale.Px(this, 16);
        var ir = new Rectangle(Padding.Left, (Height - icon) / 2, icon, icon);
        UiIcons.Paint(g, _glyph, ir, _focused ? Ui.Accent : Ui.Muted);

        if (ShowClear)
        {
            var cr = ClearRect();
            if (_overClear)
            {
                using var cb = new SolidBrush(Ui.HoverBg);
                g.FillEllipse(cb, cr);
            }
            int x = UiScale.Px(this, 5);
            UiIcons.Paint(g, "x", Rectangle.Inflate(cr, -x, -x), _overClear ? Ui.Text : Ui.Muted, 1.5f);
        }
    }
}

// =====================================================================================================
// UiEmptyState — centred icon-in-circle, heading, one-line explanation and optional primary action.
// =====================================================================================================
public sealed class UiEmptyState : Panel
{
    private readonly UiButton _action = new();
    private string _glyph = "folder";
    private string _heading = "";
    private string _description = "";
    private int _actionTop;

    public string Glyph
    {
        get => _glyph;
        set { _glyph = value ?? "folder"; Invalidate(); }
    }

    public string Heading
    {
        get => _heading;
        set { _heading = value ?? ""; AccessibleName = _heading; PerformLayout(); Invalidate(); }
    }

    public string Description
    {
        get => _description;
        set { _description = value ?? ""; PerformLayout(); Invalidate(); }
    }

    public string ActionText
    {
        get => _action.Text;
        set
        {
            _action.Text = value ?? "";
            _action.Visible = !string.IsNullOrEmpty(_action.Text);
            PerformLayout();
            Invalidate();
        }
    }

    public string ActionGlyph
    {
        get => _action.Glyph ?? "";
        set => _action.Glyph = string.IsNullOrEmpty(value) ? null : value;
    }

    public UiButton ActionButton => _action;

    public event EventHandler? ActionClick;

    public UiEmptyState()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Ui.Bg;
        _action.Variant = UiButtonVariant.Primary;
        _action.AutoFit = true;
        _action.Visible = false;
        _action.Height = UiScale.Px(this, UiMetrics.ButtonHeight);
        _action.Click += (_, e) => ActionClick?.Invoke(this, e);
        Controls.Add(_action);
        AccessibleRole = AccessibleRole.Pane;
    }

    private Rectangle DescriptionRect(out Size descSize)
    {
        int maxW = Math.Min(UiScale.Px(this, 560), Math.Max(UiScale.Px(this, 160), Width - UiScale.Px(this, 48)));
        descSize = string.IsNullOrEmpty(_description)
            ? Size.Empty
            : TextRenderer.MeasureText(_description, Ui.UIFont, new Size(maxW, 1000),
                TextFormatFlags.WordBreak | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
        return new Rectangle(Math.Max(0, (Width - maxW) / 2), 0, maxW, descSize.Height);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (Width <= 0 || Height <= 0) return;

        int circle = UiScale.Px(this, 88);
        int gap1 = UiScale.Px(this, 18), gap2 = UiScale.Px(this, 8), gap3 = UiScale.Px(this, 22);
        int headingH = string.IsNullOrEmpty(_heading) ? 0 : TextRenderer.MeasureText(_heading, Ui.TitleFont).Height;
        var dr = DescriptionRect(out var descSize);
        int actionH = _action.Visible ? _action.Height : 0;
        int total = circle + (headingH > 0 ? gap1 + headingH : 0) + (descSize.Height > 0 ? gap2 + descSize.Height : 0) + (actionH > 0 ? gap3 + actionH : 0);
        int y = Math.Max(UiScale.Px(this, 16), (Height - total) / 2);

        y += circle;
        if (headingH > 0) y += gap1 + headingH;
        if (descSize.Height > 0) y += gap2 + descSize.Height;
        if (actionH > 0)
        {
            _actionTop = y + gap3;
            _action.Location = new Point(Math.Max(0, (Width - _action.Width) / 2), _actionTop);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int circle = UiScale.Px(this, 88), icon = UiScale.Px(this, 44);
        int gap1 = UiScale.Px(this, 18), gap2 = UiScale.Px(this, 8), gap3 = UiScale.Px(this, 22);
        int headingH = string.IsNullOrEmpty(_heading) ? 0 : TextRenderer.MeasureText(_heading, Ui.TitleFont).Height;
        var dr = DescriptionRect(out var descSize);
        int actionH = _action.Visible ? _action.Height : 0;
        int total = circle + (headingH > 0 ? gap1 + headingH : 0) + (descSize.Height > 0 ? gap2 + descSize.Height : 0) + (actionH > 0 ? gap3 + actionH : 0);
        int y = Math.Max(UiScale.Px(this, 16), (Height - total) / 2);

        using (var cb = new SolidBrush(Ui.AccentSoft))
            g.FillEllipse(cb, (Width - circle) / 2f, y, circle, circle);
        UiIcons.Paint(g, _glyph, new Rectangle((Width - icon) / 2, y + (circle - icon) / 2, icon, icon), Ui.Accent);

        y += circle;
        if (headingH > 0)
        {
            y += gap1;
            TextRenderer.DrawText(g, _heading, Ui.TitleFont, new Rectangle(0, y, Width, headingH), Ui.TextHi,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            y += headingH;
        }
        if (descSize.Height > 0)
        {
            y += gap2;
            dr.Y = y;
            TextRenderer.DrawText(g, _description, Ui.UIFont, dr, Ui.Muted,
                TextFormatFlags.WordBreak | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
        }
    }
}

// =====================================================================================================
// UiStatTile — at-a-glance metric card: top accent bar / icon circle, big value, label, caption.
// =====================================================================================================
public sealed class UiStatTile : Control
{
    private string? _glyph;
    private Color? _accentColor;
    private string _value = "—";
    private string _label = "";
    private string _caption = "";
    private bool _showTopBar = true;
    private bool _showIconCircle = true;

    public string? Glyph { get => _glyph; set { _glyph = value; Invalidate(); } }
    public Color? AccentColor { get => _accentColor; set { _accentColor = value; Invalidate(); } }
    public string Value { get => _value; set { _value = value ?? ""; UpdateA11y(); Invalidate(); } }
    public string Label { get => _label; set { _label = value ?? ""; UpdateA11y(); Invalidate(); } }
    public string Caption { get => _caption; set { _caption = value ?? ""; UpdateA11y(); Invalidate(); } }
    public bool ShowTopBar { get => _showTopBar; set { _showTopBar = value; Invalidate(); } }
    public bool ShowIconCircle { get => _showIconCircle; set { _showIconCircle = value; Invalidate(); } }

    private Color AccentColorValue => _accentColor ?? Ui.Accent;

    public UiStatTile()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Font = Ui.UIFont;
        Height = UiScale.Px(this, 96);
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
        BackColor = Ui.Card;
    }

    private void UpdateA11y()
    {
        string s = string.IsNullOrEmpty(_label) ? _value : $"{_label}: {_value}";
        if (!string.IsNullOrEmpty(_caption)) s += ", " + _caption;
        AccessibleName = s;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int radius = UiScale.Px(this, UiMetrics.RadiusCard);
        var r = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        using var path = Ui.RoundedPath(r, radius);
        using (var b = new SolidBrush(Ui.Card)) g.FillPath(b, path);
        using (var pen = new Pen(Ui.Border)) g.DrawPath(pen, path);

        var accent = AccentColorValue;
        if (_showTopBar)
        {
            int bw = Math.Min(UiScale.Px(this, 44), Math.Max(0, Width - UiScale.Px(this, 28)));
            using var bb = new SolidBrush(accent);
            g.FillRectangle(bb, UiScale.Px(this, 14), 1, bw, UiScale.Px(this, 3));
        }

        int pad = UiScale.Px(this, 16);
        int valueX = pad;
        if (_showIconCircle && !string.IsNullOrEmpty(_glyph))
        {
            int d = UiScale.Px(this, 34);
            using var cb = new SolidBrush(Ui.AccentSoft);
            g.FillEllipse(cb, pad, UiScale.Px(this, 14), d, d);
            int gi = UiScale.Px(this, 18);
            UiIcons.Paint(g, _glyph, new Rectangle(pad + (d - gi) / 2, UiScale.Px(this, 14) + (d - gi) / 2, gi, gi), accent);
            valueX = pad + d + UiScale.Px(this, 10);
        }

        int valH = UiScale.Px(this, 36);
        var vr = new Rectangle(valueX, UiScale.Px(this, 12), Math.Max(0, Width - valueX - pad), valH);
        TextRenderer.DrawText(g, _value, Ui.StatFont, vr, Ui.TextHi,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        int labelY = Math.Max(UiScale.Px(this, 52), Height - UiScale.Px(this, 42));
        TextRenderer.DrawText(g, _label, Ui.SmallFont, new Rectangle(pad, labelY, Math.Max(0, Width - pad * 2), UiScale.Px(this, 18)), Ui.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if (!string.IsNullOrEmpty(_caption))
        {
            TextRenderer.DrawText(g, _caption, Ui.SmallFont, new Rectangle(pad, labelY + UiScale.Px(this, 17), Math.Max(0, Width - pad * 2), UiScale.Px(this, 18)), Ui.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }
}

// =====================================================================================================
// UiLegendDot — small coloured dot + label for chart / region legends.
// =====================================================================================================
public sealed class UiLegendDot : Control
{
    private Color _dotColor = Color.Gray;
    private string _label = "";

    public Color DotColor
    {
        get => _dotColor;
        set { _dotColor = value; Invalidate(); }
    }

    public string Label
    {
        get => _label;
        set { _label = value ?? ""; Text = _label; AccessibleName = _label; if (AutoSize) Size = GetPreferredSize(Size.Empty); Invalidate(); }
    }

    public UiLegendDot()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Font = Ui.SmallFont;
        Height = UiScale.Px(this, 20);
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
        AutoSize = true;
        _label = Text ?? "";
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        int textW = string.IsNullOrEmpty(_label) ? 0 : TextRenderer.MeasureText(_label, Font, new Size(4000, 200), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
        int h = Math.Max(UiScale.Px(this, 20), Font.Height + 2);
        return new Size(UiScale.Px(this, 16) + textW + 4, h);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        _label = Text ?? "";
        if (AutoSize) Size = GetPreferredSize(Size.Empty);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int d = UiScale.Px(this, 8);
        using (var b = new SolidBrush(_dotColor))
            g.FillEllipse(b, UiScale.Px(this, 2), (Height - d) / 2f, d, d);
        int tx = UiScale.Px(this, 16);
        TextRenderer.DrawText(g, _label, Font, new Rectangle(tx, 0, Math.Max(0, Width - tx), Height), Ui.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

// =====================================================================================================
// UiScrollPanel — vertical-only auto-scroll host; optional MaxContentWidth centring of one child.
// Set <see cref="Content"/> to the single column control (e.g. a wrapping TableLayoutPanel / Panel).
// =====================================================================================================
public sealed class UiScrollPanel : Panel
{
    private Control? _content;
    private bool _inLayout;
    private int _sidePadding = UiMetrics.PadXl;

    /// <summary>Centred column width cap (0 = stretch to the panel width). Default 1240.</summary>
    public int MaxContentWidth { get; set; } = UiMetrics.MaxContentWidth;

    /// <summary>Horizontal padding inside the scroll area (px at 96 dpi).</summary>
    public int SidePadding
    {
        get => _sidePadding;
        set { _sidePadding = Math.Max(0, value); PerformLayout(); }
    }

    /// <summary>Vertical padding below the content so the last card is not glued to the edge.</summary>
    public int BottomPadding { get; set; } = UiMetrics.PadXl;

    /// <summary>Top padding above the content.</summary>
    public int TopPadding { get; set; } = UiMetrics.PadXl;

    /// <summary>The single child control whose width is managed (height = PreferredSize.Height when AutoSize, else Height).</summary>
    public Control? Content
    {
        get => _content;
        set
        {
            if (ReferenceEquals(_content, value)) return;
            if (_content != null) Controls.Remove(_content);
            _content = value;
            if (value != null)
            {
                value.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                Controls.Add(value);
            }
            PerformLayout();
        }
    }

    public UiScrollPanel()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        AutoScroll = true;
        HorizontalScroll.Enabled = false;
        HorizontalScroll.Visible = false;
        Ui.EnableDoubleBuffer(this);
        BackColor = Ui.Bg;
    }

    public void ScrollToTop()
    {
        AutoScrollPosition = new Point(0, 0);
        VerticalScroll.Value = 0;
        PerformLayout();
        Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_inLayout) return;
        _inLayout = true;
        try
        {
            if (_content == null || Width <= 0) return;
            int sbW = VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0;
            int availW = Math.Max(80, ClientSize.Width - sbW);
            int side = UiScale.Px(this, _sidePadding);
            int w, x;
            if (MaxContentWidth > 0)
            {
                w = Math.Max(80, Math.Min(UiScale.Px(this, MaxContentWidth), availW - side * 2));
                x = Math.Max(0, (availW - w) / 2);
            }
            else
            {
                w = Math.Max(80, availW - side * 2);
                x = side;
            }
            int h = _content.AutoSize && _content.PreferredSize.Height > 0 ? _content.PreferredSize.Height : _content.Height;
            int top = UiScale.Px(this, TopPadding);
            int bottomPad = UiScale.Px(this, BottomPadding);
            bool sizeChanged = _content.Width != w || _content.Left != x || _content.Top != top;
            _content.SetBounds(x, top, w, Math.Max(1, h));
            HorizontalScroll.Maximum = 0;
            HorizontalScroll.Visible = false;
            AutoScrollMinSize = new Size(0, top + Math.Max(1, h) + bottomPad);
            // SetBounds from inside the scroll panel's layout pass does not reliably run the child's layout when the
            // width changes (e.g. when the vertical scrollbar first appears and the content narrows); force it so
            // stacks/cards reflow to the new width instead of being clipped at the right edge.
            if (sizeChanged) _content.PerformLayout();
        }
        finally
        {
            _inLayout = false;
        }
    }

    protected override void OnScroll(ScrollEventArgs se)
    {
        base.OnScroll(se);
        Invalidate();
    }

    protected override void OnControlAdded(ControlEventArgs e)
    {
        base.OnControlAdded(e);
        if (_content == null && e.Control != null)
        {
            _content = e.Control;
            _content.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
    }
}
