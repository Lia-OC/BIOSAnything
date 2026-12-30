using System.Buffers.Binary;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Hii;

/// <summary>
/// Flash/BIOS/SMM write-lock question discovered by <see cref="UefiSetupModel.FindFlashLockQuestions"/>
/// with ready-to-run zero-flash <c>setup_var_cv</c> and <c>AMISetupWriter</c> commands.
/// </summary>
public sealed class FlashLockQuestionInfo
{
    public required SetupQuestion Question { get; init; }
    public long RecommendedValue { get; init; }
    public string RecommendedLabel { get; init; } = "";
    public string? SetupVarCommand { get; init; }
    public string? AmiSetupWriterCommand { get; init; }
    public string? RuEfiHint { get; init; }
}

/// <summary>
/// Concrete UEFI implementation of <see cref="ISetupModel"/>.
/// Wires Setup IFR &amp; Strings, AMI SetupData (FE612B72), AMITSE (B1DA0ADF),
/// NVRAM Dual-Sync Defaults (AMI StdDefaults/MfgDefaults 4599D26F and EDK2 $VSS),
/// and double-compressed inner Setup files (<see cref="InnerPayloadCtx"/>) into a single
/// transactional <see cref="FirmwarePatchPlan"/>.
/// </summary>
public sealed class UefiSetupModel : ISetupModel
{
    private readonly List<SetupMenuEntry> _menuEntries = new();
    private readonly List<SetupForm> _forms = new();
    private readonly List<SetupQuestion> _allQuestions = new();
    private readonly List<SetupSuppression> _suppressions = new();
    private readonly List<SetupEdit> _pendingEdits = new();
    private readonly List<string> _diagnostics = new();
    private readonly Stack<Action> _undoStack = new();

    // QC 2026-12-30 E1: one UefiSetupModel can be shared across threads (UefiFirmwareImage caches Setup with a
    // thread-safe Lazy). Every mutator and every blob-state reader/planner serialises on this lock.
    private readonly object _sync = new();

    private readonly BlobDoc _setupDoc;
    private readonly BlobDoc? _setupDataDoc;
    private readonly BlobDoc? _amitseDoc;
    private readonly List<BlobDoc> _nvramDocs = new();
    private readonly SpfSetupData? _spf;
    private readonly List<NvarVarSlot> _nvarVars = new();

    private sealed class NvarVarSlot
    {
        public required NvramDefaultRecord Record { get; init; }
        public int DocIndex { get; init; }
        public required NvramDefaultVariable Variable { get; init; }
        public bool IsFailsafe { get; init; }
    }

    public FirmwareFamily Family { get; }
    public string SourceDescription { get; }
    public int SetupSectionOffset { get; }
    public int SetupBlobOffset { get; }
    /// <summary>
    /// QC 2026-12-30 E2: length of the leading writable prefix of the Setup blob. Equals the Setup section payload
    /// length; on images where <c>AmiAptioAdapter.MergeSiblingHiiModules</c> appended read-only sibling HII module
    /// payloads behind it, the merged tail is beyond this length and cannot be written back.
    /// </summary>
    public int SetupBlobWritableLength { get; }
    public InnerPayloadCtx? InnerPayload { get; }
    public int SetupDataSectionOffset { get; }
    public int SetupDataBlobOffset { get; }
    public int AmitseSectionOffset { get; }
    public int AmitseBlobOffset { get; }

    internal byte[]? SetupDataBytes => _setupDataDoc?.Original;
    internal byte[]? AmitseBytes => _amitseDoc?.Original;

    /// <summary>Parsed <c>$SPF</c> Setupdata tables; null when the section was absent/unparseable (fingerprint fallback).</summary>
    public SpfSetupData? SpfData => _spf;

    public BrowserModel Browser { get; }
    public List<StringPackageRec> StringPackages { get; }
    public List<FormPackageRec> FormPackages { get; }
    public SuppWhyIndex WhyIndex { get; }
    public List<NvramDefaultRecord> NvramDefaults { get; }

    /// <summary>
    /// Root-menu tabs derived from AMITSE (B1DA0ADF) / <c>$SPF</c> in display order, with the derivation evidence
    /// (<see cref="AmitseRootMenu.Method"/>, runs, excluded pages). Empty/method none when the image has no AMITSE
    /// root menu (e.g. single-form-set synthetic blobs); <see cref="ISetupModel.MenuEntries"/> then falls back to
    /// the legacy AMITSE scan and, last, one entry per form set.
    /// </summary>
    public AmitseRootMenu RootMenu { get; private set; } = new();

    /// <summary>Display-order top-level tabs (the same list as <see cref="RootMenu"/>.<see cref="AmitseRootMenu.Entries"/>).</summary>
    public IReadOnlyList<AmitseMenuListEntry> RootTabs => RootMenu.Entries;

    /// <summary>AMD per-family variant model tagged on this model (empty when the image has no AMD family stores).</summary>
    public AmdVariantModel Variants => AmdVariants.For(this);

    /// <summary>Active AMD variant id (null = unknown/auto: every family is shown).</summary>
    public string? ActiveVariantId => Variants.ActiveVariantId;

    /// <summary>Selects the active AMD variant (<c>cpu-rpl</c>, <c>RPL</c>, <c>auto</c>/<c>all</c>/null = show all).</summary>
    public bool SetActiveVariant(string? variantIdOrAlias) => Variants.SetActiveVariant(variantIdOrAlias);

    public IReadOnlyList<SetupMenuEntry> MenuEntries => _menuEntries;
    public IReadOnlyList<SetupForm> Forms => _forms;
    public IReadOnlyList<SetupQuestion> AllQuestions => _allQuestions;
    public IReadOnlyList<SetupSuppression> Suppressions => _suppressions;
    /// <summary>Snapshot copy of the pending-edit list (safe to enumerate while another thread edits).</summary>
    public IReadOnlyList<SetupEdit> PendingEdits
    {
        get { lock (_sync) return _pendingEdits.ToArray(); }
    }
    public IReadOnlyList<string> Diagnostics => _diagnostics;

    public bool CanEditDefaults => true;
    public bool CanToggleVisibility => _suppressions.Any(s => s.CanToggle) || _setupDataDoc != null;
    public bool CanRenameStrings => StringPackages.Count > 0;
    public bool SupportsDualSyncDefaults => _nvramDocs.Count > 0 || _setupDataDoc != null;

    public UefiSetupModel(
        FirmwareFamily family,
        string sourceDescription,
        byte[] setupBlob,
        int setupSectionOffset,
        int setupBlobOffset,
        InnerPayloadCtx? innerPayload,
        List<StringPackageRec> stringPackages,
        List<FormPackageRec> formPackages,
        byte[]? setupDataBytes = null,
        int setupDataSectionOffset = -1,
        int setupDataBlobOffset = -1,
        byte[]? amitseBytes = null,
        int amitseSectionOffset = -1,
        int amitseBlobOffset = -1,
        List<NvramDefaultRecord>? nvramDefaults = null,
        int setupBlobWritableLength = -1)
    {
        Family = family;
        SourceDescription = sourceDescription;
        SetupSectionOffset = setupSectionOffset;
        SetupBlobOffset = setupBlobOffset;
        InnerPayload = innerPayload;
        SetupDataSectionOffset = setupDataSectionOffset;
        SetupDataBlobOffset = setupDataBlobOffset;
        AmitseSectionOffset = amitseSectionOffset;
        AmitseBlobOffset = amitseBlobOffset;

        _setupDoc = new BlobDoc(setupBlob, "Setup IFR", setupSectionOffset, setupBlobOffset);
        // Writable extent is the Setup section payload (default: whole blob); never larger than the blob itself.
        int writableLen = setupBlobWritableLength < 0 ? setupBlob.Length : Math.Min(setupBlobWritableLength, setupBlob.Length);
        SetupBlobWritableLength = Math.Max(0, writableLen);
        if (setupDataBytes != null)
            _setupDataDoc = new BlobDoc(setupDataBytes, "SetupData (FE612B72)", setupDataSectionOffset, setupDataBlobOffset);
        if (amitseBytes != null)
            _amitseDoc = new BlobDoc(amitseBytes, "AMITSE (B1DA0ADF)", amitseSectionOffset, amitseBlobOffset);

        StringPackages = stringPackages;
        FormPackages = formPackages;
        NvramDefaults = nvramDefaults ?? new List<NvramDefaultRecord>();

        // QC D8: bind every form package that did not come pre-bound (AMI Aptio, Phoenix, generic) to the
        // string package that actually owns its string IDs. AMI Setup concatenates many HII packages whose
        // string IDs restart at 1, so the old single global "first en-US package wins" map cross-contaminated
        // prompts/options between modules (X299 "Enable ADR" -> ATAPI/SCSI). ID containment is primary,
        // language + byte proximity are tie-breaks; BrowserModel still falls back to the global map (D2).
        if (FormPackages.Count > 0 && StringPackages.Count > 0)
        {
            foreach (var fp in FormPackages)
                if (fp.BoundStrings == null)
                    fp.BoundStrings = HiiScan.BindBestStringPackage(fp, StringPackages);
        }

        foreach (var nr in NvramDefaults)
        {
            _nvramDocs.Add(new BlobDoc(nr.OriginalData, $"{nr.StoreKind}:{nr.Name}", nr.SectionOffset, nr.DataOffset));
        }

        // NVAR default stores: StdDefaults/MfgDefaults payloads are themselves NVAR stores; index their inner
        // variables (offsets inside the payload) for default resolution and inner-slice dual-sync writes.
        for (int i = 0; i < NvramDefaults.Count; i++)
        {
            var nr = NvramDefaults[i];
            if (nr.StoreKind != "AMI-NVAR" || !nr.HasNestedStore) continue;
            bool isFail = nr.Name.Equals("MfgDefaults", StringComparison.OrdinalIgnoreCase);
            bool isStd = nr.Name.Equals("StdDefaults", StringComparison.OrdinalIgnoreCase);
            if (!isFail && !isStd) continue;
            foreach (var v in nr.DefaultVariables)
                _nvarVars.Add(new NvarVarSlot { Record = nr, DocIndex = i, Variable = v, IsFailsafe = isFail });
        }

        string ResolveStr(ushort id) => ResolveString(id);
        Browser = BrowserModel.Build(setupBlob, formPackages, ResolveStr);
        WhyIndex = SuppWhyIndex.Build(formPackages);

        if (setupDataBytes != null)
        {
            // Real $SPF section (parse tables → width-aware pairing) when present; otherwise the legacy 54-byte
            // sliding fingerprint (synthetic images / atypical old blobs). Never both.
            var spf = SpfSetupData.TryFind(setupDataBytes);
            if (spf != null && (spf.Version == SpfSetupData.VersionUefi || spf.Version == SpfSetupData.VersionFramework))
            {
                _spf = spf;
                Browser.ApplySetupData(spf);
                _diagnostics.Add($"SetupData $SPF v0x{spf.Version:X} parsed: {spf.FormSets.Count} form set(s), {spf.Variables.Count} variable(s), {spf.Pages.Count} page(s), {Browser.SpfMatched} matched control(s)");
                if (spf.LayoutGuid is Guid lg) _diagnostics.Add($"SetupData layout GUID {lg}");
                foreach (var p in spf.Problems.Take(10)) _diagnostics.Add($"SetupData: {p}");
            }
            else
            {
                Browser.FingerprintScan(setupDataBytes);
            }
        }
        if (amitseBytes != null)
            Browser.MenuScan(amitseBytes);

        foreach (var n in Browser.Notes) _diagnostics.Add(n);

        PopulateContracts(ResolveStr);
    }

    public string ResolveString(ushort stringId)
    {
        if (stringId == 0) return "";
        // Prefer en-US / English package first
        foreach (var sp in StringPackages)
            if (sp.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) && sp.Map.TryGetValue(stringId, out var s))
                return s;
        foreach (var sp in StringPackages)
            if (sp.Map.TryGetValue(stringId, out var s))
                return s;
        return $"(str 0x{stringId:X4})";
    }

    private void PopulateContracts(Func<ushort, string> resolve)
    {
        var pkgStringsByOff = new Dictionary<int, StringPackageRec>();
        foreach (var fp in FormPackages)
            if (fp.BoundStrings != null && !pkgStringsByOff.ContainsKey(fp.Offset))
                pkgStringsByOff[fp.Offset] = fp.BoundStrings;

        var suppMap = new Dictionary<BSupp, SetupSuppression>();
        foreach (var bs in Browser.Supps)
        {
            string condSummary = "";
            var refQids = new List<ushort>();
            if (bs.Ops != null && bs.OpIdx >= 0)
            {
                Func<ushort, string> localResolve = pkgStringsByOff.TryGetValue(bs.PkgOff, out var boundSp)
                    ? id => id == 0 ? "" : (boundSp.Map.TryGetValue(id, out var s) ? s : resolve(id))
                    : resolve;
                var why = SuppWhy.Describe(_setupDoc.Work, bs.Ops, bs.OpIdx, WhyIndex, localResolve, bs.PkgOff);
                condSummary = SuppWhy.Text(why);
                foreach (var r in why.Refs) refQids.Add(r.Qid);
            }
            var ss = new SetupSuppression
            {
                Index = bs.Index,
                Effect = bs.Effect,
                StartOffset = bs.Start,
                EndOffset = bs.End,
                Active = bs.Suppressed,
                CanToggle = bs.CanSplice,
                ConditionSummary = condSummary,
                EngineTag = bs,
            };
            ss.ReferencedQuestionIds.AddRange(refQids);
            _suppressions.Add(ss);
            suppMap[bs] = ss;
        }

        foreach (var bf in Browser.Forms)
        {
            string modLabel = !string.IsNullOrWhiteSpace(bf.ModuleName)
                ? (!string.IsNullOrWhiteSpace(bf.FormSetTitle) ? $"{bf.ModuleName} — {bf.FormSetTitle}" : bf.ModuleName)
                : (!string.IsNullOrWhiteSpace(bf.FormSetTitle) ? bf.FormSetTitle : SourceDescription);

            var sf = new SetupForm
            {
                FormId = bf.Fid,
                TitleStringId = bf.TitleId,
                Title = bf.Name,
                FormSetGuid = bf.FormSetGuid,
                SourceModule = modLabel,
                Visibility = ComputeFormVisibility(bf),
                EngineTag = bf,
            };
            sf.ReferencedByFormIds.AddRange(bf.ReferencedIn);

            foreach (var bq in bf.Questions)
            {
                var sq = MapQuestion(bq, sf, suppMap);
                sf.Questions.Add(sq);
                _allQuestions.Add(sq);
            }
            _forms.Add(sf);
        }

        // AMITSE / $SPF root menu (page list, 9204ECBE display-order run, or Aptio IV $SPF form-set table):
        // the tabs in display order with their derivation evidence. Falls back to the legacy AMITSE scan only
        // when the root-menu builder found no tab (single-form-set synthetic images, Insyde/Phoenix fallbacks).
        RootMenu = AmitseMenuEditor.BuildRootMenu(_forms, AmitseBytes, SetupDataBytes, codecs: CodecRegistry.Default);
        // Map root-menu tabs to the contract menu entries only for the real AMITSE/$SPF derivations
        // (page list / order list / $SPF form-set table / AMITSE GUID list). FormSetPackageOrder is the
        // builder's last-resort grouping by FormSetGuid, which collapses multi-form InsydeH2O packages;
        // those images keep the per-form-package synthesis below.
        bool hasRootMenu = RootMenu.Entries.Count > 0
            && RootMenu.Method is AmitseRootMenuMethod.PageList or AmitseRootMenuMethod.PageOrderList
                or AmitseRootMenuMethod.SetupDataOrder or AmitseRootMenuMethod.GuidListOrder;
        if (hasRootMenu)
        {
            foreach (var re in RootMenu.Entries)
            {
                _menuEntries.Add(new SetupMenuEntry
                {
                    EntryOffset = re.EntryOffset,
                    FormId = re.FormId,
                    Title = string.IsNullOrWhiteSpace(re.FormTitle) ? $"Form 0x{re.FormId:X4}" : re.FormTitle,
                    FormSetGuid = re.FormSetGuid,
                    Source = re.Source,
                    ModuleGuid = re.ModuleGuid,
                    SectionIndex = re.SectionIndex,
                    IsVisible = true,
                    CanWriteFormId = false,
                });
            }
        }
        if (_menuEntries.Count == 0)
        {
            foreach (var me in Browser.Menu)
            {
                _menuEntries.Add(new SetupMenuEntry
                {
                    EntryOffset = me.EntryOff,
                    FormId = me.FormId,
                    Title = me.Name,
                    Source = "legacy",
                    IsVisible = true,
                    CanWriteFormId = me.EntryOff >= 0,
                });
            }
        }

        // For non-AMITSE multi-FormSet firmware (InsydeH2O / EDK2), synthesize top-level menu entries
        // from each distinct FormSet's root form so Setup menus are clearly navigable.
        if (_menuEntries.Count == 0 && Browser.Forms.Count > 0)
        {
            var seenPkgs = new HashSet<int>();
            foreach (var bf in Browser.Forms)
            {
                if (!seenPkgs.Add(bf.PkgOff)) continue;
                string title = !string.IsNullOrWhiteSpace(bf.FormSetTitle) ? bf.FormSetTitle : bf.Name;
                if (string.IsNullOrWhiteSpace(title)) title = bf.ModuleName;
                if (!string.IsNullOrWhiteSpace(bf.ModuleName)
                    && !title.Contains(bf.ModuleName, StringComparison.OrdinalIgnoreCase))
                    title = $"{title} [{bf.ModuleName}]";
                _menuEntries.Add(new SetupMenuEntry
                {
                    EntryOffset = -1,
                    FormId = bf.Fid,
                    Title = title,
                    FormSetGuid = bf.FormSetGuid,
                    Source = "form-set-package-order",
                    IsVisible = ComputeFormVisibility(bf) == SetupVisibility.Normal,
                    CanWriteFormId = false,
                });
            }
        }

        // Include orphan questions so scanners (CFG Lock / OC Lock) never miss unparented items
        var mapped = new HashSet<BQ>(_allQuestions.Select(q => (BQ)q.EngineTag!));
        foreach (var bq in Browser.AllQuestions)
        {
            if (mapped.Contains(bq)) continue;
            var sq = MapQuestion(bq, null, suppMap);
            _allQuestions.Add(sq);
        }

        // Evaluated visibility (additive view; static Visibility/Suppressions above are left untouched).
        ComputeEvaluatedVisibility(resolve);
    }

    /// <summary>
    /// Fills the additive <c>Eval*</c> fields of every question/form with <see cref="CondVisibility.Judge"/> /
    /// <see cref="CondVisibility.JudgeForm"/> against the as-shipped default-value snapshot
    /// (<see cref="CondEvalContext.FromBrowser"/>). Never touches the static recipe-facing
    /// <see cref="SetupQuestion.Visibility"/> / <see cref="SetupForm.Visibility"/> flags or counts.
    /// </summary>
    private void ComputeEvaluatedVisibility(Func<ushort, string> resolve)
    {
        if (Browser.AllQuestions.Count == 0) return;
        // QC 2026-12-28: both snapshots were built from the identical as-shipped default values with identical
        // arguments; building the QID index twice per image was pure overhead. Judge treats a null bootCtx as
        // "same snapshot" (CondVisibility.Judge: boot = bootCtx ?? ctx), which is exactly what the two copies were.
        var snapshot = CondEvalContext.FromBrowser(Browser, id => resolve(id));

        foreach (var sq in _allQuestions)
        {
            if (sq.EngineTag is not BQ bq) continue;
            bool accessHidden = bq.FpMatch >= 0 && (bq.Access & 0x01) == 0;
            // Cheap exact skip: no scopes, not a link and no access-flag hide means an empty verdict.
            if (bq.Supps.Count == 0 && bq.Kind != BKind.Ref && !accessHidden) continue;
            var v = CondVisibility.Judge(bq, _setupDoc.Work, WhyIndex, resolve, snapshot);
            sq.EvalAccessHidden = v.AccessHidden;
            sq.EvalSuppressedNow = v.SuppressedNow;
            sq.EvalGrayedNow = v.GrayedNow;
            sq.EvalDisabledAtBoot = v.DisabledAtBoot;
            sq.EvalLinkHidden = v.LinkHiddenByTarget;
            sq.EvalUncertain = v.Uncertain;
            sq.EvalSummary = v.Summary;
            sq.EvalWhy = v.ReasonsText;
        }

        foreach (var sf in _forms)
        {
            if (sf.EngineTag is not BForm bf || bf.Supps.Count == 0) continue;
            var v = CondVisibility.JudgeForm(bf, _setupDoc.Work, WhyIndex, resolve, snapshot);
            sf.EvalSuppressedNow = v.SuppressedNow;
            sf.EvalGrayedNow = v.GrayedNow;
            sf.EvalDisabledAtBoot = v.DisabledAtBoot;
            sf.EvalUncertain = v.Uncertain;
            sf.EvalSummary = v.Summary;
            sf.EvalWhy = v.ReasonsText;
        }
    }

    private static SetupVisibility ComputeFormVisibility(BForm bf)
    {
        var vis = SetupVisibility.Normal;
        foreach (var s in bf.Supps)
            if (s.Suppressed) vis |= s.Effect;
        return vis;
    }

    private SetupQuestion MapQuestion(BQ bq, SetupForm? parentForm, Dictionary<BSupp, SetupSuppression> suppMap)
    {
        SetupQuestionKind kind = bq.Kind switch
        {
            BKind.OneOf => SetupQuestionKind.OneOf,
            BKind.Numeric => SetupQuestionKind.Numeric,
            BKind.CheckBox => SetupQuestionKind.CheckBox,
            BKind.String => SetupQuestionKind.String,
            BKind.Ref => SetupQuestionKind.SubmenuRef,
            _ => SetupQuestionKind.Unknown,
        };

        SetupVarRef? varRef = bq.VsId != 0
            ? new SetupVarRef
            {
                IsLegacyCmos = false,
                VarStoreId = bq.VsId,
                VarStoreName = string.IsNullOrEmpty(bq.VsName) ? $"VarStore_0x{bq.VsId:X4}" : bq.VsName,
                VarStoreGuid = bq.VsGuid,
                ByteOffset = bq.VarOff,
                BitWidth = bq.BitWidth,
            }
            : ResolveSubmenuRefVarStore(bq);

        long? optDef = null;
        long? failDef = null;
        bool defaultable = bq.Kind is BKind.OneOf or BKind.Numeric or BKind.CheckBox;
        int byteWidth = 1;
        if (varRef != null && !varRef.IsLegacyCmos)
            byteWidth = Math.Max(1, Math.Min(8, (varRef.BitWidth + 7) / 8));

        // IFR form candidates (option flags, EFI_IFR_DEFAULT id 0 / 1 / 2, checkbox flags). Kept in the exact
        // old precedence order; they fill in only where NVAR/setupdata did not settle the value.
        long? formOpt = null, formFail = null;
        foreach (var o in bq.Options)
        {
            if (o.IsOptimalDefault && o.Value.HasValue) formOpt = o.Value;
            if (o.IsFailsafeDefault && o.Value.HasValue) formFail = o.Value;
        }
        foreach (var d in bq.Defaults)
        {
            if (d.DefaultId == 0x0000 && d.Value.HasValue) formOpt = d.Value;
            if ((d.DefaultId == 0x0001 || d.DefaultId == 0x0002) && d.Value.HasValue) formFail = d.Value;
        }
        if (bq.Kind == BKind.CheckBox && bq.Flags.HasValue)
        {
            formOpt ??= (bq.Flags.Value & 0x01) != 0 ? 1L : 0L;
            formFail ??= (bq.Flags.Value & 0x02) != 0 ? 1L : 0L;
        }
        bool hasFormStandard = formOpt.HasValue;
        bool declaredFailsafe = formFail.HasValue;

        // 1. NVAR StdDefaults / MfgDefaults inner store — top-priority source (aptio-sim ORDER).
        if (defaultable && varRef != null && !varRef.IsLegacyCmos)
        {
            var stdSlot = FindNvarVariable(varRef, failsafe: false);
            if (stdSlot != null)
            {
                long? v = ReadNvarDefault(varRef, stdSlot, byteWidth);
                if (v.HasValue) optDef = NormalizeDefault(bq.Kind, v.Value);
            }
            var mfgSlot = FindNvarVariable(varRef, failsafe: true);
            if (mfgSlot != null)
            {
                long? v = ReadNvarDefault(varRef, mfgSlot, byteWidth);
                if (v.HasValue) failDef = NormalizeDefault(bq.Kind, v.Value);
            }
        }

        // 2. AMI Setupdata ($SPF width-aware control, or legacy fingerprint): only oneOf/numeric/checkbox.
        //    A 64-bit record keeps only the lower 32 bits and is not used when the form has its own default;
        //    failsafe 0 is filler unless the form declares a manufacturing default.
        if (defaultable && bq.FpMatch >= 0)
        {
            bool wide64 = bq.BitWidth >= 64;
            if (optDef == null && bq.OptimalValue.HasValue && !(wide64 && hasFormStandard))
                optDef = NormalizeDefault(bq.Kind, unchecked((long)bq.OptimalValue.Value));
            if (failDef == null && bq.FailsafeValue.HasValue && (declaredFailsafe || bq.FailsafeValue.Value != 0))
                failDef = NormalizeDefault(bq.Kind, unchecked((long)bq.FailsafeValue.Value));
        }

        // 3. IFR form defaults and last-resort value.
        optDef ??= formOpt ?? bq.DefaultVal;
        failDef ??= formFail;

        SetupAccessLevel access = bq.FpMatch >= 0
            ? MapAmiAccess(bq.AccessRaw)
            : SetupAccessLevel.Default;

        SetupVisibility vis = SetupVisibility.Normal;
        var qSupps = new List<SetupSuppression>();
        foreach (var bs in bq.Supps)
        {
            if (suppMap.TryGetValue(bs, out var ss))
            {
                qSupps.Add(ss);
                if (bs.Suppressed) vis |= bs.Effect;
            }
        }

        var sq = new SetupQuestion
        {
            Id = $"Q_{bq.Qid:X4}_{bq.Op?.Offset ?? 0:X}",
            QuestionId = bq.Qid,
            Kind = kind,
            Name = bq.Name,
            Help = bq.Help,
            PromptStringId = bq.Psid,
            HelpStringId = bq.Hsid,
            VarRef = varRef,
            AccessLevel = access,
            Visibility = vis,
            OptimalDefault = optDef,
            FailsafeDefault = failDef,
            MinValue = bq.G0,
            MaxValue = bq.G1,
            Step = bq.G2,
            TargetFormId = bq.Fid.HasValue ? (ushort)bq.Fid.Value : null,
            BinaryOffset = bq.Op?.Offset ?? -1,
            ParentForm = parentForm,
            EngineTag = bq,
        };
        sq.Suppressions.AddRange(qSupps);

        foreach (var bo in bq.Options)
        {
            sq.Options.Add(new SetupOption
            {
                Text = bo.Text,
                StringId = bo.StrId,
                Value = bo.Value ?? 0,
                IsOptimalDefault = bo.IsOptimalDefault || (optDef.HasValue && bo.Value == optDef.Value),
                IsFailsafeDefault = bo.IsFailsafeDefault || (failDef.HasValue && bo.Value == failDef.Value),
                ValueOffset = bo.ValOff,
                ValueSize = bo.ValSize,
                EngineTag = bo,
            });
        }

        return sq;
    }

    /// <summary>
    /// QC D14: an EFI_IFR_REF (SubmenuRef) carries only a target FormId — no varstore — so it used to surface
    /// as "VarStore=-". Resolve the reference to its target form (same package first, then same module, then
    /// a globally unique FormId) and borrow that form's varstore identity for display/recipe gating.
    /// Unresolved/ambiguous refs stay null so recipes treat them as non-matches.
    /// </summary>
    private SetupVarRef? ResolveSubmenuRefVarStore(BQ bq)
    {
        if (bq.Kind != BKind.Ref || bq.Fid is not int tf || tf <= 0 || tf > ushort.MaxValue) return null;
        var forms = Browser.Forms.Where(f => f.Fid == (ushort)tf).ToList();
        if (forms.Count == 0) return null;

        SetupVarRef? pick = null;
        if (bq.Form != null)
        {
            var samePkg = forms.Where(f => f.PkgOff == bq.Form.PkgOff && !ReferenceEquals(f, bq.Form)).ToList();
            if (samePkg.Count > 0) pick = samePkg.Select(VarRefOf).FirstOrDefault(v => v != null);
            if (pick == null)
            {
                var sameMod = forms.Where(f => f.ModuleName == bq.Form.ModuleName && !ReferenceEquals(f, bq.Form)).ToList();
                if (sameMod.Count > 0) pick = sameMod.Select(VarRefOf).FirstOrDefault(v => v != null);
            }
        }
        if (pick == null && forms.Count == 1) pick = VarRefOf(forms[0]);
        if (pick == null)
        {
            // Duplicated HII modules (vendor ships several copies of the same menu) yield multiple forms with the
            // same FormId; accept the reference when every candidate borrows the same varstore identity.
            var cands = forms.Select(VarRefOf).ToList();
            if (cands.All(v => v != null) && cands.All(v => v!.VarStoreName == cands[0]!.VarStoreName
                                                         && v.VarStoreGuid == cands[0]!.VarStoreGuid))
                pick = cands[0];
        }
        return pick;
    }

    private static SetupVarRef? VarRefOf(BForm form)
    {
        var tq = form.Questions.FirstOrDefault(q => q.VsId != 0 && !string.IsNullOrEmpty(q.VsName))
              ?? form.Questions.FirstOrDefault(q => q.VsId != 0);
        if (tq == null) return null;
        return new SetupVarRef
        {
            IsLegacyCmos = false,
            VarStoreId = tq.VsId,
            VarStoreName = string.IsNullOrEmpty(tq.VsName) ? $"VarStore_0x{tq.VsId:X4}" : tq.VsName,
            VarStoreGuid = tq.VsGuid,
            ByteOffset = 0,
            BitWidth = 8,
        };
    }

    private NvarVarSlot? FindNvarVariable(SetupVarRef vr, bool failsafe)
    {
        string name = vr.VarStoreName;
        if (string.IsNullOrEmpty(name)) return null;
        var cands = _nvarVars
            .Where(v => v.IsFailsafe == failsafe && v.Variable.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (cands.Count == 0) return null;
        if (vr.VarStoreGuid is Guid vg)
        {
            var exact = cands.FirstOrDefault(v => v.Variable.Guid.HasValue && v.Variable.Guid.Value == vg);
            if (exact != null) return exact;
        }
        // Empty GUID table in a live store: the name alone is enough when the match is unique and guid-less.
        var guidless = cands.Where(v => !v.Variable.Guid.HasValue).ToList();
        if (guidless.Count == 1 && cands.Count == 1) return guidless[0];
        if (vr.VarStoreGuid == null && cands.Count == 1) return cands[0];
        return null;
    }

    private static long? ReadNvarDefault(SetupVarRef vr, NvarVarSlot slot, int byteWidth)
    {
        int varOff = vr.ByteOffset;
        var da = slot.Record.OriginalData;
        int off = slot.Variable.Offset + varOff;
        if (varOff < 0 || byteWidth < 1 || varOff + byteWidth > slot.Variable.Length) return null;
        if (off < 0 || off + byteWidth > da.Length) return null;
        return unchecked((long)HexUtil.ReadLE(da, off, byteWidth));
    }

    private static long NormalizeDefault(BKind kind, long value) =>
        kind == BKind.CheckBox ? (value != 0 ? 1 : 0) : value;

    /// <summary>
    /// control+0x1C low byte: bit0 = shown, bit3 = reset-required, bit5 = callback, bit6 = default-in-condition;
    /// bits 1/2/4 (mask 0x16) are the (unproven) access level. On stock images every row is 0x01/0x09/0x21/0x29
    /// (access bits 0 = Default); 0x05 (bit2) is the only observed "User" pattern.
    /// </summary>
    private static SetupAccessLevel MapAmiAccess(int raw) => (raw & 0x16) switch
    {
        0x04 => SetupAccessLevel.User,
        0x02 => SetupAccessLevel.Supervisor,
        0x06 => SetupAccessLevel.Oem,
        _ => SetupAccessLevel.Default,
    };

    /// <summary>Access-level bits to write into mask 0x16. User = bit2 (0x04), keeping bit0/3/5/6 untouched.</summary>
    private static byte EncodeAmiAccessBits(SetupAccessLevel level) => level switch
    {
        SetupAccessLevel.User => 0x04,
        SetupAccessLevel.Supervisor => 0x02,
        SetupAccessLevel.Oem => 0x06,
        _ => 0x00,
    };

    private const byte AccessLevelMask = 0x16;

    private static bool DefaultFits(int width, long value) => width switch
    {
        1 => value is >= 0 and <= byte.MaxValue,
        2 => value is >= 0 and <= ushort.MaxValue,
        4 => value is >= 0 and <= uint.MaxValue,
        8 => true,
        _ => false,
    };

    public bool SetOptimalDefault(SetupQuestion question, long newValue, out string message) =>
        SetDefaultCore(question, newValue, isFailsafe: false, out message);

    public bool SetFailsafeDefault(SetupQuestion question, long newValue, out string message) =>
        SetDefaultCore(question, newValue, isFailsafe: true, out message);

    private bool SetDefaultCore(SetupQuestion question, long newValue, bool isFailsafe, out string message)
    {
        lock (_sync) return SetDefaultCoreLocked(question, newValue, isFailsafe, out message);
    }

    private bool SetDefaultCoreLocked(SetupQuestion question, long newValue, bool isFailsafe, out string message)
    {
        if (question.EngineTag is not BQ bq) { message = "Question has no UEFI backing record."; return false; }

        bool wroteAny = false;
        var touchedTargets = new List<string>();
        var undoActions = new List<Action>();
        long? oldVal = isFailsafe ? question.FailsafeDefault : question.OptimalDefault;

        // 1. Update IFR bytecode defaults (OneOfOption flags, CheckBox flags, or EFI_IFR_DEFAULT 0x5B)
        if (bq.Kind == BKind.OneOf && bq.Options.Count > 0)
        {
            byte flagBit = isFailsafe ? (byte)0x20 : (byte)0x10;
            bool matchFound = bq.Options.Any(o => o.Value == newValue && o.FlagsOff >= 0);
            if (matchFound)
            {
                foreach (var opt in bq.Options)
                {
                    if (opt.FlagsOff < 0) continue;
                    byte cur = _setupDoc.Work[opt.FlagsOff];
                    byte next = opt.Value == newValue ? (byte)(cur | flagBit) : (byte)(cur & ~flagBit);
                    if (next != cur && ApplySetupEdit(opt.FlagsOff, new[] { next }, $"IFR OneOfOption {(isFailsafe ? "Failsafe" : "Optimal")} default '{question.Name}'={newValue}"))
                    {
                        opt.Flags = next;
                        wroteAny = true;
                        undoActions.Add(() => { _setupDoc.Undo(); opt.Flags = cur; });
                    }
                }
                if (wroteAny) touchedTargets.Add("IFR-OneOf");
            }
        }
        else if (bq.Kind == BKind.CheckBox && bq.FlagsOff >= 0)
        {
            byte flagBit = isFailsafe ? (byte)0x02 : (byte)0x01;
            byte cur = _setupDoc.Work[bq.FlagsOff];
            byte next = newValue != 0 ? (byte)(cur | flagBit) : (byte)(cur & ~flagBit);
            if (next != cur && ApplySetupEdit(bq.FlagsOff, new[] { next }, $"IFR CheckBox {(isFailsafe ? "Failsafe" : "Optimal")} default '{question.Name}'={newValue}"))
            {
                bq.Flags = next;
                wroteAny = true;
                touchedTargets.Add("IFR-CheckBox");
                undoActions.Add(() => { _setupDoc.Undo(); bq.Flags = cur; });
            }
        }

        ushort targetDefId = isFailsafe ? (ushort)0x0001 : (ushort)0x0000;
        foreach (var defOp in bq.Defaults.Where(d => (d.DefaultId == targetDefId || (isFailsafe && d.DefaultId == 0x0002))
                                                   && d.ValOff >= 0 && d.ValSize is 1 or 2 or 4 or 8))
        {
            byte[] encoded = HexUtil.WriteLE(defOp.ValSize, (ulong)newValue);
            long? prev = defOp.Value;
            if (ApplySetupEdit(defOp.ValOff, encoded, $"IFR Default(0x{targetDefId:X4}) '{question.Name}'={newValue}"))
            {
                defOp.Value = newValue;
                wroteAny = true;
                touchedTargets.Add("IFR-Default");
                undoActions.Add(() => { _setupDoc.Undo(); defOp.Value = prev; });
            }
        }

        // 2. Update AMI SetupData (FE612B72): width-aware $SPF control when parsed, else legacy 1-byte fields.
        if (_setupDataDoc != null && bq.FpMatch >= 0)
        {
            if (bq.Spf is { } sc)
            {
                // 64-bit questions keep only the lower 32 bits in setupdata; never write setupdata for them.
                if (bq.BitWidth < 64)
                {
                    int width = isFailsafe ? sc.FailsafeWidth : sc.OptimalWidth;
                    int fieldOff = isFailsafe ? sc.FailsafeOffset : sc.OptimalOffset;
                    if (width is 1 or 2 or 4 or 8 && DefaultFits(width, newValue))
                    {
                        ulong? prevU = isFailsafe ? bq.FailsafeValue : bq.OptimalValue;
                        int prevI = isFailsafe ? bq.Failsafe : bq.Optimal;
                        if (_setupDataDoc.Apply(fieldOff, HexUtil.WriteLE(width, (ulong)newValue),
                                $"SetupData {(isFailsafe ? "Failsafe" : "Optimal")}(w{width}) '{question.Name}'={newValue}"))
                        {
                            if (isFailsafe)
                            {
                                bq.FailsafeValue = (ulong)newValue;
                                bq.Failsafe = (int)Math.Min((ulong)newValue, int.MaxValue);
                            }
                            else
                            {
                                bq.OptimalValue = (ulong)newValue;
                                bq.Optimal = (int)Math.Min((ulong)newValue, int.MaxValue);
                            }
                            wroteAny = true;
                            touchedTargets.Add("SetupData");
                            undoActions.Add(() =>
                            {
                                _setupDataDoc.Undo();
                                if (isFailsafe) { bq.FailsafeValue = prevU; bq.Failsafe = prevI; }
                                else { bq.OptimalValue = prevU; bq.Optimal = prevI; }
                            });
                        }
                    }

                    // Declared defaults list after optimal: rewrite an entry with the same default id.
                    foreach (var dd in sc.Declared.Where(d => d.DefaultId == targetDefId && d.ValueWidth is 1 or 2 or 4 or 8))
                    {
                        if (!DefaultFits(dd.ValueWidth, newValue)) continue;
                        ulong? prev = dd.Value;
                        if (_setupDataDoc.Apply(dd.ValueOffset, HexUtil.WriteLE(dd.ValueWidth, (ulong)newValue),
                                $"SetupData declared(0x{dd.DefaultId:X4},w{dd.ValueWidth}) '{question.Name}'={newValue}"))
                        {
                            dd.Value = (ulong)newValue;
                            wroteAny = true;
                            if (!touchedTargets.Contains("SetupData-Declared")) touchedTargets.Add("SetupData-Declared");
                            undoActions.Add(() => { _setupDataDoc.Undo(); dd.Value = prev; });
                        }
                    }
                }
            }
            else if (newValue is >= 0 and <= 255)
            {
                int fieldOff = bq.FpMatch + (isFailsafe ? 52 : 53);
                int prevVal = isFailsafe ? bq.Failsafe : bq.Optimal;
                if (_setupDataDoc.Apply(fieldOff, new[] { (byte)newValue }, $"SetupData {(isFailsafe ? "Failsafe" : "Optimal")} '{question.Name}'={newValue}"))
                {
                    if (isFailsafe) { bq.Failsafe = (int)newValue; bq.FailsafeValue = (ulong)newValue; }
                    else { bq.Optimal = (int)newValue; bq.OptimalValue = (ulong)newValue; }
                    wroteAny = true;
                    touchedTargets.Add("SetupData");
                    undoActions.Add(() =>
                    {
                        _setupDataDoc.Undo();
                        if (isFailsafe) { bq.Failsafe = prevVal; bq.FailsafeValue = (ulong)prevVal; }
                        else { bq.Optimal = prevVal; bq.OptimalValue = (ulong)prevVal; }
                    });
                }
            }
        }

        // 3. Dual-Sync into NVRAM StdDefaults / MfgDefaults / $VSS variable blob
        if (question.VarRef != null && !question.VarRef.IsLegacyCmos)
        {
            int byteWidth = Math.Max(1, Math.Min(8, (question.VarRef.BitWidth + 7) / 8));
            int varOff = question.VarRef.ByteOffset;

            // Only fall back to the generic StdDefaults/MfgDefaults records when the ROM has NO record
            // named after this varstore. A StdDefaults record can be far larger than the varstore slice,
            // so writing varstore offsets into it corrupts unrelated data (on the Z490 MAXIMUS XII APEX
            // the SaSetup offsets landed inside StdDefaults' UTF-16 string blob and the Setup record;
            // see notes §56 / ram-oc-training-practice.md 6.2). When the payload parses as its own NVAR
            // store, the write goes inside the matching inner variable's data slice instead.
            int exactRecords = 0;
            for (int i = 0; i < NvramDefaults.Count; i++)
            {
                var nr0 = NvramDefaults[i];
                if (nr0.IsFailsafe != isFailsafe) continue;
                if (nr0.Name.Equals(question.VarRef.VarStoreName, StringComparison.OrdinalIgnoreCase)) exactRecords++;
            }

            for (int i = 0; i < NvramDefaults.Count; i++)
            {
                var nr = NvramDefaults[i];
                if (nr.IsFailsafe != isFailsafe) continue;
                bool exact = nr.Name.Equals(question.VarRef.VarStoreName, StringComparison.OrdinalIgnoreCase);
                // AMD aux varstores (AOD_SETUP / CBS / PBS / OCMR) must never be dual-synced through a FLAT
                // StdDefaults/MfgDefaults payload: its byte layout is the Setup varstore, so AOD offsets would
                // overwrite unrelated Setup bytes. When the payload parses as its own nested NVAR store and holds
                // a matching inner variable slice (AmdSetupRPL/PHX/STXKRK, VARSTORE_OCMR_SETTINGS_NAME, ...), the
                // write goes inside that slice (below) — that is where MapQuestion's NVAR-priority read looks,
                // so refusing it left optimal defaults stale after a correct write (training note #6).
                bool auxVarStore = question.VarRef.VarStoreGuid is Guid vg
                    && (vg == UefiGuids.AmdAodSetupVarGuid || vg == UefiGuids.AmdCbsVarGuid
                        || vg == UefiGuids.AmdPbsVarGuid || vg == UefiGuids.OcmrSettingsVarGuid);
                bool fallback = exactRecords == 0
                             && nr.Name.Equals(isFailsafe ? "MfgDefaults" : "StdDefaults", StringComparison.OrdinalIgnoreCase);
                if (!exact && !fallback) continue;

                byte[] encoded = HexUtil.WriteLE(byteWidth, (ulong)newValue);
                var doc = _nvramDocs[i];

                if (fallback && nr.HasNestedStore)
                {
                    var slot = _nvarVars.FirstOrDefault(v => v.DocIndex == i
                        && v.Variable.Name.Equals(question.VarRef.VarStoreName, StringComparison.OrdinalIgnoreCase)
                        && (question.VarRef.VarStoreGuid is not Guid qg || !v.Variable.Guid.HasValue || v.Variable.Guid.Value == qg));
                    if (slot == null) continue; // parsed store but no matching variable → never write raw offsets
                    if (varOff < 0 || varOff + byteWidth > slot.Variable.Length) continue;
                    int innerOff = slot.Variable.Offset + varOff;
                    if (doc.Apply(innerOff, encoded, $"NVRAM Dual-Sync {nr.Name}:{slot.Variable.Name}+0x{varOff:X} '{question.Name}'={newValue}"))
                    {
                        wroteAny = true;
                        touchedTargets.Add($"NVRAM:{nr.Name}");
                        undoActions.Add(() => doc.Undo());
                    }
                    continue;
                }

                // Flat legacy/synthetic payload (does not parse as an NVAR store) or exact-name varstore record.
                // Aux varstore offsets are only safe in that case when the record is named after the varstore itself.
                if (fallback && auxVarStore) continue;
                if (varOff < 0 || varOff + byteWidth > doc.Work.Length) continue;
                if (doc.Apply(varOff, encoded, $"NVRAM Dual-Sync {nr.Name}+0x{varOff:X} '{question.Name}'={newValue}"))
                {
                    wroteAny = true;
                    touchedTargets.Add($"NVRAM:{nr.Name}");
                    undoActions.Add(() => doc.Undo());
                }
            }
        }

        if (!wroteAny)
        {
            message = $"No editable {(isFailsafe ? "Failsafe" : "Optimal")} default target changed for '{question.Name}'.";
            return false;
        }

        if (isFailsafe) question.FailsafeDefault = newValue;
        else question.OptimalDefault = newValue;

        foreach (var opt in question.Options)
        {
            if (isFailsafe) opt.IsFailsafeDefault = opt.Value == newValue;
            else opt.IsOptimalDefault = opt.Value == newValue;
        }

        var edit = new SetupEdit
        {
            TargetId = question.Id,
            PropertyName = isFailsafe ? "FailsafeDefault" : "OptimalDefault",
            OldValue = oldVal?.ToString() ?? "(none)",
            NewValue = newValue.ToString(),
            Description = $"Set '{question.Name}' {(isFailsafe ? "Failsafe" : "Optimal")}={newValue} [{string.Join("+", touchedTargets)}]",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            for (int k = undoActions.Count - 1; k >= 0; k--) undoActions[k]();
            if (isFailsafe) question.FailsafeDefault = oldVal;
            else question.OptimalDefault = oldVal;
            if (_pendingEdits.Count > 0) _pendingEdits.RemoveAt(_pendingEdits.Count - 1);
        });

        message = edit.Description;
        return true;
    }

    public bool SetAccessLevel(SetupQuestion question, SetupAccessLevel level, out string message)
    {
        lock (_sync) return SetAccessLevelLocked(question, level, out message);
    }

    private bool SetAccessLevelLocked(SetupQuestion question, SetupAccessLevel level, out string message)
    {
        if (question.EngineTag is not BQ bq) { message = "Question has no UEFI backing record."; return false; }
        if (_setupDataDoc == null || bq.FpMatch < 0)
        {
            message = "AMI SetupData (FE612B72) record not found for this question; use Suppression toggle instead.";
            return false;
        }

        int off = bq.AccessOffset;
        if (off < 0 || off + 1 > _setupDataDoc.Work.Length)
        {
            message = "AMI SetupData access field lies outside the section.";
            return false;
        }

        // Read-modify-write only the access bits (mask 0x16); preserve bit0 (shown), bit3 (reset-required),
        // bit5 (callback) and bit6 (default-in-condition). Never replace the whole byte.
        byte oldRaw = _setupDataDoc.Work[off];
        byte accessBits = EncodeAmiAccessBits(level);
        byte target = (byte)((oldRaw & ~AccessLevelMask) | accessBits);
        var oldLevel = question.AccessLevel;
        if (target == oldRaw)
        {
            message = $"Access level for '{question.Name}' is already {level}.";
            return false;
        }
        if (!_setupDataDoc.Apply(off, new[] { target },
                $"Access '{question.Name}': {oldLevel}->{level} (raw 0x{oldRaw:X2}->0x{target:X2}, bits 0x{oldRaw & 0x16:X2}->0x{accessBits:X2})"))
        {
            message = $"Access level for '{question.Name}' is already {level}.";
            return false;
        }

        bq.AccessRaw = target;
        bq.Access = target;
        bq.AccessFlags = (bq.AccessFlags & ~0xFFu) | target;
        question.AccessLevel = MapAmiAccess(target);
        var edit = new SetupEdit
        {
            TargetId = question.Id,
            PropertyName = "AccessLevel",
            OldValue = oldLevel.ToString(),
            NewValue = level.ToString(),
            Description = $"Set Access/Use of '{question.Name}' -> {level} (SetupData+0x{off:X}, raw 0x{oldRaw:X2}->0x{target:X2}, bits 0/3/5/6 preserved)",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            _setupDataDoc.Undo();
            bq.AccessRaw = oldRaw;
            bq.Access = oldRaw;
            bq.AccessFlags = (bq.AccessFlags & ~0xFFu) | oldRaw;
            question.AccessLevel = oldLevel;
            if (_pendingEdits.Count > 0) _pendingEdits.RemoveAt(_pendingEdits.Count - 1);
        });

        message = edit.Description;
        return true;
    }

    public bool SetSuppressionActive(SetupSuppression suppression, bool active, out string message)
    {
        lock (_sync) return SetSuppressionActiveLocked(suppression, active, out message);
    }

    private bool SetSuppressionActiveLocked(SetupSuppression suppression, bool active, out string message)
    {
        if (suppression.EngineTag is not BSupp bs) { message = "Invalid suppression reference."; return false; }
        if (!bs.CanSplice) { message = $"Suppression S{bs.Index} is an empty shell and cannot be spliced."; return false; }
        if (bs.Suppressed == active) { message = $"Suppression S{bs.Index} is already {(active ? "active" : "unlocked")}."; return false; }
        // QC 2026-12-30 E2: a scope inside a read-only merged sibling HII module cannot be spliced back into the section.
        if (!RangeInWritable(bs.Start, 2) || !RangeInWritable(bs.End, 2))
        {
            message = $"Suppression S{bs.Index} (0x{bs.Start:X}..0x{bs.End:X}) lies in a read-only merged sibling HII module and cannot be spliced.";
            return false;
        }

        bool prev = bs.Suppressed;
        bs.Suppressed = active;
        suppression.Active = active;
        RefreshQuestionVisibilities(bs);

        var edit = new SetupEdit
        {
            TargetId = $"S{bs.Index}",
            PropertyName = "Active",
            OldValue = prev.ToString(),
            NewValue = active.ToString(),
            Description = $"{(active ? "Re-enable" : "Unlock")} {bs.Effect} S{bs.Index} (0x{bs.Start:X}..0x{bs.End:X})",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            bs.Suppressed = prev;
            suppression.Active = prev;
            RefreshQuestionVisibilities(bs);
            if (_pendingEdits.Count > 0) _pendingEdits.RemoveAt(_pendingEdits.Count - 1);
        });

        message = edit.Description;
        return true;
    }

    private void RefreshQuestionVisibilities(BSupp changed)
    {
        foreach (var sq in _allQuestions)
        {
            if (sq.EngineTag is not BQ bq || !bq.Supps.Contains(changed)) continue;
            var vis = SetupVisibility.Normal;
            foreach (var s in bq.Supps)
                if (s.Suppressed) vis |= s.Effect;
            sq.Visibility = vis;
        }
    }

    public bool RenameString(ushort stringId, string newText, out string message)
    {
        lock (_sync) return RenameStringLocked(stringId, newText, out message);
    }

    private bool RenameStringLocked(ushort stringId, string newText, out string message)
    {
        StringPackageRec? targetPkg = null;
        foreach (var sp in StringPackages)
            if (sp.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) && sp.Locs.ContainsKey(stringId))
            { targetPkg = sp; break; }
        targetPkg ??= StringPackages.FirstOrDefault(sp => sp.Locs.ContainsKey(stringId));

        if (targetPkg == null)
        {
            message = $"String ID 0x{stringId:X4} not found in any editable string package.";
            return false;
        }

        if (!StrRename.TryPlan(_setupDoc.Work, targetPkg, stringId, newText, out var plan))
        {
            message = plan.Detail;
            return false;
        }

        // QC 2026-12-30 E2: strings inside a read-only merged sibling HII module have no write-back target.
        if (!RangeInWritable(plan.Off, plan.Bytes.Length))
        {
            message = $"String 0x{stringId:X4} lives in a read-only merged sibling HII module (beyond the {SetupBlobWritableLength:N0}-byte Setup section payload) and cannot be renamed.";
            return false;
        }

        if (!ApplySetupEdit(plan.Off, plan.Bytes, $"Rename str 0x{stringId:X4}: '{plan.OldText}' -> '{plan.NewDisplay}'"))
        {
            message = "String text unchanged.";
            return false;
        }

        targetPkg.Refresh(_setupDoc.Work);
        UpdateCachedStringDisplays(stringId, plan.NewDisplay);

        var edit = new SetupEdit
        {
            TargetId = $"STR_{stringId:X4}",
            PropertyName = "Text",
            OldValue = plan.OldText,
            NewValue = plan.NewDisplay,
            Description = $"Rename string 0x{stringId:X4}: '{plan.OldText}' -> '{plan.NewDisplay}' ({plan.Detail})",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            _setupDoc.Undo();
            targetPkg.Refresh(_setupDoc.Work);
            UpdateCachedStringDisplays(stringId, plan.OldText);
            if (_pendingEdits.Count > 0) _pendingEdits.RemoveAt(_pendingEdits.Count - 1);
        });

        message = edit.Description;
        return true;
    }

    private void UpdateCachedStringDisplays(ushort stringId, string text)
    {
        foreach (var f in _forms)
            if (f.TitleStringId == stringId) f.Title = text;
        foreach (var q in _allQuestions)
        {
            if (q.PromptStringId == stringId) q.Name = text;
            if (q.HelpStringId == stringId) q.Help = text;
            foreach (var o in q.Options)
                if (o.StringId == stringId) o.Text = text;
        }
    }

    /// <summary>
    /// Updates an AMITSE (B1DA0ADF) top-level menu FormId entry (e.g., swapping/exposing a hidden tab).
    /// </summary>
    /// <summary>
    /// "True -> False" IFR operator flip: rewrites the literal True opcode (0x46) inside a
    /// SuppressIf (0x0A) / GrayOutIf (0x19) / DisableIf (0x1E) scope whose condition is exactly
    /// <c>46 02</c> to the False opcode (0x47). One byte per scope, same size (no relocation, no splice):
    /// the documented cheaper alternative to the early-End splice when a splice would disturb alignment.
    /// </summary>
    public int FlipIfrTrueOperators(out int suppressIf, out int grayOutIf, out int disableIf)
    {
        lock (_sync) return FlipIfrTrueOperatorsLocked(out suppressIf, out grayOutIf, out disableIf);
    }

    private int FlipIfrTrueOperatorsLocked(out int suppressIf, out int grayOutIf, out int disableIf)
    {
        suppressIf = grayOutIf = disableIf = 0;
        var scopes = Browser.FindLiteralTrueControlScopes();
        int applied = 0;
        foreach (var (i, op) in scopes)
        {
            string tag = op == 0x0A ? "SuppressIf" : op == 0x19 ? "GrayOutIf" : "DisableIf";
            if (!ApplySetupEdit(i + 2, new byte[] { 0x47 }, $"IFR {tag} True->False @0x{i:X4} (0x46 -> 0x47)")) continue;
            applied++;
            if (op == 0x0A) suppressIf++; else if (op == 0x19) grayOutIf++; else disableIf++;
        }

        if (applied > 0)
        {
            var edit = new SetupEdit
            {
                TargetId = "IFR",
                PropertyName = "True->False",
                OldValue = "0x46 (True)",
                NewValue = "0x47 (False)",
                Description = $"IFR True->False flip on {applied} conditional scope(s) (SuppressIf {suppressIf}, GrayOutIf {grayOutIf}, DisableIf {disableIf}).",
            };
            _pendingEdits.Add(edit);
            _undoStack.Push(() =>
            {
                for (int k = 0; k < applied; k++) _setupDoc.Undo();
                if (_pendingEdits.Count > 0) _pendingEdits.RemoveAt(_pendingEdits.Count - 1);
            });
        }
        return applied;
    }

    /// <summary>Read-only snapshot of the loaded Setup HII blob (IFR opcode stream + embedded PE32/data).</summary>
    public byte[] GetSetupBlobSnapshot()
    {
        lock (_sync) return (byte[])_setupDoc.Work.Clone();
    }

    /// <summary>
    /// QC 2026-12-30 E2: writable prefix length of the Setup blob (the Setup section payload). Bytes at or beyond
    /// this offset belong to read-only merged sibling HII modules and are rejected by <see cref="ApplySetupBlobRawEdit"/>.
    /// </summary>
    public int GetSetupBlobWritableLength() => SetupBlobWritableLength;

    /// <summary>
    /// Raw same-size byte overwrite inside the Setup HII blob (IFR condition operand, PE32 immediate, ...).
    /// Recorded as a pending edit exactly like the typed setters so <see cref="BuildPatchPlan"/> rewrites the blob.
    /// Only the writable Setup section payload (<see cref="SetupBlobWritableLength"/>) can be edited; offsets in the
    /// read-only merged sibling HII region return false.
    /// </summary>
    public bool ApplySetupBlobRawEdit(int offset, byte[] newBytes, string description)
    {
        lock (_sync)
        {
            if (newBytes == null || newBytes.Length == 0) return false;
            // Subtract instead of adding so a large offset/length cannot wrap int and slip past the guard (QC E3).
            int limit = SetupBlobWritableLength;
            if (newBytes.Length > limit || offset < 0 || offset > limit - newBytes.Length) return false;
            if (_setupDoc.Work.AsSpan(offset, newBytes.Length).SequenceEqual(newBytes)) return false;
            if (!_setupDoc.Apply(offset, newBytes, description)) return false;
            _pendingEdits.Add(new SetupEdit
            {
                TargetId = "SetupBlob",
                PropertyName = "Raw",
                OldValue = Convert.ToHexString(_setupDoc.Edits[^1].Previous),
                NewValue = Convert.ToHexString(newBytes),
                Description = description,
            });
            _undoStack.Push(() =>
            {
                _setupDoc.Undo();
                if (_pendingEdits.Count > 0) _pendingEdits.RemoveAt(_pendingEdits.Count - 1);
            });
            return true;
        }
    }

    /// <summary>True when [offset, offset+length) lies inside the writable Setup section payload.</summary>
    private bool RangeInWritable(int offset, int length)
    {
        int limit = SetupBlobWritableLength;
        return offset >= 0 && length >= 0 && length <= limit && offset <= limit - length;
    }

    /// <summary>
    /// Applies an edit to the Setup IFR blob only when it lies inside the writable section payload (QC 2026-12-30 E2).
    /// </summary>
    private bool ApplySetupEdit(int offset, ReadOnlySpan<byte> newBytes, string description)
    {
        if (!RangeInWritable(offset, newBytes.Length)) return false;
        return _setupDoc.Apply(offset, newBytes, description);
    }

    public bool SetMenuEntryFormId(SetupMenuEntry entry, ushort newFormId, out string message)
    {
        lock (_sync) return SetMenuEntryFormIdLocked(entry, newFormId, out message);
    }

    private bool SetMenuEntryFormIdLocked(SetupMenuEntry entry, ushort newFormId, out string message)
    {
        if (!entry.CanWriteFormId)
        {
            message = "This root-menu entry comes from the decoded AMITSE/$SPF payload (compressed module); its FormId lives in the decoded PE, not at EntryOffset in the undecoded AMITSE blob, so in-place write-back is refused.";
            return false;
        }
        if (_amitseDoc == null || entry.EntryOffset < 0 || entry.EntryOffset + 2 > _amitseDoc.Work.Length)
        {
            message = "AMITSE menu table is not available for write-back.";
            return false;
        }
        ushort oldFid = entry.FormId;
        byte[] bytes = HexUtil.WriteLE(2, newFormId);
        if (!_amitseDoc.Apply(entry.EntryOffset, bytes, $"AMITSE menu @0x{entry.EntryOffset:X}: 0x{oldFid:X4}->0x{newFormId:X4}"))
        {
            message = "Menu entry unchanged.";
            return false;
        }
        entry.FormId = newFormId;
        var targetForm = _forms.FirstOrDefault(f => f.FormId == newFormId);
        string oldTitle = entry.Title;
        if (targetForm != null) entry.Title = targetForm.Title;

        var edit = new SetupEdit
        {
            TargetId = $"MENU_{entry.EntryOffset:X}",
            PropertyName = "FormId",
            OldValue = $"0x{oldFid:X4}",
            NewValue = $"0x{newFormId:X4}",
            Description = $"AMITSE menu entry @0x{entry.EntryOffset:X}: 0x{oldFid:X4} -> 0x{newFormId:X4}",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            _amitseDoc.Undo();
            entry.FormId = oldFid;
            entry.Title = oldTitle;
            if (_pendingEdits.Count > 0) _pendingEdits.RemoveAt(_pendingEdits.Count - 1);
        });
        message = edit.Description;
        return true;
    }

    public bool UndoLastEdit()
    {
        lock (_sync)
        {
            if (_undoStack.Count == 0) return false;
            _undoStack.Pop().Invoke();
            return true;
        }
    }

    /// <summary>Discards every pending Setup edit (used after a verified ROM save commits them).</summary>
    public void ClearPendingEdits()
    {
        lock (_sync)
        {
            while (_undoStack.Count > 0)
                _undoStack.Pop().Invoke();
            _pendingEdits.Clear();
        }
    }

    public string? ExportRuntimeCommand(SetupQuestion question, long targetValue)
    {
        if (question.VarRef == null) return null;
        string? sv = question.VarRef.FormatSetupVarCommand((ulong)targetValue);
        string? ru = question.VarRef.FormatRuEfiHint((ulong)targetValue);
        if (sv == null && ru == null) return null;
        return sv != null && ru != null ? $"{sv}  |  {ru}" : (sv ?? ru);
    }

    private static readonly Regex FlashLockPattern = new(
        @"(BIOS\s*Lock|FPRR|Flash\s*Protection\s*Range|SMI\s*Lock|SMM\s*Lock|HMRFPO|ME\s*FW\s*Image\s*Re-?Flash)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Auto-discovers flash-protection / SMM-lock / ME reflash questions (<c>BIOS Lock</c>, <c>FPRR</c>,
    /// <c>Flash Protection Range</c>, <c>SMI Lock</c>, <c>SMM Lock</c>, <c>HMRFPO</c>, <c>Me FW Image Re-Flash</c>)
    /// and emits both <c>setup_var_cv</c> and <c>AMISetupWriter</c> (<c>amisetupwriter 0x&lt;Offset&gt; 0x&lt;Val&gt;</c>) commands.
    /// </summary>
    public List<FlashLockQuestionInfo> FindFlashLockQuestions()
    {
        var results = new List<FlashLockQuestionInfo>();
        foreach (var q in _allQuestions)
        {
            if (q.Kind is not (SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric))
                continue;
            if (!FlashLockPattern.IsMatch(q.Name) && !FlashLockPattern.IsMatch(q.Help))
                continue;

            bool wantEnable = q.Name.Contains("Re-Flash", StringComparison.OrdinalIgnoreCase)
                           || q.Name.Contains("Reflash", StringComparison.OrdinalIgnoreCase)
                           || q.Name.Contains("HMRFPO", StringComparison.OrdinalIgnoreCase);

            long recVal;
            string recLabel;
            if (wantEnable)
            {
                var opt = q.Options.FirstOrDefault(o =>
                    o.Text.Contains("Enabled", StringComparison.OrdinalIgnoreCase) ||
                    o.Text.Equals("On", StringComparison.OrdinalIgnoreCase));
                recVal = opt?.Value ?? 1L;
                recLabel = opt?.Text ?? "Enabled";
            }
            else
            {
                var opt = q.Options.FirstOrDefault(o =>
                    o.Text.Contains("Disabled", StringComparison.OrdinalIgnoreCase) ||
                    o.Text.Equals("Off", StringComparison.OrdinalIgnoreCase));
                recVal = opt?.Value ?? 0L;
                recLabel = opt?.Text ?? "Disabled";
            }

            string? sv = q.VarRef?.FormatSetupVarCommand((ulong)recVal);
            string? ru = q.VarRef?.FormatRuEfiHint((ulong)recVal);
            string? amiWriter = q.VarRef != null && !q.VarRef.IsLegacyCmos
                ? $"amisetupwriter 0x{q.VarRef.ByteOffset:X} 0x{recVal:X}"
                : null;

            results.Add(new FlashLockQuestionInfo
            {
                Question = q,
                RecommendedValue = recVal,
                RecommendedLabel = recLabel,
                SetupVarCommand = sv,
                AmiSetupWriterCommand = amiWriter,
                RuEfiHint = ru,
            });
        }
        return results;
    }

    /// <summary>
    /// Scans the loaded AMITSE (B1DA0ADF) buffer for Visible/All and Blocked top-level menu lists.
    /// </summary>
    public List<AmitseMenuListEntry> ScanAmitseMenuLists()
    {
        lock (_sync)
            return _amitseDoc != null
                ? AmitseMenuEditor.ScanAmitseMenuLists(_amitseDoc.Work, _forms)
                : new List<AmitseMenuListEntry>();
    }

    /// <summary>
    /// Finds a suppressed/dead Subtitle span (&gt;= 17 B) and constructs a zero-shift <c>EFI_IFR_REF</c>
    /// patch pointing to <paramref name="targetFormId"/> (amisetup_wasting technique).
    /// </summary>
    public DeadSubtitleRefPatch? PlanDeadSubtitleRefInjection(
        ushort targetFormId,
        ushort promptStringId,
        ushort helpStringId = 0,
        ushort questionId = 0x2F00)
    {
        lock (_sync)
        {
            var patch = AmitseMenuEditor.TryBuildDeadSubtitleRefPatch(_setupDoc.Work, FormPackages, targetFormId, promptStringId, helpStringId, questionId);
            // QC 2026-12-30 E2: never plan a patch that would target the read-only merged sibling HII region.
            if (patch != null && !RangeInWritable(patch.StartOffset, patch.ByteLength)) return null;
            return patch;
        }
    }

    private static byte[] WritablePrefix(byte[] source, int writable)
    {
        if (writable >= source.Length) return (byte[])source.Clone();
        return source.AsSpan(0, writable).ToArray();
    }

    /// <summary>
    /// Compiles all pending Setup IFR, String, Suppression, SetupData, AMITSE, and NVRAM Dual-Sync edits
    /// into a single transactional <see cref="FirmwarePatchPlan"/>.
    /// </summary>
    public FirmwarePatchPlan BuildPatchPlan()
    {
        lock (_sync) return BuildPatchPlanLocked();
    }

    private FirmwarePatchPlan BuildPatchPlanLocked()
    {
        var plan = new FirmwarePatchPlan();
        int seq = 0;
        int writableLen = SetupBlobWritableLength;

        // 1. Setup IFR + Strings + Suppression splices (including double-compressed InnerPayloadCtx!)
        var splices = BrowserModel.DeriveSplices(Browser);
        if (_setupDoc.IsDirty || splices.Count > 0)
        {
            // QC 2026-12-30 E2: every Setup-blob edit must land inside the writable section payload; the merged
            // read-only sibling HII region is never written back (silently clipping it produced no-op "PASS" builds).
            foreach (var e in _setupDoc.Edits)
            {
                if (!RangeInWritable(e.Offset, e.NewBytes.Length))
                    throw new InvalidOperationException(
                        $"Setup blob edit @0x{e.Offset:X} ({e.NewBytes.Length} B, '{e.Description}') lies beyond the writable Setup section payload ({writableLen:N0} B; merged sibling HII modules are read-only).");
            }
            foreach (var sp in splices)
            {
                if (!RangeInWritable(sp.Off, sp.Next.Length) || !RangeInWritable(sp.Off, sp.Prev.Length))
                    throw new InvalidOperationException(
                        $"Setup suppression splice @0x{sp.Off:X} ('{sp.Desc}') lies beyond the writable Setup section payload ({writableLen:N0} B; merged sibling HII modules are read-only).");
            }

            if (InnerPayload != null)
            {
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.ReplaceSectionContent,
                    TargetSectionOffset = SetupSectionOffset,
                    Offset = InnerPayload.FileOff,
                    Description = $"Inner Setup payload rebuild ({_setupDoc.Edits.Count} edit(s), {splices.Count} splice(s))",
                    Sequence = ++seq,
                    EnginePayload = new InnerPayloadRebuildRequest
                    {
                        Context = InnerPayload,
                        Work = (byte[])_setupDoc.Work.Clone(),
                        Splices = splices,
                    },
                });
            }
            else
            {
                if (_setupDoc.IsDirty)
                {
                    plan.Operations.Add(new PatchOperation
                    {
                        Kind = PatchOperationKind.OverwriteBytes,
                        TargetSectionOffset = SetupSectionOffset,
                        Offset = SetupBlobOffset,
                        // Slice to the writable extent: on merged-sibling images the tail is read-only and must not
                        // be sent as part of the write-back payload.
                        PreviousBytes = WritablePrefix(_setupDoc.Original, writableLen),
                        NewBytes = WritablePrefix(_setupDoc.Work, writableLen),
                        Description = $"Setup IFR/String edits ({_setupDoc.Edits.Count})",
                        Sequence = ++seq,
                    });
                }
                foreach (var sp in splices)
                {
                    plan.Operations.Add(new PatchOperation
                    {
                        Kind = PatchOperationKind.SpliceRegion,
                        TargetSectionOffset = SetupSectionOffset,
                        Offset = SetupBlobOffset + sp.Off,
                        PreviousBytes = sp.Prev,
                        NewBytes = sp.Next,
                        Description = sp.Desc,
                        Sequence = ++seq,
                    });
                }
            }
        }

        // 2. AMI SetupData (FE612B72) write-back!
        if (_setupDataDoc is { IsDirty: true })
        {
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.UpdateSetupDefaults,
                TargetSectionOffset = SetupDataSectionOffset,
                Offset = SetupDataBlobOffset,
                PreviousBytes = (byte[])_setupDataDoc.Original.Clone(),
                NewBytes = (byte[])_setupDataDoc.Work.Clone(),
                Description = $"AMI SetupData (FE612B72) edits ({_setupDataDoc.Edits.Count})",
                Sequence = ++seq,
            });
        }

        // 3. AMITSE (B1DA0ADF) write-back!
        if (_amitseDoc is { IsDirty: true })
        {
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                TargetSectionOffset = AmitseSectionOffset,
                Offset = AmitseBlobOffset,
                PreviousBytes = (byte[])_amitseDoc.Original.Clone(),
                NewBytes = (byte[])_amitseDoc.Work.Clone(),
                Description = $"AMITSE (B1DA0ADF) menu edits ({_amitseDoc.Edits.Count})",
                Sequence = ++seq,
            });
        }

        // 4. NVRAM Dual-Sync defaults (StdDefaults / MfgDefaults / $VSS)
        for (int i = 0; i < _nvramDocs.Count; i++)
        {
            var nd = _nvramDocs[i];
            if (!nd.IsDirty) continue;
            var nr = NvramDefaults[i];
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.UpdateSetupDefaults,
                TargetSectionOffset = nr.SectionOffset,
                Offset = nr.SectionOffset >= 0 ? nr.DataOffset : nr.RomOffset,
                PreviousBytes = (byte[])nd.Original.Clone(),
                NewBytes = (byte[])nd.Work.Clone(),
                Description = $"NVRAM Dual-Sync {nr.StoreKind}:{nr.Name} ({nd.Edits.Count} edit(s))",
                Sequence = ++seq,
            });
        }

        return plan;
    }
}
