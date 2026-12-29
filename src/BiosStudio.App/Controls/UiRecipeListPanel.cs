using System.Drawing.Drawing2D;
using BiosStudio.App.Theme;

namespace BiosStudio.App.Controls;

/// <summary>
/// Vertical list host for the Patch Studio recipe list: category group headers + <see cref="UiRecipeRow"/> rows.
/// Height follows the stacked rows; selection + keyboard (Up/Down/Home/End/Enter) live here so the scroll host
/// (<see cref="UiScrollPanel"/>) only ever scrolls vertically.
/// </summary>
public sealed class UiRecipeListPanel : Panel
{
    private readonly List<Control> _rows = new();
    private UiRecipeRow? _selected;
    private bool _inLayout;
    private string _emptyText = "";

    public event EventHandler? SelectionChanged;
    public event EventHandler? RowActivated;

    public UiRecipeRow? SelectedRow => _selected;
    public int RowCount => _rows.OfType<UiRecipeRow>().Count();
    public bool HasRows => _rows.OfType<UiRecipeRow>().Any();
    public IReadOnlyList<UiRecipeRow> Rows => _rows.OfType<UiRecipeRow>().ToList();

    public string EmptyText
    {
        get => _emptyText;
        set
        {
            string v = value ?? "";
            if (_emptyText == v) return;
            _emptyText = v;
            Relayout();
        }
    }

    public UiRecipeListPanel()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor |
                 ControlStyles.Selectable, true);
        BackColor = Ui.Card;
        TabStop = true;
        AccessibleRole = AccessibleRole.List;
        AccessibleName = "Recipes";
    }

    public void ClearRows()
    {
        _selected = null;
        var old = _rows.ToList();
        _rows.Clear();
        Controls.Clear();
        foreach (var c in old)
        {
            try { c.Dispose(); } catch { /* teardown */ }
        }
        Invalidate();
    }

    public void AddRow(Control row)
    {
        _rows.Add(row);
        Controls.Add(row);
        if (row is UiRecipeRow r)
        {
            r.Click += (_, _) =>
            {
                SelectRow(r, raiseSelectionChanged: true, scrollIntoView: false);
                Focus();
            };
            r.DoubleClick += (_, _) =>
            {
                SelectRow(r, raiseSelectionChanged: true, scrollIntoView: false);
                RowActivated?.Invoke(this, EventArgs.Empty);
            };
        }
        PerformLayout();
    }

    public UiRecipeRow? FirstRecipeRow() => _rows.OfType<UiRecipeRow>().FirstOrDefault();

    public UiRecipeRow? FindRowByRecipeId(string recipeId)
    {
        if (string.IsNullOrEmpty(recipeId)) return null;
        foreach (var r in _rows.OfType<UiRecipeRow>())
            if (r.RecipeId.Equals(recipeId, StringComparison.OrdinalIgnoreCase)) return r;
        return null;
    }

    public void SelectRow(UiRecipeRow? row, bool raiseSelectionChanged = true, bool scrollIntoView = true)
    {
        if (ReferenceEquals(_selected, row))
        {
            if (row != null && scrollIntoView) ScrollIntoView(row);
            return;
        }
        if (_selected != null)
        {
            _selected.Selected = false;
            _selected.ShowFocus = false;
        }
        _selected = row;
        if (row != null)
        {
            row.Selected = true;
            row.ShowFocus = Focused;
            if (scrollIntoView) ScrollIntoView(row);
        }
        if (raiseSelectionChanged) SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool SelectById(string recipeId, bool scrollIntoView = true)
    {
        var row = FindRowByRecipeId(recipeId);
        if (row == null) return false;
        SelectRow(row, raiseSelectionChanged: true, scrollIntoView: scrollIntoView);
        return true;
    }

    public void SelectFirst(bool raiseSelectionChanged = true)
    {
        var row = FirstRecipeRow();
        if (row != null) SelectRow(row, raiseSelectionChanged, scrollIntoView: false);
    }

    /// <summary>Focuses the list, selecting the first recipe row when nothing is selected yet.</summary>
    public void FocusSelectedRow()
    {
        var row = _selected ?? FirstRecipeRow();
        if (row != null && !ReferenceEquals(row, _selected))
            SelectRow(row, raiseSelectionChanged: true, scrollIntoView: false);
        Focus();
    }

    private UiScrollPanel? FindScrollPanel()
    {
        for (Control? p = Parent; p != null; p = p.Parent)
            if (p is UiScrollPanel sp) return sp;
        return null;
    }

    private void ScrollIntoView(Control row)
    {
        var sp = FindScrollPanel();
        if (sp == null || !row.IsHandleCreated) return;
        try { sp.ScrollControlIntoView(row); } catch { /* not yet laid out */ }
    }

    public void Relayout() => PerformLayout();

    private int MeasureRow(Control c, int width)
    {
        if (c is UiRecipeRow r) return r.MeasureHeight(width);
        if (c is UiRecipeGroupHeader g) return g.MeasureHeight(width);
        var ps = c.GetPreferredSize(new Size(width, 0));
        return ps.Height > 0 ? ps.Height : c.Height;
    }

    private int EmptyHeight(int width)
    {
        if (_emptyText.Length == 0) return 60;
        int textW = Math.Max(60, width - 32);
        var sz = TextRenderer.MeasureText(_emptyText, Ui.UIFont, new Size(textW, 4000),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix );
        return Math.Max(88, sz.Height + 48);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_inLayout) return;
        _inLayout = true;
        try
        {
            int width = ClientSize.Width;
            if (width <= 0) return;
            int y = 0;
            if (_rows.Count == 0)
            {
                y = EmptyHeight(width);
            }
            else
            {
                foreach (var c in _rows)
                {
                    if (!c.Visible) continue;
                    int h = MeasureRow(c, width);
                    c.SetBounds(0, y, width, h);
                    y += h;
                }
            }
            int total = Math.Max(1, y);
            if (Height != total && Dock != DockStyle.Fill) Height = total;
        }
        finally
        {
            _inLayout = false;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        if (_rows.Count == 0 && _emptyText.Length > 0)
        {
            int textW = Math.Max(60, Width - 32);
            TextRenderer.DrawText(g, _emptyText, Ui.UIFont, new Rectangle(16, 20, textW, Math.Max(20, Height - 32)),
                Ui.Muted, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.Top);
        }
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        if (_selected != null) _selected.ShowFocus = true;
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        if (_selected != null) _selected.ShowFocus = false;
    }

    protected override bool IsInputKey(Keys keyData)
        => keyData is Keys.Up or Keys.Down or Keys.Home or Keys.End || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var rows = _rows.OfType<UiRecipeRow>().Where(r => r.Visible).ToList();
        if (rows.Count > 0)
        {
            int idx = _selected != null ? rows.IndexOf(_selected) : -1;
            switch (e.KeyCode)
            {
                case Keys.Down:
                    SelectRow(rows[Math.Min(rows.Count - 1, idx < 0 ? 0 : idx + 1)], true, true);
                    e.Handled = true;
                    return;
                case Keys.Up:
                    SelectRow(rows[Math.Max(0, idx <= 0 ? 0 : idx - 1)], true, true);
                    e.Handled = true;
                    return;
                case Keys.Home:
                    SelectRow(rows[0], true, true);
                    e.Handled = true;
                    return;
                case Keys.End:
                    SelectRow(rows[^1], true, true);
                    e.Handled = true;
                    return;
                case Keys.Enter:
                    RowActivated?.Invoke(this, EventArgs.Empty);
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
            }
        }
        base.OnKeyDown(e);
    }
}
