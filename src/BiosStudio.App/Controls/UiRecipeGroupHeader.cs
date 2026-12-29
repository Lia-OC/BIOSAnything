using System.Drawing.Drawing2D;
using BiosStudio.App.Theme;

namespace BiosStudio.App.Controls;

/// <summary>Category group header row in the Patch Studio recipe list (category name + counts, muted small text).</summary>
public sealed class UiRecipeGroupHeader : Control
{
    private string _title = "";
    private string _counts = "";
    private bool _active;

    public string Title
    {
        get => _title;
        set { _title = value ?? ""; UpdateA11y(); Invalidate(); }
    }

    public string Counts
    {
        get => _counts;
        set { _counts = value ?? ""; UpdateA11y(); Invalidate(); }
    }

    public bool Active
    {
        get => _active;
        set { _active = value; Invalidate(); }
    }

    public UiRecipeGroupHeader()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Height = UiScale.Px(this, 38);
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
        Font = Ui.SmallFont;
    }

    private void UpdateA11y() => AccessibleName = _counts.Length > 0 ? $"{_title} — {_counts}" : _title;

    public int MeasureHeight(int width) => UiScale.Px(this, 38);

    public override Size GetPreferredSize(Size proposedSize) => new(proposedSize.Width > 0 ? proposedSize.Width : Width, MeasureHeight(Width));

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int top = UiScale.Px(this, 10);
        int dot = UiScale.Px(this, 6);
        using (var db = new SolidBrush(_active ? Ui.Accent : Ui.Dim))
            g.FillEllipse(db, UiScale.Px(this, 12), top + (Ui.SmallFont.Height - dot) / 2f, dot, dot);

        int tx = UiScale.Px(this, 24);
        int capW = 0;
        if (_counts.Length > 0)
        {
            var cs = TextRenderer.MeasureText(g, _counts, Ui.SmallFont, new Size(4000, 200), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            capW = Math.Min(cs.Width + 4, Math.Max(0, (Width - tx) / 2));
            TextRenderer.DrawText(g, _counts, Ui.SmallFont, new Rectangle(Width - capW - UiScale.Px(this, 8), top, capW, Ui.SmallFont.Height + 2),
                Ui.Muted, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
        var tr = new Rectangle(tx, top, Math.Max(0, Width - tx - (capW > 0 ? capW + UiScale.Px(this, 16) : UiScale.Px(this, 8))), Ui.SmallFont.Height + 2);
        TextRenderer.DrawText(g, _title, Ui.SmallFont, tr, Ui.Muted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }
}
