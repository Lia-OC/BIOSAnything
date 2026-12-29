using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Security;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Images;
using BiosStudio.Engines.Uefi.Microcode;
using BiosStudio.Engines.Uefi.Recipes;
using BiosStudio.Engines.Uefi.Vendors;

namespace BiosStudio.Engines.Uefi;

/// <summary>
/// Loaded modern UEFI firmware image (AMI Aptio IV/V, InsydeH2O, Phoenix SCT, Generic EDK2)
/// uniting Container/IFD/EFS awareness, reference-grade FV/FFS tree, unified HII/IFR Setup model
/// (with SetupData/AMITSE/StdDefaults Dual-Sync write-back), 6-model Image Slot engine,
/// Intel+AMD Microcode engine, Mod Recipes, Security Audit, and transactional Rebuild/Verify.
/// </summary>
public sealed class UefiFirmwareImage : IFirmwareImage
{
    private readonly List<string> _warnings = new();
    private readonly Lazy<FirmwareNode> _rootNodeLazy;
    private readonly Lazy<UefiSetupModel?> _setupLazy;

    public string SourceName { get; }
    public FirmwareFamily Family { get; }
    public byte[] RawBytes { get; }
    public ContainerInfo Container { get; }
    public FirmwareNode RootNode => _rootNodeLazy.Value;
    public IReadOnlyList<FlashRegion> Regions => Container.Regions;
    public IReadOnlyList<string> Warnings => _warnings;
    public ISetupModel? Setup => UefiSetup;
    public SecurityReport? Security { get; }

    public CodecRegistry Codecs { get; }
    public FfWalker Walker { get; }
    public UefiSetupModel? UefiSetup => _setupLazy.Value;
    public UefiImageSlotEngine ImageEngine { get; }
    public UefiMicrocodeEngine MicrocodeEngine { get; }
    public InsydeBvdtInfo? InsydeBvdt { get; }
    public PhoenixSctMetadata? PhoenixSct { get; }
    public IReadOnlyList<IModRecipe> AvailableRecipes { get; }

    public UefiFirmwareImage(
        byte[] rawBytes,
        string sourceName,
        FirmwareFamily family,
        ContainerInfo container,
        CodecRegistry codecs,
        FfWalker? existingWalker = null)
    {
        RawBytes = rawBytes ?? throw new ArgumentNullException(nameof(rawBytes));
        SourceName = sourceName ?? "";
        Family = family;
        Container = container ?? new ContainerInfo { PayloadOffset = 0, PayloadLength = rawBytes.Length };
        Codecs = codecs ?? CodecRegistry.Default;

        _warnings.AddRange(Container.Warnings);

        // 1. Security & anti-brick audit (Intel BootGuard FIT/KM/BPM/IBB, BIOS Guard, AMD PSB, signatures)
        var secAnalyzer = new UniversalSecurityAnalyzer();
        Security = secAnalyzer.AnalyzeFull(rawBytes, Container);

        // 2. Reuse walked UEFI Firmware Volumes (_FVH) with lazy section decoding (BUG-07e)
        if (existingWalker != null)
        {
            Walker = existingWalker;
        }
        else
        {
            Walker = new FfWalker(rawBytes, Codecs, eagerDecode: false);
            Walker.ScanImage();
        }

        // 3. Lightweight vendor metadata (avoid forcing full LZMA decompression during load)
        InsydeBvdt = InsydeH2OAdapter.FindBvdt(rawBytes, family == FirmwareFamily.UefiInsydeH2O ? Walker : null);
        PhoenixSct = PhoenixSctAdapter.Inspect(rawBytes, Walker);

        // 4. Specialized engines & recipes (Setup & RootNode build lazily on first access!)
        ImageEngine = new UefiImageSlotEngine(Codecs);
        MicrocodeEngine = new UefiMicrocodeEngine(Codecs);
        AvailableRecipes = UefiEngineBootstrap.CreateRecipes();

        // Lazy, thread-safe on-demand discovery (GUI workers may touch Setup/RootNode concurrently).
        _rootNodeLazy = new Lazy<FirmwareNode>(BuildTree, LazyThreadSafetyMode.ExecutionAndPublication);
        _setupLazy = new Lazy<UefiSetupModel?>(DiscoverSetup, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private UefiSetupModel? DiscoverSetup()
    {
        var setup = Family switch
        {
            FirmwareFamily.UefiInsydeH2O => InsydeH2OAdapter.DiscoverSetup(RawBytes, Walker, Codecs)
                                            ?? AmiAptioAdapter.DiscoverSetup(RawBytes, Walker, Codecs),
            FirmwareFamily.UefiPhoenixSct => PhoenixSctAdapter.DiscoverSetup(RawBytes, Walker, Codecs)
                                             ?? AmiAptioAdapter.DiscoverSetup(RawBytes, Walker, Codecs),
            _ => AmiAptioAdapter.DiscoverSetup(RawBytes, Walker, Codecs)
                 ?? InsydeH2OAdapter.DiscoverSetup(RawBytes, Walker, Codecs),
        };
        // QC D14: merge AMD CBS / AOD / PBS HII modules that share the decoded DXE FV with Setup.
        if (setup != null)
            setup = AmdHiiMerge.Enrich(setup, Walker);
        return setup;
    }

    private FirmwareNode BuildTree()
    {
        var root = new FirmwareNode
        {
            Id = "root",
            Kind = FirmwareNodeKind.Root,
            Name = string.IsNullOrEmpty(SourceName) ? $"UEFI Image ({Family})" : SourceName,
            Subtype = Family.ToString(),
            Offset = 0,
            Length = RawBytes.Length,
        };

        if (Container.WrapperKind != WrapperKind.None)
        {
            root.Metadata["Wrapper"] = Container.WrapperKind.ToString();
            root.Metadata["WrapperDescription"] = Container.Description;
        }
        if (InsydeBvdt != null)
        {
            root.Metadata["InsydeBVDT"] = $"{InsydeBvdt.BoardName} {InsydeBvdt.BiosVersion} {InsydeBvdt.KernelVersion}".Trim();
        }
        if (PhoenixSct?.HasSctMarkers == true)
        {
            root.Metadata["PhoenixSCT"] = PhoenixSct.BiosVersionHint;
        }

        // Add Flash Regions as top-level informational nodes when IFD/AMD EFS regions exist
        for (int ri = 0; ri < Container.Regions.Count; ri++)
        {
            var r = Container.Regions[ri];
            root.AddChild(new FirmwareNode
            {
                Id = $"region_{ri}_{r.Offset:X}",
                Kind = FirmwareNodeKind.FlashRegion,
                Name = r.Name,
                Subtype = r.Kind.ToString(),
                Offset = r.Offset,
                Length = r.Length,
                IsFixedAddress = r.IsFixedAddress,
                IsProtected = IsProtected(r.Offset, r.Length),
            });
        }

        // Add every walked Firmware Volume (skip volumes already nested as EmbeddedVol)
        var embeddedOffsets = new HashSet<int>();
        foreach (var v in Walker.Vols)
        {
            foreach (var f in v.Files)
            {
                if (f.EmbeddedVol != null) embeddedOffsets.Add(f.EmbeddedVol.Off);
                foreach (var s in f.Sections)
                    if (s.EmbeddedVol != null) embeddedOffsets.Add(s.EmbeddedVol.Off);
            }
        }

        int volIdx = 0;
        foreach (var vol in Walker.Vols)
        {
            if (embeddedOffsets.Contains(vol.Off)) continue;
            root.AddChild(BuildVolumeNode(vol, $"fv{volIdx++}", isInner: false));
        }

        return root;
    }

    private FirmwareNode BuildVolumeNode(FfVolume vol, string idPrefix, bool isInner)
    {
        var vn = new FirmwareNode
        {
            Id = $"{idPrefix}_{vol.Off:X}",
            Kind = FirmwareNodeKind.FirmwareVolume,
            Name = $"Firmware Volume @0x{vol.Off:X8}{(vol.FvNameGuid != null ? " [" + vol.FvNameGuid[..8] + "]" : "")}",
            Subtype = vol.FfsVer != 0 ? $"FFSv{vol.FfsVer}" : "FV",
            Offset = vol.Off,
            HeaderLength = vol.HeaderSize,
            Length = (int)Math.Min(vol.FvLen, int.MaxValue),
            FileGuid = vol.ParsedFsGuid,
            IsProtected = !isInner && IsProtected(vol.Off, (int)Math.Min(vol.FvLen, int.MaxValue)),
            EngineTag = vol,
        };
        vn.Metadata["FileSystemGuid"] = vol.FsGuid;
        vn.Metadata["EmptyByte"] = $"0x{vol.EmptyByte:X2}";
        vn.Warnings.AddRange(vol.Warnings);

        int fileIdx = 0;
        foreach (var f in vol.Files)
        {
            string displayName = !string.IsNullOrEmpty(f.UiName)
                ? $"{f.UiName} ({f.Guid[..8]})"
                : $"{UefiGuids.FileTypeName(f.FileType)} {f.Guid}";

            var fn = new FirmwareNode
            {
                Id = $"{idPrefix}_f{fileIdx++}_{f.Off:X}",
                Kind = FirmwareNodeKind.FfsFile,
                Name = displayName,
                Subtype = UefiGuids.FileTypeName(f.FileType),
                Offset = f.Off,
                HeaderLength = f.HdrSize,
                Length = (int)Math.Min(f.Size, int.MaxValue),
                FileGuid = f.ParsedGuid,
                IsFixedAddress = f.IsFixedOrXip,
                IsProtected = !isInner && IsProtected(f.Off, (int)Math.Min(f.Size, int.MaxValue)),
                EngineTag = f,
            };
            fn.Warnings.AddRange(f.Warnings);

            if (f.EmbeddedVol != null)
            {
                fn.AddChild(BuildVolumeNode(f.EmbeddedVol, $"{fn.Id}_ev", isInner));
            }

            int secIdx = 0;
            foreach (var s in f.Sections)
            {
                FfVolume? innerVol = null;
                if (s.EmbeddedVol == null && !isInner && s.Type is 0x01 or 0x02 && s.Codec != null)
                {
                    // Expand compressed inner FV into the universal explorer tree (cached on FfSection)!
                    (innerVol, _) = Walker.GetOrWalkInnerFv(s);
                }

                var sn = new FirmwareNode
                {
                    Id = $"{fn.Id}_s{secIdx++}_{s.Off:X}",
                    Kind = FirmwareNodeKind.FfsSection,
                    Name = $"{UefiGuids.SectionTypeName(s.Type)}{(s.Codec != null ? " [" + s.Codec + "]" : "")}{(s.UiName != null ? " \"" + s.UiName + "\"" : "")}",
                    Subtype = s.Codec ?? UefiGuids.SectionTypeName(s.Type),
                    Offset = s.Off,
                    HeaderLength = s.DataOffset > 0 ? s.DataOffset : s.HdrSize,
                    Length = (int)Math.Min(s.Size, int.MaxValue),
                    UncompressedLength = s.Decoded != null ? s.Decoded.Length : (s.UncompressedLen > 0 ? (int)s.UncompressedLen : null),
                    Codec = s.CodecId,
                    FileGuid = s.ParsedGuid,
                    DecodedPayload = s.Decoded,
                    EngineTag = s,
                };
                sn.Warnings.AddRange(s.Warnings);

                if (s.EmbeddedVol != null)
                {
                    sn.AddChild(BuildVolumeNode(s.EmbeddedVol, $"{sn.Id}_ev", isInner));
                }
                else if (innerVol != null && innerVol.Files.Count > 0)
                {
                    sn.AddChild(BuildVolumeNode(innerVol, $"{sn.Id}_ifv", isInner: true));
                }

                fn.AddChild(sn);
            }

            vn.AddChild(fn);
        }

        if (vol.FreeSpaceOffset >= 0 && vol.FreeSpaceLength > 0)
        {
            vn.AddChild(new FirmwareNode
            {
                Id = $"{idPrefix}_free_{vol.FreeSpaceOffset:X}",
                Kind = FirmwareNodeKind.FreeSpace,
                Name = $"Free Space ({vol.FreeSpaceLength:N0} B)",
                Subtype = $"0x{vol.EmptyByte:X2}",
                Offset = vol.FreeSpaceOffset,
                Length = vol.FreeSpaceLength,
            });
        }

        return vn;
    }

    private bool IsProtected(int offset, int length)
    {
        if (Security == null || length <= 0) return false;
        return Security.ProtectedRanges.Any(pr => pr.Intersects(offset, length));
    }

    public byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true) =>
        FfRebuilder.ExtractNode(RawBytes, node, decompressed, Codecs);

    public BuildResult Rebuild(FirmwarePatchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // If caller passed an empty plan but Setup model has pending edits, automatically compile them!
        FirmwarePatchPlan effectivePlan = plan;
        if (plan.IsEmpty && _setupLazy.IsValueCreated && _setupLazy.Value is { } setupWithEdits
            && setupWithEdits.PendingEdits.Count > 0)
        {
            effectivePlan = setupWithEdits.BuildPatchPlan();
            effectivePlan.AllowProtectedRangeOverride = plan.AllowProtectedRangeOverride;
            effectivePlan.RewrapOuterContainer = plan.RewrapOuterContainer;
        }

        return FfRebuilder.ApplyPlan(RawBytes, effectivePlan, Codecs, Security);
    }

    public VerificationResult Verify(byte[] rebuilt) =>
        FfRebuilder.VerifyBasic(RawBytes, rebuilt, Codecs);
}
