using System.Drawing.Drawing2D;
using BiosStudio.App.Theme;

namespace BiosStudio.App.Controls;

/// <summary>
/// One recipe row in the Patch Studio list: wrapping bold title (up to two lines, full text in the tooltip),
/// risk chip + status chip on the second line, selected = AccentSoft + 3px accent bar, hover = HoverBg.
/// </summary>
public sealed class UiRecipeRow : Control
{
    private const TextFormatFlags TitleFlags =
        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.Top;

    private string _recipeId = "";
    private string _title = "";
    private string _riskLabel = "";
    private UiChipKind _riskKind = UiChipKind.Neutral;
    private string _statusLabel = "";
    private UiChipKind _statusKind = UiChipKind.Neutral;
    private bool _selected;
    private bool _hover;
    private bool _muted;
    private bool _showFocus;

    public string RecipeId => _recipeId;

    public string RecipeName => _title;

    public bool Selected
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; Invalidate(); }
    }

    public bool ShowFocus
    {
        get => _showFocus;
        set { if (_showFocus == value) return; _showFocus = value; Invalidate(); }
    }

    public UiRecipeRow()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor |
                 ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        Cursor = Cursors.Hand;
        BackColor = Color.Transparent;
        Font = Ui.UIFont;
        AccessibleRole = AccessibleRole.ListItem;
    }

    public void SetContent(string recipeId, string title, string riskLabel, UiChipKind riskKind,
        string statusLabel, UiChipKind statusKind, bool muted)
    {
        _recipeId = recipeId ?? "";
        _title = title ?? "";
        _riskLabel = riskLabel ?? "";
        _riskKind = riskKind;
        _statusLabel = statusLabel ?? "";
        _statusKind = statusKind;
        _muted = muted;
        AccessibleName = string.IsNullOrEmpty(_statusLabel)
            ? _title
            : $"{_title} — risk {_riskLabel}, {_statusLabel}";
        AccessibleDescription = _title;
        UiTip.Set(this, _title);
        Invalidate();
    }

    private int PadL => UiScale.Px(this, 15);
    private int PadR => UiScale.Px(this, 12);
    private int PadTop => UiScale.Px(this, 9);
    private int PadBottom => UiScale.Px(this, 9);
    private int ChipH => UiScale.Px(this, UiMetrics.ChipHeight);
    private int ChipGap => UiScale.Px(this, 6);
    private int PadAfterTitle => UiScale.Px(this, 6);

    private bool HasChips => _riskLabel.Length > 0 || _statusLabel.Length > 0;

    private int TitleWidth(int width) => Math.Max(40, width - PadL - PadR);

    private int TitleHeight(int width)
    {
        int tw = TitleWidth(width);
        int line = Ui.NameFont.Height;
        if (_title.Length == 0) return line;
        var sz = TextRenderer.MeasureText(_title, Ui.NameFont, new Size(tw, 4000), TitleFlags);
        return Math.Min(Math.Max(line, sz.Height), line * 2);
    }

    public int MeasureHeight(int width)
    {
        int h = PadTop + TitleHeight(width) + (HasChips ? PadAfterTitle + ChipH : 0) + PadBottom;
        return Math.Max(UiScale.Px(this, 54), h);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        int w = proposedSize.Width > 0 ? proposedSize.Width : Math.Max(120, Width);
        return new Size(w, MeasureHeight(w));
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    private static void DrawChip(Graphics g, Control owner, int x, int y, string text, UiChipKind kind, int height)
    {
        if (string.IsNullOrEmpty(text)) return;
        var (fg, bg) = UiChip.KindColors(kind);
        int padX = UiScale.Px(owner, 8);
        var sz = TextRenderer.MeasureText(g, text, Ui.BadgeFont, new Size(4000, 200),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        int w = Math.Max(UiScale.Px(owner, 26), padX * 2 + sz.Width);
        var r = new Rectangle(x, y, w, height);
        using var path = Ui.RoundedPath(r, height / 2);
        using (var b = new SolidBrush(bg)) g.FillPath(b, path);
        using (var pen = new Pen(Ui.Mix(fg, bg, 0.70))) g.DrawPath(pen, path);
        TextRenderer.DrawText(g, text, Ui.BadgeFont, new Rectangle(r.X, r.Y, r.Width, r.Height), fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int w = Width, h = Height;
        if (_selected)
        {
            using var sb = new SolidBrush(Ui.AccentSoft);
            g.FillRectangle(sb, 0, 0, w, h);
            using var bar = new SolidBrush(Ui.Accent);
            int barInset = UiScale.Px(this, 6);
            g.FillRectangle(bar, 0, barInset, UiScale.Px(this, 3), Math.Max(4, h - barInset * 2));
        }
        else if (_hover && Enabled)
        {
            using var hb = new SolidBrush(Ui.HoverBg);
            g.FillRectangle(hb, 0, 0, w, h);
        }

        int titleH = TitleHeight(w);
        var titleRect = new Rectangle(PadL, PadTop, TitleWidth(w), titleH);
        TextRenderer.DrawText(g, _title, Ui.NameFont, titleRect, _muted ? Ui.Muted : Ui.TextHi, TitleFlags);

        if (HasChips)
        {
            int y = PadTop + titleH + PadAfterTitle;
            int x = PadL;
            if (_riskLabel.Length > 0)
            {
                DrawChip(g, this, x, y, _riskLabel, _riskKind, ChipH);
                var sz = TextRenderer.MeasureText(g, _riskLabel, Ui.BadgeFont, new Size(4000, 200),
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                int padX = UiScale.Px(this, 8);
                x += Math.Max(UiScale.Px(this, 26), padX * 2 + sz.Width) + ChipGap;
            }
            if (_statusLabel.Length > 0)
                DrawChip(g, this, x, y, _statusLabel, _statusKind, ChipH);
        }

        if (_showFocus && _selected)
        {
            var fr = new Rectangle(1, 1, Math.Max(1, w - 3), Math.Max(1, h - 3));
            using var pen = new Pen(Ui.FocusRing, 2f);
            g.DrawRectangle(pen, fr);
        }
    }
}
