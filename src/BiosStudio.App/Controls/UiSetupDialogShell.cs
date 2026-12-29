using BiosStudio.App.Theme;

namespace BiosStudio.App.Controls;

/// <summary>
/// Dialog header bar (design brief §4.7): Bar surface, 13pt bold title + muted subtitle, bottom hairline.
/// Pair with <see cref="UiDialogShell.Footer"/> for the bottom action bar.
/// </summary>
public sealed class UiDialogHeader : Control
{
    private string _title = "";
    private string _subtitle = "";
    private string? _glyph;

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

    /// <summary>Optional 20px accent glyph drawn before the title.</summary>
    public string? Glyph
    {
        get => _glyph;
        set { _glyph = value; Invalidate(); }
    }

    public UiDialogHeader()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Ui.Bar;
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
        UpdateMetrics();
    }

    private static int TitleHeight => TextRenderer.MeasureText("Ag", UiDialogShell.TitleFont).Height;
    private static int SubHeight => TextRenderer.MeasureText("Ag", Ui.SmallFont).Height;

    private void UpdateMetrics()
    {
        int h = UiScale.Px(this, 14) + TitleHeight + (string.IsNullOrEmpty(_subtitle) ? 0 : 2 + SubHeight) + UiScale.Px(this, 12);
        if (Height != h) Height = h;
        AccessibleName = _title;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Ui.Bar);
        int padX = UiScale.Px(this, 20);
        int x = padX;
        if (!string.IsNullOrEmpty(_glyph))
        {
            int icon = UiScale.Px(this, 20);
            UiIcons.Paint(g, _glyph, new Rectangle(padX, (Height - icon) / 2 - (string.IsNullOrEmpty(_subtitle) ? 0 : 4), icon, icon), Ui.Accent);
            x += icon + UiScale.Px(this, 10);
        }
        int th = TitleHeight;
        int top = UiScale.Px(this, 14);
        TextRenderer.DrawText(g, _title, UiDialogShell.TitleFont, new Rectangle(x, top, Math.Max(10, Width - x - padX), th), Ui.TextHi,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if (!string.IsNullOrEmpty(_subtitle))
        {
            TextRenderer.DrawText(g, _subtitle, Ui.SmallFont, new Rectangle(x, top + th + 2, Math.Max(10, Width - x - padX), SubHeight), Ui.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
        using var pen = new Pen(Ui.Border);
        g.DrawLine(pen, 0, Height - 1, Width, Height - 1);
    }
}

/// <summary>Shared shell pieces for the v2 modal dialogs (header bar, content panel, bottom action bar).</summary>
public static class UiDialogShell
{
    /// <summary>Dialog title font (13pt bold, brief §4.7).</summary>
    public static readonly Font TitleFont = new(Ui.UIFont.FontFamily, 13F, FontStyle.Bold);

    /// <summary>Header bar (docked top).</summary>
    public static UiDialogHeader Header(string title, string subtitle = "", string? glyph = null) =>
        new() { Title = title, Subtitle = subtitle, Glyph = glyph, Dock = DockStyle.Top };

    /// <summary>
    /// Bottom action bar (docked bottom, Bar surface, top hairline). Add secondary/left actions to
    /// <paramref name="left"/> and the dialog actions to <paramref name="right"/> in visual order
    /// (primary first, Cancel/Close last so it ends up rightmost — Windows convention).
    /// </summary>
    public static Panel Footer(out FlowLayoutPanel left, out FlowLayoutPanel right)
    {
        var bar = new Panel { Dock = DockStyle.Bottom, Height = 64, BackColor = Ui.Bar, Padding = new Padding(20, 13, 20, 13) };
        bar.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Border);
            e.Graphics.DrawLine(pen, 0, 0, bar.Width, 0);
        };
        left = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Ui.Bar,
            Margin = Padding.Empty,
        };
        right = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Ui.Bar,
            Margin = Padding.Empty,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
        };
        bar.Controls.Add(right);
        bar.Controls.Add(left);
        return bar;
    }

    /// <summary>Content host: Bg surface with the brief's 20px padding.</summary>
    public static Panel Content() => new() { Dock = DockStyle.Fill, BackColor = Ui.Bg, Padding = new Padding(20) };

    /// <summary>Adds a right-hand gap to a footer button.</summary>
    public static T WithRightGap<T>(this T c, int gap = 8) where T : Control
    {
        c.Margin = new Padding(0, 0, UiScale.Px(c, gap), 0);
        return c;
    }
}
