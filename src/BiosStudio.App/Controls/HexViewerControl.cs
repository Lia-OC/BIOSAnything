using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text;
using BiosStudio.App.Theme;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.App.Controls;

/// <summary>
/// Fast, paged hex + ASCII viewer capable of inspecting multi-megabyte firmware payloads instantaneously
/// without freezing the UI thread. Restyled to the v2 palette: Input surface, monospaced body text, muted
/// offset column and AccentSoft selection (owner-drawn canvas with mouse/keyboard selection + copy).
/// Public API kept: <see cref="SetData"/> and <see cref="JumpToOffset"/>.
/// </summary>
public sealed class HexViewerControl : UserControl
{
    private const int PageBytes = 16 * 1024; // 16 KB per rendered page (1024 lines)

    private byte[] _data = Array.Empty<byte>();
    private long _baseOffset;
    private int _pageIndex;
    private int _pageCount;

    private readonly HexCanvas _canvas = new();
    private readonly TextBox _txtGoto = new();
    private readonly TextBox _txtFind = new();
    private readonly UiButton _bPrev = new();
    private readonly UiButton _bNext = new();
    private readonly UiButton _bGoto = new();
    private readonly UiButton _bFind = new();
    private readonly UiButton _bCopy = new();
    private readonly Label _lblPage = new();

    public HexViewerControl()
    {
        BackColor = Ui.Card;
        BuildUi();
    }

    public void SetData(byte[]? data, long baseOffset = 0)
    {
        _data = data ?? Array.Empty<byte>();
        _baseOffset = baseOffset;
        _pageIndex = 0;
        _pageCount = Math.Max(1, (_data.Length + PageBytes - 1) / PageBytes);
        RenderPage();
    }

    public void JumpToOffset(long offset)
    {
        if (_data.Length == 0) return;
        long rel = offset >= _baseOffset && offset < _baseOffset + _data.Length
            ? offset - _baseOffset
            : offset;
        rel = Math.Clamp(rel, 0, Math.Max(0, _data.Length - 1));
        _pageIndex = (int)(rel / PageBytes);
        int lineInPage = (int)((rel % PageBytes) / 16);
        RenderPage(lineInPage);
    }

    private void BuildUi()
    {
        var bar = new Panel { Dock = DockStyle.Top, Height = 78, BackColor = Ui.PanelAlt };
        bar.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Hair);
            e.Graphics.DrawLine(pen, 0, bar.Height - 1, bar.Width, bar.Height - 1);
        };
        var rows = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Ui.PanelAlt,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        rows.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));
        rows.RowStyles.Add(new RowStyle(SizeType.Absolute, 38f));

        // ---- Row 1: page navigation + page readout + copy ----
        var row1 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Ui.PanelAlt,
            Padding = new Padding(8, 6, 8, 2),
            Margin = Padding.Empty,
        };

        _bPrev.Small = true;
        _bPrev.Variant = UiButtonVariant.Secondary;
        _bPrev.Glyph = "back";
        _bPrev.Text = "";
        _bPrev.AutoFit = true;
        _bPrev.AccessibleName = "Previous hex page";
        UiTip.Set(_bPrev, "Previous page");
        _bPrev.Click += (_, _) => { if (_pageIndex > 0) { _pageIndex--; RenderPage(); } };

        _lblPage.AutoSize = true;
        _lblPage.ForeColor = Ui.Muted;
        _lblPage.Font = Ui.MonoSmall;
        _lblPage.Margin = new Padding(8, 6, 8, 0);
        _lblPage.Text = "0 B";
        _lblPage.UseMnemonic = false;

        _bNext.Small = true;
        _bNext.Variant = UiButtonVariant.Secondary;
        _bNext.Glyph = "forward";
        _bNext.Text = "";
        _bNext.AutoFit = true;
        _bNext.AccessibleName = "Next hex page";
        UiTip.Set(_bNext, "Next page");
        _bNext.Click += (_, _) => { if (_pageIndex + 1 < _pageCount) { _pageIndex++; RenderPage(); } };

        _bCopy.Small = true;
        _bCopy.Variant = UiButtonVariant.Ghost;
        _bCopy.Glyph = "copy";
        _bCopy.Text = "Copy";
        _bCopy.AutoFit = true;
        _bCopy.Margin = new Padding(12, 0, 0, 0);
        _bCopy.AccessibleName = "Copy hex page or selection";
        UiTip.Set(_bCopy, "Copy the selected bytes (or the whole page) as text");
        _bCopy.Click += (_, _) =>
        {
            string sel = _canvas.SelectedText();
            if (!string.IsNullOrEmpty(sel))
            {
                try { Clipboard.SetText(sel); } catch { /* clipboard busy */ }
            }
        };

        row1.Controls.AddRange([_bPrev, _lblPage, _bNext, _bCopy]);

        // ---- Row 2: go to offset + find ----
        var row2 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Ui.PanelAlt,
            Padding = new Padding(8, 2, 8, 6),
            Margin = Padding.Empty,
        };

        var lblGoto = new Label
        {
            Text = "Go to",
            AutoSize = true,
            ForeColor = Ui.Muted,
            Font = Ui.SmallFont,
            Margin = new Padding(0, 6, 6, 0),
            UseMnemonic = false,
        };

        Ui.DarkText(_txtGoto);
        _txtGoto.Font = Ui.MonoSmall;
        _txtGoto.PlaceholderText = "0xOffset";
        _txtGoto.AccessibleName = "Hex offset to jump to";
        _txtGoto.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; GotoOffset(); } };
        int gotoH = _txtGoto.PreferredHeight + 2;
        var gotoWrap = Ui.WrapFrame(_txtGoto);
        gotoWrap.Size = new Size(96, gotoH);
        gotoWrap.Margin = new Padding(0, Math.Max(0, (28 - gotoH) / 2), 4, 0);

        _bGoto.Small = true;
        _bGoto.Variant = UiButtonVariant.Secondary;
        _bGoto.Text = "Go";
        _bGoto.AutoFit = true;
        _bGoto.AccessibleName = "Jump to hex offset";
        _bGoto.Click += (_, _) => GotoOffset();

        var lblFind = new Label
        {
            Text = "Find",
            AutoSize = true,
            ForeColor = Ui.Muted,
            Font = Ui.SmallFont,
            Margin = new Padding(14, 6, 6, 0),
            UseMnemonic = false,
        };

        Ui.DarkText(_txtFind);
        _txtFind.Font = Ui.MonoSmall;
        _txtFind.PlaceholderText = "ASCII or hex pattern…";
        _txtFind.AccessibleName = "Bytes or text to find in the dump";
        _txtFind.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; FindNext(); } };
        int findH = _txtFind.PreferredHeight + 2;
        var findWrap = Ui.WrapFrame(_txtFind);
        findWrap.Size = new Size(170, findH);
        findWrap.Margin = new Padding(0, Math.Max(0, (28 - findH) / 2), 4, 0);

        _bFind.Small = true;
        _bFind.Variant = UiButtonVariant.Secondary;
        _bFind.Text = "Find";
        _bFind.AutoFit = true;
        _bFind.AccessibleName = "Find next match";
        _bFind.Click += (_, _) => FindNext();

        row2.Controls.AddRange([lblGoto, gotoWrap, _bGoto, lblFind, findWrap, _bFind]);

        rows.Controls.Add(row1, 0, 0);
        rows.Controls.Add(row2, 0, 1);
        bar.Controls.Add(rows);

        _canvas.Dock = DockStyle.Fill;
        Controls.Add(_canvas);
        Controls.Add(bar);
        _canvas.BringToFront();
    }

    private void RenderPage(int highlightLine = -1)
    {
        if (_data.Length == 0)
        {
            _canvas.SetPage(Array.Empty<string>(), "(no payload bytes)");
            _lblPage.Text = "0 B";
            UiTip.Set(_lblPage, _lblPage.Text);
            _bPrev.Enabled = _bNext.Enabled = false;
            return;
        }

        int start = _pageIndex * PageBytes;
        int len = Math.Min(PageBytes, _data.Length - start);
        string dump = HexUtil.FormatHexDump(_data.AsSpan(start, len), _baseOffset + start, 16);
        var raw = dump.Split('\n');
        var lines = new string[raw.Length];
        for (int i = 0; i < raw.Length; i++) lines[i] = raw[i].TrimEnd('\r');
        int count = lines.Length;
        if (count > 0 && lines[count - 1].Length == 0) count--;
        if (count != lines.Length) Array.Resize(ref lines, count);

        _canvas.SetPage(lines);
        _lblPage.Text = $"Page {_pageIndex + 1}/{_pageCount}  ·  0x{_baseOffset + start:X8}–0x{_baseOffset + start + len:X8}  ·  {_data.Length:N0} B";
        UiTip.Set(_lblPage, _lblPage.Text);
        _bPrev.Enabled = _pageIndex > 0;
        _bNext.Enabled = _pageIndex + 1 < _pageCount;

        if (highlightLine >= 0)
            _canvas.SelectLine(highlightLine);
    }

    private void GotoOffset()
    {
        if (_data.Length == 0) return;
        string s = _txtGoto.Text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (!long.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long target))
            return;

        long rel = target >= _baseOffset && target < _baseOffset + _data.Length
            ? target - _baseOffset
            : target;
        rel = Math.Clamp(rel, 0, Math.Max(0, _data.Length - 1));
        _pageIndex = (int)(rel / PageBytes);
        int lineInPage = (int)((rel % PageBytes) / 16);
        RenderPage(lineInPage);
    }

    private void FindNext()
    {
        if (_data.Length == 0) return;
        string query = _txtFind.Text.Trim();
        if (query.Length == 0) return;

        byte[] needle = query.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && HexUtil.TryParseHex(query, out var hexBytes)
            ? hexBytes
            : Encoding.ASCII.GetBytes(query);

        if (needle.Length == 0) return;

        int startSearch = Math.Min(_data.Length, (_pageIndex * PageBytes) + 1);
        int idx = _data.AsSpan(startSearch).IndexOf(needle);
        int hit = idx >= 0 ? startSearch + idx : _data.AsSpan().IndexOf(needle);
        if (hit < 0)
        {
            _lblPage.Text = $"Not found: '{query}'";
            UiTip.Set(_lblPage, _lblPage.Text);
            return;
        }

        _pageIndex = hit / PageBytes;
        int line = (hit % PageBytes) / 16;
        RenderPage(line);
    }

    // =================================================================================================
    // Owner-drawn hex canvas: muted offset column, monospaced bytes, AccentSoft selection, copy.
    // =================================================================================================
    private sealed class HexCanvas : Panel
    {
        private const int OffsetChars = 8;

        private string[] _lines = Array.Empty<string>();
        private int[] _lineStarts = Array.Empty<int>();
        private string _pageText = "";
        private string _placeholder = "";
        private int _selAnchor = -1;
        private int _selCaret = -1;
        private bool _dragging;
        private float _charW;

        private static readonly StringFormat Sf = new(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap,
        };

        public HexCanvas()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            DoubleBuffered = true;
            BackColor = Ui.Input;
            Font = Ui.MonoFont;
            TabStop = true;
            AutoScroll = true;
            HorizontalScroll.Enabled = false;
            HorizontalScroll.Visible = false;
            AccessibleRole = AccessibleRole.Text;
            AccessibleName = "Hex dump";
        }

        private int LineH => Font.Height + 3;
        private int PadX => UiScale.Px(this, 8);
        private int PadY => UiScale.Px(this, 6);

        public void SetPage(string[] lines, string placeholder = "")
        {
            _lines = lines ?? Array.Empty<string>();
            _placeholder = placeholder ?? "";
            _pageText = _lines.Length == 0 ? "" : string.Join("\n", _lines);
            _lineStarts = new int[_lines.Length];
            int acc = 0;
            for (int i = 0; i < _lines.Length; i++)
            {
                _lineStarts[i] = acc;
                acc += _lines[i].Length + 1;
            }
            _selAnchor = _selCaret = -1;
            _dragging = false;
            AutoScrollPosition = Point.Empty;
            UpdateExtent();
            Invalidate();
        }

        public void SelectLine(int line)
        {
            if (_lines.Length == 0) return;
            line = Math.Clamp(line, 0, _lines.Length - 1);
            _selAnchor = _lineStarts[line];
            _selCaret = _selAnchor + _lines[line].Length;
            int target = Math.Max(0, PadY + line * LineH - ClientSize.Height / 3);
            AutoScrollPosition = new Point(0, target);
            Invalidate();
        }

        public string SelectedText()
        {
            if (_selAnchor < 0 || _selCaret < 0 || _selAnchor == _selCaret) return _pageText;
            int a = Math.Clamp(Math.Min(_selAnchor, _selCaret), 0, _pageText.Length);
            int b = Math.Clamp(Math.Max(_selAnchor, _selCaret), 0, _pageText.Length);
            return b > a ? _pageText[a..b] : _pageText;
        }

        private void UpdateExtent()
        {
            int h = _lines.Length == 0 ? 0 : PadY * 2 + _lines.Length * LineH;
            var target = new Size(0, Math.Max(0, h));
            if (AutoScrollMinSize != target) AutoScrollMinSize = target;
        }

        private float MeasureCharWidth(Graphics g)
        {
            var sz = g.MeasureString("00000000000000000000000000000000", Font, 10000, Sf);
            return sz.Width / 32f;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            _charW = MeasureCharWidth(g);

            if (_lines.Length == 0)
            {
                TextRenderer.DrawText(g, string.IsNullOrEmpty(_placeholder) ? "(no payload bytes)" : _placeholder, Font,
                    new Rectangle(PadX, PadY, Math.Max(40, ClientSize.Width - PadX * 2), Math.Max(20, ClientSize.Height - PadY * 2)), Ui.Dim,
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            }
            else
            {
                int lineH = LineH;
                int scrollY = AutoScrollPosition.Y;
                int first = Math.Max(0, (-scrollY - PadY) / lineH);
                int last = Math.Min(_lines.Length - 1, (-scrollY + ClientSize.Height) / lineH + 1);

                using var bMuted = new SolidBrush(Ui.Muted);
                using var bText = new SolidBrush(Ui.Text);
                using var bHi = new SolidBrush(Ui.TextHi);
                using var bSel = new SolidBrush(Ui.AccentSoft);

                bool hasSel = _selAnchor >= 0 && _selCaret >= 0 && _selAnchor != _selCaret;
                int selA = Math.Min(_selAnchor, _selCaret), selB = Math.Max(_selAnchor, _selCaret);
                float top = PadY + scrollY;

                for (int i = first; i <= last; i++)
                {
                    string line = _lines[i];
                    float y = top + i * lineH;
                    int ls = _lineStarts[i];
                    int le = ls + line.Length;

                    int hiFrom = hasSel ? Math.Max(selA, ls) : 0;
                    int hiTo = hasSel ? Math.Min(selB, le) : 0;
                    bool touched = hasSel && hiTo > hiFrom;

                    if (!touched)
                    {
                        DrawRun(g, line, 0, line.Length, y, hl: false, bMuted, bText, bHi);
                    }
                    else
                    {
                        g.FillRectangle(bSel, PadX + (hiFrom - ls) * _charW, y, (hiTo - hiFrom) * _charW, lineH - 2);
                        DrawRun(g, line, 0, hiFrom - ls, y, hl: false, bMuted, bText, bHi);
                        DrawRun(g, line, hiFrom - ls, hiTo - ls, y, hl: true, bMuted, bText, bHi);
                        DrawRun(g, line, hiTo - ls, line.Length, y, hl: false, bMuted, bText, bHi);
                    }
                }
            }

            if (Focused)
            {
                using var pen = new Pen(Ui.FocusRing);
                g.DrawRectangle(pen, 0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
            }
        }

        private void DrawRun(Graphics g, string line, int from, int to, float y, bool hl, Brush bMuted, Brush bText, Brush bHi)
        {
            if (to <= from) return;
            int offEnd = Math.Min(OffsetChars, to);
            if (from < offEnd)
            {
                int s = from, e = offEnd;
                if (e > s) g.DrawString(line[s..e], Font, hl ? bHi : bMuted, PadX + s * _charW, y, Sf);
            }
            if (to > OffsetChars)
            {
                int s = Math.Max(from, OffsetChars), e = to;
                if (e > s) g.DrawString(line[s..e], Font, hl ? bHi : bText, PadX + s * _charW, y, Sf);
            }
        }

        private int HitTestPos(Point pt, out int lineIdx)
        {
            lineIdx = -1;
            if (_lines.Length == 0) return -1;
            if (_charW <= 0)
            {
                using var g = CreateGraphics();
                _charW = MeasureCharWidth(g);
            }
            int lineH = LineH;
            int y = pt.Y - AutoScrollPosition.Y - PadY;
            int li = Math.Clamp(y / lineH, 0, _lines.Length - 1);
            int col = (int)Math.Round((pt.X - PadX) / Math.Max(1f, _charW));
            col = Math.Clamp(col, 0, _lines[li].Length);
            lineIdx = li;
            return _lineStarts[li] + col;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button != MouseButtons.Left) return;
            int pos = HitTestPos(e.Location, out _);
            if (pos < 0) return;
            if ((ModifierKeys & Keys.Shift) == Keys.Shift && _selAnchor >= 0)
            {
                _selCaret = pos;
            }
            else
            {
                _selAnchor = pos;
                _selCaret = pos;
            }
            _dragging = true;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;
            int pos = HitTestPos(e.Location, out _);
            if (pos >= 0 && pos != _selCaret)
            {
                _selCaret = pos;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _dragging = false;
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            HitTestPos(e.Location, out int li);
            if (li < 0) return;
            _selAnchor = _lineStarts[li];
            _selCaret = _selAnchor + _lines[li].Length;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            Invalidate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Control && e.KeyCode == Keys.C)
            {
                string sel = SelectedText();
                if (sel.Length > 0)
                {
                    try { Clipboard.SetText(sel); } catch { /* clipboard busy */ }
                }
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            else if (e.Control && e.KeyCode == Keys.A)
            {
                _selAnchor = 0;
                _selCaret = _pageText.Length;
                Invalidate();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        protected override void OnScroll(ScrollEventArgs se)
        {
            base.OnScroll(se);
            Invalidate();
        }

        protected override void OnResize(EventArgs eventargs)
        {
            base.OnResize(eventargs);
            UpdateExtent();
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    }
}
