using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Platform and VarStore gates shared by the WRX80 / Threadripper PRO recipe wave
/// (research/wrx80-modding.md).
/// <para>
/// WRX80 / sWRX8 is an <b>AMD EFS image</b> (one Embedded Firmware Structure + $PSP/$BHD directories, the same
/// <c>AmdEfsParser</c> marker every AMD board carries) that <b>also carries a WRX80 / sWRX8 board identity</b>:
/// the literal <c>WRX80</c> (Pro WS WRX80E-SAGE SE WIFI, WRX80D8-2T, WRX80-SU8-IPMI), <c>sWRX8</c> (the AGESA
/// platform name) or <c>ChagallWS</c> (the AGESA build string) in the image bytes, the file name, the container
/// hints or the merged Setup description. The 5 stock ROMs checked (ASUS 1901, ASUS II 1901, Supermicro 2.4a,
/// ASRock Rack 11.16, Gigabyte F6) carry at least one of those markers in the raw image; a plain AM4 (C8DH 5601),
/// an AM5 (TUF B850M-PLUS WIFI 1816) and an Intel image (Z890) carry none, so the marker is what separates
/// WRX80 from the AM4 CBS/AOD/PBS vocabulary it shares name-for-name.
/// </para>
/// <para>
/// Vetoes (belt &amp; braces on top of the positive marker): AM5 is rejected by
/// <see cref="RecipeSetupHelpers.IsAm5Platform"/> (DDR5/EXPO/Memory Context Restore names or the AM5 AodDxe GUID),
/// other AMD HEDT/workstation sockets by the TRX40 / sTRX4 / TRX50 / sTRX5 / WRX90 / Zenith hint markers, and
/// Intel by the missing AMD EFS structure. Deliberately NOT vetoed: CBS <c>SEV Control</c>, <c>xGMI …</c>,
/// <c>SR-IOV</c> and <c>PSP Firmware Versions</c> — every stock WRX80 ROM carries them, so the AM4/EPYC marker
/// lists cannot be reused here.
/// </para>
/// </summary>
internal static class Wrx80Gates
{
    /// <summary>Reject text shown for AM4, AM5, TRX40, Intel and neutral images.</summary>
    public const string RejectReason =
        "AMD WRX80 / sWRX8 (Threadripper PRO) only - requires an AMD EFS image with a WRX80 / sWRX8 / ChagallWS board marker; AM4, AM5, TRX40 and Intel images are rejected.";

    /// <summary>Positive WRX80 / sWRX8 board markers (substring match: WRX80E / WRX80D8 / WRX80SU8 all contain WRX80).</summary>
    public static readonly Regex Marker = new(
        @"(WRX80|sWRX8|ChagallWS)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Other AMD HEDT/workstation socket markers (TRX40/sTRX4, WRX90/TRX50/sTRX5, X399/Zenith). Matched as substrings
    /// on the text hints (file name, container hints, merged Setup description) because real board names run the
    /// token into the model name: WRX90E-SAGE, TRX40-AORUS-MASTER, X399-AORUS.
    /// </summary>
    public static readonly Regex NonWrx80HedtMarker = new(
        @"(TRX40|sTRX4|sTRX8|TRX50|sTRX5|WRX90|Zenith|X399)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly byte[][] RawMarkers =
    [
        Encoding.ASCII.GetBytes("WRX80"),
        Encoding.ASCII.GetBytes("sWRX8"),
        Encoding.ASCII.GetBytes("ChagallWS"),
    ];

    /// <summary>Per-image memo of the raw-byte marker scan (the merged model is rebuilt per recipe otherwise).</summary>
    private static readonly ConditionalWeakTable<IFirmwareImage, StrongBox<bool>> RawMarkerMemo = new();

    // ---------------------------------------------------------------- VarStore helpers

    /// <summary>VarStore name of a question, or "" when the question has no backing VarStore (submenu refs).</summary>
    public static string StoreOf(SetupQuestion q) => q.VarRef?.VarStoreName ?? "";

    /// <summary>The AMI Setup variable (<c>Setup</c>, <c>Setup2</c>, <c>AmiSetup</c>).</summary>
    public static bool IsSetupStore(SetupQuestion q) => IsSetupStoreName(StoreOf(q));

    public static bool IsSetupStoreName(string name) =>
        name.Equals("Setup", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Setup2", StringComparison.OrdinalIgnoreCase)
        || name.Equals("AmiSetup", StringComparison.OrdinalIgnoreCase);

    /// <summary>AMD CBS variable (<c>AmdSetup</c>, varstore id 0x5000, shared by all five WRX80 vendors).</summary>
    public static bool IsCbsStore(SetupQuestion q) =>
        StoreOf(q).StartsWith("AmdSetup", StringComparison.OrdinalIgnoreCase);

    /// <summary>AMD Overclocking module variable (<c>AOD_SETUP</c>, varstore id 0xF000).</summary>
    public static bool IsAodStore(SetupQuestion q) =>
        StoreOf(q).Contains("AOD", StringComparison.OrdinalIgnoreCase);

    /// <summary>AMD PBS variable (<c>AMD_PBS_SETUP</c>, varstore id 0x0001).</summary>
    public static bool IsPbsStore(SetupQuestion q) =>
        StoreOf(q).Equals("AMD_PBS_SETUP", StringComparison.OrdinalIgnoreCase)
        || StoreOf(q).Contains("AMD_PBS", StringComparison.OrdinalIgnoreCase);

    /// <summary>ASUS overclocking variable (<c>VARSTORE_OCMR_SETTINGS_NAME</c>) - the page ASUS calls Ai Tweaker.</summary>
    public static bool IsOcmrStore(SetupQuestion q) =>
        StoreOf(q).Contains("OCMR", StringComparison.OrdinalIgnoreCase);

    /// <summary>Any of the three AMD HII variables (AOD, CBS, PBS).</summary>
    public static bool IsAmdHiiStore(SetupQuestion q) => IsCbsStore(q) || IsAodStore(q) || IsPbsStore(q);

    // ---------------------------------------------------------------- platform gate

    /// <summary>True when the image carries the AMD Embedded Firmware Structure / $PSP directory of an AMD board.</summary>
    public static bool IsAmdEfsImage(IFirmwareImage image) => AmdEfsParser.TryParse(image.RawBytes, out _);

    /// <summary>Hint haystack: file name, container hints, merged Setup description, HII module names.</summary>
    private static string HintHaystack(IFirmwareImage image, UefiSetupModel setup)
    {
        var hay = new StringBuilder();
        hay.Append(image.SourceName).Append(' ')
           .Append(image.Container.VendorHint).Append(' ')
           .Append(image.Container.BoardIdHint).Append(' ')
           .Append(image.Container.Description).Append(' ')
           .Append(setup.SourceDescription);
        foreach (var fp in setup.FormPackages)
            if (!string.IsNullOrWhiteSpace(fp.ModuleName)) hay.Append(' ').Append(fp.ModuleName);
        return hay.ToString();
    }

    /// <summary>True when the raw image (or its hints) names a WRX80 / sWRX8 / ChagallWS platform.</summary>
    public static bool HasWrx80Marker(IFirmwareImage image, UefiSetupModel setup)
    {
        if (Marker.IsMatch(HintHaystack(image, setup))) return true;
        return RawMarkerMemo.GetValue(image, RawScan).Value;
    }

    private static StrongBox<bool> RawScan(IFirmwareImage image)
    {
        var data = image.RawBytes.AsSpan();
        foreach (byte[] pat in RawMarkers)
            if (data.IndexOf(pat) >= 0) return new StrongBox<bool>(true);
        return new StrongBox<bool>(false);
    }

    /// <summary>
    /// True for an AMD WRX80 / sWRX8 image: AMD EFS firmware plus a WRX80 / sWRX8 / ChagallWS marker, not AM5 and
    /// not another AMD HEDT socket (TRX40/sTRX4, WRX90/TRX50). Intel and neutral images fail the EFS + marker test.
    /// </summary>
    public static bool IsWrx80(IFirmwareImage image, UefiSetupModel setup)
    {
        if (RecipeSetupHelpers.IsAm5Platform(image, setup)) return false;
        if (NonWrx80HedtMarker.IsMatch(HintHaystack(image, setup))) return false;
        if (!IsAmdEfsImage(image)) return false;
        return HasWrx80Marker(image, setup);
    }
}
