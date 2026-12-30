using System.Globalization;
using System.Text;
using BiosStudio.App.Controls;
using BiosStudio.App.Session;
using BiosStudio.App.Theme;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.App.Views;

/// <summary>
/// Tab 2: Universal Setup &amp; Menu Editor (UEFI HII/IFR + Legacy AMIBIOS8/Award/Phoenix Setup).
/// v2 layout (design brief §4.3): page header, left card with search + form tree and a question list,
/// right detail card (title, state chips, metadata rows, wrapped help, editor rows, staged-changes hint)
/// and a pending-edits card. All selection/editing logic is the v1 logic.
/// </summary>
public sealed class SetupEditorView : UserControl
{
    private StudioSession? _session;
    private SetupForm? _currentForm;
    private SetupQuestion? _currentQuestion;

    // Navigation history (Back / Forward)
    private readonly List<SetupForm> _history = new();
    private int _historyIdx = -1;
    private bool _suppressHistory;

    // Page chrome
    private readonly UiPageHeader _pageHeader = new();
    private readonly UiCard _cardForms = new();
    private readonly UiCard _cardQuestions = new();
    private readonly UiCard _cardDetail = new();
    private readonly UiCard _cardPending = new();

    // Left: search, navigation + filter, forms tree, question list
    private readonly UiSearchBox _search = new();
    private readonly UiButton _bBack = new();
    private readonly UiButton _bFwd = new();
    private readonly ComboBox _cmbFilter = new();
    private readonly TreeView _treeForms = new();
    private readonly Label _lblCounts = new();
    private readonly DataGridView _gridQuestions = new();
    private readonly UiChip _chipQuestionCount = new() { Kind = UiChipKind.Neutral };

    // Right: detail card
    private readonly UiScrollPanel _detailScroll = new();
    private readonly TableLayoutPanel _detailBody = new();
    private readonly Label _lblQTitle = new();
    private readonly FlowLayoutPanel _chipsFlow = new();
    private readonly UiMetaTable _metaTable = new(112);
    private readonly TextBox _txtHelpAndWhy = new();
    private readonly TableLayoutPanel _editTable = new();
    private readonly Label _lblStagedHint = new();

    private readonly ComboBox _cmbAccess = new();
    private readonly UiButton _bSetAccess = new();
    private readonly UiButton _bToggleVis = new();

    private readonly ComboBox _cmbOptChoice = new();
    private readonly TextBox _txtOptNum = new();
    private readonly CheckBox _chkOptBool = new();
    private readonly UiButton _bSetOpt = new();

    private readonly ComboBox _cmbFailChoice = new();
    private readonly TextBox _txtFailNum = new();
    private readonly CheckBox _chkFailBool = new();
    private readonly UiButton _bSetFail = new();

    private readonly TextBox _txtRename = new();
    private readonly UiButton _bRename = new();
    private readonly UiButton _bCopySetupVar = new();
    private readonly UiButton _bCopyRuEfi = new();

    // Right: pending edits card
    private readonly DataGridView _gridPending = new();
    private readonly UiChip _chipPendingEdits = new() { Kind = UiChipKind.Neutral };

    public event Action<string>? StatusMessage;

    public SetupEditorView()
    {
        BackColor = Ui.Bg;
        Dock = DockStyle.Fill;
        BuildUi();
    }

    public void Bind(StudioSession? session)
    {
        _session = session;
        _currentForm = null;
        _currentQuestion = null;
        _history.Clear();
        _historyIdx = -1;
        // Filters belong to the previous ROM: reset them so a stale query/filter can't hide the new one.
        _search.Text = "";
        _cmbFilter.SelectedIndex = 0;
        PopulateFormsTree();
        RefreshPendingEdits();
    }

    public void FocusSearch()
    {
        _search.Focus();
        _search.Inner.SelectAll();
    }

    private void BuildUi()
    {
        var root = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Bg };

        _pageHeader.Title = "Setup & Menus";
        _pageHeader.Subtitle = "Inspect and edit Setup / HII questions — visibility, access, defaults, names and runtime setup_var commands.";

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

        // ---- Main split: left (tree + questions) | right (details + pending) ----
        var mainSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            BackColor = Ui.Bg,
            SplitterWidth = 8,
        };
        UiSetupUi.InitSplit(mainSplit, 340, 400, 0.43);
        mainSplit.Panel1.BackColor = Ui.Bg;
        mainSplit.Panel2.BackColor = Ui.Bg;
        mainSplit.Panel1.Padding = new Padding(0, 0, 8, 0);
        mainSplit.Panel2.Padding = new Padding(8, 0, 0, 0);

        // ================= Left column: forms tree card + questions card =================
        var leftLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Ui.Bg,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        leftLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        leftLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 56f));
        leftLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 44f));

        _cardForms.Title = "Menus & forms";
        _cardForms.Dock = DockStyle.Fill;
        _cardForms.Margin = new Padding(0, 0, 0, 12);
        _cardDetail.Title = "Question details";
        _cardDetail.Dock = DockStyle.Fill;
        _cardDetail.Margin = new Padding(0, 0, 0, 12);
        _cardPending.Title = "Pending setup edits";
        _cardPending.Dock = DockStyle.Fill;
        _cardPending.Margin = Padding.Empty;
        _cardQuestions.Title = "Questions";
        _cardQuestions.Dock = DockStyle.Fill;
        _cardQuestions.Margin = Padding.Empty;
        _cardQuestions.HeaderRight = _chipQuestionCount;
        _chipQuestionCount.Label = "0 questions";
        _chipQuestionCount.Margin = Padding.Empty;

        // ---- Left card body: search (top), nav + filter (top), tree (fill), counts (bottom) ----
        var searchHost = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = Ui.Card, Padding = new Padding(0, 0, 0, 10) };
        _search.PlaceholderText = "Search forms, questions, help text, VarStore…";
        _search.Clearable = true;
        _search.SetAccessible("Search setup forms and questions");
        UiTip.Set(_search, "Filter the form tree and question list (Ctrl+F)");
        _search.Dock = DockStyle.Fill;
        _search.TextChanged += (_, _) => ApplyFilter();
        searchHost.Controls.Add(_search);

        var navRow = new Panel { Dock = DockStyle.Top, Height = 40, BackColor = Ui.Card, Padding = new Padding(0, 0, 0, 8) };
        var navFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Ui.Card,
            Padding = Padding.Empty,
            Margin = Padding.Empty,
        };

        _bBack.Small = true;
        _bBack.Variant = UiButtonVariant.Ghost;
        _bBack.Glyph = "back";
        _bBack.Text = "";
        _bBack.AutoFit = true;
        _bBack.Enabled = false;
        _bBack.AccessibleName = "Back to previous form";
        UiTip.Set(_bBack, "Back to the previous form in history");
        _bBack.Click += (_, _) => NavigateHistory(-1);

        _bFwd.Small = true;
        _bFwd.Variant = UiButtonVariant.Ghost;
        _bFwd.Glyph = "forward";
        _bFwd.Text = "";
        _bFwd.AutoFit = true;
        _bFwd.Margin = new Padding(4, 0, 8, 0);
        _bFwd.Enabled = false;
        _bFwd.AccessibleName = "Forward to next form";
        UiTip.Set(_bFwd, "Forward to the next form in history");
        _bFwd.Click += (_, _) => NavigateHistory(1);

        Ui.DarkCombo(_cmbFilter);
        _cmbFilter.Items.AddRange(["Show All", "Hidden / Suppressed Only", "Modified Only"]);
        _cmbFilter.SelectedIndex = 0;
        _cmbFilter.Width = 190;
        _cmbFilter.Margin = new Padding(4, 3, 0, 0);
        _cmbFilter.AccessibleName = "Filter questions";
        UiTip.Set(_cmbFilter, "Filter the forms tree and question list");
        _cmbFilter.SelectedIndexChanged += (_, _) => ApplyFilter();

        navFlow.Controls.AddRange([_bBack, _bFwd, _cmbFilter]);
        navRow.Controls.Add(navFlow);

        _treeForms.Dock = DockStyle.Fill;
        Ui.DarkTree(_treeForms);
        _treeForms.BackColor = Ui.Card;
        UiSetupUi.HideTreeHorizontalScroll(_treeForms);
        _treeForms.AccessibleName = "Setup forms and menus";
        _treeForms.AfterSelect += (_, e) =>
        {
            if (e.Node?.Tag is SetupForm form)
                SelectForm(form, recordHistory: true);
        };

        var countsHost = new Panel { Dock = DockStyle.Bottom, Height = 28, BackColor = Ui.Card, Padding = new Padding(0, 8, 0, 0) };
        _lblCounts.AutoSize = false;
        _lblCounts.Dock = DockStyle.Fill;
        _lblCounts.ForeColor = Ui.Muted;
        _lblCounts.Font = Ui.SmallFont;
        _lblCounts.AutoEllipsis = true;
        _lblCounts.TextAlign = ContentAlignment.MiddleLeft;
        _lblCounts.UseMnemonic = false;
        _lblCounts.Text = "No Setup model loaded";
        countsHost.Controls.Add(_lblCounts);

        _cardForms.Content.Controls.Add(_treeForms);
        _cardForms.Content.Controls.Add(countsHost);
        _cardForms.Content.Controls.Add(navRow);
        _cardForms.Content.Controls.Add(searchHost);
        _treeForms.BringToFront();

        // ---- Questions card: themed grid filling the card ----
        Ui.DarkGrid(_gridQuestions);
        _gridQuestions.Dock = DockStyle.Fill;
        _gridQuestions.Columns.Add(Ui.GridCol("Question", 260, fill: true));
        _gridQuestions.Columns.Add(Ui.GridCol("Visibility", 118));
        _gridQuestions.Columns.Add(Ui.GridCol("Optimal", 116));
        _gridQuestions.AccessibleName = "Setup questions";
        _gridQuestions.SelectionChanged += (_, _) => OnQuestionSelected();
        _gridQuestions.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && _gridQuestions.Rows[e.RowIndex].Tag is SetupQuestion q && q.TargetFormId.HasValue)
                JumpToForm(q.TargetFormId.Value);
        };
        _cardQuestions.Content.Controls.Add(_gridQuestions);

        leftLayout.Controls.Add(_cardForms, 0, 0);
        leftLayout.Controls.Add(_cardQuestions, 0, 1);

        // ================= Right column: detail card =================
        _detailBody.AutoSize = true;
        _detailBody.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _detailBody.ColumnCount = 1;
        _detailBody.RowCount = 6;
        _detailBody.BackColor = Ui.Card;
        _detailBody.Margin = Padding.Empty;
        _detailBody.Padding = Padding.Empty;
        _detailBody.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        _detailBody.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 0 title
        _detailBody.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 1 chips
        _detailBody.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 2 metadata
        _detailBody.RowStyles.Add(new RowStyle(SizeType.Absolute, 96f)); // 3 help block
        _detailBody.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 4 editors
        _detailBody.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 5 staged hint

        _lblQTitle.Font = Ui.CardTitleFont;
        _lblQTitle.ForeColor = Ui.TextHi;
        _lblQTitle.AutoSize = true;
        _lblQTitle.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _lblQTitle.Margin = new Padding(0, 0, 0, 6);
        _lblQTitle.UseMnemonic = false;
        _lblQTitle.Text = "Select a setup question to inspect or edit.";
        _detailBody.Controls.Add(_lblQTitle, 0, 0);

        _chipsFlow.AutoSize = true;
        _chipsFlow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _chipsFlow.WrapContents = true;
        _chipsFlow.FlowDirection = FlowDirection.LeftToRight;
        _chipsFlow.BackColor = Ui.Card;
        _chipsFlow.Margin = new Padding(0, 0, 0, 8);
        _chipsFlow.Padding = Padding.Empty;
        _chipsFlow.Visible = false;
        _detailBody.Controls.Add(_chipsFlow, 0, 1);

        _metaTable.Margin = new Padding(0, 0, 0, 8);
        _detailBody.Controls.Add(_metaTable, 0, 2);

        // Help / "why suppressed" block: wrapped, scrollable, muted.
        var helpHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Ui.PanelAlt,
            Padding = new Padding(10, 6, 10, 6),
            Margin = new Padding(0, 0, 0, 10),
        };
        helpHost.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Hair);
            using var path = Ui.RoundedPath(new Rectangle(0, 0, Math.Max(1, helpHost.Width - 1), Math.Max(1, helpHost.Height - 1)), UiScale.Px(helpHost, 6));
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.DrawPath(pen, path);
        };
        _txtHelpAndWhy.Multiline = true;
        _txtHelpAndWhy.ReadOnly = true;
        _txtHelpAndWhy.ScrollBars = ScrollBars.Vertical;
        _txtHelpAndWhy.WordWrap = true;
        _txtHelpAndWhy.BorderStyle = BorderStyle.None;
        _txtHelpAndWhy.BackColor = Ui.PanelAlt;
        _txtHelpAndWhy.ForeColor = Ui.Muted;
        _txtHelpAndWhy.Font = Ui.SmallFont;
        _txtHelpAndWhy.Dock = DockStyle.Fill;
        _txtHelpAndWhy.AccessibleName = "Question help and suppression explanation";
        helpHost.Controls.Add(_txtHelpAndWhy);
        _detailBody.Controls.Add(helpHost, 0, 3);

        // Editor rows: right-aligned muted label column + wrapped editor flow column.
        _editTable.AutoSize = true;
        _editTable.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _editTable.ColumnCount = 2;
        _editTable.RowCount = 0;
        _editTable.BackColor = Ui.Card;
        _editTable.Margin = Padding.Empty;
        _editTable.Padding = Padding.Empty;
        _editTable.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _editTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 116f));
        _editTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        // Row: Visibility / suppression
        AddEditorRow("Visibility", BuildVisibilityFlow());
        // Row: Access level
        AddEditorRow("Access level", BuildAccessFlow());
        // Row: Optimal default
        AddEditorRow("Optimal default", BuildDefaultEditorFlow(_cmbOptChoice, _txtOptNum, _chkOptBool, _bSetOpt, isOptimal: true));
        // Row: Failsafe default
        AddEditorRow("Failsafe default", BuildDefaultEditorFlow(_cmbFailChoice, _txtFailNum, _chkFailBool, _bSetFail, isOptimal: false));
        // Row: Rename string (in-place)
        AddEditorRow("Rename string", BuildRenameFlow());
        // Row: Runtime commands (setup_var_cv / RU.efi)
        AddEditorRow("Runtime unlock", BuildRuntimeFlow());
        _detailBody.Controls.Add(_editTable, 0, 4);

        _lblStagedHint.AutoSize = true;
        _lblStagedHint.Font = Ui.SmallFont;
        _lblStagedHint.ForeColor = Ui.Muted;
        _lblStagedHint.Margin = new Padding(0, 6, 0, 0);
        _lblStagedHint.UseMnemonic = false;
        _lblStagedHint.Text = "No staged setup changes — edits are kept in memory until you save the ROM.";
        _detailBody.Controls.Add(_lblStagedHint, 0, 5);

        _detailScroll.Dock = DockStyle.Fill;
        _detailScroll.MaxContentWidth = 0;
        _detailScroll.SidePadding = 0;
        _detailScroll.TopPadding = 0;
        _detailScroll.BottomPadding = 0;
        _detailScroll.BackColor = Ui.Card;
        _detailScroll.Content = _detailBody;
        _cardDetail.Content.Controls.Add(_detailScroll);
        _detailBody.Resize += (_, _) => UpdateDetailWrapWidth();

        // ================= Right column: pending edits card =================
        _cardPending.HeaderRight = _chipPendingEdits;
        _chipPendingEdits.Label = "0 edits";
        _chipPendingEdits.Margin = Padding.Empty;

        Ui.DarkGrid(_gridPending);
        _gridPending.Dock = DockStyle.Fill;
        _gridPending.Columns.Add(Ui.GridCol("Property", 104));
        _gridPending.Columns.Add(Ui.GridCol("Change", 260, fill: true));
        _gridPending.AccessibleName = "Pending setup edits";

        var undoBar = new Panel { Dock = DockStyle.Bottom, Height = 44, BackColor = Ui.Card, Padding = new Padding(0, 8, 0, 0) };
        var bUndo = new UiButton { Text = "Undo last setup edit", Glyph = "undo", Variant = UiButtonVariant.Secondary, AutoFit = true };
        bUndo.AccessibleName = "Undo last setup edit";
        UiTip.Set(bUndo, "Remove the last staged setup edit");
        bUndo.Click += (_, _) =>
        {
            if (_session != null && _session.UndoLastSetupEdit())
            {
                StatusMessage?.Invoke("Undid last Setup edit.");
                PopulateQuestionsGrid();
                RefreshPendingEdits();
            }
        };
        undoBar.Controls.Add(bUndo);
        bUndo.Location = new Point(0, 8);
        undoBar.Resize += (_, _) => bUndo.Location = new Point(0, 8);

        _cardPending.Content.Controls.Add(_gridPending);
        _cardPending.Content.Controls.Add(undoBar);
        _gridPending.BringToFront();

        var rightLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Ui.Bg,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        rightLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 184f));
        rightLayout.Controls.Add(_cardDetail, 0, 0);
        rightLayout.Controls.Add(_cardPending, 0, 1);

        mainSplit.Panel1.Controls.Add(leftLayout);
        mainSplit.Panel2.Controls.Add(rightLayout);
        body.Controls.Add(mainSplit);

        root.Controls.Add(body);
        root.Controls.Add(headerHost);
        Controls.Add(root);

        UpdateDetailWrapWidth();
    }

    private void AddEditorRow(string label, Control editor)
    {
        int r = _editTable.RowCount;
        _editTable.RowCount = r + 1;
        _editTable.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _editTable.Controls.Add(UiSetupUi.FieldLabel(label), 0, r);
        _editTable.Controls.Add(editor, 1, r);
    }

    private FlowLayoutPanel BuildVisibilityFlow()
    {
        var flow = UiSetupUi.FieldFlow();
        _bToggleVis.Text = "Unhide / Toggle Suppression";
        _bToggleVis.Variant = UiButtonVariant.Primary;
        _bToggleVis.AutoFit = true;
        _bToggleVis.AccessibleName = "Unhide or toggle suppression for the selected question";
        UiTip.Set(_bToggleVis, "Toggle the active suppression (or hidden access level) of the selected question");
        _bToggleVis.Click += (_, _) => ToggleVisibilityForSelected();
        flow.Controls.Add(_bToggleVis);
        return flow;
    }

    private FlowLayoutPanel BuildAccessFlow()
    {
        var flow = UiSetupUi.FieldFlow();
        Ui.DarkCombo(_cmbAccess);
        _cmbAccess.Width = 124;
        _cmbAccess.Margin = new Padding(0, 0, 8, 0);
        _cmbAccess.AccessibleName = "Access level";
        foreach (var lv in Enum.GetValues<SetupAccessLevel>()) _cmbAccess.Items.Add(lv);
        _bSetAccess.Text = "Set";
        _bSetAccess.Variant = UiButtonVariant.Secondary;
        _bSetAccess.AutoFit = true;
        _bSetAccess.AccessibleName = "Apply access level";
        _bSetAccess.Click += (_, _) => ApplyAccessLevel();
        flow.Controls.AddRange([_cmbAccess, _bSetAccess]);
        return flow;
    }

    private FlowLayoutPanel BuildRenameFlow()
    {
        var flow = UiSetupUi.FieldFlow();
        Ui.DarkText(_txtRename);
        _txtRename.AccessibleName = "New question string";
        int h = _txtRename.PreferredHeight + 2;
        var renWrap = Ui.WrapFrame(_txtRename);
        renWrap.Size = new Size(220, h);
        renWrap.Margin = new Padding(0, Math.Max(0, (28 - h) / 2), 8, 0);
        _bRename.Text = "Rename In-Place";
        _bRename.Variant = UiButtonVariant.Secondary;
        _bRename.AutoFit = true;
        _bRename.AccessibleName = "Rename the selected question in place";
        _bRename.Click += (_, _) => ApplyRename();
        flow.Controls.AddRange([renWrap, _bRename]);
        return flow;
    }

    private FlowLayoutPanel BuildRuntimeFlow()
    {
        var flow = UiSetupUi.FieldFlow();
        _bCopySetupVar.Text = "Copy setup_var_cv";
        _bCopySetupVar.Glyph = "copy";
        _bCopySetupVar.Variant = UiButtonVariant.Secondary;
        _bCopySetupVar.AutoFit = true;
        _bCopySetupVar.Margin = new Padding(0, 0, 8, 0);
        _bCopySetupVar.AccessibleName = "Copy the setup_var_cv runtime command";
        UiTip.Set(_bCopySetupVar, "Copy the zero-flash setup_var_cv command for the selected question");
        _bCopySetupVar.Click += (_, _) => CopyRuntimeCommand(isRuEfi: false);

        _bCopyRuEfi.Text = "Copy RU.efi Hint";
        _bCopyRuEfi.Variant = UiButtonVariant.Secondary;
        _bCopyRuEfi.AutoFit = true;
        _bCopyRuEfi.AccessibleName = "Copy the RU.efi navigation hint";
        UiTip.Set(_bCopyRuEfi, "Copy step-by-step RU.efi navigation for the selected question");
        _bCopyRuEfi.Click += (_, _) => CopyRuntimeCommand(isRuEfi: true);

        flow.Controls.AddRange([_bCopySetupVar, _bCopyRuEfi]);
        return flow;
    }

    private FlowLayoutPanel BuildDefaultEditorFlow(ComboBox combo, TextBox numBox, CheckBox chk, UiButton applyBtn, bool isOptimal)
    {
        var flow = UiSetupUi.FieldFlow();
        Ui.DarkCombo(combo);
        combo.Width = 148;
        combo.Margin = new Padding(0, 0, 8, 0);
        combo.Visible = false;

        Ui.DarkText(numBox);
        numBox.Font = Ui.MonoSmall;
        numBox.AccessibleName = isOptimal ? "Optimal default value" : "Failsafe default value";
        int h = numBox.PreferredHeight + 2;
        var numWrap = Ui.WrapFrame(numBox);
        numWrap.Size = new Size(104, h);
        numWrap.Margin = new Padding(0, Math.Max(0, (28 - h) / 2), 8, 0);
        numWrap.Visible = false;
        numWrap.Tag = "numwrap";

        Ui.DarkCheck(chk);
        chk.Text = "Enabled";
        chk.Visible = false;
        chk.Margin = new Padding(2, 4, 8, 0);

        applyBtn.Text = "Set";
        applyBtn.Variant = UiButtonVariant.Secondary;
        applyBtn.AutoFit = true;
        applyBtn.AccessibleName = isOptimal ? "Set optimal default" : "Set failsafe default";
        applyBtn.Click += (_, _) => ApplyDefaultValue(isOptimal);

        flow.Controls.AddRange([combo, numWrap, chk, applyBtn]);
        return flow;
    }

    private void UpdateDetailWrapWidth()
    {
        int w = Math.Max(80, _detailBody.Width - 2);
        bool changed = false;
        if (_lblQTitle.MaximumSize.Width != w) { _lblQTitle.MaximumSize = new Size(w, 0); changed = true; }
        if (_lblStagedHint.MaximumSize.Width != w) { _lblStagedHint.MaximumSize = new Size(w, 0); changed = true; }
        if (changed) _detailScroll.PerformLayout();
    }

    private void PopulateFormsTree()
    {
        _treeForms.BeginUpdate();
        _treeForms.Nodes.Clear();
        _gridQuestions.Rows.Clear();

        var setup = _session?.Image.Setup;
        if (setup == null)
        {
            _cardForms.Subtitle = "0 forms";
            _lblCounts.Text = "No Setup table detected in this firmware image.";
            UiTip.Set(_lblCounts, _lblCounts.Text);
            _treeForms.Nodes.Add(new TreeNode("No Setup / HII / Legacy Menu tables found") { ForeColor = Ui.Dim });
            _treeForms.EndUpdate();
            UpdateInspector(null);
            return;
        }

        string q = _search.Text.Trim();
        int filterMode = _cmbFilter.SelectedIndex;
        var modifiedIds = setup.PendingEdits.Select(e => e.TargetId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var menuRoot = new TreeNode($"Top-Level Menus ({setup.MenuEntries.Count})") { ForeColor = Ui.Accent };
        var usedMenuForms = new HashSet<SetupForm>();

        foreach (var me in setup.MenuEntries)
        {
            var fm = ResolveMenuForm(me, setup.Forms, usedMenuForms);
            if (fm != null)
            {
                usedMenuForms.Add(fm);
                if (!FormMatchesFilter(fm, q, filterMode, modifiedIds)) continue;
                var n = MakeFormNode(fm, me.IsVisible ? null : "[Hidden Menu]", me.Title);
                menuRoot.Nodes.Add(n);
            }
        }
        if (menuRoot.Nodes.Count > 0) _treeForms.Nodes.Add(menuRoot);

        var moduleGroups = setup.Forms
            .GroupBy(f => string.IsNullOrWhiteSpace(f.SourceModule) ? "Setup" : f.SourceModule)
            .ToList();

        var allRoot = new TreeNode(moduleGroups.Count > 1
            ? $"All Forms ({setup.Forms.Count} across {moduleGroups.Count} modules)"
            : $"All Forms ({setup.Forms.Count})")
        { ForeColor = Ui.NodeGreen };

        if (moduleGroups.Count > 1)
        {
            foreach (var grp in moduleGroups)
            {
                var matched = grp.Where(fm => FormMatchesFilter(fm, q, filterMode, modifiedIds)).ToList();
                if (matched.Count == 0) continue;
                var grpNode = new TreeNode($"{grp.Key} ({matched.Count})") { ForeColor = Ui.NodeCyan };
                foreach (var fm in matched)
                    grpNode.Nodes.Add(MakeFormNode(fm, null));
                if (q.Length > 0 || filterMode > 0) grpNode.Expand();
                allRoot.Nodes.Add(grpNode);
            }
        }
        else
        {
            foreach (var fm in setup.Forms)
            {
                if (!FormMatchesFilter(fm, q, filterMode, modifiedIds)) continue;
                allRoot.Nodes.Add(MakeFormNode(fm, null));
            }
        }
        _treeForms.Nodes.Add(allRoot);

        menuRoot.Expand();
        allRoot.Expand();
        _treeForms.EndUpdate();

        int hiddenTotal = setup.AllQuestions.Count(x => x.Visibility != SetupVisibility.Normal || x.AccessLevel == SetupAccessLevel.Hidden);
        _cardForms.Subtitle = moduleGroups.Count > 1
            ? $"{setup.Forms.Count} forms • {moduleGroups.Count} modules"
            : $"{setup.Forms.Count} forms";
        _lblCounts.Text = $"{setup.SourceDescription}  •  {setup.Forms.Count} forms  •  {setup.AllQuestions.Count:N0} questions  •  {hiddenTotal} hidden/suppressed";
        UiTip.Set(_lblCounts, _lblCounts.Text);

        // Auto-select first matching form (navigation only — never record it as a history entry,
        // otherwise every search/filter keystroke pollutes Back/Forward).
        TreeNode? first = menuRoot.Nodes.Count > 0
            ? menuRoot.Nodes[0]
            : FindFirstFormNode(allRoot);
        if (first != null)
        {
            bool prevSuppress = _suppressHistory;
            _suppressHistory = true;
            try { _treeForms.SelectedNode = first; }
            finally { _suppressHistory = prevSuppress; }
        }
    }

    private static SetupForm? ResolveMenuForm(SetupMenuEntry me, IReadOnlyList<SetupForm> forms, HashSet<SetupForm> used)
    {
        var byId = forms.Where(f => f.FormId == me.FormId).ToList();
        if (byId.Count == 0) return null;
        if (byId.Count == 1) return byId[0];

        // Multi-FormSet BIOSes (e.g. InsydeH2O where Main/Advanced/Security/Boot/Exit all share FormId 0x0001):
        // 1) Exact title match among unused forms
        if (!string.IsNullOrWhiteSpace(me.Title))
        {
            var exactUnused = byId.FirstOrDefault(f => !used.Contains(f) && f.Title.Equals(me.Title, StringComparison.OrdinalIgnoreCase));
            if (exactUnused != null) return exactUnused;

            // 2) SourceModule contains menu title (e.g. "SetupUtility — Advanced" matching "Advanced")
            var modUnused = byId.FirstOrDefault(f => !used.Contains(f) && (f.SourceModule?.Contains(me.Title, StringComparison.OrdinalIgnoreCase) ?? false));
            if (modUnused != null) return modUnused;
        }

        // 3) Next unused form in FormSet discovery order
        var nextUnused = byId.FirstOrDefault(f => !used.Contains(f));
        return nextUnused ?? byId[0];
    }

    private static TreeNode? FindFirstFormNode(TreeNode root)
    {
        foreach (TreeNode child in root.Nodes)
        {
            if (child.Tag is SetupForm) return child;
            var nested = FindFirstFormNode(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private TreeNode MakeFormNode(SetupForm fm, string? tagNote, string? menuTitleOverride = null)
    {
        int hidden = fm.Questions.Count(x => x.Visibility != SetupVisibility.Normal || x.AccessLevel == SetupAccessLevel.Hidden);
        string title = !string.IsNullOrWhiteSpace(fm.Title)
            ? fm.Title
            : (!string.IsNullOrWhiteSpace(menuTitleOverride) ? menuTitleOverride : $"Form 0x{fm.FormId:X4}");
        string suffix = hidden > 0 ? $"  ({fm.Questions.Count}, {hidden} hidden)" : $"  ({fm.Questions.Count})";
        if (tagNote != null) suffix += " " + tagNote;

        bool isHiddenForm = fm.Visibility != SetupVisibility.Normal || fm.AccessLevel == SetupAccessLevel.Hidden;
        return new TreeNode(title + suffix)
        {
            Tag = fm,
            ForeColor = isHiddenForm ? Ui.NodeWarn : Ui.NodeText,
        };
    }

    private static bool FormMatchesFilter(SetupForm fm, string query, int filterMode, HashSet<string> modifiedIds)
    {
        if (filterMode == 1 && fm.Visibility == SetupVisibility.Normal &&
            !fm.Questions.Any(x => x.Visibility != SetupVisibility.Normal || x.AccessLevel == SetupAccessLevel.Hidden))
            return false;

        if (filterMode == 2 && !fm.Questions.Any(x => modifiedIds.Contains(x.Id)))
            return false;

        if (query.Length == 0) return true;
        if (fm.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (fm.SourceModule?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) return true;
        return fm.Questions.Any(x => QuestionMatchesSearch(x, query));
    }

    private static bool QuestionMatchesSearch(SetupQuestion x, string query)
    {
        if (query.Length == 0) return true;
        return x.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || x.Help.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (x.VarRef?.VarStoreName.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || x.Id.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyFilter()
    {
        PopulateFormsTree();
        if (_currentForm != null) PopulateQuestionsGrid();
    }

    private void SelectForm(SetupForm form, bool recordHistory)
    {
        _currentForm = form;
        if (recordHistory && !_suppressHistory)
        {
            if (_historyIdx + 1 < _history.Count)
                _history.RemoveRange(_historyIdx + 1, _history.Count - (_historyIdx + 1));
            if (_history.Count == 0 || !ReferenceEquals(_history[^1], form))
            {
                _history.Add(form);
                _historyIdx = _history.Count - 1;
            }
            UpdateNavButtons();
        }
        PopulateQuestionsGrid();
    }

    private void JumpToForm(ushort formId)
    {
        var forms = _session?.Image.Setup?.Forms;
        SetupForm? fm = null;
        if (forms != null)
        {
            // Prefer a form in the same SourceModule (avoids FormId 0x0001 collisions across InsydeH2O FormSets)
            if (_currentForm != null && !string.IsNullOrWhiteSpace(_currentForm.SourceModule))
                fm = forms.FirstOrDefault(f => f.FormId == formId && string.Equals(f.SourceModule, _currentForm.SourceModule, StringComparison.OrdinalIgnoreCase));
            fm ??= forms.FirstOrDefault(f => f.FormId == formId);
        }
        if (fm == null)
        {
            StatusMessage?.Invoke($"Target Form 0x{formId:X4} not found.");
            return;
        }
        SelectForm(fm, recordHistory: true);
        StatusMessage?.Invoke($"Jumped to Form 0x{formId:X4} '{fm.Title}'.");
    }

    private void NavigateHistory(int delta)
    {
        int next = _historyIdx + delta;
        if (next < 0 || next >= _history.Count) return;
        _historyIdx = next;
        UpdateNavButtons();
        var fm = _history[_historyIdx];
        if (fm != null)
        {
            _suppressHistory = true;
            try { SelectForm(fm, recordHistory: false); }
            finally { _suppressHistory = false; }
        }
    }

    private void UpdateNavButtons()
    {
        _bBack.Enabled = _historyIdx > 0;
        _bFwd.Enabled = _historyIdx >= 0 && _historyIdx + 1 < _history.Count;
    }

    private static string ShortVisibility(SetupQuestion q)
    {
        bool accessHidden = q.AccessLevel == SetupAccessLevel.Hidden;
        bool hidden = q.Visibility != SetupVisibility.Normal || accessHidden;
        if (!hidden)
        {
            return q.AccessLevel is SetupAccessLevel.User or SetupAccessLevel.Default
                ? "Shown"
                : $"Shown · {q.AccessLevel}";
        }
        var parts = new List<string>();
        if (accessHidden) parts.Add("Hidden");
        if (q.Visibility.HasFlag(SetupVisibility.Suppressed)) parts.Add("Suppressed");
        if (q.Visibility.HasFlag(SetupVisibility.GrayedOut)) parts.Add("GrayOut");
        if (q.Visibility.HasFlag(SetupVisibility.Disabled)) parts.Add("Disabled");
        if (q.Visibility.HasFlag(SetupVisibility.ShowOnly)) parts.Add("ShowOnly");
        if (q.Visibility.HasFlag(SetupVisibility.HiddenByFirmwareCode)) parts.Add("Hidden by code");
        if (q.Visibility.HasFlag(SetupVisibility.OrphanedForm)) parts.Add("Orphaned");
        if (parts.Count == 0) parts.Add(q.Visibility.ToString());
        return string.Join(" · ", parts);
    }

    private static string FormatVarStore(SetupQuestion q)
    {
        if (q.VarRef == null) return "—";
        return q.VarRef.IsLegacyCmos
            ? $"CMOS 0x{q.VarRef.ByteOffset:X2} (mask 0x{q.VarRef.CmosBitMask ?? 0xFF:X2})"
            : $"{q.VarRef.VarStoreName}[0x{q.VarRef.ByteOffset:X}] ({q.VarRef.BitWidth}b)";
    }

    private void PopulateQuestionsGrid()
    {
        _gridQuestions.Rows.Clear();
        var setup = _session?.Image.Setup;
        if (setup == null || _currentForm == null)
        {
            _cardQuestions.Subtitle = "";
            _chipQuestionCount.Label = "0 questions";
            return;
        }

        string query = _search.Text.Trim();
        int filterMode = _cmbFilter.SelectedIndex;
        var modifiedIds = setup.PendingEdits.Select(e => e.TargetId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var q in _currentForm.Questions)
        {
            bool isHidden = q.Visibility != SetupVisibility.Normal || q.AccessLevel == SetupAccessLevel.Hidden;
            if (filterMode == 1 && !isHidden) continue;
            if (filterMode == 2 && !modifiedIds.Contains(q.Id)) continue;
            if (query.Length > 0 && !QuestionMatchesSearch(q, query) &&
                !_currentForm.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;

            string optStr = FormatDefaultValue(q, q.OptimalDefault);
            string visStr = ShortVisibility(q);
            string prompt = q.Kind == SetupQuestionKind.SubmenuRef ? $"▸ {q.Name}" : q.Name;
            int r = _gridQuestions.Rows.Add(prompt, visStr, optStr);
            var row = _gridQuestions.Rows[r];
            row.Tag = q;

            if (modifiedIds.Contains(q.Id))
                row.Cells[0].Style.ForeColor = Ui.Accent2;
            else if (q.Kind == SetupQuestionKind.SubmenuRef)
                row.Cells[0].Style.ForeColor = Ui.Accent;
            else if (isHidden)
                row.Cells[0].Style.ForeColor = Ui.NodeWarn;

            if (isHidden)
                row.Cells[1].Style.ForeColor = Ui.NodeWarn;

            // Tooltips keep the full text that the list columns elide (prompt, suppression summary).
            string suppStr = q.Suppressions.Count > 0
                ? string.Join("; ", q.Suppressions.Select(s => $"{(s.Active ? "ACTIVE" : "OFF")}: {s.ConditionSummary}"))
                : (isHidden ? q.Visibility.ToString() : "");
            row.Cells[0].ToolTipText = string.IsNullOrEmpty(q.Help) ? q.Name : $"{q.Name}\n{q.Help}";
            row.Cells[1].ToolTipText = string.IsNullOrEmpty(suppStr) ? visStr : $"{visStr}\n{suppStr}";
            row.Cells[2].ToolTipText = optStr;
        }

        string formTitle = _currentForm.Title.Length > 0 ? _currentForm.Title : "Untitled";
        _cardQuestions.Subtitle = $"Form 0x{_currentForm.FormId:X4} — {formTitle}";
        _chipQuestionCount.Label = $"{_gridQuestions.Rows.Count} / {_currentForm.Questions.Count} questions";

        if (_gridQuestions.Rows.Count > 0)
        {
            _gridQuestions.ClearSelection();
            _gridQuestions.Rows[0].Selected = true;
        }
        else
        {
            UpdateInspector(null);
        }
    }

    private static string FormatDefaultValue(SetupQuestion q, long? val)
    {
        if (!val.HasValue) return "—";
        var opt = q.Options.FirstOrDefault(o => o.Value == val.Value);
        if (opt != null && !string.IsNullOrWhiteSpace(opt.Text))
            return $"{opt.Text} (0x{val.Value:X})";
        if (q.Kind == SetupQuestionKind.CheckBox)
            return val.Value != 0 ? "Enabled (1)" : "Disabled (0)";
        return $"0x{val.Value:X} ({val.Value})";
    }

    private void OnQuestionSelected()
    {
        var q = _gridQuestions.SelectedRows.Count > 0 ? _gridQuestions.SelectedRows[0].Tag as SetupQuestion : null;
        UpdateInspector(q);
    }

    private void UpdateInspector(SetupQuestion? q)
    {
        _currentQuestion = q;
        var setup = _session?.Image.Setup;
        bool hasQ = q != null && setup != null;

        _bToggleVis.Enabled = hasQ && setup!.CanToggleVisibility;
        _cmbAccess.Enabled = hasQ && setup!.CanToggleVisibility;
        _bSetAccess.Enabled = hasQ && setup!.CanToggleVisibility;
        _bSetOpt.Enabled = hasQ && setup!.CanEditDefaults;
        _bSetFail.Enabled = hasQ && setup!.CanEditDefaults;
        _txtRename.Enabled = hasQ && setup!.CanRenameStrings && q!.PromptStringId > 0;
        _bRename.Enabled = _txtRename.Enabled;
        _bCopySetupVar.Enabled = hasQ && q!.VarRef != null && !q.VarRef.IsLegacyCmos;
        _bCopyRuEfi.Enabled = _bCopySetupVar.Enabled;

        if (!hasQ || q == null)
        {
            _lblQTitle.Text = "Select a setup question to inspect or edit.";
            _metaTable.ClearRows();
            _txtHelpAndWhy.Text = "";
            _txtRename.Text = "";
            UpdateChips(null, setup);
            return;
        }

        _lblQTitle.Text = $"{q.Name}  [{q.Kind}]";
        UpdateChips(q, setup);

        _metaTable.ClearRows();
        _metaTable.AddRow("ID", q.Id, mono: true);
        _metaTable.AddRow("Question ID", $"0x{q.QuestionId:X4}", mono: true);
        _metaTable.AddRow("Offset", q.BinaryOffset >= 0 ? $"0x{q.BinaryOffset:X}" : "N/A", mono: true);
        _metaTable.AddRow("String ID", $"0x{q.PromptStringId:X4}", mono: true);
        if (q.TargetFormId.HasValue)
            _metaTable.AddRow("Target form", $"0x{q.TargetFormId.Value:X4} — double-click the row to open", mono: true);
        _metaTable.AddRow("Access", q.AccessLevel.ToString());
        _metaTable.AddRow("VarStore", FormatVarStore(q), mono: true);
        _metaTable.AddRow("Failsafe default", FormatDefaultValue(q, q.FailsafeDefault));
        _metaTable.AddRow("Optimal default", FormatDefaultValue(q, q.OptimalDefault));
        if (q.Suppressions.Count > 0)
        {
            string supp = string.Join("; ", q.Suppressions.Select(s => $"{(s.Active ? "ACTIVE" : "OFF")}: {s.ConditionSummary}"));
            _metaTable.AddRow("Suppression", supp, valueColor: q.Suppressions.Any(s => s.Active) ? Ui.NodeWarn : Ui.Text);
        }

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(q.Help))
            sb.AppendLine($"Help: {q.Help}");

        if (q.Suppressions.Count > 0 || q.Visibility != SetupVisibility.Normal || q.AccessLevel == SetupAccessLevel.Hidden)
        {
            sb.AppendLine("Why Suppressed / Locked:");
            if (q.AccessLevel == SetupAccessLevel.Hidden)
                sb.AppendLine("  • AccessLevel is Hidden (restricted by SetupData / Legacy visibility bit).");
            if (q.Visibility != SetupVisibility.Normal)
                sb.AppendLine($"  • Effective Visibility flags: {q.Visibility}.");
            foreach (var sup in q.Suppressions)
            {
                string state = sup.Active ? "ACTIVE" : "BYPASSED";
                string toggleable = sup.CanToggle ? "toggleable" : "read-only";
                sb.AppendLine($"  • [{state} | {sup.Effect} | {toggleable}] {sup.ConditionSummary}");
            }
        }
        else
        {
            sb.AppendLine("Visibility: Normal (not suppressed or locked).");
        }

        if (q.VarRef != null && !q.VarRef.IsLegacyCmos)
        {
            long val = q.OptimalDefault ?? 0;
            string? cmd = setup!.ExportRuntimeCommand(q, val) ?? q.VarRef.FormatSetupVarCommand((ulong)Math.Max(0, val));
            if (!string.IsNullOrWhiteSpace(cmd)) sb.AppendLine($"Runtime cmd: {cmd}");
        }
        _txtHelpAndWhy.Text = sb.ToString().TrimEnd();
        _txtHelpAndWhy.Select(0, 0);

        _cmbAccess.SelectedItem = q.AccessLevel;
        _txtRename.Text = q.Name;

        ConfigureDefaultControl(q, q.OptimalDefault, _cmbOptChoice, _txtOptNum, _chkOptBool);
        ConfigureDefaultControl(q, q.FailsafeDefault, _cmbFailChoice, _txtFailNum, _chkFailBool);
        _detailScroll.PerformLayout();
    }

    private static UiChip MakeChip(string text, UiChipKind kind, string? tip = null)
    {
        var chip = new UiChip { Label = text, Kind = kind, Margin = new Padding(0, 0, 6, 4) };
        if (!string.IsNullOrEmpty(tip)) UiTip.Set(chip, tip);
        return chip;
    }

    /// <summary>State chips for the selected question: Shown/Hidden, GrayOut, Suppress, Access, Unsupported.</summary>
    private void UpdateChips(SetupQuestion? q, ISetupModel? setup)
    {
        var old = _chipsFlow.Controls.Cast<Control>().ToList();
        _chipsFlow.SuspendLayout();
        _chipsFlow.Controls.Clear();
        foreach (var c in old) c.Dispose();

        if (q != null && setup != null)
        {
            bool accessHidden = q.AccessLevel == SetupAccessLevel.Hidden;
            bool hidden = q.Visibility != SetupVisibility.Normal || accessHidden;
            if (hidden)
                _chipsFlow.Controls.Add(MakeChip("Hidden", UiChipKind.Warning, "Hidden or suppressed — not visible in the firmware setup UI"));
            else
                _chipsFlow.Controls.Add(MakeChip("Shown", UiChipKind.Success, "Visible in the firmware setup UI"));

            if (q.Visibility.HasFlag(SetupVisibility.GrayedOut))
                _chipsFlow.Controls.Add(MakeChip("GrayOut", UiChipKind.Warning, "Grayed out by an active suppression condition"));
            if (q.Visibility.HasFlag(SetupVisibility.Disabled))
                _chipsFlow.Controls.Add(MakeChip("Disabled", UiChipKind.Neutral, "Disabled by the visibility flags"));
            if (q.Visibility.HasFlag(SetupVisibility.Suppressed) || q.Suppressions.Count > 0)
            {
                int active = q.Suppressions.Count(s => s.Active);
                string label = q.Suppressions.Count == 0
                    ? "Suppress"
                    : active > 0 ? $"Suppress ({active})" : "Suppress (bypassed)";
                _chipsFlow.Controls.Add(MakeChip(label, active > 0 || q.Suppressions.Count == 0 ? UiChipKind.Warning : UiChipKind.Neutral,
                    "Active suppression conditions (see the help block for details)"));
            }
            _chipsFlow.Controls.Add(MakeChip(q.AccessLevel.ToString(),
                q.AccessLevel is SetupAccessLevel.User or SetupAccessLevel.Default ? UiChipKind.Neutral : UiChipKind.Info,
                "Setup access level"));
            if (q.Kind == SetupQuestionKind.SubmenuRef)
                _chipsFlow.Controls.Add(MakeChip("Submenu", UiChipKind.Accent, "Points to another form — double-click the row to open it"));
            if (q.VarRef != null && !q.VarRef.IsLegacyCmos)
                _chipsFlow.Controls.Add(MakeChip("setup_var", UiChipKind.Info, "Backed by an NVRAM VarStore — a zero-flash setup_var_cv command is available"));
            if (setup.PendingEdits.Any(e => e.TargetId.Equals(q.Id, StringComparison.OrdinalIgnoreCase)))
                _chipsFlow.Controls.Add(MakeChip("Modified", UiChipKind.Accent, "This question has staged edits pending"));
            if (!setup.CanToggleVisibility)
                _chipsFlow.Controls.Add(MakeChip("Unsupported", UiChipKind.Neutral, "This setup model does not support visibility / access edits"));
        }

        _chipsFlow.Visible = _chipsFlow.Controls.Count > 0;
        _chipsFlow.ResumeLayout();
    }

    private static void ConfigureDefaultControl(SetupQuestion q, long? currentVal, ComboBox combo, TextBox numBox, CheckBox chk)
    {
        var numWrap = numBox.Parent!;
        combo.Visible = false;
        numWrap.Visible = false;
        chk.Visible = false;

        if (q.Options.Count > 0)
        {
            combo.Items.Clear();
            int selIdx = -1;
            for (int i = 0; i < q.Options.Count; i++)
            {
                var opt = q.Options[i];
                combo.Items.Add(new OptionItem(opt.Text, opt.Value));
                if (currentVal.HasValue && opt.Value == currentVal.Value) selIdx = i;
            }
            if (selIdx >= 0) combo.SelectedIndex = selIdx;
            else if (combo.Items.Count > 0) combo.SelectedIndex = 0;
            combo.Visible = true;
        }
        else if (q.Kind == SetupQuestionKind.CheckBox)
        {
            chk.Checked = (currentVal ?? 0) != 0;
            chk.Visible = true;
        }
        else
        {
            numBox.Text = currentVal.HasValue ? $"0x{currentVal.Value:X}" : "0";
            numWrap.Visible = true;
        }
    }

    private sealed record OptionItem(string Text, long Value)
    {
        public override string ToString() => $"{Text} (0x{Value:X})";
    }

    private void ToggleVisibilityForSelected()
    {
        if (_session?.Image.Setup is not { } setup || _currentQuestion is not { } q) return;

        // QC F2: Setup mutations share the session gate with recipe Preview/BuildPlan and dry-build plan
        // compilation so a background reader can never see a half-applied edit.
        var (changed, messages) = _session.RunExclusive(() =>
        {
            bool changed = false;
            var messages = new List<string>();

            foreach (var sup in q.Suppressions.Where(s => s.CanToggle))
            {
                if (setup.SetSuppressionActive(sup, !sup.Active, out string m))
                {
                    changed = true;
                    messages.Add(m);
                }
            }

            if (!changed)
            {
                var nextLevel = q.AccessLevel == SetupAccessLevel.User
                    ? SetupAccessLevel.Hidden
                    : SetupAccessLevel.User;
                if (setup.SetAccessLevel(q, nextLevel, out string m))
                {
                    changed = true;
                    messages.Add(m);
                }
                else
                {
                    messages.Add(m);
                }
            }

            return (changed, messages);
        });

        string summary = string.Join(" | ", messages);
        StatusMessage?.Invoke(summary);
        if (changed)
        {
            _session.RecordSetupEditNotification(summary);
            PopulateQuestionsGrid();
            RefreshPendingEdits();
        }
    }

    private void ApplyAccessLevel()
    {
        if (_session?.Image.Setup is not { } setup || _currentQuestion is not { } q) return;
        if (_cmbAccess.SelectedItem is not SetupAccessLevel lv) return;

        var (ok, msg) = _session.RunExclusive(() =>
        {
            bool r = setup.SetAccessLevel(q, lv, out string m);
            return (r, m);
        });
        if (ok)
        {
            _session.RecordSetupEditNotification(msg);
            PopulateQuestionsGrid();
            RefreshPendingEdits();
        }
        StatusMessage?.Invoke(msg);
    }

    private void ApplyDefaultValue(bool isOptimal)
    {
        if (_session?.Image.Setup is not { } setup || _currentQuestion is not { } q) return;

        var combo = isOptimal ? _cmbOptChoice : _cmbFailChoice;
        var numBox = isOptimal ? _txtOptNum : _txtFailNum;
        var chk = isOptimal ? _chkOptBool : _chkFailBool;

        long value;
        if (combo.Visible && combo.SelectedItem is OptionItem oi)
            value = oi.Value;
        else if (chk.Visible)
            value = chk.Checked ? 1 : 0;
        else if (!TryParseNumber(numBox.Text, out value))
        {
            StatusMessage?.Invoke($"Invalid number '{numBox.Text}' (enter decimal or 0xHEX).");
            return;
        }

        var (ok, msg) = _session.RunExclusive(() =>
        {
            string m;
            bool r = isOptimal
                ? setup.SetOptimalDefault(q, value, out m)
                : setup.SetFailsafeDefault(q, value, out m);
            return (r, m);
        });

        StatusMessage?.Invoke(msg);
        if (ok)
        {
            _session.RecordSetupEditNotification(msg);
            PopulateQuestionsGrid();
            RefreshPendingEdits();
        }
    }

    private void ApplyRename()
    {
        if (_session?.Image.Setup is not { } setup || _currentQuestion is not { } q) return;
        string newText = _txtRename.Text.Trim();
        if (newText.Length == 0) return;

        var (ok, msg) = _session.RunExclusive(() =>
        {
            bool r = setup.RenameString(q.PromptStringId, newText, out string m);
            return (r, m);
        });
        if (ok)
        {
            q.Name = newText;
            _session.RecordSetupEditNotification(msg);
            PopulateQuestionsGrid();
            RefreshPendingEdits();
        }
        StatusMessage?.Invoke(msg);
    }

    private void CopyRuntimeCommand(bool isRuEfi)
    {
        if (_currentQuestion?.VarRef is not { } vr) return;
        long val = _currentQuestion.OptimalDefault ?? 0;
        string? text = isRuEfi
            ? vr.FormatRuEfiHint((ulong)Math.Max(0, val))
            : (_session?.Image.Setup?.ExportRuntimeCommand(_currentQuestion, val) ?? vr.FormatSetupVarCommand((ulong)Math.Max(0, val)));

        if (!string.IsNullOrWhiteSpace(text))
        {
            if (!UiSafe.TryRun(this, StatusMessage, "Clipboard copy failed: ", "Clipboard Error",
                    "Could not copy the runtime command to the clipboard:", () => Clipboard.SetText(text)))
                return;
            StatusMessage?.Invoke($"Copied to clipboard: {text}");
        }
    }

    public void RefreshPendingEdits()
    {
        _gridPending.Rows.Clear();
        var edits = _session?.Image.Setup?.PendingEdits;
        if (edits == null)
        {
            _chipPendingEdits.Label = "0 edits";
            _lblStagedHint.Text = "No staged setup changes — edits are kept in memory until you save the ROM.";
            return;
        }
        foreach (var e in edits)
            _gridPending.Rows.Add(e.PropertyName, $"{e.TargetId}: {e.OldValue} → {e.NewValue}");
        _chipPendingEdits.Label = $"{edits.Count} edit(s)";
        _chipPendingEdits.Kind = edits.Count > 0 ? UiChipKind.Accent : UiChipKind.Neutral;
        _lblStagedHint.Text = edits.Count > 0
            ? $"{edits.Count} staged setup change(s) — use Save ROM (Ctrl+S) to rebuild, verify and write the image."
            : "No staged setup changes — edits are kept in memory until you save the ROM.";
        UpdateDetailWrapWidth();
        _detailScroll.PerformLayout();
    }

    private static bool TryParseNumber(string text, out long value)
    {
        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
