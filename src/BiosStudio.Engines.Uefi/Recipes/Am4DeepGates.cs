using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Platform and VarStore gates shared by the AM4-deep recipe wave
/// (research/am4-mods-deep-2026-12-27.md sec. 3.1-3.5).
/// <para>
/// The platform gate is the canonical AM4 decision already used by the AM4 wave
/// (<see cref="Am4Gates.IsAm4Platform"/> = AMD-and-not-AM5: rejects AM5/DDR5, Intel, AMD HEDT/workstation and EPYC
/// server images, then requires a positive AM4-era marker - an AM4-only question name, an AMD CBS/PBS/AOD VarStore
/// or an AodSetup/CBS/PBS FFS module). AM5 ships <c>ACS Enable</c>, <c>Curve Optimizer</c> and the AOD menu too, so
/// the AM5 veto is load-bearing for every recipe in this wave.
/// </para>
/// <para>
/// The VarStore helpers are the second half of the gate: the same question name exists in several VarStores
/// (AmdSetup CBS copies, AOD_SETUP copies, MSI's Setup copies), and a recipe must only write the copy the board
/// actually reads. Names are compared case-insensitively because the merged AMD HII model spells them
/// <c>AmdSetup</c>, <c>AOD_SETUP</c>, <c>AMD_PBS_SETUP</c> and <c>VARSTORE_OCMR_SETTINGS_NAME</c>.
/// </para>
/// </summary>
internal static class Am4DeepGates
{
    /// <summary>Reject text re-used from the canonical AM4 gate so every AM4 recipe reads the same.</summary>
    public const string RejectReason = Am4Gates.RejectReason;

    /// <summary>AM4 = AMD-and-not-AM5 (see <see cref="Am4Gates.IsAm4Platform"/> for the full veto list).</summary>
    public static bool IsAm4(IFirmwareImage image, UefiSetupModel setup) => Am4Gates.IsAm4Platform(image, setup);

    /// <summary>VarStore name of a question, or "" when the question has no backing VarStore (submenu refs).</summary>
    public static string StoreOf(SetupQuestion q) => q.VarRef?.VarStoreName ?? "";

    /// <summary>The AMI Setup variable (<c>Setup</c>, or <c>Setup2</c>/<c>AmiSetup</c> on some AMI builds).</summary>
    public static bool IsSetupStore(SetupQuestion q) => IsSetupStoreName(StoreOf(q));

    public static bool IsSetupStoreName(string name) =>
        name.Equals("Setup", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Setup2", StringComparison.OrdinalIgnoreCase)
        || name.Equals("AmiSetup", StringComparison.OrdinalIgnoreCase);

    /// <summary>AMD CBS / NBIO CBS variable (<c>AmdSetup</c>).</summary>
    public static bool IsAmdSetupStore(SetupQuestion q) =>
        StoreOf(q).StartsWith("AmdSetup", StringComparison.OrdinalIgnoreCase);

    /// <summary>AMD PBS variable (<c>AMD_PBS_SETUP</c>).</summary>
    public static bool IsPbsStore(SetupQuestion q) =>
        StoreOf(q).Equals("AMD_PBS_SETUP", StringComparison.OrdinalIgnoreCase);

    /// <summary>AMD Overclocking module variable (<c>AOD_SETUP</c>).</summary>
    public static bool IsAodStore(SetupQuestion q) =>
        StoreOf(q).Contains("AOD", StringComparison.OrdinalIgnoreCase);

    /// <summary>ASUS ROG overclocking variable (<c>VARSTORE_OCMR_SETTINGS_NAME</c>) - the page Ai Tweaker reads.</summary>
    public static bool IsOcmrStore(SetupQuestion q) =>
        StoreOf(q).Contains("OCMR", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the question is backed by a variable the board's own Setup menu reads for the AMD overclocking
    /// pages: ASUS OCMR or the AMI Setup variable (MSI B450/B550). The AOD_SETUP copies are only reachable when
    /// the Setup tree references the AOD formset (MSI), so recipes that *apply* a value must not key on them.
    /// </summary>
    public static bool IsSetupOrOcmrStore(SetupQuestion q) => IsOcmrStore(q) || IsSetupStore(q);
}
