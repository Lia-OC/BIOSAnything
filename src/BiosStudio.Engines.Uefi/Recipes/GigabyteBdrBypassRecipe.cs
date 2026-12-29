using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Dedicated Gigabyte <c>$BDR</c> ("Invalid BIOS Image") volume integrity bypass recipe:
/// strictly applicable ONLY when FFS <c>56E14F88-234B-4C34-B204-299670447247</c> (<c>$BDR</c>) exists
/// in the ROM AND byte <c>+0x63 == 0x01</c>, patching <c>0x01 -&gt; 0x02</c> in place.
/// </summary>
public sealed class GigabyteBdrBypassRecipe : IModRecipe
{
    public const int BdrFlagOffset = 0x63;

    public string Id => "uefi.gigabyte-bdr-bypass";
    public string Name => "Gigabyte $BDR 'Invalid BIOS Image' Flash Bypass";
    public string Description =>
        "Disables Gigabyte BiosDataRecord ($BDR FFS 56E14F88-234B-4C34-B204-299670447247) volume verification byte at +0x63 (0x01 -> 0x02) so Q-Flash / @BIOS accepts modded images.";
    public ModRecipeCategory Category => ModRecipeCategory.Unlock;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } =
    [
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiGeneric,
    ];

    public sealed class BdrLocation
    {
        public int OuterSectionOffset { get; init; } = -1;
        public int FlagOffsetInBuffer { get; init; }
        public byte CurrentValue { get; init; }
        public FfFile OwnerFile { get; init; } = null!;
        public byte[] HostBuffer { get; init; } = Array.Empty<byte>();
        public string Location { get; init; } = "";
    }

    public static List<BdrLocation> FindBdrInstances(IFirmwareImage image)
    {
        var found = new List<BdrLocation>();
        if (image is not UefiFirmwareImage uefi) return found;
        var walker = uefi.Walker;

        void InspectFile(byte[] buf, FfFile f, int outerSecOff)
        {
            if (f.ParsedGuid != UefiGuids.GigabyteBdrFfsGuid) return;

            // Check RAW section (0x19) first, then RAW FFS file body (FileType 0x01)
            foreach (var s in f.Sections)
            {
                if (s.Type != 0x19) continue;
                int bodyOff = s.Off + s.HdrSize;
                int bodyLen = (int)s.Size - s.HdrSize;
                if (bodyOff >= 0 && bodyLen > BdrFlagOffset && bodyOff + bodyLen <= buf.Length)
                {
                    found.Add(new BdrLocation
                    {
                        OuterSectionOffset = outerSecOff,
                        FlagOffsetInBuffer = bodyOff + BdrFlagOffset,
                        CurrentValue = buf[bodyOff + BdrFlagOffset],
                        OwnerFile = f,
                        HostBuffer = buf,
                        Location = outerSecOff >= 0
                            ? $"sec 0x{outerSecOff:X8} -> FFS 0x{f.Off:X} -> RAW sec +0x63"
                            : $"FFS 0x{f.Off:X8} -> RAW sec +0x63",
                    });
                    return;
                }
            }

            if (f.FileType == 0x01)
            {
                int bodyOff = f.Off + f.HdrSize;
                int bodyLen = (int)f.Size - f.HdrSize;
                if (bodyOff >= 0 && bodyLen > BdrFlagOffset && bodyOff + bodyLen <= buf.Length)
                {
                    found.Add(new BdrLocation
                    {
                        OuterSectionOffset = outerSecOff,
                        FlagOffsetInBuffer = bodyOff + BdrFlagOffset,
                        CurrentValue = buf[bodyOff + BdrFlagOffset],
                        OwnerFile = f,
                        HostBuffer = buf,
                        Location = outerSecOff >= 0
                            ? $"sec 0x{outerSecOff:X8} -> RAW FFS 0x{f.Off:X} +0x63"
                            : $"RAW FFS 0x{f.Off:X8} +0x63",
                    });
                }
            }
        }

        foreach (var v in walker.Vols)
        {
            foreach (var f in v.Files)
            {
                InspectFile(uefi.RawBytes, f, -1);
                foreach (var s in f.Sections)
                {
                    if (s.Type is not (0x01 or 0x02) || s.Codec == null) continue;
                    var (ivol, _) = walker.GetOrWalkInnerFv(s);
                    if (ivol == null || s.Decoded == null) continue;
                    foreach (var inf in ivol.Files)
                        InspectFile(s.Decoded, inf, s.Off);
                }
            }
        }
        return found;
    }

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family) || image is not UefiFirmwareImage)
            return new ModRecipePreview { IsApplicable = false, Summary = $"Not applicable to {image.Family} firmware." };

        var instances = FindBdrInstances(image);
        if (instances.Count == 0)
        {
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = $"Gigabyte $BDR FFS ({UefiGuids.GigabyteBdrFfsGuid}) not present in this firmware.",
            };
        }

        var active = instances.Where(i => i.CurrentValue == 0x01).ToList();
        if (active.Count == 0)
        {
            string vals = string.Join(", ", instances.Select(i => $"0x{i.CurrentValue:X2}"));
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = $"Gigabyte $BDR found ({instances.Count} instance(s)), but +0x63 is already {vals} (not 0x01).",
            };
        }

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {active.Count} active Gigabyte $BDR record(s) with +0x63 == 0x01 ready to bypass (-> 0x02).",
        };
        foreach (var loc in active)
            preview.PlannedSteps.Add($"Patch Gigabyte $BDR byte +0x63: 0x01 -> 0x02 ({loc.Location}).");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family) || image is not UefiFirmwareImage)
            return new ModRecipeResult { Success = false, Error = $"Not applicable to {image.Family} firmware." };

        var active = FindBdrInstances(image).Where(i => i.CurrentValue == 0x01).ToList();
        if (active.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No active Gigabyte $BDR (+0x63 == 0x01) record found." };

        var plan = new FirmwarePatchPlan();
        int seq = 0;

        foreach (var loc in active)
        {
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                TargetSectionOffset = loc.OuterSectionOffset,
                Offset = loc.FlagOffsetInBuffer,
                PreviousBytes = new byte[] { 0x01 },
                NewBytes = new byte[] { 0x02 },
                Description = $"Gigabyte $BDR bypass +0x63 (0x01->0x02) at {loc.Location}",
                Sequence = ++seq,
            });

            // Recompute FFS Data checksum if EFI_FFS_ATTRIB_CHECKSUM (0x40) is set
            var f = loc.OwnerFile;
            if ((f.Attr & 0x40) != 0)
            {
                int fBodyStart = f.Off + f.HdrSize;
                int fBodyLen = (int)f.Size - f.HdrSize;
                if (fBodyStart >= 0 && fBodyLen > 0 && fBodyStart + fBodyLen <= loc.HostBuffer.Length)
                {
                    int dcRule = FfRebuilder.DataCksumRule(loc.HostBuffer[f.Off + 0x11], loc.HostBuffer, fBodyStart, fBodyLen);
                    if (dcRule >= 0)
                    {
                        byte[] bodyCopy = HexUtil.Slice(loc.HostBuffer, fBodyStart, fBodyLen);
                        int rel = loc.FlagOffsetInBuffer - fBodyStart;
                        if (rel >= 0 && rel < bodyCopy.Length)
                        {
                            bodyCopy[rel] = 0x02;
                            byte newCk = FfRebuilder.Cksum8(bodyCopy, 0, fBodyLen - (dcRule == 1 ? 2 : 0));
                            if (newCk != loc.HostBuffer[f.Off + 0x11])
                            {
                                plan.Operations.Add(new PatchOperation
                                {
                                    Kind = PatchOperationKind.OverwriteBytes,
                                    TargetSectionOffset = loc.OuterSectionOffset,
                                    Offset = f.Off + 0x11,
                                    PreviousBytes = new[] { loc.HostBuffer[f.Off + 0x11] },
                                    NewBytes = new[] { newCk },
                                    Description = $"Recompute Gigabyte $BDR FFS data checksum @0x{f.Off:X}",
                                    Sequence = ++seq,
                                });
                            }
                        }
                    }
                }
            }
        }

        return new ModRecipeResult
        {
            Success = true,
            Summary = $"Planned Gigabyte $BDR bypass (+0x63: 0x01 -> 0x02) on {active.Count} instance(s).",
            Plan = plan,
        };
    }
}
