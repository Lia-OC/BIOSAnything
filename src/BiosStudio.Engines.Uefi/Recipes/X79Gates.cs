using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// ASUS Aptio IV (AM3+ / FM2+ / AM1 / X79) VarStore identities from research/older-platforms-amd-x79.md §1.2.
/// These predate the AM4/AM5 OCMR store (<see cref="BiosStudio.Engines.Uefi.Ffs.UefiGuids.OcmrSettingsVarGuid"/>,
/// A3A3B874...) by three generations and are the same GUIDs on every ASUS image from AM3+ through X79, only the
/// byte offsets move - so the recipes key on the GUID + question name, never on the qid or the offset.
/// </summary>
public static class Aptio4VarStores
{
    /// <summary>AMI "Setup" (chipset, SB, NB, CPU features) on every Aptio IV image.</summary>
    public static readonly Guid SetupVarGuid = new("EC87D643-EBA4-4BB5-A1E5-3F3E36B20DA9");

    /// <summary>ASUS <c>VARSTORE_OCMR_SETTINGS_NAME</c> (Ai/Extreme Tweaker values) on AM3+/FM2+/AM1/X79.</summary>
    public static readonly Guid OcmrSettingsVarGuid = new("C05FBA7D-7A92-49E0-BCEE-233B14DCA803");

    /// <summary>ASUS <c>VARSTORE_OCMR_TIMING_SETTINGS_NAME</c> - the 41-byte DRAM timing record array.</summary>
    public static readonly Guid OcmrTimingVarGuid = new("93C483A1-D3FA-4E92-B437-733B2A346E23");

    public const string SetupVarName = "Setup";
    public const string OcmrSettingsVarName = "VARSTORE_OCMR_SETTINGS_NAME";
    public const string OcmrTimingVarName = "VARSTORE_OCMR_TIMING_SETTINGS_NAME";

    /// <summary>Guid-backed membership (the GUID is authoritative; the name is only a fallback when it is absent).</summary>
    public static bool InStore(SetupQuestion q, Guid guid, string name)
    {
        var vr = q.VarRef;
        if (vr == null || vr.IsLegacyCmos) return false;
        if (vr.VarStoreGuid is Guid g) return g == guid;
        return !string.IsNullOrEmpty(vr.VarStoreName) && vr.VarStoreName.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    public static bool InTimingStore(SetupQuestion q) => InStore(q, OcmrTimingVarGuid, OcmrTimingVarName);
    public static bool InOcmrStore(SetupQuestion q) => InStore(q, OcmrSettingsVarGuid, OcmrSettingsVarName);
    public static bool InSetupStore(SetupQuestion q) => InStore(q, SetupVarGuid, SetupVarName);
}

/// <summary>
/// Applicability gates for the X79 (Sandy Bridge-E / Ivy Bridge-E, LGA2011) recipe trio
/// S7 <c>x79-bclk-strap</c>, S8 <c>x79-ratio-limits</c> and S9 <c>x79-iio-bifurcation</c>
/// (research/older-platforms-amd-x79.md §4).
/// <para>
/// The X79 signature is structural, not microcode-based: the Aptio IV <c>Setup</c> model carries the IIO controls
/// <c>IOU1 - PCIe Port</c> / <c>IOU2 - PCIe Port</c> (X299 spells the same idea <c>IOU1 (IIO PCIe Br2)</c> inside
/// SocketIioConfig, and AM4/AM5/Z890 have no IOU item at all), and the ASUS OC MR store carries
/// <c>CPU Strap</c> at OCMR+0x2C. The 100-500-series consumer gate used by <c>uefi.intel-core-ratio-limits</c>
/// excludes X79 by construction (0x206Dx/0x306Ex microcode), which is why S8 exists.
/// </para>
/// </summary>
internal static class X79Gates
{
    public static bool HasQuestion(UefiSetupModel setup, string name) =>
        setup.AllQuestions.Any(q => (q.Name ?? "").Trim().Equals(name, StringComparison.OrdinalIgnoreCase));

    public const string RejectNoCpuStrap =
        "No 'CPU Strap' control found - not an X79 (Sandy/Ivy Bridge-E) Setup (the ASUS OC MR strap selector at OCMR+0x2C is absent).";

    public const string RejectNoRatioLimits =
        "No '1-Core Ratio Limit' control found - not an X79 (Sandy/Ivy Bridge-E) Setup.";

    public const string RejectNoIoU1 =
        "No 'IOU1 - PCIe Port' control found - not an X79 (LGA2011) IIO Setup.";

    public const string RejectNoIoU2 =
        "No 'IOU2 - PCIe Port' control found - not an X79 (LGA2011) IIO Setup.";

    /// <summary>S7 gate: <c>CPU Strap</c> present AND <c>IOU2 - PCIe Port</c> present.</summary>
    public static string? RejectBclkStrap(UefiSetupModel setup)
    {
        if (!HasQuestion(setup, "CPU Strap")) return RejectNoCpuStrap;
        if (!HasQuestion(setup, "IOU2 - PCIe Port")) return RejectNoIoU2;
        return null;
    }

    /// <summary>S8 gate: <c>1-Core Ratio Limit</c> present AND <c>IOU2 - PCIe Port</c> present.</summary>
    public static string? RejectRatioLimits(UefiSetupModel setup)
    {
        if (!HasQuestion(setup, "1-Core Ratio Limit")) return RejectNoRatioLimits;
        if (!HasQuestion(setup, "IOU2 - PCIe Port")) return RejectNoIoU2;
        return null;
    }

    /// <summary>S9 gate: <c>IOU1 - PCIe Port</c> AND <c>IOU2 - PCIe Port</c> present.</summary>
    public static string? RejectIioBifurcation(UefiSetupModel setup)
    {
        if (!HasQuestion(setup, "IOU1 - PCIe Port")) return RejectNoIoU1;
        if (!HasQuestion(setup, "IOU2 - PCIe Port")) return RejectNoIoU2;
        return null;
    }
}
