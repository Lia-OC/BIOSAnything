using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// S10 <c>uefi.x79-me-altdisable</c> - Intel ME 8 disable for X79 through the descriptor soft strap
/// <c>MeAltDisable</c> = PCHSTRP10 bit 7 (research/older-platforms-amd-x79.md §4 S10, §2.4).
/// <para>
/// The HAP bit is ME >= 11 only; for ME 6-10 / TXE 1-2 me_cleaner's lever is MeAltDisable. On the X79 corpus
/// PCHSTRP10 sits at descriptor offset 0x128 and reads 0x00010044 (ASUS P9X79 / X79-DELUXE / RIVE / RIVF) or
/// 0x00810044 (MSI X79A-GD45) - setting bit 7 turns 0x44 into 0xC4, exactly the one-byte diff the
/// <c>me --set-hap on</c> verb produces. The strap location is NOT hard-coded here: it is taken from
/// <see cref="IntelFlashDescriptor.HapStrap"/> after that resolver has confirmed IFD v1 + PSL >= 11 (word 10, bit 7),
/// and the recipe additionally requires the ME region's <c>$FPT</c> header to be the ME 8 0x20 layout, so it can
/// never fire on an ME 11 / CSME image where the same offset is an unrelated strap.
/// </para>
/// <para>
/// The write is a 4-byte raw overwrite of the strap dword inside the 4 KiB descriptor. That region is a block-tier
/// protected zone in the write guard (a malformed descriptor is a no-POST brick with no checksum), so the CLI apply
/// path requires <c>--allow-protected-regions</c>; <c>me &lt;rom&gt; --set-hap on &lt;out&gt;</c> remains the equivalent
/// one-liner. The .CAP header is stripped by that verb, so the result must be re-wrapped for USB Flashback.
/// </para>
/// </summary>
public sealed class X79MeAltDisableRecipe : IParameterizedModRecipe
{
    public string Id => "uefi.x79-me-altdisable";
    public string Name => "Intel ME 8 (X79 / 6-7-series) Disable - MeAltDisable Soft Strap";
    public string Description =>
        "Disables the Intel ME 8 on X79 and 6-/7-series (Sandy/Ivy Bridge) boards (IFD v1 + ME $FPT v0x20) by setting the MeAltDisable soft strap - PCHSTRP10 bit 7, " +
        "descriptor offset 0x128 on the corpus (0x00010044 -> 0x000100C4, the same single byte 'me --set-hap on' writes). " +
        "MeAltDisable (not the ME 11+ HAP bit) is the ME 6-10 / TXE 1-2 lever. The strap offset comes from the flash " +
        "descriptor resolver (requires IFD v1 with PSL >= 11), the ME region must parse with a $FPT header version 0x20, " +
        "and a descriptor whose HAP strap resolves to anything but PCHSTRP10[7] is refused. State=Disabled (default) sets the " +
        "bit, State=Enabled clears it. The 4 KiB IFD header is a block-tier protected zone, so 'recipes apply' needs " +
        "--allow-protected-regions (or use 'me --set-hap'); the edit takes effect only when the SPI is reflashed (programmer / " +
        "HDA_SDO pinmod) and the .CAP wrapper must be re-applied for USB Flashback.";
    public ModRecipeCategory Category => ModRecipeCategory.Security;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("State", "ME state", "Disabled", ["Disabled", "Enabled"],
            "Disabled (default) sets MeAltDisable (PCHSTRP10[7] = 1) so the PCH holds the ME in disable; Enabled clears the bit again."),
    ];

    // ---------------------------------------------------------------- gate

    private sealed record MeGate(IntelFlashDescriptor Ifd, IntelMeInfo Me, IfdHapStrapInfo Strap);

    private static MeGate? Resolve(IFirmwareImage image)
    {
        if (!IntelFlashDescriptor.TryParse(image.RawBytes, out var ifd) || ifd == null) return null;
        if (ifd.Version != 1) return null;
        var strap = ifd.HapStrap;
        if (!strap.Resolved || strap.BitIndex != 7 || strap.WordIndex != 10 || strap.StrapOffset < 0) return null;
        if (!IntelMeParser.TryParse(image.RawBytes, ifd, out var me) || me == null) return null;
        if (me.HeaderVersion != 0x20) return null;
        if (strap.StrapOffset + 4 > image.RawBytes.Length) return null;
        return new MeGate(ifd, me, strap);
    }

    private static string? RejectReason(IFirmwareImage image, out MeGate? gate)
    {
        gate = null;
        if (!IntelFlashDescriptor.TryParse(image.RawBytes, out var ifd) || ifd == null)
            return "No Intel Flash Descriptor (IFD) in this image - MeAltDisable is an IFD PCH soft strap.";
        if (ifd.Version != 1)
            return $"Intel IFD v{ifd.Version}: MeAltDisable (PCHSTRP10[7]) is the ME 6-10 / TXE 1-2 lever on IFD v1; this descriptor is not v1.";
        var strap = ifd.HapStrap;
        if (!strap.Resolved)
            return $"HAP/MeAltDisable strap unresolved: {strap.Reason}.";
        if (strap.BitIndex != 7 || strap.WordIndex != 10 || strap.StrapOffset < 0)
            return $"Resolved strap is PCHSTRP{strap.WordIndex}[{strap.BitIndex}] ({strap.Generation}), not the IFD v1 MeAltDisable bit PCHSTRP10[7].";
        if (!IntelMeParser.TryParse(image.RawBytes, ifd, out var me) || me == null)
            return "Intel ME region did not parse (no usable $FPT partition table) - refusing to treat this as ME 8.";
        if (me.HeaderVersion != 0x20)
            return $"Intel ME $FPT header version is 0x{me.HeaderVersion:X2}, not the ME 8 0x20 layout - MeAltDisable does not apply.";
        if (strap.StrapOffset + 4 > image.RawBytes.Length)
            return $"MeAltDisable strap PCHSTRP10 @0x{strap.StrapOffset:X} lies outside the image.";
        gate = new MeGate(ifd, me, strap);
        return null;
    }

    private static bool WantDisabled(IReadOnlyDictionary<string, string>? parameters) =>
        !RecipeSetupHelpers.GetParam(parameters, "State", "Disabled").Equals("Enabled", StringComparison.OrdinalIgnoreCase);

    private static uint NextWord(IfdHapStrapInfo strap, uint current, bool disabled) =>
        disabled ? current | (1u << strap.BitIndex) : current & ~(1u << strap.BitIndex);

    // ---------------------------------------------------------------- preview / plan

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        string? reject = RejectReason(image, out var gate);
        if (reject != null || gate == null)
            return new ModRecipePreview { IsApplicable = false, Summary = reject ?? "No Intel ME 8 IFD v1 image." };

        var strap = gate.Strap;
        bool wantDisabled = WantDisabled(parameters);
        uint cur = strap.WordValue;
        uint next = NextWord(strap, cur, wantDisabled);
        bool curDisabled = strap.BitSet == true;
        int byteOff = strap.StrapOffset + strap.BitIndex / 8;

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found Intel ME 8 MeAltDisable strap (PCHSTRP10[7] @0x{strap.StrapOffset:X} = 0x{cur:X8}, " +
                      $"currently {(curDisabled ? "set (ME disabled)" : "clear (ME enabled)")}; State={(wantDisabled ? "Disabled" : "Enabled")}, " +
                      $"IFD v{gate.Ifd.Version}, $FPT v0x{gate.Me.HeaderVersion:X2} @0x{gate.Me.FptOffset:X}).",
        };

        if (next == cur)
        {
            preview.PlannedSteps.Add($"No change: MeAltDisable is already {(wantDisabled ? "set" : "clear")} (0x{cur:X8}) - the recipe would be a no-op.");
        }
        else
        {
            preview.PlannedSteps.Add($"Set MeAltDisable (PCHSTRP10[7]) = {(wantDisabled ? "True" : "False")}: 0x{cur:X8} -> 0x{next:X8} - 1 byte at 0x{byteOff:X} (bit {strap.BitIndex}).");
            preview.PlannedSteps.Add("Raw 4-byte descriptor overwrite (block-tier protected zone): the CLI apply path needs --allow-protected-regions; `me <rom> --set-hap on|off <out>` produces the same byte diff.");
        }

        preview.Warnings.Add("The 4 KiB Intel Flash Descriptor is a block-tier protected zone in the write guard (a malformed descriptor is a no-POST brick and has no checksum) - a descriptor edit only takes effect via an external SPI programmer or the HDA_SDO pinmod, never from the OS.");
        preview.Warnings.Add("MeAltDisable is the ME 6-10 / TXE 1-2 lever (me_cleaner), not the ME 11+ HAP bit: the ME firmware itself is untouched, AMT / ME features simply stop being brought up.");
        preview.Warnings.Add("`me --set-hap` writes a raw 8 MB image (the .CAP header is stripped) - re-wrap with `package ... --rewrap` for USB Flashback.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        string? reject = RejectReason(image, out var gate);
        if (reject != null || gate == null)
            return new ModRecipeResult { Success = false, Error = reject ?? "No Intel ME 8 IFD v1 image." };

        var strap = gate.Strap;
        bool wantDisabled = WantDisabled(parameters);
        uint cur = strap.WordValue;
        uint next = NextWord(strap, cur, wantDisabled);
        if (next == cur)
            return new ModRecipeResult
            {
                Success = false,
                Error = $"MeAltDisable (PCHSTRP10[7] @0x{strap.StrapOffset:X}) is already {(wantDisabled ? "set" : "clear")} (0x{cur:X8}) - nothing to change.",
            };

        byte[] prev = new byte[4];
        byte[] neu = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(prev, cur);
        BinaryPrimitives.WriteUInt32LittleEndian(neu, next);

        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            TargetSectionOffset = -1,
            Offset = strap.StrapOffset,
            PreviousBytes = prev,
            NewBytes = neu,
            Description = $"MeAltDisable PCHSTRP{strap.WordIndex}[{strap.BitIndex}] = {wantDisabled} @0x{strap.StrapOffset:X} (0x{cur:X8} -> 0x{next:X8})",
            Sequence = 1,
        });
        plan.Notes.Add("Descriptor soft strap edit: takes effect only when the SPI is reflashed (programmer / HDA_SDO pinmod).");
        plan.Notes.Add("The 4 KiB IFD header is a block-tier protected zone: `recipes apply` needs --allow-protected-regions.");

        return new ModRecipeResult
        {
            Success = true,
            Summary = $"Prepared MeAltDisable write: PCHSTRP10[{strap.BitIndex}] @0x{strap.StrapOffset:X} 0x{cur:X8} -> 0x{next:X8} (State={(wantDisabled ? "Disabled" : "Enabled")}; IFD v{gate.Ifd.Version}, $FPT v0x{gate.Me.HeaderVersion:X2}).",
            Plan = plan,
            Warnings =
            {
                "Descriptor edits live outside the Setup model: flash with an SPI programmer or the HDA_SDO pinmod, and re-wrap the .CAP container for USB Flashback.",
            },
        };
    }
}
