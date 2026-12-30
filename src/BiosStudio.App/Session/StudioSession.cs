using System.Text;
using System.Text.RegularExpressions;
using BiosStudio.App.Theme;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Patching;
using BiosStudio.Core.Safety;
using BiosStudio.Core.Security;
using BiosStudio.Engines.Legacy;
using BiosStudio.Engines.Legacy.AmiLegacy;
using BiosStudio.Engines.Legacy.Award;
using BiosStudio.Engines.Legacy.PhoenixLegacy;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Safety;
using BiosStudio.Engines.Uefi.Vendors;

namespace BiosStudio.App.Session;

/// <summary>
/// Recorded user action in the unified session changelog &amp; undo stack.
/// </summary>
public sealed class SessionChangeRecord
{
    public string Category { get; init; } = "";
    public string Description { get; init; } = "";
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public List<PatchOperation> Operations { get; init; } = new();
    public bool IsSetupEdit { get; init; }
    public int SetupEditCount { get; init; }
}

/// <summary>
/// Wrapper pairing a discovered hardware table entry with its source container/module name
/// (raw ROM vs decompressed UEFI section or Legacy module).
/// </summary>
public sealed record ScannedTableItem<T>(T Entry, string SourceLocation, bool IsInRawFlash, FirmwareNode? SourceNode);

/// <summary>
/// Detected flash-lock Setup question with ready-to-run runtime unlock commands.
/// </summary>
public sealed class FlashLockItem
{
    public SetupQuestion Question { get; init; } = null!;
    public string LockKind { get; init; } = "";
    public string CurrentDefault { get; init; } = "";
    public string SetupVarCommand { get; init; } = "";
    public string AmiSetupWriterCommand { get; init; } = "";
    public string RuEfiHint { get; init; } = "";
}

/// <summary>
/// Result of previewing/building UEFIPatch / Legacy `patches.txt` rules against the loaded firmware.
/// </summary>
public sealed class PatchExecutionPreview
{
    public PatchApplySummary Summary { get; init; } = new();
    public List<PatchOperation> Operations { get; } = new();
    public List<string> DuplicateTargetAlerts { get; } = new();
    public List<string> ParseErrors { get; } = new();
}

/// <summary>
/// Pack-gate verdict for a patch preview (QC2-007): the same checks CLI `patch &lt;rom&gt; &lt;pack-id&gt;` evaluates —
/// built-in pack resolution, <see cref="PatchPackLibrary.AssessCompatibility"/>, the ExpectedHits fingerprint,
/// the protected-region write guard and the <see cref="BiosRiskPolicy"/> confirmation. For custom rules
/// (<see cref="Pack"/> null) only the guard + risk policy apply, identical to a CLI patches.txt file.
/// </summary>
public sealed class PatchPackGateResult
{
    public PatchPack? Pack { get; init; }
    public PatchPackAssessment? Assessment { get; init; }
    public int? ExpectedHits { get; init; }
    public int ObservedHits { get; init; }
    public SafetyGateResult Guard { get; init; } = new();
    public RiskConfirmation Confirmation { get; init; } = new();

    public bool IsIncompatible => Assessment?.Level == PatchPackMatchLevel.Incompatible;
    public bool ExpectedHitsMismatch => ExpectedHits is int expected && expected != ObservedHits;
}

/// <summary>
/// Cached dry-run evaluation of one <see cref="IModRecipe"/> against the loaded image. Shared by the dashboard
/// "what can I do with this ROM" strip and the Patch Studio recipe list so each recipe's <c>Preview()</c> runs once.
/// </summary>
public sealed record RecipeEvaluation(IModRecipe Recipe, ModRecipePreview? Preview, bool FamilyMatch, bool IsReady);

/// <summary>
/// Fallback raw binary wrapper when a file has no recognized UEFI/Legacy firmware engine,
/// allowing hex inspection, security audit, ACPI/SMBIOS/OpROM/GPU-VBIOS scanning, and raw patching.
/// </summary>
internal sealed class RawFallbackFirmwareImage : IFirmwareImage
{
    public string SourceName { get; }
    public FirmwareFamily Family => FirmwareFamily.Unknown;
    public byte[] RawBytes { get; }
    public ContainerInfo Container { get; }
    public FirmwareNode RootNode { get; }
    public IReadOnlyList<FlashRegion> Regions => Container.Regions;
    public IReadOnlyList<string> Warnings => Container.Warnings;
    public ISetupModel? Setup => null;
    public SecurityReport? Security { get; }

    public RawFallbackFirmwareImage(byte[] rawBytes, string sourceName, ContainerInfo container, SecurityReport security)
    {
        RawBytes = rawBytes;
        SourceName = sourceName;
        Container = container;
        Security = security;
        RootNode = new FirmwareNode
        {
            Id = "raw_root",
            Kind = FirmwareNodeKind.Root,
            Name = sourceName,
            Subtype = "Raw Binary",
            Offset = 0,
            Length = rawBytes.Length,
        };
        for (int i = 0; i < container.Regions.Count; i++)
        {
            var r = container.Regions[i];
            RootNode.AddChild(new FirmwareNode
            {
                Id = $"region_{i}",
                Kind = FirmwareNodeKind.FlashRegion,
                Name = r.Name,
                Subtype = r.Kind.ToString(),
                Offset = r.Offset,
                Length = r.Length,
                IsFixedAddress = r.IsFixedAddress,
            });
        }
    }

    public byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true)
    {
        if (node.Offset >= 0 && node.Length > 0 && node.Offset + node.Length <= RawBytes.Length)
            return RawBytes.AsSpan(node.Offset, node.Length).ToArray();
        return null;
    }

    public BuildResult Rebuild(FirmwarePatchPlan plan)
    {
        byte[] output = (byte[])RawBytes.Clone();
        foreach (var op in plan.Operations)
        {
            if (op.Kind == PatchOperationKind.OverwriteBytes && op.Offset >= 0 && op.Offset + op.NewBytes.Length <= output.Length)
                Buffer.BlockCopy(op.NewBytes, 0, output, op.Offset, op.NewBytes.Length);
        }

        var diff = ByteDiff.Compare(RawBytes, output);
        var verify = new VerificationResult();
        verify.Checks.Add(new VerificationCheck
        {
            Name = "Image Size Preserved",
            Passed = output.Length == RawBytes.Length,
            Detail = $"{output.Length:N0} bytes",
        });

        var touched = Security?.CheckModifiedRanges(diff.Ranges.Select(r => (r.Start, r.Length))) ?? Array.Empty<ProtectedRange>();
        var res = new BuildResult
        {
            Success = true,
            OutputBytes = output,
            SizePreserved = output.Length == RawBytes.Length,
            ZeroShiftGapMode = true,
            Summary = $"Raw patch applied ({diff.TotalChangedBytes:N0} byte(s) changed).",
            Verification = verify,
        };
        res.TouchedProtectedRanges.AddRange(touched);
        return res;
    }
}

/// <summary>
/// Central loaded-ROM document, scan cache, transactional patch queue, undo stack, and export hub.
/// Safe to load completely off the UI thread via <see cref="LoadFromFile"/>.
/// </summary>
public sealed class StudioSession
{
    private static readonly Regex FlashLockRegex = new(
        @"(BIOS\s*Lock|FPRR|Flash\s*Protection\s*Range|SMI\s*Lock|SMM\s*Lock|HMRFPO|Me\s*FW\s*Image\s*Re-?Flash|SPI\s*Lock|BIOS\s*Interface\s*Lock)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly List<SessionChangeRecord> _history = new();
    private readonly List<PatchOperation> _queuedOps = new();
    private readonly List<string> _committedChanges = new();
    private int _committedSetupEditBaseline;
    private int _opSeq;
    // Serialises the live session state (queued operations, history, committed-change bookkeeping and any
    // multi-step Setup/recipe work) between the UI thread and the background recipe-evaluation / Preview /
    // BuildPlan / dry-build tasks. Re-entrant monitor; never held across an await or event callback.
    private readonly object _gate = new();

    public string FilePath { get; }
    public string FileName => Path.GetFileName(FilePath);
    public byte[] OriginalFileBytes { get; }
    public FirmwareDetectionResult Detection { get; }
    public IFirmwareImage Image { get; }
    public SecurityReport Security { get; }
    public string EngineName { get; }
    public long LoadElapsedMs { get; }

    // Wave 6 / Wave 9 platform parsers & summaries
    public IntelMeInfo? IntelMe { get; }
    public AmdApcbReport? AmdApcb { get; }
    public PmemReadinessReport? PmemReadiness { get; }
    public GpuVbiosInfo? GpuVbios { get; }
    public IReadOnlyList<IntelFitEntry> FitEntries { get; }
    public int FitOffset { get; }
    public bool FitChecksumValid { get; }
    public IReadOnlyList<FvFreeSpaceInfo> FvFreeSpace { get; }
    public IReadOnlyList<string> ZeroFlashHints { get; }

    // Scans & specialized engines
    public IMicrocodeEngine? MicrocodeEngine { get; }
    public IImageSlotEngine? ImageSlotEngine { get; }
    public IReadOnlyList<MicrocodeEntry> Microcodes { get; }
    public IReadOnlyList<ImageSlot> ImageSlots { get; }
    public IReadOnlyList<ScannedTableItem<OptionRomEntry>> OptionRoms { get; }
    public IReadOnlyList<ScannedTableItem<AcpiTableEntry>> AcpiTables { get; }
    public IReadOnlyList<SmbiosEntryPoint> SmbiosEntryPoints { get; }
    public IReadOnlyList<ScannedTableItem<SmbiosStructure>> SmbiosStructures { get; }
    public IReadOnlyList<IModRecipe> Recipes { get; }

    public int TotalNodeCount { get; }

    // Live edit state (snapshots taken under the session gate so background readers never enumerate a
    // list that the UI thread is mutating, and vice versa — QC F2).
    public IReadOnlyList<SessionChangeRecord> History { get { lock (_gate) return _history.ToList(); } }
    public IReadOnlyList<PatchOperation> QueuedOperations { get { lock (_gate) return _queuedOps.ToList(); } }
    public int SetupPendingCount
    {
        get { lock (_gate) return Math.Max(0, (Image.Setup?.PendingEdits.Count ?? 0) - _committedSetupEditBaseline); }
    }
    public int TotalPendingCount
    {
        get { lock (_gate) return _queuedOps.Count + Math.Max(0, (Image.Setup?.PendingEdits.Count ?? 0) - _committedSetupEditBaseline); }
    }
    public bool HasPendingChanges { get { lock (_gate) return TotalPendingCount > 0; } }
    public bool IsWrapped => Detection.Container.WrapperKind != WrapperKind.None;

    public event Action? ChangesUpdated;

    /// <summary>
    /// Runs <paramref name="func"/> while holding the session state gate. Recipe Preview/BuildPlan work, Setup
    /// edits and dry-build plan compilation all take this same gate so a background task can never observe or
    /// mutate a half-written queued-operation list / Setup pending-edit stack (QC F2). Keep the delegate short:
    /// it runs on the calling thread and must not block on the UI thread or await.
    /// </summary>
    public T RunExclusive<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        lock (_gate) return func();
    }

    /// <summary>Runs <paramref name="action"/> while holding the session state gate (see <see cref="RunExclusive{T}"/>).</summary>
    public void RunExclusive(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (_gate) action();
    }

    // ---- Shared recipe evaluation cache (dashboard "what can I do" strip + Patch Studio recipe list) ----

    private Task<IReadOnlyList<RecipeEvaluation>>? _recipeEvalTask;
    private volatile IReadOnlyList<RecipeEvaluation>? _recipeEvaluations;
    private readonly Dictionary<string, Dictionary<string, string>> _recipeEvalParams = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _recipeEvalParamsGate = new();

    /// <summary>
    /// Remembers the non-default parameter set last previewed/applied for a parameterized recipe so a forced
    /// re-evaluation (after queued edits changed) keeps the parameter-aware preview instead of reverting to defaults.
    /// Pass null/empty to forget the recipe's remembered parameters.
    /// </summary>
    public void RememberRecipeParameters(string recipeId, IReadOnlyDictionary<string, string>? parameters)
    {
        if (string.IsNullOrEmpty(recipeId)) return;
        lock (_recipeEvalParamsGate)
        {
            if (parameters == null || parameters.Count == 0)
                _recipeEvalParams.Remove(recipeId);
            else
                _recipeEvalParams[recipeId] = new Dictionary<string, string>(parameters, StringComparer.OrdinalIgnoreCase);
        }
    }

    private Dictionary<string, string>? GetRememberedRecipeParameters(string recipeId)
    {
        lock (_recipeEvalParamsGate)
            return _recipeEvalParams.TryGetValue(recipeId, out var p) ? new Dictionary<string, string>(p, StringComparer.OrdinalIgnoreCase) : null;
    }

    /// <summary>Last completed shared recipe evaluation (null until the first evaluation finishes).</summary>
    public IReadOnlyList<RecipeEvaluation>? RecipeEvaluations => _recipeEvaluations;

    /// <summary>True while the shared recipe evaluation task is still running.</summary>
    public bool IsRecipeEvaluating => _recipeEvalTask is { IsCompleted: false };

    /// <summary>UI memory: id of the last recipe selected in the Patch Studio for this session (survives re-binds).</summary>
    public string? LastSelectedRecipeId { get; set; }

    /// <summary>
    /// Evaluates every registered recipe against the loaded image off the UI thread (same ordering the Patch Studio
    /// list used: Ready first, then same-platform, then category + name). Concurrent callers share one in-flight task;
    /// pass <paramref name="forceRefresh"/> after the pending-edit set changed (previews can depend on Setup defaults).
    /// </summary>
    public Task<IReadOnlyList<RecipeEvaluation>> GetRecipeEvaluationsAsync(bool forceRefresh = false)
    {
        var existing = _recipeEvalTask;
        if (!forceRefresh && existing != null && !existing.IsFaulted && !existing.IsCanceled)
            return existing;

        var img = Image;
        var family = img.Family;
        var recipes = Recipes.ToList();
        var task = Task.Run<IReadOnlyList<RecipeEvaluation>>(() =>
        {
            var list = new List<RecipeEvaluation>(recipes.Count);
            foreach (var rec in recipes)
            {
                bool familyMatch = rec.SupportedFamilies.Contains(family);
                if (!familyMatch)
                {
                    list.Add(new RecipeEvaluation(rec, null, false, false));
                    continue;
                }

                try
                {
                    // Preview reads Setup questions/defaults that the UI thread can mutate; serialise it with
                    // Setup edits + queued-operation bookkeeping through the session gate (QC F2).
                    lock (_gate)
                    {
                        var remembered = GetRememberedRecipeParameters(rec.Id);
                        var preview = rec is IParameterizedModRecipe pr && remembered is { Count: > 0 }
                            ? pr.Preview(img, remembered)
                            : rec.Preview(img);
                        list.Add(new RecipeEvaluation(rec, preview, true, preview.IsApplicable));
                    }
                }
                catch
                {
                    list.Add(new RecipeEvaluation(rec, null, true, false));
                }
            }

            var ordered = list
                .OrderByDescending(e => e.IsReady)
                .ThenByDescending(e => e.FamilyMatch)
                .ThenBy(e => e.Recipe.Category)
                .ThenBy(e => e.Recipe.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _recipeEvaluations = ordered;
            return (IReadOnlyList<RecipeEvaluation>)ordered;
        });
        _recipeEvalTask = task;
        return task;
    }

    /// <summary>Replaces one cached evaluation after an interactive re-preview with non-default parameters.</summary>
    public void UpdateRecipeEvaluation(RecipeEvaluation updated)
    {
        lock (_gate)
        {
            var current = _recipeEvaluations;
            if (current == null) return;
            var list = current.ToList();
            int idx = list.FindIndex(e => e.Recipe.Id.Equals(updated.Recipe.Id, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return;
            list[idx] = updated;
            _recipeEvaluations = list;
        }
    }

    private StudioSession(
        string filePath,
        byte[] originalFileBytes,
        FirmwareDetectionResult detection,
        IFirmwareImage image,
        SecurityReport security,
        string engineName,
        long elapsedMs,
        IntelMeInfo? intelMe,
        AmdApcbReport? amdApcb,
        PmemReadinessReport? pmemReadiness,
        GpuVbiosInfo? gpuVbios,
        IReadOnlyList<IntelFitEntry> fitEntries,
        int fitOffset,
        bool fitChecksumValid,
        IReadOnlyList<FvFreeSpaceInfo> fvFreeSpace,
        IReadOnlyList<string> zeroFlashHints,
        IMicrocodeEngine? microcodeEngine,
        IImageSlotEngine? imageSlotEngine,
        IReadOnlyList<MicrocodeEntry> microcodes,
        IReadOnlyList<ImageSlot> imageSlots,
        IReadOnlyList<ScannedTableItem<OptionRomEntry>> optionRoms,
        IReadOnlyList<ScannedTableItem<AcpiTableEntry>> acpiTables,
        IReadOnlyList<SmbiosEntryPoint> smbiosEntryPoints,
        IReadOnlyList<ScannedTableItem<SmbiosStructure>> smbiosStructures,
        IReadOnlyList<IModRecipe> recipes)
    {
        FilePath = filePath;
        OriginalFileBytes = originalFileBytes;
        Detection = detection;
        Image = image;
        Security = security;
        EngineName = engineName;
        LoadElapsedMs = elapsedMs;
        IntelMe = intelMe;
        AmdApcb = amdApcb;
        PmemReadiness = pmemReadiness;
        GpuVbios = gpuVbios;
        FitEntries = fitEntries;
        FitOffset = fitOffset;
        FitChecksumValid = fitChecksumValid;
        FvFreeSpace = fvFreeSpace;
        ZeroFlashHints = zeroFlashHints;
        MicrocodeEngine = microcodeEngine;
        ImageSlotEngine = imageSlotEngine;
        Microcodes = microcodes;
        ImageSlots = imageSlots;
        OptionRoms = optionRoms;
        AcpiTables = acpiTables;
        SmbiosEntryPoints = smbiosEntryPoints;
        SmbiosStructures = smbiosStructures;
        Recipes = recipes;
        TotalNodeCount = CountNodes(image.RootNode);
    }

    /// <summary>
    /// Full off-thread load pipeline: Read -> Detect/Unwrap -> Engine Load -> Security/ME/FIT/VBIOS -> Hardware/Image/Recipe Discovery.
    /// </summary>
    public static StudioSession LoadFromFile(string path, Action<string>? progress = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string name = Path.GetFileName(path);

        progress?.Invoke($"Reading {name}…");
        byte[] fileBytes = File.ReadAllBytes(path);

        progress?.Invoke($"Detecting container & flash layout for {name}…");
        var detection = FirmwareDetector.Detect(fileBytes, name);
        byte[] payload = detection.Unwrap.Payload;

        // Build payload-aligned ContainerInfo so all engines see 0-based payload offsets
        var payloadContainer = new ContainerInfo
        {
            WrapperKind = detection.Container.WrapperKind,
            Description = detection.Container.Description,
            PayloadOffset = 0,
            PayloadLength = payload.Length,
            TrailerOffset = payload.Length,
            TrailerLength = 0,
            IsSigned = detection.Container.IsSigned,
            IsPartialUpdate = detection.Container.IsPartialUpdate,
            VendorHint = detection.Container.VendorHint,
            VersionHint = detection.Container.VersionHint,
            BoardIdHint = detection.Container.BoardIdHint,
            CapsuleGuid = detection.Container.CapsuleGuid,
        };
        payloadContainer.Regions.AddRange(detection.Container.Regions);
        payloadContainer.Warnings.AddRange(detection.Container.Warnings);

        progress?.Invoke("Selecting firmware engine & parsing structure…");
        var (engine, _, _) = FirmwareEngineRegistry.Default.DetectBest(payload, payloadContainer);
        IFirmwareImage image;
        string engineName;

        if (engine != null)
        {
            image = engine.Load(payload, name, payloadContainer, CodecRegistry.Default);
            engineName = engine.EngineName;
        }
        else
        {
            var fallbackSec = new UniversalSecurityAnalyzer().AnalyzeFull(payload, payloadContainer);
            image = new RawFallbackFirmwareImage(payload, name, payloadContainer, fallbackSec);
            engineName = "Raw Binary Fallback Inspector";
        }

        progress?.Invoke("Running anti-brick security, Intel ME & FIT audit…");
        var security = image.Security ?? new UniversalSecurityAnalyzer().AnalyzeFull(image.RawBytes, payloadContainer);
        IntelMeParser.TryParse(image.RawBytes, detection.IntelIfd, out var intelMe);
        AmdApcbReport? amdApcb = null;
        if (detection.AmdEfs != null || image.Regions.Any(r => r.Kind is FlashRegionKind.AmdEfs or FlashRegionKind.AmdPspDirectory or FlashRegionKind.AmdBiosDirectory))
        {
            try
            {
                var parsedApcb = AmdApcbParser.Parse(image.RawBytes, detection.AmdEfs);
                if (parsedApcb.HasApcb) amdApcb = parsedApcb;
            }
            catch { amdApcb = null; }
        }
        GpuVbiosParser.TryParse(image.RawBytes, out var gpuVbios);
        var fitEntries = UniversalSecurityAnalyzer.ParseFitEntries(image.RawBytes, payloadContainer, out int fitOff, out bool fitCsum);

        IReadOnlyList<FvFreeSpaceInfo> fvFreeSpace = Array.Empty<FvFreeSpaceInfo>();
        PmemReadinessReport? pmemReadiness = null;
        if (image is UefiFirmwareImage uefiImg)
        {
            try { fvFreeSpace = DxeFfsInjector.GetFvFreeSpaceSummary(uefiImg.RawBytes, uefiImg.Walker, uefiImg.Codecs); }
            catch { fvFreeSpace = Array.Empty<FvFreeSpaceInfo>(); }
            try { pmemReadiness = PmemFirmwareAnalyzer.Analyze(uefiImg); }
            catch { pmemReadiness = null; }
        }

        var zeroFlashHints = DetectZeroFlashOemHints(image, detection);

        // Resolve specialized microcode & image engines for this firmware family
        IMicrocodeEngine? ucodeEngine = ResolveMicrocodeEngine(image);
        IImageSlotEngine? imgEngine = ResolveImageSlotEngine(image);

        progress?.Invoke("Scanning microcode patches…");
        IReadOnlyList<MicrocodeEntry> microcodes = Array.Empty<MicrocodeEntry>();
        if (ucodeEngine != null)
        {
            try { microcodes = ucodeEngine.Scan(image); }
            catch { microcodes = Array.Empty<MicrocodeEntry>(); }
        }

        progress?.Invoke("Scanning embedded boot logos & UI image slots…");
        IReadOnlyList<ImageSlot> imageSlots = Array.Empty<ImageSlot>();
        if (imgEngine != null)
        {
            try { imageSlots = imgEngine.Scan(image); }
            catch { imageSlots = Array.Empty<ImageSlot>(); }
        }

        progress?.Invoke("Scanning PCI Option ROMs, ACPI tables & SMBIOS/DMI (raw + decompressed)…");
        var opRoms = ScanOptionRomsDeep(image);
        var acpiTables = ScanAcpiTablesDeep(image);
        var (smbiosEps, smbiosStructs) = ScanSmbiosDeep(image);

        // Collect all recipes across UEFI & Legacy
        var recipes = new List<IModRecipe>();
        recipes.AddRange(UefiEngineBootstrap.CreateRecipes());
        recipes.AddRange(LegacyEngineBootstrap.CreateDefaultRecipes());

        sw.Stop();
        return new StudioSession(
            path,
            fileBytes,
            detection,
            image,
            security,
            engineName,
            sw.ElapsedMilliseconds,
            intelMe,
            amdApcb,
            pmemReadiness,
            gpuVbios,
            fitEntries,
            fitOff,
            fitCsum,
            fvFreeSpace,
            zeroFlashHints,
            ucodeEngine,
            imgEngine,
            microcodes,
            imageSlots,
            opRoms,
            acpiTables,
            smbiosEps,
            smbiosStructs,
            recipes);
    }

    private static IMicrocodeEngine? ResolveMicrocodeEngine(IFirmwareImage image)
    {
        if (image is UefiFirmwareImage uefi) return uefi.MicrocodeEngine;
        if (image is AmiLegacyImage) return new AmiLegacyMicrocodeEngine();
        if (image is AwardImage) return new AwardMicrocodeEngine();
        if (image is PhoenixLegacyImage) return new PhoenixLegacyMicrocodeEngine();
        if (image.Family is FirmwareFamily.UefiAmiAptio or FirmwareFamily.UefiInsydeH2O
            or FirmwareFamily.UefiPhoenixSct or FirmwareFamily.UefiGeneric)
            return UefiEngineBootstrap.CreateMicrocodeEngine(CodecRegistry.Default);
        return null;
    }

    private static IImageSlotEngine? ResolveImageSlotEngine(IFirmwareImage image)
    {
        if (image is UefiFirmwareImage uefi) return uefi.ImageEngine;
        if (image is AmiLegacyImage) return new AmiLegacyImageSlotEngine();
        if (image is AwardImage) return new AwardImageSlotEngine();
        if (image.Family is FirmwareFamily.UefiAmiAptio or FirmwareFamily.UefiInsydeH2O
            or FirmwareFamily.UefiPhoenixSct or FirmwareFamily.UefiGeneric)
            return UefiEngineBootstrap.CreateImageSlotEngine(CodecRegistry.Default);
        return null;
    }

    // ---- Deep Hardware Table Scanning (Raw + Decompressed UEFI/Legacy Modules, BUG-07d fix) ----

    private static IEnumerable<(byte[] Data, string Label, bool IsRaw, FirmwareNode? Node)> EnumerateScannablePayloads(IFirmwareImage image)
    {
        yield return (image.RawBytes, "Raw Flash", true, null);

        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in FlattenNodes(image.RootNode))
        {
            if (node.Kind is FirmwareNodeKind.Root or FirmwareNodeKind.FlashRegion or FirmwareNodeKind.FirmwareVolume or FirmwareNodeKind.FreeSpace)
                continue;

            bool isCompressedUefi = node.Kind == FirmwareNodeKind.FfsSection && node.Codec != CodecId.None;
            bool isLegacyMod = node.Kind is FirmwareNodeKind.LegacyModule
                or FirmwareNodeKind.LegacySubModule
                or FirmwareNodeKind.OptionRom
                or FirmwareNodeKind.AcpiTable
                or FirmwareNodeKind.SmbiosTable;
            if (!isCompressedUefi && !isLegacyMod) continue;
            if (!visited.Add(node.Id)) continue;

            byte[]? dec = null;
            try { dec = image.ReadNodePayload(node, decompressed: true); }
            catch { continue; }
            if (dec == null || dec.Length < 32) continue;

            string label = !string.IsNullOrEmpty(node.ModuleId)
                ? $"{node.Name} ({node.ModuleId})"
                : $"{node.Name} @0x{node.Offset:X}";
            yield return (dec, label, false, node);
        }
    }

    private static IReadOnlyList<ScannedTableItem<OptionRomEntry>> ScanOptionRomsDeep(IFirmwareImage image)
    {
        var results = new List<ScannedTableItem<OptionRomEntry>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (buf, label, isRaw, node) in EnumerateScannablePayloads(image))
        {
            try
            {
                foreach (var o in OptionRomParser.Scan(buf, aligned512Only: false))
                {
                    string key = $"{o.VendorId:X4}:{o.DeviceId:X4}:{o.CodeType:X2}:{o.TotalSize}:{(isRaw ? o.Offset : node?.Id)}";
                    if (seen.Add(key))
                        results.Add(new ScannedTableItem<OptionRomEntry>(o, label, isRaw, node));
                    if (results.Count >= 256) return results;
                }
            }
            catch { }
        }
        return results;
    }

    private static IReadOnlyList<ScannedTableItem<AcpiTableEntry>> ScanAcpiTablesDeep(IFirmwareImage image)
    {
        var results = new List<ScannedTableItem<AcpiTableEntry>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (buf, label, isRaw, node) in EnumerateScannablePayloads(image))
        {
            try
            {
                var found = AcpiTableParser.ScanTables(buf, requireValidChecksum: false)
                    .Where(t => t.ChecksumValid || t.Signature is "SLIC" or "MSDM" or "DSDT" or "FACP" or "BGRT");
                foreach (var t in found)
                {
                    string key = $"{t.Signature}:{t.Length}:{t.OemId}:{t.OemTableId}:{(isRaw ? t.Offset : node?.Id)}";
                    if (seen.Add(key))
                        results.Add(new ScannedTableItem<AcpiTableEntry>(t, label, isRaw, node));
                    if (results.Count >= 256) return results;
                }
            }
            catch { }
        }
        return results;
    }

    private static (IReadOnlyList<SmbiosEntryPoint> Eps, IReadOnlyList<ScannedTableItem<SmbiosStructure>> Structs) ScanSmbiosDeep(IFirmwareImage image)
    {
        var eps = new List<SmbiosEntryPoint>();
        var structs = new List<ScannedTableItem<SmbiosStructure>>();

        foreach (var (buf, label, isRaw, node) in EnumerateScannablePayloads(image))
        {
            try
            {
                if (isRaw)
                    eps.AddRange(SmbiosDmiParser.ScanEntryPoints(buf));

                // 1. Check AMIBIOS8 "_AMIDMI_" marker first (real AMIBIOS8 Module 0x06!)
                int amiDmiOff = buf.AsSpan().IndexOf("_AMIDMI_"u8);
                if (amiDmiOff >= 0)
                {
                    int scanStart = amiDmiOff + 8;
                    for (int p = scanStart; p + 16 < Math.Min(buf.Length, scanStart + 256); p++)
                    {
                        byte t = buf[p];
                        byte flen = buf[p + 1];
                        if (t <= 4 && flen >= 0x08 && flen <= 0x30 && p + flen + 2 < buf.Length && buf[p + flen] >= 0x20 && buf[p + flen] <= 0x7E)
                        {
                            var batch = SmbiosDmiParser.ParseStructureStream(buf, p, Math.Min(8192, buf.Length - p));
                            if (batch.Count > 0)
                            {
                                foreach (var s in batch.Where(x => x.Type <= 17 && x.Strings.Count > 0))
                                    structs.Add(new ScannedTableItem<SmbiosStructure>(s, label, isRaw, node));
                                break;
                            }
                        }
                    }
                }

                // 2. Entry-point physical table addresses in raw image
                if (isRaw)
                {
                    foreach (var ep in eps)
                    {
                        if (ep.TableAddress > 0 && ep.TableAddress < (ulong)buf.Length)
                        {
                            var parsed = SmbiosDmiParser.ParseStructureStream(buf, (int)ep.TableAddress, (int)ep.TableLength);
                            foreach (var s in parsed.Where(x => x.Strings.Count > 0))
                                structs.Add(new ScannedTableItem<SmbiosStructure>(s, label, isRaw, node));
                        }
                    }
                }

                // 3. Heuristic Type 0/1 pool scan (keep fast cap per payload)
                if (structs.Count < 64)
                {
                    var foundOffsets = new HashSet<int>();
                    int scanLim = Math.Min(buf.Length, isRaw ? buf.Length : 2 * 1024 * 1024);
                    for (int off = 0; off + 32 < scanLim; off++)
                    {
                        byte t = buf[off];
                        byte len = buf[off + 1];
                        if ((t == 0 && len is >= 0x12 and <= 0x20) || (t == 1 && len is 0x19 or 0x1B))
                        {
                            ushort handle = BinaryCursor.ReadU16LE(buf, off + 2);
                            if (handle > 0x100) continue;
                            int sp = off + len;
                            if (sp + 4 < scanLim && buf[sp] >= 0x20 && buf[sp] <= 0x7E)
                            {
                                var batch = SmbiosDmiParser.ParseStructureStream(buf, off, Math.Min(4096, scanLim - off));
                                if (batch.Count >= 2 && batch.Any(s => s.Strings.Count >= 2 && s.Strings.All(st => IsCleanPrintable(st.Value))))
                                {
                                    foreach (var s in batch)
                                    {
                                        if (s.Type <= 17 && s.Strings.Count > 0 && foundOffsets.Add(s.Offset))
                                            structs.Add(new ScannedTableItem<SmbiosStructure>(s, label, isRaw, node));
                                    }
                                    off += Math.Max(1, batch.Sum(x => x.TotalLength) - 1);
                                    if (structs.Count >= 64) break;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }

        return (eps, structs);
    }

    private static IReadOnlyList<string> DetectZeroFlashOemHints(IFirmwareImage image, FirmwareDetectionResult det)
    {
        var hints = new List<string>();
        bool hasCbs = image.Setup?.Forms.Any(f => f.Title.Contains("AMD CBS", StringComparison.OrdinalIgnoreCase)
                                               || f.Title.Contains("AMD PBS", StringComparison.OrdinalIgnoreCase)) ?? false;
        if (det.AmdEfs != null || hasCbs)
            hints.Add("AMD CBS/PBS Zero-Flash Alternative: boot a universal UEFI form-browser tool from a FAT32 USB drive to unlock hidden AMD CBS/PBS menus without SPI flashing.");

        // Check decompressed payloads & raw bytes for known OEM zero-flash backdoors
        bool foundLenovo = false, foundFujitsu = false, foundZedk = false;
        foreach (var (buf, _, _, _) in EnumerateScannablePayloads(image))
        {
            ReadOnlySpan<byte> sp = buf;
            if (!foundLenovo && (sp.IndexOf("cE!"u8) >= 0 || sp.IndexOf("LenovoAdvanced"u8) >= 0) &&
                (det.Container.VendorHint?.Contains("Lenovo", StringComparison.OrdinalIgnoreCase) == true || image.Family == FirmwareFamily.UefiInsydeH2O))
            {
                foundLenovo = true;
                hints.Add("Lenovo Zero-Flash Unlock: Possible '!cE' / runtime setup patcher / Insyde key-combo unlock path detected (check a universal UEFI form browser or the Lenovo advanced-menu trigger).");
            }
            if (!foundFujitsu && sp.IndexOf("FjSetupHiddenAdminPage"u8) >= 0)
            {
                foundFujitsu = true;
                hints.Add("Fujitsu Zero-Flash Admin Unlock: 'FjSetupHiddenAdminPage' NVRAM variable detected (set to 0x01 via setup_var / RU.efi).");
            }
            if (!foundZedk && sp.IndexOf("AmiSetupFormSetVar"u8) >= 0)
            {
                foundZedk = true;
                hints.Add("AMI zedk Zero-Flash Unlock: 'AmiSetupFormSetVar' detected — hidden menus can be exposed via runtime NVRAM variable without flashing SPI.");
            }
        }

        return hints;
    }

    private static bool IsCleanPrintable(string s)
    {
        if (s.Length == 0 || s.Length > 128) return false;
        foreach (char c in s)
            if (c < 0x20 || c > 0x7E) return false;
        return true;
    }

    // ---- Wave 6: Table Locator, Flash-Lock Detector, UEFIPatch Executor & Two-ROM Diff ----

    public List<LocatedTableEntry> ScanHardwareTables()
    {
        var all = new List<LocatedTableEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (buf, label, _, _) in EnumerateScannablePayloads(Image))
        {
            try
            {
                foreach (var hit in TableLocator.ScanBuffer(buf, label))
                {
                    string key = $"{hit.Kind}:{hit.SourceModule}:{hit.Offset}:{hit.Length}";
                    if (seen.Add(key)) all.Add(hit);
                    if (all.Count >= 500) return all;
                }
            }
            catch { }
        }
        return all;
    }

    public List<FlashLockItem> DetectFlashLocks()
    {
        var items = new List<FlashLockItem>();
        var setup = Image.Setup;
        if (setup == null) return items;

        foreach (var q in setup.AllQuestions)
        {
            if (!FlashLockRegex.IsMatch(q.Name) && !FlashLockRegex.IsMatch(q.Help))
                continue;
            if (q.Kind is not (SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric))
                continue;

            var disabledOpt = q.Options.FirstOrDefault(o =>
                o.Text.Contains("Disabled", StringComparison.OrdinalIgnoreCase) || o.Text.Equals("Off", StringComparison.OrdinalIgnoreCase));
            long disableVal = disabledOpt?.Value ?? 0L;

            string setupVar = q.VarRef?.FormatSetupVarCommand((ulong)Math.Max(0, disableVal))
                ?? setup.ExportRuntimeCommand(q, disableVal)
                ?? "(Legacy CMOS — change in Setup / ROM)";
            string ruHint = q.VarRef?.FormatRuEfiHint((ulong)Math.Max(0, disableVal)) ?? "";
            string amiWriter = q.VarRef != null && !q.VarRef.IsLegacyCmos
                ? $"AMISetupWriter.efi 0x{q.VarRef.ByteOffset:X} 0x{disableVal:X}"
                : "";

            string curDef = q.OptimalDefault.HasValue
                ? (q.Options.FirstOrDefault(o => o.Value == q.OptimalDefault.Value)?.Text ?? $"0x{q.OptimalDefault.Value:X}")
                : "—";

            items.Add(new FlashLockItem
            {
                Question = q,
                LockKind = q.Name.Contains("FPRR", StringComparison.OrdinalIgnoreCase) ? "FPRR (FPT 368/280)"
                         : q.Name.Contains("BIOS Lock", StringComparison.OrdinalIgnoreCase) ? "BIOS Lock / BLE (FPT 280)"
                         : q.Name.Contains("SMI", StringComparison.OrdinalIgnoreCase) || q.Name.Contains("SMM", StringComparison.OrdinalIgnoreCase) ? "SMI/SMM Lock"
                         : "SPI / Flash Lock",
                CurrentDefault = curDef,
                SetupVarCommand = setupVar,
                AmiSetupWriterCommand = amiWriter,
                RuEfiHint = ruHint,
            });
        }
        return items;
    }

    /// <summary>
    /// Dry-runs UEFIPatch `patches.txt` rules (UEFI `&lt;GUID&gt; &lt;SecType&gt; P|O:...` and Legacy `MOD:&lt;id&gt; P|O:...`)
    /// across the loaded firmware image and produces transactional <see cref="PatchOperation"/>s ready for queuing.
    /// </summary>
    public PatchExecutionPreview PreviewPatchRulesText(string patchesText)
    {
        var rules = UniversalPatchEngine.ParsePatchesText(patchesText, out var parseErrors);
        var preview = new PatchExecutionPreview();
        preview.ParseErrors.AddRange(parseErrors);
        preview.Summary.TotalRules = rules.Count;

        if (rules.Count == 0)
            return preview;

        var matchedRuleLines = new HashSet<int>();

        // 1. UEFI rules: match every FFS file with matching GUID + section with matching Type (handling duplicate copies!)
        var uefiRules = rules.Where(r => r.TargetKind == PatchTargetKind.UefiSection).ToList();
        if (uefiRules.Count > 0 && Image is UefiFirmwareImage uefi)
        {
            var byGuid = uefiRules.GroupBy(r => r.FileGuid!.Value).ToDictionary(g => g.Key, g => g.ToList());
            var allNodes = FlattenNodes(uefi.RootNode).ToList();

            foreach (var kv in byGuid)
            {
                Guid guid = kv.Key;
                var guidRules = kv.Value;
                var matchingFiles = allNodes.Where(n => n.Kind == FirmwareNodeKind.FfsFile && n.FileGuid == guid).ToList();
                if (matchingFiles.Count > 1)
                    preview.DuplicateTargetAlerts.Add($"Duplicate FFS copy detected for GUID {guid.ToString().ToUpperInvariant()}: {matchingFiles.Count} instance(s) found — patching all matching copies!");

                foreach (var fNode in matchingFiles)
                {
                    int enclosingSec = FindEnclosingCompressedSectionOffset(fNode);
                    foreach (var sNode in fNode.Children.Where(c => c.Kind == FirmwareNodeKind.FfsSection))
                    {
                        byte secType = sNode.EngineTag is FfSection ffSec ? ffSec.Type : (byte)0;
                        var secRules = guidRules.Where(r => r.SectionType == secType).ToList();
                        if (secRules.Count == 0) continue;

                        byte[]? body = Image.ReadNodePayload(sNode, decompressed: true);
                        if (body == null || body.Length == 0) continue;

                        string desc = $"{fNode.Name} [sec 0x{secType:X2} @0x{sNode.Offset:X}]";
                        var subSummary = UniversalPatchEngine.ApplyRulesToBuffer(body, secRules, desc, out byte[] patchedBody);

                        preview.Summary.TotalHits += subSummary.TotalHits;
                        preview.Summary.Hits.AddRange(subSummary.Hits);
                        preview.Summary.Warnings.AddRange(subSummary.Warnings);
                        preview.Summary.Errors.AddRange(subSummary.Errors);

                        if (subSummary.TotalHits > 0)
                        {
                            foreach (var h in subSummary.Hits) matchedRuleLines.Add(h.Rule.LineNumber);

                            if (sNode.Codec != CodecId.None)
                            {
                                preview.Operations.Add(new PatchOperation
                                {
                                    Kind = PatchOperationKind.ReplaceSectionContent,
                                    TargetNodeId = sNode.Id,
                                    TargetSectionOffset = sNode.Offset,
                                    Offset = 0,
                                    PreviousBytes = body,
                                    NewBytes = patchedBody,
                                    Description = $"UEFIPatch {desc}: {subSummary.TotalHits} hit(s)",
                                });
                            }
                            else
                            {
                                int dataOff = sNode.Offset + sNode.HeaderLength;
                                foreach (var h in subSummary.Hits)
                                {
                                    preview.Operations.Add(new PatchOperation
                                    {
                                        Kind = PatchOperationKind.OverwriteBytes,
                                        TargetNodeId = sNode.Id,
                                        TargetSectionOffset = enclosingSec,
                                        Offset = dataOff + h.Offset,
                                        PreviousBytes = h.OriginalBytes,
                                        NewBytes = h.PatchedBytes,
                                        Description = $"UEFIPatch {desc} +0x{h.Offset:X}: {h.Rule.Comment ?? h.Rule.RawLine}",
                                    });
                                }
                            }
                        }
                    }
                }
            }
        }

        // 2. Legacy rules: match MOD:<HexIdOrClass> across LegacyModule / LegacySubModule nodes
        var legacyRules = rules.Where(r => r.TargetKind == PatchTargetKind.LegacyModule).ToList();
        if (legacyRules.Count > 0)
        {
            var legacyNodes = FlattenNodes(Image.RootNode)
                .Where(n => n.Kind is FirmwareNodeKind.LegacyModule or FirmwareNodeKind.LegacySubModule)
                .ToList();

            foreach (var grp in legacyRules.GroupBy(r => r.LegacyModuleSelector ?? "", StringComparer.OrdinalIgnoreCase))
            {
                string sel = grp.Key;
                var matches = legacyNodes.Where(n => LegacySelectorMatches(n, sel)).ToList();
                if (matches.Count > 1)
                    preview.DuplicateTargetAlerts.Add($"Multiple Legacy modules matched 'MOD:{sel}': {matches.Count} instance(s).");

                foreach (var modNode in matches)
                {
                    byte[]? body = Image.ReadNodePayload(modNode, decompressed: true);
                    if (body == null || body.Length == 0) continue;

                    string desc = $"{modNode.Name} (MOD:{sel})";
                    var subSummary = UniversalPatchEngine.ApplyRulesToBuffer(body, grp, desc, out byte[] patchedBody);
                    preview.Summary.TotalHits += subSummary.TotalHits;
                    preview.Summary.Hits.AddRange(subSummary.Hits);
                    preview.Summary.Warnings.AddRange(subSummary.Warnings);
                    preview.Summary.Errors.AddRange(subSummary.Errors);

                    if (subSummary.TotalHits > 0)
                    {
                        foreach (var h in subSummary.Hits) matchedRuleLines.Add(h.Rule.LineNumber);
                        preview.Operations.Add(new PatchOperation
                        {
                            Kind = PatchOperationKind.ReplaceNode,
                            TargetNodeId = modNode.Id,
                            TargetSectionOffset = -1,
                            Offset = modNode.Offset,
                            PreviousBytes = body,
                            NewBytes = patchedBody,
                            Description = $"Legacy Patch {desc}: {subSummary.TotalHits} hit(s)",
                        });
                    }
                }
            }
        }

        preview.Summary.MatchedRules = matchedRuleLines.Count;
        preview.Summary.UnmatchedRules = Math.Max(0, rules.Count - matchedRuleLines.Count);
        return preview;
    }

    /// <summary>
    /// Evaluates the pack gates for a patch preview, mirroring CLI `patch &lt;rom&gt; &lt;pack-id&gt;` (QC2-007):
    /// <see cref="PatchPackLibrary.TryGet"/> resolves the built-in pack by id, <see cref="PatchPackLibrary.AssessCompatibility"/>
    /// classifies it against the loaded image (Incompatible is refused unless the caller's force override is set),
    /// ExpectedHits is compared with the observed hit count, the protected-region guard is evaluated for the queued
    /// operations and <see cref="BiosRiskPolicy"/> decides whether an explicit confirmation (--yes) is required.
    /// Pass <paramref name="packId"/> null/empty for custom patches.txt rules: compatibility / ExpectedHits are skipped
    /// exactly like a CLI patches file, while the guard and risk policy still run.
    /// </summary>
    public PatchPackGateResult EvaluatePatchGate(string? packId, PatchExecutionPreview preview, bool allowProtectedOverride = false)
    {
        ArgumentNullException.ThrowIfNull(preview);

        PatchPack? pack = null;
        if (!string.IsNullOrWhiteSpace(packId) && PatchPackLibrary.TryGet(packId, out var resolved))
            pack = resolved;

        PatchPackAssessment? assessment = pack != null
            ? PatchPackLibrary.AssessCompatibility(pack, Image, Detection)
            : null;

        var plan = new FirmwarePatchPlan { AllowProtectedRangeOverride = allowProtectedOverride };
        plan.Operations.AddRange(preview.Operations);

        SafetyGateResult guard;
        if (Image is UefiFirmwareImage uefi)
            guard = UefiWriteGuard.EvaluatePlan(uefi, plan);
        else
            guard = BiosSafetyGate.Evaluate(Image.RawBytes, Image.Container, Image.Security, BiosSafetyGate.EditsFromPlan(plan));

        RiskConfirmation confirmation;
        try
        {
            confirmation = BiosRiskPolicy.Evaluate(Security, pack?.RiskLevel ?? SecuritySeverity.Info, plan, guard,
                Detection.Container.WrapperKind, isPack: pack != null);
        }
        catch
        {
            confirmation = new RiskConfirmation();
        }

        return new PatchPackGateResult
        {
            Pack = pack,
            Assessment = assessment,
            ExpectedHits = pack?.ExpectedHits,
            ObservedHits = preview.Summary.TotalHits,
            Guard = guard,
            Confirmation = confirmation,
        };
    }

    private static bool LegacySelectorMatches(FirmwareNode node, string selector)
    {
        string normSel = selector.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? selector[2..] : selector;
        string modId = node.ModuleId ?? "";
        string normId = modId.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? modId[2..] : modId;
        if (normId.Equals(normSel, StringComparison.OrdinalIgnoreCase)) return true;
        if (int.TryParse(normSel, System.Globalization.NumberStyles.HexNumber, null, out int selNum) &&
            int.TryParse(normId, System.Globalization.NumberStyles.HexNumber, null, out int idNum) &&
            selNum == idNum)
            return true;
        return node.Name.Contains(selector, StringComparison.OrdinalIgnoreCase);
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

    /// <summary>
    /// Compares this loaded ROM against a second ROM file on disk for crossflash / mod analysis.
    /// </summary>
    public string CompareWithOtherRom(string otherPath)
    {
        var other = LoadFromFile(otherPath);
        var sb = new StringBuilder();
        sb.AppendLine($"=== TWO-ROM CROSSFLASH / MOD COMPARISON ===");
        sb.AppendLine($"ROM A (Current): {FileName}  |  {Image.Family}  |  {Image.RawBytes.Length:N0} B");
        sb.AppendLine($"ROM B (Compare): {other.FileName}  |  {other.Image.Family}  |  {other.Image.RawBytes.Length:N0} B");
        sb.AppendLine();

        var diff = ByteDiff.Compare(Image.RawBytes, other.Image.RawBytes);
        sb.AppendLine($"Raw Payload Byte Diff: {(diff.IsIdentical ? "BYTE-IDENTICAL" : $"{diff.TotalChangedBytes:N0} byte(s) differ across {diff.Ranges.Count:N0} range(s)")}");
        sb.AppendLine();

        // Region comparison
        sb.AppendLine("Flash Regions:");
        sb.AppendLine($"  ROM A: {string.Join(", ", Image.Regions.Select(r => $"{r.Name} (0x{r.Offset:X}+{r.Length:X})"))}");
        sb.AppendLine($"  ROM B: {string.Join(", ", other.Image.Regions.Select(r => $"{r.Name} (0x{r.Offset:X}+{r.Length:X})"))}");
        sb.AppendLine();

        // Module / FFS file comparison by GUID or ModuleId
        Dictionary<string, FirmwareNode> IndexModules(IFirmwareImage img)
        {
            var dict = new Dictionary<string, FirmwareNode>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in FlattenNodes(img.RootNode))
            {
                if (n.Kind is not (FirmwareNodeKind.FfsFile or FirmwareNodeKind.LegacyModule)) continue;
                string key = n.FileGuid.HasValue ? n.FileGuid.Value.ToString().ToUpperInvariant()
                    : !string.IsNullOrEmpty(n.ModuleId) ? $"MOD:{n.ModuleId}"
                    : n.Name;
                dict.TryAdd(key, n);
            }
            return dict;
        }

        var modsA = IndexModules(Image);
        var modsB = IndexModules(other.Image);

        var onlyA = modsA.Keys.Except(modsB.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var onlyB = modsB.Keys.Except(modsA.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var changed = new List<string>();

        foreach (var k in modsA.Keys.Intersect(modsB.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var a = modsA[k];
            var b = modsB[k];
            if (a.Length != b.Length)
            {
                changed.Add($"  ~ {k} ({a.Name}): {a.Length:N0} B -> {b.Length:N0} B");
            }
            else
            {
                byte[]? pa = Image.ReadNodePayload(a, false);
                byte[]? pb = other.Image.ReadNodePayload(b, false);
                if (pa != null && pb != null && !pa.AsSpan().SequenceEqual(pb))
                    changed.Add($"  ~ {k} ({a.Name}): content differs ({a.Length:N0} B)");
            }
        }

        sb.AppendLine($"Modules/Files Summary: {modsA.Count} in A, {modsB.Count} in B | Only A: {onlyA.Count}, Only B: {onlyB.Count}, Changed: {changed.Count}");
        foreach (var k in onlyA.Take(40)) sb.AppendLine($"  - [Only A] {k} ({modsA[k].Name}, {modsA[k].Length:N0} B)");
        foreach (var k in onlyB.Take(40)) sb.AppendLine($"  + [Only B] {k} ({modsB[k].Name}, {modsB[k].Length:N0} B)");
        foreach (var line in changed.Take(80)) sb.AppendLine(line);
        if (changed.Count > 80) sb.AppendLine($"  … and {changed.Count - 80} more changed module(s).");

        return sb.ToString();
    }

    /// <summary>
    /// Builds a 4 MB dual-2MB mirrored SPI image from a 2 MB Legacy ROM (e.g., W25Q32BV upgrade on P5E3 Pro).
    /// </summary>
    public byte[] BuildMirrored4MbRom()
    {
        if (Image.RawBytes.Length != 2 * 1024 * 1024)
            throw new InvalidOperationException($"2 MB -> 4 MB SPI mirroring requires a 2,097,152-byte ROM (current payload is {Image.RawBytes.Length:N0} B).");

        byte[] half = (byte[])Image.RawBytes.Clone();
        // Mirror parity with CLI `legacy mirror4m`: recalculate the AMIBIOS8 $BCS 32-bit BootBlock
        // dword checksum in the top 64 KB before duplicating the image.
        TryFixAmiBcsChecksum(half);

        byte[] output = new byte[4 * 1024 * 1024];
        Buffer.BlockCopy(half, 0, output, 0, half.Length);
        Buffer.BlockCopy(half, 0, output, half.Length, half.Length);
        return output;
    }

    private static bool TryFixAmiBcsChecksum(byte[] rom2m)
    {
        int bbStart = rom2m.Length - 0x10000;
        var bb = rom2m.AsSpan(bbStart, 0x10000);
        int bcsRel = bb.IndexOf("$BCS"u8);
        if (bcsRel < 0 || bcsRel + 8 > bb.Length) return false;

        int csumOff = bcsRel + 4;
        BinaryCursor.WriteU32LE(bb, csumOff, 0);
        uint sum = Checksums.Sum32LE(bb);
        BinaryCursor.WriteU32LE(bb, csumOff, unchecked(0u - sum));
        return true;
    }

    // ---- Transactional Queue & Undo ----

    public void QueueOperation(PatchOperation op, string category, string? description = null)
    {
        ArgumentNullException.ThrowIfNull(op);
        lock (_gate)
        {
            var stamped = WithNextSequence(op);
            _queuedOps.Add(stamped);
            _history.Add(new SessionChangeRecord
            {
                Category = category,
                Description = description ?? stamped.Description,
                Operations = [stamped],
            });
        }
        ChangesUpdated?.Invoke();
    }

    public IReadOnlyList<PatchOperation> QueueOperations(IEnumerable<PatchOperation> ops, string category, string description)
    {
        var list = ops.Select(WithNextSequence).ToList();
        if (list.Count == 0) return list;
        lock (_gate)
        {
            _queuedOps.AddRange(list);
            _history.Add(new SessionChangeRecord
            {
                Category = category,
                Description = description,
                Operations = list,
            });
        }
        ChangesUpdated?.Invoke();
        return list;
    }

    public void RecordSetupEditNotification(string description, int editCount = 1)
    {
        lock (_gate)
        {
            _history.Add(new SessionChangeRecord
            {
                Category = "Setup",
                Description = description,
                IsSetupEdit = true,
                SetupEditCount = Math.Max(1, editCount),
            });
        }
        ChangesUpdated?.Invoke();
    }

    /// <summary>
    /// Records the result of an <see cref="IModRecipe"/> without duplicating UEFI Setup operations
    /// already tracked inside <see cref="UefiFirmwareImage.UefiSetup"/>.
    /// Keeps Undo (<see cref="UndoLast"/>) consistent across both setup edits and extra binary/module operations.
    /// </summary>
    public int RecordRecipeApplication(IModRecipe recipe, ModRecipeResult result, int newSetupEdits)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(result);

        List<PatchOperation> opsToQueue;
        lock (_gate)
        {
            if (Image is UefiFirmwareImage uefi && uefi.UefiSetup != null && newSetupEdits > 0)
            {
                var setupOps = uefi.UefiSetup.BuildPatchPlan().Operations;
                opsToQueue = result.Plan.Operations
                    .Where(op => !setupOps.Any(sop => OperationsEquivalent(sop, op)))
                    .Select(WithNextSequence)
                    .ToList();
            }
            else if (Image is not UefiFirmwareImage && newSetupEdits > 0)
            {
                opsToQueue = result.Plan.Operations
                    .Where(op => op.Kind != PatchOperationKind.UpdateSetupDefaults)
                    .Select(WithNextSequence)
                    .ToList();
            }
            else
            {
                opsToQueue = result.Plan.Operations.Select(WithNextSequence).ToList();
            }

            if (opsToQueue.Count > 0)
                _queuedOps.AddRange(opsToQueue);

            _history.Add(new SessionChangeRecord
            {
                Category = "Recipe",
                Description = $"{recipe.Name}: {result.Summary}",
                Operations = opsToQueue,
                IsSetupEdit = newSetupEdits > 0,
                SetupEditCount = Math.Max(0, newSetupEdits),
            });
        }

        ChangesUpdated?.Invoke();
        return opsToQueue.Count;
    }

    private static bool OperationsEquivalent(PatchOperation a, PatchOperation b) =>
        a.Kind == b.Kind
        && a.TargetSectionOffset == b.TargetSectionOffset
        && a.Offset == b.Offset
        && string.Equals(a.TargetNodeId, b.TargetNodeId, StringComparison.Ordinal)
        && a.PreviousBytes.AsSpan().SequenceEqual(b.PreviousBytes)
        && a.NewBytes.AsSpan().SequenceEqual(b.NewBytes);

    public bool UndoLastSetupEdit()
    {
        bool changed;
        lock (_gate)
        {
            if (Image.Setup == null || Image.Setup.PendingEdits.Count == 0)
                return false;
            // A recipe record may cover N Setup edits; undo as many as that record queued so the
            // history record and the pending-edit stack stay in sync (previously only 1 was undone
            // while the whole record was dropped, leaving N-1 orphaned edits).
            int idx = _history.FindLastIndex(r => r.IsSetupEdit);
            int steps = idx >= 0 ? Math.Max(1, _history[idx].SetupEditCount) : 1;
            bool any = false;
            for (int i = 0; i < steps; i++)
                any |= Image.Setup.UndoLastEdit();
            bool removedOps = false;
            if (idx >= 0)
            {
                // Mixed recipe records (Setup edits + binary/module operations) must drop their queued
                // operations too, matching UndoLast bookkeeping — otherwise they stay queued invisibly.
                var rec = _history[idx];
                foreach (var op in rec.Operations) removedOps |= _queuedOps.Remove(op);
                _history.RemoveAt(idx);
            }
            changed = any || removedOps;
        }
        if (changed) ChangesUpdated?.Invoke();
        return changed;
    }

    public void RemoveOperationsWhere(Predicate<PatchOperation> match)
    {
        int removed;
        lock (_gate)
        {
            removed = _queuedOps.RemoveAll(match);
            foreach (var rec in _history)
                rec.Operations.RemoveAll(match);
            _history.RemoveAll(r => !r.IsSetupEdit && r.Operations.Count == 0);
        }
        if (removed > 0) ChangesUpdated?.Invoke();
    }

    public bool UndoLast(out string message)
    {
        bool changed;
        lock (_gate)
        {
            if (_history.Count == 0)
            {
                if (Image.Setup != null && Image.Setup.PendingEdits.Count > 0 && Image.Setup.UndoLastEdit())
                {
                    message = "Undid last Setup edit.";
                    changed = true;
                }
                else
                {
                    message = "Nothing to undo.";
                    changed = false;
                }
            }
            else
            {
                var last = _history[^1];
                _history.RemoveAt(_history.Count - 1);

                if (last.IsSetupEdit)
                {
                    int steps = Math.Max(1, last.SetupEditCount);
                    for (int i = 0; i < steps; i++)
                        Image.Setup?.UndoLastEdit();
                }

                foreach (var op in last.Operations)
                    _queuedOps.Remove(op);

                message = $"Undid [{last.Category}]: {last.Description}";
                changed = true;
            }
        }
        if (changed) ChangesUpdated?.Invoke();
        return changed;
    }

    private PatchOperation WithNextSequence(PatchOperation op) => new()
    {
        Kind = op.Kind,
        Description = op.Description,
        TargetSectionOffset = op.TargetSectionOffset,
        Offset = op.Offset,
        PreviousBytes = op.PreviousBytes,
        NewBytes = op.NewBytes,
        TargetNodeId = op.TargetNodeId,
        Sequence = op.Sequence > 0 ? op.Sequence : Interlocked.Increment(ref _opSeq),
        EnginePayload = op.EnginePayload,
    };

    // ---- Transactional Build & Pre-Flash Verification ----

    public FirmwarePatchPlan CompileEffectivePlan(bool allowProtectedOverride, bool rewrapOuter)
    {
        // Snapshot the queued operations / history / Setup pending edits under the gate: a dry build runs on a
        // background thread while the UI stays live, so an unguarded enumeration raced QueueOperation/Undo
        // (QC F2: "Collection was modified" false dry-build failures).
        lock (_gate)
        {
            var plan = new FirmwarePatchPlan
            {
                AllowProtectedRangeOverride = allowProtectedOverride,
                RewrapOuterContainer = rewrapOuter,
            };

            if (Image is UefiFirmwareImage uefi && uefi.UefiSetup != null && uefi.UefiSetup.PendingEdits.Count > 0)
            {
                var setupPlan = uefi.UefiSetup.BuildPatchPlan();
                plan.Operations.AddRange(setupPlan.Operations);
                plan.Notes.AddRange(setupPlan.Notes);
            }

            plan.Operations.AddRange(_queuedOps);
            foreach (var rec in _history)
                plan.Notes.Add($"[{rec.Category}] {rec.Description}");

            return plan;
        }
    }

    public BuildResult BuildAndVerify(bool allowProtectedOverride, bool rewrapOuter)
    {
        var plan = CompileEffectivePlan(allowProtectedOverride, rewrapOuter);
        var result = Image.Rebuild(plan);

        if (result.Success)
        {
            // Append Intel FIT pointer audit + FV Pad-File invariance check
            var fitCheck = UniversalSecurityAnalyzer.ValidateFitPointers(result.OutputBytes, Image.Container);
            if (!result.Verification.Checks.Any(c => c.Name.Contains("FIT", StringComparison.OrdinalIgnoreCase)))
                result.Verification.Checks.Add(fitCheck);

            if (Image is UefiFirmwareImage uefi)
            {
                var padCheck = CheckUefiPadFileInvariance(uefi.RawBytes, result.OutputBytes, uefi.Codecs);
                result.Verification.Checks.Add(padCheck);
            }

            // Protected-region write guard (FD/ME/GbE, $PSP/$BHD, BootBlock FV, Boot Guard IBB, NVRAM/FTW) and
            // post-write self-check (intended-range coverage + FFS/FV checksum self-check). Blocked zones are folded
            // into TouchedProtectedRanges so the Save dialog's anti-brick gate + red banner + checkbox unlock them.
            SafetyGateResult guard;
            WriteReport writeReport;
            if (Image is UefiFirmwareImage guardUefi)
            {
                guard = UefiWriteGuard.EvaluatePlan(guardUefi, plan);
                writeReport = UefiWriteGuard.VerifyWrite(guardUefi, plan, result.OutputBytes);
            }
            else
            {
                guard = BiosSafetyGate.Evaluate(Image.RawBytes, Image.Container, Image.Security, BiosSafetyGate.EditsFromPlan(plan));
                writeReport = PostWriteVerifier.Verify(Image.RawBytes, result.OutputBytes, BiosSafetyGate.EditsFromPlan(plan), null, "Legacy");
            }

            result.Verification.Checks.Add(new VerificationCheck
            {
                Name = "Protected-region write guard",
                Passed = guard.Verdict != SafetyGateVerdict.Blocked || plan.AllowProtectedRangeOverride,
                Detail = guard.Summary,
            });
            foreach (var hit in guard.BlockedHits)
            {
                if (result.TouchedProtectedRanges.Any(p => p.Offset == hit.Zone.Offset && p.Length == hit.Zone.Length)) continue;
                result.TouchedProtectedRanges.Add(new ProtectedRange
                {
                    Name = $"[GUARD] {hit.Zone.Name}",
                    Offset = hit.Zone.Offset,
                    Length = hit.Zone.Length,
                    Severity = SecuritySeverity.CriticalBrickRisk,
                    Reason = $"{hit.Zone.Reason} (edit: {hit.Edit.Label})",
                });
            }
            foreach (var hit in guard.ConfirmHits)
                result.Warnings.Add($"Guard confirmation tier: '{hit.Edit.Label}' touches {hit.Zone.Name} (0x{hit.Zone.Offset:X8}..0x{hit.Zone.EndOffset:X8}).");

            result.Verification.Checks.Add(new VerificationCheck
            {
                Name = "Post-write: intended-range coverage",
                Passed = writeReport.StrayChanges.Count == 0,
                Detail = writeReport.StrayChanges.Count == 0
                    ? "every changed byte lies inside an intended rule/recipe range"
                    : $"{writeReport.StrayChanges.Count} stray change(s): " +
                      string.Join(", ", writeReport.StrayChanges.Take(4).Select(s => $"0x{s.Offset:X8}+0x{s.Length:X}")),
            });
            foreach (var c in writeReport.Checks)
            {
                if (c.Name.Equals("Image length preserved", StringComparison.OrdinalIgnoreCase)) continue;
                if (c.Name.StartsWith("FV pad files", StringComparison.OrdinalIgnoreCase)) continue; // session adds its own pad check
                if (result.Verification.Checks.Any(x => x.Name == "Post-write: " + c.Name)) continue;
                result.Verification.Checks.Add(new VerificationCheck { Name = "Post-write: " + c.Name, Passed = c.Passed, Detail = c.Detail });
            }
            foreach (var s in writeReport.StrayChanges.Take(6))
                result.Warnings.Add($"Post-write stray change at 0x{s.Offset:X8}+0x{s.Length:X} (not covered by any intended rule/recipe range).");
        }

        if (result.Success && rewrapOuter && IsWrapped &&
            Detection.Container.WrapperKind != WrapperKind.DellPfs &&
            result.OutputBytes.Length == Image.RawBytes.Length)
        {
            try
            {
                byte[] rewrapped = Detection.Unwrap.Rewrap(result.OutputBytes);
                var wrappedRes = new BuildResult
                {
                    Success = true,
                    OutputBytes = rewrapped,
                    SizePreserved = rewrapped.Length == OriginalFileBytes.Length,
                    ZeroShiftGapMode = result.ZeroShiftGapMode,
                    OuterRewrapped = true,
                    Summary = result.Summary + $" (re-wrapped into {Detection.Container.WrapperKind})",
                    Verification = result.Verification,
                };
                wrappedRes.Warnings.AddRange(result.Warnings);
                wrappedRes.Warnings.Add("Outer vendor wrapper re-attached; original cryptographic wrapper signature is NOT valid for modified payloads.");
                wrappedRes.TouchedProtectedRanges.AddRange(result.TouchedProtectedRanges);
                return wrappedRes;
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"Could not re-wrap outer container: {ex.Message}");
            }
        }
        else if (result.Success && rewrapOuter && IsWrapped
                 && Detection.Container.WrapperKind != WrapperKind.DellPfs
                 && result.OutputBytes.Length != Image.RawBytes.Length)
        {
            result.Warnings.Add(
                $"Outer vendor wrapper NOT re-attached: rebuilt payload is {result.OutputBytes.Length:N0} B vs original {Image.RawBytes.Length:N0} B " +
                "(capsule header can only wrap an identical-size payload) — the output file is the RAW flash image, flash it with a programmer/FPT/FlashBack rather than the vendor updater.");
        }

        return result;
    }

    private static VerificationCheck CheckUefiPadFileInvariance(byte[] orig, byte[] rebuilt, CodecRegistry codecs)
    {
        try
        {
            var wOrig = new FfWalker(orig, codecs);
            wOrig.ScanImage();
            var wNew = new FfWalker(rebuilt, codecs);
            wNew.ScanImage();

            int padCount = 0;
            int changedPads = 0;
            foreach (var v in wOrig.Vols)
            {
                foreach (var f in v.Files)
                {
                    if (f.FileType != 0xF0) continue; // EFI_FV_FILETYPE_FFS_PAD
                    padCount++;
                    int len = (int)Math.Min(f.Size, int.MaxValue);
                    if (f.Off + len > orig.Length || f.Off + len > rebuilt.Length ||
                        !orig.AsSpan(f.Off, len).SequenceEqual(rebuilt.AsSpan(f.Off, len)))
                    {
                        changedPads++;
                    }
                }
            }

            return new VerificationCheck
            {
                Name = "UEFI FV Pad-File Invariance (pad-file invariant guard)",
                Passed = changedPads == 0,
                Detail = changedPads == 0
                    ? $"All {padCount} outer FFS_PAD file(s) byte-identical"
                    : $"{changedPads}/{padCount} outer FFS_PAD file(s) modified (check gap-mode alignment)",
            };
        }
        catch (Exception ex)
        {
            // A check that could not run must NOT be reported as PASS (fail-closed): show it as failed
            // with the exception text so the user sees the pad-file guard did not complete.
            return new VerificationCheck
            {
                Name = "UEFI FV Pad-File Invariance (pad-file invariant guard)",
                Passed = false,
                Detail = $"Check failed to run: {ex.Message}",
            };
        }
    }

    public string GenerateFlashRecoverySheet(BuildResult res, string outputFileName, bool wasRewrapped)
    {
        byte[] orig = wasRewrapped ? OriginalFileBytes : Image.RawBytes;
        List<string> notes;
        lock (_gate) notes = _history.Select(h => $"[{h.Category}] {h.Description}").ToList();
        return FlashRecoverySheetGenerator.Generate(
            orig,
            res.OutputBytes,
            FileName,
            outputFileName,
            Detection,
            Security,
            IntelMe,
            res.Verification,
            notes);
    }

    // ---- Export Generators ----

    public string ExportSetupVarScript()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# BIOSAnything — setup_var_cv / RU.efi Runtime Unlock Script");
        sb.AppendLine($"# Source ROM: {FileName} ({Image.Family})");
        sb.AppendLine($"# Generated:  {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine();

        var setup = Image.Setup;
        if (setup == null)
        {
            sb.AppendLine("# No Setup model detected in this firmware image.");
            return sb.ToString();
        }

        int count = 0;

        HashSet<string> editedTargets;
        lock (_gate)
            editedTargets = setup.PendingEdits.Select(e => e.TargetId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var editedQuestions = setup.AllQuestions.Where(q => editedTargets.Contains(q.Id) && q.VarRef != null).ToList();
        if (editedQuestions.Count > 0)
        {
            sb.AppendLine("# === Queued Setup Edits ===");
            foreach (var q in editedQuestions)
            {
                long val = q.OptimalDefault ?? q.FailsafeDefault ?? 0;
                string? cmd = setup.ExportRuntimeCommand(q, val) ?? q.VarRef!.FormatSetupVarCommand((ulong)Math.Max(0, val));
                if (!string.IsNullOrWhiteSpace(cmd))
                {
                    sb.AppendLine($"# {q.Name}");
                    sb.AppendLine(cmd);
                    string? ru = q.VarRef?.FormatRuEfiHint((ulong)Math.Max(0, val));
                    if (!string.IsNullOrWhiteSpace(ru)) sb.AppendLine($"# {ru}");
                    count++;
                }
            }
            sb.AppendLine();
        }

        string[] keywords = ["CFG Lock", "Overclocking Lock", "Above 4G", "Re-Size BAR", "Resizable BAR", "BIOS Lock", "FPRR", "SMI Lock"];
        var notable = setup.AllQuestions
            .Where(q => q.VarRef != null && !q.VarRef.IsLegacyCmos &&
                        keywords.Any(k => q.Name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            .Take(40)
            .ToList();

        if (notable.Count > 0)
        {
            sb.AppendLine("# === Notable Runtime Unlock Variables ===");
            foreach (var q in notable)
            {
                long val = q.OptimalDefault ?? 0;
                string? cmd = q.VarRef!.FormatSetupVarCommand((ulong)Math.Max(0, val));
                if (!string.IsNullOrWhiteSpace(cmd))
                {
                    sb.AppendLine($"# {q.Name} (current default: 0x{val:X})");
                    sb.AppendLine(cmd);
                    count++;
                }
            }
        }

        if (count == 0)
            sb.AppendLine("# No UEFI VarStore-backed questions found (Legacy CMOS BIOSes do not use setup_var).");

        return sb.ToString();
    }

    /// <summary>
    /// Called after a verified ROM file has been written: marks queued operations and Setup edits
    /// as committed WITHOUT invoking undo callbacks (preserving in-memory Setup state if the session
    /// is not immediately reloaded from disk).
    /// </summary>
    public void CommitSaved()
    {
        lock (_gate)
        {
            if (Image.Setup != null)
            {
                var edits = Image.Setup.PendingEdits;
                for (int i = Math.Min(_committedSetupEditBaseline, edits.Count); i < edits.Count; i++)
                {
                    var e = edits[i];
                    _committedChanges.Add($"- `{e.TargetId}` **{e.PropertyName}**: `{e.OldValue}` → `{e.NewValue}` — {e.Description}");
                }
                _committedSetupEditBaseline = edits.Count;
            }
            foreach (var op in _queuedOps)
                _committedChanges.Add($"- **[{op.Kind}]** {op.Description} (offset `0x{op.Offset:X}`, {op.NewBytes.Length:N0} bytes)");

            _queuedOps.Clear();
            _history.Clear();
        }
        ChangesUpdated?.Invoke();
    }

    public string ExportChangelogMarkdown()
    {
        lock (_gate)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# BIOSAnything — Firmware Modification Changelog");
            sb.AppendLine();
            sb.AppendLine($"- **Source File:** `{FileName}` ({OriginalFileBytes.Length:N0} bytes)");
            sb.AppendLine($"- **Firmware Family:** `{Image.Family}` ({EngineName})");
            sb.AppendLine($"- **Wrapper:** `{Detection.Container.WrapperKind}` — {Detection.Container.Description}");
            sb.AppendLine($"- **Boot Guard:** `{Security.BootGuard.Profile}` — {Security.BootGuard.Summary}");
            if (IntelMe != null)
                sb.AppendLine($"- **Intel ME/CSME:** `v{IntelMe.VersionString}` ({IntelMe.SkuHint}, {IntelMe.Partitions.Count} `$FPT` partitions)");
            sb.AppendLine($"- **SHA-256 (Original):** `{HexUtil.ComputeSha256Hex(OriginalFileBytes)}`");
            sb.AppendLine($"- **Generated:** `{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}`");
            sb.AppendLine();

            sb.AppendLine($"## Queued Changes ({TotalPendingCount})");
            sb.AppendLine();

            if (Image.Setup != null && Image.Setup.PendingEdits.Count > 0)
            {
                sb.AppendLine("### Setup & Menu Edits");
                foreach (var e in Image.Setup.PendingEdits)
                    sb.AppendLine($"- `{e.TargetId}` **{e.PropertyName}**: `{e.OldValue}` → `{e.NewValue}` — {e.Description}");
                sb.AppendLine();
            }

            if (_queuedOps.Count > 0)
            {
                sb.AppendLine("### Binary / Module / Patch Operations");
                foreach (var op in _queuedOps)
                    sb.AppendLine($"- **[{op.Kind}]** {op.Description} (offset `0x{op.Offset:X}`, {op.NewBytes.Length:N0} bytes)");
                sb.AppendLine();
            }

            if (_committedChanges.Count > 0)
            {
                sb.AppendLine($"### Changes Committed in the Last Saved Image ({_committedChanges.Count})");
                foreach (var line in _committedChanges)
                    sb.AppendLine(line);
                sb.AppendLine();
            }

            if (TotalPendingCount == 0 && _committedChanges.Count == 0)
                sb.AppendLine("_No pending modifications._");

            return sb.ToString();
        }
    }

    public static IEnumerable<FirmwareNode> FlattenNodes(FirmwareNode? node)
    {
        if (node == null) yield break;
        yield return node;
        foreach (var c in node.Children)
            foreach (var sub in FlattenNodes(c))
                yield return sub;
    }

    public static int CountNodes(FirmwareNode? node)
    {
        if (node == null) return 0;
        int n = 1;
        foreach (var c in node.Children) n += CountNodes(c);
        return n;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.##} MB ({bytes:N0} B)";
        if (bytes >= 1024) return $"{bytes / 1024.0:0.##} KB ({bytes:N0} B)";
        return $"{bytes:N0} B";
    }
}
