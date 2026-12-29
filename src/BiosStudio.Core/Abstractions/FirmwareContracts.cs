namespace BiosStudio.Core.Abstractions;

/// <summary>
/// High-level firmware architecture and vendor family classification.
/// </summary>
public enum FirmwareFamily
{
    Unknown = 0,
    UefiAmiAptio = 1,
    UefiInsydeH2O = 2,
    UefiPhoenixSct = 3,
    UefiGeneric = 4,
    LegacyAmiBios6 = 5,
    LegacyAmiBios8 = 6,
    LegacyAward = 7,
    LegacyPhoenixAward = 8,
    LegacyPhoenix = 9,
}

/// <summary>
/// Outer vendor update wrapper or capsule envelope surrounding the core flash payload.
/// </summary>
public enum WrapperKind
{
    None = 0,
    UefiCapsule = 1,
    UefiFmpCapsule = 2,
    AmiAptioCapsule = 3,
    AsusCap = 4,
    DellPfs = 5,
    DellHdr = 6,
    InsydeIFlash = 7,
    HpSignedUpdate = 8,
    LenovoFl1 = 9,
    LenovoFl2 = 10,
    PhoenixWph = 11,
    UnknownWrapper = 99,
}

/// <summary>
/// SPI flash partition / region classification (Intel IFD, AMD EFS/PSP, Legacy BootBlock/Holes).
/// </summary>
public enum FlashRegionKind
{
    Unknown = 0,
    FlashDescriptor = 1,
    Bios = 2,
    IntelMe = 3,
    Gbe = 4,
    PlatformData = 5,
    EmbeddedController = 6,
    AmdEfs = 7,
    AmdPspDirectory = 8,
    AmdBiosDirectory = 9,
    Nvram = 10,
    BootBlock = 11,
    RomHole = 12,
    Microcode = 13,
    Padding = 14,
}

/// <summary>
/// Structural node classification for the universal firmware tree explorer.
/// </summary>
public enum FirmwareNodeKind
{
    Root = 0,
    Wrapper = 1,
    FlashRegion = 2,
    FirmwareVolume = 3,
    FfsFile = 4,
    FfsSection = 5,
    LegacyModule = 6,
    LegacySubModule = 7,
    DirectoryTable = 8,
    NvramStore = 9,
    OptionRom = 10,
    AcpiTable = 11,
    SmbiosTable = 12,
    MicrocodeBank = 13,
    RawData = 14,
    FreeSpace = 15,
}

/// <summary>
/// Describes a contiguous byte range inside the SPI/ROM image (Intel IFD region, AMD directory entry,
/// legacy BootBlock, or fixed ROM hole).
/// </summary>
public sealed class FlashRegion
{
    public FlashRegionKind Kind { get; init; }
    public string Name { get; init; } = "";
    public int Offset { get; init; }
    public int Length { get; init; }
    public bool IsReadOnly { get; init; }
    public bool IsFixedAddress { get; init; }
    public int? RegionIndex { get; init; }
    public string? Notes { get; init; }

    public int EndOffset => Offset + Length;
}

/// <summary>
/// Metadata produced when unwrapping an outer vendor capsule or update container.
/// </summary>
public sealed class ContainerInfo
{
    public WrapperKind WrapperKind { get; init; } = WrapperKind.None;
    public string Description { get; init; } = "Raw flash image";
    public int PayloadOffset { get; init; }
    public int PayloadLength { get; init; }
    public int TrailerOffset { get; init; }
    public int TrailerLength { get; init; }
    public bool IsSigned { get; init; }
    public bool IsPartialUpdate { get; init; }
    public string? VendorHint { get; init; }
    public string? VersionHint { get; init; }
    public string? BoardIdHint { get; init; }
    public Guid? CapsuleGuid { get; init; }
    public List<FlashRegion> Regions { get; } = new();
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Universal hierarchical firmware tree node representing UEFI FVs/FFS/Sections,
/// Legacy modules/sub-modules, flash regions, and embedded payloads.
/// </summary>
public sealed class FirmwareNode
{
    public string Id { get; init; } = "";
    public FirmwareNodeKind Kind { get; init; }
    public string Name { get; init; } = "";
    public string? Subtype { get; init; }
    public int Offset { get; init; }
    public int HeaderLength { get; init; }
    public int Length { get; init; }
    public int? UncompressedLength { get; init; }
    public CodecId Codec { get; init; } = CodecId.None;
    public Guid? FileGuid { get; init; }
    public string? ModuleId { get; init; }
    public bool IsFixedAddress { get; init; }
    public bool IsProtected { get; init; }
    public bool IsModified { get; set; }
    public byte[]? DecodedPayload { get; set; }
    public Dictionary<string, string> Metadata { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Warnings { get; } = new();
    public List<FirmwareNode> Children { get; } = new();
    public FirmwareNode? Parent { get; set; }
    public object? EngineTag { get; set; }

    public void AddChild(FirmwareNode child)
    {
        child.Parent = this;
        Children.Add(child);
    }
}

/// <summary>
/// Loaded, parsed representation of a desktop or laptop BIOS/UEFI firmware image.
/// </summary>
public interface IFirmwareImage
{
    string SourceName { get; }
    FirmwareFamily Family { get; }
    byte[] RawBytes { get; }
    ContainerInfo Container { get; }
    FirmwareNode RootNode { get; }
    IReadOnlyList<FlashRegion> Regions { get; }
    IReadOnlyList<string> Warnings { get; }

    /// <summary>Optional parsed Setup menu model (UEFI HII/IFR or Legacy setup tables).</summary>
    ISetupModel? Setup { get; }

    /// <summary>Optional security &amp; anti-brick analysis report.</summary>
    SecurityReport? Security { get; }

    /// <summary>Returns the raw or decompressed payload bytes for a tree node.</summary>
    byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true);

    /// <summary>Rebuilds the image with a transactional set of patches/edits and verifies integrity.</summary>
    BuildResult Rebuild(FirmwarePatchPlan plan);
}

/// <summary>
/// Pluggable firmware family engine (UEFI Aptio/Insyde/Phoenix SCT, Legacy AMIBIOS/Award/Phoenix).
/// </summary>
public interface IFirmwareEngine
{
    string EngineName { get; }
    IReadOnlyList<FirmwareFamily> SupportedFamilies { get; }

    /// <summary>
    /// Scores how confidently this engine recognizes the given image bytes (0 = unsupported, 1..100 = confidence).
    /// </summary>
    int ProbeConfidence(ReadOnlySpan<byte> imageBytes, ContainerInfo container, out FirmwareFamily detectedFamily);

    /// <summary>Parses the firmware image into an <see cref="IFirmwareImage"/> model.</summary>
    IFirmwareImage Load(byte[] rawBytes, string sourceName, ContainerInfo container, CodecRegistry codecs);
}

/// <summary>
/// Registry dispatching arbitrary firmware files to the highest-confidence <see cref="IFirmwareEngine"/>.
/// </summary>
public sealed class FirmwareEngineRegistry
{
    private readonly List<IFirmwareEngine> _engines = new();

    public static FirmwareEngineRegistry Default { get; } = new();

    public void Register(IFirmwareEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        lock (_engines)
        {
            _engines.Add(engine);
        }
    }

    public IReadOnlyList<IFirmwareEngine> All
    {
        get
        {
            lock (_engines)
            {
                return _engines.ToArray();
            }
        }
    }

    public (IFirmwareEngine? Engine, FirmwareFamily Family, int Confidence) DetectBest(
        ReadOnlySpan<byte> imageBytes,
        ContainerInfo container)
    {
        IFirmwareEngine? best = null;
        FirmwareFamily bestFamily = FirmwareFamily.Unknown;
        int bestScore = 0;

        foreach (var engine in All)
        {
            int score = engine.ProbeConfidence(imageBytes, container, out var family);
            if (score > bestScore)
            {
                bestScore = score;
                best = engine;
                bestFamily = family;
            }
        }

        return (best, bestFamily, bestScore);
    }
}
