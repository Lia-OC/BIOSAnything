using BiosStudio.App.Controls;
using BiosStudio.App.Session;
using BiosStudio.App.Theme;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Vendors;

namespace BiosStudio.App.Views;

/// <summary>
/// Dashboard (tab 0 / page 1): overview + status chips, quick actions, at-a-glance stat tiles, flash regions,
/// suggested recipes and the security audit / protected ranges row. Read-only except the listed buttons;
/// the whole page scrolls vertically inside a single centred column (max 1240px, no horizontal scrollbar).
/// </summary>
public sealed class DashboardView : UserControl
{
    private StudioSession? _session;

    // ---- Page chrome ----
    private readonly UiScrollPanel _scroll = new();
    private readonly UiDashStackPanel _page = new();
    private readonly Label _lblTitle = new();
    private readonly Label _lblSubtitle = new();

    // ---- Overview card ----
    private readonly UiCard _overviewCard = new();
    private readonly UiDashStackPanel _overviewBody = new();
    private readonly UiDashFlexRow _overviewRow = new();
    private readonly UiDashStackPanel _overviewLeft = new();
    private readonly Label _lblFileName = new();
    private readonly Label _lblMeta = new();
    private readonly UiButton _btnUnwrap = new();
    private readonly UiButton _btnUnlockIfd = new();
    private readonly FlowLayoutPanel _chipFlow = new();
    private readonly UiChip _chipFamily = new();
    private readonly UiChip _chipBootGuard = new();
    private readonly UiChip _chipFit = new();
    private readonly UiChip _chipIntelMe = new();
    private readonly UiChip _chipBiosGuard = new();
    private readonly UiChip _chipAmdPsb = new();
    private readonly UiChip _chipIfd = new();
    private readonly UiChip _chipSignature = new();
    private readonly UiChip _chipPmem = new();
    private readonly UiDashBanner _zeroFlashBanner = new();
    private readonly Label _lblZeroFlash = new();

    // ---- Quick actions ----
    private readonly UiSectionHeader _qaHeader = new();
    private readonly UiDashGridPanel _qaGrid = new();
    private readonly UiTileButton _qaBootLogo = new();
    private readonly UiTileButton _qaMmio = new();
    private readonly UiTileButton _qaUvProtect = new();
    private readonly UiTileButton _qaUnlockMenus = new();
    private readonly UiTileButton _qaMemOc = new();
    private readonly UiTileButton _qaGlobalSearch = new();
    private readonly UiTileButton _qaGpuPcie = new();
    private int _qaEvalGen;

    // ---- At a glance ----
    private readonly UiSectionHeader _statsHeader = new();
    private readonly UiDashGridPanel _statsGrid = new();
    private readonly UiStatTile _tileNodes = new();
    private readonly UiStatTile _tileSetup = new();
    private readonly UiStatTile _tileUcode = new();
    private readonly UiStatTile _tileImages = new();
    private readonly UiStatTile _tileOprom = new();
    private readonly UiStatTile _tileTables = new();

    // ---- Flash regions ----
    private readonly UiCard _regionsCard = new();
    private readonly Label _lblRegionsCaption = new();
    private readonly FlashRegionsBar _regionsBar = new();

    // ---- Suggested recipes ----
    private readonly UiCard _recipesCard = new();
    private readonly FlowLayoutPanel _recipesHeaderRight = new();
    private readonly Label _lblRecipesStatus = new();
    private readonly UiButton _lnkOpenStudio = new();
    private readonly UiDashStackPanel _recipesBody = new();
    private readonly Label _lblRecipesEmpty = new();
    private readonly UiDashStackPanel _recipeRowsHost = new();
    private readonly List<UiDashSuggestionRow> _recipeRows = new();
    private readonly UiButton _moreLink = new();

    // ---- Audit row ----
    private readonly UiDashGridPanel _auditGrid = new();
    private readonly UiCard _securityCard = new();
    private readonly UiDashStackPanel _securityBody = new();
    private readonly UiCard _protectedCard = new();
    private readonly UiDashStackPanel _protectedBody = new();

    public event Action<int>? NavigateToTab;
    public event Action? RequestUnwrap;
    public event Action? RequestEditBootLogo;
    public event Action<string[]>? RequestOpenRecipe;
    public event Action? RequestGlobalSearch;
    public event Action? RequestGpuTool;
    public event Action<string>? StatusMessage;

    public DashboardView()
    {
        BackColor = Ui.Bg;
        Dock = DockStyle.Fill;
        BuildUi();
    }

    public void Bind(StudioSession? session)
    {
        _session = session;
        RefreshView();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) RelayoutAll();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RelayoutAll();
    }

    // =====================================================================================
    // UI construction
    // =====================================================================================

    private void BuildUi()
    {
        // ---- Page scroll host: single centred column, max 1240, vertical scrolling only ----
        _scroll.Dock = DockStyle.Fill;
        _scroll.BackColor = Ui.Bg;
        _scroll.MaxContentWidth = UiMetrics.MaxContentWidth;
        _scroll.SidePadding = UiMetrics.PadXl;
        _scroll.TopPadding = UiMetrics.PadXl;
        _scroll.BottomPadding = UiMetrics.PadXl;

        _page.BackColor = Ui.Bg;
        _page.Spacing = 20;
        _scroll.Content = _page;
        _scroll.Resize += (_, _) => DeferScrollRelayout();
        Controls.Add(_scroll);

        // ---- Page header ----
        _lblTitle.Text = "Dashboard";
        _lblTitle.Font = Ui.TitleFont;
        _lblTitle.ForeColor = Ui.TextHi;
        _lblTitle.BackColor = Ui.Bg;
        _lblTitle.AutoSize = true;
        _lblTitle.UseMnemonic = false;

        _lblSubtitle.Text = "Overview of the loaded firmware";
        _lblSubtitle.Font = Ui.UIFont;
        _lblSubtitle.ForeColor = Ui.Muted;
        _lblSubtitle.BackColor = Ui.Bg;
        _lblSubtitle.AutoSize = true;
        _lblSubtitle.UseMnemonic = false;

        var header = new UiDashStackPanel { BackColor = Ui.Bg, Spacing = 4 };
        header.Add(_lblTitle, w => UiDashLayout.MeasureWrapped(_lblTitle, w));
        header.Add(_lblSubtitle, w => UiDashLayout.MeasureWrapped(_lblSubtitle, w));
        _page.Add(header);

        BuildOverviewCard();
        BuildQuickActions();
        BuildStats();
        BuildRegionsCard();
        BuildRecipesCard();
        BuildAuditRow();
    }

    private void BuildOverviewCard()
    {
        _overviewCard.BackColor = Ui.Card;
        _overviewBody.BackColor = Ui.Card;
        _overviewBody.Spacing = 12;
        _overviewBody.Dock = DockStyle.Top;
        _overviewCard.Content.Controls.Add(_overviewBody);

        // File name (16pt bold, wrap) + meta line (muted, wrap)
        _lblFileName.Text = "No firmware image loaded";
        _lblFileName.Font = UiDashLayout.Title16Font;
        _lblFileName.ForeColor = Ui.TextHi;
        _lblFileName.BackColor = Ui.Card;
        _lblFileName.AutoSize = true;
        _lblFileName.UseMnemonic = false;

        _lblMeta.Text = "Open any UEFI, Legacy BIOS, or GPU VBIOS file to inspect.";
        _lblMeta.Font = Ui.SmallFont;
        _lblMeta.ForeColor = Ui.Muted;
        _lblMeta.BackColor = Ui.Card;
        _lblMeta.AutoSize = true;
        _lblMeta.UseMnemonic = false;

        _overviewLeft.BackColor = Ui.Card;
        _overviewLeft.Spacing = 4;
        _overviewLeft.Add(_lblFileName, w => UiDashLayout.MeasureWrapped(_lblFileName, w));
        _overviewLeft.Add(_lblMeta, w => UiDashLayout.MeasureWrapped(_lblMeta, w));

        _btnUnwrap.Text = "Unwrap to Raw ROM…";
        _btnUnwrap.Glyph = "unwrap";
        _btnUnwrap.Variant = UiButtonVariant.Primary;
        _btnUnwrap.AutoFit = true;
        _btnUnwrap.UseMnemonic = false;
        _btnUnwrap.Visible = false;
        _btnUnwrap.Click += (_, _) => RequestUnwrap?.Invoke();
        UiTip.Set(_btnUnwrap, "Extract the raw flash payload from the vendor capsule/wrapper.");

        _btnUnlockIfd.Text = "Unlock IFD Host Access";
        _btnUnlockIfd.Glyph = "unlock";
        _btnUnlockIfd.Variant = UiButtonVariant.Secondary;
        _btnUnlockIfd.AutoFit = true;
        _btnUnlockIfd.UseMnemonic = false;
        _btnUnlockIfd.Visible = false;
        _btnUnlockIfd.Click += (_, _) => QueueIfdUnlock();
        UiTip.Set(_btnUnlockIfd, "Queue the Intel Flash Descriptor FLMSTR1 host read/write unlock edit. Save ROM to apply.");

        _overviewRow.BackColor = Ui.Card;
        _overviewRow.Gap = 12;
        _overviewRow.SetLeft(_overviewLeft);
        _overviewRow.AddRight(_btnUnwrap);
        _overviewRow.AddRight(_btnUnlockIfd);
        _overviewBody.Add(_overviewRow);

        // Status chips (wrap)
        _chipFlow.BackColor = Ui.Card;
        _chipFlow.WrapContents = true;
        _chipFlow.FlowDirection = FlowDirection.LeftToRight;
        _chipFlow.AutoSize = false;
        _chipPmem.Cursor = Cursors.Hand;
        _chipPmem.Click += (_, _) => RequestOpenRecipe?.Invoke(["uefi.c621-pmem-enable"]);
        _chipPmem.Visible = false;
        foreach (var chip in new[] { _chipFamily, _chipBootGuard, _chipFit, _chipIntelMe, _chipBiosGuard, _chipAmdPsb, _chipIfd, _chipSignature, _chipPmem })
        {
            chip.Margin = new Padding(0, 0, 6, 6);
            _chipFlow.Controls.Add(chip);
        }
        _overviewBody.Add(_chipFlow, w => UiDashLayout.FlowHeight(_chipFlow, w));

        // Zero-flash / platform hints banner (wraps, hidden when empty)
        _zeroFlashBanner.BackColor = Ui.InfoBg;
        _zeroFlashBanner.BorderColor = Ui.Mix(Ui.Accent, Ui.InfoBg, 0.55);
        _zeroFlashBanner.Visible = false;
        _lblZeroFlash.Font = Ui.SmallFont;
        _lblZeroFlash.ForeColor = Ui.Accent;
        _lblZeroFlash.BackColor = Ui.InfoBg;
        _lblZeroFlash.AutoSize = true;
        _lblZeroFlash.UseMnemonic = false;
        _zeroFlashBanner.Controls.Add(_lblZeroFlash);
        _zeroFlashBanner.Layout += (_, _) =>
        {
            _lblZeroFlash.MaximumSize = new Size(Math.Max(40, _zeroFlashBanner.ClientSize.Width - 24), 0);
            _lblZeroFlash.Location = new Point(12, 8);
        };
        _overviewBody.Add(_zeroFlashBanner, w => !_zeroFlashBanner.Visible ? 0 : UiDashLayout.MeasureWrapped(_lblZeroFlash, w - 24) + 16);

        _page.Add(_overviewCard, w => UiDashLayout.CardHeight(_overviewCard, _overviewBody.MeasureHeight(UiDashLayout.CardInnerWidth(_overviewCard, w))));
    }

    private void BuildQuickActions()
    {
        _qaHeader.Title = "Quick actions";
        _qaHeader.Glyph = "bolt";
        _qaHeader.Caption = "Opens the matching tool or recipe — nothing is applied until you confirm";
        _page.Add(_qaHeader, _ => UiScale.Px(this, 32));

        SetupTile(_qaBootLogo, "Edit Boot Picture", "Swap the boot logo / splash image", "image", 0);
        SetupTile(_qaMmio, "Configure MMIO / Above 4G", "Above 4G decoding, ReBAR and mobile-GPU fixes", "sliders", 0);
        SetupTile(_qaUvProtect, "Disable UV Protections", "Undervolt protection / CFG lock unlocks", "unlock", 0);
        SetupTile(_qaUnlockMenus, "Unlock Hidden Menus", "IFR suppressions, AMITSE and SetupData", "lock", 0);
        SetupTile(_qaMemOc, "Memory Training / RAM OC", "Intel MRC, HEDT and AMD AGESA memory presets", "microcode", 0);
        SetupTile(_qaGlobalSearch, "Search ROM Strings / Hex", "Search every section and the raw ROM for text or bytes", "search", 0);
        SetupTile(_qaGpuPcie, "GPU PCI-E 2.0 Mod", "Legacy NVIDIA VBIOS link-speed mod (standalone)", "chip", 0);

        _qaBootLogo.Click += (_, _) => RequestEditBootLogo?.Invoke();
        _qaMmio.Click += (_, _) => RequestOpenRecipe?.Invoke(["uefi.mmio-4g-allocation", "uefi.mobile-gpu-4070m-fix", "uefi.rebar-enabler"]);
        _qaUvProtect.Click += (_, _) => RequestOpenRecipe?.Invoke(["uefi.undervolt-protection-unlock", "uefi.cfg-oc-lock-unlock"]);
        _qaUnlockMenus.Click += (_, _) => RequestOpenRecipe?.Invoke(["uefi.unlock-hidden-menus", "legacy-unlock-hidden-options"]);
        _qaMemOc.Click += (_, _) => RequestOpenRecipe?.Invoke(["uefi.hedt-purley-memory-oc", "uefi.intel-mem-training-algos", "uefi.amd-agesa-memory-oc", "uefi.memory-training-unlock"]);
        _qaGlobalSearch.Click += (_, _) => RequestGlobalSearch?.Invoke();
        _qaGpuPcie.Click += (_, _) => RequestGpuTool?.Invoke();
        _qaGpuPcie.Enabled = true; // standalone tool: no motherboard ROM needed

        UiTip.Set(_qaBootLogo, "Open the Customize tab to swap the boot logo / splash image");
        UiTip.Set(_qaMmio, "Open the Patch Studio with the MMIO 4G allocation, mobile-GPU 4070M and Above 4G / ReBAR recipes (preview only until you apply)");
        UiTip.Set(_qaUvProtect, "Open the Undervolt Protection / CFG Lock unlock recipes");
        UiTip.Set(_qaUnlockMenus, "Open the hidden-menu unlock recipe (IFR suppressions + AMITSE + SetupData)");
        UiTip.Set(_qaMemOc, "Open Intel MRC, HEDT Purley, or AMD AGESA memory training & RAM overclocking recipes");
        UiTip.Set(_qaGlobalSearch, "Search every decompressed section and the raw ROM for text, UTF-16 or hex bytes");
        UiTip.Set(_qaGpuPcie, "Legacy NVIDIA VBIOS link-speed mod (Tesla 1.0 / Tesla 2.0 / Fermi) — edits a VBIOS dump; works without a loaded motherboard ROM");

        _qaBootLogo.Enabled = _qaMmio.Enabled = _qaUvProtect.Enabled = _qaUnlockMenus.Enabled = _qaMemOc.Enabled = _qaGlobalSearch.Enabled = false;

        _qaGrid.BackColor = Ui.Bg;
        _qaGrid.Configure(columns: 3, narrowColumns: 3, narrowBelowWidth: 0, gap: 12);
        foreach (var tile in new[] { _qaBootLogo, _qaMmio, _qaUvProtect, _qaUnlockMenus, _qaMemOc, _qaGlobalSearch, _qaGpuPcie })
            _qaGrid.Add(tile, _ => tile.Height);
        _page.Add(_qaGrid);
    }

    private static void SetupTile(UiTileButton tile, string title, string description, string glyph, int _)
    {
        tile.Title = title;
        tile.Description = description;
        tile.Glyph = glyph;
        tile.Height = 84;
    }

    private void BuildStats()
    {
        _statsHeader.Title = "At a glance";
        _statsHeader.Glyph = "grid";
        _statsHeader.Caption = "Click a tile to open its workspace";
        _page.Add(_statsHeader, _ => UiScale.Px(this, 32));

        SetupStatTile(_tileNodes, "Firmware tree", "tree", Ui.NodeGreen, 2, "Open the Firmware Tree");
        SetupStatTile(_tileSetup, "Setup options", "sliders", Ui.Accent, 1, "Open Setup & Menus");
        SetupStatTile(_tileUcode, "CPU microcode", "microcode", Ui.Accent2, 4, "Open CPU microcode in Hardware Tables");
        SetupStatTile(_tileImages, "Logos & images", "image", Ui.NodeCyan, 5, "Open Customize");
        SetupStatTile(_tileOprom, "PCI OPROMs", "chip", Ui.NodeBrown, 4, "Open Option ROMs in Hardware Tables");
        SetupStatTile(_tileTables, "ACPI & SMBIOS", "table", Ui.NodePurple, 4, "Open ACPI / SMBIOS tables in Hardware Tables");

        _statsGrid.BackColor = Ui.Bg;
        _statsGrid.Configure(columns: 6, narrowColumns: 3, narrowBelowWidth: 900, gap: 12);
        foreach (var tile in new[] { _tileNodes, _tileSetup, _tileUcode, _tileImages, _tileOprom, _tileTables })
            _statsGrid.Add(tile, _ => tile.Height);
        _page.Add(_statsGrid);
    }

    private void SetupStatTile(UiStatTile tile, string label, string glyph, Color accent, int targetTab, string tip)
    {
        tile.Label = label;
        tile.Glyph = glyph;
        tile.AccentColor = accent;
        tile.ShowIconCircle = false;
        tile.Value = "—";
        tile.Caption = "";
        tile.Height = 96;
        tile.Cursor = Cursors.Hand;
        tile.Click += (_, _) => NavigateToTab?.Invoke(targetTab);
        UiTip.Set(tile, tip);
    }

    private void BuildRegionsCard()
    {
        _regionsCard.Title = "Flash regions";
        _regionsCard.BackColor = Ui.Card;

        _lblRegionsCaption.Text = "IFD / EFS / BootBlock";
        _lblRegionsCaption.Font = Ui.SmallFont;
        _lblRegionsCaption.ForeColor = Ui.Muted;
        _lblRegionsCaption.BackColor = Ui.Card;
        _lblRegionsCaption.AutoSize = false;
        _lblRegionsCaption.TextAlign = ContentAlignment.MiddleRight;
        _lblRegionsCaption.UseMnemonic = false;
        _lblRegionsCaption.Height = 20;
        _lblRegionsCaption.Width = TextRenderer.MeasureText(_lblRegionsCaption.Text, Ui.SmallFont).Width + 4;
        _regionsCard.HeaderRight = _lblRegionsCaption;

        _regionsBar.Dock = DockStyle.Fill;
        _regionsBar.BackColor = Ui.Card;
        _regionsBar.RegionSelected += r =>
        {
            if (r != null)
                StatusMessage?.Invoke($"Region '{r.Name}': 0x{r.Offset:X8}..0x{r.EndOffset:X8} ({r.Length:N0} B) {(r.IsReadOnly ? "[RO]" : "[RW]")} {r.Notes}");
        };
        _regionsCard.Content.Controls.Add(_regionsBar);

        _page.Add(_regionsCard, w => UiDashLayout.CardHeight(_regionsCard, 84));
    }

    private void BuildRecipesCard()
    {
        _recipesCard.Title = "Suggested recipes";
        _recipesCard.BackColor = Ui.Card;

        _lblRecipesStatus.Text = "evaluating recipes…";
        _lblRecipesStatus.Font = Ui.SmallFont;
        _lblRecipesStatus.ForeColor = Ui.Muted;
        _lblRecipesStatus.BackColor = Ui.Card;
        _lblRecipesStatus.AutoSize = true;
        _lblRecipesStatus.UseMnemonic = false;

        _lnkOpenStudio.Text = "Open Patch Studio →";
        _lnkOpenStudio.Glyph = "arrow-right";
        _lnkOpenStudio.Variant = UiButtonVariant.Ghost;
        _lnkOpenStudio.Small = true;
        _lnkOpenStudio.AutoFit = true;
        _lnkOpenStudio.UseMnemonic = false;
        _lnkOpenStudio.Click += (_, _) => NavigateToTab?.Invoke(3);
        UiTip.Set(_lnkOpenStudio, "Open the Patch Studio (tab 4): every recipe with search, platform filter, category grouping and dry-run preview.");

        _recipesHeaderRight.BackColor = Ui.Card;
        _recipesHeaderRight.FlowDirection = FlowDirection.LeftToRight;
        _recipesHeaderRight.WrapContents = false;
        _recipesHeaderRight.Height = 34;
        _recipesHeaderRight.Width = 200;
        _recipesHeaderRight.Controls.AddRange([_lblRecipesStatus, _lnkOpenStudio]);
        _recipesCard.HeaderRight = _recipesHeaderRight;

        _recipesBody.BackColor = Ui.Card;
        _recipesBody.Spacing = 8;
        _recipesBody.Dock = DockStyle.Top;
        _recipesCard.Content.Controls.Add(_recipesBody);

        _lblRecipesEmpty.Font = Ui.UIFont;
        _lblRecipesEmpty.ForeColor = Ui.Muted;
        _lblRecipesEmpty.BackColor = Ui.Card;
        _lblRecipesEmpty.AutoSize = true;
        _lblRecipesEmpty.UseMnemonic = false;
        _lblRecipesEmpty.Visible = false;

        _recipeRowsHost.BackColor = Ui.Card;
        _recipeRowsHost.Spacing = 0;

        _moreLink.Text = "+0 more in Patch Studio →";
        _moreLink.Glyph = "chevron-right";
        _moreLink.Variant = UiButtonVariant.Ghost;
        _moreLink.AutoFit = true;
        _moreLink.UseMnemonic = false;
        _moreLink.TextAlign = ContentAlignment.MiddleLeft;
        _moreLink.Visible = false;
        _moreLink.Click += (_, _) => NavigateToTab?.Invoke(3);
        UiTip.Set(_moreLink, "Open the Patch Studio (tab 4): every recipe with search, platform filter, category grouping and dry-run preview.");

        _recipesBody.Add(_lblRecipesEmpty, w => UiDashLayout.MeasureWrapped(_lblRecipesEmpty, w));
        _recipesBody.Add(_recipeRowsHost);
        _recipesBody.Add(_moreLink, _ => _moreLink.Visible ? _moreLink.Height : 0);

        _page.Add(_recipesCard, w => UiDashLayout.CardHeight(_recipesCard, _recipesBody.MeasureHeight(UiDashLayout.CardInnerWidth(_recipesCard, w))));
    }

    private void BuildAuditRow()
    {
        _securityCard.Title = "Security audit findings";
        _securityCard.BackColor = Ui.Card;
        _securityBody.BackColor = Ui.Card;
        _securityBody.Spacing = 10;
        _securityBody.Dock = DockStyle.Top;
        _securityCard.Content.Controls.Add(_securityBody);

        _protectedCard.Title = "Protected & no-fly ranges";
        _protectedCard.BackColor = Ui.Card;
        _protectedBody.BackColor = Ui.Card;
        _protectedBody.Spacing = 10;
        _protectedBody.Dock = DockStyle.Top;
        _protectedCard.Content.Controls.Add(_protectedBody);

        _auditGrid.BackColor = Ui.Bg;
        _auditGrid.Configure(columns: 2, narrowColumns: 1, narrowBelowWidth: 900, gap: 16);
        _auditGrid.Add(_securityCard, w => UiDashLayout.CardHeight(_securityCard, _securityBody.MeasureHeight(UiDashLayout.CardInnerWidth(_securityCard, w))));
        _auditGrid.Add(_protectedCard, w => UiDashLayout.CardHeight(_protectedCard, _protectedBody.MeasureHeight(UiDashLayout.CardInnerWidth(_protectedCard, w))));
        _page.Add(_auditGrid);
    }

    // =====================================================================================
    // Refresh
    // =====================================================================================

    public void RefreshView()
    {
        if (_session == null)
        {
            _qaEvalGen++;
            _lblTitle.Text = "Dashboard";
            _lblSubtitle.Text = "Overview of the loaded firmware";
            _lblFileName.Text = "No firmware image loaded";
            _lblMeta.Text = "Open any UEFI, Legacy BIOS, or GPU VBIOS file to inspect.";
            _btnUnwrap.Visible = false;
            _btnUnlockIfd.Visible = false;
            _btnUnlockIfd.Enabled = false;
            _chipFlow.Visible = false;
            _chipPmem.Visible = false;
            _zeroFlashBanner.Visible = false;
            _regionsBar.SetRegions(Array.Empty<FlashRegion>(), 1);
            ResetStatTiles();
            ClearSuggestedRows("Open a BIOS image to inspect applicable Mod Recipes.");
            _lblRecipesStatus.Text = "no ROM loaded";
            UpdateRecipesHeaderWidth();
            _lnkOpenStudio.Enabled = false;
            _securityCard.Subtitle = "";
            _protectedCard.Subtitle = "";
            RebuildFindings(null);
            RebuildProtected(null);
            _qaBootLogo.Enabled = _qaMmio.Enabled = _qaUvProtect.Enabled = _qaUnlockMenus.Enabled = _qaMemOc.Enabled = _qaGlobalSearch.Enabled = false;
            _qaGpuPcie.Enabled = true;
            RelayoutAll();
            return;
        }

        var s = _session;
        var det = s.Detection;
        var sec = s.Security;

        string vendor = det.Container.VendorHint ?? s.Image.Family.ToString();
        string ver = !string.IsNullOrWhiteSpace(det.Container.VersionHint) ? $"  •  Version: {det.Container.VersionHint}" : "";
        string board = !string.IsNullOrWhiteSpace(det.Container.BoardIdHint) ? $"  •  Board: {det.Container.BoardIdHint}" : "";
        string gpuTag = s.GpuVbios != null ? $"  •  GPU VBIOS: {s.GpuVbios.VendorName} {s.GpuVbios.VendorId:X4}:{s.GpuVbios.DeviceId:X4}" : "";

        _lblTitle.Text = "Dashboard";
        _lblSubtitle.Text = $"{s.FileName}  —  {FormatFamilyName(s.Image.Family)}";
        _lblFileName.Text = s.FileName;
        _lblMeta.Text = $"Size: {StudioSession.FormatBytes(s.OriginalFileBytes.Length)}  •  Wrapper: {det.Container.Description}  •  Vendor: {vendor}{ver}{board}{gpuTag}  ({s.LoadElapsedMs} ms)";

        _btnUnwrap.Visible = s.IsWrapped;
        bool canUnlockIfd = det.IntelIfd != null && !det.IntelIfd.IsHostAccessUnlocked && det.IntelIfd.HostMaster != null;
        _btnUnlockIfd.Visible = canUnlockIfd;
        _btnUnlockIfd.Enabled = canUnlockIfd;
        _btnUnlockIfd.Text = "Unlock IFD Host Access";

        // ---- Status chips (same data as v1 pills) ----
        _chipFlow.Visible = true;
        SetChip(_chipFamily, UiChipKind.Info, FormatFamilyName(s.Image.Family));

        var bg = sec.BootGuard.Profile;
        if (bg is BootGuardProfile.Verified or BootGuardProfile.VerifiedAndMeasured or BootGuardProfile.ForceVerified or BootGuardProfile.ForceVerifiedAndMeasured or BootGuardProfile.UnknownConfigured or BootGuardProfile.Provisioned)
            SetChip(_chipBootGuard, UiChipKind.Danger, $"Boot Guard: {bg}");
        else if (bg == BootGuardProfile.MeasuredOnly)
            SetChip(_chipBootGuard, UiChipKind.Warning, "Boot Guard: Measured");
        else
            SetChip(_chipBootGuard, UiChipKind.Success, $"Boot Guard: {bg}");

        int ibbCount = s.FitEntries.Count(e => e.Type == 0x07);
        if (s.FitOffset >= 0)
            SetChip(_chipFit, ibbCount > 0 ? UiChipKind.Warning : UiChipKind.Info,
                $"FIT: {s.FitEntries.Count} entries ({ibbCount} IBB)");
        else
            SetChip(_chipFit, UiChipKind.Neutral, "FIT: None");

        if (s.IntelMe != null)
        {
            string hap = s.IntelMe.HapOrMeAltDisable == true ? " • HAP=1" : "";
            SetChip(_chipIntelMe, s.IntelMe.FptChecksumValid ? UiChipKind.Info : UiChipKind.Warning,
                $"ME v{s.IntelMe.VersionString} ({s.IntelMe.Partitions.Count} $FPT{hap})");
        }
        else if (det.AmdEfs != null)
        {
            int pl2 = det.AmdEfs.Directories.Count(d => d.Cookie == "$PL2");
            int bl2 = det.AmdEfs.Directories.Count(d => d.Cookie == "$BL2");
            SetChip(_chipIntelMe, UiChipKind.Info,
                $"AMD EFS: {det.AmdEfs.Directories.Count} dirs ($PL2:{pl2}, $BL2:{bl2})");
        }
        else
        {
            SetChip(_chipIntelMe, UiChipKind.Neutral, "ME/EFS: None");
        }

        SetChip(_chipBiosGuard, sec.IntelBiosGuardPresent ? UiChipKind.Warning : UiChipKind.Neutral,
            sec.IntelBiosGuardPresent ? "BIOS Guard: PFAT" : "BIOS Guard: None");

        SetChip(_chipAmdPsb, sec.AmdPsbSigned ? UiChipKind.Danger : UiChipKind.Neutral,
            sec.AmdPsbSigned ? "AMD PSB: Signed" : "AMD PSB: None");

        if (det.IntelIfd != null)
        {
            SetChip(_chipIfd, det.IntelIfd.IsHostAccessUnlocked ? UiChipKind.Success : UiChipKind.Warning,
                det.IntelIfd.IsHostAccessUnlocked ? $"IFD v{det.IntelIfd.Version}: Unlocked" : $"IFD v{det.IntelIfd.Version}: FLMSTR1 Locked");
        }
        else
        {
            SetChip(_chipIfd, UiChipKind.Neutral, "IFD: None");
        }

        SetChip(_chipSignature, sec.HasCapsuleSignature ? UiChipKind.Warning : UiChipKind.Success,
            sec.HasCapsuleSignature ? $"Signed: {sec.CapsuleSignatureKind ?? "RSA"}" : "Unsigned");
        UiTip.Set(_chipSignature, _chipSignature.Label);

        if (s.PmemReadiness is { IsPurleyOrWhitleyPlatform: true } pmem &&
            pmem.Tier is PmemReadinessTier.Tier1NativeHidden or PmemReadinessTier.Tier2PartialOrCrossflash)
        {
            bool tier1 = pmem.Tier == PmemReadinessTier.Tier1NativeHidden;
            SetChip(_chipPmem, tier1 ? UiChipKind.Success : UiChipKind.Warning,
                tier1 ? "Optane PMEM: Tier 1 Ready" : "Optane PMEM: Tier 2 Partial");
            _chipPmem.AccessibleName = _chipPmem.Label;
            _chipPmem.AccessibleDescription = "Click to open the C621 Optane PMEM enable recipe";
            UiTip.Set(_chipPmem, $"{pmem.Verdict} — click to open C621 Optane PMEM Enable recipe");
            _chipPmem.Visible = true;
        }
        else
        {
            _chipPmem.Visible = false;
        }

        // ---- Zero-flash & platform hint callouts ----
        var callouts = new List<string>(s.ZeroFlashHints);
        if (s.GpuVbios != null)
            callouts.Insert(0, $"Discrete GPU VBIOS Detected: {s.GpuVbios.VendorName} ({s.GpuVbios.VendorId:X4}:{s.GpuVbios.DeviceId:X4}) — {s.GpuVbios.Images.Count} image(s), UEFI GOP={(s.GpuVbios.HasUefiGop ? "YES" : "NO")}. Inspect in Hardware Tables -> Intel ME / GPU VBIOS.");
        if (callouts.Count > 0)
        {
            _lblZeroFlash.Text = "Zero-flash & platform hints:  " + string.Join("   |   ", callouts);
            _zeroFlashBanner.Visible = true;
        }
        else
        {
            _zeroFlashBanner.Visible = false;
        }

        // ---- Flash regions ----
        _regionsBar.SetRegions(s.Image.Regions, s.Image.RawBytes.Length);

        // ---- At a glance tiles ----
        _tileNodes.Value = s.TotalNodeCount.ToString("N0");
        _tileNodes.Caption = s.FvFreeSpace.Count > 0
            ? $"{s.FvFreeSpace.Count} FV(s) • {s.Image.Regions.Count} regions"
            : $"{s.Image.Regions.Count} flash region(s)";

        int formCount = s.Image.Setup?.Forms.Count ?? 0;
        int qCount = s.Image.Setup?.AllQuestions.Count ?? 0;
        int hiddenCount = s.Image.Setup?.AllQuestions.Count(q => q.Visibility != SetupVisibility.Normal || q.AccessLevel == SetupAccessLevel.Hidden) ?? 0;
        _tileSetup.Value = qCount > 0 ? qCount.ToString("N0") : "None";
        _tileSetup.Caption = qCount > 0 ? $"{formCount} forms • {hiddenCount} hidden" : "No Setup table found";

        _tileUcode.Value = s.Microcodes.Count.ToString("N0");
        var archs = s.Microcodes.Select(m => m.Arch).Distinct().ToList();
        _tileUcode.Caption = archs.Count > 0 ? string.Join("/", archs) + " patches" : "No patches found";

        _tileImages.Value = s.ImageSlots.Count.ToString("N0");
        _tileImages.Caption = s.ImageSlots.Count > 0 ? "Boot logos & UI assets" : "No image slots found";

        _tileOprom.Value = s.OptionRoms.Count.ToString("N0");
        _tileOprom.Caption = s.OptionRoms.Count > 0 ? "Raw + Decompressed" : "None detected";

        _tileTables.Value = $"{s.AcpiTables.Count} / {s.SmbiosStructures.Count}";
        _tileTables.Caption = "ACPI SDTs / SMBIOS";

        // ---- Audit & protected ranges ----
        _securityCard.Subtitle = $"{sec.Findings.Count} finding(s) • Highest: {sec.HighestSeverity}";
        _protectedCard.Subtitle = $"{sec.ProtectedRanges.Count} protected / IBB range(s)";
        RebuildFindings(sec);
        RebuildProtected(sec);

        _lnkOpenStudio.Enabled = true;

        _overviewRow.Relayout();
        RelayoutAll();
        UpdateQuickActionsAsync(s);
    }

    private void ResetStatTiles()
    {
        foreach (var t in new[] { _tileNodes, _tileSetup, _tileUcode, _tileImages, _tileOprom, _tileTables })
        {
            t.Value = "—";
            t.Caption = "";
        }
    }

    private static UiChipKind RiskChipKind(SecuritySeverity sev) => sev switch
    {
        SecuritySeverity.CriticalBrickRisk => UiChipKind.Danger,
        SecuritySeverity.Danger => UiChipKind.Danger,
        SecuritySeverity.Warning => UiChipKind.Warning,
        _ => UiChipKind.Info,
    };

    private static void SetChip(UiChip chip, UiChipKind kind, string label)
    {
        chip.Kind = kind;
        chip.Label = label;
        chip.Visible = true;
    }

    private void RebuildFindings(SecurityReport? sec)
    {
        _securityBody.SuspendLayout();
        try
        {
            _securityBody.ClearItems();
            if (sec == null)
            {
                var l = UiDashLayout.WrapLabel("Open a BIOS image to audit security findings.", Ui.UIFont, Ui.Muted, Ui.Card);
                _securityBody.Add(l, w => UiDashLayout.MeasureWrapped(l, w));
            }
            else if (sec.Findings.Count == 0)
            {
                var l = UiDashLayout.WrapLabel(
                    "No findings — nothing flagged.\r\nAlways keep a verified backup dump before flashing any modified firmware.",
                    Ui.UIFont, Ui.Muted, Ui.Card);
                _securityBody.Add(l, w => UiDashLayout.MeasureWrapped(l, w));
            }
            else
            {
                foreach (var f in sec.Findings.OrderByDescending(x => x.Severity))
                {
                    var (_, _, sevLabel) = Ui.SeverityColors(f.Severity);
                    var block = new UiDashStackPanel { BackColor = Ui.Card, Spacing = 4 };

                    var chipRow = new FlowLayoutPanel
                    {
                        BackColor = Ui.Card,
                        WrapContents = true,
                        FlowDirection = FlowDirection.LeftToRight,
                        AutoSize = false,
                    };
                    var chip = new UiChip { Kind = RiskChipKind(f.Severity), Label = sevLabel, Margin = new Padding(0, 2, 8, 0) };
                    var code = new Label
                    {
                        Text = f.Code,
                        Font = Ui.MonoSmall,
                        ForeColor = Ui.Muted,
                        BackColor = Ui.Card,
                        AutoSize = true,
                        UseMnemonic = false,
                        Margin = new Padding(0, 5, 0, 0),
                    };
                    chipRow.Controls.Add(chip);
                    chipRow.Controls.Add(code);
                    block.Add(chipRow, w => Math.Max(28, UiDashLayout.FlowHeight(chipRow, w)));

                    var title = UiDashLayout.WrapLabel(f.Title, Ui.NameFont, Ui.TextHi, Ui.Card);
                    block.Add(title, w => UiDashLayout.MeasureWrapped(title, w));

                    string detail = string.IsNullOrWhiteSpace(f.Recommendation)
                        ? f.Details
                        : $"{f.Details}  |  Advice: {f.Recommendation}";
                    var det = UiDashLayout.WrapLabel(detail, Ui.UIFont, Ui.Text, Ui.Card);
                    block.Add(det, w => UiDashLayout.MeasureWrapped(det, w));

                    _securityBody.Add(block);
                }
            }
        }
        finally
        {
            _securityBody.ResumeLayout();
        }
    }

    private void RebuildProtected(SecurityReport? sec)
    {
        _protectedBody.SuspendLayout();
        try
        {
            _protectedBody.ClearItems();
            if (sec == null)
            {
                var l = UiDashLayout.WrapLabel("Open a BIOS image to list protected and no-fly ranges.", Ui.UIFont, Ui.Muted, Ui.Card);
                _protectedBody.Add(l, w => UiDashLayout.MeasureWrapped(l, w));
            }
            else if (sec.ProtectedRanges.Count == 0)
            {
                var l = UiDashLayout.WrapLabel("No protected ranges listed.", Ui.UIFont, Ui.Muted, Ui.Card);
                _protectedBody.Add(l, w => UiDashLayout.MeasureWrapped(l, w));
            }
            else
            {
                foreach (var pr in sec.ProtectedRanges)
                {
                    var block = new UiDashStackPanel { BackColor = Ui.Card, Spacing = 2 };
                    var name = UiDashLayout.WrapLabel(pr.Name, Ui.NameFont, Ui.TextHi, Ui.Card);
                    block.Add(name, w => UiDashLayout.MeasureWrapped(name, w));
                    var meta = UiDashLayout.WrapLabel($"0x{pr.Offset:X8}  •  {pr.Length:N0} B", Ui.MonoSmall, Ui.Muted, Ui.Card);
                    block.Add(meta, w => UiDashLayout.MeasureWrapped(meta, w));
                    var reason = UiDashLayout.WrapLabel(pr.Reason, Ui.UIFont, Ui.Text, Ui.Card);
                    block.Add(reason, w => UiDashLayout.MeasureWrapped(reason, w));
                    _protectedBody.Add(block);
                }
            }
        }
        finally
        {
            _protectedBody.ResumeLayout();
        }
    }

    private void ClearSuggestedRows(string emptyMessage)
    {
        _recipeRowsHost.ClearItems();
        _recipeRows.Clear();
        _lblRecipesEmpty.Text = emptyMessage;
        _lblRecipesEmpty.Visible = !string.IsNullOrEmpty(emptyMessage);
        _moreLink.Visible = false;
    }

    private void UpdateRecipesHeaderWidth()
    {
        var sz = TextRenderer.MeasureText(_lblRecipesStatus.Text, Ui.SmallFont, new Size(4000, 200),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        _lblRecipesStatus.MaximumSize = new Size(340, 0);
        int lw = Math.Min(sz.Width + 2, 340);
        _lblRecipesStatus.AutoSize = false;
        _lblRecipesStatus.SetBounds(0, 0, lw, Math.Max(18, Ui.SmallFont.Height + 4));
        _lnkOpenStudio.FitWidth();
        int gap = 10;
        _recipesHeaderRight.Width = lw + gap + _lnkOpenStudio.Width;
        _recipesHeaderRight.Height = Math.Max(34, _lnkOpenStudio.Height);
        _lblRecipesStatus.Location = new Point(0, (_recipesHeaderRight.Height - _lblRecipesStatus.Height) / 2);
        _lnkOpenStudio.Location = new Point(lw + gap, (_recipesHeaderRight.Height - _lnkOpenStudio.Height) / 2);
        UiTip.Set(_lblRecipesStatus, _lblRecipesStatus.Text);
        _recipesCard.PerformLayout();
    }

    private void RelayoutAll()
    {
        if (IsDisposed || Disposing) return;
        _overviewRow.Relayout();
        _overviewBody.Relayout();
        _securityBody.Relayout();
        _protectedBody.Relayout();
        _recipesBody.Relayout();
        _page.Relayout();
    }

    /// <summary>
    /// UiScrollPanel re-runs ScrollableControl layout before the managed content width is updated, so after the panel
    /// shrinks the stale display rectangle can leave a horizontal scrollbar. One deferred layout pass clears it.
    /// </summary>
    private void DeferScrollRelayout()
    {
        if (IsDisposed || Disposing) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed || Disposing) return;
                _page.Relayout();
                _scroll.PerformLayout();
            });
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private async void UpdateQuickActionsAsync(StudioSession session)
    {
        try
        {
            if (IsDisposed || Disposing) return;
            int gen = ++_qaEvalGen;
            _qaBootLogo.Enabled = session.ImageSlots.Count > 0;
            _qaGlobalSearch.Enabled = true;
            _lblRecipesStatus.Text = "evaluating recipes…";
            UpdateRecipesHeaderWidth();

            // One shared evaluation per session: the Patch Studio list awaits the same task (no double Preview() pass).
            IReadOnlyList<RecipeEvaluation> evals;
            try
            {
                evals = await session.GetRecipeEvaluationsAsync();
            }
            catch
            {
                evals = Array.Empty<RecipeEvaluation>();
            }

            if (IsDisposed || Disposing) return;

            void Apply()
            {
                if (IsDisposed || Disposing || gen != _qaEvalGen || _session != session) return;

                bool ReadyAny(params string[] ids)
                {
                    foreach (string id in ids)
                    {
                        for (int i = 0; i < evals.Count; i++)
                        {
                            var e = evals[i];
                            if (e.IsReady && e.Recipe.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) return true;
                        }
                    }
                    return false;
                }

                _qaMmio.Enabled = ReadyAny("uefi.mmio-4g-allocation", "uefi.mobile-gpu-4070m-fix", "uefi.rebar-enabler");
                _qaUvProtect.Enabled = ReadyAny("uefi.undervolt-protection-unlock", "uefi.cfg-oc-lock-unlock");
                _qaUnlockMenus.Enabled = ReadyAny("uefi.unlock-hidden-menus", "legacy-unlock-hidden-options");
                _qaMemOc.Enabled = ReadyAny("uefi.hedt-purley-memory-oc", "uefi.intel-mem-training-algos", "uefi.intel-training-oc-preset",
                                            "uefi.amd-agesa-memory-oc", "uefi.memory-training-unlock");

                RenderTopRecipes(evals);
            }

            if (InvokeRequired)
            {
                if (IsHandleCreated)
                {
                    try { BeginInvoke(Apply); }
                    catch (ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                }
            }
            else
            {
                Apply();
            }
        }
        catch { /* guard async void boundary */ }
    }

    /// <summary>
    /// "Suggested recipes" card: up to four applicable recipes (category order, safest first) with risk chip,
    /// title, one-line summary and a Preview button that opens the recipe in the Patch Studio. Nothing is applied here.
    /// </summary>
    private void RenderTopRecipes(IReadOnlyList<RecipeEvaluation> evals)
    {
        if (IsDisposed || Disposing) return;
        _recipesBody.SuspendLayout();
        try
        {
            _recipeRowsHost.ClearItems();
            _recipeRows.Clear();

            int applicable = evals.Count(e => e.IsReady);
            int total = evals.Count;
            _lblRecipesStatus.Text = total == 0 ? "no recipes registered" : $"{applicable} applicable / {total} recipes";
            UpdateRecipesHeaderWidth();

            const int MaxRows = 4;
            var top = evals
                .Where(e => e.IsReady)
                .OrderBy(e => (int)e.Recipe.Category)
                .ThenBy(e => (int)(e.Preview?.RiskLevel ?? SecuritySeverity.Info))
                .ThenBy(e => e.Recipe.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxRows)
                .ToList();

            if (top.Count == 0)
            {
                _lblRecipesEmpty.Text = total == 0
                    ? "No mod recipes are registered in this build."
                    : $"No mod recipe applies to this ROM right now ({total} recipe(s) evaluated). Open Patch Studio (tab 4) to browse every recipe and built-in patch pack.";
                _lblRecipesEmpty.Visible = true;
                _moreLink.Visible = false;
                return;
            }
            _lblRecipesEmpty.Visible = false;

            foreach (var ev in top)
            {
                var risk = ev.Preview?.RiskLevel ?? SecuritySeverity.Info;
                var (_, _, lbl) = Ui.SeverityColors(risk);
                string title = ev.Recipe.Name;
                string summary = ev.Preview?.Summary ?? "";
                string id = ev.Recipe.Id;

                var chip = new UiChip { Kind = RiskChipKind(risk), Label = lbl };
                UiTip.Set(chip, $"{title} ({ev.Recipe.Category})\nRisk: {lbl}\n{summary}");

                var btn = new UiButton
                {
                    Text = "Preview",
                    Glyph = "search",
                    Variant = UiButtonVariant.Ghost,
                    Small = true,
                    AutoFit = true,
                    UseMnemonic = false,
                    AccessibleName = $"Preview recipe: {title}",
                };
                btn.Click += (_, _) => RequestOpenRecipe?.Invoke([id]);
                UiTip.Set(btn, $"Open '{title}' in the Patch Studio — preview first, nothing is applied.");

                var row = new UiDashSuggestionRow();
                row.Setup(chip, title, summary, btn);
                UiTip.Set(row, $"{title}\n{summary}");
                _recipeRows.Add(row);
                _recipeRowsHost.Add(row, _ => 56);
            }

            if (applicable > top.Count)
            {
                _moreLink.Text = $"+{applicable - top.Count} more in Patch Studio →";
                _moreLink.Visible = true;
            }
            else
            {
                _moreLink.Visible = false;
            }
        }
        finally
        {
            _recipesBody.ResumeLayout();
            _recipesBody.Relayout();
            _page.Relayout();
        }
    }

    private void QueueIfdUnlock()
    {
        if (_session?.Detection.IntelIfd is not { } ifd || ifd.HostMaster == null) return;
        try
        {
            byte[] unlockedRom = ifd.UnlockHostAccess(_session.Image.RawBytes);
            int off = ifd.HostMaster.Offset;
            byte[] prevBytes = _session.Image.RawBytes.AsSpan(off, 4).ToArray();
            byte[] newBytes = unlockedRom.AsSpan(off, 4).ToArray();

            _session.QueueOperation(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                Offset = off,
                PreviousBytes = prevBytes,
                NewBytes = newBytes,
                Description = $"Unlock Intel IFD v{ifd.Version} FLMSTR1 Host Read/Write permissions at 0x{off:X}",
            }, "Security", $"Unlock Intel IFD v{ifd.Version} FLMSTR1 host permissions");

            _btnUnlockIfd.Enabled = false;
            _btnUnlockIfd.Text = "IFD Unlock Queued";
            _overviewRow.Relayout();
            StatusMessage?.Invoke($"Queued Intel IFD FLMSTR1 unlock at offset 0x{off:X}. Save ROM to apply.");
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke("IFD unlock failed: " + ex.Message);
        }
    }

    public static string FormatFamilyName(FirmwareFamily f) => f switch
    {
        FirmwareFamily.UefiAmiAptio       => "UEFI • AMI Aptio IV/V",
        FirmwareFamily.UefiInsydeH2O      => "UEFI • InsydeH2O",
        FirmwareFamily.UefiPhoenixSct     => "UEFI • Phoenix SCT",
        FirmwareFamily.UefiGeneric        => "UEFI • Generic EDK2",
        FirmwareFamily.LegacyAmiBios6     => "Legacy • AMIBIOS6",
        FirmwareFamily.LegacyAmiBios8     => "Legacy • AMIBIOS8",
        FirmwareFamily.LegacyAward        => "Legacy • Award 4.51PG",
        FirmwareFamily.LegacyPhoenixAward => "Legacy • Phoenix-Award 6.00PG",
        FirmwareFamily.LegacyPhoenix      => "Legacy • Phoenix 4.0 / FirstBIOS",
        _                                 => "Unknown / Raw Binary",
    };
}
