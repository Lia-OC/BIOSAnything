using System.Text;
using BiosStudio.App.Controls;
using BiosStudio.App.Session;
using BiosStudio.App.Theme;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.App.Views;

/// <summary>
/// Tab 3: Universal Firmware Explorer &amp; Hex/Module Manager.
/// Supports UEFI FVs/FFS/Sections, Intel IFD/AMD EFS regions, Legacy AMIBIOS/Award/Phoenix modules,
/// FV free-space polarity inspection, and polarity-safe `.efi` DXE / RAW code-cave `.ffs` insertion.
/// v2 layout (design brief §4.4): page header + global search strip, left card with search + themed tree,
/// right card with metadata rows + node actions and a hex inspector card, plus a collapsible results card.
/// </summary>
public sealed class FirmwareTreeView : UserControl
{
    private StudioSession? _session;
    private FirmwareNode? _selectedNode;

    // Page chrome
    private readonly UiPageHeader _pageHeader = new();
    private readonly TableLayoutPanel _rootLayout = new();
    private readonly UiCard _cardTree = new();
    private readonly UiCard _cardMeta = new();
    private readonly UiCard _cardHex = new();
    private readonly UiCard _cardResults = new();

    // Search strip
    private readonly UiSearchBox _search = new();
    private readonly UiSearchBox _globalSearch = new();
    private readonly ComboBox _cmbSearchMode = new();
    private readonly UiButton _bGlobalSearch = new();
    private readonly UiButton _bHideSearch = new();
    private readonly Label _lblSearchStatus = new();

    // Node actions (details card)
    private readonly UiButton _bExtractRaw = new();
    private readonly UiButton _bExtractDec = new();
    private readonly UiButton _bReplace = new();
    private readonly UiButton _bInsert = new();
    private readonly UiButton _bDelete = new();
    private readonly UiButton _bFreeSpace = new();
    private readonly UiToggle _chkShowDecompressed = new();

    // Tree + details
    private readonly TreeView _tree = new();
    private readonly Label _lblTreeStatus = new();
    private readonly UiScrollPanel _metaScroll = new();
    private readonly UiMetaTable _metaTable = new(122);
    private readonly Label _lblHexStatus = new();
    private readonly HexViewerControl _hexViewer = new();

    // Global cross-module ROM search results
    private readonly Panel _searchResultsPanel = new();
    private readonly DataGridView _gridSearchResults = new();
    private int _searchGen;
    private bool _searchBusy;

    public event Action<string>? StatusMessage;

    public FirmwareTreeView()
    {
        BackColor = Ui.Bg;
        Dock = DockStyle.Fill;
        BuildUi();
    }

    public void Bind(StudioSession? session)
    {
        _session = session;
        _selectedNode = null;
        _searchGen++;
        _bFreeSpace.Enabled = session != null && session.FvFreeSpace.Count > 0;
        _bGlobalSearch.Enabled = session != null;
        _gridSearchResults.Rows.Clear();
        SetResultsVisible(false);
        _lblSearchStatus.Text = "";
        UiTip.Set(_lblSearchStatus, "");
        // Reset the per-ROM filter so a stale filter from the previous ROM can't hide the new tree.
        _search.Text = "";
        PopulateTree();
        ShowNode(null);
    }

    public void FocusSearch()
    {
        _search.Focus();
        _search.Inner.SelectAll();
    }

    public void FocusGlobalSearch()
    {
        _globalSearch.Focus();
        _globalSearch.Inner.SelectAll();
    }

    private void BuildUi()
    {
        var root = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Bg };

        _pageHeader.Title = "Firmware tree";
        _pageHeader.Subtitle = "Explore firmware volumes, files and sections — extract, replace, insert or delete modules and inspect payloads in hex.";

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

        _rootLayout.Dock = DockStyle.Fill;
        _rootLayout.ColumnCount = 1;
        _rootLayout.RowCount = 3;
        _rootLayout.BackColor = Ui.Bg;
        _rootLayout.Margin = Padding.Empty;
        _rootLayout.Padding = Padding.Empty;
        _rootLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 66f)); // search strip
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f)); // split
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0f));  // results card (0 when hidden)

        // ---- Global ROM search strip ----
        var searchStrip = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            RowCount = 2,
            BackColor = Ui.Bg,
            Margin = new Padding(0, 0, 0, 10),
            Padding = Padding.Empty,
        };
        searchStrip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        searchStrip.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 196f));
        searchStrip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        searchStrip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        searchStrip.RowStyles.Add(new RowStyle(SizeType.Absolute, 38f));
        searchStrip.RowStyles.Add(new RowStyle(SizeType.Absolute, 18f));

        _globalSearch.PlaceholderText = "Search the whole ROM for ASCII, UTF-16LE or hex (e.g. 48 8B .. 00)…  [Ctrl+Shift+F]";
        _globalSearch.Clearable = true;
        _globalSearch.SetAccessible("Global ROM search");
        UiTip.Set(_globalSearch, "Search every module for text or a hex pattern (Ctrl+Shift+F)");
        _globalSearch.Dock = DockStyle.Fill;
        _globalSearch.Margin = new Padding(0, 2, 8, 2);
        _globalSearch.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; RunGlobalSearchAsync(); } };

        Ui.DarkCombo(_cmbSearchMode);
        _cmbSearchMode.Width = 190;
        _cmbSearchMode.Margin = new Padding(0, 6, 8, 6);
        _cmbSearchMode.Items.AddRange(["Auto (ASCII + UTF-16LE)", "ASCII", "UTF-16LE", "Hex Pattern"]);
        _cmbSearchMode.SelectedIndex = 0;
        _cmbSearchMode.AccessibleName = "Search mode";

        _bGlobalSearch.Text = "Search ROM";
        _bGlobalSearch.Glyph = "search";
        _bGlobalSearch.Variant = UiButtonVariant.Primary;
        _bGlobalSearch.AutoFit = true;
        _bGlobalSearch.Margin = new Padding(0, 2, 8, 2);
        _bGlobalSearch.Enabled = false;
        _bGlobalSearch.AccessibleName = "Search the whole ROM";
        _bGlobalSearch.Click += (_, _) => RunGlobalSearchAsync();

        _bHideSearch.Text = "Hide results";
        _bHideSearch.Variant = UiButtonVariant.Secondary;
        _bHideSearch.AutoFit = true;
        _bHideSearch.Margin = new Padding(0, 2, 0, 2);
        _bHideSearch.Visible = false;
        _bHideSearch.AccessibleName = "Hide the search results";
        _bHideSearch.Click += (_, _) => SetResultsVisible(false);

        _lblSearchStatus.AutoSize = false;
        _lblSearchStatus.Dock = DockStyle.Fill;
        _lblSearchStatus.ForeColor = Ui.Muted;
        _lblSearchStatus.Font = Ui.SmallFont;
        _lblSearchStatus.AutoEllipsis = true;
        _lblSearchStatus.TextAlign = ContentAlignment.MiddleLeft;
        _lblSearchStatus.UseMnemonic = false;
        _lblSearchStatus.Margin = Padding.Empty;

        searchStrip.Controls.Add(_globalSearch, 0, 0);
        searchStrip.Controls.Add(_cmbSearchMode, 1, 0);
        searchStrip.Controls.Add(_bGlobalSearch, 2, 0);
        searchStrip.Controls.Add(_bHideSearch, 3, 0);
        searchStrip.Controls.Add(_lblSearchStatus, 0, 1);
        searchStrip.SetColumnSpan(_lblSearchStatus, 4);

        // ---- Collapsible search results card ----
        _searchResultsPanel.Dock = DockStyle.Fill;
        _searchResultsPanel.BackColor = Ui.Bg;
        _searchResultsPanel.Margin = new Padding(0, 10, 0, 0);
        _searchResultsPanel.Visible = false;

        _cardResults.Title = "Global ROM search results";
        _cardResults.Subtitle = "Click any hit to jump to the node and its hex offset";
        _cardResults.Dock = DockStyle.Fill;
        Ui.DarkGrid(_gridSearchResults);
        _gridSearchResults.Dock = DockStyle.Fill;
        _gridSearchResults.Columns.Add(Ui.GridCol("Node", 230));
        var colKind = Ui.GridCol("Match kind", 88);
        _gridSearchResults.Columns.Add(colKind);
        var colOff = Ui.GridCol("Offset", 92);
        colOff.DefaultCellStyle.Font = Ui.MonoSmall;
        _gridSearchResults.Columns.Add(colOff);
        _gridSearchResults.Columns.Add(Ui.GridCol("Preview", 420, fill: true));
        _gridSearchResults.AccessibleName = "Global ROM search results";
        _gridSearchResults.SelectionChanged += (_, _) =>
        {
            if (_gridSearchResults.SelectedRows.Count > 0 && _gridSearchResults.SelectedRows[0].Tag is RomSearchHit hit)
                JumpToSearchHit(hit);
        };
        _gridSearchResults.CellClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && _gridSearchResults.Rows[e.RowIndex].Tag is RomSearchHit hit)
                JumpToSearchHit(hit);
        };
        _cardResults.Content.Controls.Add(_gridSearchResults);
        _searchResultsPanel.Controls.Add(_cardResults);

        // ---- Main split: tree card left | metadata + hex cards right ----
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            BackColor = Ui.Bg,
            SplitterWidth = 8,
        };
        UiSetupUi.InitSplit(split, 320, 380, 0.42);
        split.Panel1.BackColor = Ui.Bg;
        split.Panel2.BackColor = Ui.Bg;
        split.Panel1.Padding = new Padding(0, 0, 8, 0);
        split.Panel2.Padding = new Padding(8, 0, 0, 0);

        // Left: tree card with the filter search box
        _cardTree.Title = "Firmware structure";
        _cardTree.Dock = DockStyle.Fill;
        _cardTree.HeaderRight = _bFreeSpace;
        _bFreeSpace.Text = "FV free space";
        _bFreeSpace.Glyph = "search";
        _bFreeSpace.Variant = UiButtonVariant.Secondary;
        _bFreeSpace.Small = true;
        _bFreeSpace.AutoFit = true;
        _bFreeSpace.Margin = Padding.Empty;
        _bFreeSpace.Enabled = false;
        _bFreeSpace.AccessibleName = "Show FV free space and erase polarity";
        UiTip.Set(_bFreeSpace, "List Firmware Volume free space and erase-polarity details");
        _bFreeSpace.Click += (_, _) => ShowFvFreeSpaceDialog();

        var filterHost = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = Ui.Card, Padding = new Padding(0, 0, 0, 10) };
        _search.PlaceholderText = "Filter by name, GUID, module ID, codec…";
        _search.Clearable = true;
        _search.SetAccessible("Filter the firmware tree");
        UiTip.Set(_search, "Filter the firmware tree by name, GUID, module ID, codec or offset (Ctrl+F)");
        _search.Dock = DockStyle.Fill;
        _search.TextChanged += (_, _) => PopulateTree();
        filterHost.Controls.Add(_search);

        var treeStatusHost = new Panel { Dock = DockStyle.Bottom, Height = 28, BackColor = Ui.Card, Padding = new Padding(0, 8, 0, 0) };
        _lblTreeStatus.AutoSize = false;
        _lblTreeStatus.Dock = DockStyle.Fill;
        _lblTreeStatus.ForeColor = Ui.Muted;
        _lblTreeStatus.Font = Ui.SmallFont;
        _lblTreeStatus.AutoEllipsis = true;
        _lblTreeStatus.TextAlign = ContentAlignment.MiddleLeft;
        _lblTreeStatus.UseMnemonic = false;
        _lblTreeStatus.Text = "0 nodes";
        treeStatusHost.Controls.Add(_lblTreeStatus);

        _tree.Dock = DockStyle.Fill;
        Ui.DarkTree(_tree);
        _tree.BackColor = Ui.Card;
        UiSetupUi.HideTreeHorizontalScroll(_tree);
        _tree.AccessibleName = "Firmware tree";
        _tree.AfterSelect += (_, e) => ShowNode(e.Node?.Tag as FirmwareNode);

        var ctx = new ContextMenuStrip();
        ctx.Items.Add("Extract Raw…", UiIcons.Extract, (_, _) => ExtractSelected(false));
        ctx.Items.Add("Extract Decompressed…", UiIcons.Extract, (_, _) => ExtractSelected(true));
        ctx.Items.Add(new ToolStripSeparator());
        ctx.Items.Add("Replace Payload…", UiIcons.Replace, (_, _) => ReplaceSelected());
        ctx.Items.Add("Insert Module / .EFI DXE / RAW Cave…", UiIcons.Insert, (_, _) => InsertIntoSelected());
        ctx.Items.Add("Delete Module", UiIcons.Delete, (_, _) => DeleteSelected());
        Ui.DarkBar(ctx);
        _tree.ContextMenuStrip = ctx;

        _cardTree.Content.Controls.Add(_tree);
        _cardTree.Content.Controls.Add(treeStatusHost);
        _cardTree.Content.Controls.Add(filterHost);
        _tree.BringToFront();

        split.Panel1.Controls.Add(_cardTree);

        // Right: metadata card (top) + hex card (bottom) in a horizontal split
        var rSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            BackColor = Ui.Bg,
            SplitterWidth = 8,
        };
        rSplit.Panel1.BackColor = Ui.Bg;
        rSplit.Panel2.BackColor = Ui.Bg;
        rSplit.Panel1.Padding = new Padding(0, 0, 0, 8);
        rSplit.Panel2.Padding = new Padding(0, 8, 0, 0);

        // ---- Node metadata card ----
        _cardMeta.Title = "Node details";
        _cardMeta.Dock = DockStyle.Fill;
        _cardMeta.Subtitle = "Select a node in the tree";
        _cardMeta.HeaderRight = _chkShowDecompressed;
        _chkShowDecompressed.Text = "Decoded hex";
        _chkShowDecompressed.Checked = true;
        _chkShowDecompressed.Margin = Padding.Empty;
        _chkShowDecompressed.AccessibleName = "Show decompressed payload in the hex viewer";
        UiTip.Set(_chkShowDecompressed, "Decode compressed sections before showing the hex dump");
        _chkShowDecompressed.CheckedChanged += (_, _) => ShowNode(_selectedNode);

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Ui.Card,
            Padding = new Padding(0, 6, 0, 0),
            Margin = Padding.Empty,
        };
        var bExtractRaw = ActionButton(_bExtractRaw, "Extract raw", "extract",
            "Extract the raw (on-flash) payload of the selected node to a file", () => ExtractSelected(decompressed: false));
        var bExtractDec = ActionButton(_bExtractDec, "Extract decoded", "extract",
            "Extract the decompressed payload of the selected node to a file", () => ExtractSelected(decompressed: true));
        var bReplace = ActionButton(_bReplace, "Replace…", "replace",
            "Replace the selected node's payload with a file (queued)", () => ReplaceSelected());
        var bInsert = ActionButton(_bInsert, "Insert / DXE…", "insert",
            "Insert a new module, DXE driver or RAW code-cave FFS into a firmware volume", () => InsertIntoSelected());
        var bDelete = ActionButton(_bDelete, "Delete", "delete",
            "Delete the selected module (queued)", () => DeleteSelected());
        actions.Controls.AddRange([bExtractRaw, bExtractDec, bReplace, bInsert, bDelete]);

        _metaTable.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _metaScroll.Dock = DockStyle.Fill;
        _metaScroll.MaxContentWidth = 0;
        _metaScroll.SidePadding = 0;
        _metaScroll.TopPadding = 0;
        _metaScroll.BottomPadding = 0;
        _metaScroll.BackColor = Ui.Card;
        _metaScroll.Content = _metaTable;
        int lastMetaW = -1;
        _metaTable.Resize += (_, _) =>
        {
            if (_metaTable.Width != lastMetaW && _metaTable.Width > 0)
            {
                lastMetaW = _metaTable.Width;
                _metaScroll.PerformLayout();
            }
        };

        _cardMeta.Content.Controls.Add(_metaScroll);
        _cardMeta.Content.Controls.Add(actions);
        _metaScroll.BringToFront();

        // ---- Hex inspector card ----
        _cardHex.Title = "Hex & ASCII inspector";
        _cardHex.Dock = DockStyle.Fill;
        var hexTop = new Panel { Dock = DockStyle.Top, Height = 30, BackColor = Ui.Card, Padding = new Padding(0, 0, 0, 6) };
        _lblHexStatus.AutoSize = false;
        _lblHexStatus.Dock = DockStyle.Fill;
        _lblHexStatus.ForeColor = Ui.Muted;
        _lblHexStatus.Font = Ui.SmallFont;
        _lblHexStatus.AutoEllipsis = true;
        _lblHexStatus.TextAlign = ContentAlignment.MiddleRight;
        _lblHexStatus.UseMnemonic = false;
        _lblHexStatus.Text = "";
        hexTop.Controls.Add(_lblHexStatus);

        _hexViewer.Dock = DockStyle.Fill;
        _cardHex.Content.Controls.Add(_hexViewer);
        _cardHex.Content.Controls.Add(hexTop);
        _hexViewer.BringToFront();

        rSplit.Panel1.Controls.Add(_cardMeta);
        rSplit.Panel2.Controls.Add(_cardHex);
        split.Panel2.Controls.Add(rSplit);

        _rootLayout.Controls.Add(searchStrip, 0, 0);
        _rootLayout.Controls.Add(split, 0, 1);
        _rootLayout.Controls.Add(_searchResultsPanel, 0, 2);

        body.Controls.Add(_rootLayout);
        root.Controls.Add(body);
        root.Controls.Add(headerHost);
        Controls.Add(root);

        UiSetupUi.InitSplit(rSplit, 190, 200, 0.44, horizontal: true);
    }

    private static UiButton ActionButton(UiButton b, string text, string glyph, string tip, Action onClick)
    {
        b.Text = text;
        b.Glyph = glyph;
        b.Variant = UiButtonVariant.Secondary;
        b.AutoFit = true;
        b.Margin = new Padding(0, 0, 8, 0);
        b.AccessibleName = tip.Replace("…", "");
        UiTip.Set(b, tip);
        b.Click += (_, _) => onClick();
        return b;
    }

    private void SetSearchStatus(string text, Color color)
    {
        _lblSearchStatus.Text = text;
        _lblSearchStatus.ForeColor = color;
        UiTip.Set(_lblSearchStatus, text);
    }

    private void SetResultsVisible(bool visible)
    {
        _searchResultsPanel.Visible = visible;
        _bHideSearch.Visible = visible;
        _rootLayout.RowStyles[2].Height = visible ? 208f : 0f;
        _rootLayout.PerformLayout();
    }

    private void PopulateTree()
    {
        _tree.BeginUpdate();
        _tree.Nodes.Clear();

        if (_session == null)
        {
            _lblTreeStatus.Text = "0 nodes";
            UiTip.Set(_lblTreeStatus, _lblTreeStatus.Text);
            _tree.EndUpdate();
            return;
        }

        string filter = _search.Text.Trim();
        var rootTn = BuildTreeNode(_session.Image.RootNode, filter, out int visibleCount);
        if (rootTn != null)
        {
            _tree.Nodes.Add(rootTn);
            rootTn.Expand();
            if (filter.Length > 0) rootTn.ExpandAll();
            else
            {
                foreach (TreeNode child in rootTn.Nodes)
                    if (child.Nodes.Count <= 32) child.Expand();
            }
        }

        string fvTail = _session.FvFreeSpace.Count > 0
            ? $" • {_session.FvFreeSpace.Sum(v => (long)v.FreeSpaceLength):N0} B FV free"
            : "";
        _lblTreeStatus.Text = filter.Length > 0
            ? $"{visibleCount:N0} match(es)"
            : $"{_session.TotalNodeCount:N0} node(s){fvTail}";
        UiTip.Set(_lblTreeStatus, _lblTreeStatus.Text);
        _tree.EndUpdate();
    }

    private static TreeNode? BuildTreeNode(FirmwareNode node, string filter, out int count)
    {
        count = 0;
        var childTreeNodes = new List<TreeNode>();
        foreach (var ch in node.Children)
        {
            var ctn = BuildTreeNode(ch, filter, out int subCount);
            if (ctn != null)
            {
                childTreeNodes.Add(ctn);
                count += subCount;
            }
        }

        bool selfMatch = filter.Length == 0 || MatchesNode(node, filter);
        if (!selfMatch && childTreeNodes.Count == 0)
            return null;

        count++;
        string codecTail = node.Codec != CodecId.None ? $" [{node.Codec}]" : "";
        string modTag = node.IsModified ? " •MODIFIED•" : "";
        string protTag = node.IsProtected ? " [PROTECTED]" : "";
        string sizeStr = node.Length > 0 ? $"  ({node.Length:N0} B)" : "";
        string text = $"{node.Name}{codecTail}{sizeStr}{protTag}{modTag}";

        var tn = new TreeNode(text)
        {
            Tag = node,
            ForeColor = ColorForNode(node),
        };
        foreach (var ctn in childTreeNodes) tn.Nodes.Add(ctn);
        return tn;
    }

    private static bool MatchesNode(FirmwareNode n, string f) =>
        n.Name.Contains(f, StringComparison.OrdinalIgnoreCase)
        || (n.Subtype?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false)
        || (n.ModuleId?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false)
        || (n.FileGuid?.ToString().Contains(f, StringComparison.OrdinalIgnoreCase) ?? false)
        || n.Codec.ToString().Contains(f, StringComparison.OrdinalIgnoreCase)
        || $"0x{n.Offset:X}".Contains(f, StringComparison.OrdinalIgnoreCase);

    private static Color ColorForNode(FirmwareNode n)
    {
        if (n.IsModified) return Ui.Accent2;
        if (n.IsProtected) return Ui.NodeRed;
        return n.Kind switch
        {
            FirmwareNodeKind.Root            => Ui.TextHi,
            FirmwareNodeKind.FlashRegion     => Ui.NodePurple,
            FirmwareNodeKind.FirmwareVolume  => Ui.NodeGreen,
            FirmwareNodeKind.FfsFile         => Ui.NodeBlue,
            FirmwareNodeKind.FfsSection      => n.Codec != CodecId.None ? Ui.NodeCyan : Ui.NodeText,
            FirmwareNodeKind.LegacyModule    => Ui.NodeBlue,
            FirmwareNodeKind.LegacySubModule => Ui.NodeCyan,
            FirmwareNodeKind.MicrocodeBank   => Ui.NodeWarn,
            FirmwareNodeKind.OptionRom       => Ui.NodeBrown,
            FirmwareNodeKind.AcpiTable       => Ui.NodeGreen,
            FirmwareNodeKind.FreeSpace       => Ui.Dim,
            _                                => Ui.NodeText,
        };
    }

    private void ShowNode(FirmwareNode? node)
    {
        _selectedNode = node;
        _metaTable.ClearRows();

        bool has = node != null && _session != null;
        _bExtractRaw.Enabled = has;
        _bExtractDec.Enabled = has;
        _bReplace.Enabled = has && node!.Kind != FirmwareNodeKind.Root;
        _bInsert.Enabled = has && (node!.Kind is FirmwareNodeKind.Root or FirmwareNodeKind.FirmwareVolume or FirmwareNodeKind.FlashRegion || _session?.Image is UefiFirmwareImage);
        _bDelete.Enabled = has && node!.Kind is FirmwareNodeKind.FfsFile or FirmwareNodeKind.LegacyModule;

        if (!has || node == null)
        {
            _cardMeta.Subtitle = "Select a node in the tree";
            _lblHexStatus.Text = "";
            UiTip.Set(_lblHexStatus, "");
            _hexViewer.SetData(null, 0);
            return;
        }

        _metaTable.AddRow("Name", node.Name);
        _metaTable.AddRow("Kind / subtype", $"{node.Kind}  /  {node.Subtype ?? "—"}");
        _metaTable.AddRow("Node ID", node.Id, mono: true);
        _metaTable.AddRow("ROM offset", $"0x{node.Offset:X8}  (header: {node.HeaderLength} B)", mono: true);
        _metaTable.AddRow("Size", $"{node.Length:N0} B" + (node.UncompressedLength.HasValue ? $"  →  uncompressed: {node.UncompressedLength.Value:N0} B" : ""), mono: true);
        _metaTable.AddRow("Compression", node.Codec.ToString());
        if (node.FileGuid.HasValue) _metaTable.AddRow("GUID", node.FileGuid.Value.ToString().ToUpperInvariant(), mono: true);
        if (!string.IsNullOrEmpty(node.ModuleId)) _metaTable.AddRow("Module ID", node.ModuleId, mono: true);
        _metaTable.AddRow("Flags", $"FixedAddress={node.IsFixedAddress}, Protected={node.IsProtected}, Modified={node.IsModified}");

        if (node.Kind == FirmwareNodeKind.FirmwareVolume && _session != null)
        {
            var fvInfo = _session.FvFreeSpace.FirstOrDefault(v => v.FvOffset == node.Offset);
            if (fvInfo != null)
            {
                _metaTable.AddRow("FV free space", $"{fvInfo.FreeSpaceLength:N0} B @ 0x{fvInfo.FreeSpaceOffset:X}", mono: true);
                _metaTable.AddRow("Erase polarity", $"Fill=0x{fvInfo.EmptyByte:X2} → expected FFS state=0x{fvInfo.ExpectedStateByte:X2} (DXE candidate={fvInfo.IsDxeCandidate})", mono: true);
            }
        }

        foreach (var kv in node.Metadata)
            _metaTable.AddRow(kv.Key, kv.Value);

        if (node.Warnings.Count > 0)
            _metaTable.AddRow("Warnings", string.Join(" | ", node.Warnings), valueColor: Ui.NodeWarn);

        _cardMeta.Subtitle = $"{node.Kind} @ 0x{node.Offset:X8}";
        _metaScroll.PerformLayout();

        bool wantDec = _chkShowDecompressed.Checked;
        byte[]? payload = _session!.Image.ReadNodePayload(node, decompressed: wantDec);
        if (payload == null && wantDec)
            payload = _session.Image.ReadNodePayload(node, decompressed: false);

        long baseOff = (wantDec && node.Codec != CodecId.None) ? 0 : node.Offset;
        _lblHexStatus.Text = payload != null
            ? $"{(wantDec && node.Codec != CodecId.None ? "Decompressed" : "Raw")} • {payload.Length:N0} B"
            : "No payload";
        UiTip.Set(_lblHexStatus, _lblHexStatus.Text);
        _hexViewer.SetData(payload, baseOff);
    }

    private void ShowFvFreeSpaceDialog()
    {
        if (_session == null || _session.FvFreeSpace.Count == 0) return;
        var sb = new StringBuilder();
        sb.AppendLine($"UEFI Firmware Volume Free-Space & Erase-Polarity Map ({_session.FvFreeSpace.Count} volume(s)):");
        sb.AppendLine();
        foreach (var fv in _session.FvFreeSpace)
        {
            sb.AppendLine($"• {fv.Description}");
            sb.AppendLine($"    Expected FFS State: 0x{fv.ExpectedStateByte:X2}  |  DXE Candidate: {fv.IsDxeCandidate}  |  Re-Encodable: {fv.IsReEncodable}  |  Files: {fv.FileCount}");
        }
        using var dlg = new Form
        {
            Text = $"FV Free Space — {_session.FileName}",
            ClientSize = new Size(780, 440),
            MinimumSize = new Size(560, 320),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
        };
        Ui.DarkForm(dlg);
        var header = UiDialogShell.Header("FV free space & erase polarity", $"{_session.FvFreeSpace.Count} firmware volume(s) — free-space offsets and expected FFS state bytes", "tree");

        var content = UiDialogShell.Content();
        var frame = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Input, Padding = new Padding(10, 8, 10, 8) };
        frame.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Border);
            using var path = Ui.RoundedPath(new Rectangle(0, 0, Math.Max(1, frame.Width - 1), Math.Max(1, frame.Height - 1)), UiScale.Px(frame, 6));
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.DrawPath(pen, path);
        };
        var tb = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = false,
            Dock = DockStyle.Fill,
            BackColor = Ui.Input,
            ForeColor = Ui.Text,
            Font = Ui.MonoSmall,
            BorderStyle = BorderStyle.None,
            Text = sb.ToString(),
            AccessibleName = "Firmware volume free space report",
        };
        frame.Controls.Add(tb);
        content.Controls.Add(frame);

        var footer = UiDialogShell.Footer(out _, out var right);
        var bClose = UiSetupUi.Secondary("Close");
        bClose.DialogResult = DialogResult.Cancel;
        bClose.Click += (_, _) => dlg.Close();
        right.Controls.Add(bClose);
        dlg.CancelButton = bClose;
        dlg.AcceptButton = bClose;

        dlg.Controls.Add(content);
        dlg.Controls.Add(footer);
        dlg.Controls.Add(header);
        content.BringToFront();
        dlg.ShowDialog(this);
    }

    private void ExtractSelected(bool decompressed)
    {
        if (_session == null || _selectedNode == null) return;
        byte[]? data = _session.Image.ReadNodePayload(_selectedNode, decompressed);
        if (data == null || data.Length == 0)
        {
            StatusMessage?.Invoke($"Node '{_selectedNode.Name}' has no extractable payload.");
            return;
        }

        string safeName = SanitizeFilename(_selectedNode.Name);
        using var dlg = new SaveFileDialog
        {
            Title = decompressed ? "Extract Decompressed Payload" : "Extract Raw Payload",
            FileName = $"{safeName}_{(decompressed ? "dec" : "raw")}.bin",
            Filter = "Binary (*.bin)|*.bin|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        if (!UiSafe.TryRun(this, StatusMessage, "Extract failed: ", "Extract Error",
                $"Could not write '{Path.GetFileName(dlg.FileName)}':", () => File.WriteAllBytes(dlg.FileName, data)))
            return;
        StatusMessage?.Invoke($"Extracted {data.Length:N0} bytes from '{_selectedNode.Name}' to {Path.GetFileName(dlg.FileName)}.");
    }

    private void ReplaceSelected()
    {
        if (_session == null || _selectedNode == null) return;
        using var dlg = new OpenFileDialog
        {
            Title = $"Select replacement payload for '{_selectedNode.Name}'",
            Filter = "Firmware / Binary (*.bin;*.ffs;*.rom;*.efi)|*.bin;*.ffs;*.rom;*.efi|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        if (!UiSafe.TryRun(this, StatusMessage, "Replace failed: ", "Replace Error",
                $"Could not read '{Path.GetFileName(dlg.FileName)}':", () => File.ReadAllBytes(dlg.FileName), out byte[] newBytes))
            return;
        byte[] prevBytes = _session.Image.ReadNodePayload(_selectedNode, decompressed: true) ?? Array.Empty<byte>();

        PatchOperation op;
        if (_selectedNode.Kind == FirmwareNodeKind.FfsSection && _selectedNode.Codec != CodecId.None)
        {
            op = new PatchOperation
            {
                Kind = PatchOperationKind.ReplaceSectionContent,
                TargetNodeId = _selectedNode.Id,
                TargetSectionOffset = _selectedNode.Offset,
                Offset = 0,
                PreviousBytes = prevBytes,
                NewBytes = newBytes,
                Description = $"Replace compressed section '{_selectedNode.Name}' with {Path.GetFileName(dlg.FileName)} ({newBytes.Length:N0} B)",
            };
        }
        else if (_selectedNode.Kind == FirmwareNodeKind.FfsSection)
        {
            int enclosingSec = FindEnclosingCompressedSectionOffset(_selectedNode);
            op = new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                TargetNodeId = _selectedNode.Id,
                TargetSectionOffset = enclosingSec,
                Offset = _selectedNode.Offset + _selectedNode.HeaderLength,
                PreviousBytes = prevBytes,
                NewBytes = newBytes,
                Description = $"Overwrite uncompressed section '{_selectedNode.Name}' with {Path.GetFileName(dlg.FileName)} ({newBytes.Length:N0} B)",
            };
        }
        else
        {
            int enclosingSec = FindEnclosingCompressedSectionOffset(_selectedNode);
            op = new PatchOperation
            {
                Kind = PatchOperationKind.ReplaceNode,
                TargetNodeId = _selectedNode.Id,
                TargetSectionOffset = enclosingSec,
                Offset = _selectedNode.Offset,
                PreviousBytes = prevBytes,
                NewBytes = newBytes,
                Description = $"Replace '{_selectedNode.Name}' with {Path.GetFileName(dlg.FileName)} ({newBytes.Length:N0} B)",
            };
        }

        _selectedNode.IsModified = true;
        _session.QueueOperation(op, "FirmwareTree");

        PopulateTree();
        ShowNode(_selectedNode);
        StatusMessage?.Invoke($"Queued replacement of '{_selectedNode.Name}' ({newBytes.Length:N0} B). Save ROM to rebuild.");
    }

    private void InsertIntoSelected()
    {
        if (_session == null) return;

        // Legacy firmware: direct binary module insert
        if (_session.Image is not UefiFirmwareImage)
        {
            if (_selectedNode == null) return;
            using var ldlg = new OpenFileDialog
            {
                Title = $"Select legacy module binary to insert into '{_selectedNode.Name}'",
                Filter = "Module Binary (*.bin;*.rom)|*.bin;*.rom|All files (*.*)|*.*",
                InitialDirectory = DialogDir.Pick(),
            };
            if (ldlg.ShowDialog(this) != DialogResult.OK) return;
            if (!UiSafe.TryRun(this, StatusMessage, "Insert failed: ", "Insert Error",
                    $"Could not read '{Path.GetFileName(ldlg.FileName)}':", () => File.ReadAllBytes(ldlg.FileName), out byte[] moduleBytes))
                return;
            _session.QueueOperation(new PatchOperation
            {
                Kind = PatchOperationKind.InsertNode,
                TargetNodeId = _selectedNode.Id,
                TargetSectionOffset = -1,
                Offset = _selectedNode.Offset,
                NewBytes = moduleBytes,
                Description = $"Insert '{Path.GetFileName(ldlg.FileName)}' ({moduleBytes.Length:N0} B) into '{_selectedNode.Name}'",
            }, "FirmwareTree");
            StatusMessage?.Invoke($"Queued legacy module insertion '{Path.GetFileName(ldlg.FileName)}'.");
            return;
        }

        // UEFI firmware: Polarity-safe .FFS / .EFI DXE / RAW Code-Cave dialog!
        using var idlg = new UefiInsertDialog(_session, _selectedNode);
        if (idlg.ShowDialog(this) != DialogResult.OK || idlg.BuiltOperations.Count == 0)
            return;

        _session.QueueOperations(idlg.BuiltOperations, "DXE/FFS Insert", idlg.Summary);
        StatusMessage?.Invoke(idlg.Summary);
    }

    private void DeleteSelected()
    {
        if (_session == null || _selectedNode == null) return;
        if (_selectedNode.IsProtected)
        {
            var warn = MessageBox.Show(this,
                $"'{_selectedNode.Name}' lies inside a hardware-protected or BootBlock range!\nDeleting it may brick the target system.\n\nQueue deletion anyway?",
                "Protected Module Warning", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (warn != DialogResult.Yes) return;
        }

        _selectedNode.IsModified = true;
        int enclosingSec = FindEnclosingCompressedSectionOffset(_selectedNode);
        _session.QueueOperation(new PatchOperation
        {
            Kind = PatchOperationKind.DeleteNode,
            TargetNodeId = _selectedNode.Id,
            TargetSectionOffset = enclosingSec,
            Offset = _selectedNode.Offset,
            Description = $"Delete module '{_selectedNode.Name}' (@0x{_selectedNode.Offset:X8})",
        }, "FirmwareTree");

        PopulateTree();
        StatusMessage?.Invoke($"Queued deletion of '{_selectedNode.Name}'. Save ROM to rebuild.");
    }

    private async void RunGlobalSearchAsync()
    {
        try
        {
            if (_session == null || _searchBusy || IsDisposed || Disposing) return;
            string query = _globalSearch.Text.Trim();
            if (query.Length == 0)
            {
                SetSearchStatus("Enter a string or hex pattern to search.", Ui.Muted);
                return;
            }

            var mode = _cmbSearchMode.SelectedIndex switch
            {
                1 => RomSearchMode.Ascii,
                2 => RomSearchMode.Utf16Le,
                3 => RomSearchMode.Hex,
                _ => RomSearchMode.Auto,
            };

            int gen = ++_searchGen;
            var session = _session;
            var img = session.Image;
            _searchBusy = true;
            _bGlobalSearch.Enabled = false;
            SetSearchStatus($"Searching all modules for '{query}'…", Ui.Accent);
            UseWaitCursor = true;

            IReadOnlyList<RomSearchHit> hits;
            try
            {
                hits = await Task.Run(() => GlobalRomSearcher.Search(img, query, mode, maxHits: 250));
            }
            catch (Exception ex)
            {
                hits = Array.Empty<RomSearchHit>();
                if (!IsDisposed && !Disposing && gen == _searchGen)
                    SetSearchStatus("Search error: " + ex.Message, Ui.Critical);
            }
            finally
            {
                if (!IsDisposed && !Disposing)
                {
                    _searchBusy = false;
                    _bGlobalSearch.Enabled = _session != null;
                    UseWaitCursor = false;
                }
            }

            void RenderHits()
            {
                if (IsDisposed || Disposing || gen != _searchGen || _session != session) return;
                _gridSearchResults.Rows.Clear();
                foreach (var h in hits)
                {
                    string nodeLabel = string.IsNullOrWhiteSpace(h.ContainerLabel) || h.ContainerLabel == h.NodeName
                        ? h.NodeName
                        : $"{h.NodeName} ({h.ContainerLabel})";
                    int r = _gridSearchResults.Rows.Add(nodeLabel, h.MatchKind, $"+0x{h.PayloadOffset:X}", h.Preview);
                    var row = _gridSearchResults.Rows[r];
                    row.Tag = h;
                    row.Cells[1].Style.ForeColor = h.MatchKind.Contains("UTF", StringComparison.OrdinalIgnoreCase)
                        ? Ui.NodeCyan
                        : h.MatchKind.Contains("HEX", StringComparison.OrdinalIgnoreCase) ? Ui.Accent2 : Ui.Safe;
                }

                _cardResults.Subtitle = $"{hits.Count} hit(s) for \"{query}\" ({mode}) — click any hit to jump to the node and its hex offset";
                SetSearchStatus(hits.Count > 0
                    ? $"Found {hits.Count} hit(s) across ROM modules."
                    : $"No matches found for '{query}'.", hits.Count > 0 ? Ui.Safe : Ui.Warning);
                SetResultsVisible(true);
                StatusMessage?.Invoke($"Global ROM Search ({mode}): {hits.Count} hit(s) for '{query}'.");
            }

            if (IsDisposed || Disposing) return;
            if (InvokeRequired)
            {
                if (IsHandleCreated)
                {
                    try { BeginInvoke(RenderHits); }
                    catch (ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                }
            }
            else
            {
                RenderHits();
            }
        }
        catch { /* guard async void boundary */ }
    }

    private void JumpToSearchHit(RomSearchHit hit)
    {
        if (_session == null || IsDisposed || Disposing) return;
        TreeNode? found = FindTreeNodeById(_tree.Nodes, hit.NodeId);
        if (found == null && !string.IsNullOrEmpty(_search.Text))
        {
            _search.Text = "";
            PopulateTree();
            found = FindTreeNodeById(_tree.Nodes, hit.NodeId);
        }

        if (found?.Tag is FirmwareNode node)
        {
            if (!_chkShowDecompressed.Checked)
                _chkShowDecompressed.Checked = true;
            _tree.SelectedNode = found;
            found.EnsureVisible();
            ShowNode(node);
            _hexViewer.JumpToOffset(hit.PayloadOffset);
            StatusMessage?.Invoke($"Jumped to '{node.Name}' @ +0x{hit.PayloadOffset:X} ({hit.MatchKind}).");
        }
    }

    private static TreeNode? FindTreeNodeById(TreeNodeCollection nodes, string nodeId)
    {
        foreach (TreeNode tn in nodes)
        {
            if (tn.Tag is FirmwareNode fn && fn.Id.Equals(nodeId, StringComparison.OrdinalIgnoreCase))
                return tn;
            var child = FindTreeNodeById(tn.Nodes, nodeId);
            if (child != null) return child;
        }
        return null;
    }

    private static int FindEnclosingCompressedSectionOffset(FirmwareNode node)
    {
        var cur = node.Parent;
        while (cur != null)
        {
            if (cur.Kind == FirmwareNodeKind.FfsSection && cur.Codec != CodecId.None)
                return cur.Offset;
            cur = cur.Parent;
        }
        return -1;
    }

    private static string SanitizeFilename(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length > 48 ? clean[..48] : (clean.Length == 0 ? "node" : clean);
    }

    /// <summary>
    /// Polarity-safe UEFI FFS / DXE Driver (.efi -> .ffs w/ NX_COMPAT) / RAW Code-Cave insertion modal.
    /// </summary>
    private sealed class UefiInsertDialog : Form
    {
        private readonly StudioSession _session;
        private readonly ComboBox _cmbMode = new();
        private readonly ComboBox _cmbTargetFv = new();
        private readonly TextBox _txtFile = new();
        private readonly TextBox _txtGuid = new();
        private readonly TextBox _txtUiName = new();
        private readonly CheckBox _chkNx = new();
        private readonly CheckBox _chkAllDxe = new();
        private byte[]? _payloadBytes;

        public List<PatchOperation> BuiltOperations { get; } = new();
        public string Summary { get; private set; } = "";

        public UefiInsertDialog(StudioSession session, FirmwareNode? selectedNode)
        {
            _session = session;
            Text = "Insert UEFI FFS / DXE Driver / RAW Code Cave";
            ClientSize = new Size(660, 400);
            MinimumSize = new Size(600, 380);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            Ui.DarkForm(this);

            var header = UiDialogShell.Header("Insert UEFI module", "Wrap an .efi DXE driver, a RAW code-cave or an existing .ffs file into a firmware volume (polarity-safe).", "insert");
            var content = UiDialogShell.Content();

            var table = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 0,
                BackColor = Ui.Bg,
                Margin = Padding.Empty,
                Padding = Padding.Empty,
            };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110f));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

            void AddRow(string label, Control editor)
            {
                int r = table.RowCount;
                table.RowCount = r + 1;
                table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                table.Controls.Add(UiSetupUi.FieldLabel(label), 0, r);
                table.Controls.Add(editor, 1, r);
            }

            Ui.DarkCombo(_cmbMode);
            _cmbMode.Dock = DockStyle.Fill;
            _cmbMode.Margin = new Padding(0, 4, 0, 6);
            _cmbMode.Items.AddRange(["Wrap .EFI PE32 DXE Driver -> .FFS (sets NX_COMPAT)", "Wrap Binary as RAW Code-Cave .FFS (custom GUID)", "Insert Existing .FFS File (auto-fix polarity)"]);
            _cmbMode.SelectedIndex = 0;
            _cmbMode.AccessibleName = "Payload mode";
            AddRow("Payload mode", _cmbMode);

            Ui.DarkText(_txtFile);
            _txtFile.ReadOnly = true;
            _txtFile.AccessibleName = "Source file";
            int fh = _txtFile.PreferredHeight + 2;
            var fw = Ui.WrapFrame(_txtFile);
            fw.Size = new Size(360, fh);
            fw.Margin = new Padding(0, 4, 8, 4);
            var bBrowse = UiSetupUi.Secondary("Browse…");
            bBrowse.AccessibleName = "Browse for a source .efi, .ffs or raw payload";
            bBrowse.Click += (_, _) =>
            {
                using var dlg = new OpenFileDialog
                {
                    Title = "Select .efi, .ffs, or raw payload",
                    Filter = "UEFI Drivers / FFS (*.efi;*.ffs;*.bin)|*.efi;*.ffs;*.bin|All files (*.*)|*.*",
                    InitialDirectory = DialogDir.Pick(),
                };
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                if (!UiSafe.TryRun(this, null, "", "Open File Error",
                        $"Could not read '{Path.GetFileName(dlg.FileName)}':", () => File.ReadAllBytes(dlg.FileName), out byte[] payload))
                    return;
                _txtFile.Text = dlg.FileName;
                _payloadBytes = payload;
                string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
                if (ext == ".ffs") _cmbMode.SelectedIndex = 2;
                else if (ext == ".efi") _cmbMode.SelectedIndex = 0;
                if (string.IsNullOrWhiteSpace(_txtUiName.Text))
                    _txtUiName.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
            };
            var fileFlow = UiSetupUi.FieldFlow();
            fileFlow.WrapContents = false;
            fileFlow.Controls.AddRange([fw, bBrowse]);
            AddRow("Source file", fileFlow);

            Ui.DarkCombo(_cmbTargetFv);
            _cmbTargetFv.Dock = DockStyle.Fill;
            _cmbTargetFv.Margin = new Padding(0, 4, 0, 6);
            _cmbTargetFv.AccessibleName = "Target firmware volume";
            int selFvIdx = 0;
            for (int i = 0; i < session.FvFreeSpace.Count; i++)
            {
                var fv = session.FvFreeSpace[i];
                _cmbTargetFv.Items.Add(fv);
                if (selectedNode != null && fv.FvOffset == selectedNode.Offset) selFvIdx = i;
                else if (selFvIdx == 0 && fv.IsDxeCandidate) selFvIdx = i;
            }
            _cmbTargetFv.DisplayMember = nameof(FvFreeSpaceInfo.Description);
            if (_cmbTargetFv.Items.Count > 0) _cmbTargetFv.SelectedIndex = selFvIdx;
            AddRow("Target FV", _cmbTargetFv);

            Ui.DarkText(_txtGuid);
            _txtGuid.Font = Ui.MonoSmall;
            _txtGuid.Text = Guid.NewGuid().ToString().ToUpperInvariant();
            _txtGuid.AccessibleName = "File GUID";
            int gh = _txtGuid.PreferredHeight + 2;
            var gw = Ui.WrapFrame(_txtGuid);
            gw.Size = new Size(360, gh);
            gw.Margin = new Padding(0, 4, 8, 4);
            var bRand = UiSetupUi.Secondary("New GUID");
            bRand.AccessibleName = "Generate a new random GUID";
            bRand.Click += (_, _) => _txtGuid.Text = Guid.NewGuid().ToString().ToUpperInvariant();
            var guidFlow = UiSetupUi.FieldFlow();
            guidFlow.WrapContents = false;
            guidFlow.Controls.AddRange([gw, bRand]);
            AddRow("File GUID", guidFlow);

            Ui.DarkText(_txtUiName);
            _txtUiName.Dock = DockStyle.Fill;
            _txtUiName.Margin = new Padding(0, 4, 0, 6);
            _txtUiName.AccessibleName = "UI name";
            AddRow("UI name", _txtUiName);

            Ui.DarkCheck(_chkNx);
            _chkNx.Checked = true;
            _chkNx.Text = "Set PE32 IMAGE_DLLCHARACTERISTICS_NX_COMPAT (bit 8)";
            _chkNx.Margin = new Padding(0, 4, 0, 4);
            AddRow("", _chkNx);

            Ui.DarkCheck(_chkAllDxe);
            _chkAllDxe.Text = "Inject into ALL DXE FVs containing PciBus / CSMCORE (multi-FV boards)";
            _chkAllDxe.Margin = new Padding(0, 0, 0, 4);
            AddRow("", _chkAllDxe);

            content.Controls.Add(table);

            var footer = UiDialogShell.Footer(out var left, out var right);
            var bOk = UiSetupUi.Primary("Queue Insertion", "insert");
            bOk.AccessibleName = "Queue the module insertion";
            bOk.Click += (_, _) => BuildAndClose();
            var bCancel = UiSetupUi.Secondary("Cancel");
            bCancel.DialogResult = DialogResult.Cancel;
            bCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
            right.Controls.Add(bOk);
            right.Controls.Add(bCancel);
            AcceptButton = bOk;
            CancelButton = bCancel;

            Controls.Add(content);
            Controls.Add(footer);
            Controls.Add(header);
            content.BringToFront();
        }

        private void BuildAndClose()
        {
            if (_payloadBytes == null || _payloadBytes.Length == 0)
            {
                MessageBox.Show(this, "Choose a source file first.", "Missing File", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!Guid.TryParse(_txtGuid.Text.Trim(), out Guid guid))
            {
                MessageBox.Show(this, "Enter a valid GUID.", "Invalid GUID", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var targets = _chkAllDxe.Checked
                ? _session.FvFreeSpace.Where(v => v.IsDxeCandidate).ToList()
                : (_cmbTargetFv.SelectedItem is FvFreeSpaceInfo one ? [one] : new List<FvFreeSpaceInfo>());

            if (targets.Count == 0)
            {
                MessageBox.Show(this, "No target Firmware Volume available.", "No Target FV", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            foreach (var fv in targets)
            {
                byte[] ffs = _cmbMode.SelectedIndex switch
                {
                    0 => DxeFfsInjector.BuildDxeFfsFromPe32(guid, _payloadBytes, _txtUiName.Text.Trim(), emptyByte: fv.EmptyByte, ensureNxCompat: _chkNx.Checked),
                    1 => DxeFfsInjector.BuildRawCodeCaveFfs(guid, _payloadBytes, emptyByte: fv.EmptyByte),
                    _ => DxeFfsInjector.ApplyPolarityAndChecksum(_payloadBytes, fv.EmptyByte),
                };

                BuiltOperations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.InsertNode,
                    TargetSectionOffset = fv.SectionOffset,
                    Offset = fv.FvOffset,
                    NewBytes = ffs,
                    Description = $"Insert {Path.GetFileName(_txtFile.Text)} ({ffs.Length:N0} B, state=0x{fv.ExpectedStateByte:X2}) into {fv.Description}",
                });
            }

            Summary = $"Queued polarity-safe FFS insertion of '{Path.GetFileName(_txtFile.Text)}' into {targets.Count} FV(s).";
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
