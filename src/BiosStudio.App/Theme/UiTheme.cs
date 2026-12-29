using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.App.Theme;

/// <summary>
/// Design tokens &amp; legacy theming helpers for BIOSAnything.
/// All colour members are properties backed by <see cref="ThemeManager.Current"/> (Light default, Dark optional),
/// so existing views keep compiling unchanged and pick up the active palette after a shell rebuild.
/// Fonts and metrics are theme-independent.
/// </summary>
public static class Ui
{
    static Ui() => ThemeManager.EnsureLoaded();

    /// <summary>True when the dark palette is active.</summary>
    public static bool IsDark => ThemeManager.IsDark;

    // ---- Surfaces (palette-backed) ----
    public static Color Bg         => ThemeManager.Current.Bg;
    public static Color Bar        => ThemeManager.Current.Bar;
    public static Color Panel      => ThemeManager.Current.Panel;
    public static Color PanelAlt   => ThemeManager.Current.PanelAlt;
    public static Color Card       => ThemeManager.Current.Card;
    public static Color CardHover  => ThemeManager.Current.CardHover;
    public static Color Input      => ThemeManager.Current.Input;
    public static Color Border     => ThemeManager.Current.Border;
    public static Color Hair       => ThemeManager.Current.Hair;
    public static Color Divider    => ThemeManager.Current.Divider;
    public static Color Shadow     => ThemeManager.Current.Shadow;
    public static Color Sel        => ThemeManager.Current.Sel;
    public static Color SelHot     => ThemeManager.Current.SelHot;
    public static Color HoverBg    => ThemeManager.Current.HoverBg;
    public static Color BtnFace    => ThemeManager.Current.BtnFace;
    public static Color BtnHot     => ThemeManager.Current.BtnHot;
    public static Color MenuBg     => ThemeManager.Current.MenuBg;

    // ---- Text ----
    public static Color Text       => ThemeManager.Current.Text;
    public static Color TextHi     => ThemeManager.Current.TextHi;
    public static Color Muted      => ThemeManager.Current.Muted;
    public static Color Dim        => ThemeManager.Current.Dim;

    // ---- Accents ----
    public static Color Accent     => ThemeManager.Current.Accent;
    public static Color AccentHot  => ThemeManager.Current.AccentHot;
    public static Color AccentDown => ThemeManager.Current.AccentDown;
    public static Color OnAccent   => ThemeManager.Current.OnAccent;
    public static Color AccentSoft => ThemeManager.Current.AccentSoft;
    public static Color FocusRing  => ThemeManager.Current.FocusRing;
    public static Color Accent2    => ThemeManager.Current.Accent2;
    public static Color Accent2Hot => ThemeManager.Current.Accent2Hot;

    // ---- Status / severity ----
    public static Color Safe       => ThemeManager.Current.Safe;
    public static Color SafeBg     => ThemeManager.Current.SafeBg;
    public static Color Warning    => ThemeManager.Current.Warning;
    public static Color WarningBg  => ThemeManager.Current.WarningBg;
    public static Color Danger     => ThemeManager.Current.Danger;
    public static Color DangerBg   => ThemeManager.Current.DangerBg;
    public static Color Critical   => ThemeManager.Current.Critical;
    public static Color CriticalBg => ThemeManager.Current.CriticalBg;
    public static Color InfoBg     => ThemeManager.Current.InfoBg;

    // ---- Tree / node semantics ----
    public static Color NodeGreen  => ThemeManager.Current.NodeGreen;
    public static Color NodeBlue   => ThemeManager.Current.NodeBlue;
    public static Color NodeCyan   => ThemeManager.Current.NodeCyan;
    public static Color NodeGray   => ThemeManager.Current.NodeGray;
    public static Color NodeBrown  => ThemeManager.Current.NodeBrown;
    public static Color NodeRed    => ThemeManager.Current.NodeRed;
    public static Color NodeText   => ThemeManager.Current.NodeText;
    public static Color NodeWarn   => ThemeManager.Current.NodeWarn;
    public static Color NodePurple => ThemeManager.Current.NodePurple;

    /// <summary>Linear blend between two colours (t=0 → a, t=1 → b). Used by the custom controls.</summary>
    public static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0d, 1d);
        return Color.FromArgb(
            (int)Math.Round(a.A + (b.A - a.A) * t),
            (int)Math.Round(a.R + (b.R - a.R) * t),
            (int)Math.Round(a.G + (b.G - a.G) * t),
            (int)Math.Round(a.B + (b.B - a.B) * t));
    }

    // ---- Typography ----
    private static bool HasFam(string name)
    {
        foreach (var f in FontFamily.Families)
            if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static readonly bool _varText  = HasFam("Segoe UI Variable Text");
    private static readonly bool _cascadia = HasFam("Cascadia Mono") || HasFam("Cascadia Code");
    private static readonly string _uiFam  = _varText ? "Segoe UI Variable Text" : "Segoe UI";
    private static readonly string _monoFam = HasFam("Cascadia Mono") ? "Cascadia Mono" : HasFam("Cascadia Code") ? "Cascadia Code" : "Consolas";

    public static readonly Font UIFont       = new(_uiFam, 10F);
    public static readonly Font SmallFont    = new(_uiFam, 9F);
    public static readonly Font GridFont     = new(_uiFam, 9.5F);
    public static readonly Font NameFont     = new(_uiFam, 10F, FontStyle.Bold);
    public static readonly Font HdrFont      = new(_uiFam, 10.5F, FontStyle.Bold);
    public static readonly Font TitleFont    = new(_uiFam, 18F, FontStyle.Bold);
    public static readonly Font CardTitleFont = new(_uiFam, 11F, FontStyle.Bold);
    public static readonly Font StatFont     = new(_uiFam, 22F, FontStyle.Bold);
    public static readonly Font BadgeFont    = new(_uiFam, 8.5F, FontStyle.Bold);
    public static readonly Font MonoFont     = new(_monoFam, 9.5F);
    public static readonly Font MonoSmall    = new(_monoFam, 9F);

    public static Func<TreeNode, bool>? LazyGlyph;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private static Icon? _appIcon;
    private static bool _appIconTried;

    public static Icon? AppIcon
    {
        get
        {
            if (!_appIconTried)
            {
                _appIconTried = true;
                try
                {
                    using var s = typeof(Ui).Assembly.GetManifestResourceStream("app.ico");
                    if (s != null) _appIcon = new Icon(s);
                }
                catch { _appIcon = null; }
            }
            return _appIcon;
        }
    }

    // ---- Brand accents (kept for compatibility; the gradient brand language is retired) ----
    public static Color BrandCyan   => Accent;
    public static Color BrandViolet => Accent;

    private static Bitmap? _brandBitmap;
    private static bool _brandTried;

    /// <summary>Embedded BIOSAnything logo (brand.png). Legacy — the new shell paints an accent app mark instead.</summary>
    public static Bitmap? BrandBitmap
    {
        get
        {
            if (!_brandTried)
            {
                _brandTried = true;
                try
                {
                    using var s = typeof(Ui).Assembly.GetManifestResourceStream("brand.png");
                    if (s != null)
                        using (var tmp = new Bitmap(s))
                            _brandBitmap = new Bitmap(tmp, new Size(256, 256));
                }
                catch { _brandBitmap = null; }
            }
            return _brandBitmap;
        }
    }

    /// <summary>Legacy brand brush. Retired gradient; returns a solid accent brush for any old call site.</summary>
    public static SolidBrush BrandBrush(int width) => new(Accent);

    /// <summary>Applies the active palette to a form/dialog and keeps the title bar in sync with the theme.</summary>
    public static void DarkForm(Form f)
    {
        f.BackColor = Bg;
        f.ForeColor = Text;
        f.Font = UIFont;
        if (AppIcon != null) f.Icon = AppIcon;

        void ApplyDwm()
        {
            int dark = ThemeManager.IsDark ? 1 : 0;
            if (DwmSetWindowAttribute(f.Handle, 20, ref dark, 4) != 0)
                DwmSetWindowAttribute(f.Handle, 19, ref dark, 4);
        }

        if (f.IsHandleCreated) ApplyDwm();
        f.HandleCreated += (_, _) => ApplyDwm();
        f.Shown += (_, _) => ApplyDwm();
    }

    public static (Color Fg, Color Bg, string Label) SeverityColors(SecuritySeverity sev) => sev switch
    {
        SecuritySeverity.CriticalBrickRisk => (Critical, CriticalBg, "CRITICAL"),
        SecuritySeverity.Danger            => (Danger, DangerBg, "DANGER"),
        SecuritySeverity.Warning           => (Warning, WarningBg, "WARNING"),
        _                                  => (Accent, InfoBg, "INFO"),
    };

    // ---- ToolStrips ----

    public static T DarkBar<T>(T ts) where T : ToolStrip
    {
        ts.Renderer = new DarkRenderer();
        ts.BackColor = Bar;
        ts.ForeColor = Text;
        ts.Font = UIFont;
        if (ts is StatusStrip ss) ss.SizingGrip = false;
        foreach (ToolStripItem it in ts.Items) DarkItem(it);
        return ts;
    }

    public static void DarkItem(ToolStripItem it)
    {
        it.ForeColor = Text;
        if (it is ToolStripMenuItem m)
            foreach (ToolStripItem sub in m.DropDownItems) DarkItem(sub);
        if (it is ToolStripControlHost h && h.Control is TextBox tb) DarkText(tb);
    }

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color ToolStripGradientBegin => Bar;
        public override Color ToolStripGradientMiddle => Bar;
        public override Color ToolStripGradientEnd => Bar;
        public override Color ToolStripBorder => Hair;
        public override Color ToolStripContentPanelGradientBegin => Bar;
        public override Color ToolStripContentPanelGradientEnd => Bar;
        public override Color ToolStripDropDownBackground => MenuBg;
        public override Color ImageMarginGradientBegin => MenuBg;
        public override Color ImageMarginGradientMiddle => MenuBg;
        public override Color ImageMarginGradientEnd => MenuBg;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Hair;
        public override Color MenuItemSelected => Sel;
        public override Color MenuItemSelectedGradientBegin => Sel;
        public override Color MenuItemSelectedGradientEnd => Sel;
        public override Color MenuItemPressedGradientBegin => SelHot;
        public override Color MenuItemPressedGradientMiddle => SelHot;
        public override Color MenuItemPressedGradientEnd => SelHot;
        public override Color ButtonPressedGradientBegin => Sel;
        public override Color ButtonPressedGradientMiddle => Sel;
        public override Color ButtonPressedGradientEnd => Sel;
        public override Color ButtonSelectedGradientBegin => BtnHot;
        public override Color ButtonSelectedGradientMiddle => BtnHot;
        public override Color ButtonSelectedGradientEnd => BtnHot;
        public override Color SeparatorDark => Hair;
        public override Color SeparatorLight => Hair;
    }

    private sealed class DarkRenderer : ToolStripProfessionalRenderer
    {
        public DarkRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(Hair);
            e.Graphics.DrawLine(pen, 0, e.ToolStrip.Height - 1, e.ToolStrip.Width, e.ToolStrip.Height - 1);
        }
    }

    // ---- Owner-drawn themed TreeView ----

    private sealed class TreeHover { public TreeNode? Node; }
    private static readonly ConditionalWeakTable<TreeView, TreeHover> _hovers = new();

    public static T DarkTree<T>(T tv) where T : TreeView
    {
        tv.BackColor = Panel;
        tv.ForeColor = NodeText;
        tv.BorderStyle = BorderStyle.None;
        tv.HideSelection = false;
        tv.DrawMode = TreeViewDrawMode.OwnerDrawAll;
        tv.ItemHeight = 24;
        tv.FullRowSelect = true;
        tv.ShowLines = false;
        tv.ShowPlusMinus = false;
        tv.ShowRootLines = false;
        EnableDoubleBuffer(tv);
        tv.DrawNode += TreeDrawNode;
        tv.MouseMove += TreeHoverMove;
        tv.MouseLeave += (_, _) => TreeHoverSet(tv, null);
        return tv;
    }

    private static void TreeHoverSet(TreeView tv, TreeNode? n)
    {
        var st = _hovers.GetValue(tv, _ => new TreeHover());
        if (ReferenceEquals(st.Node, n)) return;
        var old = st.Node;
        st.Node = n;
        if (old != null) tv.Invalidate(new Rectangle(0, old.Bounds.Y, tv.ClientSize.Width, old.Bounds.Height));
        if (n != null) tv.Invalidate(new Rectangle(0, n.Bounds.Y, tv.ClientSize.Width, n.Bounds.Height));
    }

    private static void TreeHoverMove(object? s, MouseEventArgs e)
    {
        var tv = (TreeView)s!;
        TreeHoverSet(tv, tv.GetNodeAt(e.Location));
    }

    private static void TreeDrawNode(object? s, DrawTreeNodeEventArgs e)
    {
        if (e.Node == null) return;
        var tv = (TreeView)s!;
        var g = e.Graphics;
        bool sel = (e.State & TreeNodeStates.Selected) != 0;
        bool hov = !sel && _hovers.TryGetValue(tv, out var hs) && ReferenceEquals(hs.Node, e.Node);
        int rowY = e.Bounds.Y, rowH = e.Bounds.Height;
        if (rowH <= 0) return;

        using (var b = new SolidBrush(sel ? AccentSoft : hov ? HoverBg : tv.BackColor))
            g.FillRectangle(b, 0, rowY, tv.ClientSize.Width, rowH);
        if (sel)
            using (var ab = new SolidBrush(Accent))
                g.FillRectangle(ab, 0, rowY, 3, rowH);

        int nodeX = e.Node.Bounds.X;
        Color fg = sel ? TextHi : (e.Node.ForeColor.IsEmpty ? tv.ForeColor : e.Node.ForeColor);
        var tr = new Rectangle(nodeX + 2, rowY, Math.Max(8, tv.ClientSize.Width - nodeX - 6), rowH);
        TextRenderer.DrawText(g, e.Node.Text, e.Node.NodeFont ?? tv.Font, tr, fg,
            TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine |
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        bool hasKids = e.Node.Nodes.Count > 0 || (LazyGlyph?.Invoke(e.Node) ?? false);
        if (hasKids)
        {
            int cx = Math.Max(9, nodeX - 10);
            int cy = rowY + rowH / 2;
            var oldSmooth = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(sel ? Accent : Muted, 1.5F);
            Point[] pts = e.Node.IsExpanded
                ? [new Point(cx - 4, cy - 2), new Point(cx, cy + 2), new Point(cx + 4, cy - 2)]
                : [new Point(cx - 2, cy - 4), new Point(cx + 2, cy), new Point(cx - 2, cy + 4)];
            g.DrawLines(pen, pts);
            g.SmoothingMode = oldSmooth;
        }
    }

    // ---- DataGridView ----

    public static void EnableDoubleBuffer(Control c)
    {
        typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(c, true);
    }

    public static T DarkGrid<T>(T g) where T : DataGridView
    {
        EnableDoubleBuffer(g);
        g.EnableHeadersVisualStyles = false;
        g.BackgroundColor = Panel;
        g.GridColor = Hair;
        g.BorderStyle = BorderStyle.None;
        g.Font = GridFont;
        g.RowHeadersVisible = false;
        g.AllowUserToAddRows = false;
        g.AllowUserToDeleteRows = false;
        g.AllowUserToResizeRows = false;
        g.ReadOnly = true;
        g.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        g.MultiSelect = false;
        g.RowTemplate.Height = 30;
        g.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        g.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = PanelAlt,
            ForeColor = Muted,
            Font = HdrFont,
            Alignment = DataGridViewContentAlignment.MiddleLeft,
            SelectionBackColor = PanelAlt,
            SelectionForeColor = Muted,
            Padding = new Padding(8, 0, 8, 0),
        };
        g.ColumnHeadersHeight = 34;
        g.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        g.Paint += (_, pe) =>
        {
            using var top = new SolidBrush(Border);
            pe.Graphics.FillRectangle(top, 0, 0, g.Width, 1);
            if (!g.ColumnHeadersVisible || g.ColumnHeadersHeight <= 0) return;
            using var h = new SolidBrush(Hair);
            pe.Graphics.FillRectangle(h, 0, g.ColumnHeadersHeight - 1, g.Width, 1);
        };
        g.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Panel,
            ForeColor = Text,
            SelectionBackColor = AccentSoft,
            SelectionForeColor = TextHi,
            Font = GridFont,
            Alignment = DataGridViewContentAlignment.MiddleLeft,
            Padding = new Padding(8, 0, 8, 0),
        };
        g.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = PanelAlt,
            ForeColor = Text,
            SelectionBackColor = AccentSoft,
            SelectionForeColor = TextHi,
        };
        return g;
    }

    public static DataGridViewTextBoxColumn GridCol(string header, int width, bool fill = false) => new()
    {
        HeaderText = header,
        Width = width,
        MinimumWidth = Math.Min(width, 40),
        SortMode = DataGridViewColumnSortMode.NotSortable,
        AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
        FillWeight = fill ? 100 : 10,
    };

    // ---- Inputs & Buttons ----

    public static T DarkText<T>(T tb) where T : TextBox
    {
        tb.BackColor = Input;
        tb.ForeColor = Text;
        tb.BorderStyle = BorderStyle.FixedSingle;
        tb.Font = UIFont;
        return tb;
    }

    public static ComboBox DarkCombo(ComboBox cb)
    {
        cb.BackColor = Input;
        cb.ForeColor = Text;
        cb.FlatStyle = FlatStyle.Flat;
        cb.Font = UIFont;
        cb.DropDownStyle = ComboBoxStyle.DropDownList;
        return cb;
    }

    public static CheckBox DarkCheck(CheckBox cb)
    {
        cb.ForeColor = Text;
        cb.BackColor = Color.Transparent;
        cb.Font = UIFont;
        cb.AutoSize = true;
        return cb;
    }

    public static Panel WrapFrame(Control c, Color? borderColor = null)
    {
        var p = new Panel { BackColor = borderColor ?? Border, Padding = new Padding(1) };
        p.Margin = c.Margin;
        c.Margin = Padding.Empty;
        if (c is TextBox tb) tb.BorderStyle = BorderStyle.None;
        p.Controls.Add(c);
        c.Dock = DockStyle.Fill;
        return p;
    }

    public const int BtnRadius = 6;

    public static GraphicsPath RoundedPath(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        int d = radius * 2;
        if (d <= 0 || r.Width < d || r.Height < d) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static Button DarkButton(this Button b, bool primary = false)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = primary ? AccentHot : BtnHot;
        b.FlatAppearance.MouseDownBackColor = primary ? AccentDown : Sel;
        b.BackColor = primary ? Accent : BtnFace;
        b.ForeColor = primary ? OnAccent : Text;
        b.Font = primary ? NameFont : UIFont;
        b.Cursor = Cursors.Hand;
        b.Height = Math.Max(b.Height, primary ? 36 : 34);
        AttachRoundedRegion(b, BtnRadius);
        return b;
    }

    public static Button AccentButton(this Button b, Color face, Color hot, Color fore)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = hot;
        b.FlatAppearance.MouseDownBackColor = Mix(face, Color.Black, 0.15);
        b.BackColor = face;
        b.ForeColor = fore;
        b.Font = NameFont;
        b.Cursor = Cursors.Hand;
        AttachRoundedRegion(b, BtnRadius);
        return b;
    }

    private static void AttachRoundedRegion(Control c, int radius)
    {
        void Shape()
        {
            if (c.Width < 4 || c.Height < 4) return;
            using var p = RoundedPath(new Rectangle(0, 0, c.Width, c.Height), radius);
            var old = c.Region;
            c.Region = new Region(p);
            old?.Dispose();
        }
        c.SizeChanged += (_, _) => Shape();
        Shape();
    }

    /// <summary>
    /// Executes an asynchronous UI operation safely, guaranteeing that neither background
    /// nor post-await UI exceptions can escape an <c>async void</c> boundary and crash WinForms.
    /// </summary>
    public static async void RunSafeAsync(Control owner, Func<Task> work, Action<Exception>? onError = null)
    {
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            if (onError == null || owner.IsDisposed || owner.Disposing) return;
            try
            {
                if (owner.InvokeRequired)
                {
                    if (owner.IsHandleCreated)
                        owner.BeginInvoke(() => { if (!owner.IsDisposed && !owner.Disposing) onError(ex); });
                }
                else
                {
                    onError(ex);
                }
            }
            catch { /* swallow secondary disposal exceptions */ }
        }
    }

    // ---- Legacy custom studio controls (restyled for both themes; GUI-2/3 replace most uses) ----

    public sealed class PaneHeader : Control
    {
        private string _title = "";
        private string _status = "";
        private Color _accent = Ui.Accent;

        public string Title { get => _title; set { _title = value ?? ""; Invalidate(); } }
        public string Status { get => _status; set { _status = value ?? ""; Invalidate(); } }
        public Color Accent { get => _accent; set { _accent = value; Invalidate(); } }

        public PaneHeader()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = PanelAlt;
            Height = 32;
            Font = HdrFont;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            const int d = 7;
            var oldSmooth = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(_accent))
                g.FillEllipse(b, 10, (Height - d) / 2f, d, d);
            g.SmoothingMode = oldSmooth;

            int statusW = 0;
            if (!string.IsNullOrEmpty(_status))
            {
                var sz = TextRenderer.MeasureText(g, _status, SmallFont, new Size(4096, Height),
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                statusW = Math.Min(Math.Max(0, Width - 80), sz.Width + 4);
                TextRenderer.DrawText(g, _status, SmallFont, new Rectangle(Width - statusW - 8, 0, statusW, Height), Dim,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }

            TextRenderer.DrawText(g, _title, Font, new Rectangle(25, 0, Math.Max(10, Width - 35 - statusW), Height), Ui.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

            using var pen = new Pen(Hair);
            g.DrawLine(pen, 0, Height - 1, Width - 1, Height - 1);
        }
    }

    /// <summary>
    /// Compact rounded pill badge for Security Audit status, BootGuard profile, or pending counts.
    /// </summary>
    public sealed class StatusPill : Control
    {
        private string _label = "";
        private Color _pillBg = InfoBg;
        private Color _pillFg = Accent;
        private Color _dotColor = Accent;
        private bool _hover;

        public string Label
        {
            get => _label;
            set { _label = value ?? ""; AutoResizeWidth(); Invalidate(); }
        }

        public StatusPill()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Height = 24;
            Width = 110;
            Font = BadgeFont;
            BackColor = Bar;
            SetStyle(ControlStyles.SupportsTransparentBackColor, true);
        }

        public void SetStyleColors(Color fg, Color bg, Color? dot = null, string? label = null)
        {
            _pillFg = fg;
            _pillBg = bg;
            _dotColor = dot ?? fg;
            if (label != null) _label = label;
            AutoResizeWidth();
            Invalidate();
        }

        public void AutoResizeWidth()
        {
            var sz = TextRenderer.MeasureText(_label, Font, new Size(600, Height), TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            Width = Math.Clamp(sz.Width + 28, 64, 340);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(UiPaint.Backdrop(this));
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var r = new Rectangle(1, 1, Width - 3, Height - 3);
            using var path = RoundedPath(r, Math.Min(11, r.Height / 2));
            Color fill = _hover && Cursor == Cursors.Hand
                ? Mix(_pillBg, _pillFg, 0.10)
                : _pillBg;
            using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            using (var pen = new Pen(Color.FromArgb(110, _pillFg), 1f)) g.DrawPath(pen, path);

            const int d = 6;
            using (var db = new SolidBrush(_dotColor))
                g.FillEllipse(db, 9, (Height - d) / 2f, d, d);

            TextRenderer.DrawText(g, _label, Font, new Rectangle(19, 0, Math.Max(8, Width - 24), Height), _pillFg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>
    /// Dashboard metric card showing a prominent statistic, title, and subtitle (legacy control, restyled).
    /// </summary>
    public sealed class StatCard : Control
    {
        private string _title = "";
        private string _value = "—";
        private string _sub = "";
        private Color _accent = Ui.Accent;
        private bool _hover;

        public string Title { get => _title; set { _title = value ?? ""; Invalidate(); } }
        public string Value { get => _value; set { _value = value ?? ""; Invalidate(); } }
        public string Sub { get => _sub; set { _sub = value ?? ""; Invalidate(); } }
        public Color Accent { get => _accent; set { _accent = value; Invalidate(); } }

        public StatCard()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Panel;
            Size = new Size(180, 96);
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(UiPaint.Backdrop(this));
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var r = new Rectangle(1, 1, Width - 3, Height - 3);
            using var path = RoundedPath(r, 10);
            using (var b = new SolidBrush(_hover ? CardHover : Card)) g.FillPath(b, path);
            using (var pen = new Pen(_hover ? Mix(_accent, Border, 0.35) : Border, 1f)) g.DrawPath(pen, path);

            // Top accent stripe
            using (var ab = new SolidBrush(_accent))
                g.FillRectangle(ab, 14, 1, Math.Min(40, Width - 28), 3);

            TextRenderer.DrawText(g, _title, SmallFont, new Rectangle(14, 12, Width - 28, 18), Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

            TextRenderer.DrawText(g, _value, StatFont, new Rectangle(14, 30, Width - 28, 34), TextHi,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

            if (!string.IsNullOrEmpty(_sub))
            {
                TextRenderer.DrawText(g, _sub, SmallFont, new Rectangle(14, 66, Width - 28, 20), Dim,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }
        }
    }
}

/// <summary>Layout constants from the design brief (§1.3). Spacing scale 4/8/12/16/24.</summary>
public static class UiMetrics
{
    public const int PadXl = 24;
    public const int PadLg = 16;
    public const int PadMd = 12;
    public const int PadSm = 8;
    public const int PadXs = 4;

    public const int RadiusCard = 10;
    public const int RadiusControl = 6;
    public const int RadiusChip = 999;

    public const int ButtonHeight = 34;
    public const int ButtonSmallHeight = 28;
    public const int ChipHeight = 24;
    public const int NavItemHeight = 42;
    public const int TopBarHeight = 56;
    public const int ActionToolbarHeight = 48;
    public const int StatusBarHeight = 30;
    public const int NavRailWidth = 216;
    public const int MaxContentWidth = 1240;
}
