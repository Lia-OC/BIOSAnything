using System.Text;
using BiosStudio.App.Controls;
using BiosStudio.App.Theme;
using BiosStudio.Core.Common;

namespace BiosStudio.App.Dialogs;

/// <summary>
/// GPU VBIOS Tools — "PCI-E 2.0 mod" for legacy NVIDIA VBIOSes (Tesla 1.0 / Tesla 2.0 / Fermi).
/// Works on a VBIOS dump loaded from disk (independent of the motherboard ROM in the studio):
///   Tesla 1.0 : 0x8C  := 0xFD
///   Tesla 2.0 : 0x107 := 0xFD
///   Fermi     : 0x68 += 2, 0x6B -= 2 (hex byte arithmetic)
/// Auto-detects the generation from board-name strings / PCI device-ID windows, refuses when unsure,
/// repairs the NVIDIA legacy image checksum and never writes over the source file without confirmation.
/// v2 shell (design brief §4.7): header bar, 20px-padded content on cards, bottom bar with the primary
/// action left of Cancel (Windows convention), Esc cancels.
/// </summary>
public sealed class GpuVbiosDialog : Form
{
    private byte[]? _source;
    private string? _sourcePath;
    private NvidiaPcie20PatchResult? _preview;
    private NvidiaPcieGeneration _detected = NvidiaPcieGeneration.Unknown;

    private readonly UiDialogHeader _header = new();
    private readonly Label _lblFile = new();
    private readonly Label _lblInfo = new();
    private readonly ComboBox _cmbGen = new();
    private readonly DataGridView _gridChanges = new();
    private readonly TextBox _txtNotes = new();
    private readonly Label _lblStatus = new();
    private readonly UiButton _bOpen = new();
    private readonly UiButton _bPreview = new();
    private readonly UiButton _bApply = new();
    private readonly UiButton _bClose = new();

    public string? WrittenPath { get; private set; }

    public GpuVbiosDialog()
    {
        Text = "GPU VBIOS Tools — PCI-E 2.0 Link-Speed Mod (legacy NVIDIA)";
        ClientSize = new Size(960, 740);
        MinimumSize = new Size(840, 640);
        StartPosition = FormStartPosition.CenterParent;
        Ui.DarkForm(this);
        BuildUi();
    }

    private void BuildUi()
    {
        // ---- Header bar ----
        _header.Title = "GPU VBIOS tools";
        _header.Subtitle = "PCI-E 2.0 link-speed mod for legacy NVIDIA VBIOS dumps — Tesla 1.0 / Tesla 2.0 / Fermi";
        _header.Glyph = "chip";
        _header.Dock = DockStyle.Top;

        var content = UiDialogShell.Content();
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Ui.Bg,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 196f)); // file card
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));  // changes card
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 176f)); // notes card

        // ---- File card ----
        var cardFile = new UiCard
        {
            Title = "VBIOS file",
            Subtitle = "Open a GPU VBIOS dump (.rom / .bin) from a flash tool or GPU utility — nothing is written to the GPU",
            Compact = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 12),
        };
        var fileLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Ui.Card, Margin = Padding.Empty, Padding = Padding.Empty };
        fileLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        fileLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38f));
        fileLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42f));
        fileLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var openRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Ui.Card, Margin = Padding.Empty, Padding = Padding.Empty };
        openRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        openRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        openRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _bOpen.Text = "Open VBIOS…";
        _bOpen.Glyph = "folder";
        _bOpen.Variant = UiButtonVariant.Secondary;
        _bOpen.AutoFit = true;
        _bOpen.Margin = new Padding(0, 2, 12, 2);
        _bOpen.AccessibleName = "Open a GPU VBIOS dump";
        UiTip.Set(_bOpen, "Open a GPU VBIOS dump (.rom / .bin)");
        _bOpen.Click += (_, _) => PickFile();

        _lblFile.AutoSize = false;
        _lblFile.Dock = DockStyle.Fill;
        _lblFile.ForeColor = Ui.Text;
        _lblFile.Font = Ui.NameFont;
        _lblFile.AutoEllipsis = true;
        _lblFile.TextAlign = ContentAlignment.MiddleLeft;
        _lblFile.UseMnemonic = false;
        _lblFile.Margin = Padding.Empty;
        _lblFile.Text = "No VBIOS file loaded — open a GPU VBIOS dump (.rom / .bin) from a flash tool or GPU utility.";

        openRow.Controls.Add(_bOpen, 0, 0);
        openRow.Controls.Add(_lblFile, 1, 0);

        _lblInfo.AutoSize = false;
        _lblInfo.Dock = DockStyle.Fill;
        _lblInfo.ForeColor = Ui.Muted;
        _lblInfo.Font = Ui.SmallFont;
        _lblInfo.AutoEllipsis = true;
        _lblInfo.TextAlign = ContentAlignment.TopLeft;
        _lblInfo.UseMnemonic = false;
        _lblInfo.Margin = new Padding(0, 2, 0, 2);
        _lblInfo.Text = "";

        var genRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Ui.Card,
            Padding = Padding.Empty,
            Margin = Padding.Empty,
        };
        var lblGen = new Label
        {
            AutoSize = true,
            Text = "Generation",
            ForeColor = Ui.Muted,
            Font = Ui.SmallFont,
            Margin = new Padding(0, 9, 8, 0),
            UseMnemonic = false,
        };
        Ui.DarkCombo(_cmbGen);
        _cmbGen.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbGen.Width = 430;
        _cmbGen.Margin = new Padding(0, 4, 8, 0);
        _cmbGen.AccessibleName = "Target GPU generation";
        _cmbGen.Items.AddRange(
        [
            "Auto-detect",
            "Tesla 1.0  (GeForce 8 / 9 — G80/G84/G86/G92/G94/G96/G98)",
            "Tesla 2.0  (GT200 / GT21x)",
            "Fermi      (GF100/GF104/GF106/GF108/GF110/GF114/GF116/GF119)",
        ]);
        _cmbGen.SelectedIndex = 0;
        _cmbGen.SelectedIndexChanged += (_, _) => RecomputePreview();

        _bPreview.Text = "Preview changes";
        _bPreview.Variant = UiButtonVariant.Secondary;
        _bPreview.AutoFit = true;
        _bPreview.Enabled = false;
        _bPreview.Margin = new Padding(0, 2, 0, 0);
        _bPreview.AccessibleName = "Recompute the byte-change preview";
        UiTip.Set(_bPreview, "Recompute the planned byte changes for the selected generation");
        _bPreview.Click += (_, _) => RecomputePreview();

        genRow.Controls.AddRange([lblGen, _cmbGen, _bPreview]);

        fileLayout.Controls.Add(openRow, 0, 0);
        fileLayout.Controls.Add(_lblInfo, 0, 1);
        fileLayout.Controls.Add(genRow, 0, 2);
        cardFile.Content.Controls.Add(fileLayout);

        // ---- Change grid card ----
        var cardChanges = new UiCard
        {
            Title = "Planned byte changes",
            Subtitle = "VBIOS file offsets changed by the PCI-E 2.0 patch",
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 12),
            Compact = true,
        };
        Ui.DarkGrid(_gridChanges);
        _gridChanges.Dock = DockStyle.Fill;
        _gridChanges.ReadOnly = true;
        _gridChanges.AllowUserToAddRows = false;
        _gridChanges.AccessibleName = "Planned byte changes";
        _gridChanges.Columns.Add(Ui.GridCol("#", 40));
        _gridChanges.Columns.Add(Ui.GridCol("Change", 420, fill: true));
        cardChanges.Content.Controls.Add(_gridChanges);

        // ---- Notes card ----
        var cardNotes = new UiCard
        {
            Title = "Notes",
            Subtitle = "Generation verdict, warnings and flashing guidance",
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Compact = true,
        };
        _txtNotes.Multiline = true;
        _txtNotes.ReadOnly = true;
        _txtNotes.ScrollBars = ScrollBars.Vertical;
        _txtNotes.WordWrap = true;
        _txtNotes.BackColor = Ui.Input;
        _txtNotes.ForeColor = Ui.Text;
        _txtNotes.BorderStyle = BorderStyle.None;
        _txtNotes.Font = Ui.MonoSmall;
        _txtNotes.Dock = DockStyle.Fill;
        _txtNotes.AccessibleName = "Notes";
        var notesHost = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Input, Padding = new Padding(8, 6, 8, 6) };
        notesHost.Controls.Add(_txtNotes);
        cardNotes.Content.Controls.Add(notesHost);

        layout.Controls.Add(cardFile, 0, 0);
        layout.Controls.Add(cardChanges, 0, 1);
        layout.Controls.Add(cardNotes, 0, 2);
        content.Controls.Add(layout);

        // ---- Footer: status text + [Apply && Save As…] [Close] ----
        var footer = UiDialogShell.Footer(out _, out var right);
        _lblStatus.AutoSize = false;
        _lblStatus.AutoEllipsis = true;
        _lblStatus.Dock = DockStyle.Fill;
        _lblStatus.TextAlign = ContentAlignment.MiddleLeft;
        _lblStatus.ForeColor = Ui.Muted;
        _lblStatus.Font = Ui.SmallFont;
        _lblStatus.UseMnemonic = false;
        _lblStatus.Margin = new Padding(0, 0, 16, 0);
        _lblStatus.Text = "Load a VBIOS dump to begin. Nothing is written to your GPU — you get an edited VBIOS file to flash with nvflash.";
        UiTip.Set(_lblStatus, _lblStatus.Text);
        footer.Controls.Add(_lblStatus);
        footer.Controls.SetChildIndex(_lblStatus, 0);

        _bApply.Text = "Apply && Save As…";
        _bApply.Glyph = "save";
        _bApply.Variant = UiButtonVariant.Primary;
        _bApply.AutoFit = true;
        _bApply.Enabled = false;
        _bApply.Margin = new Padding(0, 0, 8, 0);
        _bApply.AccessibleName = "Apply the patch and save the modified VBIOS";
        UiTip.Set(_bApply, "Write the patched VBIOS to a new file (the source dump is never overwritten silently)");
        _bApply.Click += (_, _) => SaveResult();

        _bClose.Text = "Close";
        _bClose.Variant = UiButtonVariant.Secondary;
        _bClose.AutoFit = true;
        _bClose.DialogResult = DialogResult.Cancel;
        _bClose.AccessibleName = "Close";
        _bClose.Click += (_, _) => Close();

        right.Controls.Add(_bApply);
        right.Controls.Add(_bClose);

        AcceptButton = _bApply;
        CancelButton = _bClose;

        Controls.Add(content);
        Controls.Add(footer);
        Controls.Add(_header);
        content.BringToFront();
    }

    private void PickFile()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Open GPU VBIOS dump",
            Filter = "VBIOS / ROM dumps (*.rom;*.bin;*.vbi;*.vid)|*.rom;*.bin;*.vbi;*.vid|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        LoadFile(dlg.FileName);
    }

    private void LoadFile(string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            _source = bytes;
            _sourcePath = path;

            bool parsed = GpuVbiosParser.TryParse(bytes, out GpuVbiosInfo? info);
            _detected = NvidiaPcie20Patch.DetectGeneration(bytes, info);

            _lblFile.Text = $"{Path.GetFileName(path)}  —  {bytes.Length:N0} bytes";
            UiTip.Set(_lblFile, path);

            var sb = new StringBuilder();
            if (parsed && info != null)
            {
                sb.Append($"Vendor: {info.VendorName} (0x{info.VendorId:X4})  Device: 0x{info.DeviceId:X4}  Images: {info.Images.Count}");
                var img = info.Images.FirstOrDefault();
                if (img != null)
                    sb.Append($"  ·  first image: {img.CodeTypeName} @0x{img.Offset:X} ({img.TotalSize:N0} B, checksum {(img.ChecksumValid ? "OK" : "BAD")})");
                int gop = info.Images.Count(i => i.CodeType == 0x03);
                if (gop > 0) sb.Append($"  ·  UEFI GOP: {gop}");
            }
            else
            {
                sb.Append("PCI ROM image table could not be parsed (the VBIOS checksum will NOT be repaired).");
            }
            sb.Append("   Detected generation: ").Append(DescribeGeneration(_detected));
            _lblInfo.Text = sb.ToString();
            UiTip.Set(_lblInfo, _lblInfo.Text);

            _header.Subtitle = $"{Path.GetFileName(path)}  —  {bytes.Length:N0} bytes";
            _bPreview.Enabled = true;
            _cmbGen.SelectedIndex = 0;
            RecomputePreview();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not read the VBIOS file:\n{ex.Message}", "GPU VBIOS", MessageBoxButtons.OK, MessageBoxIcon.Error);
            SetStatus($"Failed to load: {ex.Message}", Ui.Danger);
        }
    }

    private void SetStatus(string text, Color color)
    {
        _lblStatus.Text = text;
        _lblStatus.ForeColor = color;
        UiTip.Set(_lblStatus, text);
    }

    private NvidiaPcieGeneration SelectedGeneration => _cmbGen.SelectedIndex switch
    {
        1 => NvidiaPcieGeneration.Tesla10,
        2 => NvidiaPcieGeneration.Tesla20,
        3 => NvidiaPcieGeneration.Fermi,
        _ => NvidiaPcieGeneration.Unknown,
    };

    private static string DescribeGeneration(NvidiaPcieGeneration g) => g switch
    {
        NvidiaPcieGeneration.Tesla10 => "Tesla 1.0 (GeForce 8/9)",
        NvidiaPcieGeneration.Tesla20 => "Tesla 2.0 (GT200/GT21x)",
        NvidiaPcieGeneration.Fermi => "Fermi (GF10x/GF11x)",
        _ => "unknown / not detected",
    };

    private void RecomputePreview()
    {
        _gridChanges.Rows.Clear();
        _txtNotes.Clear();
        _preview = null;
        _bApply.Enabled = false;

        if (_source == null || _sourcePath == null)
            return;

        var res = NvidiaPcie20Patch.Apply(_source, SelectedGeneration);
        var notes = new StringBuilder();

        if (!res.Success)
        {
            notes.AppendLine("PREVIEW FAILED: " + res.Error);
            notes.AppendLine();
            notes.AppendLine("Manual edit reference:");
            notes.AppendLine("  Tesla 1.0 : offset 0x8C  -> 0xFD");
            notes.AppendLine("  Tesla 2.0 : offset 0x107 -> 0xFD");
            notes.AppendLine("  Fermi     : offset 0x68 += 2, offset 0x6B -= 2  (hex byte arithmetic)");
            _txtNotes.Text = notes.ToString();
            SetStatus(res.Error ?? "Preview failed.", Ui.Danger);
            return;
        }

        _preview = res;
        int i = 1;
        foreach (string c in res.Changes)
            _gridChanges.Rows.Add(i++, c);

        notes.AppendLine(res.GenerationAutoDetected
            ? $"Generation auto-detected: {DescribeGeneration(res.Generation)}"
            : $"Generation forced by you: {DescribeGeneration(res.Generation)}" +
              (_detected != NvidiaPcieGeneration.Unknown && _detected != res.Generation
                  ? $"  (auto-detect would have chosen {DescribeGeneration(_detected)}!)"
                  : ""));
        foreach (string w in res.Warnings) notes.AppendLine("WARNING: " + w);
        notes.AppendLine();
        notes.AppendLine("After flashing: keep the original dump as a backup. Flash the modified file with nvflash (or a hardware");
        notes.AppendLine("programmer if the card refuses). Verify the link speed with GPU-Z (Bus Interface) or nvidia-smi -q");
        notes.AppendLine("(PCIe Generation). This mod targets boards where legacy NVIDIA cards fall back to PCIe 1.1 (2.5 GT/s)");
        notes.AppendLine("instead of PCIe 2.0 (5.0 GT/s) — most commonly Intel Z590 and newer platforms.");
        _txtNotes.Text = notes.ToString();

        bool mismatch = _detected != NvidiaPcieGeneration.Unknown && !res.GenerationAutoDetected && _detected != res.Generation;
        SetStatus($"Preview ready — {res.Changes.Count} change(s), generation: {DescribeGeneration(res.Generation)}" +
                  (res.Warnings.Count > 0 ? " (with warnings — read notes)" : ""), mismatch ? Ui.Warning : Ui.Safe);
        _bApply.Enabled = true;
    }

    private void SaveResult()
    {
        if (_preview == null || !_preview.Success || _sourcePath == null) return;

        using var dlg = new SaveFileDialog
        {
            Title = "Save modified VBIOS",
            Filter = "VBIOS / ROM (*.rom)|*.rom|All files (*.*)|*.*",
            FileName = DialogDir.DefaultOutputName(_sourcePath, ".pcie2.rom"),
            InitialDirectory = Path.GetDirectoryName(_sourcePath) ?? DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        string outPath = dlg.FileName;
        if (string.Equals(Path.GetFullPath(outPath), Path.GetFullPath(_sourcePath), StringComparison.OrdinalIgnoreCase))
        {
            var confirm = MessageBox.Show(this,
                "The output path is the SAME as the loaded VBIOS file. Overwrite the source file?\n\n" +
                "Keep a backup copy of the original dump!",
                "Overwrite source VBIOS?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (confirm != DialogResult.Yes) return;
        }

        try
        {
            string full = Path.GetFullPath(outPath);
            string tmp = full + ".tmp";
            File.WriteAllBytes(tmp, _preview.OutputBytes);
            File.Move(tmp, full, overwrite: true);
            WrittenPath = full;

            SetStatus($"Saved {_preview.OutputBytes.Length:N0} bytes -> {full}", Ui.Safe);

            MessageBox.Show(this,
                $"Modified VBIOS written to:\n{full}\n\n" +
                $"Generation: {DescribeGeneration(_preview.Generation)} — {_preview.Changes.Count} change(s).\n\n" +
                "Next steps:\n" +
                "  • Keep a backup of the original VBIOS dump.\n" +
                "  • Flash the modified file with nvflash (or a hardware programmer).\n" +
                "  • Verify the link speed with GPU-Z (Bus Interface) or nvidia-smi -q (PCIe Generation).",
                "GPU VBIOS — saved", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not write the VBIOS file:\n{ex.Message}", "GPU VBIOS", MessageBoxButtons.OK, MessageBoxIcon.Error);
            SetStatus($"Save failed: {ex.Message}", Ui.Danger);
        }
    }
}
