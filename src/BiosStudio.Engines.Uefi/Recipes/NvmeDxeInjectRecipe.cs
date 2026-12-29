using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Injects a user-supplied `NvmExpressDxe.ffs` (or wraps raw `NvmExpressDxe.efi` under canonical GUID
/// `5BE3BDF4-53CF-46A3-A6A9-73C34A6E5EE3`) into DXE Firmware Volume free space with pre-checks.
/// <para>
/// Parameterized (G1 workaround — the recipe contract has no File parameter kind yet): the payload is
/// declared as the string parameter <c>NvmExpressDxeBytes</c> taking a file path, so
/// <c>recipes &lt;rom&gt; preview uefi.nvme-dxe-inject --param NvmExpressDxeBytes=&lt;path&gt;</c> advertises
/// the parameter and reports Ready when the driver is supplied; <c>ModuleIsRawPe32=true</c> wraps a raw
/// PE32 .efi image. The legacy byte[] property <see cref="NvmExpressDxeBytes"/> is still honoured when
/// the recipe is constructed directly (tests / App).
/// </para>
/// </summary>
public sealed class NvmeDxeInjectRecipe : IParameterizedModRecipe
{
    public const string BytesParamKey = "NvmExpressDxeBytes";
    public const string RawPe32ParamKey = "ModuleIsRawPe32";

    public byte[]? NvmExpressDxeBytes { get; set; }
    public bool ModuleIsRawPe32 { get; set; }

    public string Id => "uefi.nvme-dxe-inject";
    public string Name => "NVMe Boot Driver Injection (NvmExpressDxe)";
    public string Description =>
        "Checks whether native NVMe support is already present and injects a user-supplied NvmExpressDxe FFS/EFI driver (GUID 5BE3BDF4-53CF-46A3-A6A9-73C34A6E5EE3) into DXE FV free space. " +
        "Supply the driver with --param NvmExpressDxeBytes=<path to .ffs or .efi>; set ModuleIsRawPe32=true to wrap a raw PE32 .efi.";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } =
    [
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiInsydeH2O,
        FirmwareFamily.UefiPhoenixSct,
        FirmwareFamily.UefiGeneric,
    ];

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new(BytesParamKey, "Driver file (.ffs / .efi) path", NextModsHelpers.NoneValue, null,
            "Path to a complete NvmExpressDxe .ffs FFSv2 module (e.g. the AMI NVMe driver FFS) or, with ModuleIsRawPe32=true, a raw PE32 .efi image " +
            "(e.g. --param NvmExpressDxeBytes=C:\\drivers\\AmiNvme.ffs). '(none)' = no payload supplied yet."),
        new(RawPe32ParamKey, "Payload is raw PE32 (.efi)", "false", ["false", "true"],
            "false (default): payload must be a complete FFSv2 file; true: wrap a raw PE32 .efi image as a DRIVER FFS under the canonical NvmExpressDxe GUID."),
    ];

    public static bool HasExistingNvmeDriver(IFirmwareImage image)
    {
        bool Walk(FirmwareNode n)
        {
            if (n.FileGuid == UefiGuids.NvmExpressDxeGuid || n.FileGuid == UefiGuids.AmiNvmeDxeGuid)
                return true;
            if (!string.IsNullOrEmpty(n.Name) && n.Name.Contains("NvmExpress", StringComparison.OrdinalIgnoreCase))
                return true;
            foreach (var c in n.Children) if (Walk(c)) return true;
            return false;
        }
        return Walk(image.RootNode);
    }

    private bool TryResolvePayload(
        IReadOnlyDictionary<string, string>? parameters,
        out byte[]? bytes,
        out bool rawPe32,
        out string? error)
    {
        bool ok = NextModsHelpers.TryResolveBytesPayload(parameters, BytesParamKey, NvmExpressDxeBytes, out bytes, out error);
        rawPe32 = parameters != null
            ? RecipeSetupHelpers.GetBoolParam(parameters, RawPe32ParamKey, ModuleIsRawPe32)
            : ModuleIsRawPe32;
        return ok;
    }

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        bool alreadyPresent = HasExistingNvmeDriver(image);
        var targetFv = ReBarEnablerRecipe.FindBestDxeFv(image);
        bool resolved = TryResolvePayload(parameters, out byte[]? bytes, out bool rawPe32, out string? payloadErr);
        bool hasBytes = bytes is { Length: >= 24 };

        var preview = new ModRecipePreview
        {
            IsApplicable = !alreadyPresent && targetFv.HasValue && hasBytes && resolved,
            RiskLevel = SecuritySeverity.Warning,
            Summary = alreadyPresent
                ? "Image already contains an NVMe DXE driver (NvmExpressDxe / AMI Nvme)."
                : !resolved
                    ? $"Cannot use NvmExpressDxe payload: {payloadErr}"
                    : !hasBytes
                        ? "Ready to inject NvmExpressDxe — supply a driver (.ffs, or a raw .efi with ModuleIsRawPe32=true) via parameter NvmExpressDxeBytes=<path>."
                        : targetFv.HasValue
                            ? $"Will inject NvmExpressDxe ({bytes!.Length:N0} B{(rawPe32 ? ", raw PE32 wrapped as DRIVER FFS" : "")}) into DXE FV @0x{targetFv.Value.FvOff:X8} ({targetFv.Value.FreeBytes:N0} B free)."
                            : "No DXE Firmware Volume with free space found.",
        };

        if (targetFv.HasValue && hasBytes && !alreadyPresent)
        {
            preview.PlannedSteps.Add(rawPe32
                ? $"Wrap raw PE32 image as DRIVER FFS GUID {UefiGuids.NvmExpressDxeGuid} (NvmExpressDxe)."
                : $"Validate FFSv2 driver GUID {UefiGuids.NvmExpressDxeGuid} (NvmExpressDxe) and AMI NVMe 634E8DB5-C432-43BE-A653-9CA2922CC458 detection.");
            preview.PlannedSteps.Add($"Insert into FV @0x{targetFv.Value.FvOff:X8} (sec {(targetFv.Value.SecOff >= 0 ? $"0x{targetFv.Value.SecOff:X8}" : "raw")}).");
            if (bytes!.Length + 64 > targetFv.Value.FreeBytes)
                preview.Warnings.Add($"Driver size ({bytes.Length:N0} B) may exceed FV free space ({targetFv.Value.FreeBytes:N0} B).");
        }
        else if (!alreadyPresent && !hasBytes && resolved)
        {
            preview.PlannedSteps.Add("Supply --param NvmExpressDxeBytes=<path to NvmExpressDxe.ffs or .efi> (set ModuleIsRawPe32=true for a raw PE32 .efi).");
            preview.Warnings.Add("No driver payload supplied yet — the recipe needs a licence-clean NvmExpressDxe .ffs module (or raw PE32 .efi + ModuleIsRawPe32=true).");
        }
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (HasExistingNvmeDriver(image))
            return new ModRecipeResult { Success = false, Error = "Image already has an NVMe DXE driver." };
        if (!TryResolvePayload(parameters, out byte[]? bytes, out bool rawPe32, out string? payloadErr))
            return new ModRecipeResult { Success = false, Error = payloadErr ?? "NvmExpressDxeBytes could not be read." };
        if (bytes is not { Length: >= 24 })
            return new ModRecipeResult
            {
                Success = false,
                Error = "NvmExpressDxeBytes must be provided before building plan (--param NvmExpressDxeBytes=<path to .ffs or .efi>).",
            };

        var targetFv = ReBarEnablerRecipe.FindBestDxeFv(image);
        if (!targetFv.HasValue)
            return new ModRecipeResult { Success = false, Error = "No DXE Firmware Volume with free space found." };

        byte[] ffs;
        if (rawPe32)
        {
            ffs = DxeFfsInjector.BuildDxeFfsFromPe32(UefiGuids.NvmExpressDxeGuid, bytes, "NvmExpressDxe");
        }
        else
        {
            if (!DxeFfsInjector.TryValidateFfsFile(bytes, out string? ffsErr))
                return new ModRecipeResult
                {
                    Success = false,
                    Error = $"NvmExpressDxeBytes is not a valid complete FFSv2 file ({ffsErr}). Supply a .ffs module, or enable ModuleIsRawPe32 to wrap a raw PE32 .efi.",
                };
            ffs = bytes;
        }

        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.InsertNode,
            TargetSectionOffset = targetFv.Value.SecOff,
            Offset = targetFv.Value.FvOff,
            NewBytes = ffs,
            Description = $"Inject NvmExpressDxe ({ffs.Length:N0} B)",
            Sequence = 1,
        });

        return new ModRecipeResult
        {
            Success = true,
            Summary = $"Scheduled NvmExpressDxe ({ffs.Length:N0} B) injection into FV @0x{targetFv.Value.FvOff:X8}.",
            Plan = plan,
        };
    }
}
