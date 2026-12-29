using System.Drawing.Drawing2D;
using BiosStudio.App.Theme;

namespace BiosStudio.App.Controls;

/// <summary>
/// Checkbox with wrapping label text (check box + text measured for the available width). Styles itself from the
/// palette; Space toggles; exposes Checked / CheckedChanged like a CheckBox so the apply dialog keeps its gating logic.
/// </summary>
public sealed class UiRecipeCheck : Control
{
    private static readonly TextFormatFlags WrapFlags =
        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.Top;

    private bool _checked;
    private bool _hover;

    public event EventHandler? CheckedChanged;

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            Invalidate();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public UiRecipeCheck()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor |
                 ControlStyles.Selectable | ControlStyles.StandardClick, true);
        Font = Ui.UIFont;
        ForeColor = Ui.Text;
        BackColor = Color.Transparent;
        TabStop = true;
        Cursor = Cursors.Hand;
        AccessibleRole = AccessibleRole.CheckButton;
        AccessibleName = "";
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        AccessibleName = Text.Replace("&&", "&");
        Invalidate();
    }

    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && Enabled) Focus();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left && Enabled && ClientRectangle.Contains(e.Location))
            Checked = !Checked;
    }

    protected override bool IsInputKey(Keys keyData) => keyData == Keys.Space || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space && Enabled)
        {
            Checked = !Checked;
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }
        base.OnKeyDown(e);
    }

    private int BoxSize => UiScale.Px(this, 18);
    private int Gap => UiScale.Px(this, 10);

    private int TextWidth(int width) => Math.Max(40, width - BoxSize - Gap);

    public int MeasureHeight(int width)
    {
        int sz = BoxSize;
        if (Text.Length > 0)
        {
            var measured = TextRenderer.MeasureText(Text, Font, new Size(TextWidth(width), int.MaxValue), WrapFlags);
            sz = Math.Max(sz, measured.Height);
        }
        return Math.Max(UiScale.Px(this, 24), sz + 4);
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
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int box = BoxSize;
        var boxRect = new Rectangle(0, 2, box, box);
        using var path = Ui.RoundedPath(boxRect, UiScale.Px(this, 4));
        if (_checked)
        {
            using var b = new SolidBrush(Enabled ? Ui.Accent : Ui.Mix(Ui.Accent, Ui.Card, 0.55));
            g.FillPath(b, path);
            int inset = UiScale.Px(this, 3);
            UiIcons.Paint(g, "check", Rectangle.Inflate(boxRect, -inset, -inset), Enabled ? Ui.OnAccent : Ui.Mix(Ui.OnAccent, Ui.Card, 0.4), 2f);
        }
        else
        {
            using var b = new SolidBrush(Enabled ? Ui.Input : Ui.Mix(Ui.Input, Ui.Card, 0.5));
            g.FillPath(b, path);
            using var pen = new Pen(_hover && Enabled ? Ui.Muted : Ui.Border, 1f);
            g.DrawPath(pen, path);
        }

        if (Focused && Enabled)
        {
            var fr = Rectangle.Inflate(boxRect, 1, 1);
            using var fp = Ui.RoundedPath(fr, UiScale.Px(this, 5));
            using var pen = new Pen(Ui.FocusRing, 2f);
            g.DrawPath(pen, fp);
        }

        if (Text.Length > 0)
        {
            var tr = new Rectangle(box + Gap, 1, TextWidth(Width), Math.Max(10, Height - 2));
            TextRenderer.DrawText(g, Text, Font, tr, Enabled ? ForeColor : Ui.Dim, WrapFlags);
        }
    }
}
