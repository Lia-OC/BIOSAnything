using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Microcode;

/// <summary>
/// Unified UEFI <see cref="IMicrocodeEngine"/> dispatching seamlessly across both Intel (classic/loose/EXT + FIT sync)
/// and AMD ($BHD Type 0x66 / DMA containers + Fletcher-32 sync) microcode engines.
/// </summary>
public sealed class UefiMicrocodeEngine : IMicrocodeEngine
{
    public IntelMicrocodeEngine Intel { get; }
    public AmdMicrocodeEngine Amd { get; }

    public CpuArch SupportedArch => CpuArch.Unknown; // Multi-arch router

    public UefiMicrocodeEngine(CodecRegistry? codecs = null)
    {
        Intel = new IntelMicrocodeEngine(codecs);
        Amd = new AmdMicrocodeEngine();
    }

    public IReadOnlyList<MicrocodeEntry> Scan(IFirmwareImage image)
    {
        var all = new List<MicrocodeEntry>();
        all.AddRange(Intel.Scan(image));
        all.AddRange(Amd.Scan(image));
        all.Sort((a, b) => a.RomOffset.CompareTo(b.RomOffset));
        return all;
    }

    public MicrocodePlan PlanSwap(IFirmwareImage target, IReadOnlyList<MicrocodeEntry> donorEntries, bool forceEraMismatch = false)
    {
        var intelEntries = Intel.Scan(target);
        if (intelEntries.Count > 0 && donorEntries.Any(d => d.Arch == CpuArch.Intel))
            return Intel.PlanSwap(target, donorEntries, forceEraMismatch);

        var amdEntries = Amd.Scan(target);
        if (amdEntries.Count > 0 && donorEntries.Any(d => d.Arch == CpuArch.Amd))
            return Amd.PlanSwap(target, donorEntries, forceEraMismatch);

        // Fallback to Intel planner for informative error reporting
        return intelEntries.Count >= amdEntries.Count
            ? Intel.PlanSwap(target, donorEntries, forceEraMismatch)
            : Amd.PlanSwap(target, donorEntries, forceEraMismatch);
    }

    public BuildResult ApplyPlan(IFirmwareImage target, MicrocodePlan plan)
    {
        bool isAmd = plan.Actions.Any(a => a.Target?.Arch == CpuArch.Amd || a.Replacement?.Arch == CpuArch.Amd);
        return isAmd ? Amd.ApplyPlan(target, plan) : Intel.ApplyPlan(target, plan);
    }
}
