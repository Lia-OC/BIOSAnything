using System.Text;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Applicability gates for the older-platform AMD / X79 recipe wave (research/older-platforms-amd-x79.md §4 S1-S4).
/// <para>
/// The corpus (AM3+ 990FX/970, FM2+, AM1, X79) is UEFI AMI Aptio IV with the <c>899407D7</c> Setup FFS and the
/// classic Aptio IV Setup varstore <c>ec87d643-eba4-4bb5-a1e5-3f3e36b20da9</c>. The same FFS GUID, the same
/// <c>ec87d643</c> Setup varstore and the same <c>"Setup"</c> varstore name are ALSO present on AM4/AM5 ASUS and
/// modern Intel (X299/Z890) HII modules, so none of those three is a platform proof on its own: the gate adds a
/// positive old-generation marker (AGESA OrochiPI / CarrizoFM2r2PI / KabiniPI ASCII strings, the SR5690ASetup
/// 990FX varstore, UMA-in-Setup for FM2+/AM1, or the old-style <c>IOU2 - PCIe Port</c> name for X79) and rejects
/// AMD CBS/PBS/AOD-era, modern-Intel and AMITSE-era SystemAccess-gated images.
/// </para>
/// <para>
/// Key rule from §4: the gate must never require something that is false on these ROMs (e.g. a varstore GUID of
/// 899407D7 - that is the FFS GUID here, the varstore is ec87d643) and every gate predicate is a positive signal
/// observed on the real images, not an absence test that only modern boards fail.
/// </para>
/// </summary>
internal static class OldAmdGates
{
    /// <summary>Aptio IV "Setup" varstore (all 14 UEFI ROMs in the corpus).</summary>
    public static readonly Guid SetupVarGuid = new("ec87d643-eba4-4bb5-a1e5-3f3e36b20da9");

    /// <summary>ASUS "VARSTORE_OCMR_SETTINGS_NAME" on AM3+/FM2+/AM1/X79 (a different GUID from the AM5-era store).</summary>
    public static readonly Guid OcmrVarGuid = new("c05fba7d-7a92-49e0-bcee-233b14dca803");

    /// <summary>ASUS "VARSTORE_OCMR_TIMING_SETTINGS_NAME" (41-byte timing records; S6 territory).</summary>
    public static readonly Guid TimingVarGuid = new("93c483a1-d3fa-4e92-b437-733b2a346e23");

    /// <summary>"SR5690ASetup" - the AMD 990FX northbridge varstore (AM3+ ASUS + MSI 990FXA-GD80 only).</summary>
    public static readonly Guid Sr5690VarGuid = new("7e7092f3-0103-4948-a14c-9c2526ce773b");

    /// <summary>MSI flash/update varstore; also the EPYC/Supermicro/AM5 visibility-gate store (gate = unnamed Numeric @ +0).</summary>
    public static readonly Guid SystemAccessVarGuid = new("e770bb69-bcb4-4d04-9e97-23ff9456feac");

    public const string SetupVarName = "Setup";
    public const string OcmrVarName = "VARSTORE_OCMR_SETTINGS_NAME";
    public const string Sr5690VarName = "SR5690ASetup";

    public const string Am3RejectReason =
        "Not an AM3+ (990FX/970) AMI Aptio IV image: needs the 899407D7 Setup FFS plus an AGESA OrochiPI marker or the SR5690ASetup varstore.";

    public const string Fm2Am1RejectReason =
        "Not an FM2+/AM1 (Kabini / Carrizo FM2r2) AMI Aptio IV image: needs a positive AMD identity (AGESA string, SR5690ASetup varstore or AMD-only question names), the ec87d643 Setup varstore with UMA Frame Buffer Size (or the MSI 'Integrated Graphics Share Memory' spelling on an AMD image), no NB HT Voltage, no AMD CBS/PBS/AOD-era varstore and no Intel Sandy/Ivy microcode.";

    public const string Aptio4RejectReason =
        "Not an old-generation AMI Aptio IV image (needs the 899407D7 Setup FFS + ec87d643 Setup varstore + an old marker: AGESA OrochiPI/CarrizoFM2r2PI/KabiniPI, SR5690ASetup, old-style IOU2 - PCIe Port or UMA-in-Setup on an AMD image; AMD CBS/PBS/AOD-era, modern Intel, Intel Sandy/Ivy microcode and SystemAccess-gated images are refused).";

    private static readonly byte[] AgesaOrochi = Encoding.ASCII.GetBytes("OrochiPI");
    private static readonly byte[] AgesaCarrizoFm2r2 = Encoding.ASCII.GetBytes("CarrizoFM2r2PI");
    private static readonly byte[] AgesaKabini = Encoding.ASCII.GetBytes("KabiniPI");

    /// <summary>
    /// AMD-only question names found on the old FM2+/AM1 (and AM3+) boards: <c>UMA Frame Buffer Size</c> (AMD's
    /// wording — Intel boards call the iGPU aperture <c>Integrated Graphics Share Memory</c> / <c>DVMT Pre-Allocated</c>),
    /// <c>APU Frequency</c>, <c>GPU Boost</c>, <c>VDDNB Voltage</c> and <c>AMD Turbo CORE</c>. <c>Integrated Graphics
    /// Share Memory</c> is deliberately NOT in this list: the MSI H61 (E7751) Intel board carries it too.
    /// </summary>
    private static readonly Regex AmdOldQuestionMarker = new(
        @"(\bUMA\s+Frame\s+Buffer\s+Size\b|\bAPU\s+Frequency\b|\bGPU\s+Boost\b|\bVDDNB\s+Voltage\b|\bAMD\s+Turbo\s+CORE\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Positive AMD identity for the old Aptio IV wave: AMD EFS/PSP or CBS/AOD/PBS stores, an old AGESA identity
    /// string (OrochiPI / CarrizoFM2r2PI / KabiniPI), the AMD 990FX <c>SR5690ASetup</c> varstore, or AMD-only
    /// question names (<see cref="AmdOldQuestionMarker"/>). Without this an Intel board that happens to spell its
    /// iGPU DVMT prompt <c>Integrated Graphics Share Memory</c> (MSI H61 E7751) passed the FM2+/AM1 gate.
    /// </summary>
    public static bool HasAmdIdentity(IFirmwareImage image, UefiSetupModel setup) =>
        RecipeSetupHelpers.IsAmdPlatform(image, setup)
        || HasOldAgesaMarker(image.RawBytes)
        || HasVarStore(setup, Sr5690VarGuid, Sr5690VarName)
        || setup.AllQuestions.Any(q => AmdOldQuestionMarker.IsMatch(q.Name));

    /// <summary>Varstore names that only exist in the AMD CBS/PBS/AOD (Zen, AM4/AM5/EPYC) generation.</summary>
    private static readonly Regex CbsEraVarName = new(
        @"(AmdSetup|CbsSetup|AodSetup|AOD_SETUP|AmdPbs|PbsSetup|AMD_PBS_SETUP|AodDxe)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Varstore names of the modern Intel (X299/Z690/Z890) HII reference-code kits.</summary>
    private static readonly HashSet<string> ModernIntelVarNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SocketIioConfig", "PchSetup", "CpuSetup", "SaSetup", "PCI_COMMON", "FakeVar",
    };

    private static bool Contains(byte[] raw, byte[] needle) => raw.AsSpan().IndexOf(needle) >= 0;

    /// <summary>Plain-ASCII AGESA identity strings of the 2011-2014 AMD AGESA generations (research §1.3 [VER]).</summary>
    public static bool HasOldAgesaMarker(byte[] raw) =>
        Contains(raw, AgesaOrochi) || Contains(raw, AgesaCarrizoFm2r2) || Contains(raw, AgesaKabini);

    public static bool HasOrochiMarker(byte[] raw) => Contains(raw, AgesaOrochi);

    public static bool HasVarStore(UefiSetupModel setup, Guid guid, string? nameFallback = null) =>
        setup.Browser.VarStores.Any(v =>
            v.Guid == guid
            || (v.Guid == null && nameFallback != null && v.Name.Equals(nameFallback, StringComparison.OrdinalIgnoreCase)));

    /// <summary>True when the classic Aptio IV Setup varstore (ec87d643, named "Setup") is present in the Setup model.</summary>
    public static bool HasSetupVarStore(UefiSetupModel setup) =>
        setup.Browser.VarStores.Any(v =>
            v.Name.Equals(SetupVarName, StringComparison.OrdinalIgnoreCase)
            && (v.Guid == SetupVarGuid || v.Guid == null));

    public static bool HasOcmrVarStore(UefiSetupModel setup) =>
        setup.Browser.VarStores.Any(v =>
            v.Guid == OcmrVarGuid
            || (v.Guid == null && v.Name.Equals(OcmrVarName, StringComparison.OrdinalIgnoreCase)));

    /// <summary>ASUS/AVIDIA (AM4/AM5/EPYC) AMD CBS / PBS / AOD varstores or the "AMD CBS" form - the generation after this one.</summary>
    public static bool IsAmdCbsEra(UefiSetupModel setup)
    {
        foreach (var v in setup.Browser.VarStores)
        {
            if (v.Guid is Guid g && (g == UefiGuids.AmdCbsVarGuid || g == UefiGuids.AmdAodSetupVarGuid || g == UefiGuids.AmdPbsVarGuid))
                return true;
            if (CbsEraVarName.IsMatch(v.Name ?? ""))
                return true;
        }
        return setup.Forms.Any(f => f.Title.Contains("AMD CBS", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Modern Intel HII varstores (X299 SocketIioConfig / Z690-Z890 PchSetup-CpuSetup-SaSetup).</summary>
    public static bool HasModernIntelSignature(UefiSetupModel setup) =>
        setup.Browser.VarStores.Any(v =>
            v.Guid == UefiGuids.SocketIioConfigGuid
            || ModernIntelVarNames.Contains(v.Name ?? ""));

    /// <summary>
    /// The EPYC/Supermicro/ASUS-AM5 SystemAccess visibility gate: an <b>unnamed Numeric</b> at SystemAccess+0x0000
    /// (AmdSystemAccessUnlockRecipe). The old MSI/ASUS boards also carry a SystemAccess varstore, but theirs only
    /// holds named M-Flash checkboxes/submenu refs and unnamed <b>CheckBoxes</b> at +0 - never this gate.
    /// </summary>
    public static bool HasSystemAccessVisibilityGate(UefiSetupModel setup)
    {
        bool hasStore = setup.Browser.VarStores.Any(v =>
            v.Guid == SystemAccessVarGuid || v.Name.Equals("SystemAccess", StringComparison.OrdinalIgnoreCase));
        if (!hasStore) return false;
        return setup.AllQuestions.Any(q =>
            q.Kind == SetupQuestionKind.Numeric
            && string.IsNullOrWhiteSpace(q.Name)
            && q.VarRef != null
            && q.VarRef.ByteOffset == 0
            && (q.VarRef.VarStoreGuid == SystemAccessVarGuid
                || q.VarRef.VarStoreName.Equals("SystemAccess", StringComparison.OrdinalIgnoreCase)));
    }

    public static bool HasQuestionNamed(UefiSetupModel setup, string name) =>
        setup.AllQuestions.Any(q => q.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Old FM2+/AM1 UMA selector in the ec87d643 Setup store: ASUS <c>UMA Frame Buffer Size</c> (AMD-only wording)
    /// or MSI <c>Integrated Graphics Share Memory</c> — the latter is only accepted when the image carries a
    /// positive AMD identity (<see cref="HasAmdIdentity"/>), because Intel boards use the same prompt for iGPU DVMT.
    /// </summary>
    public static bool HasFm2Am1UmaInSetup(IFirmwareImage image, UefiSetupModel setup)
    {
        if (setup.AllQuestions.Any(q =>
                q.Kind == SetupQuestionKind.OneOf
                && OldAmdHelpers.IsOldSetupStore(q)
                && q.Name.Trim().Equals("UMA Frame Buffer Size", StringComparison.OrdinalIgnoreCase)))
            return true;
        return HasAmdIdentity(image, setup) && setup.AllQuestions.Any(q =>
            q.Kind == SetupQuestionKind.OneOf
            && OldAmdHelpers.IsOldSetupStore(q)
            && q.Name.Trim().Equals("Integrated Graphics Share Memory", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>X79 / Sandy-Ivy Bridge-E IIO naming: "IOU2 - PCIe Port" (X299 uses "IOU2 (IIO PCIe Br3)" instead).</summary>
    public static bool HasOldX79Signature(UefiSetupModel setup) =>
        setup.AllQuestions.Any(q => q.Name.Trim().Equals("IOU2 - PCIe Port", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// S1 gate: UefiAmiAptio + 899407D7 Setup FFS + ec87d643 "Setup" varstore + a positive old-generation marker
    /// (old AGESA string, SR5690ASetup, old-style IOU2 - PCIe Port, or UMA-in-Setup on an image with a positive AMD
    /// identity), excluding AMD CBS/PBS/AOD-era AM4/AM5, modern Intel HII kits, Intel Sandy/Ivy desktop microcode
    /// (LGA1155 H61/Z77) and the EPYC/Supermicro SystemAccess gate.
    /// </summary>
    public static bool IsOldAptio4Generation(IFirmwareImage image, UefiSetupModel setup)
    {
        if (image.Family != FirmwareFamily.UefiAmiAptio) return false;
        if (image is not UefiFirmwareImage uefi) return false;
        if (!RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.AmiSetupFfsGuid)) return false;
        if (!HasSetupVarStore(setup)) return false;
        if (IsAmdCbsEra(setup) || RecipeSetupHelpers.IsAm5Platform(image, setup)) return false;
        if (HasModernIntelSignature(setup)) return false;
        if (HasSystemAccessVisibilityGate(setup)) return false;
        if (Lga1155Gates.HasSandyIvyMicrocode(image)) return false;
        return HasOldAgesaMarker(image.RawBytes)
            || HasVarStore(setup, Sr5690VarGuid, Sr5690VarName)
            || HasOldX79Signature(setup)
            || (HasAmdIdentity(image, setup) && HasFm2Am1UmaInSetup(image, setup));
    }

    /// <summary>S2/S3 gate: AM3+ 990FX/970 with the OrochiPI AGESA or the SR5690ASetup northbridge varstore.</summary>
    public static bool IsAm3Orochi(IFirmwareImage image, UefiSetupModel setup)
    {
        if (image.Family != FirmwareFamily.UefiAmiAptio) return false;
        if (image is UefiFirmwareImage uefi && !RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.AmiSetupFfsGuid)) return false;
        if (IsAmdCbsEra(setup) || RecipeSetupHelpers.IsAm5Platform(image, setup)) return false;
        return HasOrochiMarker(image.RawBytes) || HasVarStore(setup, Sr5690VarGuid, Sr5690VarName);
    }

    /// <summary>
    /// S4 gate: FM2+/AM1 — positive AMD identity (<see cref="HasAmdIdentity"/>), ec87d643 Setup varstore carrying the
    /// UMA selector, no NB HT Voltage (AM3+ has HT), no Intel Sandy/Ivy desktop microcode / Intel-only question names,
    /// no CBS-era/modern varstores.
    /// </summary>
    public static bool IsFm2Am1(IFirmwareImage image, UefiSetupModel setup)
    {
        if (image.Family != FirmwareFamily.UefiAmiAptio) return false;
        if (image is UefiFirmwareImage uefi && !RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.AmiSetupFfsGuid)) return false;
        if (!HasSetupVarStore(setup)) return false;
        if (IsAmdCbsEra(setup) || RecipeSetupHelpers.IsAm5Platform(image, setup)) return false;
        if (HasModernIntelSignature(setup)) return false;
        if (Lga1155Gates.HasSandyIvyMicrocode(image)) return false;
        if (!HasAmdIdentity(image, setup)) return false;
        if (setup.AllQuestions.Any(q => Am4Gates.IntelMarker.IsMatch(q.Name))) return false;
        if (HasQuestionNamed(setup, "NB HT Voltage")) return false;
        return HasFm2Am1UmaInSetup(image, setup);
    }
}
