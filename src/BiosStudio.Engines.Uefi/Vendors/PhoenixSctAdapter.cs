using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Vendors;

/// <summary>
/// Metadata extracted from Phoenix SecureCore Technology (SCT) UEFI ROMs (BCP/VPD tables &amp; SCT markers).
/// </summary>
public sealed class PhoenixSctMetadata
{
    public bool HasSctMarkers { get; init; }
    public int BcpOffset { get; init; } = -1;
    public int VpdOffset { get; init; } = -1;
    public string BiosVersionHint { get; init; } = "";
    public List<string> DetectedModules { get; } = new();
}

/// <summary>
/// Phoenix SecureCore Technology (SCT) UEFI adapter (ThinkPad, Samsung, Fujitsu, commercial laptops):
/// discovers Setup HII/IFR modules and extracts BCP/VPD metadata.
/// </summary>
public static class PhoenixSctAdapter
{
    private static readonly byte[] SctMarker = "Phoenix SecureCore"u8.ToArray();
    private static readonly byte[] BcpMarker = "BCPVPD"u8.ToArray();
    private static readonly byte[] VpdMarker = "$VPD"u8.ToArray();

    public static PhoenixSctMetadata Inspect(byte[] rom, FfWalker walker)
    {
        int bcpOff = FindAscii(rom, BcpMarker);
        int vpdOff = FindAscii(rom, VpdMarker);
        bool hasSct = FindAscii(rom, SctMarker) >= 0 || bcpOff >= 0;

        var modules = new List<string>();
        foreach (var v in walker.Vols)
            foreach (var f in v.Files)
            {
                if (!string.IsNullOrEmpty(f.UiName) &&
                    (f.UiName.Contains("Sct", StringComparison.OrdinalIgnoreCase) ||
                     f.UiName.Contains("Phoenix", StringComparison.OrdinalIgnoreCase) ||
                     f.UiName.Contains("ThinkPadSetup", StringComparison.OrdinalIgnoreCase) ||
                     f.UiName.Contains("SetupBrowser", StringComparison.OrdinalIgnoreCase)))
                {
                    hasSct = true;
                    modules.Add(f.UiName);
                }
            }

        string verHint = "";
        if (bcpOff >= 0)
        {
            int end = Math.Min(rom.Length, bcpOff + 128);
            var sb = new StringBuilder();
            for (int i = bcpOff; i < end; i++)
                if (rom[i] >= 0x20 && rom[i] <= 0x7E) sb.Append((char)rom[i]);
            verHint = sb.ToString();
        }

        var meta = new PhoenixSctMetadata
        {
            HasSctMarkers = hasSct,
            BcpOffset = bcpOff,
            VpdOffset = vpdOff,
            BiosVersionHint = verHint,
        };
        meta.DetectedModules.AddRange(modules.Distinct());
        return meta;
    }

    public static UefiSetupModel? DiscoverSetup(byte[] rom, FfWalker walker, CodecRegistry codecs)
    {
        byte[]? setupBlob = null;
        int setupSecOff = -1;
        int setupBlobOff = 0;
        string sourceDesc = "";

        // Prefer named Setup/ConfigDxe/ThinkPadSetup modules first, else highest form-package count
        int bestCount = 0;
        foreach (var v in walker.Vols)
            foreach (var f in v.Files)
                foreach (var s in f.Sections)
                {
                    byte[]? dec = walker.EnsureDecoded(s);
                    if (dec == null) continue;
                    var forms = HiiScan.ScanForms(dec);
                    if (forms.Count == 0) continue;

                    bool namedBonus = !string.IsNullOrEmpty(f.UiName) &&
                        (f.UiName.Contains("Setup", StringComparison.OrdinalIgnoreCase) ||
                         f.UiName.Contains("Config", StringComparison.OrdinalIgnoreCase));
                    int score = forms.Count + (namedBonus ? 1000 : 0);
                    if (score > bestCount)
                    {
                        bestCount = score;
                        setupBlob = (byte[])dec.Clone();
                        setupSecOff = s.Off;
                        setupBlobOff = 0;
                        sourceDesc = $"Phoenix SCT {(string.IsNullOrEmpty(f.UiName) ? f.Guid : f.UiName)} sec 0x{s.Off:X8}";
                    }
                }

        if (setupBlob == null && HiiScan.ScanForms(rom).Count > 0)
        {
            setupBlob = (byte[])rom.Clone();
            setupSecOff = -1;
            setupBlobOff = 0;
            sourceDesc = "Phoenix SCT Raw HII";
        }

        if (setupBlob == null) return null;

        var spkgs = HiiScan.ScanStrings(setupBlob);
        var fpkgs = HiiScan.ScanForms(setupBlob);
        if (fpkgs.Count == 0) return null;

        var nvram = NvramDefaultsStore.ScanRom(rom, walker);
        return new UefiSetupModel(
            FirmwareFamily.UefiPhoenixSct,
            sourceDesc,
            setupBlob,
            setupSecOff,
            setupBlobOff,
            null,
            spkgs,
            fpkgs,
            nvramDefaults: nvram);
    }

    private static int FindAscii(byte[] buf, byte[] pat)
    {
        for (int i = 0; i + pat.Length <= buf.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < pat.Length; j++)
                if (buf[i + j] != pat[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }
}
