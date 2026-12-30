using System.Text;
using BiosStudio.App.Controls;
using BiosStudio.App.Dialogs;
using BiosStudio.App.Session;
using BiosStudio.App.Theme;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Core.Patching;
using BiosStudio.Core.Safety;
using BiosStudio.Engines.Legacy.Recipes;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Safety;

namespace BiosStudio.App.Views;

/// <summary>
/// Tab 4: Modding &amp; Patch Studio — 3-sub-tab hub:
/// 1) Mod Recipes (UEFI + Legacy IModRecipe catalog w/ dry-run preview)
/// 2) UEFIPatch Engine (`patches.txt` editor + PatchPackLibrary + nibble-wildcard preview/apply)
/// 3) Table Locator &amp; Crossflash Toolkit (CPUID/SPI JEDEC/PCI DID/Voltage scanner, Flash-Lock Detector, Two-ROM Diff, 2MB->4MB Mirror)
/// </summary>
public sealed class RecipesView : UserControl
{
    private StudioSession? _session;
    private int _subTab = -1;

    private readonly UiButton[] _tabButtons = new UiButton[3];
    private readonly Panel _host = new();
    private readonly Panel[] _pages = new Panel[3];
    private readonly Panel _tabStrip = new();

    // ---- Sub-tab 0: Mod Recipes ----
    private sealed record PackComboItem(PatchPack Pack, PatchPackAssessment? Assessment)
    {
        public override string ToString()
        {
            if (Assessment == null) return Pack.Name;
            return Assessment.Level switch
            {
                PatchPackMatchLevel.Compatible => $"[Compatible] {Pack.Name}",
                PatchPackMatchLevel.Possible => $"[Possible] {Pack.Name}",
                _ => $"[Incompatible] {Pack.Name}",
            };
        }
    }

    private readonly List<RecipeEvaluation> _evaluations = new();
    private int _evalGen;
    private int _actionGen;
    private bool _suppressSelectionOutput;
    private string[]? _pendingSelectRecipeIds;
    private IModRecipe? _selectedRecipe;
    private ModRecipePreview? _lastPreview;
    private bool _recipeBusy;
    private bool _dryBuildRunning;
    private int _dryBuildGen;
    private string _listEmptyMessage = "";
    private string? _lastReportText;

    // ---- Recipes sub-tab layout (v2) ----
    private readonly UiDashFlexRow _filterRow = new();
    private readonly FlowLayoutPanel _toggleFlow = new();
    private readonly UiSearchBox _txtSearch = new();
    private readonly UiToggle _chkPlatformOnly = new();
    private readonly UiToggle _chkShowIncompatible = new();
    private readonly Label _lblCount = new();
    private readonly SplitContainer _split = new();
    private readonly UiScrollPanel _listScroll = new();
    private readonly UiRecipeListPanel _recipeList = new();
    private readonly UiScrollPanel _detailScroll = new();
    private readonly UiDashStackPanel _detailStack = new();
    private readonly UiCard _detailCard = new();
    private readonly UiDashStackPanel _detailBody = new();
    private readonly Label _lblName = new();
    private readonly FlowLayoutPanel _chipFlow = new();
    private readonly UiChip _pillCategory = new();
    private readonly UiChip _pillRisk = new();
    private readonly UiChip _pillStatus = new();
    private readonly Label _lblDesc = new();
    private readonly Label _lblPreviewSummary = new();
    private readonly UiDashBanner _warnBanner = new();
    private readonly Label _lblWarnings = new();
    private readonly Panel _paramPanel = new();
    private readonly FlowLayoutPanel _dynParamPanel = new();
    private readonly Dictionary<string, string> _dynParamValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _paramMemory = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Label> _dynParamLabels = new();
    private readonly FlowLayoutPanel _btnFlow = new();
    private readonly ProgressBar _pbBusy = new();
    private readonly TextBox _txtParamText = new();
    private readonly TextBox _txtParamKey = new();
    private readonly UiButton _bPreview = new();
    private readonly UiButton _bApply = new();
    private readonly UiButton _bCopyCmds = new();
    private readonly UiButton _bCopyReport = new();
    private readonly Label _lblDetailStatus = new();
    private readonly UiCard _stepsCard = new();
    private readonly Label _lblStepsCaption = new();
    private readonly UiStepTable _stepTable = new();
    private readonly UiCard _commandsCard = new();
    private readonly Label _lblOutputCaption = new();
    private readonly UiRecipeTextBlock _txtOutput = new();
    private readonly System.Windows.Forms.Timer _paramPreviewTimer = new() { Interval = 180 };
    private readonly System.Windows.Forms.Timer _searchTimer = new() { Interval = 160 };
    private string _listStatusText = "";
    private bool _splitterInitialized;

    /// <summary>Raised after the recipe list is (re)rendered: args = (applicable/ready count, total recipe count).</summary>
    public event Action<int, int>? RecipeCountsChanged;

    // ---- Sub-tab 1: UEFIPatch Engine ----
    private readonly ComboBox _cmbPacks = new();
    private readonly Label _lblPackReason = new();
    private readonly Button _bLoadPack = new();
    private readonly Button _bLoadPatchesFile = new();
    private readonly Button _bSavePatchesFile = new();
    private readonly Button _bPatchPreview = new();
    private readonly Button _bPatchApply = new();
    private readonly Ui.StatusPill _pillPatchStats = new();
    private readonly TextBox _txtPatches = new();
    private readonly TextBox _txtPatchReport = new();
    private readonly CheckBox _chkForcePackOverride = new();
    private readonly Label _lblPackGate = new();
    private PatchExecutionPreview? _lastPatchPreview;
    private PatchPackGateResult? _lastPatchGate;
    private int _lastPatchPreviewGen = -1;
    private StudioSession? _lastPatchPreviewSession;
    private string? _loadedPackId;
    private string? _loadedPackSnapshot;
    private string? _lastPatchPreviewText;
    private bool _patchBusy;

    // ---- Sub-tab 2: Table Locator & Crossflash Toolkit ----
    private readonly Button _bScanTables = new();
    private readonly Button _bScanLocks = new();
    private readonly Button _bCopyLocks = new();
    private readonly Button _bDiffRom = new();
    private readonly Button _bMirror4Mb = new();
    private readonly DataGridView _gridTables = new();
    private readonly DataGridView _gridLocks = new();
    private readonly TextBox _txtToolkitOut = new();
    private List<FlashLockItem> _detectedLocks = new();

    public event Action<string>? StatusMessage;

    public RecipesView()
    {
        BackColor = Ui.Bg;
        Dock = DockStyle.Fill;
        BuildUi();
        _paramPreviewTimer.Tick += (_, _) =>
        {
            _paramPreviewTimer.Stop();
            if (!IsDisposed && !Disposing && _session != null && _selectedRecipe != null && !_recipeBusy)
                RunRecipePreviewAsync();
        };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            if (!IsDisposed && !Disposing) RenderRecipeGrid(preserveRecipeId: _selectedRecipe?.Id);
        };
        SwitchSubTab(0);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
        {
            _detailStack.Relayout();
            _recipeList.Relayout();
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _detailStack.Relayout();
        _recipeList.Relayout();
    }

    /// <summary>Ctrl+F hook from the shell: jumps to Mod Recipes and focuses the search box.</summary>
    public void FocusSearch()
    {
        SwitchSubTab(0);
        try
        {
            if (!_txtSearch.Focus()) _txtSearch.Focus();
            _txtSearch.Inner.SelectAll();
        }
        catch (ObjectDisposedException) { }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_subTab == 0 && Visible)
        {
            if (keyData == Keys.Escape && _txtSearch.Text.Length > 0 && !_recipeBusy)
            {
                _searchTimer.Stop();
                _txtSearch.Text = "";
                RenderRecipeGrid(preserveRecipeId: _selectedRecipe?.Id);
                StatusMessage?.Invoke("Cleared recipe search.");
                return true;
            }
            if (keyData == Keys.F5 && _bPreview.Enabled)
            {
                RunRecipePreviewAsync();
                return true;
            }
            if (keyData == (Keys.Control | Keys.Enter) && _bApply.Enabled)
            {
                ApplyRecipeAsync();
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    public void SelectRecipeByIds(string[] candidateIds)
    {
        if (candidateIds == null || candidateIds.Length == 0) return;
        SwitchSubTab(0);
        if (_evaluations.Count == 0)
        {
            _pendingSelectRecipeIds = candidateIds;
            return;
        }
        TrySelectRecipeIdsNow(candidateIds);
    }

    private void TrySelectRecipeIdsNow(string[] candidateIds)
    {
        // Prefer a Ready match first; otherwise reveal incompatible recipes if a match exists
        RecipeEvaluation? match = null;
        foreach (string id in candidateIds)
        {
            match = _evaluations.FirstOrDefault(e => e.IsReady && e.Recipe.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (match != null) break;
        }
        if (match == null)
        {
            foreach (string id in candidateIds)
            {
                match = _evaluations.FirstOrDefault(e => e.Recipe.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (match != null) break;
            }
        }
        if (match == null) return;

        // A quick-action / dashboard jump must always land on the recipe, so relax whatever hides it.
        bool render = false;
        if (!match.IsReady && !_chkShowIncompatible.Checked)
        {
            _chkShowIncompatible.Checked = true; // fires CheckedChanged -> RenderRecipeGrid + PopulatePatchPacks
            render = false;
        }
        else if (!match.FamilyMatch && _chkPlatformOnly.Checked)
        {
            _chkPlatformOnly.Checked = false;    // fires CheckedChanged -> RenderRecipeGrid
            render = false;
        }
        else
        {
            render = true;
        }

        if (!MatchesSearch(match.Recipe, _txtSearch.Text.Trim()))
        {
            _searchTimer.Stop();
            _txtSearch.Text = "";
            render = true;
        }
        if (render) RenderRecipeGrid(preserveRecipeId: match.Recipe.Id);

        _recipeList.SelectById(match.Recipe.Id, scrollIntoView: true);
    }

    public void Bind(StudioSession? session)
    {
        if (_session != null) _session.ChangesUpdated -= OnSessionChangesUpdated;
        _session = session;
        if (_session != null) _session.ChangesUpdated += OnSessionChangesUpdated;

        _evalGen++;
        _actionGen++;
        _lastPatchPreviewGen = -1;
        _lastPatchPreviewSession = null;
        _evaluations.Clear();
        _selectedRecipe = null;
        _lastPreview = null;
        _lastPatchPreview = null;
        _lastPatchGate = null;
        _lastPatchPreviewText = null;
        _loadedPackId = null;
        _loadedPackSnapshot = null;
        _lastReportText = null;
        _bPatchApply.Enabled = false;
        _detectedLocks.Clear();
        _gridTables.Rows.Clear();
        _gridLocks.Rows.Clear();
        _paramMemory.Clear();
        _dryBuildGen++;
        _dryBuildRunning = false;
        // QC F4: a preview/apply/patch-preview/scan task left over from the previous ROM must not leave the new
        // session's busy flags stuck true and its actions disabled until that stale task finishes. Every stale
        // completion is already discarded by its generation guard (gen != _actionGen), and those finally blocks
        // now only reset state when their generation still matches.
        _recipeBusy = false;
        _patchBusy = false;
        _bPreview.Enabled = false;
        _bApply.Enabled = false;
        _bPatchPreview.Enabled = true;
        _bPatchApply.Enabled = false;
        _bScanTables.Enabled = true;
        _bDiffRom.Enabled = session != null;
        _bCopyLocks.Enabled = false;
        UseWaitCursor = false;
        _pbBusy.Visible = false;
        _searchTimer.Stop();
        _bMirror4Mb.Enabled = session != null && session.Image.RawBytes.Length == 2 * 1024 * 1024;
        _txtToolkitOut.Text = "Click 'Scan Hardware Tables', 'Detect Flash Locks', or 'Compare Two ROMs…' above.";
        _pillPatchStats.SetStyleColors(Ui.Muted, Ui.Card, Ui.Dim, "[0/0/0] Ready");
        PopulatePatchPacks(session);
        EvaluateAndPopulateRecipesAsync(preserveRecipeId: session?.LastSelectedRecipeId);
    }

    private void OnSessionChangesUpdated()
    {
        if (IsDisposed || Disposing || _session == null) return;
        if (InvokeRequired)
        {
            if (IsHandleCreated)
            {
                try { BeginInvoke(OnSessionChangesUpdated); }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }
            return;
        }
        EvaluateAndPopulateRecipesAsync(preserveRecipeId: _selectedRecipe?.Id ?? _session.LastSelectedRecipeId, preserveOutput: true, forceRefresh: true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_session != null) _session.ChangesUpdated -= OnSessionChangesUpdated;
            _paramPreviewTimer.Dispose();
            _searchTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    private void BuildUi()
    {
        // ---- Page header ----
        var headerHost = new UiDashStackPanel
        {
            Dock = DockStyle.Top,
            BackColor = Ui.Bg,
            Spacing = 4,
            Padding = new Padding(UiMetrics.PadXl, 20, UiMetrics.PadXl, 6),
        };
        var lblTitle = new Label
        {
            Text = "Patch Studio",
            Font = Ui.TitleFont,
            ForeColor = Ui.TextHi,
            BackColor = Ui.Bg,
            AutoSize = true,
            UseMnemonic = false,
        };
        var lblSubtitle = new Label
        {
            Text = "One-click patches and mod recipes for the loaded ROM",
            Font = Ui.UIFont,
            ForeColor = Ui.Muted,
            BackColor = Ui.Bg,
            AutoSize = true,
            UseMnemonic = false,
        };
        headerHost.Add(lblTitle, w => UiDashLayout.MeasureWrapped(lblTitle, w));
        headerHost.Add(lblSubtitle, w => UiDashLayout.MeasureWrapped(lblSubtitle, w));

        // ---- Sub-tab strip: Mod Recipes / UEFIPatch Engine / Table Locator & Crossflash Toolkit ----
        _tabStrip.Dock = DockStyle.Top;
        _tabStrip.BackColor = Ui.Bg;
        _tabStrip.Height = 48;
        var tabFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Ui.Bg,
            Padding = new Padding(UiMetrics.PadXl, 2, UiMetrics.PadXl, 4),
        };
        (string Text, string Label, string Glyph)[] tabs =
        [
            ("Mod Recipes", "Mod Recipes", "bolt"),
            ("UEFIPatch Engine (patches.txt)", "UEFIPatch Engine (patches.txt)", "file"),
            ("Table Locator && Crossflash Toolkit", "Table Locator & Crossflash Toolkit", "wrench"),
        ];
        for (int i = 0; i < 3; i++)
        {
            int idx = i;
            var btn = new UiButton
            {
                Text = tabs[i].Text,
                Glyph = tabs[i].Glyph,
                Variant = UiButtonVariant.Ghost,
                AutoFit = true,
                UseMnemonic = false,
                Margin = new Padding(0, 0, 8, 0),
                AccessibleName = "Show " + tabs[i].Label,
            };
            UiTip.Set(btn, "Switch to " + tabs[i].Label);
            btn.Click += (_, _) => SwitchSubTab(idx);
            _tabButtons[i] = btn;
            tabFlow.Controls.Add(btn);
        }
        _tabStrip.Controls.Add(tabFlow);

        _host.Dock = DockStyle.Fill;
        _host.BackColor = Ui.Bg;

        _pages[0] = BuildRecipesSubTab();
        _pages[1] = BuildUefiPatchSubTab();
        _pages[2] = BuildToolkitSubTab();

        foreach (var p in _pages)
        {
            p.Dock = DockStyle.Fill;
            p.Visible = false;
            _host.Controls.Add(p);
        }

        Controls.Add(_host);
        Controls.Add(_tabStrip);
        Controls.Add(headerHost);
        _host.BringToFront();
    }

    private void SwitchSubTab(int idx)
    {
        if (_subTab == idx) return;
        _subTab = idx;
        for (int i = 0; i < 3; i++)
        {
            _pages[i].Visible = i == idx;
            var btn = _tabButtons[i];
            if (btn == null) continue;
            btn.Variant = i == idx ? UiButtonVariant.Primary : UiButtonVariant.Ghost;
            btn.Invalidate();
        }
    }

    // ================= Sub-tab 0: Mod Recipes =================

    private Panel BuildRecipesSubTab()
    {
        var page = new Panel { BackColor = Ui.Bg, Padding = new Padding(UiMetrics.PadXl, 4, UiMetrics.PadXl, 16) };

        // ---- Filter row: search box + toggles + right-aligned result count ----
        var filterHost = new Panel { Dock = DockStyle.Top, Height = 48, BackColor = Ui.Bg };
        _filterRow.Dock = DockStyle.Top;
        _filterRow.Height = 36;
        _filterRow.BackColor = Ui.Bg;
        _filterRow.Gap = 12;

        _txtSearch.PlaceholderText = "Search recipes — name, id, description, category…";
        _txtSearch.SetAccessible("Search recipes");
        _txtSearch.TextChanged += (_, _) =>
        {
            _searchTimer.Stop();
            _searchTimer.Start();
        };
        _txtSearch.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && _txtSearch.Text.Length > 0)
            {
                e.SuppressKeyPress = true;
                _searchTimer.Stop();
                _txtSearch.Text = "";
                RenderRecipeGrid(preserveRecipeId: _selectedRecipe?.Id);
            }
            else if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Down)
            {
                e.SuppressKeyPress = true;
                FocusFirstRecipeRow();
            }
        };
        UiTip.Set(_txtSearch, "Filter recipes by name, id, description or category. Several words must all match (e.g. 'rebar intel'). Esc clears, Enter jumps to the list.");
        _filterRow.SetLeft(_txtSearch, _ => 34);

        _toggleFlow.BackColor = Ui.Bg;
        _toggleFlow.WrapContents = false;
        _toggleFlow.FlowDirection = FlowDirection.LeftToRight;
        _toggleFlow.AutoSize = false;
        _toggleFlow.Height = 34;

        _chkPlatformOnly.Text = "This platform only";
        _chkPlatformOnly.UseMnemonic = false;
        _chkPlatformOnly.Checked = true;
        _chkPlatformOnly.Margin = new Padding(0, 5, 16, 0);
        _chkPlatformOnly.CheckedChanged += (_, _) => RenderRecipeGrid(preserveRecipeId: _selectedRecipe?.Id);
        UiTip.Set(_chkPlatformOnly, "On (default): only recipes for the loaded ROM's firmware platform are listed.\nOff: include other-platform recipes (they stay greyed out as 'Other Platform').");

        _chkShowIncompatible.Text = "Show other platforms";
        _chkShowIncompatible.UseMnemonic = false;
        _chkShowIncompatible.Checked = false;
        _chkShowIncompatible.Margin = new Padding(0, 5, 0, 0);
        _chkShowIncompatible.CheckedChanged += (_, _) =>
        {
            RenderRecipeGrid(preserveRecipeId: _selectedRecipe?.Id);
            // The toggle also governs which built-in patch packs are listed (platform-specific packs
            // are hidden on unrelated boards unless this is on).
            PopulatePatchPacks(_session, loadEditor: false);
        };
        UiTip.Set(_chkShowIncompatible, "Also list recipes that do not apply to this ROM (same-platform 'Not Applicable') and incompatible built-in patch packs.\nUntick 'This platform only' to include other platforms.");

        _toggleFlow.Controls.AddRange([_chkPlatformOnly, _chkShowIncompatible]);
        UpdateToggleFlowWidth();
        _filterRow.AddRight(_toggleFlow);

        _lblCount.Text = "Showing 0 of 0";
        _lblCount.Font = Ui.SmallFont;
        _lblCount.ForeColor = Ui.Muted;
        _lblCount.BackColor = Ui.Bg;
        _lblCount.AutoSize = true;
        _lblCount.UseMnemonic = false;
        _filterRow.AddRight(_lblCount);

        filterHost.Controls.Add(_filterRow);
        filterHost.Resize += (_, _) =>
        {
            _filterRow.Width = filterHost.ClientSize.Width;
            _filterRow.Relayout();
        };
        page.Controls.Add(filterHost);

        // ---- Split: recipe list (left) | detail (right) ----
        _split.Dock = DockStyle.Fill;
        _split.BackColor = Ui.Bg;
        _split.SplitterWidth = 8;
        _split.FixedPanel = FixedPanel.Panel1;
        _split.Panel1.BackColor = Ui.Card;
        _split.Panel2.BackColor = Ui.Bg;

        _listScroll.Dock = DockStyle.Fill;
        _listScroll.BackColor = Ui.Card;
        _listScroll.MaxContentWidth = 0;
        _listScroll.SidePadding = 0;
        _listScroll.TopPadding = 6;
        _listScroll.BottomPadding = 12;
        _listScroll.Content = _recipeList;
        _listScroll.Resize += (_, _) => DeferScrollRelayout(_listScroll);
        _recipeList.BackColor = Ui.Card;
        _recipeList.SelectionChanged += (_, _) => OnRecipeSelectionChanged();
        _recipeList.RowActivated += (_, _) =>
        {
            if (_bPreview.Enabled) RunRecipePreviewAsync();
        };
        _split.Panel1.Controls.Add(_listScroll);

        _detailScroll.Dock = DockStyle.Fill;
        _detailScroll.BackColor = Ui.Bg;
        _detailScroll.MaxContentWidth = 0;
        _detailScroll.SidePadding = 16;
        _detailScroll.TopPadding = 16;
        _detailScroll.BottomPadding = 20;

        _detailStack.BackColor = Ui.Bg;
        _detailStack.Spacing = 16;

        BuildDetailCards();

        _detailStack.Add(_detailCard, w => UiDashLayout.CardHeight(_detailCard, _detailBody.MeasureHeight(UiDashLayout.CardInnerWidth(_detailCard, w))));
        _detailStack.Add(_stepsCard, w => UiDashLayout.CardHeight(_stepsCard, _stepTable.MeasureHeight(UiDashLayout.CardInnerWidth(_stepsCard, w))));
        _detailStack.Add(_commandsCard, w => UiDashLayout.CardHeight(_commandsCard, _txtOutput.MeasureHeight(UiDashLayout.CardInnerWidth(_commandsCard, w))));
        _detailScroll.Content = _detailStack;
        _detailScroll.Resize += (_, _) => DeferScrollRelayout(_detailScroll);
        _split.Panel2.Controls.Add(_detailScroll);

        _split.HandleCreated += (_, _) => ApplyDefaultSplitter();
        _split.SizeChanged += (_, _) =>
        {
            if (!_split.IsHandleCreated) return;
            if (!_splitterInitialized) { ApplyDefaultSplitter(); return; }
            try
            {
                int max = Math.Max(_split.Panel1MinSize, _split.Width - _split.SplitterWidth - _split.Panel2MinSize);
                if (_split.SplitterDistance > max) _split.SplitterDistance = max;
            }
            catch { /* layout settling */ }
        };

        page.Controls.Add(_split);
        _split.BringToFront();
        return page;
    }

    private void UpdateToggleFlowWidth()
    {
        int w = 0;
        foreach (Control c in _toggleFlow.Controls)
            if (c.Visible) w += c.Width + c.Margin.Horizontal;
        _toggleFlow.Size = new Size(Math.Max(10, w), 34);
        if (_filterRow.IsHandleCreated) _filterRow.Relayout();
    }

    private void ApplyDefaultSplitter()
    {
        if (_splitterInitialized || _split.Width < 740) return;
        try
        {
            int max = Math.Max(340, _split.Width - _split.SplitterWidth - 320);
            int target = Math.Clamp(390, 340, max);
            _split.SplitterDistance = target;
            _split.Panel1MinSize = 340;
            _split.Panel2MinSize = 320;
            _splitterInitialized = true;
        }
        catch { /* layout not ready yet */ }
    }

    private static void StyleCardCaption(Label lbl)
    {
        lbl.Font = Ui.SmallFont;
        lbl.ForeColor = Ui.Muted;
        lbl.BackColor = Ui.Card;
        lbl.AutoSize = false;
        lbl.AutoEllipsis = true;
        lbl.TextAlign = ContentAlignment.MiddleRight;
        lbl.UseMnemonic = false;
        lbl.Size = new Size(340, 20);
    }

    private void BuildDetailCards()
    {
        // ---- Detail header card: title, chips, description, summary, warnings, params, actions ----
        _detailBody.BackColor = Ui.Card;
        _detailBody.Spacing = 8;
        _detailBody.Dock = DockStyle.Top;
        _detailCard.Content.Controls.Add(_detailBody);

        _lblName.Text = "Select a Mod Recipe";
        _lblName.Font = UiDashLayout.Title16Font;
        _lblName.ForeColor = Ui.TextHi;
        _lblName.BackColor = Ui.Card;
        _lblName.AutoSize = true;
        _lblName.UseMnemonic = false;
        _detailBody.Add(_lblName, w => UiDashLayout.MeasureWrapped(_lblName, w));

        _chipFlow.BackColor = Ui.Card;
        _chipFlow.WrapContents = true;
        _chipFlow.FlowDirection = FlowDirection.LeftToRight;
        _chipFlow.AutoSize = false;
        _pillCategory.Margin = new Padding(0, 0, 6, 0);
        _pillRisk.Margin = new Padding(0, 0, 6, 0);
        _pillStatus.Margin = new Padding(0, 0, 6, 0);
        _chipFlow.Controls.AddRange([_pillCategory, _pillRisk, _pillStatus]);
        _detailBody.Add(_chipFlow, w => UiDashLayout.FlowHeight(_chipFlow, w));
        SetChipInfo(_pillCategory, UiChipKind.Neutral, "—");
        SetChipInfo(_pillRisk, UiChipKind.Neutral, "—");
        SetChipInfo(_pillStatus, UiChipKind.Neutral, "—");

        _lblDesc.Font = Ui.UIFont;
        _lblDesc.ForeColor = Ui.Text;
        _lblDesc.BackColor = Ui.Card;
        _lblDesc.AutoSize = true;
        _lblDesc.UseMnemonic = false;
        _lblDesc.Visible = false;
        _detailBody.Add(_lblDesc, w => UiDashLayout.MeasureWrapped(_lblDesc, w));

        _lblPreviewSummary.Font = Ui.SmallFont;
        _lblPreviewSummary.ForeColor = Ui.Muted;
        _lblPreviewSummary.BackColor = Ui.Card;
        _lblPreviewSummary.AutoSize = true;
        _lblPreviewSummary.UseMnemonic = false;
        _lblPreviewSummary.Text = "Dry-run preview summary appears here — previews never modify the ROM.";
        _detailBody.Add(_lblPreviewSummary, w => UiDashLayout.MeasureWrapped(_lblPreviewSummary, w));

        _warnBanner.BackColor = Ui.WarningBg;
        _warnBanner.BorderColor = Ui.Mix(Ui.Warning, Ui.WarningBg, 0.55);
        _warnBanner.Visible = false;
        _lblWarnings.Font = Ui.SmallFont;
        _lblWarnings.ForeColor = Ui.Warning;
        _lblWarnings.BackColor = Ui.WarningBg;
        _lblWarnings.AutoSize = true;
        _lblWarnings.UseMnemonic = false;
        _warnBanner.Controls.Add(_lblWarnings);
        _warnBanner.Layout += (_, _) =>
        {
            _lblWarnings.MaximumSize = new Size(Math.Max(40, _warnBanner.ClientSize.Width - 24), 0);
            _lblWarnings.Location = new Point(12, 8);
        };
        _detailBody.Add(_warnBanner, w => !_warnBanner.Visible ? 0 : UiDashLayout.MeasureWrapped(_lblWarnings, w - 24) + 16);

        // Sign-on recipe parameters (New Text / DMI Key)
        _paramPanel.BackColor = Ui.Card;
        _paramPanel.Visible = false;
        var lblT = new Label { Text = "New Text:", AutoSize = true, ForeColor = Ui.Muted, Font = Ui.SmallFont, BackColor = Ui.Card, UseMnemonic = false };
        Ui.DarkText(_txtParamText);
        _txtParamText.AccessibleName = "New text";
        _txtParamText.Text = "BIOSAnything Modded BIOS";
        var textWrap = Ui.WrapFrame(_txtParamText);
        textWrap.SetBounds(62, 2, 240, 26);
        var lblK = new Label { Text = "DMI Key:", AutoSize = true, ForeColor = Ui.Muted, Font = Ui.SmallFont, BackColor = Ui.Card, UseMnemonic = false };
        Ui.DarkText(_txtParamKey);
        _txtParamKey.AccessibleName = "DMI key";
        _txtParamKey.Text = "Product";
        var keyWrap = Ui.WrapFrame(_txtParamKey);
        keyWrap.SetBounds(374, 2, 130, 26);
        lblT.Location = new Point(0, 7);
        lblK.Location = new Point(312, 7);
        _paramPanel.Controls.AddRange([lblT, textWrap, lblK, keyWrap]);
        _detailBody.Add(_paramPanel, _ => 34);

        _dynParamPanel.BackColor = Ui.Card;
        _dynParamPanel.FlowDirection = FlowDirection.LeftToRight;
        _dynParamPanel.WrapContents = true;
        _dynParamPanel.AutoScroll = false;
        _dynParamPanel.Visible = false;
        _detailBody.Add(_dynParamPanel, w => _dynParamPanel.Visible ? Math.Max(30, UiDashLayout.FlowHeight(_dynParamPanel, w)) : 0);

        // Action buttons (wrap to the next line when the pane is narrow)
        _btnFlow.BackColor = Ui.Card;
        _btnFlow.WrapContents = true;
        _btnFlow.FlowDirection = FlowDirection.LeftToRight;
        _btnFlow.AutoSize = false;

        _bApply.Text = "Apply to Queue…";
        _bApply.Glyph = "bolt";
        _bApply.Variant = UiButtonVariant.Primary;
        _bApply.AutoFit = true;
        _bApply.UseMnemonic = false;
        _bApply.Margin = new Padding(0, 0, 8, 8);
        _bApply.Click += (_, _) => ApplyRecipeAsync();
        UiTip.Set(_bApply, "Review risk, protected-region guard verdict and backup, then queue the recipe's edits (Ctrl+Enter). Nothing is written until Save ROM.");

        _bPreview.Text = "Dry-Run Preview";
        _bPreview.Glyph = "search";
        _bPreview.Variant = UiButtonVariant.Secondary;
        _bPreview.AutoFit = true;
        _bPreview.UseMnemonic = false;
        _bPreview.Margin = new Padding(0, 0, 8, 8);
        _bPreview.Click += (_, _) => RunRecipePreviewAsync();
        UiTip.Set(_bPreview, "Run the recipe's dry-run preview against the loaded ROM (F5). Nothing is modified — steps, warnings, risk level and runtime commands are computed.");

        _bCopyCmds.Text = "Copy Commands / Guide";
        _bCopyCmds.Glyph = "copy";
        _bCopyCmds.Variant = UiButtonVariant.Secondary;
        _bCopyCmds.AutoFit = true;
        _bCopyCmds.UseMnemonic = false;
        _bCopyCmds.Enabled = false;
        _bCopyCmds.Margin = new Padding(0, 0, 8, 8);
        _bCopyCmds.Click += (_, _) => CopyRuntimeCommands();
        UiTip.Set(_bCopyCmds, "Copy the runtime setup_var / RU.efi commands (zero-flash guide) for this preview to the clipboard.");

        _bCopyReport.Text = "Copy Report";
        _bCopyReport.Glyph = "doc";
        _bCopyReport.Variant = UiButtonVariant.Ghost;
        _bCopyReport.AutoFit = true;
        _bCopyReport.UseMnemonic = false;
        _bCopyReport.Enabled = false;
        _bCopyReport.Margin = new Padding(0, 0, 8, 8);
        _bCopyReport.Click += (_, _) => CopyReportText();
        UiTip.Set(_bCopyReport, "Copy the full text of the output pane (preview report / apply summary / dry-build write report) to the clipboard.");

        _pbBusy.Style = ProgressBarStyle.Marquee;
        _pbBusy.MarqueeAnimationSpeed = 24;
        _pbBusy.Size = new Size(120, 12);
        _pbBusy.Margin = new Padding(4, 11, 0, 8);
        _pbBusy.Visible = false;

        _btnFlow.Controls.AddRange([_bApply, _bPreview, _bCopyCmds, _bCopyReport, _pbBusy]);
        _detailBody.Add(_btnFlow, w => UiDashLayout.FlowHeight(_btnFlow, w));

        _lblDetailStatus.Font = Ui.SmallFont;
        _lblDetailStatus.ForeColor = Ui.Muted;
        _lblDetailStatus.BackColor = Ui.Card;
        _lblDetailStatus.AutoSize = true;
        _lblDetailStatus.UseMnemonic = false;
        _lblDetailStatus.Visible = false;
        _detailBody.Add(_lblDetailStatus, w => _lblDetailStatus.Visible ? UiDashLayout.MeasureWrapped(_lblDetailStatus, w) : 0);

        // ---- Planned steps card ----
        _stepsCard.Title = "Planned steps";
        _stepsCard.BackColor = Ui.Card;
        _lblStepsCaption.Text = "no preview yet";
        StyleCardCaption(_lblStepsCaption);
        _stepsCard.HeaderRight = _lblStepsCaption;
        _stepTable.BackColor = Ui.Card;
        _stepTable.Dock = DockStyle.Fill;
        _stepsCard.Content.Controls.Add(_stepTable);

        // ---- Runtime commands / guide card ----
        _commandsCard.Title = "Runtime commands / guide";
        _commandsCard.BackColor = Ui.Card;
        StyleCardCaption(_lblOutputCaption);
        _commandsCard.HeaderRight = _lblOutputCaption;
        _txtOutput.AccessibleName = "Runtime commands and guide";
        _txtOutput.Text = "Open a BIOS image to inspect applicable Mod Recipes.";
        _txtOutput.Dock = DockStyle.Fill;
        _txtOutput.TextChanged += (_, _) => RelayoutDetail();
        _commandsCard.Content.Controls.Add(_txtOutput);
    }

    private static UiChipKind RiskKind(SecuritySeverity sev) => sev switch
    {
        SecuritySeverity.CriticalBrickRisk => UiChipKind.Danger,
        SecuritySeverity.Danger => UiChipKind.Danger,
        SecuritySeverity.Warning => UiChipKind.Warning,
        _ => UiChipKind.Info,
    };

    private static void SetChipInfo(UiChip chip, UiChipKind kind, string label)
    {
        chip.Kind = kind;
        chip.Label = label;
    }

    private void SetStepsCaption(string text)
    {
        _lblStepsCaption.Text = text ?? "";
        UiTip.Set(_lblStepsCaption, _lblStepsCaption.Text);
    }

    private void SetOutputCaption(string text)
    {
        _lblOutputCaption.Text = text ?? "";
        UiTip.Set(_lblOutputCaption, _lblOutputCaption.Text);
    }

    private void SetOutputHeader(string title, string caption)
    {
        string t = title ?? "";
        if (_commandsCard.Title != t) _commandsCard.Title = t;
        SetOutputCaption(caption);
    }

    private void SetListCount(string showing, string statusTooltip)
    {
        _listStatusText = showing ?? "";
        _lblCount.Text = _listStatusText;
        UiTip.Set(_lblCount, statusTooltip ?? "");
        if (_filterRow.IsHandleCreated) _filterRow.Relayout();
    }

    private void RelayoutDetail()
    {
        if (IsDisposed || Disposing) return;
        _detailBody.Relayout();
        _detailStack.Relayout();
    }

    /// <summary>One deferred layout pass after a scroll panel shrinks (clears a stale horizontal scrollbar — see UiScrollPanel note).</summary>
    private void DeferScrollRelayout(UiScrollPanel sp)
    {
        if (IsDisposed || Disposing) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed || Disposing) return;
                if (ReferenceEquals(sp, _detailScroll)) { _detailBody.Relayout(); _detailStack.Relayout(); }
                else _recipeList.Relayout();
                sp.PerformLayout();
            });
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    // ================= Sub-tab 1: UEFIPatch Engine (`patches.txt` & Packs) =================

    private Panel BuildUefiPatchSubTab()
    {
        var page = new Panel { BackColor = Ui.Bg };

        var bar = new Panel { Dock = DockStyle.Top, Height = 46, BackColor = Ui.Bar };
        bar.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = Ui.Hair });
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Ui.Bar, Padding = new Padding(10, 8, 10, 6) };

        Ui.DarkCombo(_cmbPacks);
        _cmbPacks.Width = 336;
        _cmbPacks.SelectedIndexChanged += (_, _) => { UpdateSelectedPackReason(); UpdatePackGateLabel(); };
        foreach (var pack in PatchPackLibrary.All) _cmbPacks.Items.Add(new PackComboItem(pack, null));
        if (_cmbPacks.Items.Count > 0) _cmbPacks.SelectedIndex = 0;

        _bLoadPack.Text = "Load Pack"; _bLoadPack.Size = new Size(88, 28); _bLoadPack.Margin = new Padding(6, 0, 10, 0); _bLoadPack.DarkButton();
        _bLoadPack.Click += (_, _) => LoadSelectedPatchPack();

        _bLoadPatchesFile.Text = "Open patches.txt…"; _bLoadPatchesFile.Size = new Size(134, 28); _bLoadPatchesFile.Margin = new Padding(0, 0, 6, 0); _bLoadPatchesFile.DarkButton();
        _bLoadPatchesFile.Click += (_, _) => LoadPatchesFile();

        _bSavePatchesFile.Text = "Save…"; _bSavePatchesFile.Size = new Size(72, 28); _bSavePatchesFile.Margin = new Padding(0, 0, 12, 0); _bSavePatchesFile.DarkButton();
        _bSavePatchesFile.Click += (_, _) => SavePatchesFile();

        _bPatchPreview.Text = "Dry-Run Preview"; _bPatchPreview.Size = new Size(132, 28); _bPatchPreview.Margin = new Padding(0, 0, 6, 0); _bPatchPreview.DarkButton();
        _bPatchPreview.Click += (_, _) => RunPatchPreviewAsync();

        _bPatchApply.Text = "Apply to Queue"; _bPatchApply.Size = new Size(126, 28); _bPatchApply.Margin = new Padding(0, 0, 8, 0); _bPatchApply.DarkButton(primary: true);
        _bPatchApply.Enabled = false;
        _bPatchApply.Click += (_, _) => ApplyPatchPreview();

        // QC2-007: explicit override for an INCOMPATIBLE pack / ExpectedHits mismatch — the GUI equivalent of CLI --force.
        Ui.DarkCheck(_chkForcePackOverride);
        _chkForcePackOverride.Text = "Force override (--force)";
        _chkForcePackOverride.AutoSize = true;
        _chkForcePackOverride.UseMnemonic = false;
        _chkForcePackOverride.ForeColor = Ui.Warning;
        _chkForcePackOverride.Font = Ui.SmallFont;
        _chkForcePackOverride.Margin = new Padding(0, 4, 8, 0);
        _chkForcePackOverride.CheckedChanged += (_, _) => { UpdatePatchApplyState(); UpdatePackGateLabel(); };
        UiTip.Set(_chkForcePackOverride,
            "CLI --force equivalent: allows applying an INCOMPATIBLE built-in pack or a pack whose ExpectedHits fingerprint " +
            "does not match this ROM. Without it an incompatible pack is blocked; an ExpectedHits mismatch asks for explicit confirmation.");

        _pillPatchStats.Margin = new Padding(4, 2, 0, 0);
        flow.Controls.AddRange([_cmbPacks, _bLoadPack, _bLoadPatchesFile, _bSavePatchesFile, _bPatchPreview, _bPatchApply, _chkForcePackOverride, _pillPatchStats]);
        bar.Controls.Add(flow);

        var reasonBar = new Panel { Dock = DockStyle.Top, Height = 26, BackColor = Ui.Panel };
        reasonBar.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = Ui.Hair });
        _lblPackReason.AutoEllipsis = true;
        _lblPackReason.Dock = DockStyle.Fill;
        _lblPackReason.Padding = new Padding(12, 5, 12, 0);
        _lblPackReason.Font = Ui.SmallFont;
        _lblPackReason.ForeColor = Ui.Muted;
        _lblPackReason.Text = "Open a BIOS image to assess built-in patch pack compatibility.";
        reasonBar.Controls.Add(_lblPackReason);

        // QC2-007: pack-gate verdict strip (compatibility, ExpectedHits, protected-region guard, risk --yes confirmation).
        var gateBar = new Panel { Dock = DockStyle.Top, Height = 24, BackColor = Ui.Bar };
        gateBar.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = Ui.Hair });
        _lblPackGate.AutoEllipsis = true;
        _lblPackGate.Dock = DockStyle.Fill;
        _lblPackGate.Padding = new Padding(12, 4, 12, 0);
        _lblPackGate.Font = Ui.SmallFont;
        _lblPackGate.ForeColor = Ui.Muted;
        _lblPackGate.UseMnemonic = false;
        _lblPackGate.Text = "PACK GATE: built-in pack previews are assessed like CLI `patch <rom> <pack-id>` (compatibility, ExpectedHits, guard, risk --yes).";
        UiTip.Set(_lblPackGate, "Verdict of the built-in pack gates evaluated on Dry-Run Preview / Apply (same checks as the CLI `patch` command).");
        gateBar.Controls.Add(_lblPackGate);

        var split = new SplitContainer { Dock = DockStyle.Fill, BackColor = Ui.Bg, SplitterWidth = 5 };
        split.Panel1.BackColor = Ui.Panel;
        split.Panel2.BackColor = Ui.Panel;

        var hdrEd = new Ui.PaneHeader { Title = "PATCHES.TXT EDITOR (UEFI: <GUID> <SecHex> P|O:find:replace  |  LEGACY: MOD:<id> P|O:...)", Accent = Ui.Accent, Dock = DockStyle.Top };
        _txtPatches.Multiline = true;
        _txtPatches.ScrollBars = ScrollBars.Both;
        _txtPatches.WordWrap = false;
        _txtPatches.AcceptsTab = true;
        _txtPatches.BackColor = Ui.Input;
        _txtPatches.ForeColor = Ui.Text;
        _txtPatches.BorderStyle = BorderStyle.None;
        _txtPatches.Font = Ui.MonoSmall;
        _txtPatches.Dock = DockStyle.Fill;
        _txtPatches.Text = "# Open a BIOS image to auto-select a compatible patch pack, or open any UEFIPatch patches.txt file.";
        _txtPatches.TextChanged += (_, _) =>
        {
            // Any edit after a preview/apply invalidates the previewed operation set (text may no longer be the loaded pack).
            if (_patchBusy) return;
            UpdatePatchApplyState();
            UpdatePackGateLabel();
        };
        split.Panel1.Controls.Add(_txtPatches);
        split.Panel1.Controls.Add(hdrEd);
        _txtPatches.BringToFront();

        var hdrRep = new Ui.PaneHeader { Title = "DRY-RUN MATCH REPORT & DUPLICATE-COPY ALERTS", Accent = Ui.Accent2, Dock = DockStyle.Top };
        _txtPatchReport.Multiline = true;
        _txtPatchReport.ReadOnly = true;
        _txtPatchReport.ScrollBars = ScrollBars.Both;
        _txtPatchReport.WordWrap = false;
        _txtPatchReport.BackColor = Ui.Input;
        _txtPatchReport.ForeColor = Ui.NodeText;
        _txtPatchReport.BorderStyle = BorderStyle.None;
        _txtPatchReport.Font = Ui.MonoSmall;
        _txtPatchReport.Dock = DockStyle.Fill;
        _txtPatchReport.Text = "Select a built-in community patch pack (or open any UEFIPatch patches.txt file) and click 'Dry-Run Preview' to test exact byte matches before queuing.";
        split.Panel2.Controls.Add(_txtPatchReport);
        split.Panel2.Controls.Add(hdrRep);
        _txtPatchReport.BringToFront();

        split.HandleCreated += (_, _) => { if (split.Width > 300) split.SplitterDistance = (int)(split.Width * 0.54); };
        page.Controls.Add(split);
        page.Controls.Add(gateBar);
        page.Controls.Add(reasonBar);
        page.Controls.Add(bar);
        split.BringToFront();
        return page;
    }

    // ================= Sub-tab 2: Table Locator & Crossflash Toolkit =================

    private Panel BuildToolkitSubTab()
    {
        var page = new Panel { BackColor = Ui.Bg };

        var bar = new Panel { Dock = DockStyle.Top, Height = 46, BackColor = Ui.Bar };
        bar.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = Ui.Hair });
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Ui.Bar, Padding = new Padding(10, 8, 10, 6) };

        _bScanTables.Text = "Scan Hardware Tables"; _bScanTables.Size = new Size(164, 28); _bScanTables.DarkButton(primary: true);
        _bScanTables.Click += (_, _) => RunTableScanAsync();

        _bScanLocks.Text = "Detect Flash Locks"; _bScanLocks.Size = new Size(146, 28); _bScanLocks.Margin = new Padding(8, 0, 0, 0); _bScanLocks.DarkButton();
        _bScanLocks.Click += (_, _) => RunFlashLockScan();

        _bCopyLocks.Text = "Copy Unlock Cmds"; _bCopyLocks.Size = new Size(140, 28); _bCopyLocks.Margin = new Padding(6, 0, 12, 0); _bCopyLocks.DarkButton();
        _bCopyLocks.Enabled = false;
        _bCopyLocks.Click += (_, _) => CopyFlashLockCommands();

        _bDiffRom.Text = "Compare Two ROMs (Diff)…"; _bDiffRom.Size = new Size(184, 28); _bDiffRom.Margin = new Padding(0, 0, 8, 0); _bDiffRom.DarkButton();
        _bDiffRom.Click += (_, _) => CompareWithRomAsync();

        _bMirror4Mb.Text = "2 MB → 4 MB SPI Mirror…"; _bMirror4Mb.Size = new Size(176, 28); _bMirror4Mb.DarkButton();
        _bMirror4Mb.Enabled = false;
        _bMirror4Mb.Click += (_, _) => ExportMirrored4Mb();

        flow.Controls.AddRange([_bScanTables, _bScanLocks, _bCopyLocks, _bDiffRom, _bMirror4Mb]);
        bar.Controls.Add(flow);

        var splitV = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, BackColor = Ui.Bg, SplitterWidth = 5 };
        splitV.Panel1.BackColor = Ui.Bg;
        splitV.Panel2.BackColor = Ui.Panel;

        var splitTop = new SplitContainer { Dock = DockStyle.Fill, BackColor = Ui.Bg, SplitterWidth = 5 };
        splitTop.Panel1.BackColor = Ui.Panel;
        splitTop.Panel2.BackColor = Ui.Panel;

        var hdrTbl = new Ui.PaneHeader { Title = "TABLE LOCATOR (CPUID • SPI JEDEC • PCI DID • VOLTAGE CLAMPS)", Accent = Ui.Accent, Dock = DockStyle.Top };
        Ui.DarkGrid(_gridTables);
        _gridTables.Dock = DockStyle.Fill;
        _gridTables.Columns.Add(Ui.GridCol("Kind", 136));
        _gridTables.Columns.Add(Ui.GridCol("Source Module", 150));
        _gridTables.Columns.Add(Ui.GridCol("Offset", 84));
        _gridTables.Columns.Add(Ui.GridCol("Details", 240, fill: true));
        _gridTables.SelectionChanged += (_, _) =>
        {
            if (_gridTables.SelectedRows.Count > 0 && _gridTables.SelectedRows[0].Tag is LocatedTableEntry te)
                _txtToolkitOut.Text = $"[{te.Kind}] {te.Name} in {te.SourceModule} @ +0x{te.Offset:X} ({te.Length} B)\r\n{te.Details}\r\n\r\nItems:\r\n  " +
                                      string.Join("\r\n  ", te.Items);
        };
        splitTop.Panel1.Controls.Add(_gridTables);
        splitTop.Panel1.Controls.Add(hdrTbl);
        _gridTables.BringToFront();

        var hdrLock = new Ui.PaneHeader { Title = "FLASH-LOCK DETECTOR (FPT ERROR 280 / 368 REMEDIATION)", Accent = Ui.Warning, Dock = DockStyle.Top };
        Ui.DarkGrid(_gridLocks);
        _gridLocks.Dock = DockStyle.Fill;
        _gridLocks.Columns.Add(Ui.GridCol("Lock Type", 138));
        _gridLocks.Columns.Add(Ui.GridCol("Question", 160));
        _gridLocks.Columns.Add(Ui.GridCol("Default", 76));
        _gridLocks.Columns.Add(Ui.GridCol("setup_var_cv Command", 200, fill: true));
        splitTop.Panel2.Controls.Add(_gridLocks);
        splitTop.Panel2.Controls.Add(hdrLock);
        _gridLocks.BringToFront();

        splitV.Panel1.Controls.Add(splitTop);

        var hdrOut = new Ui.PaneHeader { Title = "TOOLKIT OUTPUT / TWO-ROM DIFF REPORT", Accent = Ui.NodeGreen, Dock = DockStyle.Top };
        _txtToolkitOut.Multiline = true;
        _txtToolkitOut.ReadOnly = true;
        _txtToolkitOut.ScrollBars = ScrollBars.Both;
        _txtToolkitOut.WordWrap = false;
        _txtToolkitOut.BackColor = Ui.Input;
        _txtToolkitOut.ForeColor = Ui.NodeText;
        _txtToolkitOut.BorderStyle = BorderStyle.None;
        _txtToolkitOut.Font = Ui.MonoSmall;
        _txtToolkitOut.Dock = DockStyle.Fill;
        splitV.Panel2.Controls.Add(_txtToolkitOut);
        splitV.Panel2.Controls.Add(hdrOut);
        _txtToolkitOut.BringToFront();

        splitTop.HandleCreated += (_, _) => { if (splitTop.Width > 300) splitTop.SplitterDistance = (int)(splitTop.Width * 0.54); };
        splitV.HandleCreated += (_, _) => { if (splitV.Height > 250) splitV.SplitterDistance = (int)(splitV.Height * 0.56); };

        page.Controls.Add(splitV);
        page.Controls.Add(bar);
        splitV.BringToFront();
        return page;
    }

    // ================= Mod Recipes Actions =================

    private static string FormatCategoryName(ModRecipeCategory category) => category switch
    {
        ModRecipeCategory.Unlock => "Unlock",
        ModRecipeCategory.Performance => "Performance",
        ModRecipeCategory.HardwareSupport => "Hardware Support",
        ModRecipeCategory.LicensingAcpi => "Licensing & ACPI",
        ModRecipeCategory.Security => "Security",
        ModRecipeCategory.LegacyPatch => "Legacy Patch",
        ModRecipeCategory.Custom => "Custom",
        _ => category.ToString(),
    };

    /// <summary>Multi-term AND search over recipe name / id / description / category.</summary>
    private static bool MatchesSearch(IModRecipe recipe, string query)
    {
        if (string.IsNullOrEmpty(query)) return true;
        foreach (string term in query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            bool hit = recipe.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                       || recipe.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
                       || (recipe.Description ?? "").Contains(term, StringComparison.OrdinalIgnoreCase)
                       || recipe.Category.ToString().Contains(term, StringComparison.OrdinalIgnoreCase);
            if (!hit) return false;
        }
        return true;
    }

    private async void EvaluateAndPopulateRecipesAsync(string? preserveRecipeId = null, bool preserveOutput = false, bool forceRefresh = false)
    {
        if (_session == null)
        {
            _evaluations.Clear();
            _recipeList.ClearRows();
            _listStatusText = "0 recipes";
            SetListCount("Showing 0 of 0", "0 applicable / 0 total");
            _selectedRecipe = null;
            _lastPreview = null;
            _listEmptyMessage = "Open a BIOS image to inspect applicable Mod Recipes.";
            _recipeList.EmptyText = _listEmptyMessage;
            _bPreview.Enabled = false;
            _bApply.Enabled = false;
            _bCopyCmds.Enabled = false;
            _bCopyReport.Enabled = false;
            ResetPreviewAreas();
            SetStepsCaption("no image");
            _txtOutput.Text = _listEmptyMessage;
            _lblPreviewSummary.Text = "Open a BIOS image to inspect applicable recipes.";
            SetChipInfo(_pillCategory, UiChipKind.Neutral, "—");
            SetChipInfo(_pillRisk, UiChipKind.Neutral, "—");
            SetChipInfo(_pillStatus, UiChipKind.Neutral, "—");
            _lblName.Text = "Select a Mod Recipe";
            _lblDesc.Text = "";
            _lblDesc.Visible = false;
            _paramPanel.Visible = false;
            _dynParamPanel.Visible = false;
            ClearDynamicParamControls();
            _dynParamValues.Clear();
            _dynParamLabels.Clear();
            _warnBanner.Visible = false;
            _lblWarnings.Text = "";
            _lblDetailStatus.Text = "";
            _lblDetailStatus.Visible = false;
            RelayoutDetail();
            RecipeCountsChanged?.Invoke(0, 0);
            return;
        }

        int gen = ++_evalGen;
        var session = _session;
        _listStatusText = "Evaluating…";
        SetListCount("Evaluating recipes…", "Evaluating…");
        _lblDetailStatus.Text = "Evaluating recipes…";
        _lblDetailStatus.Visible = true;

        IReadOnlyList<RecipeEvaluation> evals;
        try
        {
            // Shared with the dashboard strip: one Preview() pass per recipe per session (cached in StudioSession).
            evals = await session.GetRecipeEvaluationsAsync(forceRefresh);
        }
        catch
        {
            if (gen == _evalGen)
            {
                _listStatusText = "evaluation failed";
                SetListCount("Evaluation failed", "evaluation failed");
            }
            return;
        }

        ApplyEvaluationsOnUiThread(gen, session, evals, preserveRecipeId, preserveOutput);
    }

    private void ApplyEvaluationsOnUiThread(
        int gen,
        StudioSession session,
        IReadOnlyList<RecipeEvaluation> evals,
        string? preserveRecipeId,
        bool preserveOutput)
    {
        if (IsDisposed || Disposing || gen != _evalGen || _session != session) return;

        if (InvokeRequired)
        {
            if (!IsHandleCreated) return;
            try
            {
                BeginInvoke(() => ApplyEvaluationsOnUiThread(gen, session, evals, preserveRecipeId, preserveOutput));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }

        if (IsDisposed || Disposing || gen != _evalGen || _session != session) return;

        _evaluations.Clear();
        _evaluations.AddRange(evals);
        _lblDetailStatus.Text = "";
        _lblDetailStatus.Visible = false;
        RenderRecipeGrid(preserveRecipeId, preserveOutput);

        if (_pendingSelectRecipeIds != null)
        {
            var pending = _pendingSelectRecipeIds;
            _pendingSelectRecipeIds = null;
            TrySelectRecipeIdsNow(pending);
        }
    }

    private void FocusFirstRecipeRow() => _recipeList.FocusSelectedRow();

    private void OnRecipeSelectionChanged() => OnRecipeSelected();

    private void RenderRecipeGrid(string? preserveRecipeId = null, bool preserveOutput = false)
    {
        if (IsDisposed || Disposing) return;
        _suppressSelectionOutput = preserveOutput;
        try
        {
            _recipeList.ClearRows();
            _recipeList.EmptyText = "";
            if (_session == null)
            {
                _listStatusText = "0 recipes";
                SetListCount("Showing 0 of 0", "0 applicable / 0 total");
                _listEmptyMessage = "Open a BIOS image to inspect applicable Mod Recipes.";
                _recipeList.EmptyText = _listEmptyMessage;
                return;
            }

            bool revealStates = _chkShowIncompatible.Checked;
            bool platformOnly = _chkPlatformOnly.Checked;
            string query = _txtSearch.Text.Trim();

            int readyCount = _evaluations.Count(e => e.IsReady);
            int totalCount = _evaluations.Count;

            // Applicability filter matrix (exact v1 semantics):
            //   revealStates OFF (default)            -> Ready only (a Ready recipe is always this platform)
            //   revealStates ON + platformOnly ON     -> everything for this platform (Ready + Not Applicable)
            //   revealStates ON + platformOnly OFF    -> every recipe incl. other platforms
            var visible = _evaluations.Where(e =>
            {
                bool stateOk = e.IsReady || (revealStates && (platformOnly ? e.FamilyMatch : true));
                return stateOk && MatchesSearch(e.Recipe, query);
            }).ToList();

            if (visible.Count == 0)
            {
                if (totalCount == 0)
                    _listEmptyMessage = "No mod recipes are registered in this build.";
                else if (query.Length > 0)
                    _listEmptyMessage = $"No recipes match '{query}'.\r\n" +
                                        (revealStates
                                            ? (platformOnly ? "Clear the search, or turn off 'This platform only' to include other platforms." : "Clear the search to see all recipes again.")
                                            : "Turn on 'Show other platforms' to search the full catalogue.");
                else
                    _listEmptyMessage = $"No mod recipes are currently applicable to this ROM ({readyCount} of {totalCount}).\r\n" +
                                        "Turn on 'Show other platforms' to inspect every recipe for this platform.";
            }
            else
            {
                _listEmptyMessage = "";
            }
            _recipeList.EmptyText = _listEmptyMessage;

            UiRecipeRow? targetRow = null;
            if (visible.Count > 0)
            {
                // Category group headers keep the evaluation order (Ready categories first);
                // recipes inside a group keep the Ready-first + name ordering from the evaluation.
                foreach (var group in visible.GroupBy(e => e.Recipe.Category))
                {
                    string catName = FormatCategoryName(group.Key);
                    int groupReady = group.Count(e => e.IsReady);
                    int listed = group.Count();
                    _recipeList.AddRow(new UiRecipeGroupHeader
                    {
                        Title = catName,
                        Counts = $"{groupReady} applicable / {listed} listed",
                        Active = groupReady > 0,
                    });

                    foreach (var ev in group)
                    {
                        string statusText;
                        UiChipKind statusKind;
                        if (ev.IsReady)
                        {
                            statusText = "Ready";
                            statusKind = UiChipKind.Success;
                        }
                        else if (ev.FamilyMatch)
                        {
                            statusText = "Not Applicable";
                            statusKind = UiChipKind.Neutral;
                        }
                        else
                        {
                            statusText = "Other Platform";
                            statusKind = UiChipKind.Neutral;
                        }

                        string riskText = "—";
                        UiChipKind riskKind = UiChipKind.Neutral;
                        if (ev.Preview != null)
                        {
                            riskText = Ui.SeverityColors(ev.Preview.RiskLevel).Label;
                            riskKind = ev.IsReady ? RiskKind(ev.Preview.RiskLevel) : UiChipKind.Neutral;
                        }

                        var row = new UiRecipeRow();
                        row.SetContent(ev.Recipe.Id, ev.Recipe.Name, riskText, riskKind, statusText, statusKind, muted: !ev.IsReady);
                        row.Tag = ev;
                        _recipeList.AddRow(row);

                        if (preserveRecipeId != null && ev.Recipe.Id.Equals(preserveRecipeId, StringComparison.OrdinalIgnoreCase))
                            targetRow = row;
                    }
                }
            }

            string visibleNote = visible.Count != totalCount ? $"  •  showing {visible.Count}" : "";
            _listStatusText = $"{readyCount} applicable / {totalCount} total{visibleNote}";
            SetListCount($"Showing {visible.Count} of {totalCount}", _listStatusText);
            RecipeCountsChanged?.Invoke(readyCount, totalCount);

            if (_recipeList.HasRows)
            {
                var pick = targetRow ?? _recipeList.FirstRecipeRow();
                if (pick != null) _recipeList.SelectRow(pick, raiseSelectionChanged: true, scrollIntoView: targetRow != null);
            }
            else
            {
                OnRecipeSelected();
            }
        }
        finally
        {
            _suppressSelectionOutput = false;
        }
    }

    private void ResetPreviewAreas()
    {
        _stepTable.Clear();
        _warnBanner.Visible = false;
        _lblWarnings.Text = "";
        _lblWarnings.MaximumSize = Size.Empty;
        SetStepsCaption("");
        SetOutputHeader("Runtime commands / guide", "");
        _lastReportText = null;
        RelayoutDetail();
    }

    private void OnRecipeSelected()
    {
        if (IsDisposed || Disposing) return;

        var ev = _recipeList.SelectedRow?.Tag as RecipeEvaluation;
        _selectedRecipe = ev?.Recipe;
        _lastPreview = ev?.Preview;
        if (_session != null && ev != null) _session.LastSelectedRecipeId = ev.Recipe.Id;

        if (ev == null || _selectedRecipe == null)
        {
            _paramPreviewTimer.Stop();
            _lblName.Text = _session == null ? "Select a Mod Recipe" : "No Matching Recipes";
            _lblDesc.Text = "";
            _lblDesc.Visible = false;
            SetChipInfo(_pillCategory, UiChipKind.Neutral, "—");
            SetChipInfo(_pillRisk, UiChipKind.Neutral, "—");
            SetChipInfo(_pillStatus, UiChipKind.Neutral, "—");
            _paramPanel.Visible = false;
            _dynParamPanel.Visible = false;
            ClearDynamicParamControls();
            _dynParamValues.Clear();
            _dynParamLabels.Clear();
            _bPreview.Enabled = false;
            _bApply.Enabled = false;
            _bCopyCmds.Enabled = false;
            _bCopyReport.Enabled = false;
            if (!_suppressSelectionOutput)
            {
                // Only clear the preview areas when the selection really went away — during a re-render after queued
                // edits the list is cleared and re-selected, and the preview/report must survive that (preserveOutput).
                ResetPreviewAreas();
                SetStepsCaption("no recipe selected");
                _txtOutput.Text = _listEmptyMessage.Length > 0
                    ? _listEmptyMessage
                    : (_session == null ? "Open a BIOS image to inspect applicable Mod Recipes." : "Select a recipe on the left to see its dry-run preview.");
                _lblPreviewSummary.Text = _session == null
                    ? "Open a BIOS image to inspect applicable recipes."
                    : "Select a recipe on the left (or clear the search / filters) to see its dry-run preview.";
            }
            RelayoutDetail();
            return;
        }

        _paramPreviewTimer.Stop();
        _lblName.Text = _selectedRecipe.Name;
        _lblDesc.Text = _selectedRecipe.Description ?? "";
        _lblDesc.Visible = _lblDesc.Text.Length > 0;
        UiTip.Set(_lblDesc, _lblDesc.Text);
        SetChipInfo(_pillCategory, UiChipKind.Accent, FormatCategoryName(_selectedRecipe.Category));
        SetChipInfo(_pillStatus, UiChipKind.Neutral, "Not evaluated");

        bool isSignOn = _selectedRecipe is BiosSignOnEditRecipe;
        _paramPanel.Visible = isSignOn;
        if (_selectedRecipe is BiosSignOnEditRecipe signOn)
        {
            _txtParamText.Text = signOn.NewText;
            _txtParamKey.Text = signOn.TargetDmiKey;
        }

        BuildDynamicParametersPanel(_selectedRecipe);

        if (!_suppressSelectionOutput)
        {
            if (ev.Preview != null)
            {
                RenderPreviewResult(_selectedRecipe, ev.Preview);
            }
            else if (!ev.FamilyMatch)
            {
                SetChipInfo(_pillRisk, UiChipKind.Neutral, "Other Platform");
                SetChipInfo(_pillStatus, UiChipKind.Neutral, "Other Platform");
                _bCopyCmds.Enabled = false;
                _bCopyReport.Enabled = false;
                ResetPreviewAreas();
                SetStepsCaption("other platform");
                SetOutputHeader("Recipe info", "");
                _lblPreviewSummary.Text = $"'{_selectedRecipe.Name}' targets a different firmware family — nothing to preview for this ROM.";
                _txtOutput.Text = $"Recipe ID: {_selectedRecipe.Id}\r\n" +
                                  $"Supported Families: {string.Join(", ", _selectedRecipe.SupportedFamilies)}\r\n" +
                                  $"Loaded Image Family: {_session?.Image.Family}\r\n\r\n" +
                                  "This recipe targets a different firmware family and cannot be applied to the loaded ROM.\r\n" +
                                  "Turn off 'This platform only' (with 'Show other platforms' on) to inspect other platforms.";
            }
            else
            {
                SetChipInfo(_pillRisk, UiChipKind.Neutral, "Run Preview to assess");
                SetChipInfo(_pillStatus, UiChipKind.Neutral, "Not applicable");
                _bCopyCmds.Enabled = false;
                _bCopyReport.Enabled = false;
                ResetPreviewAreas();
                SetStepsCaption("no steps");
                SetOutputHeader("Preview not applicable", "");
                _lblPreviewSummary.Text = $"'{_selectedRecipe.Name}' matches the platform but its dry-run preview returned Not Applicable.";
                _txtOutput.Text = $"Recipe ID: {_selectedRecipe.Id}\r\n" +
                                  $"Supported Families: {string.Join(", ", _selectedRecipe.SupportedFamilies)}\r\n\r\n" +
                                  "This recipe's dry-run preview reports that it does not apply to this ROM (missing questions / module / structure).\r\n" +
                                  "Click 'Dry-Run Preview' to see the detailed summary and warnings.";
            }
        }
        else if (ev.Preview != null)
        {
            var (_, _, lbl) = Ui.SeverityColors(ev.Preview.RiskLevel);
            SetChipInfo(_pillRisk, RiskKind(ev.Preview.RiskLevel), $"Risk: {lbl}");
            SetChipInfo(_pillStatus,
                ev.Preview.IsApplicable ? UiChipKind.Success : UiChipKind.Neutral,
                ev.Preview.IsApplicable ? "Applicable" : "Not applicable");
            _bCopyCmds.Enabled = ev.Preview.RuntimeCommands.Count > 0;
            _bCopyReport.Enabled = _lastReportText != null || !string.IsNullOrEmpty(_txtOutput.Text);
        }
        else
        {
            SetChipInfo(_pillRisk, UiChipKind.Neutral, "—");
            SetChipInfo(_pillStatus, UiChipKind.Neutral, "Not evaluated");
        }

        _bPreview.Enabled = _session != null && !_recipeBusy;
        _bApply.Enabled = CanApplySelectedRecipe();
        RelayoutDetail();
    }

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);

    private void RenderWarnings(IReadOnlyList<string> warnings)
    {
        if (warnings.Count == 0)
        {
            _warnBanner.Visible = false;
            _lblWarnings.Text = "";
            _lblWarnings.MaximumSize = Size.Empty;
            UiTip.Set(_lblWarnings, "");
            return;
        }

        int shown = Math.Min(3, warnings.Count);
        var sb = new StringBuilder();
        for (int i = 0; i < shown; i++) sb.AppendLine("⚠ " + warnings[i]);
        if (warnings.Count > shown) sb.Append($"… and {warnings.Count - shown} more warning(s) — 'Copy Report' includes all.");
        _lblWarnings.Text = sb.ToString().TrimEnd();
        _warnBanner.Visible = true;
        UiTip.Set(_lblWarnings, string.Join(Environment.NewLine, warnings));
    }

    private static string BuildPreviewReport(IModRecipe recipe, ModRecipePreview preview)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== DRY-RUN PREVIEW: {recipe.Name} ({recipe.Id}) ===");
        sb.AppendLine($"Applicable: {(preview.IsApplicable ? "YES" : "NO")}");
        sb.AppendLine($"Risk Level: {preview.RiskLevel}");
        sb.AppendLine($"Summary:    {preview.Summary}");
        sb.AppendLine();
        sb.AppendLine($"Planned Steps ({preview.PlannedSteps.Count} — all listed):");
        foreach (var step in preview.PlannedSteps) sb.AppendLine($"  • {step}");
        sb.AppendLine();
        if (preview.Warnings.Count > 0)
        {
            sb.AppendLine($"Warnings ({preview.Warnings.Count}):");
            foreach (var w in preview.Warnings) sb.AppendLine($"  ! {w}");
            sb.AppendLine();
        }
        if (preview.RuntimeCommands.Count > 0)
        {
            sb.AppendLine($"Runtime Commands / Guide ({preview.RuntimeCommands.Count}):");
            foreach (var cmd in preview.RuntimeCommands)
                foreach (var line in cmd.Replace("\r\n", "\n").Split('\n'))
                    sb.AppendLine($"  {line}");
        }
        return sb.ToString();
    }

    private void RenderPreviewResult(IModRecipe recipe, ModRecipePreview preview)
    {
        if (IsDisposed || Disposing) return;
        var (_, _, lbl) = Ui.SeverityColors(preview.RiskLevel);
        SetChipInfo(_pillRisk, RiskKind(preview.RiskLevel), $"Risk: {lbl}");
        SetChipInfo(_pillStatus,
            preview.IsApplicable ? UiChipKind.Success : UiChipKind.Neutral,
            preview.IsApplicable ? "Applicable" : "Not applicable");

        // ---- Planned steps: every step, wrapped, NO row cap (the 25-row truncation stays gone) ----
        _stepTable.SetSteps(preview.PlannedSteps, preview.IsApplicable
            ? "(no planned in-ROM edits — this recipe only emits runtime commands / guidance; see below)"
            : "(preview not applicable — see the summary and warnings)");
        SetStepsCaption($"{preview.PlannedSteps.Count} step(s) — all shown, no row cap");

        // ---- Warnings banner ----
        RenderWarnings(preview.Warnings);

        // ---- Summary ----
        var parts = new List<string>
        {
            preview.Summary,
            $"{preview.PlannedSteps.Count} step(s)",
            preview.RuntimeCommands.Count > 0 ? $"{preview.RuntimeCommands.Count} runtime command(s)" : "no runtime commands",
        };
        if (preview.Warnings.Count > 0) parts.Add($"{preview.Warnings.Count} warning(s)");
        _lblPreviewSummary.Text = string.Join("   •   ", parts);
        UiTip.Set(_lblPreviewSummary, string.Join(Environment.NewLine, parts));

        // ---- Runtime commands / guide block (wrapped, no horizontal scrollbar) ----
        if (preview.RuntimeCommands.Count > 0)
        {
            SetOutputHeader("Runtime commands / guide (zero-flash)", $"{preview.RuntimeCommands.Count} command(s) — 'Copy Commands' copies these");
            _txtOutput.Text = NormalizeNewlines(string.Join("\n", preview.RuntimeCommands));
            _bCopyCmds.Enabled = true;
        }
        else
        {
            SetOutputHeader("Runtime commands / guide", "none for this recipe");
            _txtOutput.Text = preview.IsApplicable
                ? "(no runtime commands for this recipe — it applies entirely in-ROM; Save ROM writes the change)\r\n\r\nSummary: " + preview.Summary
                : "Summary: " + preview.Summary;
            _bCopyCmds.Enabled = false;
        }

        _lastReportText = BuildPreviewReport(recipe, preview);
        _bCopyReport.Enabled = true;
        RelayoutDetail();
    }

    private void CopyRuntimeCommands()
    {
        if (_lastPreview == null || _lastPreview.RuntimeCommands.Count == 0) return;
        try
        {
            Clipboard.SetText(NormalizeNewlines(string.Join("\n", _lastPreview.RuntimeCommands)));
            StatusMessage?.Invoke($"Copied {_lastPreview.RuntimeCommands.Count} runtime command(s) / guide to clipboard.");
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke("Clipboard copy failed: " + ex.Message);
        }
    }

    private void CopyReportText()
    {
        if (string.IsNullOrEmpty(_lastReportText)) return;
        try
        {
            string text = _lastReportText!;
            Clipboard.SetText(text);
            StatusMessage?.Invoke($"Copied report ({text.Length:N0} chars) to clipboard.");
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke("Clipboard copy failed: " + ex.Message);
        }
    }

    private bool CanApplySelectedRecipe() =>
        !_recipeBusy
        && _session != null
        && _selectedRecipe != null
        && _lastPreview?.IsApplicable == true
        && _selectedRecipe.SupportedFamilies.Contains(_session.Image.Family);

    private static void UpdateParameterLabel(Label lbl, ModRecipeParameter p, string current)
    {
        bool modified = !string.Equals(current ?? "", p.DefaultValue ?? "", StringComparison.OrdinalIgnoreCase);
        lbl.Text = $"{(string.IsNullOrEmpty(p.Label) ? p.Key : p.Label)}{(modified ? " *" : "")}:";
        lbl.ForeColor = modified ? Ui.Accent2 : Ui.Muted;
    }

    private void ClearDynamicParamControls()
    {
        // Controls.Clear() only detaches; dispose the old editors/wrappers so their native handles are freed.
        var old = _dynParamPanel.Controls.Cast<Control>().ToList();
        _dynParamPanel.Controls.Clear();
        foreach (var c in old)
        {
            try { c.Dispose(); }
            catch { /* teardown */ }
        }
    }

    private void BuildDynamicParametersPanel(IModRecipe recipe)
    {
        _dynParamPanel.SuspendLayout();
        try
        {
            ClearDynamicParamControls();
            _dynParamValues.Clear();
            _dynParamLabels.Clear();

            if (recipe is not IParameterizedModRecipe paramRecipe || paramRecipe.Parameters.Count == 0)
            {
                _dynParamPanel.Visible = false;
                return;
            }

            if (!_paramMemory.TryGetValue(recipe.Id, out var remembered))
            {
                remembered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _paramMemory[recipe.Id] = remembered;
            }

            foreach (var p in paramRecipe.Parameters)
            {
                string initial = remembered.TryGetValue(p.Key, out string? stored) ? stored : p.DefaultValue;
                if (p.AllowedValues is { Count: > 0 } && !p.AllowedValues.Contains(initial, StringComparer.OrdinalIgnoreCase))
                    initial = p.DefaultValue;
                _dynParamValues[p.Key] = initial;

                var cell = new FlowLayoutPanel
                {
                    AutoSize = true,
                    WrapContents = false,
                    BackColor = Ui.Card,
                    Margin = new Padding(0, 2, 14, 4),
                };

                string key = p.Key;
                var lbl = new Label
                {
                    Text = (string.IsNullOrEmpty(p.Label) ? p.Key : p.Label) + ":",
                    AutoSize = true,
                    ForeColor = Ui.Muted,
                    BackColor = Ui.Card,
                    Font = Ui.SmallFont,
                    UseMnemonic = false,
                    Margin = new Padding(0, 6, 4, 0),
                };
                if (!string.IsNullOrWhiteSpace(p.Description))
                    UiTip.Set(lbl, p.Description);
                cell.Controls.Add(lbl);
                _dynParamLabels.Add(lbl);

                void OnParamChanged()
                {
                    string value = _dynParamValues.TryGetValue(key, out string? v) ? v : p.DefaultValue;
                    remembered[key] = value;
                    UpdateParameterLabel(lbl, p, value);
                    _paramPreviewTimer.Stop();
                    _paramPreviewTimer.Start();
                }

                if (p.AllowedValues != null && p.AllowedValues.Count > 0)
                {
                    var cmb = new ComboBox();
                    Ui.DarkCombo(cmb);
                    cmb.Width = 148;
                    foreach (var v in p.AllowedValues) cmb.Items.Add(v);
                    int idx = p.AllowedValues.ToList().FindIndex(v => v.Equals(initial, StringComparison.OrdinalIgnoreCase));
                    cmb.SelectedIndex = idx >= 0 ? idx : 0;
                    cmb.AccessibleName = (string.IsNullOrEmpty(p.Label) ? p.Key : p.Label) + " parameter";
                    cmb.SelectedIndexChanged += (_, _) =>
                    {
                        _dynParamValues[key] = cmb.SelectedItem?.ToString() ?? p.DefaultValue;
                        OnParamChanged();
                    };
                    if (!string.IsNullOrWhiteSpace(p.Description))
                        UiTip.Set(cmb, p.Description);
                    cell.Controls.Add(cmb);
                }
                else
                {
                    var tb = new TextBox { Text = initial };
                    Ui.DarkText(tb);
                    tb.AccessibleName = (string.IsNullOrEmpty(p.Label) ? p.Key : p.Label) + " parameter";
                    var wrap = Ui.WrapFrame(tb);
                    wrap.Size = new Size(148, 26);
                    tb.TextChanged += (_, _) =>
                    {
                        _dynParamValues[key] = tb.Text;
                        OnParamChanged();
                    };
                    if (!string.IsNullOrWhiteSpace(p.Description))
                        UiTip.Set(tb, p.Description);
                    cell.Controls.Add(wrap);
                }

                UpdateParameterLabel(lbl, p, initial);
                _dynParamPanel.Controls.Add(cell);
            }

            var btnReset = new UiButton
            {
                Text = "Reset defaults",
                Variant = UiButtonVariant.Secondary,
                Small = true,
                AutoFit = true,
                UseMnemonic = false,
                AccessibleName = "Reset recipe parameters to defaults",
                Margin = new Padding(6, 3, 0, 4),
            };
            UiTip.Set(btnReset, "Reset every parameter of this recipe to its default value and re-run the preview.");
            btnReset.Click += (_, _) =>
            {
                remembered.Clear();
                _session?.RememberRecipeParameters(recipe.Id, null);
                BuildDynamicParametersPanel(recipe);
                if (!_recipeBusy) RunRecipePreviewAsync();
            };
            _dynParamPanel.Controls.Add(btnReset);

            _dynParamPanel.Visible = true;
        }
        finally
        {
            _dynParamPanel.ResumeLayout();
            RelayoutDetail();
        }
    }

    private IReadOnlyDictionary<string, string>? SnapshotCurrentParameters() =>
        _dynParamValues.Count > 0
            ? new Dictionary<string, string>(_dynParamValues, StringComparer.OrdinalIgnoreCase)
            : null;

    private void SyncRecipeParams()
    {
        if (_selectedRecipe is BiosSignOnEditRecipe signOn)
        {
            signOn.NewText = _txtParamText.Text;
            signOn.TargetDmiKey = _txtParamKey.Text.Trim();
        }
    }

    private async void RunRecipePreviewAsync()
    {
        if (_recipeBusy || _session == null || _selectedRecipe == null) return;
        SyncRecipeParams();
        var recipe = _selectedRecipe;
        var session = _session;
        int gen = _actionGen;
        var img = session.Image;
        var currentParams = SnapshotCurrentParameters();
        SetRecipeBusy(true, $"Running dry-run preview for '{recipe.Name}'…");
        _lblPreviewSummary.Text = $"Running dry-run preview for '{recipe.Name}'…";
        SetStepsCaption("preview running…");
        StatusMessage?.Invoke($"Running dry-run preview for '{recipe.Name}'…");

        try
        {
            var preview = await Task.Run(() => session.RunExclusive(() =>
                recipe is IParameterizedModRecipe pr && currentParams != null
                    ? pr.Preview(img, currentParams)
                    : recipe.Preview(img)));
            if (IsDisposed || Disposing || gen != _actionGen || !ReferenceEquals(_session, session)) return;
            session.RememberRecipeParameters(recipe.Id, currentParams);

            bool familyMatch = recipe.SupportedFamilies.Contains(img.Family);
            var updatedEval = new RecipeEvaluation(recipe, preview, familyMatch, familyMatch && preview.IsApplicable);
            int evalIdx = _evaluations.FindIndex(e => e.Recipe.Id.Equals(recipe.Id, StringComparison.OrdinalIgnoreCase));
            if (evalIdx >= 0) _evaluations[evalIdx] = updatedEval;
            session.UpdateRecipeEvaluation(updatedEval);

            var (_, _, riskLbl) = Ui.SeverityColors(preview.RiskLevel);
            var listRow = _recipeList.FindRowByRecipeId(recipe.Id);
            if (listRow != null)
            {
                string statusText = updatedEval.IsReady ? "Ready" : (familyMatch ? "Not Applicable" : "Other Platform");
                UiChipKind statusKind = updatedEval.IsReady ? UiChipKind.Success : UiChipKind.Neutral;
                UiChipKind riskKind = updatedEval.IsReady ? RiskKind(preview.RiskLevel) : UiChipKind.Neutral;
                listRow.Tag = updatedEval;
                listRow.SetContent(recipe.Id, recipe.Name, riskLbl, riskKind, statusText, statusKind, muted: !updatedEval.IsReady);
                _recipeList.Relayout();
            }

            // Only touch the detail pane when this recipe is still the selected one.
            if (!ReferenceEquals(_selectedRecipe, recipe)) return;
            _lastPreview = preview;
            RenderPreviewResult(recipe, preview);
            _lblDetailStatus.Text = $"Preview complete — risk {riskLbl}, {preview.PlannedSteps.Count} step(s)" + (preview.IsApplicable ? "" : " — NOT applicable");
            _lblDetailStatus.Visible = true;
            StatusMessage?.Invoke($"Preview complete for '{recipe.Name}': {preview.Summary}");
        }
        catch (Exception ex)
        {
            if (IsDisposed || Disposing || gen != _actionGen || !ReferenceEquals(_session, session)) return;
            if (!ReferenceEquals(_selectedRecipe, recipe)) return;
            _lastPreview = null;
            _bCopyCmds.Enabled = false;
            _bCopyReport.Enabled = false;
            _lblDetailStatus.Text = "Preview failed";
            _lblDetailStatus.Visible = true;
            ResetPreviewAreas();
            SetStepsCaption("preview failed");
            SetOutputHeader("Preview failed", "");
            _lblPreviewSummary.Text = $"Preview failed for '{recipe.Name}'.";
            _txtOutput.Text = $"Preview failed:\r\n{ex.Message}";
            RelayoutDetail();
            StatusMessage?.Invoke($"Recipe preview failed: {ex.Message}");
        }
        finally
        {
            // QC F4: a stale preview task (from a session that has since been rebound) must not clear the new
            // session's busy flag — Bind already reset it.
            if (!IsDisposed && !Disposing && gen == _actionGen && ReferenceEquals(_session, session))
                SetRecipeBusy(false);
        }
    }

    /// <summary>Undoes the Setup pending edits a <see cref="IModRecipe.BuildPlan"/> call staged (used on cancel / failure).</summary>
    private static void RollbackSetupEdits(IFirmwareImage img, int setupEditsBefore)
    {
        var setup = img.Setup;
        if (setup == null) return;
        int added = setup.PendingEdits.Count - setupEditsBefore;
        for (int i = 0; i < added; i++)
            if (!setup.UndoLastEdit()) break;
    }

    private static string BuildWriteReportBlock(BuildResult build)
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("=== WRITE REPORT — DRY BUILD (nothing written to disk) ===");
        if (!build.Success)
        {
            sb.AppendLine($"Rebuild FAILED: {build.Error}");
            return sb.ToString();
        }
        sb.AppendLine($"Rebuild:  {build.Summary}");
        sb.AppendLine($"Size:     {build.OutputBytes.Length:N0} B   |   size preserved: {(build.SizePreserved ? "yes" : "no")}   |   zero-shift gap mode: {(build.ZeroShiftGapMode ? "yes" : "no")}");
        foreach (var chk in build.Verification.Checks)
            sb.AppendLine($"  [{(chk.Passed ? "OK" : "FAIL")}] {chk.Name}: {chk.Detail}");
        foreach (var w in build.Warnings.Concat(build.Verification.Warnings).Distinct()) sb.AppendLine("  ! " + w);
        foreach (var e in build.Verification.Errors) sb.AppendLine("  x " + e);
        sb.AppendLine($"Result: {(build.Verification.Passed ? "PASS" : "FAIL — review the rows above before saving")} ({build.Verification.Checks.Count} check(s))");
        return sb.ToString();
    }

    private void ApplyRecipeAsync()
    {
        if (_recipeBusy || _session == null || _selectedRecipe == null || !CanApplySelectedRecipe()) return;
        SyncRecipeParams();
        var recipe = _selectedRecipe;
        var session = _session;
        int gen = _actionGen;
        var img = session.Image;
        var currentParams = SnapshotCurrentParameters();
        SetRecipeBusy(true, $"Building patch plan for '{recipe.Name}'…");
        _lblPreviewSummary.Text = $"Building patch plan for '{recipe.Name}'…";
        StatusMessage?.Invoke($"Building patch plan for '{recipe.Name}'…");

        int setupEditsBefore = img.Setup?.PendingEdits.Count ?? 0;
        ModRecipePreview? freshPreview;
        ModRecipeResult res;
        try
        {
            // QC F2: Preview + BuildPlan run synchronously on the UI thread inside the session gate. They are
            // short, and staging Setup edits must stay atomic with the rollback/dialog decision below — no other
            // UI Setup edit (or dry build) can interleave between BuildPlan, the apply dialog and
            // RollbackSetupEdits, which previously could pop a user edit staged in the meantime.
            (freshPreview, res) = session.RunExclusive(() =>
            {
                ModRecipePreview? pv = recipe is IParameterizedModRecipe prp && currentParams != null
                    ? prp.Preview(img, currentParams)
                    : recipe.Preview(img);
                ModRecipeResult rs = recipe is IParameterizedModRecipe prb && currentParams != null
                    ? prb.BuildPlan(img, currentParams)
                    : recipe.BuildPlan(img);
                return (pv, rs);
            });
        }
        catch (Exception ex)
        {
            session.RunExclusive(() => RollbackSetupEdits(img, setupEditsBefore));
            if (!IsDisposed && !Disposing && gen == _actionGen && ReferenceEquals(_session, session))
            {
                _lblDetailStatus.Text = "Apply failed";
                _lblDetailStatus.Visible = true;
                SetOutputHeader("Apply failed", "");
                _txtOutput.Text = $"Apply failed:\r\n{ex.Message}";
                _lblPreviewSummary.Text = $"Apply failed for '{recipe.Name}'.";
                RelayoutDetail();
                StatusMessage?.Invoke("Recipe apply failed: " + ex.Message);
            }
            if (!IsDisposed && !Disposing) SetRecipeBusy(false);
            return;
        }

        if (IsDisposed || Disposing || gen != _actionGen || !ReferenceEquals(_session, session))
        {
            session.RunExclusive(() => RollbackSetupEdits(img, setupEditsBefore));
            if (!IsDisposed && !Disposing) SetRecipeBusy(false);
            return;
        }

        if (!res.Success)
        {
            session.RunExclusive(() => RollbackSetupEdits(img, setupEditsBefore));
            SetOutputHeader("Apply failed", "");
            _lblDetailStatus.Text = "Apply failed — nothing queued";
            _lblDetailStatus.Visible = true;
            _lblPreviewSummary.Text = $"Recipe '{recipe.Name}' did not apply — nothing was queued.";
            _txtOutput.Text = $"Recipe '{recipe.Name}' did not apply:\r\n{res.Error ?? res.Summary}";
            RelayoutDetail();
            StatusMessage?.Invoke($"Recipe failed: {res.Error ?? res.Summary}");
            SetRecipeBusy(false);
            return;
        }

        int newSetupEdits = Math.Max(0, (img.Setup?.PendingEdits.Count ?? 0) - setupEditsBefore);

        // ---- Safety pre-flight: the same protected-region guard + risk policy the Save path and CLI apply evaluate ----
        var extraWarnings = new List<string>();
        SafetyGateResult guard;
        try
        {
            guard = img is UefiFirmwareImage uefiImg
                ? UefiWriteGuard.EvaluatePlan(uefiImg, res.Plan)
                : BiosSafetyGate.Evaluate(img.RawBytes, img.Container, img.Security, BiosSafetyGate.EditsFromPlan(res.Plan));
        }
        catch (Exception ex)
        {
            guard = new SafetyGateResult();
            extraWarnings.Add($"Protected-region guard could not be evaluated ({ex.Message}) — treat the guard verdict as unknown.");
        }

        var risk = freshPreview?.RiskLevel ?? _lastPreview?.RiskLevel ?? SecuritySeverity.Info;
        RiskConfirmation confirmation;
        try
        {
            confirmation = BiosRiskPolicy.Evaluate(session.Security, risk, res.Plan, guard, session.Detection.Container.WrapperKind, isPack: false);
        }
        catch (Exception ex)
        {
            confirmation = new RiskConfirmation();
            extraWarnings.Add($"Risk policy could not be evaluated ({ex.Message}).");
        }

        string backupPath = session.FilePath + ".orig.bak";
        bool backupExists = File.Exists(backupPath);
        var request = new ApplyRecipeRequest
        {
            RecipeName = recipe.Name,
            RecipeId = recipe.Id,
            Category = FormatCategoryName(recipe.Category),
            Risk = risk,
            Summary = freshPreview?.Summary ?? res.Summary,
            Parameters = currentParams,
            PreviewSteps = freshPreview?.PlannedSteps?.ToList() ?? new List<string>(),
            SetupEdits = newSetupEdits,
            PlanOperations = res.Plan.Operations.Count,
            RuntimeCommands = res.RuntimeCommands.Count,
            Warnings = res.Warnings
                .Concat(freshPreview?.Warnings ?? Enumerable.Empty<string>())
                .Concat(extraWarnings)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Guard = guard,
            Confirmation = confirmation,
            SourcePath = session.FilePath,
            SourceLength = session.OriginalFileBytes.LongLength,
            BackupPath = backupPath,
            BackupExists = backupExists,
            WrapperKind = session.Detection.Container.WrapperKind,
        };

        bool confirmed;
        bool createBackup;
        using (var dlg = new ApplyRecipeDialog(request))
        {
            confirmed = dlg.ShowDialog(this) == DialogResult.OK;
            createBackup = dlg.CreateBackup;
        }
        if (IsDisposed || Disposing) return;
        if (gen != _actionGen || !ReferenceEquals(_session, session))
        {
            session.RunExclusive(() => RollbackSetupEdits(img, setupEditsBefore));
            if (!IsDisposed && !Disposing) SetRecipeBusy(false);
            return;
        }

        if (!confirmed)
        {
            // Cancel: drop the Setup pending edits BuildPlan staged so the session is exactly as it was.
            session.RunExclusive(() => RollbackSetupEdits(img, setupEditsBefore));
            _lblDetailStatus.Text = "Apply cancelled — nothing queued";
            _lblDetailStatus.Visible = true;
            _lblPreviewSummary.Text = $"Apply cancelled for '{recipe.Name}' — nothing was queued.";
            StatusMessage?.Invoke($"Recipe apply cancelled for '{recipe.Name}' — nothing queued.");
            SetRecipeBusy(false);
            return;
        }

        // ---- Optional pristine backup copy (default ticked in the dialog) ----
        string backupNote = "";
        if (createBackup && backupPath.Length > 0)
        {
            try
            {
                if (backupExists)
                {
                    backupNote = $"Pristine backup kept: {backupPath}";
                }
                else
                {
                    File.Copy(session.FilePath, backupPath, overwrite: false);
                    backupNote = $"Pristine backup written: {backupPath} ({new FileInfo(backupPath).Length:N0} B)";
                }
            }
            catch (Exception ex)
            {
                backupNote = $"Backup copy FAILED: {ex.Message} — make a manual SPI dump before flashing!";
            }
        }

        // Remember the exact parameter set so later forced re-evaluations (triggered by ChangesUpdated)
        // keep the parameter-aware preview instead of reverting to defaults (F12).
        session.RememberRecipeParameters(recipe.Id, currentParams);
        int queuedExtraOps = session.RecordRecipeApplication(recipe, res, newSetupEdits);
        if (freshPreview != null)
        {
            bool familyMatch = recipe.SupportedFamilies.Contains(img.Family);
            var updatedEval = new RecipeEvaluation(recipe, freshPreview, familyMatch, familyMatch && freshPreview.IsApplicable);
            int evalIdx = _evaluations.FindIndex(e => e.Recipe.Id.Equals(recipe.Id, StringComparison.OrdinalIgnoreCase));
            if (evalIdx >= 0) _evaluations[evalIdx] = updatedEval;
            session.UpdateRecipeEvaluation(updatedEval);
            _lastPreview = freshPreview;
        }

        var (_, _, riskLbl) = Ui.SeverityColors(risk);
        var sb = new StringBuilder();
        sb.AppendLine($"=== QUEUED: {recipe.Name} ({recipe.Id}) ===");
        sb.AppendLine($"Category: {FormatCategoryName(recipe.Category)}   |   Risk: {riskLbl}   |   Parameters: {ApplyRecipeDialog.FormatParameters(currentParams)}");
        sb.AppendLine($"Summary:  {res.Summary}");
        sb.AppendLine($"Setup edits recorded: {newSetupEdits}   |   Binary/module ops queued: {queuedExtraOps}   |   Plan operations: {res.Plan.Operations.Count}   |   Runtime commands: {res.RuntimeCommands.Count}");
        sb.AppendLine($"Safety gate: {guard.Verdict}" + (guard.Hits.Count > 0 ? $" ({guard.BlockedHits.Count} blocked / {guard.ConfirmHits.Count} confirm hit(s))" : " — no protected-region hits"));
        foreach (var hit in guard.Hits.OrderBy(h => h.OverlapOffset))
            sb.AppendLine("  " + hit.Describe());
        if (confirmation.Required)
            sb.AppendLine("Risk confirmation: acknowledged in the apply dialog — " + string.Join("; ", confirmation.Reasons));
        if (backupNote.Length > 0) sb.AppendLine(backupNote);
        foreach (var w in request.Warnings) sb.AppendLine("  ! " + w);
        if (res.RuntimeCommands.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Runtime Commands / Guide ({res.RuntimeCommands.Count}):");
            foreach (var c in res.RuntimeCommands)
                foreach (var line in c.Replace("\r\n", "\n").Split('\n'))
                    sb.AppendLine("  " + line);
        }
        sb.AppendLine();
        sb.AppendLine("Nothing has been written yet. Use Save ROM (Ctrl+S) to rebuild, verify and write the modified ROM.");
        string queuedText = sb.ToString();

        _txtOutput.Text = queuedText;
        _lastReportText = queuedText;
        _bCopyReport.Enabled = true;
        SetOutputHeader("Apply summary (queued)", $"{session.TotalPendingCount} pending edit(s)");
        _lblPreviewSummary.Text = $"Queued '{recipe.Name}' — {newSetupEdits} setup edit(s), {queuedExtraOps} binary op(s), {res.RuntimeCommands.Count} runtime command(s); guard {guard.Verdict}.";
        _lblDetailStatus.Text = $"Queued '{recipe.Name}' — {session.TotalPendingCount} pending edit(s)";
        _lblDetailStatus.Visible = true;
        RelayoutDetail();
        StatusMessage?.Invoke($"Queued recipe '{recipe.Name}': {res.Summary}");

        // ---- Post-apply write report: dry build (nothing is written) exercising the full rebuild + verification ----
        // Runs in the background and never blocks the UI: on a 32 MB image the rebuild + inner-FFS checksum pass
        // takes ~18 s, so the queued summary is shown immediately and the report is appended when it lands.
        SetRecipeBusy(false);
        StartDryBuildReport(session, recipe, queuedText);
    }

    private async void StartDryBuildReport(StudioSession session, IModRecipe recipe, string queuedText)
    {
        int gen = ++_dryBuildGen;
        _dryBuildRunning = true;
        _pbBusy.Visible = true;
        SetOutputCaption("Queued — dry-build write report running in the background…");
        _lblDetailStatus.Text = $"Queued '{recipe.Name}' — dry-build write report running…";
        _lblDetailStatus.Visible = true;
        StatusMessage?.Invoke($"Queued '{recipe.Name}' — running dry-build write report (nothing is written)…");

        try
        {
            var build = await Task.Run(() => session.BuildAndVerify(allowProtectedOverride: true, rewrapOuter: false));
            if (IsDisposed || Disposing || gen != _dryBuildGen) return;

            string verdict = build.Success ? (build.Verification.Passed ? "PASS" : "FAIL / warnings") : "FAILED";
            string report = queuedText + BuildWriteReportBlock(build);
            bool stillShowing = _txtOutput.Text == queuedText;
            if (stillShowing)
            {
                _txtOutput.Text = report;
                _lastReportText = report;
                _bCopyReport.Enabled = true;
                SetOutputCaption(build.Success && build.Verification.Passed
                    ? "Queued • dry-build write report: PASS"
                    : "Queued • dry-build write report: review rows");
                _lblPreviewSummary.Text = build.Success
                    ? $"Queued '{recipe.Name}'. Dry-build write report: {verdict} ({build.Verification.Checks.Count} check(s)) — nothing written yet; use Save ROM (Ctrl+S)."
                    : $"Queued '{recipe.Name}'. Dry-build write report FAILED: {build.Error}";
                _lblDetailStatus.Text = $"Queued '{recipe.Name}' — dry build {(build.Success && build.Verification.Passed ? "PASS" : "FAILED")}";
                _lblDetailStatus.Visible = true;
                RelayoutDetail();
            }
            StatusMessage?.Invoke(build.Success
                ? $"Dry-build write report for '{recipe.Name}': {verdict} — {build.Summary}"
                : $"Dry-build verification failed for '{recipe.Name}': {build.Error}");
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing && gen == _dryBuildGen)
            {
                if (_txtOutput.Text == queuedText)
                {
                    string failed = queuedText + Environment.NewLine + "=== WRITE REPORT — DRY BUILD ===" + Environment.NewLine + "Dry build failed: " + ex.Message;
                    _txtOutput.Text = failed;
                    _lastReportText = failed;
                    SetOutputCaption("Queued • dry build failed");
                    _lblPreviewSummary.Text = $"Queued '{recipe.Name}'. Dry-build write report failed: {ex.Message}. Save ROM still rebuilds and verifies before writing.";
                }
                StatusMessage?.Invoke("Dry-build write report failed: " + ex.Message);
            }
        }
        finally
        {
            if (gen == _dryBuildGen)
            {
                _dryBuildRunning = false;
                if (!IsDisposed && !Disposing) _pbBusy.Visible = _recipeBusy;
            }
        }
    }

    private void SetRecipeBusy(bool busy, string? status = null)
    {
        _recipeBusy = busy;
        _bPreview.Enabled = !busy && _selectedRecipe != null && _session != null;
        _bApply.Enabled = CanApplySelectedRecipe();
        _pbBusy.Visible = busy || _dryBuildRunning;
        if (status != null)
        {
            _lblDetailStatus.Text = status;
            _lblDetailStatus.Visible = true;
        }
        UseWaitCursor = busy;
        RelayoutDetail();
    }

    // ================= UEFIPatch Engine Actions =================

    private void PopulatePatchPacks(StudioSession? session, bool loadEditor = true)
    {
        // Capture the selected pack BEFORE Items.Clear() (QC D7: read after Clear was always null).
        string? keepPackId = (_cmbPacks.SelectedItem as PackComboItem)?.Pack.Id;
        _cmbPacks.BeginUpdate();
        try
        {
            _cmbPacks.Items.Clear();
            if (session == null)
            {
                foreach (var pack in PatchPackLibrary.All) _cmbPacks.Items.Add(new PackComboItem(pack, null));
                if (_cmbPacks.Items.Count > 0) _cmbPacks.SelectedIndex = 0;
                _lblPackReason.ForeColor = Ui.Muted;
                _lblPackReason.Text = "Open a BIOS image to assess built-in patch pack compatibility.";
                _loadedPackId = null;
                _loadedPackSnapshot = null;
                _lastPatchPreview = null;
                _lastPatchGate = null;
                _lastPatchPreviewText = null;
                _bPatchApply.Enabled = false;
                _txtPatches.Text = "# Open a BIOS image to auto-select a compatible patch pack, or open any UEFIPatch patches.txt file.";
                UpdatePackGateLabel();
                return;
            }

            var assessments = PatchPackLibrary.AssessAll(session.Image, session.Detection);
            bool showIncompat = _chkShowIncompatible.Checked;
            var visible = showIncompat
                ? assessments
                : assessments.Where(a => a.Level != PatchPackMatchLevel.Incompatible).ToList();
            foreach (var a in visible) _cmbPacks.Items.Add(new PackComboItem(a.Pack, a));

            int preferredIdx = -1;
            for (int i = 0; i < visible.Count; i++)
            {
                if (visible[i].Level is PatchPackMatchLevel.Compatible or PatchPackMatchLevel.Possible)
                {
                    preferredIdx = i;
                    break;
                }
            }

            if (!loadEditor && keepPackId != null)
            {
                int keep = -1;
                for (int i = 0; i < visible.Count; i++)
                    if (visible[i].Pack.Id.Equals(keepPackId, StringComparison.OrdinalIgnoreCase)) { keep = i; break; }
                if (keep >= 0) { _cmbPacks.SelectedIndex = keep; }
                else if (preferredIdx >= 0) { _cmbPacks.SelectedIndex = preferredIdx; }
                else if (_cmbPacks.Items.Count > 0) { _cmbPacks.SelectedIndex = 0; }
            }
            else if (preferredIdx >= 0)
            {
                _cmbPacks.SelectedIndex = preferredIdx;
                LoadPackIntoEditor(visible[preferredIdx].Pack, visible[preferredIdx]);
            }
            else if (_cmbPacks.Items.Count > 0)
            {
                _cmbPacks.SelectedIndex = 0;
                _loadedPackId = null;
                _loadedPackSnapshot = null;
                _lastPatchPreview = null;
                _lastPatchGate = null;
                _lastPatchPreviewText = null;
                _bPatchApply.Enabled = false;
                _txtPatches.Text = $"# No built-in UEFIPatch packs are compatible with '{session.Image.SourceName}' ({session.Image.Family}).\r\n" +
                                   "# Open a custom patches.txt file or paste rules below, then click 'Dry-Run Preview'.";
            }
            else
            {
                _loadedPackId = null;
                _loadedPackSnapshot = null;
                _lastPatchPreview = null;
                _lastPatchGate = null;
                _lastPatchPreviewText = null;
                _bPatchApply.Enabled = false;
                _txtPatches.Text = $"# No built-in UEFIPatch packs are compatible with '{session.Image.SourceName}' ({session.Image.Family}).\r\n" +
                                   "# Tick 'Show incompatible / other-platform recipes' to list every pack for inspection, or open a custom patches.txt.";
            }
        }
        finally
        {
            _cmbPacks.EndUpdate();
        }
        UpdateSelectedPackReason();
    }

    private void UpdateSelectedPackReason()
    {
        if (_cmbPacks.SelectedItem is PackComboItem { Assessment: { } a })
        {
            string prefix = a.Level switch
            {
                PatchPackMatchLevel.Compatible => "Compatible",
                PatchPackMatchLevel.Possible => "Possible",
                _ => "Incompatible",
            };
            _lblPackReason.ForeColor = a.Level switch
            {
                PatchPackMatchLevel.Compatible => Ui.Safe,
                PatchPackMatchLevel.Possible => Ui.Warning,
                _ => Ui.Dim,
            };
            _lblPackReason.Text = $"{prefix} ({a.Pack.Platform}): {a.Reason}";
        }
        else if (_cmbPacks.SelectedItem is PackComboItem item)
        {
            _lblPackReason.ForeColor = Ui.Muted;
            _lblPackReason.Text = $"{item.Pack.Platform} — {item.Pack.Description}";
        }
        else
        {
            _lblPackReason.ForeColor = Ui.Muted;
            _lblPackReason.Text = "";
        }
    }

    /// <summary>QC2-007: id of the built-in pack whose editor text is still unmodified, or null for custom rules.</summary>
    private string? ActivePackId()
    {
        if (_loadedPackId == null || _loadedPackSnapshot == null) return null;
        return string.Equals(_txtPatches.Text, _loadedPackSnapshot, StringComparison.Ordinal) ? _loadedPackId : null;
    }

    private void UpdatePatchApplyState()
    {
        bool hasPreview = _lastPatchPreview is { Operations.Count: > 0 };
        bool previewCurrent = hasPreview && _lastPatchPreviewText != null
            && string.Equals(_txtPatches.Text, _lastPatchPreviewText, StringComparison.Ordinal);
        bool incompatibleBlocked = _lastPatchGate?.IsIncompatible == true && !_chkForcePackOverride.Checked;
        _bPatchApply.Enabled = !_patchBusy && previewCurrent && !incompatibleBlocked;
    }

    private void UpdatePackGateLabel()
    {
        if (_lastPatchGate is { } gate && _lastPatchPreviewText != null
            && string.Equals(_txtPatches.Text, _lastPatchPreviewText, StringComparison.Ordinal))
        {
            var parts = new List<string>();
            if (gate.Pack != null)
            {
                var a = gate.Assessment;
                parts.Add($"pack '{gate.Pack.Id}' [{gate.Pack.RiskLevel}]");
                parts.Add(a == null ? "compat: not assessed" : $"compat: {a.Level.ToString().ToUpperInvariant()} — {a.Reason}");
                parts.Add(gate.ExpectedHits is int exp
                    ? (gate.ExpectedHitsMismatch
                        ? $"ExpectedHits MISMATCH: expected {exp}, got {gate.ObservedHits} (confirm on Apply = --force)"
                        : $"ExpectedHits OK: {gate.ObservedHits}/{exp}")
                    : "ExpectedHits: none declared");
            }
            else
            {
                parts.Add("custom rules (built-in pack compatibility / ExpectedHits gates not applied)");
            }
            parts.Add($"guard: {gate.Guard.Verdict} ({gate.Guard.Hits.Count} hit(s))");
            parts.Add($"risk confirm (--yes): {(gate.Confirmation.Required ? "REQUIRED" : "not required")}");
            if (_chkForcePackOverride.Checked) parts.Add("--force override ON");
            bool blocked = gate.IsIncompatible && !_chkForcePackOverride.Checked;
            bool warn = gate.IsIncompatible || gate.ExpectedHitsMismatch || gate.Guard.IsBlocked || gate.Confirmation.Required;
            _lblPackGate.ForeColor = blocked ? Ui.Critical : warn ? Ui.Warning : Ui.Safe;
            _lblPackGate.Text = "PACK GATE: " + string.Join("  |  ", parts);
            return;
        }

        if (_loadedPackId != null && _loadedPackSnapshot != null
            && !string.Equals(_txtPatches.Text, _loadedPackSnapshot, StringComparison.Ordinal))
        {
            _lblPackGate.ForeColor = Ui.Warning;
            _lblPackGate.Text = $"PACK GATE: editor text edited after loading '{_loadedPackId}' — treated as custom rules (compatibility / ExpectedHits gates do not apply, same as a CLI patches.txt).";
            return;
        }
        if (_loadedPackId != null)
        {
            _lblPackGate.ForeColor = Ui.Muted;
            _lblPackGate.Text = $"PACK GATE: '{_loadedPackId}' loaded — click Dry-Run Preview to assess compatibility, ExpectedHits, guard and risk confirmation (CLI `patch` parity).";
            return;
        }
        _lblPackGate.ForeColor = Ui.Muted;
        _lblPackGate.Text = "PACK GATE: built-in pack previews are assessed like CLI `patch <rom> <pack-id>` (compatibility, ExpectedHits, guard, risk --yes).";
    }

    private static void AppendPackGateReport(StringBuilder sb, PatchPackGateResult? gate, string? gateWarning, string? packId, bool forceOverride)
    {
        if (gateWarning != null)
        {
            sb.AppendLine("PACK GATES:");
            sb.AppendLine("  !! " + gateWarning);
            sb.AppendLine();
            return;
        }
        if (gate == null) return;

        sb.AppendLine("PACK GATES (parity with CLI `patch <rom> <pack-id>`):");
        if (gate.Pack != null)
        {
            var a = gate.Assessment;
            sb.AppendLine($"  Pack           : {gate.Pack.Id} — {gate.Pack.Name} ({gate.Pack.Platform})   [risk {gate.Pack.RiskLevel}]");
            if (a != null)
            {
                sb.AppendLine($"  Compatibility  : {a.Level.ToString().ToUpperInvariant()} — {a.Reason}");
                if (a.Level == PatchPackMatchLevel.Incompatible)
                    sb.AppendLine("                   -> apply is BLOCKED unless 'Force override (--force)' is ticked (CLI: --force).");
            }
            if (gate.ExpectedHits is int exp)
            {
                if (gate.ExpectedHitsMismatch)
                {
                    sb.AppendLine($"  ExpectedHits   : MISMATCH — expected {exp} hit(s) on its verified boards, this ROM produced {gate.ObservedHits}.");
                    sb.AppendLine("                   -> this ROM is not the build the pack was verified on; Apply asks for explicit confirmation (CLI: --force + --yes).");
                }
                else
                {
                    sb.AppendLine($"  ExpectedHits   : OK — {gate.ObservedHits} hit(s), as verified for this pack.");
                }
            }
            else
            {
                sb.AppendLine("  ExpectedHits   : (none declared — pack is not hit-fingerprinted)");
            }
        }
        else
        {
            sb.AppendLine($"  Pack           : (custom rules — built-in pack gates not applied, same as a CLI patches.txt{(packId != null ? $"; requested id '{packId}' was not found" : "")})");
        }
        foreach (var line in gate.Guard.RenderText("  ").Split('\n'))
            if (!string.IsNullOrWhiteSpace(line)) sb.AppendLine(line.TrimEnd());
        if (gate.Guard.IsBlocked)
            sb.AppendLine("                   -> the apply dialog requires the BLOCKED guard override checkbox + acknowledgement (CLI: --allow-protected-regions).");
        else if (gate.Guard.Verdict == SafetyGateVerdict.ConfirmRequired)
            sb.AppendLine("                   -> confirm-tier hits: acknowledge in the apply dialog (CLI: --yes).");
        sb.AppendLine($"  Risk policy    : {(gate.Confirmation.Required ? "confirmation REQUIRED (--yes) — the apply dialog shows the reasons + checklist" : "confirmation not required")}");
        foreach (string r in gate.Confirmation.Reasons) sb.AppendLine("      - " + r);
        sb.AppendLine($"  Override state : --force {(forceOverride ? "ON (Force override checkbox ticked)" : "OFF")}");
        sb.AppendLine();
    }

    private void LoadSelectedPatchPack()
    {
        if (_cmbPacks.SelectedItem is PackComboItem item)
        {
            LoadPackIntoEditor(item.Pack, item.Assessment);
            StatusMessage?.Invoke(item.Assessment?.Level == PatchPackMatchLevel.Incompatible
                ? $"Loaded incompatible pack '{item.Pack.Id}' for inspection ({item.Assessment.Reason})."
                : $"Loaded built-in patch pack '{item.Pack.Id}' ({item.Pack.Rules.Count} rules).");
        }
    }

    private void LoadPackIntoEditor(PatchPack pack, PatchPackAssessment? assessment)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Pack: {pack.Name} ({pack.Platform})");
        sb.AppendLine($"# PackId: {pack.Id}   Risk: {pack.RiskLevel}" + (pack.ExpectedHits is int eh ? $"   VerifiedExpectedHits: {eh}" : ""));
        sb.AppendLine($"# {pack.Description}");
        if (assessment != null)
            sb.AppendLine($"# Compatibility: {assessment.Level} — {assessment.Reason}");
        sb.AppendLine();
        sb.Append(pack.PatchesText.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        _txtPatches.Text = sb.ToString();

        // QC2-007: remember which built-in pack produced the editor text so Preview / Apply re-assess it against the
        // loaded image (compatibility, ExpectedHits, pack RiskLevel) exactly like CLI `patch <rom> <pack-id>`.
        _loadedPackId = pack.Id;
        _loadedPackSnapshot = _txtPatches.Text;
        _lastPatchPreview = null;
        _lastPatchGate = null;
        _lastPatchPreviewText = null;
        _bPatchApply.Enabled = false;
        UpdatePackGateLabel();
    }

    private void LoadPatchesFile()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Open UEFIPatch patches.txt",
            Filter = "Patch Files (*.txt)|*.txt|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        string text;
        try
        {
            text = File.ReadAllText(dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not open '" + Path.GetFileName(dlg.FileName) + "':" + Environment.NewLine + Environment.NewLine + ex.Message,
                "Open Patches Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            StatusMessage?.Invoke("Open patch file failed: " + ex.Message);
            return;
        }
        _loadedPackId = null;
        _loadedPackSnapshot = null;
        _lastPatchPreview = null;
        _lastPatchGate = null;
        _lastPatchPreviewText = null;
        _bPatchApply.Enabled = false;
        _txtPatches.Text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        UpdatePatchApplyState();
        UpdatePackGateLabel();
        StatusMessage?.Invoke($"Loaded patch file '{Path.GetFileName(dlg.FileName)}' (custom rules — built-in pack gates not applied).");
    }

    private void SavePatchesFile()
    {
        using var dlg = new SaveFileDialog
        {
            Title = "Save patches.txt",
            FileName = "patches.txt",
            Filter = "Patch Files (*.txt)|*.txt|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            File.WriteAllText(dlg.FileName, _txtPatches.Text, Encoding.UTF8);
            StatusMessage?.Invoke($"Saved patch file to {Path.GetFileName(dlg.FileName)}.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not save '" + Path.GetFileName(dlg.FileName) + "':" + Environment.NewLine + Environment.NewLine + ex.Message,
                "Save Patches Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            StatusMessage?.Invoke("Save patch file failed: " + ex.Message);
        }
    }

    private async void RunPatchPreviewAsync()
    {
        var session = _session;
        if (_patchBusy || session == null) return;
        int gen = _actionGen;
        _patchBusy = true;
        _bPatchPreview.Enabled = false;
        _bPatchApply.Enabled = false;
        _lastPatchPreview = null;
        _lastPatchGate = null;
        _lastPatchPreviewText = null;
        string text = _txtPatches.Text;
        string? packId = ActivePackId();
        bool forceOverride = _chkForcePackOverride.Checked;
        _txtPatchReport.Text = packId != null
            ? $"Assessing built-in pack '{packId}' & scanning matching UEFI FFS sections…"
            : "Scanning matching UEFI FFS sections & Legacy modules…";

        try
        {
            // QC2-007: the preview also evaluates the built-in pack gates exactly like CLI `patch <rom> <pack-id>`
            // (PatchPackLibrary.TryGet + AssessCompatibility, ExpectedHits, protected-region guard, risk --yes).
            var (prev, gate, gateWarning) = await Task.Run(() =>
            {
                var p = session.PreviewPatchRulesText(text);
                PatchPackGateResult? g = null;
                string? warn = null;
                try { g = session.EvaluatePatchGate(packId, p, forceOverride); }
                catch (Exception ex) { warn = $"Pack gates could not be evaluated ({ex.Message}) — treat compatibility / guard verdicts as unknown."; }
                return (p, g, warn);
            });
            if (IsDisposed || Disposing || gen != _actionGen || !ReferenceEquals(_session, session)) return;
            _lastPatchPreview = prev;
            _lastPatchGate = gate;
            _lastPatchPreviewText = text;
            _lastPatchPreviewGen = gen;
            _lastPatchPreviewSession = session;

            var s = prev.Summary;
            if (prev.ParseErrors.Count > 0)
                _pillPatchStats.SetStyleColors(Ui.Critical, Ui.CriticalBg, Ui.Critical, $"Parse Errors ({prev.ParseErrors.Count})");
            else if (gate?.IsIncompatible == true)
                _pillPatchStats.SetStyleColors(Ui.Critical, Ui.CriticalBg, Ui.Critical, $"Incompatible · {s.CompactStats} Hits");
            else if (gate != null && (gate.ExpectedHitsMismatch || gate.Guard.IsBlocked || gate.Confirmation.Required))
                _pillPatchStats.SetStyleColors(Ui.Warning, Ui.WarningBg, Ui.Warning, $"{s.CompactStats} Hits · gate review");
            else if (s.TotalHits > 0)
                _pillPatchStats.SetStyleColors(Ui.Safe, Ui.SafeBg, Ui.Safe, $"{s.CompactStats} Hits");
            else
                _pillPatchStats.SetStyleColors(Ui.Warning, Ui.WarningBg, Ui.Warning, $"{s.CompactStats} No Hits");

            var sb = new StringBuilder();
            sb.AppendLine($"=== UEFIPATCH DRY-RUN REPORT  {s.CompactStats} ===");
            sb.AppendLine($"Rules Parsed: {s.TotalRules}  |  Matched: {s.MatchedRules}  |  Unmatched: {s.UnmatchedRules}  |  Total Byte Hits: {s.TotalHits}");
            sb.AppendLine();

            AppendPackGateReport(sb, gate, gateWarning, packId, forceOverride);

            if (prev.ParseErrors.Count > 0)
            {
                sb.AppendLine("PARSE ERRORS:");
                foreach (var e in prev.ParseErrors) sb.AppendLine("  ! " + e);
                sb.AppendLine();
            }

            if (prev.DuplicateTargetAlerts.Count > 0)
            {
                sb.AppendLine("DUPLICATE-COPY ALERTS (e.g., OCMR_PEI x2):");
                foreach (var d in prev.DuplicateTargetAlerts) sb.AppendLine("  * " + d);
                sb.AppendLine();
            }

            if (s.Hits.Count > 0)
            {
                sb.AppendLine($"MATCHED HITS ({s.Hits.Count}):");
                foreach (var h in s.Hits)
                {
                    string origHex = Convert.ToHexString(h.OriginalBytes);
                    string newHex = Convert.ToHexString(h.PatchedBytes);
                    sb.AppendLine($"  Line {h.Rule.LineNumber}: {h.TargetDescription} @ +0x{h.Offset:X}");
                    if (!string.IsNullOrWhiteSpace(h.Rule.Comment))
                        sb.AppendLine($"      # {h.Rule.Comment}");
                    sb.AppendLine($"      - {origHex}");
                    sb.AppendLine($"      + {newHex}");
                }
            }
            else
            {
                sb.AppendLine("No rules matched the currently loaded firmware image.");
            }

            _txtPatchReport.Text = sb.ToString();
            UpdatePatchApplyState();
            UpdatePackGateLabel();
            StatusMessage?.Invoke(packId != null && gate != null
                ? $"UEFIPatch preview '{packId}' {s.CompactStats}: {s.TotalHits} hit(s); compatibility {gate.Assessment?.Level.ToString() ?? "unknown"}" +
                  $"{(gate.ExpectedHits is int exp ? (gate.ExpectedHitsMismatch ? $" (ExpectedHits MISMATCH: expected {exp}, got {gate.ObservedHits})" : $" (ExpectedHits OK {gate.ObservedHits}/{exp})") : "")}" +
                  $"; guard {gate.Guard.Verdict}; risk confirmation {(gate.Confirmation.Required ? "REQUIRED" : "not required")}."
                : $"UEFIPatch preview {s.CompactStats}: {s.TotalHits} hit(s) across {prev.Operations.Count} queued operation(s).");
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing && gen == _actionGen && ReferenceEquals(_session, session))
            {
                _txtPatchReport.Text = "Dry-run failed:\r\n" + ex.Message;
                StatusMessage?.Invoke("UEFIPatch preview failed: " + ex.Message);
                UpdatePackGateLabel();
            }
        }
        finally
        {
            if (!IsDisposed && !Disposing && gen == _actionGen && ReferenceEquals(_session, session))
            {
                _patchBusy = false;
                _bPatchPreview.Enabled = true;
                UpdatePatchApplyState();
            }
        }
    }

    private void ApplyPatchPreview()
    {
        var session = _session;
        if (session == null || _patchBusy || _lastPatchPreview == null || _lastPatchPreview.Operations.Count == 0) return;
        int gen = _actionGen;
        if (_lastPatchPreviewGen != gen || !ReferenceEquals(_lastPatchPreviewSession, session))
        {
            MessageBox.Show(this,
                "The loaded ROM changed after the dry-run preview. Click 'Dry-Run Preview' again before applying.",
                "UEFIPatch", MessageBoxButtons.OK, MessageBoxIcon.Information);
            _lastPatchPreview = null;
            _lastPatchGate = null;
            _lastPatchPreviewText = null;
            UpdatePatchApplyState();
            UpdatePackGateLabel();
            return;
        }
        var prev = _lastPatchPreview;

        // The previewed operation set is only valid for the exact rules text it was produced from.
        if (_lastPatchPreviewText == null || !string.Equals(_txtPatches.Text, _lastPatchPreviewText, StringComparison.Ordinal))
        {
            MessageBox.Show(this,
                "The patch rules changed after the dry-run preview. Click 'Dry-Run Preview' again before applying.",
                "UEFIPatch", MessageBoxButtons.OK, MessageBoxIcon.Information);
            UpdatePatchApplyState();
            return;
        }

        string? packId = ActivePackId();
        bool force = _chkForcePackOverride.Checked;
        var gateWarnings = new List<string>();

        // QC2-007: re-evaluate the gates at apply time (fresh compatibility assessment, ExpectedHits, guard, risk --yes).
        PatchPackGateResult gate;
        try
        {
            gate = session.EvaluatePatchGate(packId, prev, force);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "Safety pre-flight failed — refusing to apply:" + Environment.NewLine + ex.Message,
                "UEFIPatch", MessageBoxButtons.OK, MessageBoxIcon.Error);
            StatusMessage?.Invoke("UEFIPatch apply refused: safety pre-flight failed — " + ex.Message);
            return;
        }

        // Compatibility gate — INCOMPATIBLE is refused unless the explicit 'Force override (--force)' checkbox is ticked.
        if (gate.Pack != null && gate.Assessment != null && gate.Assessment.Level == PatchPackMatchLevel.Incompatible)
        {
            string incompatMsg = $"Built-in pack '{gate.Pack.Id}' is INCOMPATIBLE with this image — {gate.Assessment.Reason}";
            if (!force)
            {
                MessageBox.Show(this,
                    "Refusing to apply: " + incompatMsg + Environment.NewLine + Environment.NewLine +
                    "Use a pack that matches this platform, a custom patches file, or tick 'Force override (--force)' to apply anyway.",
                    "UEFIPatch — incompatible pack", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                StatusMessage?.Invoke("UEFIPatch apply refused: " + incompatMsg);
                return;
            }
            gateWarnings.Add("--force override: applying INCOMPATIBLE pack '" + gate.Pack.Id + "': " + gate.Assessment.Reason);
        }

        // ExpectedHits fingerprint gate — hard block unless the user explicitly confirms (CLI: --force + --yes).
        if (gate.Pack != null && gate.ExpectedHits is int expHits && gate.ExpectedHitsMismatch)
        {
            string mismatchMsg = $"pack '{gate.Pack.Id}' expects {expHits} hit(s) on its verified boards but this ROM produced {gate.ObservedHits} — this ROM is not the build the pack was verified on.";
            var answer = MessageBox.Show(this,
                "EXPECTED-HITS MISMATCH" + Environment.NewLine + Environment.NewLine + mismatchMsg + Environment.NewLine + Environment.NewLine +
                "Choose Yes to override (--force) and continue at your own risk, or No to cancel and use a pack verified for this BIOS build.",
                "UEFIPatch — expected-hits mismatch", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes)
            {
                StatusMessage?.Invoke("UEFIPatch apply cancelled — ExpectedHits mismatch not overridden.");
                return;
            }
            force = true;
            gateWarnings.Add("--force (confirmed): " + mismatchMsg);
        }

        var guard = gate.Guard;
        var confirmation = gate.Confirmation;
        var risk = gate.Pack?.RiskLevel ?? SecuritySeverity.Info;
        string backupPath = session.FilePath + ".orig.bak";
        bool backupExists = File.Exists(backupPath);
        string kindLabel = gate.Pack != null ? "UEFIPatch Pack" : "UEFIPatch Rules";
        string displayName = gate.Pack != null ? $"{gate.Pack.Name} ({gate.Pack.Id})" : "Custom UEFIPatch rules (patches.txt)";

        var hitSteps = prev.Summary.Hits.Select(h =>
            $"[L{h.Rule.LineNumber}] {h.TargetDescription} @ +0x{h.Offset:X}: {Convert.ToHexString(h.OriginalBytes)} -> {Convert.ToHexString(h.PatchedBytes)}").ToList();

        var request = new ApplyRecipeRequest
        {
            RecipeName = displayName,
            RecipeId = gate.Pack?.Id ?? "custom-patches",
            KindLabel = kindLabel,
            Category = kindLabel,
            Risk = risk,
            Summary = $"UEFIPatch {prev.Summary.CompactStats}: {prev.Summary.TotalHits} hit(s), {prev.Summary.MatchedRules}/{prev.Summary.TotalRules} rule(s) matched" +
                      (gate.Pack != null && gate.ExpectedHits is int e ? $"; ExpectedHits {gate.ObservedHits}/{e}" : ""),
            Parameters = new Dictionary<string, string>
            {
                ["--force"] = force ? "yes" : "no",
                ["--yes"] = confirmation.Required ? "acknowledged in this dialog" : "not required",
            },
            PreviewSteps = hitSteps,
            SetupEdits = 0,
            PlanOperations = prev.Operations.Count,
            RuntimeCommands = 0,
            Warnings = gateWarnings
                .Concat(prev.Summary.Warnings)
                .Concat(prev.Summary.Errors.Select(e => "ERROR: " + e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Guard = guard,
            Confirmation = confirmation,
            SourcePath = session.FilePath,
            SourceLength = session.OriginalFileBytes.LongLength,
            BackupPath = backupPath,
            BackupExists = backupExists,
            WrapperKind = session.Detection.Container.WrapperKind,
        };

        bool confirmed;
        bool createBackup;
        bool blockedOverride;
        using (var dlg = new ApplyRecipeDialog(request))
        {
            confirmed = dlg.ShowDialog(this) == DialogResult.OK;
            createBackup = dlg.CreateBackup;
            blockedOverride = dlg.BlockedOverrideAcknowledged;
        }
        if (IsDisposed || Disposing) return;
        if (gen != _actionGen || !ReferenceEquals(_session, session))
        {
            StatusMessage?.Invoke("UEFIPatch apply cancelled — the loaded firmware image changed.");
            return;
        }
        if (!confirmed)
        {
            StatusMessage?.Invoke("UEFIPatch apply cancelled — nothing queued.");
            return;
        }

        string backupNote = "";
        if (createBackup && backupPath.Length > 0)
        {
            try
            {
                if (backupExists)
                {
                    backupNote = $"Pristine backup kept: {backupPath}";
                }
                else
                {
                    File.Copy(session.FilePath, backupPath, overwrite: false);
                    backupNote = $"Pristine backup written: {backupPath} ({new FileInfo(backupPath).Length:N0} B)";
                }
            }
            catch (Exception ex)
            {
                backupNote = $"Backup copy FAILED: {ex.Message} — make a manual SPI dump before flashing!";
            }
        }

        session.QueueOperations(prev.Operations, gate.Pack != null ? $"UEFIPatch {gate.Pack.Id}" : "UEFIPatch",
            $"UEFIPatch {prev.Summary.CompactStats} ({prev.Summary.TotalHits} byte hit(s))");

        var sb = new StringBuilder();
        sb.AppendLine($"=== QUEUED: UEFIPatch {(gate.Pack != null ? $"pack '{gate.Pack.Id}' ({gate.Pack.Name})" : "custom rules")} ===");
        sb.AppendLine($"Rules: {prev.Summary.TotalRules} parsed, {prev.Summary.MatchedRules} matched, {prev.Summary.UnmatchedRules} unmatched   |   Hits: {prev.Summary.TotalHits}   |   Queued operations: {prev.Operations.Count}");
        if (gate.Pack != null)
        {
            sb.AppendLine($"Compatibility: {(gate.Assessment != null ? $"{gate.Assessment.Level.ToString().ToUpperInvariant()} — {gate.Assessment.Reason}" : "NOT ASSESSED (pack id not resolved)")}");
            sb.AppendLine($"ExpectedHits: {(gate.ExpectedHits is int exp ? $"{exp} expected, {gate.ObservedHits} observed — {(gate.ExpectedHitsMismatch ? "MISMATCH (overridden with --force)" : "OK")}" : "(none declared)")}");
            sb.AppendLine($"Pack risk level: {gate.Pack.RiskLevel}");
        }
        else
        {
            sb.AppendLine("Compatibility: custom rules — built-in pack compatibility / ExpectedHits gates not applied.");
        }
        sb.AppendLine($"CLI-equivalent flags: --force={(force ? "yes" : "no")}   --yes={(confirmation.Required ? "acknowledged in the apply dialog" : "not required")}   --allow-protected-regions={(guard.IsBlocked ? (blockedOverride ? "override acknowledged in the apply dialog" : "NOT acknowledged") : "not needed")}");
        sb.AppendLine($"Safety gate: {guard.Verdict}" + (guard.Hits.Count > 0 ? $" ({guard.BlockedHits.Count} blocked / {guard.ConfirmHits.Count} confirm hit(s))" : " — no protected-region hits"));
        foreach (var hit in guard.Hits.OrderBy(h => h.OverlapOffset))
            sb.AppendLine("  " + hit.Describe());
        if (confirmation.Required)
            sb.AppendLine("Risk confirmation: acknowledged in the apply dialog — " + string.Join("; ", confirmation.Reasons));
        if (backupNote.Length > 0) sb.AppendLine(backupNote);
        foreach (var w in request.Warnings) sb.AppendLine("  ! " + w);
        sb.AppendLine();
        sb.AppendLine("Nothing has been written yet. Use Save ROM (Ctrl+S) to rebuild, verify and write the modified ROM.");

        _txtPatchReport.Text = sb.ToString();
        _lastPatchPreview = null;
        _lastPatchPreviewText = null;
        _bPatchApply.Enabled = false;
        UpdatePackGateLabel();
        StatusMessage?.Invoke($"Queued {prev.Operations.Count} UEFIPatch operation(s) ({prev.Summary.CompactStats}){(gate.Pack != null ? $" from pack '{gate.Pack.Id}'" : "")}. Save ROM (Ctrl+S) to rebuild.");
    }

    // ================= Table Locator & Crossflash Toolkit Actions =================

    private async void RunTableScanAsync()
    {
        var session = _session;
        if (session == null) return;
        int gen = _actionGen;
        _bScanTables.Enabled = false;
        _gridTables.Rows.Clear();
        _txtToolkitOut.Text = "Scanning raw ROM and decompressed modules for CPUID, SPI JEDEC, PCI Host Bridge DID, and IFR Voltage Clamps…";

        try
        {
            var hits = await Task.Run(() => session.ScanHardwareTables());
            if (IsDisposed || Disposing || gen != _actionGen || !ReferenceEquals(_session, session)) return;
            foreach (var h in hits)
            {
                int r = _gridTables.Rows.Add(h.Kind.ToString(), h.SourceModule, $"+0x{h.Offset:X}", h.Details);
                _gridTables.Rows[r].Tag = h;
                if (h.Kind == LocatedTableKind.CpuIdTable) _gridTables.Rows[r].Cells[0].Style.ForeColor = Ui.Accent2;
                else if (h.Kind == LocatedTableKind.SpiFlashJedecTable) _gridTables.Rows[r].Cells[0].Style.ForeColor = Ui.Safe;
                else if (h.Kind == LocatedTableKind.VoltageCeilingClamp) _gridTables.Rows[r].Cells[0].Style.ForeColor = Ui.Critical;
            }
            _txtToolkitOut.Text = $"Table Locator complete: found {hits.Count} structured table(s) (click any row for detailed items).";
            StatusMessage?.Invoke($"Table Locator found {hits.Count} structured table(s).");
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing && gen == _actionGen && ReferenceEquals(_session, session))
            {
                _txtToolkitOut.Text = "Table scan failed:\r\n" + ex.Message;
                StatusMessage?.Invoke("Table scan failed: " + ex.Message);
            }
        }
        finally
        {
            if (!IsDisposed && !Disposing && gen == _actionGen && ReferenceEquals(_session, session))
                _bScanTables.Enabled = true;
        }
    }

    private void RunFlashLockScan()
    {
        if (_session == null) return;
        _gridLocks.Rows.Clear();
        _detectedLocks = _session.DetectFlashLocks();
        foreach (var l in _detectedLocks)
        {
            int r = _gridLocks.Rows.Add(l.LockKind, l.Question.Name, l.CurrentDefault, l.SetupVarCommand);
            _gridLocks.Rows[r].Cells[0].Style.ForeColor = Ui.Warning;
        }
        _bCopyLocks.Enabled = _detectedLocks.Count > 0;

        var sb = new StringBuilder();
        sb.AppendLine($"=== FLASH-LOCK AUTO-DETECTOR ({_detectedLocks.Count} lock question(s)) ===");
        foreach (var l in _detectedLocks)
        {
            sb.AppendLine($"• [{l.LockKind}] {l.Question.Name} (Default: {l.CurrentDefault})");
            sb.AppendLine($"    setup_var:      {l.SetupVarCommand}");
            if (!string.IsNullOrEmpty(l.AmiSetupWriterCommand))
                sb.AppendLine($"    AMISetupWriter: {l.AmiSetupWriterCommand}");
            if (!string.IsNullOrEmpty(l.RuEfiHint))
                sb.AppendLine($"    RU.efi:         {l.RuEfiHint}");
        }
        if (_detectedLocks.Count == 0)
            sb.AppendLine("No BIOS Lock / FPRR / SMI Lock setup questions found in this image.");
        _txtToolkitOut.Text = sb.ToString();
        StatusMessage?.Invoke($"Detected {_detectedLocks.Count} flash-lock Setup question(s).");
    }

    private void CopyFlashLockCommands()
    {
        if (_detectedLocks.Count == 0) return;
        var lines = _detectedLocks.SelectMany(l => new[]
        {
            $"# {l.Question.Name} ({l.LockKind})",
            l.SetupVarCommand,
            string.IsNullOrEmpty(l.AmiSetupWriterCommand) ? null : $"# {l.AmiSetupWriterCommand}",
        }).Where(x => !string.IsNullOrEmpty(x));
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, lines));
            StatusMessage?.Invoke($"Copied unlock commands for {_detectedLocks.Count} flash-lock variable(s) to clipboard.");
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke("Clipboard copy failed: " + ex.Message);
        }
    }

    private async void CompareWithRomAsync()
    {
        var session = _session;
        if (session == null) return;
        using var dlg = new OpenFileDialog
        {
            Title = "Select Second BIOS / UEFI ROM to Compare (Crossflash / Mod Diff)",
            Filter = "All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        int gen = _actionGen;
        _bDiffRom.Enabled = false;
        _txtToolkitOut.Text = $"Comparing '{session.FileName}' against '{Path.GetFileName(dlg.FileName)}'…";
        string otherPath = dlg.FileName;

        try
        {
            string report = await Task.Run(() => session.CompareWithOtherRom(otherPath));
            if (IsDisposed || Disposing || gen != _actionGen || !ReferenceEquals(_session, session)) return;
            _txtToolkitOut.Text = report;
            StatusMessage?.Invoke($"Comparison complete: {session.FileName} vs {Path.GetFileName(otherPath)}.");
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing && gen == _actionGen && ReferenceEquals(_session, session))
                _txtToolkitOut.Text = "Comparison failed:\r\n" + ex.Message;
        }
        finally
        {
            if (!IsDisposed && !Disposing && gen == _actionGen && ReferenceEquals(_session, session))
                _bDiffRom.Enabled = true;
        }
    }

    private void ExportMirrored4Mb()
    {
        if (_session == null) return;
        try
        {
            byte[] mirrored = _session.BuildMirrored4MbRom();
            using var dlg = new SaveFileDialog
            {
                Title = "Export 4 MB Mirrored SPI ROM (2 MB x2)",
                FileName = Path.GetFileNameWithoutExtension(_session.FileName) + "_4MB_mirrored.ROM",
                Filter = "BIOS ROM (*.ROM;*.BIN)|*.ROM;*.BIN|All files (*.*)|*.*",
                InitialDirectory = DialogDir.Pick(),
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            File.WriteAllBytes(dlg.FileName, mirrored);
            StatusMessage?.Invoke($"Exported 4 MB mirrored SPI ROM ({mirrored.Length:N0} B) to {Path.GetFileName(dlg.FileName)}.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "4 MB SPI Mirror Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
