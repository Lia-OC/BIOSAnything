using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Images;
using BiosStudio.Engines.Uefi.Microcode;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Engines.Uefi;

/// <summary>
/// Registration and factory entry point for the modern UEFI firmware engine
/// (AMI Aptio IV/V, InsydeH2O, Phoenix SCT, Generic EDK2).
/// </summary>
public static class UefiEngineBootstrap
{
    public static void Register(FirmwareEngineRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new UefiFirmwareEngine());
    }

    public static IReadOnlyList<IModRecipe> CreateRecipes() =>
    [
        new UnlockAllHiddenMenusRecipe(),
        new IfrTrueFlipRecipe(),
        new IntelMemTrainingUnhideRecipe(),
        new CfgLockUnlockRecipe(),
        new UndervoltProtectionUnlockRecipe(),
        new MmioResourceConfigRecipe(),
        new MobileGpu4070mFixRecipe(),
        new GigabyteBdrBypassRecipe(),
        new IgpuDvmtApertureRecipe(),
        new MemoryTrainingUnlockRecipe(),
        new AmdPboCoSocUnlockRecipe(),
        new PowerThermalLimitsUnlockRecipe(),
        new FlashLockPrepRecipe(),
        new CsmAndBootCleanupRecipe(),
        new ReBarEnablerRecipe(),
        new NvmeDxeInjectRecipe(),
        new PcieBifurcationAndAspmRecipe(),
        new SmmCpuidSpoofRecipe(),
        // Setup-option toggle pack (SetupToggleRecipeBase): virtualization, memory profile, power/OC knobs,
        // TPM, legacy USB, Hyper-Threading.
        new VirtualizationPassthroughRecipe(),
        new XmpDocpMemoryRecipe(),
        new SpeedShiftEppRecipe(),
        new CStateC1eOcStabilityRecipe(),
        new SpreadSpectrumDisableRecipe(),
        new TpmPttEnableRecipe(),
        new UsbLegacyBootRecipe(),
        new HyperThreadingCoresRecipe(),
        // Full-tier voltage & fan playbook (BIOS level)
        new DramVoltageUnlockRecipe(),
        new FanControlUnlockRecipe(),
        // Storage / security / boot-policy toggles
        new StorageAhciVmdOffRecipe(),
        new SecureBootDisableRecipe(),
        new AcPowerLossOnRecipe(),
        new FastBootDisableRecipe(),
        // Memory-training policy knobs (see research/memory-training-bios.md)
        new Am5McFastBootRecipe(),
        new IntelMrcFastBootRecipe(),
        new IntelMemTrainingAlgosRecipe(),
        new IntelTrainingPresetRecipe(),
        // AM4 vendor SoC-voltage routes (beyond the 1550 mV AMD Overclocking ceiling)
        new AsusAm4SocOverrideRecipe(),
        new MsiAm4SocOverrideRecipe(),
        new GbAm4SocVoltageRecipe(),
        new AsrockAm4SocFixedRecipe(),
        // Wave 9: C621/Whitley Optane DC PMEM, HEDT/Purley Memory OC, and AMD AGESA Memory Training OC
        new C621PmemEnableRecipe(),
        new HedtPurleyMemoryOcRecipe(),
        new AmdAgesaMemoryOcRecipe(),
        // Memory-OC recipe wave 1 (research/memory-oc-community-methods.md §4): DDR5 ODT/RTT/RON, SA GV,
        // XMP variant, Intel DDR5 training policy, AM5 training policy, X299/W790 Re-Size BAR unhide.
        new IntelOdtRttDdr5Recipe(),
        new IntelSaGvFixedRecipe(),
        new IntelXmpVariantRecipe(),
        new IntelDdr5TrainingPolicyRecipe(),
        new Am5TrainingPolicyRecipe(),
        new HedtReBarUnhideRecipe(),
        // Per-wave registries (new files only — keeps parallel work off this list).
        ..RecipeRegistryIntel300500.Recipes(),
        ..RecipeRegistryAm4.Recipes(),
        ..RecipeRegistryServer.Recipes(),
        ..RecipeRegistryLaptop.Recipes(),
        ..RecipeRegistryBacklog.Recipes(),
        ..RecipeRegistryOldIntel.Recipes(),
        ..RecipeRegistryOldAmd.Recipes(),
        ..RecipeRegistryOldAmd2.Recipes(),
        ..RecipeRegistryNextMods.Recipes(),
        ..RecipeRegistryAm4Deep.Recipes(),
        ..RecipeRegistryAm5Deep.Recipes(),
        ..RecipeRegistryTraining.Recipes(),
        ..RecipeRegistryFsp.Recipes(),
        ..RecipeRegistryWrx80.Recipes(),
        ..RecipeRegistryArrowLake.Recipes(),
        ..RecipeRegistryLga1155.Recipes(),
        ..RecipeRegistryMemOc.Recipes(),
        ..RecipeRegistryClevoZen3.Recipes(),
        ..RecipeRegistryZhMods.Recipes(),
        ..RecipeRegistryAsrockBclk.Recipes(),
        ..RecipeRegistrySpdWrite.Recipes(),
        ..RecipeRegistryLanOprom.Recipes(),
    ];

    public static IImageSlotEngine CreateImageSlotEngine(CodecRegistry? codecs = null) =>
        new UefiImageSlotEngine(codecs);

    public static IMicrocodeEngine CreateMicrocodeEngine(CodecRegistry? codecs = null) =>
        new UefiMicrocodeEngine(codecs);
}
