using System.Drawing.Drawing2D;
using BiosStudio.App.Theme;

namespace BiosStudio.App.Controls;

/// <summary>
/// v2 page header (design brief §4): 18pt bold title + optional one-line muted subtitle.
/// Sits inside each workspace view above the card layout; text is single-line with ellipsis + tooltip.
/// </summary>
public sealed class UiPageHeader : Control
{
    private string _title = "";
    private string _subtitle = "";

    public string Title
    {
        get => _title;
        set { _title = value ?? ""; UpdateMetrics(); Invalidate(); }
    }

    public string Subtitle
    {
        get => _subtitle;
        set { _subtitle = value ?? ""; UpdateMetrics(); Invalidate(); }
    }

    private const int Gap = 4;

    public UiPageHeader()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
        UpdateMetrics();
    }

    private static int TitleHeight => TextRenderer.MeasureText("Ag", Ui.TitleFont).Height;
    private static int SubHeight => TextRenderer.MeasureText("Ag", Ui.SmallFont).Height;

    private void UpdateMetrics()
    {
        int h = TitleHeight + (string.IsNullOrEmpty(_subtitle) ? 0 : Gap + SubHeight);
        if (h > 0 && Height != h) Height = h;
        AccessibleName = _title;
        UiTip.Set(this, string.IsNullOrEmpty(_subtitle) ? _title : _title + " — " + _subtitle);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        int th = TitleHeight;
        TextRenderer.DrawText(g, _title, Ui.TitleFont, new Rectangle(0, 0, Width, th), Ui.TextHi,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if (!string.IsNullOrEmpty(_subtitle))
        {
            TextRenderer.DrawText(g, _subtitle, Ui.SmallFont, new Rectangle(0, th + Gap, Width, SubHeight), Ui.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }
}

/// <summary>
/// Segmented pill tab strip (design brief §4.5): rounded track holding Ghost pills with the active pill in
/// Accent (Primary). Keeps an index-based API so views can switch pages and update counts on tab labels.
/// </summary>
public sealed class UiPillTabs : Panel
{
    private readonly Panel _track = new();
    private readonly List<UiButton> _buttons = new();
    private int _selected = -1;
    private bool _inLayout;

    public event EventHandler? SelectedIndexChanged;

    public int Count => _buttons.Count;

    public int SelectedIndex
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            ApplySelectionStyles();
            Invalidate();
        }
    }

    public UiPillTabs()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Padding = Padding.Empty;
        Height = UiScale.Px(this, 48);
        TabStop = false;
        AccessibleRole = AccessibleRole.PageTabList;

        _track.BackColor = Ui.Mix(Ui.PanelAlt, Ui.Bg, 0.65);
        _track.Dock = DockStyle.Fill;
        _track.Margin = Padding.Empty;
        _track.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Border);
            var r = new Rectangle(0, 0, Math.Max(1, _track.Width - 1), Math.Max(1, _track.Height - 1));
            using var path = Ui.RoundedPath(r, UiScale.Px(_track, 10));
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawPath(pen, path);
        };
        Controls.Add(_track);
    }

    /// <summary>Appends a pill tab; text uses "&amp;&amp;" for a literal ampersand (mnemonics stay supported).</summary>
    public UiButton AddTab(string text)
    {
        int idx = _buttons.Count;
        var b = new UiButton
        {
            Text = text ?? "",
            Variant = UiButtonVariant.Ghost,
            AutoFit = true,
            TabStop = true,
            Margin = Padding.Empty,
            AccessibleName = "Tab: " + (text ?? "").Replace("&&", "&"),
        };
        b.Click += (_, _) =>
        {
            if (SelectedIndex == idx) return;
            SelectedIndex = idx;
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        };
        _buttons.Add(b);
        b.TabIndex = idx;
        _track.Controls.Add(b);
        PerformLayout();
        return b;
    }

    public string GetTabText(int index) => index >= 0 && index < _buttons.Count ? _buttons[index].Text : "";

    /// <summary>Updates a tab label (e.g. item counts) and re-fits the pill width.</summary>
    public void SetTabText(int index, string text)
    {
        if (index < 0 || index >= _buttons.Count) return;
        var b = _buttons[index];
        string t = text ?? "";
        if (b.Text == t) return;
        b.Text = t;
        b.AccessibleName = "Tab: " + t.Replace("&&", "&");
        b.FitWidth();
        PerformLayout();
        Invalidate();
    }

    public UiButton GetTabButton(int index) => _buttons[index];

    private void ApplySelectionStyles()
    {
        for (int i = 0; i < _buttons.Count; i++)
            _buttons[i].Variant = i == _selected ? UiButtonVariant.Primary : UiButtonVariant.Ghost;
        PerformLayout();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_inLayout) return;
        _inLayout = true;
        try
        {
            int inset = UiScale.Px(this, 5);
            int h = Math.Max(UiScale.Px(this, 26), _track.Height - inset * 2);
            int gap = UiScale.Px(this, 4);
            int x = inset;
            foreach (var b in _buttons)
            {
                b.SetBounds(x, Math.Max(inset, (_track.Height - h) / 2), b.Width, h);
                x += b.Width + gap;
            }
            if (_track.Width > 8 && _track.Height > 8)
            {
                using var path = Ui.RoundedPath(new Rectangle(0, 0, _track.Width, _track.Height), UiScale.Px(_track, 10));
                var old = _track.Region;
                _track.Region = new Region(path);
                old?.Dispose();
            }
        }
        finally
        {
            _inLayout = false;
        }
    }
}

/// <summary>
/// Two-column metadata table: fixed-width right-aligned muted label column + wrapping value column
/// (design brief §4.3/§4.4). Rows are rebuilt by callers; values wrap to the column width, never clip.
/// </summary>
public sealed class UiMetaTable : TableLayoutPanel
{
    private readonly int _labelWidth;
    private readonly List<Label> _valueLabels = new();
    private bool _inLayout;

    public UiMetaTable(int labelWidth = 116)
    {
        _labelWidth = labelWidth;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ColumnCount = 2;
        RowCount = 0;
        Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Margin = Padding.Empty;
        Padding = Padding.Empty;
        BackColor = Color.Transparent;
        ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UiScale.Px(this, labelWidth)));
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    public int LabelWidth => _labelWidth;

    public void ClearRows()
    {
        SuspendLayout();
        // Controls.Clear() only detaches children; each label owns a native window handle, so the
        // detached rows must be disposed explicitly or every refresh leaks HWND/USER handles.
        var old = Controls.Cast<Control>().ToList();
        Controls.Clear();
        _valueLabels.Clear();
        RowStyles.Clear();
        RowCount = 0;
        foreach (var c in old)
        {
            try { c.Dispose(); }
            catch { /* teardown */ }
        }
        ResumeLayout();
    }

    /// <summary>Appends a label/value row and returns the value label (wraps at the value column width).</summary>
    public Label AddRow(string label, string value, bool mono = false, Color? valueColor = null)
    {
        SuspendLayout();
        int r = RowCount;
        RowCount = r + 1;
        RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var l = new Label
        {
            Text = label ?? "",
            Font = Ui.SmallFont,
            ForeColor = Ui.Muted,
            AutoSize = true,
            TextAlign = ContentAlignment.TopRight,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            Margin = new Padding(0, 5, 12, 5),
            UseMnemonic = false,
        };
        var v = new Label
        {
            Text = value ?? "",
            Font = mono ? Ui.MonoSmall : Ui.UIFont,
            ForeColor = valueColor ?? Ui.Text,
            AutoSize = true,
            Anchor = AnchorStyles.Top | AnchorStyles.Left,
            Margin = new Padding(0, 3, 0, 5),
            UseMnemonic = false,
        };
        int w = ValueWidth;
        if (w > 0) v.MaximumSize = new Size(w, 0);
        Controls.Add(l, 0, r);
        Controls.Add(v, 1, r);
        _valueLabels.Add(v);
        ResumeLayout();
        return v;
    }

    private int ValueWidth
    {
        get
        {
            int lw = RowCount > 0 ? (int)ColumnStyles[0].Width : UiScale.Px(this, _labelWidth);
            int w = Width - lw - 4;
            return w > 40 ? w : 0;
        }
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        if (_inLayout)
        {
            base.OnLayout(levent);
            return;
        }
        _inLayout = true;
        try
        {
            int w = ValueWidth;
            if (w > 0)
            {
                foreach (var v in _valueLabels)
                    if (v.MaximumSize.Width != w) v.MaximumSize = new Size(w, 0);
            }
            base.OnLayout(levent);
        }
        finally
        {
            _inLayout = false;
        }
    }
}

/// <summary>Small shared factories used by the v2 view layouts (labels, wrapped flows, toggles).</summary>
public static class UiSetupUi
{
    /// <summary>
    /// Applies panel minimum sizes and an initial splitter distance once the SplitContainer has a real size.
    /// Order matters: min sizes are only raised after a valid SplitterDistance exists (setting Panel1MinSize or
    /// Panel2MinSize larger than the current SplitterDistance throws InvalidOperationException).
    /// </summary>
    public static void InitSplit(SplitContainer split, int panel1Min, int panel2Min, double ratio, bool horizontal = false)
    {
        bool applied = false;

        void Apply()
        {
            if (applied || split.IsDisposed || split.Disposing) return;
            int total = horizontal ? split.Height : split.Width;
            if (total < 260) return;
            try
            {
                int sw = split.SplitterWidth;
                int min1 = UiScale.Px(split, panel1Min);
                int min2 = UiScale.Px(split, panel2Min);
                int want = Math.Clamp((int)(total * ratio), 25, Math.Max(26, total - 25 - sw));
                if (horizontal) split.SplitterDistance = want;
                else split.SplitterDistance = want;
                int low1 = Math.Min(min1, Math.Min(want, Math.Max(0, total - min2 - sw)));
                if (low1 > 0) split.Panel1MinSize = low1;
                int low2 = Math.Min(min2, Math.Max(0, total - want - sw));
                if (low2 > 0) split.Panel2MinSize = low2;
                int max = total - split.Panel2MinSize - sw;
                if (max > split.Panel1MinSize)
                    split.SplitterDistance = Math.Clamp(want, split.Panel1MinSize, max);
                applied = true;
            }
            catch (InvalidOperationException) { }
            catch (ArgumentOutOfRangeException) { }
            catch (ArgumentException) { }
        }

        split.HandleCreated += (_, _) => Apply();
        split.SizeChanged += (_, _) => Apply();
    }

        /// <summary>
    /// Sets TVS_NOHSCROLL on a TreeView so long node labels clip with the themed ellipsis instead of showing a
    /// horizontal scrollbar (vertical scrolling is unaffected). Applied whenever the tree handle is (re)created.
    /// </summary>
    public static void HideTreeHorizontalScroll(TreeView tv)
    {
        void Apply()
        {
            if (tv.IsDisposed || tv.Disposing || !tv.IsHandleCreated) return;
            try
            {
                long style = (IntPtr.Size == 8 ? GetWindowLongPtr64(tv.Handle, GwlStyle) : new IntPtr(GetWindowLong32(tv.Handle, GwlStyle))).ToInt64();
                if ((style & TvsNoHScroll) != 0) return;
                long updated = style | TvsNoHScroll;
                if (IntPtr.Size == 8) SetWindowLongPtr64(tv.Handle, GwlStyle, new IntPtr(updated));
                else SetWindowLong32(tv.Handle, GwlStyle, (int)updated);
                SetWindowPos(tv.Handle, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpFrameChanged);
            }
            catch { /* styling only */ }
        }
        if (tv.IsHandleCreated) Apply();
        tv.HandleCreated += (_, _) => Apply();
    }

    private const int GwlStyle = -16;
    private const long TvsNoHScroll = 0x8000;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoZOrder = 0x0004, SwpFrameChanged = 0x0020;

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    /// <summary>Muted secondary caption label (wraps when <paramref name="maxWidth"/> is set).</summary>
    public static Label Caption(string text, int maxWidth = 0, bool center = false)
    {
        var l = new Label
        {
            Text = text ?? "",
            Font = Ui.SmallFont,
            ForeColor = Ui.Muted,
            AutoSize = true,
            Margin = Padding.Empty,
            UseMnemonic = false,
        };
        if (maxWidth > 0) l.MaximumSize = new Size(maxWidth, 0);
        if (center) l.TextAlign = ContentAlignment.MiddleCenter;
        return l;
    }

    /// <summary>Right-aligned muted field label for TableLayoutPanel metadata/editor rows.</summary>
    public static Label FieldLabel(string text) => new()
    {
        Text = text ?? "",
        Font = Ui.SmallFont,
        ForeColor = Ui.Muted,
        AutoSize = true,
        TextAlign = ContentAlignment.TopRight,
        Anchor = AnchorStyles.Top | AnchorStyles.Right,
        Margin = new Padding(0, 6, 12, 4),
        UseMnemonic = false,
    };

    /// <summary>Wrapped left-aligned flow host for editor controls inside a TableLayoutPanel cell.</summary>
    public static FlowLayoutPanel FieldFlow()
    {
        var f = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 2, 0, 2),
            Padding = Padding.Empty,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        return f;
    }

    /// <summary>Separator hairline panel (1px, docked).</summary>
    public static Panel Divider() => new() { Dock = DockStyle.Top, Height = 1, BackColor = Ui.Hair };

    /// <summary>Settings a secondary dialog/view button.</summary>
    public static UiButton Secondary(string text, string? glyph = null)
    {
        var b = new UiButton { Text = text, Glyph = glyph, Variant = UiButtonVariant.Secondary, AutoFit = true, Margin = Padding.Empty };
        b.AccessibleName = text.Replace("&&", "&");
        return b;
    }

    /// <summary>Primary dialog/view button.</summary>
    public static UiButton Primary(string text, string? glyph = null)
    {
        var b = new UiButton { Text = text, Glyph = glyph, Variant = UiButtonVariant.Primary, AutoFit = true, Margin = Padding.Empty };
        b.AccessibleName = text.Replace("&&", "&");
        return b;
    }

    /// <summary>Ghost view button.</summary>
    public static UiButton Ghost(string text, string? glyph = null)
    {
        var b = new UiButton { Text = text, Glyph = glyph, Variant = UiButtonVariant.Ghost, AutoFit = true, Margin = Padding.Empty };
        b.AccessibleName = text.Replace("&&", "&");
        return b;
    }
}
