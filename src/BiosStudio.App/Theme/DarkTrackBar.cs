using System.Drawing.Drawing2D;

namespace BiosStudio.App.Theme;

/// <summary>
/// Dark-painted flat slider TrackBar with pill thumb, accent fill, and full-surface mouse tracking.
/// Works around native WinForms TrackBar dark-theme, ghost-thumb, and reflected WM_HSCROLL quirks.
/// </summary>
public sealed class DarkTrackBar : TrackBar
{
    private const int Pad = 10;
    private bool _dragging;

    public DarkTrackBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.UserMouse, true);
        BackColor = Ui.Panel;
        Height = 28;
        TickStyle = TickStyle.None;
        AutoSize = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x400) // TBM_GETPOS
        {
            base.WndProc(ref m);
            return;
        }

        int before = Value;
        base.WndProc(ref m);
        int after = Value;
        if (after != before)
        {
            Invalidate();
            OnScroll(EventArgs.Empty);
            OnValueChanged(EventArgs.Empty);
        }
    }

    private int ValueFromX(int x)
    {
        int x0 = Pad, x1 = Width - Pad;
        if (x1 <= x0) return Value;
        float frac = Math.Clamp((x - x0) / (float)(x1 - x0), 0f, 1f);
        return Minimum + (int)Math.Round(frac * (Maximum - Minimum));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            _dragging = true;
            Value = ValueFromX(e.X);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging)
            Value = ValueFromX(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
            _dragging = false;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Ui.Panel);
        int cy = Height / 2;
        int x0 = Pad, x1 = Width - Pad;
        if (x1 <= x0) return;

        using var groove = Ui.RoundedPath(new Rectangle(x0, cy - 2, x1 - x0, 4), 2);
        using (var ch = new SolidBrush(Ui.Hair))
            g.FillPath(ch, groove);

        float frac = Maximum > Minimum ? (Value - Minimum) / (float)(Maximum - Minimum) : 0f;
        int fw = (int)((x1 - x0) * frac);
        if (fw > 0)
        {
            g.SetClip(groove);
            using (var fb = new SolidBrush(Ui.Accent))
                g.FillRectangle(fb, x0, cy - 2, fw, 4);
            g.ResetClip();
        }

        int tx = Math.Max(x0, Math.Min(x0 + fw, x1));
        var r = new Rectangle(Math.Max(x0 - 6, Math.Min(tx - 6, x1 - 6)), cy - 8, 12, 16);
        using var thumb = Ui.RoundedPath(r, 6);
        var oldSmooth = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var tb = new SolidBrush(Ui.Muted))
            g.FillPath(tb, thumb);
        g.SmoothingMode = oldSmooth;
    }
}
