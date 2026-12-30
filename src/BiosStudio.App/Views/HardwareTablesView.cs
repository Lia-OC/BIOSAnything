using System.Text;
using BiosStudio.App.Controls;
using BiosStudio.App.Session;
using BiosStudio.App.Theme;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Core.Containers;

namespace BiosStudio.App.Views;

/// <summary>
/// Tab 5: Hardware Tables Hub — 5 clean sub-tabs:
/// 1) CPU Microcode (Intel &amp; AMD) + Donor ROM Swap Planner
/// 2) PCI Option ROMs / GOP / VBIOS (raw + decompressed UEFI/Legacy modules!)
/// 3) ACPI Tables (SLIC / MSDM / DSDT / FACP ... raw + decompressed!)
/// 4) SMBIOS / DMI Strings (inline length-preserving editor, raw + decompressed `_AMIDMI_`!)
/// 5) Intel ME ($FPT / HAP / Region Swap) &amp; Discrete GPU VBIOS/GOP Inspector
/// v2 layout (design brief §4.5): page header, segmented pill tab strip, one card per tab with a themed grid
/// filling the card and a toolbar row; row selection drives the detail/editor bars as before.
/// </summary>
public sealed class HardwareTablesView : UserControl
{
    private StudioSession? _session;
    private int _subTab = -1;

    private readonly UiPageHeader _pageHeader = new();
    private readonly UiPillTabs _tabs = new();
    private readonly Panel _host = new();
    private readonly Panel[] _pages = new Panel[5];

    // Sub-tab 0: CPU Microcode
    private readonly UiCard _cardUcode = new();
    private readonly UiCard _cardDonor = new();
    private readonly DataGridView _gridUcode = new();
    private readonly TextBox _txtDonorPath = new();
    private readonly CheckBox _chkForceEra = new();
    private readonly UiButton _bUcodeExtract = new();
    private readonly UiButton _bDonorBrowse = new();
    private readonly UiButton _bUcodeApply = new();
    private readonly TextBox _txtUcodeReport = new();
    private MicrocodePlan? _currentUcodePlan;
    private int _currentUcodePlanGen = -1;
    private int _ucodeGen;
    private bool _ucodeBusy;
    private bool _pendingUcodeReplan;

    // Sub-tab 1: PCI Option ROMs
    private readonly DataGridView _gridOprom = new();
    private readonly UiButton _bOpromExtract = new();
    private readonly UiButton _bOpromFixCsum = new();
    private readonly UiButton _bOpromReplace = new();

    // Sub-tab 2: ACPI Tables
    private readonly DataGridView _gridAcpi = new();
    private readonly UiButton _bAcpiExtract = new();
    private readonly UiButton _bAcpiFixCsum = new();
    private readonly UiButton _bAcpiReplace = new();
    private readonly TextBox _txtAcpiOemId = new();
    private readonly TextBox _txtAcpiTableId = new();
    private readonly UiButton _bAcpiPatchOem = new();

    // Sub-tab 3: SMBIOS / DMI Strings
    private readonly DataGridView _gridSmbios = new();
    private readonly Label _lblDmiField = new();
    private readonly TextBox _txtDmiValue = new();
    private readonly Label _lblDmiCap = new();
    private readonly UiButton _bDmiQueue = new();

    // Sub-tab 4: Intel ME & Discrete GPU VBIOS
    private readonly UiCard _cardMe = new();
    private readonly Label _lblMeStatus = new();
    private readonly DataGridView _gridMe = new();
    private readonly UiButton _bMeExtract = new();
    private readonly UiButton _bMeReplace = new();
    private readonly UiButton _bMeHap = new();
    private readonly UiCard _cardGpu = new();
    private readonly Label _lblGpuStatus = new();
    private readonly DataGridView _gridGpu = new();
    private readonly UiButton _bGpuFixCsum = new();

    public event Action<string>? StatusMessage;

    public HardwareTablesView()
    {
        BackColor = Ui.Bg;
        Dock = DockStyle.Fill;
        BuildUi();
        SwitchSubTab(0);
    }

    public void Bind(StudioSession? session)
    {
        _session = session;
        _ucodeGen++;
        _currentUcodePlan = null;
        _currentUcodePlanGen = -1;
        _pendingUcodeReplan = false;
        // QC F4: a donor plan/apply from the previous ROM may still be awaiting Task.Run; the new session must
        // not inherit its busy flag / disabled buttons (the stale completion's finally is generation-guarded).
        _ucodeBusy = false;
        _bDonorBrowse.Enabled = true;
        _bUcodeApply.Enabled = false;
        _txtDonorPath.Text = "";
        _txtUcodeReport.Text = "Select a donor BIOS/UEFI ROM to plan safe Intel/AMD CPU microcode updates.";
        PopulateAllTables();
    }

    private void BuildUi()
    {
        var root = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Bg };

        _pageHeader.Title = "Hardware tables";
        _pageHeader.Subtitle = "CPU microcode, PCI option ROMs, ACPI tables, SMBIOS / DMI strings, Intel ME and GPU VBIOS.";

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

        // ---- Segmented pill tab strip ----
        var tabsHost = new Panel { Dock = DockStyle.Top, Height = 60, BackColor = Ui.Bg, Padding = new Padding(0, 0, 0, 12) };
        _tabs.Dock = DockStyle.Fill;
        _tabs.AccessibleName = "Hardware table sections";
        foreach (var title in new[] { "CPU Microcode", "PCI Option ROMs", "ACPI Tables", "SMBIOS / DMI", "Intel ME / GPU VBIOS" })
            _tabs.AddTab(title);
        _tabs.SelectedIndexChanged += (_, _) => SwitchSubTab(_tabs.SelectedIndex);
        tabsHost.Controls.Add(_tabs);

        _host.Dock = DockStyle.Fill;
        _host.BackColor = Ui.Bg;

        _pages[0] = BuildMicrocodePage();
        _pages[1] = BuildOptionRomPage();
        _pages[2] = BuildAcpiPage();
        _pages[3] = BuildSmbiosPage();
        _pages[4] = BuildMeAndGpuPage();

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
        if (_subTab == idx) return;
        _subTab = idx;
        for (int i = 0; i < _pages.Length; i++)
            _pages[i].Visible = i == idx;
        if (_tabs.SelectedIndex != idx) _tabs.SelectedIndex = idx;
    }

    private static Panel CardHost(UiCard card, Padding pad)
    {
        var host = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Bg, Padding = pad };
        card.Dock = DockStyle.Fill;
        host.Controls.Add(card);
        return host;
    }

    private static FlowLayoutPanel ToolbarFlow()
    {
        return new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Ui.Card,
            Padding = new Padding(0, 0, 0, 8),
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

    private static Panel ReportBox(TextBox tb, string accessibleName)
    {
        tb.Multiline = true;
        tb.ReadOnly = true;
        tb.ScrollBars = ScrollBars.Vertical;
        tb.WordWrap = true;
        tb.BackColor = Ui.Input;
        tb.ForeColor = Ui.Text;
        tb.BorderStyle = BorderStyle.None;
        tb.Font = Ui.MonoSmall;
        tb.Dock = DockStyle.Fill;
        tb.AccessibleName = accessibleName;
        var host = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Input, Padding = new Padding(8, 6, 8, 6) };
        host.Controls.Add(tb);
        return host;
    }

    private static void SetMutedStatus(Label lbl, string text)
    {
        lbl.Text = text;
        UiTip.Set(lbl, text);
    }

    /// <summary>Small muted status line docked at the top of a card body (ellipsised with full-text tooltip).</summary>
    private static Label MakeStatusLabel() => new()
    {
        Dock = DockStyle.Top,
        Height = 22,
        ForeColor = Ui.Muted,
        Font = Ui.SmallFont,
        AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft,
        UseMnemonic = false,
        Margin = Padding.Empty,
    };

    private static Panel StatusHost(Label lbl)
    {
        var host = new Panel { Dock = DockStyle.Top, Height = 26, BackColor = Ui.Card, Padding = new Padding(0, 0, 0, 4) };
        host.Controls.Add(lbl);
        return host;
    }

    // ---- Page 0: CPU Microcode ----
    private Panel BuildMicrocodePage()
    {
        var page = new Panel { BackColor = Ui.Bg };
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, BackColor = Ui.Bg, SplitterWidth = 8 };
        split.Panel1.BackColor = Ui.Bg;
        split.Panel2.BackColor = Ui.Bg;
        split.Panel1.Padding = new Padding(0, 0, 0, 8);
        split.Panel2.Padding = new Padding(0, 8, 0, 0);

        // Top card: microcode patch grid
        _cardUcode.Title = "CPU microcode patches";
        _cardUcode.Dock = DockStyle.Fill;
        _cardUcode.Subtitle = "Microcode patches found in this ROM and where each one lives";
        var ucBar = ToolbarFlow();
        BarButton(_bUcodeExtract, "Extract selected patch…", "extract", UiButtonVariant.Secondary,
            "Extract the selected CPU microcode patch to a binary file", ExtractSelectedMicrocode);
        ucBar.Controls.Add(_bUcodeExtract);

        Ui.DarkGrid(_gridUcode);
        _gridUcode.Dock = DockStyle.Fill;
        _gridUcode.AccessibleName = "CPU microcode patches";
        _gridUcode.Columns.Add(Ui.GridCol("Arch", 68));
        _gridUcode.Columns.Add(Ui.GridCol("CPUID", 96));
        _gridUcode.Columns.Add(Ui.GridCol("Revision", 96));
        _gridUcode.Columns.Add(Ui.GridCol("Date", 104));
        _gridUcode.Columns.Add(Ui.GridCol("Flags", 74));
        _gridUcode.Columns.Add(Ui.GridCol("Format", 120));
        _gridUcode.Columns.Add(Ui.GridCol("Size", 86));
        var colOff = Ui.GridCol("ROM Offset", 112);
        colOff.DefaultCellStyle.Font = Ui.MonoSmall;
        _gridUcode.Columns.Add(colOff);
        _gridUcode.Columns.Add(Ui.GridCol("Host / Location", 220, fill: true));

        _cardUcode.Content.Controls.Add(_gridUcode);
        _cardUcode.Content.Controls.Add(ucBar);
        _gridUcode.BringToFront();
        split.Panel1.Controls.Add(_cardUcode);

        // Bottom card: donor swap planner
        _cardDonor.Title = "Donor ROM microcode swap planner";
        _cardDonor.Dock = DockStyle.Fill;
        _cardDonor.Subtitle = "Plan safe Intel / AMD microcode updates from a donor firmware image";
        var donorBar = ToolbarFlow();
        Ui.DarkText(_txtDonorPath);
        _txtDonorPath.ReadOnly = true;
        _txtDonorPath.PlaceholderText = "Select donor ROM to scan for newer Intel/AMD microcode…";
        _txtDonorPath.AccessibleName = "Donor ROM path";
        int dh = _txtDonorPath.PreferredHeight + 2;
        var dwrap = Ui.WrapFrame(_txtDonorPath);
        dwrap.Size = new Size(320, dh);
        dwrap.Margin = new Padding(0, Math.Max(0, (34 - dh) / 2), 8, 4);

        BarButton(_bDonorBrowse, "Browse donor ROM…", null, UiButtonVariant.Secondary,
            "Choose a donor BIOS / UEFI ROM to scan for newer microcode", BrowseDonorRom);

        Ui.DarkCheck(_chkForceEra);
        _chkForceEra.Text = "Force era override (--force)";
        _chkForceEra.Margin = new Padding(2, 7, 10, 4);
        _chkForceEra.AccessibleName = "Force era override";
        UiTip.Set(_chkForceEra, "Allow microcode swaps across CPU-era mismatches (--force)");
        _chkForceEra.CheckedChanged += (_, _) =>
        {
            if (string.IsNullOrEmpty(_txtDonorPath.Text)) return;
            if (_ucodeBusy) { _pendingUcodeReplan = true; return; }
            PlanDonorSwapAsync(_txtDonorPath.Text);
        };

        BarButton(_bUcodeApply, "Apply microcode plan…", "bolt", UiButtonVariant.Primary,
            "Apply the planned microcode swaps to the image and save a new ROM", ApplyMicrocodePlanAsync);
        _bUcodeApply.Enabled = false;

        donorBar.Controls.AddRange([dwrap, _bDonorBrowse, _chkForceEra, _bUcodeApply]);

        _cardDonor.Content.Controls.Add(ReportBox(_txtUcodeReport, "Microcode swap plan report"));
        _cardDonor.Content.Controls.Add(donorBar);
        split.Panel2.Controls.Add(_cardDonor);

        UiSetupUi.InitSplit(split, 140, 160, 0.54, horizontal: true);
        page.Controls.Add(split);
        return page;
    }

    // ---- Page 1: PCI Option ROMs ----
    private Panel BuildOptionRomPage()
    {
        var page = new Panel { BackColor = Ui.Bg };
        var card = new UiCard { Title = "PCI option ROMs", Subtitle = "Option ROMs, GOP drivers and VBIOS modules found in this ROM" };
        var bar = ToolbarFlow();
        BarButton(_bOpromExtract, "Extract option ROM…", "extract", UiButtonVariant.Secondary,
            "Extract the selected PCI option ROM to a file", ExtractSelectedOprom);
        BarButton(_bOpromFixCsum, "Repair checksum", null, UiButtonVariant.Secondary,
            "Repair the checksum of the selected option ROM (queued)", RepairSelectedOpromChecksum);
        BarButton(_bOpromReplace, "Replace option ROM…", "replace", UiButtonVariant.Primary,
            "Replace the selected option ROM with a file (queued)", ReplaceSelectedOprom);
        bar.Controls.AddRange([_bOpromExtract, _bOpromFixCsum, _bOpromReplace]);

        Ui.DarkGrid(_gridOprom);
        _gridOprom.Dock = DockStyle.Fill;
        _gridOprom.AccessibleName = "PCI option ROMs";
        _gridOprom.Columns.Add(Ui.GridCol("Source Module", 180));
        var colOff = Ui.GridCol("Offset", 96);
        colOff.DefaultCellStyle.Font = Ui.MonoSmall;
        _gridOprom.Columns.Add(colOff);
        _gridOprom.Columns.Add(Ui.GridCol("Vendor:Device", 108));
        _gridOprom.Columns.Add(Ui.GridCol("Class Code", 90));
        _gridOprom.Columns.Add(Ui.GridCol("Type", 140));
        _gridOprom.Columns.Add(Ui.GridCol("Code Rev", 80));
        _gridOprom.Columns.Add(Ui.GridCol("Size", 88));
        _gridOprom.Columns.Add(Ui.GridCol("Checksum", 86, fill: true));

        card.Content.Controls.Add(_gridOprom);
        card.Content.Controls.Add(bar);
        _gridOprom.BringToFront();

        page.Controls.Add(CardHost(card, Padding.Empty));
        return page;
    }

    // ---- Page 2: ACPI Tables ----
    private Panel BuildAcpiPage()
    {
        var page = new Panel { BackColor = Ui.Bg };
        var card = new UiCard { Title = "ACPI tables", Subtitle = "ACPI tables (SLIC / MSDM / DSDT / FACP …) — select a row to edit its OEM IDs" };
        var bar = ToolbarFlow();
        BarButton(_bAcpiExtract, "Extract table…", "extract", UiButtonVariant.Secondary,
            "Extract the selected ACPI table to a file", ExtractSelectedAcpi);
        BarButton(_bAcpiFixCsum, "Repair checksum", null, UiButtonVariant.Secondary,
            "Repair the checksum of the selected ACPI table (queued)", RepairSelectedAcpiChecksum);
        BarButton(_bAcpiReplace, "Replace table…", "replace", UiButtonVariant.Secondary,
            "Replace the selected ACPI table with a file (queued)", ReplaceSelectedAcpi);

        Ui.DarkText(_txtAcpiOemId);
        _txtAcpiOemId.MaxLength = 6;
        _txtAcpiOemId.PlaceholderText = "OEM ID (6)";
        _txtAcpiOemId.AccessibleName = "ACPI OEM ID";
        var oemWrap = Ui.WrapFrame(_txtAcpiOemId);
        oemWrap.Size = new Size(88, _txtAcpiOemId.PreferredHeight + 2);
        oemWrap.Margin = new Padding(8, 3, 4, 4);

        Ui.DarkText(_txtAcpiTableId);
        _txtAcpiTableId.MaxLength = 8;
        _txtAcpiTableId.PlaceholderText = "Table ID (8)";
        _txtAcpiTableId.AccessibleName = "ACPI OEM table ID";
        var tblWrap = Ui.WrapFrame(_txtAcpiTableId);
        tblWrap.Size = new Size(106, _txtAcpiTableId.PreferredHeight + 2);
        tblWrap.Margin = new Padding(0, 3, 8, 4);

        BarButton(_bAcpiPatchOem, "Patch OEM IDs", "edit", UiButtonVariant.Secondary,
            "Patch the OEM ID / OEM table ID of the selected ACPI table (queued)", PatchSelectedAcpiOem);

        bar.Controls.AddRange([_bAcpiExtract, _bAcpiFixCsum, _bAcpiReplace, oemWrap, tblWrap, _bAcpiPatchOem]);

        Ui.DarkGrid(_gridAcpi);
        _gridAcpi.Dock = DockStyle.Fill;
        _gridAcpi.AccessibleName = "ACPI tables";
        _gridAcpi.Columns.Add(Ui.GridCol("Signature", 76));
        _gridAcpi.Columns.Add(Ui.GridCol("Source Module", 170));
        var colOff = Ui.GridCol("Offset", 94);
        colOff.DefaultCellStyle.Font = Ui.MonoSmall;
        _gridAcpi.Columns.Add(colOff);
        _gridAcpi.Columns.Add(Ui.GridCol("Length", 78));
        _gridAcpi.Columns.Add(Ui.GridCol("OEM ID", 78));
        _gridAcpi.Columns.Add(Ui.GridCol("OEM Table ID", 104));
        _gridAcpi.Columns.Add(Ui.GridCol("Checksum", 76));
        _gridAcpi.Columns.Add(Ui.GridCol("Details (SLIC / MSDM / Creator)", 220, fill: true));
        _gridAcpi.SelectionChanged += (_, _) =>
        {
            if (SelectedAcpiItem is { } item)
            {
                _txtAcpiOemId.Text = item.Entry.OemId;
                _txtAcpiTableId.Text = item.Entry.OemTableId;
            }
        };

        card.Content.Controls.Add(_gridAcpi);
        card.Content.Controls.Add(bar);
        _gridAcpi.BringToFront();

        page.Controls.Add(CardHost(card, Padding.Empty));
        return page;
    }

    // ---- Page 3: SMBIOS / DMI Strings ----
    private Panel BuildSmbiosPage()
    {
        var page = new Panel { BackColor = Ui.Bg };
        var card = new UiCard { Title = "SMBIOS / DMI strings", Subtitle = "Select a string row, edit its value in place (length-preserving) and queue the DMI edit" };

        var editBar = new FlowLayoutPanel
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

        _lblDmiField.AutoSize = true;
        _lblDmiField.ForeColor = Ui.TextHi;
        _lblDmiField.Font = Ui.NameFont;
        _lblDmiField.Margin = new Padding(0, 7, 10, 4);
        _lblDmiField.UseMnemonic = false;
        _lblDmiField.Text = "Select a DMI string:";

        Ui.DarkText(_txtDmiValue);
        _txtDmiValue.Font = Ui.MonoSmall;
        _txtDmiValue.AccessibleName = "New DMI string value";
        int vh = _txtDmiValue.PreferredHeight + 2;
        var valWrap = Ui.WrapFrame(_txtDmiValue);
        valWrap.Size = new Size(320, vh);
        valWrap.Margin = new Padding(0, Math.Max(0, (34 - vh) / 2), 10, 4);
        _txtDmiValue.TextChanged += (_, _) => UpdateDmiCapacityLabel();

        _lblDmiCap.AutoSize = true;
        _lblDmiCap.ForeColor = Ui.Muted;
        _lblDmiCap.Font = Ui.MonoSmall;
        _lblDmiCap.Margin = new Padding(0, 8, 14, 4);
        _lblDmiCap.Text = "0 / 0 B";

        BarButton(_bDmiQueue, "Queue in-place DMI edit", "bolt", UiButtonVariant.Primary,
            "Queue the length-preserving DMI string edit", QueueSmbiosEdit);

        editBar.Controls.AddRange([_lblDmiField, valWrap, _lblDmiCap, _bDmiQueue]);

        Ui.DarkGrid(_gridSmbios);
        _gridSmbios.Dock = DockStyle.Fill;
        _gridSmbios.AccessibleName = "SMBIOS / DMI strings";
        _gridSmbios.Columns.Add(Ui.GridCol("Source Module", 156));
        _gridSmbios.Columns.Add(Ui.GridCol("SMBIOS Type", 168));
        _gridSmbios.Columns.Add(Ui.GridCol("Field Name", 132));
        var colOff = Ui.GridCol("Offset", 94);
        colOff.DefaultCellStyle.Font = Ui.MonoSmall;
        _gridSmbios.Columns.Add(colOff);
        _gridSmbios.Columns.Add(Ui.GridCol("Capacity", 76));
        _gridSmbios.Columns.Add(Ui.GridCol("Current Value", 240, fill: true));
        _gridSmbios.SelectionChanged += (_, _) => OnSmbiosSelected();

        card.Content.Controls.Add(_gridSmbios);
        card.Content.Controls.Add(editBar);
        _gridSmbios.BringToFront();

        page.Controls.Add(CardHost(card, Padding.Empty));
        return page;
    }

    // ---- Page 4: Intel ME ($FPT / HAP) & Discrete GPU VBIOS / GOP ----
    private Panel BuildMeAndGpuPage()
    {
        var page = new Panel { BackColor = Ui.Bg };
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, BackColor = Ui.Bg, SplitterWidth = 8 };
        split.Panel1.BackColor = Ui.Bg;
        split.Panel2.BackColor = Ui.Bg;
        split.Panel1.Padding = new Padding(0, 0, 0, 8);
        split.Panel2.Padding = new Padding(0, 8, 0, 0);

        // Top card: Intel ME / AMD APCB
        _cardMe.Title = "Intel ME / CSME $FPT partitions";
        _cardMe.Dock = DockStyle.Fill;
        _lblMeStatus.Text = "";
        var meBar = ToolbarFlow();
        BarButton(_bMeExtract, "Extract ME region…", "extract", UiButtonVariant.Secondary,
            "Extract the Intel ME / CSME region to a file", ExtractMeRegion);
        BarButton(_bMeReplace, "Replace ME region…", "replace", UiButtonVariant.Primary,
            "Replace the Intel ME / CSME region with a file (queued)", ReplaceMeRegion);
        BarButton(_bMeHap, "Toggle HAP / AltMeDisable", "bolt", UiButtonVariant.Secondary,
            "Toggle the Intel IFD HAP / AltMeDisable flag (queued)", ToggleMeHap);
        meBar.Controls.AddRange([_bMeExtract, _bMeReplace, _bMeHap]);

        Ui.DarkGrid(_gridMe);
        _gridMe.Dock = DockStyle.Fill;
        _gridMe.AccessibleName = "Intel ME / AMD APCB partitions";
        _gridMe.Columns.Add(Ui.GridCol("Partition", 96));
        _gridMe.Columns.Add(Ui.GridCol("Owner", 90));
        var colOff = Ui.GridCol("Offset (Rel)", 108);
        colOff.DefaultCellStyle.Font = Ui.MonoSmall;
        _gridMe.Columns.Add(colOff);
        _gridMe.Columns.Add(Ui.GridCol("Length", 104));
        _gridMe.Columns.Add(Ui.GridCol("Kind", 88));
        _gridMe.Columns.Add(Ui.GridCol("Flags", 120, fill: true));

        _cardMe.Content.Controls.Add(_gridMe);
        _cardMe.Content.Controls.Add(meBar);
        _cardMe.Content.Controls.Add(StatusHost(_lblMeStatus));
        _gridMe.BringToFront();
        split.Panel1.Controls.Add(_cardMe);

        // Bottom card: Discrete GPU VBIOS / GOP
        _cardGpu.Title = "Discrete GPU VBIOS / UEFI GOP";
        _cardGpu.Dock = DockStyle.Fill;
        _lblGpuStatus.Text = "";
        var gpuBar = ToolbarFlow();
        BarButton(_bGpuFixCsum, "Repair selected GPU VBIOS checksum", "bolt", UiButtonVariant.Primary,
            "Repair the checksum of the selected GPU VBIOS image (queued)", RepairSelectedGpuVbiosChecksum);
        gpuBar.Controls.Add(_bGpuFixCsum);

        Ui.DarkGrid(_gridGpu);
        _gridGpu.Dock = DockStyle.Fill;
        _gridGpu.AccessibleName = "Discrete GPU VBIOS images";
        _gridGpu.Columns.Add(Ui.GridCol("#", 44));
        var gpuOff = Ui.GridCol("Offset", 96);
        gpuOff.DefaultCellStyle.Font = Ui.MonoSmall;
        _gridGpu.Columns.Add(gpuOff);
        _gridGpu.Columns.Add(Ui.GridCol("Vendor:Device", 110));
        _gridGpu.Columns.Add(Ui.GridCol("Code Type", 140));
        _gridGpu.Columns.Add(Ui.GridCol("Size", 92));
        _gridGpu.Columns.Add(Ui.GridCol("NPDS / NPDE", 108));
        _gridGpu.Columns.Add(Ui.GridCol("Csum Offset", 94));
        _gridGpu.Columns.Add(Ui.GridCol("Checksum", 90, fill: true));

        _cardGpu.Content.Controls.Add(_gridGpu);
        _cardGpu.Content.Controls.Add(gpuBar);
        _cardGpu.Content.Controls.Add(StatusHost(_lblGpuStatus));
        _gridGpu.BringToFront();
        split.Panel2.Controls.Add(_cardGpu);

        UiSetupUi.InitSplit(split, 140, 160, 0.52, horizontal: true);
        page.Controls.Add(split);
        return page;
    }

    private void PopulateAllTables()
    {
        _gridUcode.Rows.Clear();
        _gridOprom.Rows.Clear();
        _gridAcpi.Rows.Clear();
        _gridSmbios.Rows.Clear();
        _gridMe.Rows.Clear();
        _gridGpu.Rows.Clear();

        if (_session == null) return;

        // 1. Microcode
        foreach (var m in _session.Microcodes)
        {
            string cpuStr = m.CoveredCpuIds.Length > 1
                ? $"0x{m.PrimaryCpuId:X} (+{m.CoveredCpuIds.Length - 1})"
                : $"0x{m.PrimaryCpuId:X}";
            int r = _gridUcode.Rows.Add(
                m.Arch.ToString(),
                cpuStr,
                $"0x{m.Revision:X}",
                m.DateDisplay,
                $"0x{m.PlatformFlags:X2}",
                m.Format,
                $"{m.TotalSize:N0} B",
                m.RomOffset >= 0 ? $"0x{m.RomOffset:X8}" : "Compressed",
                m.LocationDescription);
            _gridUcode.Rows[r].Tag = m;
        }
        _tabs.SetTabText(0, $"CPU Microcode ({_session.Microcodes.Count})");

        // 2. Option ROMs
        foreach (var item in _session.OptionRoms)
        {
            var o = item.Entry;
            int r = _gridOprom.Rows.Add(
                item.SourceLocation,
                $"0x{o.Offset:X8}",
                $"{o.VendorId:X4}:{o.DeviceId:X4}",
                $"0x{o.ClassCode:X6}",
                o.CodeTypeName,
                $"0x{o.CodeRevision:X4}",
                $"{o.TotalSize:N0} B",
                o.ChecksumValid ? "OK" : "BAD");
            _gridOprom.Rows[r].Tag = item;
            _gridOprom.Rows[r].Cells[7].Style.ForeColor = o.ChecksumValid ? Ui.Safe : Ui.NodeRed;
        }
        _tabs.SetTabText(1, $"Option ROMs ({_session.OptionRoms.Count})");

        // 3. ACPI Tables
        foreach (var item in _session.AcpiTables)
        {
            var t = item.Entry;
            string extra = t.Slic != null
                ? $"SLIC v{t.Slic.SlicVersion:X} {t.Slic.MarkerOemId}/{t.Slic.MarkerOemTableId} ({t.Slic.WindowsFlag})"
                : t.Msdm != null
                    ? $"MSDM Key: {t.Msdm.ProductKey}"
                    : t.Pmem != null
                        ? $"PMEM {t.Pmem.TableKind} ({t.Pmem.SubStructureCount}): {t.Pmem.Summary}"
                        : $"Creator: {t.CreatorId} (0x{t.CreatorRevision:X})";
            int r = _gridAcpi.Rows.Add(
                t.Signature,
                item.SourceLocation,
                $"0x{t.Offset:X8}",
                $"{t.Length:N0} B",
                t.OemId,
                t.OemTableId,
                t.ChecksumValid ? "OK" : "BAD",
                extra);
            _gridAcpi.Rows[r].Tag = item;
            _gridAcpi.Rows[r].Cells[6].Style.ForeColor = t.ChecksumValid ? Ui.Safe : Ui.NodeRed;
        }
        _tabs.SetTabText(2, $"ACPI Tables ({_session.AcpiTables.Count})");

        // 4. SMBIOS / DMI
        int dmiRows = 0;
        foreach (var item in _session.SmbiosStructures)
        {
            var st = item.Entry;
            foreach (var str in st.Strings)
            {
                int r = _gridSmbios.Rows.Add(
                    item.SourceLocation,
                    $"Type {st.Type} — {st.TypeName}",
                    str.FieldName,
                    $"0x{str.Offset:X8}",
                    $"{str.ByteLength} B",
                    str.Value);
                _gridSmbios.Rows[r].Tag = (str, item);
                dmiRows++;
            }
        }
        _tabs.SetTabText(3, $"SMBIOS / DMI ({dmiRows})");

        // 5. Intel ME / AMD APCB & Discrete GPU VBIOS
        var me = _session.IntelMe;
        var apcb = _session.AmdApcb;
        bool hasIfd = _session.Detection.IntelIfd != null;
        _bMeExtract.Enabled = me != null && hasIfd;
        _bMeReplace.Enabled = me != null && hasIfd;
        _bMeHap.Enabled = hasIfd;

        if (me != null)
        {
            _cardMe.Title = "Intel ME / CSME $FPT partitions";
            SetMutedStatus(_lblMeStatus, $"v{me.VersionString} • {me.SkuHint} • Region 0x{me.RegionOffset:X} ({me.RegionLength:N0} B) • $FPT Csum={(me.FptChecksumValid ? "OK" : "BAD")} • HAP={me.HapOrMeAltDisable?.ToString() ?? "?"}");
            foreach (var p in me.Partitions)
            {
                _gridMe.Rows.Add(
                    p.Name,
                    p.Owner,
                    $"0x{p.Offset:X8}",
                    $"{p.Length:N0} B",
                    p.IsCodePartition ? "Code" : "Data",
                    $"0x{p.Flags:X8}");
            }
        }
        else if (apcb is { HasApcb: true })
        {
            _cardMe.Title = "AMD APCB memory-training blocks ($BHD 0x60 / 0x68)";
            SetMutedStatus(_lblMeStatus, $"{apcb.Blocks.Count} block(s) • {apcb.TotalGroups} group(s) • {apcb.TotalTokens} token(s) ({apcb.TotalKnownMemoryTokens} mem-training) • Csum={(apcb.AllChecksumsValid ? "OK" : "BAD")}");
            foreach (var b in apcb.Blocks)
            {
                int r = _gridMe.Rows.Add(
                    b.Source,
                    b.DirectoryType.HasValue ? $"0x{b.DirectoryType.Value:X2}" : "Scan",
                    $"0x{b.FileOffset:X8}",
                    $"{b.TotalSize:N0} B",
                    $"v0x{b.Version:X} • {b.Groups.Count} grp / {b.MemoryTokenCount} mem",
                    b.ChecksumValid ? "Csum OK" : "Csum BAD");
                _gridMe.Rows[r].Cells[5].Style.ForeColor = b.ChecksumValid ? Ui.Safe : Ui.NodeRed;
            }
        }
        else
        {
            _cardMe.Title = "Intel ME / CSME $FPT & AMD APCB";
            SetMutedStatus(_lblMeStatus, "No Intel ME $FPT or AMD APCB blocks detected");
        }

        var gpu = _session.GpuVbios;
        _bGpuFixCsum.Enabled = gpu != null && gpu.Images.Count > 0;
        if (gpu != null)
        {
            SetMutedStatus(_lblGpuStatus, $"{gpu.VendorName} {gpu.VendorId:X4}:{gpu.DeviceId:X4} • {gpu.Images.Count} image(s) • NVGI IFR={gpu.HasNvidiaIfrHeader} • UEFI GOP={gpu.HasUefiGop}");
            foreach (var img in gpu.Images)
            {
                string nvFlags = (img.HasNpds ? "NPDS " : "") + (img.HasNpde ? $"NPDE(0x{img.NpdeIndicator:X2})" : "");
                int r = _gridGpu.Rows.Add(
                    img.Index.ToString(),
                    $"0x{img.Offset:X8}",
                    $"{img.VendorId:X4}:{img.DeviceId:X4}",
                    img.CodeTypeName + (img.IsSpecialVnImage ? " [VN]" : ""),
                    $"{img.TotalSize:N0} B",
                    string.IsNullOrWhiteSpace(nvFlags) ? "—" : nvFlags.Trim(),
                    $"+0x{img.ChecksumOffset:X}",
                    img.ChecksumValid ? "OK" : "BAD");
                _gridGpu.Rows[r].Tag = img;
                _gridGpu.Rows[r].Cells[7].Style.ForeColor = img.ChecksumValid ? Ui.Safe : Ui.NodeRed;
            }
        }
        else
        {
            SetMutedStatus(_lblGpuStatus, "Not a standalone discrete GPU VBIOS image");
        }

        _tabs.SetTabText(4, me != null
            ? $"ME ({me.Partitions.Count}) / GPU ({gpu?.Images.Count ?? 0})"
            : apcb is { HasApcb: true }
                ? $"APCB ({apcb.Blocks.Count}) / GPU ({gpu?.Images.Count ?? 0})"
                : $"ME (0) / GPU ({gpu?.Images.Count ?? 0})");
    }

    // ---- Microcode Actions ----
    private void ExtractSelectedMicrocode()
    {
        if (_gridUcode.SelectedRows.Count == 0 || _gridUcode.SelectedRows[0].Tag is not MicrocodeEntry m) return;
        if (m.RawBytes.Length == 0) { StatusMessage?.Invoke("Selected microcode entry has no raw bytes available."); return; }

        using var dlg = new SaveFileDialog
        {
            Title = "Extract CPU Microcode Patch",
            FileName = $"ucode_{m.Arch}_cpuid{m.PrimaryCpuId:X}_rev{m.Revision:X}.bin",
            Filter = "Microcode Binary (*.bin)|*.bin|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (!UiSafe.TryRun(this, StatusMessage, "Extract failed: ", "Extract Microcode Error",
                $"Could not write '{Path.GetFileName(dlg.FileName)}':", () => File.WriteAllBytes(dlg.FileName, m.RawBytes)))
            return;
        StatusMessage?.Invoke($"Extracted {m.RawBytes.Length:N0} B microcode patch (CPUID 0x{m.PrimaryCpuId:X}, Rev 0x{m.Revision:X}).");
    }

    private void BrowseDonorRom()
    {
        if (_session == null) return;
        using var dlg = new OpenFileDialog
        {
            Title = "Select Donor BIOS / UEFI ROM for Microcode Updates",
            Filter = "All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _txtDonorPath.Text = dlg.FileName;
        PlanDonorSwapAsync(dlg.FileName);
    }

    private async void PlanDonorSwapAsync(string donorPath)
    {
        var session = _session;
        if (_ucodeBusy || session == null || session.MicrocodeEngine is not { } ucodeEng) return;
        int gen = _ucodeGen;
        _ucodeBusy = true;
        _pendingUcodeReplan = false;
        _bDonorBrowse.Enabled = false;
        _bUcodeApply.Enabled = false;
        _currentUcodePlan = null;
        _currentUcodePlanGen = -1;
        bool force = _chkForceEra.Checked;
        var targetImg = session.Image;
        _txtUcodeReport.Text = $"Scanning donor ROM '{Path.GetFileName(donorPath)}' and planning microcode swaps…";

        try
        {
            var plan = await Task.Run(() =>
            {
                var donorSession = StudioSession.LoadFromFile(donorPath);
                return ucodeEng.PlanSwap(targetImg, donorSession.Microcodes, forceEraMismatch: force);
            });
            if (IsDisposed || Disposing || gen != _ucodeGen || !ReferenceEquals(_session, session)) return;

            _currentUcodePlan = plan;
            _currentUcodePlanGen = gen;
            var sb = new StringBuilder();
            sb.AppendLine($"=== MICROCODE SWAP PLAN: {session.FileName} <- {Path.GetFileName(donorPath)} ===");
            sb.AppendLine($"Era Verdict: {plan.EraVerdict} (Compatible={plan.EraCompatible}, Force={plan.ForceOverride})");
            if (plan.SharedCpuFamilies.Count > 0)
                sb.AppendLine($"Shared Families: {string.Join(", ", plan.SharedCpuFamilies)}");
            sb.AppendLine($"Planned Swaps: {plan.SwapCount}  |  Total Evaluated: {plan.Actions.Count}");
            sb.AppendLine();

            foreach (var act in plan.Actions)
            {
                string tgt = act.Target != null ? $"CPUID 0x{act.Target.PrimaryCpuId:X} Rev 0x{act.Target.Revision:X}" : "(none)";
                string rep = act.Replacement != null ? $" -> Rev 0x{act.Replacement.Revision:X} ({act.Replacement.DateDisplay})" : "";
                sb.AppendLine($"  [{act.Decision,-15}] {tgt}{rep}  | {act.Reason}");
            }
            if (plan.ReportLines.Count > 0)
            {
                sb.AppendLine();
                foreach (var l in plan.ReportLines) sb.AppendLine("  " + l);
            }
            if (plan.Warnings.Count > 0)
            {
                sb.AppendLine();
                foreach (var w in plan.Warnings) sb.AppendLine("  ! " + w);
            }

            _txtUcodeReport.Text = sb.ToString();
            _bUcodeApply.Enabled = !plan.IsNoOp;
            StatusMessage?.Invoke(plan.IsNoOp
                ? "Microcode plan is a no-op (no newer covering patches found in donor)."
                : $"Microcode plan ready: {plan.SwapCount} swap(s) available.");
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing && gen == _ucodeGen && ReferenceEquals(_session, session))
            {
                _txtUcodeReport.Text = $"Microcode planning failed:\r\n{ex.Message}";
                StatusMessage?.Invoke("Microcode plan failed: " + ex.Message);
            }
        }
        finally
        {
            if (!IsDisposed && !Disposing && gen == _ucodeGen && ReferenceEquals(_session, session))
            {
                _ucodeBusy = false;
                _bDonorBrowse.Enabled = true;
                // A force-era toggle during a busy run must re-plan with the new setting instead of being dropped.
                if (_pendingUcodeReplan)
                {
                    _pendingUcodeReplan = false;
                    if (!string.IsNullOrEmpty(_txtDonorPath.Text))
                        PlanDonorSwapAsync(_txtDonorPath.Text);
                }
            }
        }
    }

    private async void ApplyMicrocodePlanAsync()
    {
        var session = _session;
        if (_ucodeBusy || session == null || session.MicrocodeEngine is not { } ucodeEng || _currentUcodePlan == null) return;
        if (_currentUcodePlanGen != _ucodeGen)
        {
            _currentUcodePlan = null;
            _bUcodeApply.Enabled = false;
            return;
        }
        int gen = _ucodeGen;
        _ucodeBusy = true;
        _bUcodeApply.Enabled = false;
        var targetImg = session.Image;
        var plan = _currentUcodePlan;
        StatusMessage?.Invoke("Applying microcode swap plan & verifying…");

        try
        {
            var res = await Task.Run(() => ucodeEng.ApplyPlan(targetImg, plan));
            if (IsDisposed || Disposing || gen != _ucodeGen || !ReferenceEquals(_session, session)) return;
            if (!res.Success)
            {
                MessageBox.Show(this, res.Error ?? "Microcode apply failed.", "Microcode Swap Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                StatusMessage?.Invoke("Microcode apply failed: " + res.Error);
                return;
            }

            using var dlg = new SaveFileDialog
            {
                Title = "Save Microcode-Updated ROM",
                FileName = DialogDir.DefaultOutputName(session.FilePath, ".ucode.rom"),
                Filter = "BIOS/ROM (*.rom;*.bin)|*.rom;*.bin|All files (*.*)|*.*",
                InitialDirectory = DialogDir.Pick(),
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            if (IsDisposed || Disposing || gen != _ucodeGen || !ReferenceEquals(_session, session)) return;

            if (!UiSafe.TryRun(this, StatusMessage, "Microcode apply failed: ", "Microcode Swap Error",
                    $"Could not write '{Path.GetFileName(dlg.FileName)}':", () => File.WriteAllBytes(dlg.FileName, res.OutputBytes)))
                return;
            StatusMessage?.Invoke($"Saved microcode-updated ROM ({res.OutputBytes.Length:N0} B) to {Path.GetFileName(dlg.FileName)}: {res.Summary}");
            MessageBox.Show(this, $"{res.Summary}\n\nWritten to:\n{dlg.FileName}", "Microcode Swap Complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing && gen == _ucodeGen && ReferenceEquals(_session, session))
            {
                StatusMessage?.Invoke("Microcode apply failed: " + ex.Message);
                try
                {
                    MessageBox.Show(this, "Microcode swap apply failed:" + Environment.NewLine + Environment.NewLine + ex.Message,
                        "Microcode Swap Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                catch { /* owner torn down */ }
            }
        }
        finally
        {
            if (!IsDisposed && !Disposing && gen == _ucodeGen && ReferenceEquals(_session, session))
            {
                _ucodeBusy = false;
                _bUcodeApply.Enabled = _currentUcodePlan != null && _currentUcodePlanGen == _ucodeGen && !_currentUcodePlan.IsNoOp;
            }
        }
    }

    // ---- Helper to read the buffer backing a ScannedTableItem ----
    private byte[]? ReadSourceBuffer<T>(ScannedTableItem<T> item)
    {
        if (_session == null) return null;
        if (item.IsInRawFlash || item.SourceNode == null) return _session.Image.RawBytes;
        return _session.Image.ReadNodePayload(item.SourceNode, decompressed: true);
    }

    private void QueueTablePayloadMutation<T>(ScannedTableItem<T> item, byte[] origBuf, byte[] patchedBuf, int relOffset, int length, string category, string desc)
    {
        if (_session == null) return;
        if (item.IsInRawFlash || item.SourceNode == null)
        {
            _session.QueueOperation(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                TargetSectionOffset = -1,
                Offset = relOffset,
                PreviousBytes = origBuf.AsSpan(relOffset, length).ToArray(),
                NewBytes = patchedBuf.AsSpan(relOffset, length).ToArray(),
                Description = desc,
            }, category);
        }
        else if (item.SourceNode.Kind == FirmwareNodeKind.FfsSection && item.SourceNode.Codec != CodecId.None)
        {
            _session.QueueOperation(new PatchOperation
            {
                Kind = PatchOperationKind.ReplaceSectionContent,
                TargetNodeId = item.SourceNode.Id,
                TargetSectionOffset = item.SourceNode.Offset,
                Offset = 0,
                PreviousBytes = origBuf,
                NewBytes = patchedBuf,
                Description = desc,
            }, category);
        }
        else
        {
            _session.QueueOperation(new PatchOperation
            {
                Kind = PatchOperationKind.ReplaceNode,
                TargetNodeId = item.SourceNode.Id,
                TargetSectionOffset = -1,
                Offset = item.SourceNode.Offset,
                PreviousBytes = origBuf,
                NewBytes = patchedBuf,
                Description = desc,
            }, category);
        }
    }

    // ---- Option ROM Actions ----
    private ScannedTableItem<OptionRomEntry>? SelectedOpromItem =>
        _gridOprom.SelectedRows.Count > 0 ? _gridOprom.SelectedRows[0].Tag as ScannedTableItem<OptionRomEntry> : null;

    private void ExtractSelectedOprom()
    {
        if (SelectedOpromItem is not { } item) return;
        byte[]? buf = ReadSourceBuffer(item);
        if (buf == null) return;
        var o = item.Entry;
        byte[] bytes = OptionRomParser.Extract(buf, o);
        using var dlg = new SaveFileDialog
        {
            Title = "Extract PCI Option ROM",
            FileName = $"oprom_{o.VendorId:X4}_{o.DeviceId:X4}_0x{o.Offset:X}.rom",
            Filter = "Option ROM (*.rom;*.bin)|*.rom;*.bin|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (!UiSafe.TryRun(this, StatusMessage, "Extract failed: ", "Extract Option ROM Error",
                $"Could not write '{Path.GetFileName(dlg.FileName)}':", () => File.WriteAllBytes(dlg.FileName, bytes)))
            return;
        StatusMessage?.Invoke($"Extracted Option ROM {o.DisplayId} ({bytes.Length:N0} B) from {item.SourceLocation}.");
    }

    private void RepairSelectedOpromChecksum()
    {
        if (SelectedOpromItem is not { } item) return;
        byte[]? buf = ReadSourceBuffer(item);
        if (buf == null) return;
        var o = item.Entry;
        byte[] patched = (byte[])buf.Clone();
        byte origLast = patched[o.Offset + o.TotalSize - 1];
        byte fixedLast = OptionRomParser.RepairChecksum(patched.AsSpan(o.Offset, o.TotalSize));
        QueueTablePayloadMutation(item, buf, patched, o.Offset + o.TotalSize - 1, 1, "OptionROM",
            $"Repair Option ROM {o.VendorId:X4}:{o.DeviceId:X4} checksum ({item.SourceLocation})");
        StatusMessage?.Invoke($"Queued Option ROM checksum fix (0x{origLast:X2} -> 0x{fixedLast:X2}).");
    }

    private void ReplaceSelectedOprom()
    {
        if (SelectedOpromItem is not { } item) return;
        byte[]? buf = ReadSourceBuffer(item);
        if (buf == null) return;
        var o = item.Entry;

        using var dlg = new OpenFileDialog
        {
            Title = $"Select replacement PCI Option ROM (max {o.TotalSize:N0} B)",
            Filter = "Option ROM (*.rom;*.bin;*.efi)|*.rom;*.bin;*.efi|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            byte[] rep = File.ReadAllBytes(dlg.FileName);
            byte[] patched = OptionRomParser.ReplaceInCopy(buf, o, rep, fixChecksum: true);
            QueueTablePayloadMutation(item, buf, patched, o.Offset, o.TotalSize, "OptionROM",
                $"Replace Option ROM {o.VendorId:X4}:{o.DeviceId:X4} ({item.SourceLocation}) with {Path.GetFileName(dlg.FileName)}");
            StatusMessage?.Invoke($"Queued replacement of Option ROM {o.VendorId:X4}:{o.DeviceId:X4}. Save ROM to apply.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Option ROM Replace Failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ---- ACPI Actions ----
    private ScannedTableItem<AcpiTableEntry>? SelectedAcpiItem =>
        _gridAcpi.SelectedRows.Count > 0 ? _gridAcpi.SelectedRows[0].Tag as ScannedTableItem<AcpiTableEntry> : null;

    private void ExtractSelectedAcpi()
    {
        if (SelectedAcpiItem is not { } item) return;
        byte[]? buf = ReadSourceBuffer(item);
        if (buf == null) return;
        var t = item.Entry;
        byte[] bytes = buf.AsSpan(t.Offset, t.Length).ToArray();
        using var dlg = new SaveFileDialog
        {
            Title = $"Extract ACPI {t.Signature} Table",
            FileName = $"acpi_{t.Signature}_0x{t.Offset:X}.bin",
            Filter = "ACPI Table (*.bin;*.aml)|*.bin;*.aml|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (!UiSafe.TryRun(this, StatusMessage, "Extract failed: ", "Extract ACPI Error",
                $"Could not write '{Path.GetFileName(dlg.FileName)}':", () => File.WriteAllBytes(dlg.FileName, bytes)))
            return;
        StatusMessage?.Invoke($"Extracted ACPI '{t.Signature}' ({bytes.Length:N0} B) from {item.SourceLocation}.");
    }

    private void RepairSelectedAcpiChecksum()
    {
        if (SelectedAcpiItem is not { } item) return;
        byte[]? buf = ReadSourceBuffer(item);
        if (buf == null) return;
        var t = item.Entry;
        byte[] patched = (byte[])buf.Clone();
        byte oldCsum = patched[t.Offset + 9];
        byte newCsum = AcpiTableParser.RepairChecksum(patched.AsSpan(t.Offset, t.Length));
        QueueTablePayloadMutation(item, buf, patched, t.Offset + 9, 1, "ACPI",
            $"Repair ACPI {t.Signature} checksum ({item.SourceLocation}: 0x{oldCsum:X2}->0x{newCsum:X2})");
        StatusMessage?.Invoke($"Queued ACPI {t.Signature} checksum repair.");
    }

    private void PatchSelectedAcpiOem()
    {
        if (SelectedAcpiItem is not { } item) return;
        byte[]? buf = ReadSourceBuffer(item);
        if (buf == null) return;
        var t = item.Entry;
        byte[] patchedTbl = AcpiTableParser.PatchOemIdsInCopy(buf.AsSpan(t.Offset, t.Length), _txtAcpiOemId.Text, _txtAcpiTableId.Text);
        byte[] patchedFull = (byte[])buf.Clone();
        Buffer.BlockCopy(patchedTbl, 0, patchedFull, t.Offset, t.Length);
        QueueTablePayloadMutation(item, buf, patchedFull, t.Offset, t.Length, "ACPI",
            $"Patch ACPI {t.Signature} OEM IDs -> '{_txtAcpiOemId.Text}' / '{_txtAcpiTableId.Text}' ({item.SourceLocation})");
        StatusMessage?.Invoke($"Queued ACPI {t.Signature} OEM ID patch.");
    }

    private void ReplaceSelectedAcpi()
    {
        if (SelectedAcpiItem is not { } item) return;
        byte[]? buf = ReadSourceBuffer(item);
        if (buf == null) return;
        var t = item.Entry;

        using var dlg = new OpenFileDialog
        {
            Title = $"Select replacement ACPI {t.Signature} table (max {t.Length:N0} B)",
            Filter = "ACPI Table (*.bin;*.aml)|*.bin;*.aml|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            byte[] newTbl = File.ReadAllBytes(dlg.FileName);
            byte[] patched = AcpiTableParser.ReplaceTableInCopy(buf, t, newTbl, repairChecksum: true, allowShorterWithPadding: true);
            QueueTablePayloadMutation(item, buf, patched, t.Offset, t.Length, "ACPI",
                $"Replace ACPI {t.Signature} ({item.SourceLocation}) with {Path.GetFileName(dlg.FileName)}");
            StatusMessage?.Invoke($"Queued replacement of ACPI {t.Signature}. Save ROM to apply.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "ACPI Replace Failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ---- SMBIOS / DMI Actions ----
    private (SmbiosStringEntry Str, ScannedTableItem<SmbiosStructure> Item)? SelectedSmbiosEntry =>
        _gridSmbios.SelectedRows.Count > 0 && _gridSmbios.SelectedRows[0].Tag is ValueTuple<SmbiosStringEntry, ScannedTableItem<SmbiosStructure>> pair
            ? pair : null;

    private void OnSmbiosSelected()
    {
        if (SelectedSmbiosEntry is not { } pair)
        {
            _lblDmiField.Text = "Select a DMI string:";
            _txtDmiValue.Text = "";
            _bDmiQueue.Enabled = false;
            return;
        }
        var str = pair.Str;
        _lblDmiField.Text = $"Type {str.StructureType} • {str.FieldName}:";
        _txtDmiValue.Text = str.Value;
        _txtDmiValue.MaxLength = str.ByteLength;
        _bDmiQueue.Enabled = true;
        UpdateDmiCapacityLabel();
    }

    private void UpdateDmiCapacityLabel()
    {
        if (SelectedSmbiosEntry is not { } pair) { _lblDmiCap.Text = "0 / 0 B"; return; }
        int len = Encoding.ASCII.GetByteCount(_txtDmiValue.Text);
        _lblDmiCap.Text = $"{len} / {pair.Str.ByteLength} B";
        _lblDmiCap.ForeColor = len <= pair.Str.ByteLength ? Ui.Safe : Ui.NodeRed;
    }

    private void QueueSmbiosEdit()
    {
        if (SelectedSmbiosEntry is not { } pair) return;
        byte[]? buf = ReadSourceBuffer(pair.Item);
        if (buf == null) return;
        var str = pair.Str;
        try
        {
            byte[] patched = SmbiosDmiParser.EditStringInPlaceCopy(buf, str, _txtDmiValue.Text);
            QueueTablePayloadMutation(pair.Item, buf, patched, str.Offset, str.ByteLength, "SMBIOS/DMI",
                $"Edit SMBIOS Type {str.StructureType} '{str.FieldName}' ({pair.Item.SourceLocation}): '{str.Value}' -> '{_txtDmiValue.Text}'");

            if (_gridSmbios.SelectedRows.Count > 0)
            {
                _gridSmbios.SelectedRows[0].Cells[5].Value = _txtDmiValue.Text + "  [queued]";
                _gridSmbios.SelectedRows[0].Cells[5].Style.ForeColor = Ui.Accent2;
            }
            StatusMessage?.Invoke($"Queued length-preserving DMI edit for '{str.FieldName}'.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "SMBIOS Edit Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ---- Intel ME & Discrete GPU VBIOS Actions ----
    private void ExtractMeRegion()
    {
        if (_session?.Detection.IntelIfd is not { } ifd) return;
        try
        {
            byte[] meBytes = IntelMeParser.ExtractRegion(_session.Image.RawBytes, ifd, FlashRegionKind.IntelMe);
            using var dlg = new SaveFileDialog
            {
                Title = "Extract Intel ME / CSME Region",
                FileName = $"me_region_v{_session.IntelMe?.VersionString ?? "bin"}.bin",
                Filter = "Intel ME Binary (*.bin)|*.bin|All files (*.*)|*.*",
                InitialDirectory = DialogDir.Pick(),
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            File.WriteAllBytes(dlg.FileName, meBytes);
            StatusMessage?.Invoke($"Extracted Intel ME region ({meBytes.Length:N0} B) to {Path.GetFileName(dlg.FileName)}.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Extract ME Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ReplaceMeRegion()
    {
        if (_session?.Detection.IntelIfd is not { } ifd || _session.IntelMe == null) return;
        using var dlg = new OpenFileDialog
        {
            Title = $"Select replacement Intel ME/CSME region (max {_session.IntelMe.RegionLength:N0} B)",
            Filter = "Intel ME Binary (*.bin;*.rom)|*.bin;*.rom|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            byte[] rep = File.ReadAllBytes(dlg.FileName);
            byte[] patchedRom = IntelMeParser.ReplaceRegionInCopy(_session.Image.RawBytes, ifd, FlashRegionKind.IntelMe, rep);
            int off = _session.IntelMe.RegionOffset;
            int len = _session.IntelMe.RegionLength;
            _session.QueueOperation(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                TargetSectionOffset = -1,
                Offset = off,
                PreviousBytes = _session.Image.RawBytes.AsSpan(off, len).ToArray(),
                NewBytes = patchedRom.AsSpan(off, len).ToArray(),
                Description = $"Replace Intel ME region @0x{off:X} with {Path.GetFileName(dlg.FileName)} ({rep.Length:N0} B)",
            }, "IntelME");
            StatusMessage?.Invoke($"Queued Intel ME region replacement ({rep.Length:N0} B). Save ROM to apply.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Replace ME Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ToggleMeHap()
    {
        if (_session?.Detection.IntelIfd is not { } ifd) return;
        try
        {
            bool targetEnable = !(ifd.HapOrMeAltDisableSet ?? false);
            byte[] patched = ifd.SetHapBitInCopy(_session.Image.RawBytes, targetEnable);
            var diff = BiosStudio.Core.Common.Primitives.ByteDiff.Compare(_session.Image.RawBytes, patched);
            if (diff.Ranges.Count == 0) { StatusMessage?.Invoke("IFD HAP/AltMeDisable bit already at requested value."); return; }

            var r = diff.Ranges[0];
            _session.QueueOperation(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                TargetSectionOffset = -1,
                Offset = r.Start,
                PreviousBytes = _session.Image.RawBytes.AsSpan(r.Start, r.Length).ToArray(),
                NewBytes = patched.AsSpan(r.Start, r.Length).ToArray(),
                Description = $"Set Intel IFD {ifd.HapFlagName} = {(targetEnable ? "1 (Enabled)" : "0 (Disabled)")} at 0x{r.Start:X}",
            }, "IntelME");
            StatusMessage?.Invoke($"Queued Intel IFD {ifd.HapFlagName} -> {(targetEnable ? "Enabled" : "Disabled")} at 0x{r.Start:X}.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "IFD HAP Toggle Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void RepairSelectedGpuVbiosChecksum()
    {
        if (_session == null || _gridGpu.SelectedRows.Count == 0 || _gridGpu.SelectedRows[0].Tag is not GpuVbiosImageEntry img) return;
        byte[] copy = (byte[])_session.Image.RawBytes.Clone();
        int absOff = img.Offset + img.ChecksumOffset;
        byte oldB = copy[absOff];
        byte newB = GpuVbiosParser.RepairChecksum(copy, img);
        _session.QueueOperation(new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            TargetSectionOffset = -1,
            Offset = absOff,
            PreviousBytes = [oldB],
            NewBytes = [newB],
            Description = $"Repair GPU VBIOS image #{img.Index} ({img.VendorId:X4}:{img.DeviceId:X4}) checksum @0x{absOff:X} (0x{oldB:X2}->0x{newB:X2})",
        }, "GPU-VBIOS");
        StatusMessage?.Invoke($"Queued GPU VBIOS checksum repair at 0x{absOff:X} (0x{oldB:X2} -> 0x{newB:X2}).");
    }
}
