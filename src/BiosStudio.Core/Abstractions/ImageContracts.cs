namespace BiosStudio.Core.Abstractions;

/// <summary>
/// Image file / pixel container formats embedded inside UEFI and Legacy BIOS ROMs.
/// </summary>
public enum ImageFormatKind
{
    Unknown = 0,
    Jpeg = 1,
    Png = 2,
    Gif = 3,
    Bmp = 4,
    Dib = 5,
    Pcx = 6,
    AwardAwbm = 7,
    AwardEpa = 8,
    PhoenixRle = 9,
}

/// <summary>
/// Embedding storage model describing how an image slot lives in a firmware image.
/// </summary>
public enum ImageSlotModelKind
{
    UefiSection = 0,
    AsusStoreRecord = 1,
    AsusContainerItem = 2,
    GigabytePeRawRecord = 3,
    GigabyteFreeformRec = 4,
    AmiGalleryRec = 5,
    LegacyAmiLogo = 6,
    LegacyAwardEpa = 7,
    LegacyAwardLogo = 8,
    LegacyPhoenixLogo = 9,
}

/// <summary>
/// A single replaceable image/logo slot discovered inside a firmware image.
/// </summary>
public sealed class ImageSlot
{
    public int Index { get; init; }
    public ImageSlotModelKind Model { get; init; }
    public ImageFormatKind Format { get; init; }
    public int Offset { get; init; }
    public int OwnerSectionOffset { get; init; } = -1;
    public int Width { get; init; }
    public int Height { get; init; }
    public int ByteBudget { get; init; }
    public int CompressedStreamBudget { get; init; }
    public int TwinCount { get; init; }
    public string Description { get; init; } = "";
    public byte[] OriginalImageBytes { get; init; } = Array.Empty<byte>();
    public object? EngineTag { get; set; }
}

/// <summary>
/// Output of preparing a replacement image for a specific slot.
/// </summary>
public sealed class ImageSwapResult
{
    public bool Success { get; init; }
    public ImageSlot Slot { get; init; } = null!;
    public ImageFormatKind OutputFormat { get; init; }
    public int EncodeIterations { get; init; }
    public bool UsedGapFallback { get; init; }
    public string Summary { get; init; } = "";
    public string? Error { get; init; }
    public List<PatchOperation> Operations { get; } = new();
    public object? EngineTag { get; set; }
}

/// <summary>
/// Platform-neutral 32-bit BGRA/ARGB raw pixel buffer for decoupling image processing from GDI+.
/// </summary>
public sealed class RawBitmap
{
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>Packed 32-bit ARGB pixels (0xAARRGGBB), length == Width * Height.</summary>
    public int[] PixelsArgb { get; init; } = Array.Empty<int>();
}

/// <summary>
/// Platform-isolated rasterization service. Implemented via GDI+ strictly inside `BiosStudio.App`
/// (or a headless alternative in CLI/tests) so core engines remain 100% `net9.0` pure managed.
/// </summary>
public interface IImageRasterizer
{
    bool TryDecode(ReadOnlySpan<byte> encodedImage, out RawBitmap? bitmap);
    byte[] EncodeJpeg(RawBitmap bitmap, int quality);
    byte[] EncodePng(RawBitmap bitmap);
    bool VerifyCanOpen(ReadOnlySpan<byte> encodedImage, out int width, out int height);
}

/// <summary>
/// Universal embedded-image / boot-logo discovery and replacement engine.
/// </summary>
public interface IImageSlotEngine
{
    IReadOnlyList<ImageSlot> Scan(IFirmwareImage image);
    ImageSwapResult PrepareSwap(ImageSlot slot, ReadOnlySpan<byte> replacementImage, IImageRasterizer? rasterizer = null, Action<string>? progress = null);
}
