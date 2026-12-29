using System.Drawing.Drawing2D;
using BiosStudio.App.Theme;

namespace BiosStudio.App.Controls;

/// <summary>
/// Planned-steps table: right-aligned row number + wrapping step text (no row cap, no horizontal scrollbar).
/// The control measures its own height for the available width so it can sit inside a scrolling detail column.
/// </summary>
public sealed class UiStepTable : Control
{
    private static readonly TextFormatFlags WrapFlags =
        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.Top;

    private static readonly TextFormatFlags NumFlags =
        TextFormatFlags.Right | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

    private readonly List<string> _steps = new();
    private string _emptyText = "";

    /// <summary>Number of planned steps currently shown (0 = empty-state message).</summary>
    public int RowCount => _steps.Count;

    public UiStepTable()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Ui.Card;
        Font = Ui.UIFont;
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
        AccessibleName = "Planned steps";
    }

    public void SetSteps(IReadOnlyList<string>? steps, string emptyText)
    {
        _steps.Clear();
        if (steps != null) _steps.AddRange(steps);
        _emptyText = emptyText ?? "";
        AccessibleDescription = _steps.Count == 0
            ? _emptyText
            : $"{_steps.Count} planned step(s)";
        Invalidate();
    }

    public void Clear()
    {
        _steps.Clear();
        _emptyText = "";
        Invalidate();
    }

    private int NumWidth => UiScale.Px(this, 40);
    private int PadX => UiScale.Px(this, 4);
    private int RowPadY => UiScale.Px(this, 6);

    private int RowHeight(string step, int width)
    {
        int textW = Math.Max(40, width - NumWidth - PadX * 2);
        var sz = TextRenderer.MeasureText(step ?? "", Font, new Size(textW, int.MaxValue), WrapFlags);
        return Math.Max(UiScale.Px(this, 26), sz.Height + RowPadY * 2);
    }

    public int MeasureHeight(int width)
    {
        int w = Math.Max(80, width);
        if (_steps.Count == 0)
        {
            if (_emptyText.Length == 0) return 8;
            var sz = TextRenderer.MeasureText(_emptyText, Font, new Size(Math.Max(40, w - PadX * 2), int.MaxValue), WrapFlags);
            return Math.Max(UiScale.Px(this, 30), sz.Height + RowPadY * 2);
        }
        int total = 0;
        foreach (var s in _steps) total += RowHeight(s, w);
        return Math.Max(1, total);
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

        if (_steps.Count == 0)
        {
            if (_emptyText.Length == 0) return;
            TextRenderer.DrawText(g, _emptyText, Font, new Rectangle(PadX, RowPadY, Math.Max(20, Width - PadX * 2), Math.Max(10, Height - RowPadY)),
                Ui.Dim, WrapFlags);
            return;
        }

        Color alt = Ui.Mix(Ui.Card, Ui.Text, 0.035);
        int y = 0;
        for (int i = 0; i < _steps.Count; i++)
        {
            int h = RowHeight(_steps[i], Width);
            if ((i & 1) == 1)
            {
                using var ab = new SolidBrush(alt);
                g.FillRectangle(ab, 0, y, Width, h);
            }
            using (var hp = new Pen(Ui.Hair))
                g.DrawLine(hp, 0, y + h - 1, Width, y + h - 1);

            var numRect = new Rectangle(0, y + RowPadY, NumWidth - UiScale.Px(this, 6), Math.Max(10, h - RowPadY * 2));
            TextRenderer.DrawText(g, (i + 1).ToString(), Ui.MonoSmall, numRect, Ui.Dim, NumFlags);

            var textRect = new Rectangle(NumWidth, y + RowPadY, Math.Max(20, Width - NumWidth - PadX), Math.Max(10, h - RowPadY * 2));
            TextRenderer.DrawText(g, _steps[i], Font, textRect, Ui.Text, WrapFlags);
            y += h;
        }
    }
}
