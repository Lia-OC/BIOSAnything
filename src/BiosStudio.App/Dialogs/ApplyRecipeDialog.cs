using System.Text;
using BiosStudio.App.Controls;
using BiosStudio.App.Theme;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Safety;

namespace BiosStudio.App.Dialogs;

/// <summary>
/// Everything the Patch Studio apply flow hands to <see cref="ApplyRecipeDialog"/>: the recipe / parameter echo,
/// plan shape, the protected-region guard verdict and the <see cref="BiosRiskPolicy"/> confirmation.
/// </summary>
public sealed class ApplyRecipeRequest
{
    public string RecipeName { get; init; } = "";
    public string RecipeId { get; init; } = "";
    /// <summary>Entity kind shown in the title / header ("Recipe" by default; "UEFIPatch Pack" for pack applies).</summary>
    public string KindLabel { get; init; } = "Recipe";
    public string Category { get; init; } = "";
    public SecuritySeverity Risk { get; init; } = SecuritySeverity.Info;
    public string Summary { get; init; } = "";
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }
    public IReadOnlyList<string> PreviewSteps { get; init; } = Array.Empty<string>();
    public int SetupEdits { get; init; }
    public int PlanOperations { get; init; }
    public int RuntimeCommands { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public SafetyGateResult Guard { get; init; } = new();
    public RiskConfirmation Confirmation { get; init; } = new();
    public string SourcePath { get; init; } = "";
    public long SourceLength { get; init; }
    public string BackupPath { get; init; } = "";
    public bool BackupExists { get; init; }
    public WrapperKind WrapperKind { get; init; }
}

/// <summary>
/// Pre-apply confirmation for a Mod Recipe / UEFIPatch pack: v2 dialog shell (header bar with title, recipe name,
/// status chips and muted summary; scrollable card content with the wrapped checklist, every planned step and the
/// warnings / backup / flash-channel details; fixed acknowledgement gate; bottom bar with Cancel rightmost and the
/// primary Apply action to its left). All v1 guard/backup/acknowledgement semantics are preserved.
/// </summary>
public sealed class ApplyRecipeDialog : Form
{
    private static readonly Font HeaderFont = new(Ui.UIFont.FontFamily, 13F, FontStyle.Bold);

    private readonly ApplyRecipeRequest _req;

    // ---- Header ----
    private readonly UiDashStackPanel _header = new();
    private readonly Label _lblName = new();
    private readonly FlowLayoutPanel _chipFlow = new();
    private readonly UiChip _pillCategory = new();
    private readonly UiChip _pillRisk = new();
    private readonly UiChip _pillGuard = new();
    private readonly Label _lblSummary = new();

    // ---- Scrollable content ----
    private readonly UiScrollPanel _scroll = new();
    private readonly UiDashStackPanel _content = new();
    private readonly Label _lblStats = new();

    private readonly UiDashBanner _guidanceBanner = new();
    private readonly Label _lblGuidance = new();

    private readonly UiDashBanner _guardBanner = new();
    private readonly UiDashStackPanel _guardStack = new();
    private readonly Label _lblGuardTitle = new();
    private readonly Label _lblGuardDetail = new();
    private readonly Label _lblGuardHits = new();

    private readonly UiCard _checklistCard = new();
    private readonly UiRecipeTextBlock _txtChecklist = new();

    private readonly UiCard _stepsCard = new();
    private readonly Label _lblStepsCaption = new();
    private readonly UiStepTable _stepTable = new();

    private readonly UiCard _detailsCard = new();
    private readonly UiRecipeTextBlock _txtDetails = new();

    // ---- Acknowledgement gate ----
    private readonly Panel _gatePanel = new();
    private readonly UiDashStackPanel _gateStack = new();
    private readonly UiRecipeCheck _chkBackup = new();
    private readonly Label _lblBackupState = new();
    private readonly UiRecipeCheck _chkAck = new();
    private readonly UiRecipeCheck _chkBlockedOverride = new();

    // ---- Bottom bar ----
    private readonly Panel _bar = new();
    private readonly UiButton _bApply = new();
    private readonly UiButton _bCancel = new();

    /// <summary>True when the user kept "write pristine backup copy" ticked (default) and the file did not exist yet.</summary>
    public bool CreateBackup { get; private set; }

    /// <summary>True when the guard was BLOCKED and the user ticked the explicit override checkbox (CLI --allow-protected-regions).</summary>
    public bool BlockedOverrideAcknowledged { get; private set; }

    public ApplyRecipeDialog(ApplyRecipeRequest request)
    {
        _req = request ?? throw new ArgumentNullException(nameof(request));

        Text = $"Apply {_req.KindLabel} — {_req.RecipeName}";
        ClientSize = new Size(980, 860);
        MinimumSize = new Size(860, 700);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        Ui.DarkForm(this);

        BuildUi();
        AcceptButton = _bApply;
        CancelButton = _bCancel;
        ActiveControl = _chkAck; // never leave focus on a read-only text block (selects the whole text)
    }

    private bool IsBlocked => _req.Guard.Verdict == SafetyGateVerdict.Blocked;

    private void BuildUi()
    {
        var (gFg, gBg, gLabel) = GuardColors();

        // ================= Header bar =================
        _header.Dock = DockStyle.Top;
        _header.BackColor = Ui.Bar;
        _header.Spacing = 8;
        _header.Padding = new Padding(20, 14, 20, 12);
        _header.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Hair);
            e.Graphics.DrawLine(pen, 0, _header.Height - 1, _header.Width, _header.Height - 1);
        };

        _lblName.Text = $"Apply {_req.KindLabel} — {_req.RecipeName}";
        _lblName.Font = HeaderFont;
        _lblName.ForeColor = Ui.TextHi;
        _lblName.BackColor = Ui.Bar;
        _lblName.AutoSize = true;
        _lblName.UseMnemonic = false;
        _header.Add(_lblName, w => UiDashLayout.MeasureWrapped(_lblName, w));

        _chipFlow.BackColor = Ui.Bar;
        _chipFlow.WrapContents = true;
        _chipFlow.FlowDirection = FlowDirection.LeftToRight;
        _chipFlow.AutoSize = false;
        _pillCategory.Margin = new Padding(0, 0, 6, 0);
        _pillRisk.Margin = new Padding(0, 0, 6, 0);
        _pillGuard.Margin = new Padding(0, 0, 6, 0);
        _chipFlow.Controls.AddRange([_pillCategory, _pillRisk, _pillGuard]);

        var (riskFg, riskBg, riskLabel) = Ui.SeverityColors(_req.Risk);
        _pillCategory.Kind = UiChipKind.Accent;
        _pillCategory.Label = string.IsNullOrEmpty(_req.Category) ? _req.KindLabel : _req.Category;
        _pillRisk.Kind = RiskKind(_req.Risk);
        _pillRisk.Label = $"Risk: {riskLabel}";
        _pillGuard.Kind = GuardKind(_req.Guard.Verdict);
        _pillGuard.Label = $"Guard: {gLabel}";
        _header.Add(_chipFlow, w => UiDashLayout.FlowHeight(_chipFlow, w));

        _lblSummary.Text = _req.Summary ?? "";
        _lblSummary.Font = Ui.SmallFont;
        _lblSummary.ForeColor = Ui.Muted;
        _lblSummary.BackColor = Ui.Bar;
        _lblSummary.AutoSize = true;
        _lblSummary.UseMnemonic = false;
        _lblSummary.Visible = _lblSummary.Text.Length > 0;
        UiTip.Set(_lblSummary, _lblSummary.Text);
        _header.Add(_lblSummary, w => _lblSummary.Visible ? UiDashLayout.MeasureWrapped(_lblSummary, w) : 0);

        // ================= Scrollable content =================
        _scroll.Dock = DockStyle.Fill;
        _scroll.BackColor = Ui.Bg;
        _scroll.MaxContentWidth = 0;
        _scroll.SidePadding = 20;
        _scroll.TopPadding = 16;
        _scroll.BottomPadding = 16;

        _content.BackColor = Ui.Bg;
        _content.Spacing = 12;

        // Plan shape stats line
        _lblStats.Text = BuildStatsLine();
        _lblStats.Font = Ui.SmallFont;
        _lblStats.ForeColor = Ui.Muted;
        _lblStats.BackColor = Ui.Bg;
        _lblStats.AutoSize = true;
        _lblStats.UseMnemonic = false;
        _content.Add(_lblStats, w => UiDashLayout.MeasureWrapped(_lblStats, w));

        // Flash-channel guidance strip (ASUS .CAP → USB BIOS FlashBack, same wording as the Save dialog)
        bool isAsusCap = _req.WrapperKind == WrapperKind.AsusCap;
        _guidanceBanner.BackColor = Ui.WarningBg;
        _guidanceBanner.BorderColor = Ui.Mix(Ui.Warning, Ui.WarningBg, 0.55);
        _guidanceBanner.Visible = isAsusCap;
        _lblGuidance.Text = "ASUS .CAP detected: modified capsules are unsigned — flash with USB BIOS FlashBack " +
                            "(FAT32 USB, <MODEL>.CAP) or an external SPI programmer. EZ Flash rejects unsigned capsules; keep a verified SPI backup.";
        _lblGuidance.Font = Ui.UIFont;
        _lblGuidance.ForeColor = Ui.Warning;
        _lblGuidance.BackColor = Ui.WarningBg;
        _lblGuidance.AutoSize = true;
        _lblGuidance.UseMnemonic = false;
        _guidanceBanner.Controls.Add(_lblGuidance);
        _guidanceBanner.Layout += (_, _) =>
        {
            _lblGuidance.MaximumSize = new Size(Math.Max(40, _guidanceBanner.ClientSize.Width - 24), 0);
            _lblGuidance.Location = new Point(12, 8);
        };
        _content.Add(_guidanceBanner, w => !_guidanceBanner.Visible ? 0 : UiDashLayout.MeasureWrapped(_lblGuidance, w - 24) + 16);

        // Protected-region guard verdict banner
        _guardBanner.BackColor = gBg;
        _guardBanner.BorderColor = gFg;
        _guardBanner.Padding = new Padding(14, 10, 14, 10);
        _guardStack.BackColor = gBg;
        _guardStack.Spacing = 4;
        _guardStack.Dock = DockStyle.Top;

        _lblGuardTitle.Text = BuildGuardTitle();
        _lblGuardTitle.Font = Ui.NameFont;
        _lblGuardTitle.ForeColor = gFg;
        _lblGuardTitle.BackColor = gBg;
        _lblGuardTitle.AutoSize = true;
        _lblGuardTitle.UseMnemonic = false;
        _guardStack.Add(_lblGuardTitle, w => UiDashLayout.MeasureWrapped(_lblGuardTitle, w));

        _lblGuardDetail.Text = BuildGuardDetail();
        _lblGuardDetail.Font = Ui.SmallFont;
        _lblGuardDetail.ForeColor = gFg;
        _lblGuardDetail.BackColor = gBg;
        _lblGuardDetail.AutoSize = true;
        _lblGuardDetail.UseMnemonic = false;
        _guardStack.Add(_lblGuardDetail, w => UiDashLayout.MeasureWrapped(_lblGuardDetail, w));

        _lblGuardHits.Text = BuildGuardHits();
        _lblGuardHits.Font = Ui.MonoSmall;
        _lblGuardHits.ForeColor = Ui.Text;
        _lblGuardHits.BackColor = gBg;
        _lblGuardHits.AutoSize = true;
        _lblGuardHits.UseMnemonic = false;
        _lblGuardHits.Visible = _lblGuardHits.Text.Length > 0;
        _guardStack.Add(_lblGuardHits, w => _lblGuardHits.Visible ? UiDashLayout.MeasureWrapped(_lblGuardHits, w) : 0);

        _guardBanner.Controls.Add(_guardStack);
        _content.Add(_guardBanner, w => 20 + _guardStack.MeasureHeight(Math.Max(40, w - 28)));

        // Risk confirmation / pre-flash checklist card
        _checklistCard.Title = "Risk confirmation";
        _checklistCard.Subtitle = _req.Confirmation.Required
            ? "Required — reasons & pre-flash checklist"
            : "Not required by policy — pre-flash checklist";
        _checklistCard.BackColor = Ui.Card;
        _txtChecklist.Font = Ui.MonoSmall;
        _txtChecklist.BackColor = Ui.Input;
        _txtChecklist.ForeColor = Ui.Text;
        _txtChecklist.AccessibleName = "Risk confirmation reasons and pre-flash checklist";
        _txtChecklist.Text = BuildChecklistText();
        _txtChecklist.Dock = DockStyle.Fill;
        _checklistCard.Content.Controls.Add(_txtChecklist);
        _content.Add(_checklistCard, w => UiDashLayout.CardHeight(_checklistCard, _txtChecklist.MeasureHeight(UiDashLayout.CardInnerWidth(_checklistCard, w))));

        // Planned steps card (every step, wrapped)
        _stepsCard.Title = "Planned steps";
        _stepsCard.BackColor = Ui.Card;
        _lblStepsCaption.Text = $"{_req.PreviewSteps.Count} step(s) from the dry-run preview";
        _lblStepsCaption.Font = Ui.SmallFont;
        _lblStepsCaption.ForeColor = Ui.Muted;
        _lblStepsCaption.BackColor = Ui.Card;
        _lblStepsCaption.AutoSize = false;
        _lblStepsCaption.AutoEllipsis = true;
        _lblStepsCaption.TextAlign = ContentAlignment.MiddleRight;
        _lblStepsCaption.UseMnemonic = false;
        _lblStepsCaption.Size = new Size(260, 20);
        _stepsCard.HeaderRight = _lblStepsCaption;
        _stepTable.BackColor = Ui.Card;
        _stepTable.Dock = DockStyle.Fill;
        _stepTable.SetSteps(_req.PreviewSteps,
            "(the preview reported no planned steps — this recipe may only emit runtime commands)");
        _stepsCard.Content.Controls.Add(_stepTable);
        _content.Add(_stepsCard, w => UiDashLayout.CardHeight(_stepsCard, _stepTable.MeasureHeight(UiDashLayout.CardInnerWidth(_stepsCard, w))));

        // Warnings, backup & flash channel card
        _detailsCard.Title = "Warnings, backup & flash channel";
        _detailsCard.BackColor = Ui.Card;
        _txtDetails.Font = Ui.MonoSmall;
        _txtDetails.BackColor = Ui.Input;
        _txtDetails.ForeColor = Ui.Text;
        _txtDetails.AccessibleName = "Warnings, backup and flash channel details";
        _txtDetails.Text = BuildDetailsText();
        _txtDetails.Dock = DockStyle.Fill;
        _detailsCard.Content.Controls.Add(_txtDetails);
        _content.Add(_detailsCard, w => UiDashLayout.CardHeight(_detailsCard, _txtDetails.MeasureHeight(UiDashLayout.CardInnerWidth(_detailsCard, w))));

        _scroll.Content = _content;

        // ================= Acknowledgement gate (fixed above the buttons) =================
        _gatePanel.Dock = DockStyle.Bottom;
        _gatePanel.BackColor = Ui.Bar;
        _gatePanel.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Hair);
            e.Graphics.DrawLine(pen, 0, 0, _gatePanel.Width, 0);
        };

        _gateStack.BackColor = Ui.Bar;
        _gateStack.Spacing = 6;
        _gateStack.Padding = new Padding(20, 12, 20, 10);
        _gateStack.Dock = DockStyle.Top;

        _chkBackup.Text = "Write pristine backup copy before saving";
        _chkBackup.Font = Ui.UIFont;
        _chkBackup.ForeColor = Ui.Text;
        _chkBackup.Checked = true;
        _chkBackup.Enabled = !_req.BackupExists && _req.BackupPath.Length > 0;
        _chkBackup.TabIndex = 0;
        _chkBackup.CheckedChanged += (_, _) => UpdateApplyState();
        _gateStack.Add(_chkBackup, w => _chkBackup.MeasureHeight(w));

        _lblBackupState.AutoSize = true;
        _lblBackupState.UseMnemonic = false;
        _lblBackupState.Font = Ui.SmallFont;
        _lblBackupState.ForeColor = _req.BackupExists ? Ui.Safe : Ui.Warning;
        _lblBackupState.BackColor = Ui.Bar;
        _lblBackupState.Text = _req.BackupPath.Length == 0
            ? "No backup path available"
            : (_req.BackupExists
                ? $"Pristine backup already present: {_req.BackupPath}"
                : $"Will create: {_req.BackupPath}");
        UiTip.Set(_lblBackupState, _req.BackupPath);
        _gateStack.Add(_lblBackupState, w => UiDashLayout.MeasureWrapped(_lblBackupState, w));

        _chkAck.Text = "I have a verified SPI backup (or full dump) of this ROM and a confirmed recovery path (USB FlashBack / programmer).";
        _chkAck.Font = Ui.UIFont;
        _chkAck.ForeColor = Ui.TextHi;
        _chkAck.CheckedChanged += (_, _) => UpdateApplyState();
        _chkAck.TabIndex = 1;
        _gateStack.Add(_chkAck, w => _chkAck.MeasureHeight(w));

        _chkBlockedOverride.Text = $"I understand the guard is BLOCKED ({_req.Guard.BlockedHits.Count} hit(s) in protected regions) — Save ROM will also require the anti-brick override checkbox.";
        _chkBlockedOverride.Font = Ui.SmallFont;
        _chkBlockedOverride.ForeColor = Ui.Critical;
        _chkBlockedOverride.CheckedChanged += (_, _) => UpdateApplyState();
        _chkBlockedOverride.Visible = IsBlocked;
        _chkBlockedOverride.TabIndex = 2;
        _gateStack.Add(_chkBlockedOverride, w => _chkBlockedOverride.Visible ? _chkBlockedOverride.MeasureHeight(w) : 0);

        _gatePanel.Controls.Add(_gateStack);
        _gatePanel.Resize += (_, _) => LayoutGate();
        _gatePanel.Layout += (_, _) => LayoutGate();

        // ================= Bottom action bar: [Apply] [Cancel] =================
        _bar.Dock = DockStyle.Bottom;
        _bar.BackColor = Ui.Bar;
        _bar.Height = 56;
        _bar.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Hair);
            e.Graphics.DrawLine(pen, 0, 0, _bar.Width, 0);
        };

        _bApply.Text = "Apply && Queue"; // "&&" renders a literal "&" in UiButton's TextRenderer paint
        _bApply.AccessibleName = "Apply & Queue";
        _bApply.UseMnemonic = false;
        _bApply.Glyph = "bolt";
        _bApply.Variant = UiButtonVariant.Primary;
        _bApply.AutoFit = true;
        _bApply.Enabled = false;
        _bApply.TabIndex = 0;
        _bApply.Click += (_, _) =>
        {
            CreateBackup = _chkBackup.Enabled && _chkBackup.Checked;
            BlockedOverrideAcknowledged = IsBlocked && _chkBlockedOverride.Checked;
            DialogResult = DialogResult.OK;
            Close();
        };

        _bCancel.Text = "Cancel";
        _bCancel.Variant = UiButtonVariant.Secondary;
        _bCancel.AutoFit = true;
        _bCancel.UseMnemonic = false;
        _bCancel.TabIndex = 1;
        _bCancel.Click += (_, _) =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        };

        _bar.Controls.AddRange([_bApply, _bCancel]);
        _bar.Layout += (_, _) => LayoutBar();
        _bar.Resize += (_, _) => LayoutBar();

        // Dock order (same pattern as v1): Fill first, bottom strips inner->outer, top header last, then Fill front.
        Controls.Add(_scroll);
        Controls.Add(_gatePanel);
        Controls.Add(_bar);
        Controls.Add(_header);
        _scroll.BringToFront();

        UpdateApplyState();
        LayoutGate();
        LayoutBar();
    }

    private void LayoutGate()
    {
        if (IsDisposed || Disposing) return;
        int w = Math.Max(200, _gatePanel.ClientSize.Width);
        int h = _gateStack.MeasureHeight(w) + 1;
        if (_gatePanel.Height != h) _gatePanel.Height = h;
    }

    private void LayoutBar()
    {
        if (IsDisposed || Disposing) return;
        int w = _bar.ClientSize.Width;
        int y = Math.Max(0, (_bar.ClientSize.Height - _bCancel.Height) / 2);
        _bCancel.Location = new Point(Math.Max(0, w - 20 - _bCancel.Width), y);
        _bApply.Location = new Point(Math.Max(0, _bCancel.Left - 8 - _bApply.Width), y);
    }

    private static UiChipKind RiskKind(SecuritySeverity sev) => sev switch
    {
        SecuritySeverity.CriticalBrickRisk => UiChipKind.Danger,
        SecuritySeverity.Danger => UiChipKind.Danger,
        SecuritySeverity.Warning => UiChipKind.Warning,
        _ => UiChipKind.Info,
    };

    private static UiChipKind GuardKind(SafetyGateVerdict verdict) => verdict switch
    {
        SafetyGateVerdict.Blocked => UiChipKind.Danger,
        SafetyGateVerdict.ConfirmRequired => UiChipKind.Warning,
        _ => UiChipKind.Success,
    };

    private (Color Fg, Color Bg, string Label) GuardColors() => _req.Guard.Verdict switch
    {
        SafetyGateVerdict.Blocked => (Ui.Critical, Ui.CriticalBg, "BLOCKED"),
        SafetyGateVerdict.ConfirmRequired => (Ui.Warning, Ui.WarningBg, "CONFIRM"),
        _ => (Ui.Safe, Ui.SafeBg, "ALLOW"),
    };

    private void UpdateApplyState()
    {
        bool ok = _chkAck.Checked && (!IsBlocked || _chkBlockedOverride.Checked);
        _bApply.Enabled = ok;
        _lblStats.ForeColor = ok ? Ui.Text : Ui.Muted;
        _lblStats.Invalidate();
    }

    private string BuildStatsLine()
    {
        string p = FormatParameters(_req.Parameters);
        return $"Setup edits: {_req.SetupEdits}   •   Plan ops: {_req.PlanOperations}   •   Steps: {_req.PreviewSteps.Count}   " +
               $"•   Runtime commands: {_req.RuntimeCommands}   •   Parameters: {p}";
    }

    internal static string FormatParameters(IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters == null || parameters.Count == 0) return "(defaults)";
        return string.Join(", ", parameters.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv => $"{kv.Key}={kv.Value}"));
    }

    private string BuildGuardTitle()
    {
        var g = _req.Guard;
        return g.Verdict switch
        {
            SafetyGateVerdict.Blocked => $"PROTECTED-REGION GUARD: BLOCKED — {g.BlockedHits.Count} edit hit(s) in {g.BlockedHits.Select(h => h.Zone.Name).Distinct().Count()} protected region(s)",
            SafetyGateVerdict.ConfirmRequired => $"PROTECTED-REGION GUARD: CONFIRM REQUIRED — {g.ConfirmHits.Count} edit hit(s) in confirm-tier region(s)",
            _ => "PROTECTED-REGION GUARD: ALLOW — no protected-region hits",
        };
    }

    private string BuildGuardDetail()
    {
        var g = _req.Guard;
        switch (g.Verdict)
        {
            case SafetyGateVerdict.Blocked:
                return $"{g.EditsEvaluated} intended edit(s) checked against {g.Zones.Count} protection zone(s). Protected regions are refused by default " +
                       "because editing them bricks the board or breaks verified boot. Prefer different parameters or another recipe.";
            case SafetyGateVerdict.ConfirmRequired:
                return $"{g.EditsEvaluated} intended edit(s) checked against {g.Zones.Count} protection zone(s). Confirm-tier zones (e.g. Setup-default dual-sync " +
                       "record writes, NVRAM/FTW) are allowed with explicit confirmation — review the reasons and checklist below.";
            default:
                return $"{g.EditsEvaluated} intended edit(s) checked against {g.Zones.Count} protection zone(s) (BootBlock, NVRAM/FTW, Intel FD/ME/GbE, AMD $PSP/$BHD, " +
                       "Boot Guard IBB/ACM, PSB). Every planned edit stays outside them.";
        }
    }

    private string BuildGuardHits() => FormatGuardHits(_req.Guard.Hits);

    internal static string FormatGuardHits(IReadOnlyList<SafetyGateHit> hits)
    {
        if (hits.Count == 0) return "";
        var sb = new StringBuilder();
        var ordered = hits.OrderBy(h => h.OverlapOffset).ToList();
        int shown = Math.Min(2, ordered.Count);
        for (int i = 0; i < shown; i++)
        {
            var h = ordered[i];
            string tier = h.EffectiveEnforcement == SafetyEnforcement.Block ? "BLOCK  " : "CONFIRM";
            sb.Append($"[{tier}] {h.Zone.Name} @0x{h.Zone.Offset:X8}..0x{h.Zone.EndOffset:X8}  ←  edit '{h.Edit.Label}'");
            if (i < ordered.Count - 1) sb.AppendLine();
        }
        if (ordered.Count > 2) sb.Append($"… and {ordered.Count - 2} more hit(s) — full list is printed in the apply summary.");
        return sb.ToString();
    }

    private string BuildChecklistText()
    {
        var sb = new StringBuilder();
        var c = _req.Confirmation;
        if (c.Required)
        {
            sb.AppendLine("RISK CONFIRMATION: REQUIRED");
            sb.AppendLine("Reasons:");
            foreach (var r in c.Reasons) sb.AppendLine("  - " + r);
        }
        else
        {
            sb.AppendLine("RISK CONFIRMATION: NOT REQUIRED by policy");
            sb.AppendLine("  No declared high risk, no default-rewrite / structural ops, no Boot Guard / PSB / BIOS Guard,");
            sb.AppendLine("  and no confirm-tier protected-region hits for this recipe.");
        }
        sb.AppendLine();
        sb.AppendLine("PRE-FLASH CHECKLIST (always recommended):");
        foreach (var line in c.Checklist) sb.AppendLine("  [ ] " + line);
        sb.AppendLine();
        sb.AppendLine("WHAT THIS DIALOG DOES NOT DO");
        sb.AppendLine("  * Applying only queues the edits in memory — nothing is written until Save ROM rebuilds,");
        sb.AppendLine("    verifies and writes the image (and its own anti-brick gate still applies there).");
        sb.AppendLine("  * The dry-build write report shown after Apply is a verification of the queued plan, not a flash.");
        return sb.ToString();
    }

    /// <summary>Warnings, backup/recovery and flash-channel guidance (the planned steps are listed in full in the steps table).</summary>
    private string BuildDetailsText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"WARNINGS ({_req.Warnings.Count}):");
        foreach (var w in _req.Warnings) sb.AppendLine("  ! " + w);
        if (_req.Warnings.Count == 0) sb.AppendLine("  (none)");
        sb.AppendLine();

        sb.AppendLine("BACKUP & RECOVERY:");
        sb.AppendLine($"  Source ROM : {_req.SourcePath} ({_req.SourceLength:N0} B)");
        sb.AppendLine($"  Backup copy: {(_req.BackupPath.Length > 0 ? _req.BackupPath : "(not available)")}" +
                      (_req.BackupPath.Length == 0 ? "" : _req.BackupExists ? "  [already exists]" : "  [will be created]"));
        sb.AppendLine("  Keep the untouched vendor ROM; a backup is only useful if it is a full SPI dump of this exact board.");
        sb.AppendLine();

        sb.AppendLine("FLASH CHANNEL:");
        switch (_req.WrapperKind)
        {
            case WrapperKind.AsusCap:
                sb.AppendLine("  ASUS .CAP: USB BIOS FlashBack (FAT32 USB, <MODEL>.CAP) or an external SPI programmer.");
                sb.AppendLine("  EZ Flash rejects unsigned capsules after modification.");
                break;
            case WrapperKind.None:
                sb.AppendLine("  Raw ROM: external SPI programmer (CH341A clip) or vendor service tool; vendor updaters refuse modified images.");
                break;
            default:
                sb.AppendLine($"  {_req.WrapperKind} wrapper: vendor flash tool / USB recovery; the wrapper signature is invalid after modification.");
                break;
        }
        return sb.ToString();
    }
}
