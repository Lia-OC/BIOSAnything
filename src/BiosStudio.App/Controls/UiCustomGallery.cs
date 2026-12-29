using System.Drawing.Drawing2D;
using BiosStudio.App.Theme;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.App.Controls;

/// <summary>
/// Owner-drawn image-slot gallery (design brief §4.6): card grid with thumbnail, slot title, description,
/// size capsule, status chip and an accent ring on the selected card. Renders only the visible cards and
/// decodes thumbnails lazily, so 100+ slots scroll smoothly. Keyboard: arrows/Home/End move the selection,
/// Enter activates (double-click equivalent).
/// </summary>
public sealed class UiCustomGallery : Panel
{
    private readonly List<ImageSlot> _items = new();
    private readonly Dictionary<int, (byte[] Source, Bitmap? Bitmap)> _thumbs = new();
    private readonly System.Windows.Forms.Timer _hoverTip = new() { Interval = 550 };
    private int _selectedIndex = -1;
    private int _hoverIndex = -1;
    private Point _lastHover;

    private static readonly Font CardTitleFont = new(Ui.SmallFont.FontFamily, 9F, FontStyle.Bold);

    /// <summary>Optional short status text per slot (e.g. "Queued — Save ROM", "Boot logo").</summary>
    public Func<ImageSlot, string?>? StatusText { get; set; }

    public event EventHandler? SelectionChanged;
    public event EventHandler? ItemActivated;

    public ImageSlot? SelectedSlot => _selectedIndex >= 0 && _selectedIndex < _items.Count ? _items[_selectedIndex] : null;
    public int ItemCount => _items.Count;
    public int SelectedIndex => _selectedIndex;

    public UiCustomGallery()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        DoubleBuffered = true;
        BackColor = Ui.Card;
        AutoScroll = true;
        HorizontalScroll.Enabled = false;
        HorizontalScroll.Visible = false;
        TabStop = true;
        AccessibleRole = AccessibleRole.List;
        AccessibleName = "Image slots";
        _hoverTip.Tick += (_, _) =>
        {
            _hoverTip.Stop();
            if (_hoverIndex >= 0 && _hoverIndex < _items.Count)
                UiTip.Set(this, Describe(_items[_hoverIndex]));
        };
    }

    private static string Describe(ImageSlot s)
    {
        string dims = s.Width > 0 && s.Height > 0 ? $"{s.Width}x{s.Height} " : "";
        return $"Slot #{s.Index} — {s.Format} {dims}· {s.ByteBudget:N0} B budget\n{s.Description}";
    }

    // ---- layout metrics (design px scaled by DPI) ----
    private int Pad => UiScale.Px(this, 2);
    private int Gap => UiScale.Px(this, 12);
    private int CardW => UiScale.Px(this, 178);
    private int CardH => UiScale.Px(this, 174);

    private int ScrollBarW => VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0;

    private int Columns(int cardW, int gap)
    {
        int usable = Math.Max(cardW, ClientSize.Width - ScrollBarW - Pad * 2);
        return Math.Max(1, (usable + gap) / (cardW + gap));
    }

    private int GridLeft(int cols, int cardW, int gap, int gridW)
    {
        int avail = Math.Max(0, ClientSize.Width - ScrollBarW);
        return Math.Max(Pad, (avail - gridW) / 2);
    }

    // ---- public API ----

    /// <summary>Replaces the item list; keeps the selected slot when it is still present, else selects the first.</summary>
    public void SetItems(IReadOnlyList<ImageSlot> items, int? selectSlotIndex = null)
    {
        var oldSelected = _selectedIndex >= 0 && _selectedIndex < _items.Count ? _items[_selectedIndex] : null;
        _items.Clear();
        if (items != null) _items.AddRange(items);
        _hoverIndex = -1;
        _hoverTip.Stop();

        int desired = selectSlotIndex ?? oldSelected?.Index ?? int.MinValue;
        int newSel = desired != int.MinValue ? _items.FindIndex(s => s.Index == desired) : -1;
        if (newSel < 0 && _items.Count > 0) newSel = 0;
        var newSelected = newSel >= 0 && newSel < _items.Count ? _items[newSel] : null;
        bool changed = newSel != _selectedIndex
            || !ReferenceEquals(newSelected, oldSelected)
            || (newSelected != null && oldSelected != null && newSelected.Index != oldSelected.Index);
        _selectedIndex = newSel;

        UpdateScrollExtent();
        Invalidate();
        if (changed) SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Drops and disposes every cached thumbnail (call when rebinding to a different ROM).</summary>
    public void ClearThumbnailCache()
    {
        foreach (var e in _thumbs.Values) e.Bitmap?.Dispose();
        _thumbs.Clear();
        if (!IsDisposed && !Disposing) Invalidate();
    }

    /// <summary>Re-evaluates status captions (queued state) without rebuilding the list.</summary>
    public void RefreshStatus() => Invalidate();

    public void SelectSlot(int slotIndex, bool raiseEvent = true)
    {
        int idx = _items.FindIndex(s => s.Index == slotIndex);
        SelectIndex(idx, raiseEvent, ensureVisible: true);
    }

    private void SelectIndex(int idx, bool raiseEvent, bool ensureVisible = true)
    {
        if (idx < -1 || idx >= _items.Count) return;
        if (ensureVisible && idx >= 0) EnsureVisible(idx);
        if (idx == _selectedIndex) return;
        _selectedIndex = idx;
        Invalidate();
        if (raiseEvent) SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateScrollExtent()
    {
        int cardW = CardW, gap = Gap;
        int cols = Columns(cardW, gap);
        int rows = (_items.Count + cols - 1) / cols;
        int h = Pad * 2 + rows * CardH + Math.Max(0, rows - 1) * gap;
        var target = new Size(0, Math.Max(0, h));
        if (AutoScrollMinSize != target) AutoScrollMinSize = target;
    }

    private void EnsureVisible(int idx)
    {
        int cardW = CardW, gap = Gap;
        int cols = Columns(cardW, gap);
        int row = idx / cols;
        int top = Pad + row * (CardH + gap);
        int bottom = top + CardH;
        int viewTop = -AutoScrollPosition.Y;
        int viewBottom = viewTop + ClientSize.Height;
        if (top < viewTop)
            AutoScrollPosition = new Point(0, Math.Max(0, top - Pad));
        else if (bottom > viewBottom)
            AutoScrollPosition = new Point(0, bottom - ClientSize.Height + Pad);
    }

    private int IndexAt(Point pt)
    {
        int cardW = CardW, cardH = CardH, gap = Gap;
        int cols = Columns(cardW, gap);
        int gridW = cols * cardW + (cols - 1) * gap;
        int x0 = GridLeft(cols, cardW, gap, gridW);
        int y0 = Pad + AutoScrollPosition.Y;
        int cx = pt.X - x0;
        int cy = pt.Y - y0;
        if (cx < 0 || cy < 0) return -1;
        int col = cx / (cardW + gap);
        int row = cy / (cardH + gap);
        if (col >= cols) return -1;
        if (cx - col * (cardW + gap) > cardW) return -1;
        if (cy - row * (cardH + gap) > cardH) return -1;
        int idx = row * cols + col;
        return idx >= 0 && idx < _items.Count ? idx : -1;
    }

    // ---- painting ----

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);

        if (_items.Count == 0)
        {
            TextRenderer.DrawText(g, "No image slots match the filter.", Ui.UIFont,
                new Rectangle(UiScale.Px(this, 16), 0, Math.Max(40, Width - UiScale.Px(this, 32)), Height), Ui.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            return;
        }

        int cardW = CardW, cardH = CardH, gap = Gap;
        int cols = Columns(cardW, gap);
        int gridW = cols * cardW + (cols - 1) * gap;
        int x0 = GridLeft(cols, cardW, gap, gridW);
        int y0 = Pad + AutoScrollPosition.Y;

        int firstRow = Math.Max(0, (-y0) / (cardH + gap));
        int lastRow = Math.Max(firstRow, (-y0 + ClientSize.Height) / (cardH + gap) + 1);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        for (int r = firstRow; r <= lastRow; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int idx = r * cols + c;
                if (idx >= _items.Count) return;
                var rect = new Rectangle(x0 + c * (cardW + gap), y0 + r * (cardH + gap), cardW, cardH);
                if (rect.Bottom < 0 || rect.Top > ClientSize.Height) continue;
                DrawCard(g, rect, idx);
            }
        }
    }

    private void DrawCard(Graphics g, Rectangle rect, int idx)
    {
        var s = _items[idx];
        bool selected = idx == _selectedIndex;
        bool hover = idx == _hoverIndex;
        var oldSmooth = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var r = new Rectangle(rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
        int radius = UiScale.Px(this, 10);
        using var path = Ui.RoundedPath(r, radius);
        Color fill = selected ? Ui.Mix(Ui.Card, Ui.AccentSoft, 0.55) : hover ? Ui.CardHover : Ui.Card;
        using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        Color borderCol = selected ? Ui.Accent : hover ? Ui.Mix(Ui.Border, Ui.Accent, 0.55) : Ui.Border;
        using (var pen = new Pen(borderCol, selected ? 2f : 1f)) g.DrawPath(pen, path);

        int pad = UiScale.Px(this, 10);
        int thumbH = UiScale.Px(this, 84);
        var thumb = new Rectangle(rect.X + pad, rect.Y + pad, rect.Width - pad * 2, thumbH);
        DrawThumb(g, thumb, s);

        int tx = rect.X + pad;
        int tw = rect.Width - pad * 2;
        int titleY = thumb.Bottom + UiScale.Px(this, 7);
        int titleH = UiScale.Px(this, 18);
        string dims = s.Width > 0 && s.Height > 0 ? $"  {s.Width}×{s.Height}" : "";
        string title = $"Slot #{s.Index}  {s.Format}{dims}";
        TextRenderer.DrawText(g, title, CardTitleFont, new Rectangle(tx, titleY, tw, titleH),
            selected ? Ui.TextHi : Ui.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        int descY = titleY + titleH;
        int descH = UiScale.Px(this, 16);
        TextRenderer.DrawText(g, s.Description, Ui.SmallFont, new Rectangle(tx, descY, tw, descH), Ui.Muted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        // Bottom row: size capsule (left) + optional status chip (right).
        int capH = UiScale.Px(this, 20);
        int capY = rect.Bottom - pad - capH;
        string sizeText = ShortSize(s.ByteBudget);
        var sizeW = TextRenderer.MeasureText(g, sizeText, Ui.BadgeFont, new Size(4000, capH), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
        var capRect = new Rectangle(tx, capY, sizeW + UiScale.Px(this, 16), capH);
        using (var cp = Ui.RoundedPath(capRect, capH / 2))
        using (var cb = new SolidBrush(selected ? Ui.Card : Ui.HoverBg))
            g.FillPath(cb, cp);
        TextRenderer.DrawText(g, sizeText, Ui.BadgeFont, capRect, Ui.Muted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

        string? status = StatusText?.Invoke(s);
        if (!string.IsNullOrEmpty(status))
        {
            bool ok = status.StartsWith("Queued", StringComparison.OrdinalIgnoreCase);
            Color fg = ok ? Ui.Safe : Ui.Accent;
            Color bg = ok ? Ui.SafeBg : Ui.AccentSoft;
            var stW = TextRenderer.MeasureText(g, status, Ui.BadgeFont, new Size(4000, capH), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
            int sw = Math.Min(stW + UiScale.Px(this, 16), Math.Max(20, tw - capRect.Width - UiScale.Px(this, 8)));
            var stRect = new Rectangle(rect.Right - pad - sw, capY, sw, capH);
            using (var sp = Ui.RoundedPath(stRect, capH / 2))
            using (var sb = new SolidBrush(bg))
                g.FillPath(sb, sp);
            TextRenderer.DrawText(g, status, Ui.BadgeFont, stRect, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        g.SmoothingMode = oldSmooth;
    }

    private void DrawThumb(Graphics g, Rectangle thumb, ImageSlot s)
    {
        int radius = UiScale.Px(this, 6);
        using var path = Ui.RoundedPath(thumb, radius);
        var oldClip = g.Clip;
        g.SetClip(path, CombineMode.Intersect);
        try
        {
            // subtle checkerboard so transparent / letterboxed images read as a preview area
            Color c1 = Ui.Input;
            Color c2 = Ui.Mix(Ui.Input, Ui.Border, 0.55);
            using (var b = new SolidBrush(c1)) g.FillRectangle(b, thumb);
            int sq = UiScale.Px(this, 8);
            using (var b2 = new SolidBrush(c2))
            {
                for (int y = thumb.Top; y < thumb.Bottom; y += sq)
                    for (int x = thumb.Left; x < thumb.Right; x += sq)
                        if ((((x - thumb.Left) / sq) + ((y - thumb.Top) / sq)) % 2 == 0)
                            g.FillRectangle(b2, x, y, sq, sq);
            }

            var bmp = GetThumb(s, thumb.Width, thumb.Height);
            if (bmp != null)
            {
                g.DrawImage(bmp, thumb.X + (thumb.Width - bmp.Width) / 2, thumb.Y + (thumb.Height - bmp.Height) / 2, bmp.Width, bmp.Height);
            }
            else
            {
                int gi = UiScale.Px(this, 22);
                UiIcons.Paint(g, "image", new Rectangle(thumb.X + (thumb.Width - gi) / 2, thumb.Y + (thumb.Height - gi) / 2, gi, gi), Ui.Dim);
            }
        }
        finally
        {
            g.Clip = oldClip;
        }
        using var pen = new Pen(Ui.Hair);
        g.DrawPath(pen, path);
    }

    private Bitmap? GetThumb(ImageSlot s, int w, int h)
    {
        if (w <= 0 || h <= 0) return null;
        if (_thumbs.TryGetValue(s.Index, out var cached))
        {
            // Thumbnail cache is keyed by slot ordinal: validate it still belongs to these bytes
            // (a reloaded ROM reuses slot indices with different image data).
            if (ReferenceEquals(cached.Source, s.OriginalImageBytes)) return cached.Bitmap;
            cached.Bitmap?.Dispose();
            _thumbs.Remove(s.Index);
        }
        Bitmap? result = null;
        try
        {
            using var full = GdiImageRasterizer.DecodeToBitmap(s.OriginalImageBytes);
            if (full != null && full.Width > 0 && full.Height > 0)
            {
                result = new Bitmap(w, h);
                using var g = Graphics.FromImage(result);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float sc = Math.Min(w / (float)full.Width, h / (float)full.Height);
                int dw = Math.Max(1, (int)Math.Round(full.Width * sc));
                int dh = Math.Max(1, (int)Math.Round(full.Height * sc));
                g.DrawImage(full, (w - dw) / 2, (h - dh) / 2, dw, dh);
            }
        }
        catch
        {
            result = null;
        }
        _thumbs[s.Index] = (s.OriginalImageBytes, result);
        return result;
    }

    internal static string ShortSize(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.##} MB";
        if (bytes >= 1024) return $"{Math.Round(bytes / 1024.0):0} KB";
        return $"{bytes:N0} B";
    }

    // ---- interaction ----

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        UpdateScrollExtent();
        Invalidate();
    }

    protected override void OnScroll(ScrollEventArgs se)
    {
        base.OnScroll(se);
        Invalidate();
    }

    protected override bool IsInputKey(Keys keyData)
    {
        var k = keyData & Keys.KeyCode;
        if (k is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown) return true;
        return base.IsInputKey(keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_items.Count == 0) return;
        int cols = Columns(CardW, Gap);
        int cur = _selectedIndex < 0 ? 0 : _selectedIndex;
        switch (e.KeyCode)
        {
            case Keys.Left: SelectIndex(Math.Max(0, cur - 1), raiseEvent: true); e.Handled = true; break;
            case Keys.Right: SelectIndex(Math.Min(_items.Count - 1, cur + 1), raiseEvent: true); e.Handled = true; break;
            case Keys.Up: SelectIndex(Math.Max(0, cur - cols), raiseEvent: true); e.Handled = true; break;
            case Keys.Down: SelectIndex(Math.Min(_items.Count - 1, cur + cols), raiseEvent: true); e.Handled = true; break;
            case Keys.Home: SelectIndex(0, raiseEvent: true); e.Handled = true; break;
            case Keys.End: SelectIndex(_items.Count - 1, raiseEvent: true); e.Handled = true; break;
            case Keys.PageDown: SelectIndex(Math.Min(_items.Count - 1, cur + cols * Math.Max(1, ClientSize.Height / Math.Max(1, CardH + Gap))), raiseEvent: true); e.Handled = true; break;
            case Keys.PageUp: SelectIndex(Math.Max(0, cur - cols * Math.Max(1, ClientSize.Height / Math.Max(1, CardH + Gap))), raiseEvent: true); e.Handled = true; break;
            case Keys.Enter: ItemActivated?.Invoke(this, EventArgs.Empty); e.Handled = true; break;
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        Focus();
        int idx = IndexAt(e.Location);
        if (idx >= 0) SelectIndex(idx, raiseEvent: true, ensureVisible: false);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int idx = IndexAt(e.Location);
        if (idx != _hoverIndex || e.Location != _lastHover)
        {
            bool changed = idx != _hoverIndex;
            _hoverIndex = idx;
            _lastHover = e.Location;
            Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
            if (changed)
            {
                _hoverTip.Stop();
                if (idx >= 0) _hoverTip.Start();
                Invalidate();
            }
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverTip.Stop();
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button == MouseButtons.Left && IndexAt(e.Location) >= 0)
            ItemActivated?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hoverTip.Dispose();
            foreach (var e in _thumbs.Values) e.Bitmap?.Dispose();
            _thumbs.Clear();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Image preview pane with a checkerboard backdrop behind the (zoomed) image — used by the Customize
/// sub-tabs (design brief §4.6). Keeps the <see cref="Image"/> property shape of the old PictureBox usage;
/// the caller owns/disposes the bitmap.
/// </summary>
public sealed class UiCustomPreviewPane : Control
{
    private Bitmap? _image;

    public Bitmap? Image
    {
        get => _image;
        set
        {
            if (ReferenceEquals(_image, value)) return;
            _image = value;
            Invalidate();
        }
    }

    /// <summary>Muted placeholder text shown when no image is loaded.</summary>
    public string EmptyText { get; set; } = "";

    public UiCustomPreviewPane()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Ui.PanelAlt;
        TabStop = false;
        AccessibleRole = AccessibleRole.Graphic;
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        int w = proposedSize.Width > 0 ? proposedSize.Width : UiScale.Px(this, 200);
        int h = proposedSize.Height > 0 ? proposedSize.Height : UiScale.Px(this, 120);
        return new Size(w, h);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiPaint.Backdrop(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var outer = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        using var path = Ui.RoundedPath(outer, UiScale.Px(this, 8));
        var oldClip = g.Clip;
        g.SetClip(path, CombineMode.Intersect);
        try
        {
            using (var b = new SolidBrush(Ui.Input)) g.FillRectangle(b, outer);
            int sq = UiScale.Px(this, 10);
            using (var b2 = new SolidBrush(Ui.Mix(Ui.Input, Ui.Border, 0.55)))
            {
                for (int y = 0; y < outer.Height; y += sq)
                    for (int x = 0; x < outer.Width; x += sq)
                        if (((x / sq) + (y / sq)) % 2 == 0)
                            g.FillRectangle(b2, x, y, sq, sq);
            }

            if (_image != null && _image.Width > 0 && _image.Height > 0)
            {
                int pad = UiScale.Px(this, 8);
                int availW = Math.Max(1, outer.Width - pad * 2);
                int availH = Math.Max(1, outer.Height - pad * 2);
                float sc = Math.Min(availW / (float)_image.Width, availH / (float)_image.Height);
                int dw = Math.Max(1, (int)Math.Round(_image.Width * sc));
                int dh = Math.Max(1, (int)Math.Round(_image.Height * sc));
                var dest = new Rectangle((outer.Width - dw) / 2, (outer.Height - dh) / 2, dw, dh);
                var oldInterp = g.InterpolationMode;
                var oldPixel = g.PixelOffsetMode;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(_image, dest);
                g.InterpolationMode = oldInterp;
                g.PixelOffsetMode = oldPixel;
            }
            else if (!string.IsNullOrEmpty(EmptyText))
            {
                TextRenderer.DrawText(g, EmptyText, Ui.SmallFont, outer, Ui.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            }
        }
        finally
        {
            g.Clip = oldClip;
        }
        using (var pen = new Pen(Ui.Border)) g.DrawPath(pen, path);
    }
}
