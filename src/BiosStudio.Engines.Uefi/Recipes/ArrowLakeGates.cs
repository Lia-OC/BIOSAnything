using System.Text;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Applicability gate shared by the Arrow Lake (LGA1851 / Intel 800-series) recipe wave
/// (research/arrow-lake-lga1851-deep.md).
/// <para>
/// LGA1851 is not separable by Setup names alone: the same knobs this wave touches (UnderVolt Protection,
/// IA CEP, AC/DC Load Line, Resize BAR Support, memory-training algorithm rows) also exist on Z790 / Z690 and on
/// older consumer boards, on different <c>CpuSetup</c> offsets. The positive markers are therefore:
/// <list type="bullet">
/// <item><description>
/// <b>Arrow Lake microcode CPUID</b> - ARL-S A0 <c>0xC0660</c>, ARL-S B0 <c>0xC0662</c> (Core Ultra 200S) and
/// ARL-H/HX <c>0xA06C1</c>. Every LGA1851 ROM carries at least one; LGA1700 (Z690/Z790: <c>0x9067x</c>/<c>0xB067x</c>)
/// and Z390/Z490/Z590 (<c>0x906Ex</c>/<c>0xA065x</c>/<c>0xA067x</c>) carry none. This is the primary detector on real
/// ROMs.
/// </description></item>
/// <item><description>
/// <b>Arrow Lake-only Setup naming</b> - <c>Intel 200S Boost</c> / <c>200S Boost</c>, the <c>Intel OC 200S</c>
/// form (varstore <c>AmiOcSetuop</c>) and <c>CPU D2D Ratio</c> (the die-to-die ratio the multi-tile Core Ultra
/// parts add). None of these strings exists in a Z790/Z690/Z590/Z490/Z390 image
/// (verified: Z790 HERO 3301 has 0 hits for all three).
/// </description></item>
/// <item><description>
/// <b>800-series board string</b> - an ASCII <c>Z890</c> / <c>B860</c> / <c>H810</c> / <c>W880</c> token with
/// non-alphanumeric boundaries in the image bytes. Only consulted when no microcode was found at all, so a random
/// 4-byte hit in an unparsed image cannot make a board eligible on its own.
/// </description></item>
/// </list>
/// </para>
/// <para>
/// Vetoes: AMD images (<see cref="RecipeSetupHelpers.IsAmdPlatform"/> - AM4/AM5/EFS/CBS/PBS/AOD), the HEDT/server
/// varstore fingerprints (<c>SocketIioConfig</c> X299, <c>SocketSetup</c> / <c>SocketMemoryConfig</c>
/// Purley/Whitley/W790) and any image whose only microcode is LGA1700 or older (that is what makes Z790, Z690,
/// Z590, Z490 and Z390 N/A).
/// </para>
/// </summary>
internal static class ArrowLakeGates
{
    public const string RejectReason =
        "Intel LGA1851 (Arrow Lake / Core Ultra 200S, 800-series Z890 / B860 / H810 / W880) only: needs an Arrow Lake " +
        "microcode CPUID (0xC0660 / 0xC0662 / 0xA06C1), an Arrow Lake-only Setup name (Intel 200S Boost / Intel OC " +
        "200S / CPU D2D Ratio) or an 800-series board string; AM4/AM5, HEDT (X299 / W790), server and LGA1700 " +
        "(Z390 / Z490 / Z590 / Z690 / Z790) images are rejected.";

    /// <summary>Arrow Lake CPUID masks (0xFFFFFFF0): 0xC0660 = ARL-S A0/B0 (0xC0662), 0xA06C0 = ARL-H/HX (0xA06C1).</summary>
    private static readonly uint[] ArrowLakeCpuIdMasks =
    [
        0x000C0660u, // Arrow Lake-S A0 (0xC0660) / B0 (0xC0662)
        0x000A06C0u, // Arrow Lake-H / HX (0xA06C1)
    ];

    /// <summary>
    /// LGA1700 and older Intel consumer desktop CPUID masks (0xFFFFFFF0): Alder/Raptor Lake 0x9067x / 0xB067x /
    /// 0xB06Ax / 0xB06Fx, Coffee/Comet Lake 0x906Ex / 0xA065x, Rocket Lake 0xA067x, Skylake/Kaby 0x506Ex / 0x906Ex.
    /// </summary>
    private static readonly uint[] OlderIntelCpuIdMasks =
    [
        0x000506E0u, // Skylake / Kaby Lake
        0x000906E0u, // Coffee Lake / Coffee Lake Refresh
        0x00090670u, // Alder Lake (0x90671..0x90675)
        0x000A0650u, // Comet Lake
        0x000A0670u, // Rocket Lake
        0x000B0670u, // Raptor Lake-S (0xB0671)
        0x000B06A0u, // Raptor Lake-S refresh
        0x000B06F0u, // Raptor Lake-S 0xB06F2 / 0xB06F5
    ];

    /// <summary>
    /// Arrow Lake-only Setup question vocabulary (see class summary). Matched against the normalised question
    /// name (<see cref="ArrowLakeBase.Normalize"/>), so the registered-trademark spelling
    /// <c>Intel&#174; 200S Boost</c> on the other vendor's IFR is matched too.
    /// </summary>
    public static readonly Regex ArrowLakeNameMarker = new(
        @"(\bIntel 200S Boost\b|\b200S Boost\b|\bIntel OC 200S\b|\bCPU D2D Ratio\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The 800-series chipsets (Z890 / B860 / H810 / W880) as ASCII board strings.</summary>
    private static readonly string[] ChipsetTokens = ["Z890", "B860", "H810", "W880"];

    // ---------------------------------------------------------------- microcode

    private static bool HasMaskedCpuId(UefiFirmwareImage uefi, uint[] masks)
    {
        foreach (var mc in uefi.MicrocodeEngine.Intel.Scan(uefi))
        {
            uint[] ids = mc.CoveredCpuIds.Length > 0 ? mc.CoveredCpuIds : [mc.PrimaryCpuId];
            foreach (uint id in ids)
            {
                uint masked = id & 0xFFFFFFF0u;
                if (Array.IndexOf(masks, masked) >= 0) return true;
            }
        }
        return false;
    }

    /// <summary>True when the image carries an Arrow Lake microcode (0xC0660 / 0xC0662 / 0xA06C1).</summary>
    public static bool HasArrowLakeMicrocode(UefiFirmwareImage uefi) => HasMaskedCpuId(uefi, ArrowLakeCpuIdMasks);

    /// <summary>True when the image carries LGA1700-or-older Intel consumer microcode (Z390..Z790).</summary>
    public static bool HasOlderIntelMicrocode(UefiFirmwareImage uefi) => HasMaskedCpuId(uefi, OlderIntelCpuIdMasks);

    // ---------------------------------------------------------------- name / board markers

    /// <summary>True when any Setup question carries an Arrow Lake-only name (Intel 200S Boost / Intel OC 200S / CPU D2D Ratio).</summary>
    public static bool HasArrowLakeName(UefiSetupModel setup)
    {
        foreach (var q in setup.AllQuestions)
            if (ArrowLakeNameMarker.IsMatch(ArrowLakeBase.Normalize(q.Name))) return true;
        return false;
    }

    /// <summary>
    /// True when the raw image carries an ASCII 800-series chipset token (Z890 / B860 / H810 / W880) bounded by
    /// non-alphanumeric bytes on both sides, e.g. the DMI board string "ROG MAXIMUS Z890 HERO".
    /// </summary>
    public static bool HasBoardString(byte[]? raw)
    {
        if (raw == null || raw.Length < 8) return false;
        foreach (string token in ChipsetTokens)
        {
            byte[] needle = Encoding.ASCII.GetBytes(token);
            int pos = 0;
            while (pos <= raw.Length - needle.Length)
            {
                int hit = raw.AsSpan(pos).IndexOf(needle);
                if (hit < 0) break;
                int at = pos + hit;
                bool leftOk = at == 0 || !IsWordByte(raw[at - 1]);
                int end = at + needle.Length;
                bool rightOk = end >= raw.Length || !IsWordByte(raw[end]);
                if (leftOk && rightOk) return true;
                pos = at + 1;
            }
        }
        return false;
    }

    private static bool IsWordByte(byte b) =>
        (b >= (byte)'0' && b <= (byte)'9') || (b >= (byte)'A' && b <= (byte)'Z') || (b >= (byte)'a' && b <= (byte)'z');

    // ---------------------------------------------------------------- gate

    /// <summary>HEDT / server varstore fingerprints: X299 (SocketIioConfig), Purley/Whitley/W790 (SocketSetup, SocketMemoryConfig).</summary>
    public static bool HasHedtVarStore(UefiSetupModel setup) =>
        setup.Browser.VarStores.Any(v =>
            v.Name.Contains("SocketIioConfig", StringComparison.OrdinalIgnoreCase)
            || v.Name.Contains("SocketSetup", StringComparison.OrdinalIgnoreCase)
            || v.Name.Contains("SocketMemoryConfig", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True for an Intel LGA1851 (Arrow Lake / 800-series) image. See the class summary for the marker set and
    /// the vetoes.
    /// </summary>
    public static bool IsArrowLake(IFirmwareImage image, UefiSetupModel? setup = null)
    {
        if (RecipeSetupHelpers.IsAmdPlatform(image, setup)) return false;
        if (image is not UefiFirmwareImage uefi) return false;
        setup ??= image.Setup as UefiSetupModel;
        if (setup == null) return false;
        if (HasHedtVarStore(setup)) return false;

        bool arlMicro = HasArrowLakeMicrocode(uefi);
        bool olderMicro = HasOlderIntelMicrocode(uefi);
        if (olderMicro && !arlMicro) return false;   // Z390 / Z490 / Z590 / Z690 / Z790 and older consumer boards
        if (arlMicro) return true;
        if (HasArrowLakeName(setup)) return true;
        return HasBoardString(image.RawBytes);
    }
}
