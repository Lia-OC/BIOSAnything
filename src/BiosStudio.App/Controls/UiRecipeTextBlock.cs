using BiosStudio.App.Theme;

namespace BiosStudio.App.Controls;

/// <summary>
/// Wrapped, width-aware read-only text block (monospace by default) used for the Patch Studio runtime
/// commands / guide and the apply dialog's checklist & details. Never shows a horizontal scrollbar: long
/// lines wrap, and the block measures its own height for the available width.
/// </summary>
public sealed class UiRecipeTextBlock : Control
{
    private static readonly TextFormatFlags BodyFlags =
        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.Top;

    public int PadX { get; set; } = 12;
    public int PadY { get; set; } = 10;
    public bool ShowBorder { get; set; } = true;

    public UiRecipeTextBlock()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Font = Ui.MonoSmall;
        BackColor = Ui.Input;
        ForeColor = Ui.Text;
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
        AccessibleName = "Text";
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        Invalidate();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        Invalidate();
    }

    public int MeasureHeight(int width)
    {
        int textW = Math.Max(40, width - PadX * 2);
        if (string.IsNullOrEmpty(Text))
            return Math.Max(24, Font.Height + PadY * 2);
        var sz = TextRenderer.MeasureText(Text, Font, new Size(textW, int.MaxValue), BodyFlags);
        return Math.Max(24, sz.Height + PadY * 2 + 6);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        int w = proposedSize.Width > 0 ? proposedSize.Width : Math.Max(120, Width);
        return new Size(w, MeasureHeight(w));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        if (ShowBorder)
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
            using var path = Ui.RoundedPath(r, UiScale.Px(this, UiMetrics.RadiusControl));
            using (var b = new SolidBrush(BackColor)) g.FillPath(b, path);
            using (var pen = new Pen(Ui.Border)) g.DrawPath(pen, path);
        }
        else
        {
            using var b = new SolidBrush(BackColor);
            g.FillRectangle(b, 0, 0, Width, Height);
        }
        if (Text.Length == 0) return;
        var tr = new Rectangle(PadX, PadY, Math.Max(10, Width - PadX * 2), Math.Max(10, Height - PadY * 2));
        TextRenderer.DrawText(g, Text, Font, tr, ForeColor, BodyFlags);
    }
}
