using System.Globalization;
using BiosStudio.App.Controls;
using BiosStudio.App.Session;
using BiosStudio.App.Theme;
using BiosStudio.Codecs.Legacy;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.App.Views;

/// <summary>
/// Tab 6: Boot Logos, Embedded Images &amp; Theme Recolor Hub.
/// Modularized 3-sub-tab studio workbench:
/// 1) Image &amp; Logo Slots (all 6 UEFI vendor models + Legacy Award AWBM/EPA &amp; AMI/Phoenix logos)
/// 2) Single-Slot HSV Recolor (live 90ms debounced preview + gray protection via DarkTrackBar)
/// 3) Whole-Theme Batch Color Remap (revived &amp; modernized ThemeColorPanel with lazy inventory scan)
/// v2 layout (design brief §4.6): page header, pill sub-tabs, gallery grid of thumbnail cards with an accent
/// selection ring on the left and a preview card with checkerboard panes + bottom-left action buttons.
/// </summary>
public sealed class CustomizeView : UserControl
{
    private StudioSession? _session;
    private int _sessionGen;
    private int _subTab = -1;

    private readonly UiPageHeader _pageHeader = new();
    private readonly UiPillTabs _tabs = new();
    private readonly Panel _host = new();
    private readonly Panel[] _pages = new Panel[3];

    // Queued operations tracked by slot index for clean replacement / clear
    private readonly Dictionary<int, List<PatchOperation>> _slotOps = new();

    // ---- Sub-tab 0: Image & Logo Slots ----
    private readonly UiSearchBox _imgFilter = new();
    private readonly UiToggle _chkBootLogosOnly = new();
    private readonly UiCustomGallery _imgGallery = new();
    private readonly UiCustomPreviewPane _imgPvOrig = new();
    private readonly UiCustomPreviewPane _imgPvNew = new();
    private readonly Label _imgInfoOrig = new();
    private readonly Label _imgInfoNew = new();
    private readonly UiButton _bImgLoad = new();
    private readonly UiButton _bImgExport = new();
    private readonly UiButton _bImgApply = new();
    private readonly UiButton _bImgClear = new();
    private readonly Dictionary<int, (byte[] Data, string Path)> _imgCandidates = new();
    private bool _imgBusy;

    // ---- Sub-tab 1: Single-Slot HSV Recolor ----
    private readonly UiSearchBox _recFilter = new();
    private readonly UiCustomGallery _recGallery = new();
    private readonly UiCustomPreviewPane _recPvOrig = new();
    private readonly UiCustomPreviewPane _recPvNew = new();
    private readonly Label _recInfo = new();
    private readonly DarkTrackBar _tHue = new();
    private readonly DarkTrackBar _tSat = new();
    private readonly DarkTrackBar _tVal = new();
    private readonly Label _lHue = new();
    private readonly Label _lSat = new();
    private readonly Label _lVal = new();
    private readonly CheckBox _chkRecGray = new();
    private readonly UiButton _bRecApply = new();
    private readonly UiButton _bRecReset = new();
    private readonly UiButton _bRecClear = new();
    private readonly System.Windows.Forms.Timer _recTimer = new() { Interval = 90 };
    private Bitmap? _recSrcBmp;
    private int _recSrcSlot = -1;
    private int _recGen;
    private bool _recBusy;

    // ---- Sub-tab 2: Whole-Theme Batch Color Remap ----
    private sealed class ThemeColorGroup
    {
        public long Total;
        public long R, G, B;
        public readonly Dictionary<int, long> PerSlot = new();
        public Color Rep => Color.FromArgb(
            Math.Clamp((int)(R / Math.Max(1, Total)), 0, 255),
            Math.Clamp((int)(G / Math.Max(1, Total)), 0, 255),
            Math.Clamp((int)(B / Math.Max(1, Total)), 0, 255));
        public string Hex => $"#{Rep.R:X2}{Rep.G:X2}{Rep.B:X2}";
        public int SlotCount => PerSlot.Count;
    }

    private readonly List<ThemeColorGroup> _themeGroups = new();
    private bool _themeScanStarted;
    private readonly DataGridView _themeGrid = new();
    private readonly UiSearchBox _themeFilter = new();
    private readonly UiCustomPreviewPane _themePvOrig = new();
    private readonly UiCustomPreviewPane _themePvNew = new();
    private readonly Label _themeInfo = new();
    private readonly TextBox _txtThemeHex = new();
    private readonly Panel _swThemeDst = new();
    private readonly UiButton _bThemePick = new();
    private readonly DarkTrackBar _tThemeTol = new();
    private readonly Label _lThemeTol = new();
    private readonly CheckBox _chkThemeGray = new();
    private readonly UiButton _bThemeApply = new();
    private readonly UiButton _bThemeClear = new();
    private readonly System.Windows.Forms.Timer _themeTimer = new() { Interval = 120 };
    private Color? _themeDstColor;
    private ThemeColorGroup? _selThemeGroup;
    private Bitmap? _themePvCache;
    private int _themePvSlot = -1;
    private int _themeGen;
    private bool _themeSetHex;
    private bool _themeBusy;

    public event Action<string>? StatusMessage;

    public CustomizeView()
    {
        BackColor = Ui.Bg;
        Dock = DockStyle.Fill;
        BuildUi();

        _recTimer.Tick += (_, _) => { _recTimer.Stop(); RecomputeRecolorPreviewAsync(); };
        _themeTimer.Tick += (_, _) => { _themeTimer.Stop(); RecomputeThemePreviewAsync(); };
        SwitchSubTab(0);
    }

    public void Bind(StudioSession? session)
    {
        _session = session;
        _sessionGen++;
        _slotOps.Clear();
        _imgCandidates.Clear();
        _themeGroups.Clear();
        _themeScanStarted = false;
        _selThemeGroup = null;
        // Invalidate any in-flight preview recompute for the previous session.
        _recGen++;
        _themeGen++;
        // QC F4: a recipe/image/theme task from the previous session keeps running in the background; its stale
        // completion is discarded by the generation guards, so the busy flags and action buttons must not stay
        // stuck on the new session until that old task happens to finish.
        _imgBusy = false;
        _recBusy = false;
        _themeBusy = false;
        _bImgApply.Enabled = true;
        _bRecApply.Enabled = true;
        _bThemeApply.Enabled = true;
        // Detach (and dispose owned) preview bitmaps before releasing their backing caches so a
        // pane can never paint a disposed bitmap after rebinding.
        ReleasePreviewImages();
        _recSrcBmp?.Dispose(); _recSrcBmp = null; _recSrcSlot = -1;
        _themePvCache?.Dispose(); _themePvCache = null; _themePvSlot = -1;
        _imgGallery.ClearThumbnailCache();
        _recGallery.ClearThumbnailCache();
        // Reset the slot filters for the new ROM.
        _imgFilter.Text = "";
        _chkBootLogosOnly.Checked = false;

        PopulateSlotGrids();
        _themeGrid.Rows.Clear();
        _themeInfo.Text = "Switch to 'Theme Colour Remap' to scan image slots and extract UI palette clusters.";
        UiTip.Set(_themeInfo, _themeInfo.Text);

        if (_subTab == 2 && _session != null && _session.ImageSlots.Count > 0)
            StartThemeInventoryScanAsync();
    }

    public void OpenBootLogos()
    {
        SwitchSubTab(0);
        bool hasLogos = _session != null && _session.ImageSlots.Any(IsBootLogoSlot);
        _chkBootLogosOnly.Checked = hasLogos;
        ApplyImageFilter();
        var first = _imgGallery.SelectedSlot;
        if (first != null) _imgGallery.SelectSlot(first.Index, raiseEvent: true);
    }

    private void BuildUi()
    {
        var root = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Bg };

        _pageHeader.Title = "Customize";
        _pageHeader.Subtitle = "Boot logos, embedded images and theme colour remaps for the loaded firmware.";

        var headerHost = new Panel
        {
            Dock = DockStyle.Top,
            BackColor = Ui.Bg,
            Padding = new Padding(UiMetrics.PadXl, 18, UiMetrics.PadXl, 8),
        };
        _pageHeader.Dock = DockStyle.Fill;
        headerHost.Controls.Add(_pageHeader);
        headerHost.Height = 18 + _pageHeader.Height + 10;

        var body = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Bg, Padding = new Padding(UiMetrics.PadXl, 0, UiMetrics.PadXl, 16) };

        // ---- Segmented pill sub-tab strip ----
        var tabsHost = new Panel { Dock = DockStyle.Top, Height = 60, BackColor = Ui.Bg, Padding = new Padding(0, 0, 0, 12) };
        _tabs.Dock = DockStyle.Fill;
        _tabs.AccessibleName = "Customize sections";
        _tabs.AddTab("Image && Logo Slots");
        _tabs.AddTab("Single-Slot HSV Recolor");
        _tabs.AddTab("Theme Colour Remap");
        _tabs.SelectedIndexChanged += (_, _) => SwitchSubTab(_tabs.SelectedIndex);
        tabsHost.Controls.Add(_tabs);

        _host.Dock = DockStyle.Fill;
        _host.BackColor = Ui.Bg;

        _pages[0] = BuildImageSlotsPage();
        _pages[1] = BuildRecolorPage();
        _pages[2] = BuildThemeRemapPage();

        foreach (var p in _pages)
        {
            p.Dock = DockStyle.Fill;
            p.Visible = false;
            _host.Controls.Add(p);
        }

        body.Controls.Add(_host);
        body.Controls.Add(tabsHost);
        _host.BringToFront();

        root.Controls.Add(body);
        root.Controls.Add(headerHost);
        Controls.Add(root);
    }

    private void SwitchSubTab(int idx)
    {
        if (idx < 0 || idx >= _pages.Length) return;
        if (_subTab == idx)
        {
            if (_tabs.SelectedIndex != idx) _tabs.SelectedIndex = idx;
            return;
        }
        _subTab = idx;
        for (int i = 0; i < _pages.Length; i++)
            _pages[i].Visible = i == idx;
        if (_tabs.SelectedIndex != idx) _tabs.SelectedIndex = idx;

        if (idx == 2 && _session != null && _session.ImageSlots.Count > 0 && !_themeScanStarted)
            StartThemeInventoryScanAsync();
    }

    // ================= Shared layout helpers =================

    private static SplitContainer MakeSplit(int panel1Min, int panel2Min, double ratio)
    {
        var split = new SplitContainer { Dock = DockStyle.Fill, BackColor = Ui.Bg, SplitterWidth = 8 };
        split.Panel1.BackColor = Ui.Bg;
        split.Panel2.BackColor = Ui.Bg;
        split.Panel1.Padding = new Padding(0, 0, 8, 0);
        split.Panel2.Padding = new Padding(8, 0, 0, 0);
        UiSetupUi.InitSplit(split, panel1Min, panel2Min, ratio);
        return split;
    }

    private static FlowLayoutPanel ActionFlow()
    {
        return new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Ui.Card,
            Padding = new Padding(0, 10, 0, 0),
            Margin = Padding.Empty,
        };
    }

    private static UiButton BarButton(UiButton b, string text, string? glyph, UiButtonVariant variant, string tip, Action onClick)
    {
        b.Text = text;
        b.Glyph = glyph;
        b.Variant = variant;
        b.AutoFit = true;
        b.Margin = new Padding(0, 0, 8, 4);
        b.AccessibleName = tip.Replace("…", "");
        UiTip.Set(b, tip);
        b.Click += (_, _) => onClick();
        return b;
    }

    private static Label PreviewHeading(string text) => new()
    {
        Text = text,
        Font = Ui.NameFont,
        ForeColor = Ui.Text,
        AutoSize = false,
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.BottomLeft,
        UseMnemonic = false,
        Margin = Padding.Empty,
    };

    private static Label InfoLabel() => new()
    {
        AutoSize = false,
        Dock = DockStyle.Fill,
        ForeColor = Ui.Muted,
        Font = Ui.SmallFont,
        TextAlign = ContentAlignment.TopLeft,
        UseMnemonic = false,
        Margin = new Padding(0, 2, 0, 0),
    };

    private static Panel SearchHost(UiSearchBox box, Control? right = null)
    {
        var host = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = Ui.Card, Padding = new Padding(0, 0, 0, 10) };
        if (right != null)
        {
            var tlp = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Ui.Card, Margin = Padding.Empty, Padding = Padding.Empty };
            tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            tlp.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            box.Dock = DockStyle.Fill;
            box.Margin = new Padding(0, 0, 12, 0);
            right.Anchor = AnchorStyles.Left;
            right.Margin = new Padding(0, 5, 0, 0);
            tlp.Controls.Add(box, 0, 0);
            tlp.Controls.Add(right, 1, 0);
            host.Controls.Add(tlp);
        }
        else
        {
            box.Dock = DockStyle.Fill;
            host.Controls.Add(box);
        }
        return host;
    }

    // ================= Sub-Tab 0: Image & Logo Slots =================

    private Panel BuildImageSlotsPage()
    {
        var page = new Panel { BackColor = Ui.Bg };
        var split = MakeSplit(400, 420, 0.52);

        // Left card: gallery of slot cards
        var cardGallery = new UiCard { Title = "Image & logo slots", Subtitle = "Select a slot to preview it; double-click or press Enter to load a replacement", Dock = DockStyle.Fill };
        _imgFilter.PlaceholderText = "Filter slots by name, format, dims (1920x1080), model, offset…";
        _imgFilter.Clearable = true;
        _imgFilter.SetAccessible("Filter image slots");
        UiTip.Set(_imgFilter, "Filter the image slot gallery by name, format, dimensions, model or offset");
        _imgFilter.TextChanged += (_, _) => ApplyImageFilter();

        Ui.DarkCheck(_chkBootLogosOnly);
        _chkBootLogosOnly.Text = "Boot logos";
        _chkBootLogosOnly.AccessibleName = "Show boot logos only";
        UiTip.Set(_chkBootLogosOnly, "Show only boot logo slots");
        _chkBootLogosOnly.CheckedChanged += (_, _) => ApplyImageFilter();

        _imgGallery.BackColor = Ui.Card;
        _imgGallery.Dock = DockStyle.Fill;
        _imgGallery.StatusText = SlotStatusText;
        _imgGallery.SelectionChanged += (_, _) => ShowSelectedImageSlot();
        _imgGallery.ItemActivated += (_, _) => LoadReplacementImage();

        cardGallery.Content.Controls.Add(_imgGallery);
        cardGallery.Content.Controls.Add(SearchHost(_imgFilter, _chkBootLogosOnly));
        _imgGallery.BringToFront();

        // Right card: previews + actions
        var cardPreview = new UiCard { Title = "Slot preview", Subtitle = "Original slot image and the queued replacement", Dock = DockStyle.Fill };
        var actions = ActionFlow();
        BarButton(_bImgLoad, "Load replacement…", "upload", UiButtonVariant.Secondary,
            "Load a replacement image (PNG / JPEG / BMP / AWBM / EPA) for the selected slot", LoadReplacementImage);
        BarButton(_bImgApply, "Apply swap", "bolt", UiButtonVariant.Primary,
            "Prepare and queue the image swap for the selected slot", ApplyImageSwapAsync);
        BarButton(_bImgClear, "Clear swap", "x", UiButtonVariant.Secondary,
            "Remove the queued swap for the selected slot", () => ClearSlotOps(SelectedImageSlot));
        BarButton(_bImgExport, "Export original…", "extract", UiButtonVariant.Secondary,
            "Export the original image bytes of the selected slot to a file", ExportOriginalSlot);
        actions.Controls.AddRange([_bImgLoad, _bImgApply, _bImgClear, _bImgExport]);

        var tlp = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, BackColor = Ui.Card, Padding = Padding.Empty, Margin = Padding.Empty };
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));

        tlp.Controls.Add(PreviewHeading("Original image"), 0, 0);
        _imgPvOrig.Dock = DockStyle.Fill;
        _imgPvOrig.Margin = new Padding(0, 2, 0, 0);
        tlp.Controls.Add(_imgPvOrig, 0, 1);
        _imgPvOrig.EmptyText = "Select an image slot to preview the original image.";
        tlp.Controls.Add(ConfigureInfoLabel(_imgInfoOrig), 0, 2);

        tlp.Controls.Add(PreviewHeading("Replacement preview"), 0, 3);
        _imgPvNew.Dock = DockStyle.Fill;
        _imgPvNew.Margin = new Padding(0, 2, 0, 0);
        tlp.Controls.Add(_imgPvNew, 0, 4);
        _imgPvNew.EmptyText = "";
        tlp.Controls.Add(ConfigureInfoLabel(_imgInfoNew), 0, 5);

        cardPreview.Content.Controls.Add(tlp);
        cardPreview.Content.Controls.Add(actions);
        tlp.BringToFront();

        split.Panel1.Controls.Add(cardGallery);
        split.Panel2.Controls.Add(cardPreview);
        page.Controls.Add(split);
        return page;
    }

    /// <summary>Muted wrapping info label inside a preview card row.</summary>
    private static Label ConfigureInfoLabel(Label l)
    {
        l.AutoSize = false;
        l.Dock = DockStyle.Fill;
        l.ForeColor = Ui.Muted;
        l.Font = Ui.SmallFont;
        l.TextAlign = ContentAlignment.TopLeft;
        l.UseMnemonic = false;
        l.Margin = new Padding(0, 2, 0, 0);
        return l;
    }

    // ================= Sub-Tab 1: Single-Slot HSV Recolor =================

    private Panel BuildRecolorPage()
    {
        var page = new Panel { BackColor = Ui.Bg };
        var split = MakeSplit(380, 440, 0.46);

        var cardGallery = new UiCard { Title = "Image slots", Subtitle = "Select a slot to recolor; adjust hue / saturation / brightness on the right", Dock = DockStyle.Fill };
        _recFilter.PlaceholderText = "Filter slots for HSV recolor…";
        _recFilter.Clearable = true;
        _recFilter.SetAccessible("Filter recolor slots");
        UiTip.Set(_recFilter, "Filter the image slots available for HSV recolor");
        _recFilter.TextChanged += (_, _) => ApplyRecolorFilter();

        _recGallery.BackColor = Ui.Card;
        _recGallery.Dock = DockStyle.Fill;
        _recGallery.StatusText = SlotStatusText;
        _recGallery.SelectionChanged += (_, _) => ShowSelectedRecolorSlot();

        cardGallery.Content.Controls.Add(_recGallery);
        cardGallery.Content.Controls.Add(SearchHost(_recFilter));
        _recGallery.BringToFront();

        var cardPreview = new UiCard { Title = "HSV recolor preview", Subtitle = "Live preview with optional gray protection", Dock = DockStyle.Fill };
        var actions = ActionFlow();
        BarButton(_bRecApply, "Apply HSV recolor", "bolt", UiButtonVariant.Primary,
            "Encode and queue the HSV recolor for the selected slot", ApplyRecolorAsync);
        BarButton(_bRecReset, "Reset sliders", null, UiButtonVariant.Secondary,
            "Reset hue, saturation and brightness to zero", () =>
            {
                _tHue.Value = 0;
                _tSat.Value = 0;
                _tVal.Value = 0;
                ScheduleRecolorPreview();
            });
        BarButton(_bRecClear, "Clear recolor", "x", UiButtonVariant.Secondary,
            "Remove the queued recolor for the selected slot", () => ClearSlotOps(SelectedRecolorSlot));
        actions.Controls.AddRange([_bRecApply, _bRecReset, _bRecClear]);

        var tlp = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, BackColor = Ui.Card, Padding = Padding.Empty, Margin = Padding.Empty };
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 36f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 36f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 150f));

        tlp.Controls.Add(PreviewHeading("Original"), 0, 0);
        _recPvOrig.Dock = DockStyle.Fill;
        _recPvOrig.Margin = new Padding(0, 2, 0, 0);
        _recPvOrig.EmptyText = "Select an image slot to preview it.";
        tlp.Controls.Add(_recPvOrig, 0, 1);

        tlp.Controls.Add(PreviewHeading("Live HSV preview"), 0, 2);
        _recPvNew.Dock = DockStyle.Fill;
        _recPvNew.Margin = new Padding(0, 2, 0, 0);
        tlp.Controls.Add(_recPvNew, 0, 3);

        tlp.Controls.Add(ConfigureInfoLabel(_recInfo), 0, 4);
        _recInfo.Margin = new Padding(0, 2, 0, 4);

        var sliders = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 4, BackColor = Ui.Card, Margin = Padding.Empty, Padding = Padding.Empty };
        sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80f));
        sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 58f));
        for (int r = 0; r < 4; r++) sliders.RowStyles.Add(new RowStyle(SizeType.Absolute, 34f));

        AddSliderRow(sliders, 0, "Hue", _tHue, _lHue, -180, 180, ScheduleRecolorPreview);
        AddSliderRow(sliders, 1, "Saturation", _tSat, _lSat, -100, 100, ScheduleRecolorPreview);
        AddSliderRow(sliders, 2, "Brightness", _tVal, _lVal, -100, 100, ScheduleRecolorPreview);

        Ui.DarkCheck(_chkRecGray);
        _chkRecGray.Checked = true;
        _chkRecGray.Text = "Protect grays (preserve neutral backgrounds && text)";
        _chkRecGray.Margin = new Padding(2, 6, 0, 0);
        _chkRecGray.AccessibleName = "Protect grays during recolor";
        UiTip.Set(_chkRecGray, "Preserve neutral gray backgrounds and text while recoloring");
        _chkRecGray.CheckedChanged += (_, _) => ScheduleRecolorPreview();
        sliders.Controls.Add(_chkRecGray, 1, 3);
        sliders.SetColumnSpan(_chkRecGray, 2);
        tlp.Controls.Add(sliders, 0, 5);

        cardPreview.Content.Controls.Add(tlp);
        cardPreview.Content.Controls.Add(actions);
        tlp.BringToFront();

        split.Panel1.Controls.Add(cardGallery);
        split.Panel2.Controls.Add(cardPreview);
        page.Controls.Add(split);
        return page;
    }

    // ================= Sub-Tab 2: Whole-Theme Batch Color Remap =================

    private Panel BuildThemeRemapPage()
    {
        var page = new Panel { BackColor = Ui.Bg };
        var split = MakeSplit(380, 440, 0.46);

        var cardGallery = new UiCard { Title = "Theme colour clusters", Subtitle = "Dominant colours extracted from every image slot", Dock = DockStyle.Fill };
        _themeFilter.PlaceholderText = "Filter extracted UI theme palette by #HEX…";
        _themeFilter.Clearable = true;
        _themeFilter.SetAccessible("Filter theme colour clusters");
        UiTip.Set(_themeFilter, "Filter the extracted colour clusters by hex value");
        _themeFilter.TextChanged += (_, _) => FilterThemeGrid();

        Ui.DarkGrid(_themeGrid);
        _themeGrid.Dock = DockStyle.Fill;
        _themeGrid.AccessibleName = "Theme colour clusters";
        _themeGrid.Columns.Add(Ui.GridCol("", 44));
        var colHex = Ui.GridCol("Hex", 86);
        colHex.DefaultCellStyle.Font = Ui.MonoSmall;
        _themeGrid.Columns.Add(colHex);
        _themeGrid.Columns.Add(Ui.GridCol("Pixels", 96));
        _themeGrid.Columns.Add(Ui.GridCol("Slots", 58));
        _themeGrid.Columns.Add(Ui.GridCol("Top Slots", 140, fill: true));
        _themeGrid.SelectionChanged += (_, _) => SelectThemeGroup();

        cardGallery.Content.Controls.Add(_themeGrid);
        cardGallery.Content.Controls.Add(SearchHost(_themeFilter));
        _themeGrid.BringToFront();

        var cardPreview = new UiCard { Title = "Theme remap preview", Subtitle = "Remap one colour across every slot that uses it", Dock = DockStyle.Fill };
        var actions = ActionFlow();
        BarButton(_bThemeApply, "Apply theme remap", "bolt", UiButtonVariant.Primary,
            "Remap the selected colour across its image slots and queue the edits", ApplyThemeRemapAsync);
        BarButton(_bThemeClear, "Clear colour remap", "x", UiButtonVariant.Secondary,
            "Clear the queued remaps for the selected colour", ClearSelectedThemeColor);
        actions.Controls.AddRange([_bThemeApply, _bThemeClear]);

        var tlp = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, BackColor = Ui.Card, Padding = Padding.Empty, Margin = Padding.Empty };
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 34f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 34f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 150f));

        tlp.Controls.Add(PreviewHeading("Original (top slot of selected colour)"), 0, 0);
        _themePvOrig.Dock = DockStyle.Fill;
        _themePvOrig.Margin = new Padding(0, 2, 0, 0);
        _themePvOrig.EmptyText = "Select a colour cluster to preview its top slot.";
        tlp.Controls.Add(_themePvOrig, 0, 1);

        tlp.Controls.Add(PreviewHeading("Live theme remap preview"), 0, 2);
        _themePvNew.Dock = DockStyle.Fill;
        _themePvNew.Margin = new Padding(0, 2, 0, 0);
        tlp.Controls.Add(_themePvNew, 0, 3);

        tlp.Controls.Add(ConfigureInfoLabel(_themeInfo), 0, 4);
        _themeInfo.Margin = new Padding(0, 2, 0, 4);

        var ctrl = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 3, BackColor = Ui.Card, Margin = Padding.Empty, Padding = Padding.Empty };
        ctrl.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84f));
        ctrl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        ctrl.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 58f));
        for (int r = 0; r < 3; r++) ctrl.RowStyles.Add(new RowStyle(SizeType.Absolute, 36f));

        ctrl.Controls.Add(new Label { Text = "New colour", AutoSize = true, ForeColor = Ui.Muted, Font = Ui.SmallFont, Margin = new Padding(2, 9, 0, 0), UseMnemonic = false }, 0, 0);
        var cflow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Ui.Card, Margin = Padding.Empty };
        Ui.DarkText(_txtThemeHex);
        _txtThemeHex.Font = Ui.MonoSmall;
        _txtThemeHex.Text = "#4FC3F7";
        _txtThemeHex.AccessibleName = "Target colour as hex";
        int hh = _txtThemeHex.PreferredHeight + 2;
        var hwrap = Ui.WrapFrame(_txtThemeHex);
        hwrap.Size = new Size(92, hh);
        hwrap.Margin = new Padding(0, Math.Max(0, (32 - hh) / 2), 6, 0);
        _txtThemeHex.TextChanged += (_, _) => OnThemeHexChanged();
        _swThemeDst.BackColor = Ui.Accent;
        _swThemeDst.Size = new Size(24, 24);
        _swThemeDst.AccessibleName = "Target colour swatch";
        var swWrap = Ui.WrapFrame(_swThemeDst);
        swWrap.Size = new Size(26, 26);
        swWrap.Margin = new Padding(0, 4, 6, 0);
        BarButton(_bThemePick, "Pick…", "edit", UiButtonVariant.Secondary,
            "Pick the target colour with the colour dialog", PickThemeColor);
        _bThemePick.Margin = new Padding(0, 2, 0, 4);
        cflow.Controls.AddRange([hwrap, swWrap, _bThemePick]);
        ctrl.Controls.Add(cflow, 1, 0);
        ctrl.SetColumnSpan(cflow, 2);

        AddSliderRow(ctrl, 1, "Tolerance", _tThemeTol, _lThemeTol, 8, 128, () => { _lThemeTol.Text = _tThemeTol.Value.ToString(); _themeTimer.Stop(); _themeTimer.Start(); });
        _tThemeTol.Value = 48;
        _lThemeTol.Text = "48";

        Ui.DarkCheck(_chkThemeGray);
        _chkThemeGray.Text = "Protect low-saturation pixels (keep dark UI chrome stable)";
        _chkThemeGray.Margin = new Padding(2, 6, 0, 0);
        _chkThemeGray.AccessibleName = "Protect low-saturation pixels during theme remap";
        UiTip.Set(_chkThemeGray, "Keep near-gray pixels (dark UI chrome, text) untouched while remapping");
        _chkThemeGray.CheckedChanged += (_, _) => { _themeTimer.Stop(); _themeTimer.Start(); };
        ctrl.Controls.Add(_chkThemeGray, 1, 2);
        ctrl.SetColumnSpan(_chkThemeGray, 2);

        tlp.Controls.Add(ctrl, 0, 5);

        cardPreview.Content.Controls.Add(tlp);
        cardPreview.Content.Controls.Add(actions);
        tlp.BringToFront();

        split.Panel1.Controls.Add(cardGallery);
        split.Panel2.Controls.Add(cardPreview);
        page.Controls.Add(split);
        return page;
    }

    // ================= Shared UI Helpers =================

    private static void AddSliderRow(TableLayoutPanel tlp, int row, string name, DarkTrackBar tb, Label valLbl, int min, int max, Action onChanged)
    {
        tlp.Controls.Add(new Label { Text = name, AutoSize = true, ForeColor = Ui.Muted, Font = Ui.SmallFont, Margin = new Padding(2, 8, 0, 0), UseMnemonic = false }, 0, row);
        tb.Minimum = min; tb.Maximum = max; tb.Value = Math.Clamp(0, min, max); tb.Dock = DockStyle.Fill; tb.Margin = Padding.Empty;
        tb.AccessibleName = name + " slider";
        tb.ValueChanged += (_, _) => onChanged();
        valLbl.AutoSize = false; valLbl.Size = new Size(52, 22); valLbl.ForeColor = Ui.Text; valLbl.Font = Ui.MonoSmall; valLbl.Margin = new Padding(4, 5, 0, 0);
        valLbl.TextAlign = ContentAlignment.MiddleLeft;
        tlp.Controls.Add(tb, 1, row);
        tlp.Controls.Add(valLbl, 2, row);
    }

    private static bool IsBootLogoSlot(ImageSlot s) =>
        s.Format is ImageFormatKind.AwardAwbm or ImageFormatKind.AwardEpa
        || s.Model.ToString().Contains("Logo", StringComparison.OrdinalIgnoreCase)
        || s.Description.Contains("Boot Logo", StringComparison.OrdinalIgnoreCase)
        || s.Description.Contains("OemLogo", StringComparison.OrdinalIgnoreCase)
        || s.Description.Contains("Splash", StringComparison.OrdinalIgnoreCase)
        || s.Description.Contains("Bgrt", StringComparison.OrdinalIgnoreCase)
        || s.Description.Contains("Aorus", StringComparison.OrdinalIgnoreCase)
        || s.Description.Contains("7BB28B99", StringComparison.OrdinalIgnoreCase);

    /// <summary>Status chip shown on a gallery card: queued state or boot-logo badge.</summary>
    private string? SlotStatusText(ImageSlot s)
    {
        if (_slotOps.ContainsKey(s.Index)) return "Queued";
        return IsBootLogoSlot(s) ? "Boot logo" : null;
    }

    private void PopulateSlotGrids()
    {
        if (_session == null)
        {
            _imgGallery.SetItems(Array.Empty<ImageSlot>());
            _recGallery.SetItems(Array.Empty<ImageSlot>());
            return;
        }
        int bootLogoCount = _session.ImageSlots.Count(IsBootLogoSlot);
        _tabs.SetTabText(0, $"Image && Logo Slots ({_session.ImageSlots.Count})");
        _chkBootLogosOnly.Text = bootLogoCount > 0 ? $"Boot logos ({bootLogoCount})" : "Boot logos";

        ApplyImageFilter();
        ApplyRecolorFilter();
    }

    private IEnumerable<ImageSlot> OrderedSlots() =>
        (_session?.ImageSlots ?? Array.Empty<ImageSlot>()).OrderByDescending(IsBootLogoSlot).ThenBy(s => s.Index);

    private static bool SlotMatches(ImageSlot s, string f)
    {
        if (f.Length == 0) return true;
        return s.Format.ToString().Contains(f, StringComparison.OrdinalIgnoreCase)
            || $"{s.Width}x{s.Height}".Contains(f, StringComparison.OrdinalIgnoreCase)
            || s.Model.ToString().Contains(f, StringComparison.OrdinalIgnoreCase)
            || $"0x{s.Offset:X8}".Contains(f, StringComparison.OrdinalIgnoreCase)
            || s.Description.Contains(f, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyImageFilter()
    {
        if (_session == null) { _imgGallery.SetItems(Array.Empty<ImageSlot>()); return; }
        string f = _imgFilter.Text.Trim();
        bool logosOnly = _chkBootLogosOnly.Checked;
        _imgGallery.SetItems(OrderedSlots().Where(s => (!logosOnly || IsBootLogoSlot(s)) && SlotMatches(s, f)).ToList());
    }

    private void ApplyRecolorFilter()
    {
        if (_session == null) { _recGallery.SetItems(Array.Empty<ImageSlot>()); return; }
        string f = _recFilter.Text.Trim();
        _recGallery.SetItems(OrderedSlots().Where(s => SlotMatches(s, f)).ToList());
    }

    private ImageSlot? SelectedImageSlot => _imgGallery.SelectedSlot;
    private ImageSlot? SelectedRecolorSlot => _recGallery.SelectedSlot;

    // ================= Image Swap Logic =================

    private void ShowSelectedImageSlot()
    {
        var s = SelectedImageSlot;
        _imgPvOrig.Image?.Dispose(); _imgPvOrig.Image = null;
        _imgPvNew.Image?.Dispose(); _imgPvNew.Image = null;
        if (s == null)
        {
            _imgInfoOrig.Text = "";
            _imgInfoNew.Text = "";
            UiTip.Set(_imgInfoOrig, "");
            UiTip.Set(_imgInfoNew, "");
            return;
        }

        _imgPvOrig.Image = GdiImageRasterizer.DecodeToBitmap(s.OriginalImageBytes);
        _imgInfoOrig.Text = $"{s.Description}  |  Budget: {s.ByteBudget:N0} B  |  Stream: {s.CompressedStreamBudget:N0} B";
        UiTip.Set(_imgInfoOrig, _imgInfoOrig.Text);

        if (_imgCandidates.TryGetValue(s.Index, out var cand))
        {
            _imgPvNew.Image = GdiImageRasterizer.DecodeToBitmap(cand.Data);
            _imgInfoNew.Text = $"{Path.GetFileName(cand.Path)} ({cand.Data.Length:N0} B) — ready for Apply Swap";
        }
        else
        {
            _imgInfoNew.Text = "Double-click a card or click 'Load replacement…' to pick a PNG / JPEG / BMP / AWBM image.";
        }
        UiTip.Set(_imgInfoNew, _imgInfoNew.Text);
    }

    private void LoadReplacementImage()
    {
        var s = SelectedImageSlot;
        if (s == null) return;
        using var dlg = new OpenFileDialog
        {
            Title = $"Select replacement image for Slot #{s.Index} ({s.Width}x{s.Height} {s.Format})",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.epa)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.epa|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (!UiSafe.TryRun(this, StatusMessage, "Load replacement failed: ", "Load Replacement Error",
                $"Could not read '{Path.GetFileName(dlg.FileName)}':", () => File.ReadAllBytes(dlg.FileName), out byte[] data))
            return;
        _imgCandidates[s.Index] = (data, dlg.FileName);
        ShowSelectedImageSlot();
        StatusMessage?.Invoke($"Loaded replacement '{Path.GetFileName(dlg.FileName)}' ({data.Length:N0} B) for slot #{s.Index}.");
    }

    private void ExportOriginalSlot()
    {
        var s = SelectedImageSlot;
        if (s == null || s.OriginalImageBytes.Length == 0) return;
        string ext = s.Format switch
        {
            ImageFormatKind.Png => ".png",
            ImageFormatKind.Jpeg => ".jpg",
            ImageFormatKind.Bmp => ".bmp",
            ImageFormatKind.Gif => ".gif",
            ImageFormatKind.AwardAwbm or ImageFormatKind.AwardEpa => ".epa",
            _ => ".bin",
        };
        using var dlg = new SaveFileDialog
        {
            Title = $"Export Slot #{s.Index}",
            FileName = $"bios_slot_{s.Index}_{s.Width}x{s.Height}{ext}",
            Filter = "All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (!UiSafe.TryRun(this, StatusMessage, "Export slot failed: ", "Export Slot Error",
                $"Could not write '{Path.GetFileName(dlg.FileName)}':", () => File.WriteAllBytes(dlg.FileName, s.OriginalImageBytes)))
            return;
        StatusMessage?.Invoke($"Exported slot #{s.Index} ({s.OriginalImageBytes.Length:N0} B).");
    }

    private async void ApplyImageSwapAsync()
    {
        var session = _session;
        if (_imgBusy || session == null || session.ImageSlotEngine is not { } eng || SelectedImageSlot is not { } slot) return;
        if (!_imgCandidates.TryGetValue(slot.Index, out var cand))
        {
            StatusMessage?.Invoke("Load a replacement image first.");
            return;
        }

        int gen = _sessionGen;
        _imgBusy = true;
        _bImgApply.Enabled = false;
        StatusMessage?.Invoke($"Slot #{slot.Index}: preparing pinned-length image swap…");

        try
        {
            byte[] payload = ConvertForLegacyLogoIfNeeded(slot, cand.Data);
            var res = await Task.Run(() => eng.PrepareSwap(slot, payload, GdiImageRasterizer.Default, msg =>
            {
                if (!IsDisposed && !Disposing && IsHandleCreated)
                {
                    try
                    {
                        BeginInvoke(() =>
                        {
                            if (IsCurrentSession(session, gen))
                                StatusMessage?.Invoke($"Slot #{slot.Index}: {msg}");
                        });
                    }
                    catch (ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                }
            }));
            if (!IsCurrentSession(session, gen)) return;
            if (!res.Success)
            {
                StatusMessage?.Invoke($"Slot #{slot.Index} swap failed: {res.Error}");
                MessageBox.Show(this, res.Error ?? "Swap failed.", "Image Swap Failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            RegisterSlotOps(session, gen, slot.Index, res.Operations, "Customize/Image", $"Slot #{slot.Index} swap: {res.Summary}");
            RefreshSlotStatuses();
            if (SelectedImageSlot?.Index == slot.Index)
            {
                _imgPvNew.Image?.Dispose();
                _imgPvNew.Image = GdiImageRasterizer.DecodeToBitmap(payload);
                _imgInfoNew.Text = $"Queued swap: {res.Summary} — press Ctrl+S to Save ROM";
                UiTip.Set(_imgInfoNew, _imgInfoNew.Text);
            }
            StatusMessage?.Invoke($"Slot #{slot.Index} queued: {res.Summary}");
        }
        catch (Exception ex)
        {
            if (IsCurrentSession(session, gen))
                StatusMessage?.Invoke($"Slot #{slot.Index} swap failed: {ex.Message}");
        }
        finally
        {
            // Only the task that still owns the view may reset busy state; after a Bind the new session's flags
            // were reset by Bind and a stale completion must not clobber a newer operation (QC F4).
            if (IsCurrentSession(session, gen))
            {
                _imgBusy = false;
                if (!IsDisposed && !Disposing) _bImgApply.Enabled = true;
            }
        }
    }

    private static byte[] ConvertForLegacyLogoIfNeeded(ImageSlot slot, byte[] inputBytes)
    {
        if (slot.Format is ImageFormatKind.AwardAwbm or ImageFormatKind.AwardEpa &&
            !(inputBytes.Length >= 4 && inputBytes[0] == (byte)'A' && inputBytes[1] == (byte)'W' && inputBytes[2] == (byte)'B' && inputBytes[3] == (byte)'M'))
        {
            if (GdiImageRasterizer.Default.TryDecode(inputBytes, out var raw) && raw != null)
            {
                return slot.Format == ImageFormatKind.AwardAwbm
                    ? LegacyLogoCodec.EncodeAwbm16(raw)
                    : LegacyLogoCodec.EncodeBmp24(raw);
            }
        }
        return inputBytes;
    }

    // ================= Single-Slot HSV Recolor Logic =================

    private void ShowSelectedRecolorSlot()
    {
        var s = SelectedRecolorSlot;
        _recSrcBmp?.Dispose(); _recSrcBmp = null; _recSrcSlot = -1;
        _recPvOrig.Image = null;
        _recPvNew.Image?.Dispose(); _recPvNew.Image = null;
        if (s == null) { _recInfo.Text = ""; UiTip.Set(_recInfo, ""); return; }

        _recSrcBmp = GdiImageRasterizer.DecodeToBitmap(s.OriginalImageBytes);
        _recSrcSlot = s.Index;
        _recPvOrig.Image = _recSrcBmp;
        _recInfo.Text = _recSrcBmp != null
            ? $"Slot #{s.Index}: {s.Width}x{s.Height} {s.Format} (budget {s.ByteBudget:N0} B)"
            : $"Slot #{s.Index}: image format cannot be decoded for HSV recolor.";
        UiTip.Set(_recInfo, _recInfo.Text);
        ScheduleRecolorPreview();
    }

    private void ScheduleRecolorPreview()
    {
        _lHue.Text = $"{(_tHue.Value >= 0 ? "+" : "")}{_tHue.Value}°";
        _lSat.Text = $"{(_tSat.Value >= 0 ? "+" : "")}{_tSat.Value}";
        _lVal.Text = $"{(_tVal.Value >= 0 ? "+" : "")}{_tVal.Value}";
        _recTimer.Stop();
        _recTimer.Start();
    }

    private async void RecomputeRecolorPreviewAsync()
    {
        if (_recSrcBmp == null || IsDisposed || Disposing) return;
        int h = _tHue.Value, s = _tSat.Value, v = _tVal.Value;
        bool prot = _chkRecGray.Checked;
        Bitmap srcCopy;
        try { srcCopy = new Bitmap(_recSrcBmp); } catch { return; }
        int gen = ++_recGen;

        try
        {
            var bmp = await Task.Run(() =>
            {
                using (srcCopy)
                    return GdiImageRasterizer.RecolorHsv(srcCopy, h, s, v, prot);
            });
            if (gen != _recGen || IsDisposed) { bmp.Dispose(); return; }
            var old = _recPvNew.Image;
            _recPvNew.Image = bmp;
            old?.Dispose();
        }
        catch { /* ignore preview errors */ }
    }

    private async void ApplyRecolorAsync()
    {
        var session = _session;
        if (_recBusy || session == null || session.ImageSlotEngine is not { } eng || SelectedRecolorSlot is not { } slot || _recSrcBmp == null) return;
        int h = _tHue.Value, s = _tSat.Value, v = _tVal.Value;
        bool prot = _chkRecGray.Checked;
        if (h == 0 && s == 0 && v == 0) { StatusMessage?.Invoke("Move Hue, Saturation, or Brightness slider first."); return; }

        int gen = _sessionGen;
        _recBusy = true;
        _bRecApply.Enabled = false;
        var srcCopy = new Bitmap(_recSrcBmp);
        StatusMessage?.Invoke($"Slot #{slot.Index}: encoding HSV recolor…");

        try
        {
            var res = await Task.Run(() =>
            {
                using (srcCopy)
                using (var recolored = GdiImageRasterizer.RecolorHsv(srcCopy, h, s, v, prot))
                {
                    byte[] encoded = EncodeForSlot(slot, recolored);
                    return eng.PrepareSwap(slot, encoded, GdiImageRasterizer.Default);
                }
            });

            if (!IsCurrentSession(session, gen)) return;
            if (!res.Success) { StatusMessage?.Invoke($"Recolor failed: {res.Error}"); return; }
            RegisterSlotOps(session, gen, slot.Index, res.Operations, "Customize/Recolor", $"Slot #{slot.Index} HSV (H{h} S{s} V{v}): {res.Summary}");
            RefreshSlotStatuses();
            StatusMessage?.Invoke($"Slot #{slot.Index} HSV recolor queued: {res.Summary}");
        }
        catch (Exception ex)
        {
            if (IsCurrentSession(session, gen))
                StatusMessage?.Invoke($"Recolor failed: {ex.Message}");
        }
        finally
        {
            if (IsCurrentSession(session, gen))
            {
                _recBusy = false;
                if (!IsDisposed && !Disposing) _bRecApply.Enabled = true;
            }
        }
    }

    // ================= Whole-Theme Batch Color Remap Logic =================

    private async void StartThemeInventoryScanAsync()
    {
        try
        {
            var session = _session;
            if (_themeScanStarted || session == null || IsDisposed || Disposing) return;
            _themeScanStarted = true;
            int gen = _sessionGen;
            var slots = session.ImageSlots;
            _themeInfo.Text = $"Scanning {slots.Count} image slot(s) to extract UI theme color clusters…";
            UiTip.Set(_themeInfo, _themeInfo.Text);

            var groups = await Task.Run(() => ScanThemeColorGroups(slots));
            if (!IsCurrentSession(session, gen)) return;

            _themeGroups.Clear();
            _themeGroups.AddRange(groups);
            _themeGrid.Rows.Clear();

            foreach (var g in _themeGroups)
            {
                var top = string.Join(", ", g.PerSlot.OrderByDescending(kv => kv.Value).Take(5).Select(kv => kv.Key));
                int r = _themeGrid.Rows.Add("", g.Hex, $"{g.Total:N0}", g.SlotCount.ToString(), top);
                _themeGrid.Rows[r].Tag = g;
                _themeGrid.Rows[r].Cells[0].Style.BackColor = g.Rep;
                _themeGrid.Rows[r].Cells[0].Style.SelectionBackColor = g.Rep;
            }

            _themeInfo.Text = $"Extracted {_themeGroups.Count} dominant theme colour(s) across {slots.Count} image slot(s).";
            UiTip.Set(_themeInfo, _themeInfo.Text);
            if (_themeGrid.Rows.Count > 0) { _themeGrid.ClearSelection(); _themeGrid.Rows[0].Selected = true; }
        }
        catch { /* guard async void boundary */ }
    }

    private static List<ThemeColorGroup> ScanThemeColorGroups(IReadOnlyList<ImageSlot> slots)
    {
        var totals = new long[4096];
        var sr = new long[4096];
        var sg = new long[4096];
        var sb = new long[4096];
        var perSlot = new int[slots.Count][];

        for (int i = 0; i < slots.Count; i++)
        {
            perSlot[i] = new int[4096];
            using var bmp = GdiImageRasterizer.DecodeToBitmap(slots[i].OriginalImageBytes);
            if (bmp == null) continue;
            int[] px = GdiImageRasterizer.ReadArgb(bmp);
            for (int k = 0; k < px.Length; k++)
            {
                int p = px[k];
                if (((p >>> 24) & 0xFF) < 16) continue;
                int r = (p >>> 16) & 0xFF, g = (p >>> 8) & 0xFF, b = p & 0xFF;
                int bi = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
                totals[bi]++; sr[bi] += r; sg[bi] += g; sb[bi] += b;
                perSlot[i][bi]++;
            }
        }

        var candidates = new List<int>();
        for (int bi = 0; bi < 4096; bi++)
            if (totals[bi] >= 120) candidates.Add(bi);
        candidates.Sort((a, b) => totals[b].CompareTo(totals[a]));

        var groups = new List<ThemeColorGroup>();
        const long mergeDist2 = 26 * 26;

        foreach (int bi in candidates)
        {
            int br = (int)(sr[bi] / totals[bi]);
            int bg = (int)(sg[bi] / totals[bi]);
            int bb = (int)(sb[bi] / totals[bi]);

            ThemeColorGroup? hit = null;
            long bestD = mergeDist2;
            foreach (var gr in groups)
            {
                var rp = gr.Rep;
                long d = (long)(rp.R - br) * (rp.R - br) + (long)(rp.G - bg) * (rp.G - bg) + (long)(rp.B - bb) * (rp.B - bb);
                if (d < bestD) { bestD = d; hit = gr; }
            }
            if (hit == null) { hit = new ThemeColorGroup(); groups.Add(hit); }

            hit.Total += totals[bi];
            hit.R += sr[bi]; hit.G += sg[bi]; hit.B += sb[bi];
            for (int si = 0; si < slots.Count; si++)
            {
                int c = perSlot[si][bi];
                if (c > 0) hit.PerSlot[si] = hit.PerSlot.TryGetValue(si, out var prev) ? prev + c : c;
            }
        }

        return groups.OrderByDescending(g => g.Total).Take(200).ToList();
    }

    private void FilterThemeGrid()
    {
        string f = _themeFilter.Text.Trim();
        foreach (DataGridViewRow row in _themeGrid.Rows)
        {
            if (f.Length == 0) { row.Visible = true; continue; }
            var g = row.Tag as ThemeColorGroup;
            row.Visible = g != null && g.Hex.Contains(f, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void SelectThemeGroup()
    {
        var g = _themeGrid.SelectedRows.Count > 0 ? _themeGrid.SelectedRows[0].Tag as ThemeColorGroup : null;
        _selThemeGroup = g;
        _themePvCache?.Dispose(); _themePvCache = null; _themePvSlot = -1;
        _themePvOrig.Image = null;
        _themePvNew.Image?.Dispose(); _themePvNew.Image = null;

        if (g == null || _session == null) return;
        _themeDstColor = g.Rep;
        _themeSetHex = true; _txtThemeHex.Text = g.Hex; _themeSetHex = false;
        _swThemeDst.BackColor = g.Rep;
        _bThemeApply.Text = $"Apply to {g.SlotCount} Slot(s)";
        _bThemeApply.FitWidth();

        int topSlot = g.PerSlot.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault(-1);
        if (topSlot >= 0 && topSlot < _session.ImageSlots.Count)
        {
            _themePvSlot = topSlot;
            _themePvCache = GdiImageRasterizer.DecodeToBitmap(_session.ImageSlots[topSlot].OriginalImageBytes);
            _themePvOrig.Image = _themePvCache;
            _themeInfo.Text = $"{g.Hex} — {g.Total:N0} px across {g.SlotCount} slot(s) (preview: slot #{topSlot})";
            UiTip.Set(_themeInfo, _themeInfo.Text);
        }
        _themeTimer.Stop();
        _themeTimer.Start();
    }

    private void OnThemeHexChanged()
    {
        if (_themeSetHex) return;
        string t = _txtThemeHex.Text.Trim().TrimStart('#');
        if (t.Length == 6 && uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v))
        {
            _themeDstColor = Color.FromArgb((int)(v >> 16), (int)(v >> 8) & 0xFF, (int)v & 0xFF);
            _swThemeDst.BackColor = _themeDstColor.Value;
            _themeTimer.Stop();
            _themeTimer.Start();
        }
    }

    private void PickThemeColor()
    {
        using var dlg = new ColorDialog { FullOpen = true, SolidColorOnly = true, Color = _themeDstColor ?? _selThemeGroup?.Rep ?? Ui.Accent };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _themeDstColor = dlg.Color;
        _themeSetHex = true; _txtThemeHex.Text = $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}"; _themeSetHex = false;
        _swThemeDst.BackColor = dlg.Color;
        _themeTimer.Stop();
        _themeTimer.Start();
    }

    private async void RecomputeThemePreviewAsync()
    {
        if (_selThemeGroup == null || _themePvCache == null || _themeDstColor == null || IsDisposed || Disposing) return;
        var from = _selThemeGroup.Rep;
        var to = _themeDstColor.Value;
        int tol = _tThemeTol.Value;
        bool prot = _chkThemeGray.Checked;
        Bitmap copy;
        try { copy = new Bitmap(_themePvCache); } catch { return; }
        int gen = ++_themeGen;

        try
        {
            var bmp = await Task.Run(() => { using (copy) return GdiImageRasterizer.RemapThemeColor(copy, from, to, tol, prot); });
            if (gen != _themeGen || IsDisposed) { bmp.Dispose(); return; }
            var old = _themePvNew.Image;
            _themePvNew.Image = bmp;
            old?.Dispose();
        }
        catch { /* ignore preview errors */ }
    }

    private async void ApplyThemeRemapAsync()
    {
        try
        {
            var session = _session;
            if (_themeBusy || session == null || session.ImageSlotEngine is not { } eng || _selThemeGroup == null || _themeDstColor == null || IsDisposed || Disposing) return;
            int gen = _sessionGen;
            var g = _selThemeGroup;
            var dst = _themeDstColor.Value;
            if (dst.ToArgb() == g.Rep.ToArgb()) { StatusMessage?.Invoke("Pick a different target color first."); return; }

            var slotIds = g.PerSlot.OrderByDescending(kv => kv.Value).Select(kv => kv.Key)
                .Where(i => i >= 0 && i < session.ImageSlots.Count).ToList();
            if (slotIds.Count == 0) return;

            if (slotIds.Count > 40)
            {
                if (MessageBox.Show(this, $"Remap {g.Hex} across {slotIds.Count} image slots? This may take a moment.",
                    "Batch Theme Remap", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;
            }

            _themeBusy = true;
            _bThemeApply.Enabled = false;
            int tol = _tThemeTol.Value;
            bool prot = _chkThemeGray.Checked;
            int ok = 0, fail = 0;

            try
            {
                for (int i = 0; i < slotIds.Count; i++)
                {
                    if (!IsCurrentSession(session, gen)) return;
                    int idx = slotIds[i];
                    var slot = session.ImageSlots[idx];
                    StatusMessage?.Invoke($"Theme remap {g.Hex} -> #{dst.R:X2}{dst.G:X2}{dst.B:X2} ({i + 1}/{slotIds.Count}: slot #{idx})…");

                    try
                    {
                        var res = await Task.Run(() =>
                        {
                            using var bmp = GdiImageRasterizer.DecodeToBitmap(slot.OriginalImageBytes);
                            if (bmp == null) return new ImageSwapResult { Success = false, Slot = slot, Error = "Decode failed" };
                            using var remapped = GdiImageRasterizer.RemapThemeColor(bmp, g.Rep, dst, tol, prot);
                            byte[] encoded = EncodeForSlot(slot, remapped);
                            return eng.PrepareSwap(slot, encoded, GdiImageRasterizer.Default);
                        });

                        if (!IsCurrentSession(session, gen)) return;
                        if (res.Success)
                        {
                            RegisterSlotOps(session, gen, slot.Index, res.Operations, "Customize/Theme", $"Slot #{slot.Index} theme remap {g.Hex}->#{dst.R:X2}{dst.G:X2}{dst.B:X2}");
                            ok++;
                        }
                        else fail++;
                    }
                    catch { fail++; }
                }

                if (IsCurrentSession(session, gen))
                {
                    RefreshSlotStatuses();
                    StatusMessage?.Invoke($"Theme remap complete: {ok} slot(s) queued, {fail} skipped/failed.");
                }
            }
            finally
            {
                if (IsCurrentSession(session, gen))
                {
                    _themeBusy = false;
                    _bThemeApply.Enabled = true;
                }
            }
        }
        catch { /* guard async void boundary */ }
    }

    private void ClearSelectedThemeColor()
    {
        if (_selThemeGroup == null) return;
        foreach (int idx in _selThemeGroup.PerSlot.Keys)
            ClearSlotOpsByIndex(idx);
        RefreshSlotStatuses();
        StatusMessage?.Invoke($"Cleared queued remaps for {_selThemeGroup.Hex}.");
    }

    // ================= Queue Management =================

    private static byte[] EncodeForSlot(ImageSlot slot, Bitmap bmp)
    {
        if (slot.Format == ImageFormatKind.AwardAwbm)
            return LegacyLogoCodec.EncodeAwbm16(GdiImageRasterizer.ToRawBitmap(bmp));
        if (slot.Format == ImageFormatKind.Bmp)
            return LegacyLogoCodec.EncodeBmp24(GdiImageRasterizer.ToRawBitmap(bmp));
        if (slot.Format == ImageFormatKind.Gif)
        {
            byte[] gif = GdiImageRasterizer.EncodeGif(bmp);
            if (gif.Length <= slot.ByteBudget) return gif;
        }
        if (slot.Format == ImageFormatKind.Png)
        {
            byte[] png = GdiImageRasterizer.EncodePng(bmp);
            if (png.Length <= slot.ByteBudget) return png;
        }
        return GdiImageRasterizer.EncodeJpegQualityLadder(bmp, slot.ByteBudget);
    }

    private bool IsCurrentSession(StudioSession? session, int gen) =>
        !IsDisposed && !Disposing && session != null && gen == _sessionGen && ReferenceEquals(_session, session);

    private void RegisterSlotOps(StudioSession session, int gen, int slotIdx, List<PatchOperation> ops, string category, string description)
    {
        if (!IsCurrentSession(session, gen)) return;
        ClearSlotOpsByIndex(slotIdx);
        // QueueOperations stamps sequences and returns the CLONED operations that actually live in
        // the queue — store those, otherwise ClearSlotOpsByIndex's reference match never removes
        // anything and a "cleared" swap still gets applied on the next Save.
        var queued = session.QueueOperations(ops, category, description);
        if (queued.Count > 0)
            _slotOps[slotIdx] = queued.ToList();
    }

    private void ClearSlotOps(ImageSlot? slot)
    {
        if (slot == null) return;
        ClearSlotOpsByIndex(slot.Index);
        RefreshSlotStatuses();
        StatusMessage?.Invoke($"Cleared queued edits for slot #{slot.Index}.");
    }

    private void ClearSlotOpsByIndex(int slotIdx)
    {
        if (_session == null || !_slotOps.TryGetValue(slotIdx, out var existing)) return;
        var set = new HashSet<PatchOperation>(existing);
        _session.RemoveOperationsWhere(op => set.Contains(op));
        _slotOps.Remove(slotIdx);
    }

    /// <summary>Re-evaluates the gallery status chips (queued state / boot-logo badge).</summary>
    private void RefreshSlotStatuses()
    {
        _imgGallery.RefreshStatus();
        _recGallery.RefreshStatus();
    }

    private void ReleasePreviewImages()
    {
        _imgPvOrig.Image?.Dispose(); _imgPvOrig.Image = null;
        _imgPvNew.Image?.Dispose(); _imgPvNew.Image = null;
        _recPvOrig.Image = null; // owned by _recSrcBmp
        _recPvNew.Image?.Dispose(); _recPvNew.Image = null;
        _themePvOrig.Image = null; // owned by _themePvCache
        _themePvNew.Image?.Dispose(); _themePvNew.Image = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _recTimer.Stop();
            _themeTimer.Stop();
            _recTimer.Dispose();
            _themeTimer.Dispose();
            ReleasePreviewImages();
            _recSrcBmp?.Dispose();
            _recSrcBmp = null;
            _themePvCache?.Dispose();
            _themePvCache = null;
            _imgGallery.ClearThumbnailCache();
            _recGallery.ClearThumbnailCache();
        }
        base.Dispose(disposing);
    }
}
