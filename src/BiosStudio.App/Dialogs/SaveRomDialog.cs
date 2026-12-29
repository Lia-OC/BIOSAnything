using System.Text;
using BiosStudio.App.Controls;
using BiosStudio.App.Session;
using BiosStudio.App.Theme;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.App.Dialogs;

/// <summary>
/// Safe Save &amp; Pre-Flash Verification Dialog.
/// Executes transactional async rebuild + structural/checksum/FIT/pad-file verification + byte-diff audit,
/// enforces an explicit Anti-Brick Gate whenever Intel BootGuard Verified Boot, AMD PSB,
/// or hardware-protected ranges are detected, and optionally exports a companion `flash_and_recovery.md`.
/// v2 shell (design brief §4.7): header bar, 20px-padded content on cards, bottom bar with the primary
/// action left of Cancel (Windows convention), Esc cancels.
/// </summary>
public sealed class SaveRomDialog : Form
{
    private readonly StudioSession _session;
    private BuildResult? _buildResult;
    private DiffSummary? _diff;
    private bool _brickGateActive;
    private bool _buildBusy;
    private bool _pendingRebuild;
    private int _buildGen;

    private readonly UiDialogHeader _header = new();
    private readonly TableLayoutPanel _contentLayout = new();
    private readonly Panel _dangerBanner = new();
    private readonly Label _lblDangerText = new();
    /// <summary>Persistent guidance strip (ASUS .CAP → USB FlashBack, etc.) shown regardless of the brick gate.</summary>
    private readonly Label _lblGuidance = new();
    private readonly CheckBox _chkOverrideGate = new();
    private readonly CheckBox _chkRewrap = new();
    private readonly CheckBox _chkRecoverySheet = new();

    private readonly ProgressBar _progress = new();
    private readonly Label _lblSummary = new();
    private readonly DataGridView _gridChecks = new();
    private readonly TextBox _txtDiff = new();

    private readonly UiButton _bRebuild = new();
    private readonly UiButton _bExportLog = new();
    private readonly UiButton _bWrite = new();
    private readonly UiButton _bClose = new();

    public string? WrittenFilePath { get; private set; }
    public string? WrittenRecoverySheetPath { get; private set; }

    public SaveRomDialog(StudioSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));

        Text = $"Save & Verify ROM — {session.FileName}";
        ClientSize = new Size(1000, 760);
        MinimumSize = new Size(860, 640);
        StartPosition = FormStartPosition.CenterParent;
        Ui.DarkForm(this);

        BuildUi();
        Shown += (_, _) => RunBuildAndVerifyAsync();
    }

    private void BuildUi()
    {
        // ---- Header bar ----
        _header.Title = "Save & verify ROM";
        _header.Subtitle = $"{_session.FileName}  •  {_session.TotalPendingCount} queued edit(s)  •  pre-flash build, verification and anti-brick gate";
        _header.Glyph = "save";
        _header.Dock = DockStyle.Top;

        // ---- Content ----
        var content = UiDialogShell.Content();
        _contentLayout.Dock = DockStyle.Fill;
        _contentLayout.ColumnCount = 1;
        _contentLayout.RowCount = 4;
        _contentLayout.BackColor = Ui.Bg;
        _contentLayout.Margin = Padding.Empty;
        _contentLayout.Padding = Padding.Empty;
        _contentLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        _contentLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0f));   // danger banner (collapsed until triggered)
        _contentLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0f));   // guidance strip (collapsed unless .CAP)
        _contentLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 152f)); // options card
        _contentLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));  // checks + diff cards

        // ---- Anti-Brick Danger Banner ----
        _dangerBanner.Dock = DockStyle.Fill;
        _dangerBanner.BackColor = Ui.CriticalBg;
        _dangerBanner.Padding = new Padding(14, 10, 14, 10);
        _dangerBanner.Margin = new Padding(0, 0, 0, 12);
        _dangerBanner.Visible = false;
        _dangerBanner.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var path = Ui.RoundedPath(new Rectangle(0, 0, Math.Max(1, _dangerBanner.Width - 1), Math.Max(1, _dangerBanner.Height - 1)), UiScale.Px(_dangerBanner, 8));
            using var p = new Pen(Ui.Critical, 1.5f);
            g.DrawPath(p, path);
        };
        var bannerLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Color.Transparent, Margin = Padding.Empty, Padding = Padding.Empty };
        bannerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        bannerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46f));
        bannerLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _lblDangerText.ForeColor = Ui.Critical;
        _lblDangerText.Font = Ui.NameFont;
        _lblDangerText.AutoSize = false;
        _lblDangerText.Dock = DockStyle.Fill;
        _lblDangerText.UseMnemonic = false;
        _lblDangerText.Margin = Padding.Empty;

        Ui.DarkCheck(_chkOverrideGate);
        _chkOverrideGate.AutoSize = false;
        _chkOverrideGate.Dock = DockStyle.Fill;
        _chkOverrideGate.ForeColor = Ui.TextHi;
        _chkOverrideGate.Font = Ui.UIFont;
        _chkOverrideGate.AutoEllipsis = true;
        _chkOverrideGate.Text = "I understand this firmware has hardware root-of-trust / protected-range risks and I have a verified SPI backup (unlock write button).";
        _chkOverrideGate.AccessibleName = "Override the anti-brick gate — I have a verified SPI backup";
        UiTip.Set(_chkOverrideGate, _chkOverrideGate.Text);
        _chkOverrideGate.CheckedChanged += (_, _) => UpdateWriteButtonState();
        _chkOverrideGate.Margin = new Padding(0, 4, 0, 0);

        bannerLayout.Controls.Add(_lblDangerText, 0, 0);
        bannerLayout.Controls.Add(_chkOverrideGate, 0, 1);
        _dangerBanner.Controls.Add(bannerLayout);

        // ---- Persistent flash-channel guidance strip (ASUS .CAP → USB BIOS FlashBack) ----
        bool isAsusCap = _session.Detection.Container.WrapperKind == WrapperKind.AsusCap;
        _lblGuidance.Dock = DockStyle.Fill;
        _lblGuidance.BackColor = Ui.WarningBg;
        _lblGuidance.ForeColor = Ui.Warning;
        _lblGuidance.Font = Ui.UIFont;
        _lblGuidance.AutoSize = false;
        _lblGuidance.TextAlign = ContentAlignment.MiddleLeft;
        _lblGuidance.Padding = new Padding(12, 6, 12, 6);
        _lblGuidance.UseMnemonic = false;
        _lblGuidance.Margin = new Padding(0, 0, 0, 12);
        _lblGuidance.Text = "ASUS .CAP detected: modified capsules are unsigned — flash with USB BIOS FlashBack " +
                            "(FAT32 USB, <MODEL>.CAP) or an external SPI programmer. EZ Flash rejects unsigned capsules; keep a verified SPI backup.";
        _lblGuidance.Visible = isAsusCap;
        _contentLayout.RowStyles[1].Height = isAsusCap ? 78f : 0f;

        // ---- Options card: summary + progress + checkboxes ----
        var cardOptions = new UiCard
        {
            Title = "Build, verify & write options",
            Compact = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 12),
        };
        var optLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, BackColor = Ui.Card, Margin = Padding.Empty, Padding = Padding.Empty };
        optLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        optLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210f));
        optLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28f));
        optLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));
        optLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));

        _lblSummary.Font = Ui.UIFont;
        _lblSummary.ForeColor = Ui.Text;
        _lblSummary.AutoSize = false;
        _lblSummary.Dock = DockStyle.Fill;
        _lblSummary.AutoEllipsis = true;
        _lblSummary.TextAlign = ContentAlignment.MiddleLeft;
        _lblSummary.UseMnemonic = false;
        _lblSummary.Margin = new Padding(0, 0, 12, 0);
        _lblSummary.Text = "Rebuilding firmware image and running pre-flash verification checks…";
        UiTip.Set(_lblSummary, _lblSummary.Text);

        _progress.Style = ProgressBarStyle.Marquee;
        _progress.Dock = DockStyle.Fill;
        _progress.Margin = new Padding(0, 6, 0, 6);
        _progress.AccessibleName = "Build progress";

        Ui.DarkCheck(_chkRewrap);
        _chkRewrap.AutoSize = false;
        _chkRewrap.Dock = DockStyle.Fill;
        _chkRewrap.AutoEllipsis = true;
        _chkRewrap.Text = $"Re-attach outer {_session.Detection.Container.WrapperKind} wrapper (for USB Flashback; signature invalid after mod)";
        _chkRewrap.Checked = false;
        _chkRewrap.Visible = _session.IsWrapped && _session.Detection.Container.WrapperKind != WrapperKind.DellPfs;
        _chkRewrap.AccessibleName = "Re-attach the outer wrapper capsule on save";
        UiTip.Set(_chkRewrap, _chkRewrap.Text);
        _chkRewrap.CheckedChanged += (_, _) =>
        {
            if (_buildBusy) { _pendingRebuild = true; return; }
            RunBuildAndVerifyAsync();
        };
        _chkRewrap.Margin = Padding.Empty;

        Ui.DarkCheck(_chkRecoverySheet);
        _chkRecoverySheet.AutoSize = false;
        _chkRecoverySheet.Dock = DockStyle.Fill;
        _chkRecoverySheet.AutoEllipsis = true;
        _chkRecoverySheet.Text = "Export companion flash_and_recovery.md (SHA-256, Flashback name, FPT/AFU/CH341A commands, Error 26/280/318/368 fixes)";
        _chkRecoverySheet.Checked = true;
        _chkRecoverySheet.AccessibleName = "Export the companion flash_and_recovery.md sheet";
        UiTip.Set(_chkRecoverySheet, _chkRecoverySheet.Text);
        _chkRecoverySheet.Margin = Padding.Empty;

        optLayout.Controls.Add(_lblSummary, 0, 0);
        optLayout.Controls.Add(_progress, 1, 0);
        optLayout.Controls.Add(_chkRewrap, 0, 1);
        optLayout.SetColumnSpan(_chkRewrap, 2);
        optLayout.Controls.Add(_chkRecoverySheet, 0, 2);
        optLayout.SetColumnSpan(_chkRecoverySheet, 2);
        cardOptions.Content.Controls.Add(optLayout);

        // ---- Cards: verification checks (top) | byte-diff summary (bottom) ----
        var cardsLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Ui.Bg, Margin = Padding.Empty, Padding = Padding.Empty };
        cardsLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        cardsLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 52f));
        cardsLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 48f));

        var cardChecks = new UiCard
        {
            Title = "Verification checks",
            Subtitle = "Size, checksums, FIT pointers & pad-file invariance",
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 12),
            Compact = true,
        };
        Ui.DarkGrid(_gridChecks);
        _gridChecks.Dock = DockStyle.Fill;
        _gridChecks.AccessibleName = "Verification checks";
        _gridChecks.Columns.Add(Ui.GridCol("Status", 76));
        _gridChecks.Columns.Add(Ui.GridCol("Check", 250));
        _gridChecks.Columns.Add(Ui.GridCol("Detail", 460, fill: true));
        cardChecks.Content.Controls.Add(_gridChecks);

        var cardDiff = new UiCard
        {
            Title = "Byte diff & integrity summary",
            Subtitle = "Output SHA-256, changed ranges and touched protected regions",
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Compact = true,
        };
        _txtDiff.Multiline = true;
        _txtDiff.ReadOnly = true;
        _txtDiff.ScrollBars = ScrollBars.Vertical;
        _txtDiff.WordWrap = true;
        _txtDiff.BackColor = Ui.Input;
        _txtDiff.ForeColor = Ui.Text;
        _txtDiff.BorderStyle = BorderStyle.None;
        _txtDiff.Font = Ui.MonoSmall;
        _txtDiff.Dock = DockStyle.Fill;
        _txtDiff.AccessibleName = "Byte diff and integrity summary";
        var diffHost = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Input, Padding = new Padding(8, 6, 8, 6) };
        diffHost.Controls.Add(_txtDiff);
        cardDiff.Content.Controls.Add(diffHost);

        cardsLayout.Controls.Add(cardChecks, 0, 0);
        cardsLayout.Controls.Add(cardDiff, 0, 1);

        _contentLayout.Controls.Add(_dangerBanner, 0, 0);
        _contentLayout.Controls.Add(_lblGuidance, 0, 1);
        _contentLayout.Controls.Add(cardOptions, 0, 2);
        _contentLayout.Controls.Add(cardsLayout, 0, 3);
        content.Controls.Add(_contentLayout);

        // ---- Bottom action bar ----
        var footer = UiDialogShell.Footer(out var left, out var right);
        _bRebuild.Text = "Re-run verify";
        _bRebuild.Glyph = "play";
        _bRebuild.Variant = UiButtonVariant.Secondary;
        _bRebuild.AutoFit = true;
        _bRebuild.Margin = new Padding(0, 0, 8, 0);
        _bRebuild.AccessibleName = "Re-run the build and verification";
        UiTip.Set(_bRebuild, "Rebuild the image and re-run all verification checks");
        _bRebuild.Click += (_, _) => RunBuildAndVerifyAsync();

        _bExportLog.Text = "Export changelog…";
        _bExportLog.Glyph = "doc";
        _bExportLog.Variant = UiButtonVariant.Secondary;
        _bExportLog.AutoFit = true;
        _bExportLog.AccessibleName = "Export the modification changelog";
        UiTip.Set(_bExportLog, "Export the modification changelog as Markdown");
        _bExportLog.Click += (_, _) => ExportChangelog();

        left.Controls.Add(_bRebuild);
        left.Controls.Add(_bExportLog);

        _bWrite.Text = "Write ROM to disk…";
        _bWrite.Glyph = "save";
        _bWrite.Variant = UiButtonVariant.Primary;
        _bWrite.AutoFit = true;
        _bWrite.Enabled = false;
        _bWrite.Margin = new Padding(0, 0, 8, 0);
        _bWrite.AccessibleName = "Write the verified ROM to disk";
        UiTip.Set(_bWrite, "Write the verified firmware image to disk");
        _bWrite.Click += (_, _) => WriteOutputRom();

        _bClose.Text = "Close";
        _bClose.Variant = UiButtonVariant.Secondary;
        _bClose.AutoFit = true;
        _bClose.DialogResult = DialogResult.Cancel;
        _bClose.AccessibleName = "Close without writing";
        _bClose.Click += (_, _) => Close();

        right.Controls.Add(_bWrite);
        right.Controls.Add(_bClose);

        AcceptButton = _bWrite;
        CancelButton = _bClose;

        Controls.Add(content);
        Controls.Add(footer);
        Controls.Add(_header);
        content.BringToFront();
    }

    private void SetDangerBannerVisible(bool visible)
    {
        _dangerBanner.Visible = visible;
        _contentLayout.RowStyles[0].Height = visible ? 118f : 0f;
        _contentLayout.PerformLayout();
    }

    private async void RunBuildAndVerifyAsync()
    {
        if (IsDisposed || Disposing) return;
        if (_buildBusy)
        {
            // Serialize rebuilds: a checkbox toggle during a build queues one re-run instead of
            // launching a second concurrent build that can finish out of order and overwrite results.
            _pendingRebuild = true;
            return;
        }
        _buildBusy = true;
        int gen = ++_buildGen;
        try
        {
            // Never leave a PREVIOUS build's result writeable: if this rebuild throws, the Write button
            // must stay disabled instead of writing stale OutputBytes computed from older settings.
            _buildResult = null;
            _diff = null;
            _brickGateActive = false;
            _progress.Visible = true;
            _bWrite.Enabled = false;
            _bRebuild.Enabled = false;
            _chkRewrap.Enabled = false;
            _gridChecks.Rows.Clear();
            _txtDiff.Text = "Rebuilding image off UI thread…";
            _lblSummary.Text = "Rebuilding firmware image and verifying checksums, FIT pointers & protected ranges…";
            UiTip.Set(_lblSummary, _lblSummary.Text);

            bool rewrap = _chkRewrap.Visible && _chkRewrap.Checked;
            try
            {
                var (res, diff) = await Task.Run(() =>
                {
                    var built = _session.BuildAndVerify(allowProtectedOverride: true, rewrapOuter: rewrap);
                    byte[] baseline = rewrap ? _session.OriginalFileBytes : _session.Image.RawBytes;
                    var d = built.Success ? ByteDiff.Compare(baseline, built.OutputBytes) : null;
                    return (built, d);
                });

                if (IsDisposed || Disposing || gen != _buildGen) return;
                _buildResult = res;
                _diff = diff;
                RenderResults(res, diff);
            }
            catch (Exception ex)
            {
                if (IsDisposed || Disposing || gen != _buildGen) return;
                _lblSummary.Text = "Build failed: " + ex.Message;
                _lblSummary.ForeColor = Ui.Critical;
                UiTip.Set(_lblSummary, _lblSummary.Text);
                _txtDiff.Text = ex.ToString();
            }
        }
        catch { /* guard async void boundary */ }
        finally
        {
            _buildBusy = false;
            if (!IsDisposed && !Disposing)
            {
                _progress.Visible = false;
                _bRebuild.Enabled = true;
                _chkRewrap.Enabled = true;
                UpdateWriteButtonState();
                if (_pendingRebuild)
                {
                    _pendingRebuild = false;
                    RunBuildAndVerifyAsync();
                }
            }
        }
    }

    private void RenderResults(BuildResult res, DiffSummary? diff)
    {
        var sec = _session.Security;
        bool hasBootGuard = sec.BootGuard.Profile is BootGuardProfile.Verified or BootGuardProfile.VerifiedAndMeasured
                            or BootGuardProfile.ForceVerified or BootGuardProfile.ForceVerifiedAndMeasured
                            or BootGuardProfile.UnknownConfigured or BootGuardProfile.Provisioned;
        bool hasPsb = sec.AmdPsbSigned;
        var touched = res.TouchedProtectedRanges.ToList();
        if (diff != null && touched.Count == 0)
            touched.AddRange(sec.CheckModifiedRanges(diff.Ranges.Select(r => (r.Start, r.Length))));

        _brickGateActive = hasBootGuard || hasPsb || touched.Count > 0;
        if (_brickGateActive)
        {
            var reasons = new List<string>();
            if (hasBootGuard) reasons.Add($"Intel Boot Guard {sec.BootGuard.Profile} active");
            if (hasPsb) reasons.Add("AMD Platform Secure Boot (PSB) signing detected");
            if (touched.Count > 0) reasons.Add($"{touched.Count} protected/IBB range(s) modified ({string.Join(", ", touched.Take(3).Select(t => t.Name))})");

            _lblDangerText.Text = "ANTI-BRICK GATE TRIGGERED: " + string.Join("  •  ", reasons) +
                                  "\nFlashing a modified ROM on a Boot-Guard/PSB-fused board or inside a FIT Type 0x07 IBB No-Fly Zone can permanently brick the system.";
            UiTip.Set(_lblDangerText, _lblDangerText.Text);
            SetDangerBannerVisible(true);
        }
        else
        {
            SetDangerBannerVisible(false);
        }

        if (!res.Success)
        {
            _lblSummary.Text = $"Rebuild FAILED: {res.Error}";
            _lblSummary.ForeColor = Ui.Critical;
            UiTip.Set(_lblSummary, _lblSummary.Text);
            _txtDiff.Text = $"Error: {res.Error}\r\n" + string.Join("\r\n", res.Warnings);
            return;
        }

        _lblSummary.ForeColor = res.Verification.Passed ? Ui.Safe : Ui.Warning;
        _lblSummary.Text = $"{res.Summary}  •  Verification: {(res.Verification.Passed ? "PASSED" : "WARNINGS/ISSUES")}";
        UiTip.Set(_lblSummary, _lblSummary.Text);

        _gridChecks.Rows.Add(res.SizePreserved ? "PASS" : "WARN", "ROM Size Preserved",
            $"{res.OutputBytes.Length:N0} B (GapMode={res.ZeroShiftGapMode})");
        _gridChecks.Rows[0].Cells[0].Style.ForeColor = res.SizePreserved ? Ui.Safe : Ui.Warning;

        foreach (var chk in res.Verification.Checks)
        {
            int r = _gridChecks.Rows.Add(chk.Passed ? "PASS" : "FAIL", chk.Name, chk.Detail);
            _gridChecks.Rows[r].Cells[0].Style.ForeColor = chk.Passed ? Ui.Safe : Ui.Critical;
        }

        foreach (var w in res.Warnings.Concat(res.Verification.Warnings))
        {
            int r = _gridChecks.Rows.Add("WARN", "Warning", w);
            _gridChecks.Rows[r].Cells[0].Style.ForeColor = Ui.Warning;
        }

        foreach (var err in res.Verification.Errors)
        {
            int r = _gridChecks.Rows.Add("FAIL", "Verification Error", err);
            _gridChecks.Rows[r].Cells[0].Style.ForeColor = Ui.Critical;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Output Size:      {res.OutputBytes.Length:N0} bytes (SizePreserved={res.SizePreserved}, ZeroShiftGapMode={res.ZeroShiftGapMode})");
        sb.AppendLine($"Output SHA-256:   {HexUtil.ComputeSha256Hex(res.OutputBytes)}");
        if (diff != null)
        {
            sb.AppendLine($"Changed Bytes:    {diff.TotalChangedBytes:N0} byte(s) across {diff.Ranges.Count} contiguous range(s)");
            sb.AppendLine();
            foreach (var r in diff.Ranges.Take(40))
                sb.AppendLine($"  Diff Range: 0x{r.Start:X8} .. 0x{r.End:X8}  ({r.Length:N0} B)");
            if (diff.Ranges.Count > 40)
                sb.AppendLine($"  … and {diff.Ranges.Count - 40} more diff range(s).");
        }
        if (touched.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("TOUCHED PROTECTED / IBB RANGES:");
            foreach (var pr in touched)
                sb.AppendLine($"  ! [{pr.Severity}] {pr.Name} (0x{pr.Offset:X8}..0x{pr.EndOffset:X8}) — {pr.Reason}");
        }
        if (_session.Detection.Container.WrapperKind == WrapperKind.AsusCap)
        {
            sb.AppendLine();
            sb.AppendLine("ASUS .CAP FLASH GUIDANCE:");
            sb.AppendLine("  * Modified .CAP capsules fail EZ Flash / ASUS EZ Update signature checks — flash with USB BIOS FlashBack (FAT32, <MODEL>.CAP) or an SPI programmer.");
            sb.AppendLine("  * Keep the original vendor CAP and a verified SPI dump; FlashBack only recovers when the BootBlock is intact.");
        }
        _txtDiff.Text = sb.ToString();
    }

    private void UpdateWriteButtonState()
    {
        bool canWrite = _buildResult is { Success: true } && (!_brickGateActive || _chkOverrideGate.Checked);
        _bWrite.Enabled = canWrite;
    }

    private void ExportChangelog()
    {
        using var dlg = new SaveFileDialog
        {
            Title = "Export Modification Changelog",
            FileName = Path.GetFileNameWithoutExtension(_session.FileName) + "_changelog.md",
            Filter = "Markdown (*.md)|*.md|Text (*.txt)|*.txt|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            File.WriteAllText(dlg.FileName, _session.ExportChangelogMarkdown(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not export the changelog:" + Environment.NewLine + Environment.NewLine + ex.Message,
                "Export Changelog", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void WriteOutputRom()
    {
        if (_buildResult is not { Success: true } res) return;
        bool rewrap = _chkRewrap.Visible && _chkRewrap.Checked;
        // Only claim a wrapped extension when the payload was actually re-wrapped: a size-changing
        // rebuild falls back to raw output even with the checkbox ticked.
        bool wrapped = res.OuterRewrapped;
        string defExt = wrapped && Path.GetExtension(_session.FileName).Length > 0
            ? ".edited" + Path.GetExtension(_session.FileName)
            : ".edited.rom";

        using var dlg = new SaveFileDialog
        {
            Title = "Write Modified Firmware Image",
            FileName = DialogDir.DefaultOutputName(_session.FilePath, defExt),
            Filter = "Firmware Image (*.rom;*.bin;*.cap;*.fd)|*.rom;*.bin;*.cap;*.fd|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        bool romWritten = false;
        try
        {
            File.WriteAllBytes(dlg.FileName, res.OutputBytes);
            romWritten = true;

            if (_chkRecoverySheet.Checked)
            {
                string sheetPath = Path.Combine(
                    Path.GetDirectoryName(dlg.FileName) ?? "",
                    Path.GetFileNameWithoutExtension(dlg.FileName) + ".flash_and_recovery.md");
                string md = _session.GenerateFlashRecoverySheet(res, Path.GetFileName(dlg.FileName), rewrap);
                File.WriteAllText(sheetPath, md, Encoding.UTF8);
                WrittenRecoverySheetPath = sheetPath;
            }

            WrittenFilePath = dlg.FileName;

            // The verified image is on disk: mark session committed without reverting in-memory edits
            // (MainShellForm will immediately reload the session from WrittenFilePath).
            _session.CommitSaved();

            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex)
        {
            if (romWritten)
            {
                // Partial success: the ROM is on disk but the companion sheet (or commit) failed.
                WrittenFilePath = dlg.FileName;
                var cont = MessageBox.Show(this,
                    "The firmware image was written to:" + Environment.NewLine + dlg.FileName + Environment.NewLine + Environment.NewLine +
                    "Writing the companion recovery sheet failed: " + ex.Message + Environment.NewLine + Environment.NewLine +
                    "Close the dialog and treat the save as complete? (Choose No to retry.)",
                    "Save & Verify", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (cont == DialogResult.Yes)
                {
                    _session.CommitSaved();
                    DialogResult = DialogResult.OK;
                    Close();
                }
            }
            else
            {
                MessageBox.Show(this,
                    "Could not write the firmware image:" + Environment.NewLine + Environment.NewLine + ex.Message,
                    "Save & Verify", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    public string? SavedFilePath => WrittenFilePath;
}
