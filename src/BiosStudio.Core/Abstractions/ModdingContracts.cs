namespace BiosStudio.Core.Abstractions;

/// <summary>
/// Kind of low-level mutation scheduled in a <see cref="FirmwarePatchPlan"/>.
/// </summary>
public enum PatchOperationKind
{
    OverwriteBytes = 0,
    SpliceRegion = 1,
    ReplaceNode = 2,
    InsertNode = 3,
    DeleteNode = 4,
    ReplaceSectionContent = 5,
    UpdateSetupDefaults = 6,
    UpdateMicrocode = 7,
}

/// <summary>
/// Single atomic mutation operation inside a <see cref="FirmwarePatchPlan"/>.
/// </summary>
public sealed class PatchOperation
{
    public PatchOperationKind Kind { get; init; }
    public string Description { get; init; } = "";
    public int TargetSectionOffset { get; init; } = -1;
    public int Offset { get; init; }
    public byte[] PreviousBytes { get; init; } = Array.Empty<byte>();
    public byte[] NewBytes { get; init; } = Array.Empty<byte>();
    public string? TargetNodeId { get; init; }
    public int Sequence { get; init; }
    public object? EnginePayload { get; init; }
}

/// <summary>
/// Transactional batch of edits/splices/module operations submitted to <see cref="IFirmwareImage.Rebuild"/>.
/// </summary>
public sealed class FirmwarePatchPlan
{
    public bool AllowProtectedRangeOverride { get; set; }
    public bool RewrapOuterContainer { get; set; } = true;
    public List<PatchOperation> Operations { get; } = new();
    public List<string> Notes { get; } = new();

    public bool IsEmpty => Operations.Count == 0;
}

/// <summary>
/// Single check emitted during post-rebuild structural and checksum verification.
/// </summary>
public sealed class VerificationCheck
{
    public string Name { get; init; } = "";
    public bool Passed { get; init; }
    public string Detail { get; init; } = "";
}

/// <summary>
/// Aggregated post-rebuild verification verdict.
/// </summary>
public sealed class VerificationResult
{
    public bool Passed => Checks.All(c => c.Passed) && Errors.Count == 0;
    public List<VerificationCheck> Checks { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
}

/// <summary>
/// Result of rebuilding a firmware image, including output bytes, verification checks, and diagnostics.
/// </summary>
public sealed class BuildResult
{
    public bool Success { get; init; }
    public byte[] OutputBytes { get; init; } = Array.Empty<byte>();
    public bool SizePreserved { get; init; }
    public bool ZeroShiftGapMode { get; init; }
    /// <summary>True when the output bytes were re-wrapped into the original vendor container (e.g. .CAP).</summary>
    public bool OuterRewrapped { get; init; }
    public string Summary { get; init; } = "";
    public string? Error { get; init; }
    public VerificationResult Verification { get; init; } = new();
    public List<string> Warnings { get; } = new();
    public List<ProtectedRange> TouchedProtectedRanges { get; } = new();

    public static BuildResult Fail(string error, IEnumerable<string>? warnings = null)
    {
        var r = new BuildResult { Success = false, Error = error };
        if (warnings != null) r.Warnings.AddRange(warnings);
        return r;
    }
}

/// <summary>
/// Functional category for automated community BIOS modding recipes.
/// </summary>
public enum ModRecipeCategory
{
    Unlock = 0,
    Performance = 1,
    HardwareSupport = 2,
    LicensingAcpi = 3,
    Security = 4,
    LegacyPatch = 5,
    Custom = 6,
}

/// <summary>
/// Dry-run preview produced by an <see cref="IModRecipe"/> before mutating a firmware image.
/// </summary>
public sealed class ModRecipePreview
{
    public bool IsApplicable { get; init; }
    public string Summary { get; init; } = "";
    public SecuritySeverity RiskLevel { get; init; } = SecuritySeverity.Info;
    public List<string> PlannedSteps { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> RuntimeCommands { get; } = new();
}

/// <summary>
/// Result of applying an <see cref="IModRecipe"/> into a <see cref="FirmwarePatchPlan"/>.
/// </summary>
public sealed class ModRecipeResult
{
    public bool Success { get; init; }
    public string Summary { get; init; } = "";
    public string? Error { get; init; }
    public FirmwarePatchPlan Plan { get; init; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> RuntimeCommands { get; } = new();
}

/// <summary>
/// Automated, previewable modding recipe (e.g., CFG Lock unlock, OC Lock, ReBarDxe injection,
/// NvmExpressDxe injection, Insyde SetupUtility unlock, ThinkPad/HP Wi-Fi whitelist bypass, SLIC/MSDM).
/// </summary>
public interface IModRecipe
{
    string Id { get; }
    string Name { get; }
    string Description { get; }
    ModRecipeCategory Category { get; }
    IReadOnlyList<FirmwareFamily> SupportedFamilies { get; }

    ModRecipePreview Preview(IFirmwareImage image);
    ModRecipeResult BuildPlan(IFirmwareImage image);
}

/// <summary>
/// Declarative parameter metadata exposed by an <see cref="IParameterizedModRecipe"/> so UIs and CLIs
/// can render interactive controls (dropdowns or text inputs) and pass user overrides into preview/apply.
/// </summary>
public sealed record ModRecipeParameter(
    string Key,
    string Label,
    string DefaultValue,
    IReadOnlyList<string>? AllowedValues = null,
    string Description = "");

/// <summary>
/// Optional strictly-additive extension of <see cref="IModRecipe"/> for recipes that expose
/// user-configurable parameters (such as MMIO High Base/Granularity, DVMT size, or UV unlock mode).
/// </summary>
public interface IParameterizedModRecipe : IModRecipe
{
    IReadOnlyList<ModRecipeParameter> Parameters { get; }

    ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters);
    ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters);
}
