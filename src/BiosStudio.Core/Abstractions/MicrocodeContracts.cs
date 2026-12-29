namespace BiosStudio.Core.Abstractions;

/// <summary>
/// CPU vendor architecture for microcode containers.
/// </summary>
public enum CpuArch
{
    Unknown = 0,
    Intel = 1,
    Amd = 2,
}

/// <summary>
/// A single discovered CPU microcode update container (Intel classic/EXT or AMD MPB).
/// </summary>
public sealed class MicrocodeEntry
{
    public CpuArch Arch { get; init; }
    public uint PrimaryCpuId { get; init; }
    public uint[] CoveredCpuIds { get; init; } = Array.Empty<uint>();
    public uint Revision { get; init; }
    public uint PlatformFlags { get; init; }
    public string DateDisplay { get; init; } = "";
    public long SortDateOrdinal { get; init; }
    public string Format { get; init; } = "";
    public int RomOffset { get; init; }
    public int BlobOffset { get; init; } = -1;
    public int ContainerSectionOffset { get; init; } = -1;
    public int TotalSize { get; init; }
    public string LocationDescription { get; init; } = "";
    public byte[] RawBytes { get; init; } = Array.Empty<byte>();
    public object? EngineTag { get; set; }
}

/// <summary>
/// Outcome of comparing a target microcode slot against candidate donor microcode containers.
/// </summary>
public enum MicrocodeMatchDecision
{
    Swap = 0,
    AlreadyCurrent = 1,
    TargetNewerKept = 2,
    Uncovered = 3,
    InjectCandidate = 4,
    Delete = 5,
}

/// <summary>
/// Single planned microcode operation (swap, keep, inject, or delete).
/// </summary>
public sealed class MicrocodeAction
{
    public MicrocodeMatchDecision Decision { get; init; }
    public MicrocodeEntry? Target { get; init; }
    public MicrocodeEntry? Replacement { get; init; }
    public string Reason { get; init; } = "";
}

/// <summary>
/// Result of planning microcode updates between a target image and a donor image or update bank.
/// </summary>
public sealed class MicrocodePlan
{
    public bool EraCompatible { get; init; }
    public bool ForceOverride { get; init; }
    public string EraVerdict { get; init; } = "";
    public List<string> SharedCpuFamilies { get; } = new();
    public List<MicrocodeAction> Actions { get; } = new();
    public List<string> ReportLines { get; } = new();
    public List<string> Warnings { get; } = new();
    public object? EnginePayload { get; init; }

    public int SwapCount => Actions.Count(a => a.Decision == MicrocodeMatchDecision.Swap);
    public bool IsNoOp => SwapCount == 0 && !Actions.Any(a => a.Decision == MicrocodeMatchDecision.Delete);
}

/// <summary>
/// Universal microcode scan/plan/apply engine (Intel classic + EXT + FIT sync, AMD MPB + $BHD sync, Legacy banks).
/// </summary>
public interface IMicrocodeEngine
{
    CpuArch SupportedArch { get; }
    IReadOnlyList<MicrocodeEntry> Scan(IFirmwareImage image);
    MicrocodePlan PlanSwap(IFirmwareImage target, IReadOnlyList<MicrocodeEntry> donorEntries, bool forceEraMismatch = false);
    BuildResult ApplyPlan(IFirmwareImage target, MicrocodePlan plan);
}
