using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Microcode;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>Classification verdicts for the Clevo NH5x Zen 3 hybrid audit (report-only).</summary>
internal enum ClevoZen3Verdict
{
    Unknown = 0,
    HybridZen3Ready = 1,
    BaseOnlyE22 = 2,
    E20StockBlocked = 3,
}

/// <summary>One pass/miss check of the hybrid-v11.x checklist.</summary>
internal sealed class ClevoZen3Check
{
    public required string Name { get; init; }
    public required bool Passed { get; init; }
    public string Detail { get; init; } = "";
    /// <summary>Compact label used in the "Missing for the hybrid" list (falls back to <see cref="Name"/>).</summary>
    public string ShortName { get; init; } = "";

    public string MissingLabel => string.IsNullOrEmpty(ShortName) ? Name : ShortName;
    public string Line => $"[{(Passed ? "PASS" : "MISS")}] {Name}{(string.IsNullOrEmpty(Detail) ? "" : " — " + Detail)}";
}

/// <summary>
/// Full signal inventory + verdict for one image. Everything is collected defensively: an odd or
/// truncated image yields fewer signals, never an exception.
/// </summary>
internal sealed class ClevoZen3AuditReport
{
    public bool IsApplicable { get; set; }
    public string RejectReason { get; set; } = "";

    /// <summary>Firmware board string ($BVDT$ / Insyde board name) when parseable.</summary>
    public string BoardName { get; set; } = "";
    /// <summary>Firmware version string ($BVDT$ version) when parseable.</summary>
    public string BiosVersion { get; set; } = "";
    public List<string> BoardTokens { get; } = new();

    public List<uint> CpuIds { get; } = new();
    public bool HasVermeer { get; set; }
    public bool HasCezanne { get; set; }

    /// <summary>FFS file GUIDs collected from the image tree plus the decoded PEI firmware volume.</summary>
    public HashSet<Guid> Guids { get; set; } = new();

    public int TreeFiles { get; set; }
    public int PeiFiles { get; set; }
    public int AcpiTables { get; set; }
    public int DsdtCount { get; set; }
    public bool NvdPegTbTable { get; set; }
    public int PtBlobs { get; set; }
    public int Psp3306AMarkers { get; set; }

    public bool E20Dmi { get; set; }
    public bool E22Dmi { get; set; }

    public ClevoZen3Verdict Verdict { get; set; } = ClevoZen3Verdict.Unknown;
    public string Explanation { get; set; } = "";
    public List<ClevoZen3Check> Checks { get; } = new();
    public List<string> Missing { get; } = new();
    public List<string> InfoLines { get; } = new();

    public int PassedCount => Checks.Count(c => c.Passed);

    public string VerdictLabel => Verdict switch
    {
        ClevoZen3Verdict.HybridZen3Ready => "HYBRID / ZEN3-READY",
        ClevoZen3Verdict.BaseOnlyE22 => "BASE-ONLY (E22 stock)",
        ClevoZen3Verdict.E20StockBlocked => "E20 STOCK / BLOCKED",
        _ => "UNKNOWN NH5x VARIANT",
    };

    /// <summary>One-line report summary: verdict label, explanation, missing items, checklist tally.</summary>
    public string SummaryLine()
    {
        var sb = new StringBuilder();
        sb.Append(VerdictLabel).Append(" — ").Append(Explanation);
        if (Missing.Count > 0)
            sb.Append(" Missing: ").Append(string.Join("; ", Missing)).Append('.');
        sb.Append($" Checklist: {PassedCount}/{Checks.Count} hybrid checks passed.");
        return sb.ToString();
    }
}

/// <summary>
/// Read-only classifier for AMD Clevo NH5x-class firmware (NH50Ax / XMG APEX 15 E20 on B450,
/// NH5xVR / APEX 15 MAX E22 on B550, and the v11.x "hybrid" that puts the B450 FCH driver pack onto the
/// E22 base). Signals are pure module-GUID presence/absence in the FV tree (plus the zlib-compressed
/// PEI volume inside the AMD BIOS Reset Image 0x62 region), the AMD microcode CPUID set, the DSDT /
/// SSDT ACPI tables and the DMI board strings. No ASL parsing and no writes.
/// See research/xmg-apex15-zen3-hybrid-v11.3-teardown.md §4 and §6.
/// </summary>
internal static class ClevoZen3Audit
{
    // B450 (FchPromontory) PEI pack present in the hybrid + E20 stock (PEI volume only — 0x62 region).
    public static readonly (Guid Guid, string Name)[] B450Pei =
    [
        (new("53070378-119a-4836-77bd-893c824aceb2"), "FchPromontoryXhciPei"),
        (new("2885e4ae-09a5-4ec8-a908-60c4e4a92bac"), "FchPromontoryGpioPei"),
        (new("3eceb3c6-1b1c-4729-9c62-33dd81d65dde"), "FchPromontoryCbsPei"),
    ];

    // B450 (FchPromontory) DXE/SMM pack present in the hybrid + E20 stock (DXE volume).
    public static readonly (Guid Guid, string Name)[] B450Dxe =
    [
        (new("ba26c482-c1de-4b97-a8bd-160dfdb984ac"), "FchPromontoryGpioDxe"),
        (new("84fb407d-d076-4ddd-871f-33373a26babb"), "FchPromontorySsdt"),
        (new("f7dfdecf-9c36-4d43-85a4-6d92dafc3477"), "FchPromontoryGpioSmmInit"),
        (new("4220ab9b-1730-49c5-a89f-b471cf43b221"), "FchPromontorySmmInit"),
    ];

    // B550 (FchPromontoryPlus) PEI + DXE/SMM pack — E22 stock only; must be absent on the hybrid.
    public static readonly (Guid Guid, string Name)[] B550Plus =
    [
        (new("eab17499-7b0c-459c-bd4a-772cff1b80a8"), "FchPromontoryPlusPei"),
        (new("d93c3649-69a5-43c7-8cd3-49d41772453a"), "FchPromontoryPlusGpioPei"),
        (new("04688d96-3468-4d52-9727-357b9aed6727"), "FchPromontoryPlusCbsPei"),
        (new("02049744-32d9-4338-cccb-fdc42c836f9c"), "FchPromontoryPlusDxe"),
        (new("ff0e5c5a-fa43-4593-be3f-9d902e0359a6"), "FchPromontoryPlusGpioDxe"),
        (new("baa1b6ef-f6b3-46df-bde6-40cd666f04ec"), "FchPromontoryPlusSsdt"),
        (new("9eeda353-2930-46cb-a023-03e4e358a90c"), "FchPromontoryPlusSmmInit"),
        (new("905064e0-f09a-4fcd-8780-3f10d8f0126c"), "FchPromontoryPlusGpioSmmInit"),
    ];

    public static readonly Guid ClevoDgpuGuid = new("f075c192-0345-468d-bc00-44a3f17e35a8");
    public static readonly Guid DsdtFreeformGuid1 = new("b510d76f-252f-4f0d-9ead-21f3f3562d5f");
    public static readonly Guid DsdtFreeformGuid2 = new("2f970686-d025-42f8-b245-76513af1bbde");
    public static readonly Guid NvdPegTbSsdtGuid = new("a761fee1-3847-4315-b74b-065762ba1bf5");

    /// <summary>All-FF PAD-file name GUID (FFS padding files carry no module identity).</summary>
    private static readonly Guid PadFileGuid = new("ffffffff-ffff-ffff-ffff-ffffffffffff");

    /// <summary>Board-id strings that identify an NH5x-class Clevo chassis image.</summary>
    public static readonly string[] BoardIdTokens = ["NH5xAx", "NH5xVx", "NH50Ax", "NH5xVR"];

    public const string E20DmiString = "XMG_APEX15_XAP15E20";
    public const string E22DmiString = "XMG APEX 15 MAX (E22)";

    public const string RejectNotAmd =
        "Not an AMD platform image: no AMD EFS / $PSP directory found — this audit covers AMD Clevo NH5x-class firmware only (NH50Ax/E20, NH5xVR/E22 and the v11.x hybrid).";

    public const string RejectNotNh5x =
        "AMD image, but none of the Clevo NH5x board-id strings (NH5xAx / NH5xVx / NH50Ax / NH5xVR) was found — not an NH5x-class chassis image (AM5, desktop AM4 and other AMD boards are out of scope).";

    // ---------------------------------------------------------------- public entry

    public static ClevoZen3AuditReport Analyse(IFirmwareImage? image)
    {
        var rep = new ClevoZen3AuditReport();
        if (image == null)
        {
            rep.RejectReason = "No firmware image loaded.";
            return rep;
        }

        byte[] rom = image.RawBytes ?? Array.Empty<byte>();

        // -------- gate 1: AMD platform (EFS/PSP directory or AMD EFS region)
        bool hasAmdEfs = false;
        try
        {
            hasAmdEfs = image.Regions.Any(r =>
                r.Kind == FlashRegionKind.AmdEfs
                || (!string.IsNullOrEmpty(r.Name) && r.Name.Contains("AMD EFS", StringComparison.OrdinalIgnoreCase)));
            if (!hasAmdEfs) hasAmdEfs = AmdEfsParser.TryParse(rom, out _);
        }
        catch
        {
            // defensive: an unparseable container simply fails the gate
        }

        if (!hasAmdEfs)
        {
            rep.RejectReason = RejectNotAmd;
            return rep;
        }

        // -------- gate 2: NH5x-class board id string anywhere in the image
        try
        {
            foreach (string token in BoardIdTokens)
                if (TokenPresent(rom, token)) rep.BoardTokens.Add(token);
        }
        catch
        {
            // defensive
        }

        if (rep.BoardTokens.Count == 0)
        {
            rep.RejectReason = RejectNotNh5x;
            return rep;
        }

        rep.IsApplicable = true;

        try { CollectBoardInfo(image, rep); } catch { }
        try { CollectGuids(image, rep); } catch { }
        try { CollectMicrocodes(image, rep); } catch { }
        try { CollectAcpi(image, rep); } catch { }
        try { CollectDmiAndPsp(rom, rep); } catch { }

        BuildChecks(rep);
        Settle(rep);
        return rep;
    }

    /// <summary>
    /// Builds the checklist and settles the verdict from the signals already present on
    /// <paramref name="rep"/> (used by <see cref="Analyse"/> and by signal-level tests).
    /// </summary>
    internal static void Evaluate(ClevoZen3AuditReport rep)
    {
        rep.Checks.Clear();
        rep.Missing.Clear();
        rep.Verdict = ClevoZen3Verdict.Unknown;
        rep.Explanation = "";
        BuildChecks(rep);
        Settle(rep);
    }

    // ---------------------------------------------------------------- signal collection

    private static void CollectBoardInfo(IFirmwareImage image, ClevoZen3AuditReport rep)
    {
        if (image is UefiFirmwareImage uefi && uefi.InsydeBvdt != null)
        {
            rep.BoardName = uefi.InsydeBvdt.BoardName ?? "";
            rep.BiosVersion = uefi.InsydeBvdt.BiosVersion ?? "";
        }
        if (string.IsNullOrEmpty(rep.BoardName))
            rep.BoardName = rep.BoardTokens.FirstOrDefault(t => t is "NH50Ax" or "NH5xVx" or "NH5xAx") ?? "";
        if (string.IsNullOrEmpty(rep.BiosVersion))
        {
            // Fall back to the plain ASCII version strings carried by the Insyde version table.
            foreach (string v in new[] { "1.07.11", "1.07.07", "1.09.A" })
            {
                if (TokenPresent(image.RawBytes, v)) { rep.BiosVersion = v; break; }
            }
        }
    }

    private static void CollectGuids(IFirmwareImage image, ClevoZen3AuditReport rep)
    {
        var guids = new HashSet<Guid>();

        void Walk(FirmwareNode? node, int depth)
        {
            if (node == null || depth > 48) return;
            if (node.Kind == FirmwareNodeKind.FfsFile && node.FileGuid is Guid g
                && g != Guid.Empty && g != PadFileGuid)
            {
                if (guids.Add(g)) rep.TreeFiles++;
            }
            foreach (var child in node.Children) Walk(child, depth + 1);
        }

        Walk(image.RootNode, 0);

        // The PEI firmware volume is not an FV section: it is a zlib stream inside the AMD BIOS Reset
        // Image (0x62) directory entry and is therefore not part of the image tree. Decode it directly.
        foreach (var region in image.Regions)
        {
            if (string.IsNullOrEmpty(region.Name)
                || !region.Name.Contains("BIOS Reset Image", StringComparison.OrdinalIgnoreCase)) continue;
            byte[]? fv = TryDecodeResetImage(image.RawBytes, region.Offset, region.Length);
            if (fv == null) continue;
            var (vol, _) = FfWalker.WalkInnerFv(fv, NextModsHelpers.CodecsOf(image), eagerDecode: false);
            if (vol == null || vol.Files.Count == 0) continue;
            int added = 0;
            foreach (var f in vol.Files)
            {
                if (f.ParsedGuid == Guid.Empty || f.ParsedGuid == PadFileGuid) continue;
                if (guids.Add(f.ParsedGuid)) added++;
            }
            rep.PeiFiles += added;
            rep.InfoLines.Add(
                $"PEI firmware volume decoded from '{region.Name}' @0x{region.Offset:X8}: {vol.Files.Count} FFS file(s) scanned, {added} new GUID(s) added to the inventory.");
            break;
        }

        rep.Guids = guids;
    }

    private static void CollectMicrocodes(IFirmwareImage image, ClevoZen3AuditReport rep)
    {
        IReadOnlyList<MicrocodeEntry> entries;
        if (image is UefiFirmwareImage uefi)
            entries = uefi.MicrocodeEngine.Amd.Scan(uefi);
        else
            entries = new AmdMicrocodeEngine().ScanBytes(image.RawBytes);

        foreach (var e in entries)
        {
            var covered = e.CoveredCpuIds is { Length: > 0 } ? e.CoveredCpuIds : new[] { e.PrimaryCpuId };
            foreach (uint id in covered)
                if (id != 0 && !rep.CpuIds.Contains(id)) rep.CpuIds.Add(id);
        }

        rep.HasVermeer = rep.CpuIds.Any(c => c is 0xA210u or 0xA212u or 0xA200u);
        rep.HasCezanne = rep.CpuIds.Contains(0xA500u);
    }

    private static void CollectAcpi(IFirmwareImage image, ClevoZen3AuditReport rep)
    {
        foreach (var buf in NextModsHelpers.CollectScannableBuffers(image))
        {
            foreach (var t in AcpiTableParser.ScanTables(buf.Buffer))
            {
                rep.AcpiTables++;
                if (t.Signature.Equals("DSDT", StringComparison.Ordinal)) rep.DsdtCount++;
                if (t.Signature.Equals("SSDT", StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(t.OemTableId)
                    && t.OemTableId.Contains("NvdPegTb", StringComparison.OrdinalIgnoreCase))
                    rep.NvdPegTbTable = true;
            }
        }
    }

    private static void CollectDmiAndPsp(byte[] rom, ClevoZen3AuditReport rep)
    {
        rep.E20Dmi = TokenPresent(rom, E20DmiString);
        rep.E22Dmi = TokenPresent(rom, E22DmiString);

        rep.PtBlobs = CountOccurrences(rom, Encoding.ASCII.GetBytes("_PT_"));
        rep.Psp3306AMarkers = CountOccurrences(rom, Encoding.ASCII.GetBytes("3306A_FW"))
                              + CountOccurrences(rom, Encoding.ASCII.GetBytes("3306A_RCFG"));

        rep.InfoLines.Add(
            $"PSP _PT_ firmware blobs in the raw image: {rep.PtBlobs} (3306A firmware marker strings: {rep.Psp3306AMarkers}).");
        rep.InfoLines.Add(
            $"ACPI tables scanned: {rep.AcpiTables} (DSDT {rep.DsdtCount}; SSDT OEM table 'NvdPegTb' {(rep.NvdPegTbTable ? "found" : "not found")}).");
    }

    // ---------------------------------------------------------------- checklist + verdict

    private static string Presence((Guid Guid, string Name)[] set, HashSet<Guid> guids) =>
        string.Join(", ", set.Select(x => $"{x.Guid} {x.Name}={(guids.Contains(x.Guid) ? "present" : "absent")}"));

    internal static void BuildChecks(ClevoZen3AuditReport rep)
    {
        var guids = rep.Guids;
        string cpuText = rep.CpuIds.Count == 0 ? "(none)" : string.Join(", ", rep.CpuIds.Select(c => $"0x{c:X4}"));

        rep.Checks.Add(new ClevoZen3Check
        {
            Name = "B450 FCH PEI pack (3 modules)",
            ShortName = "B450 FCH PEI pack (3 modules)",
            Passed = B450Pei.All(x => guids.Contains(x.Guid)),
            Detail = Presence(B450Pei, guids),
        });

        rep.Checks.Add(new ClevoZen3Check
        {
            Name = "B450 FCH DXE/SMM pack (4 modules)",
            ShortName = "B450 FCH DXE/SMM pack (4 modules)",
            Passed = B450Dxe.All(x => guids.Contains(x.Guid)),
            Detail = Presence(B450Dxe, guids),
        });

        var b550Present = B550Plus.Where(x => guids.Contains(x.Guid)).ToArray();
        rep.Checks.Add(new ClevoZen3Check
        {
            Name = "B550 FCH pack absent (8 modules)",
            ShortName = "B550 FchPromontoryPlus pack still present",
            Passed = b550Present.Length == 0,
            Detail = b550Present.Length == 0
                ? "all 8 FchPromontoryPlus GUIDs absent: " + string.Join(", ", B550Plus.Select(x => $"{x.Guid} {x.Name}"))
                : "still present: " + string.Join(", ", b550Present.Select(x => $"{x.Guid} {x.Name}")),
        });

        rep.Checks.Add(new ClevoZen3Check
        {
            Name = $"ClevoDGPU {ClevoDgpuGuid} present",
            ShortName = $"ClevoDGPU {ClevoDgpuGuid} (E20 dGPU module)",
            Passed = guids.Contains(ClevoDgpuGuid),
            Detail = guids.Contains(ClevoDgpuGuid) ? "E20 dGPU ACPI/driver module present" : "E20 dGPU module absent",
        });

        rep.Checks.Add(new ClevoZen3Check
        {
            Name = "Vermeer microcodes (0xA210 / 0xA212 / 0xA200)",
            ShortName = "Vermeer microcodes (0xA210 / 0xA212 / 0xA200)",
            Passed = rep.HasVermeer,
            Detail = $"AMD CPUID set [{cpuText}]",
        });

        rep.Checks.Add(new ClevoZen3Check
        {
            Name = "Cezanne microcode (0xA500)",
            ShortName = "Cezanne microcode (0xA500)",
            Passed = rep.HasCezanne,
            Detail = rep.HasCezanne ? "0xA500 present" : $"0xA500 absent from set [{cpuText}]",
        });

        bool dsdtGuid1 = guids.Contains(DsdtFreeformGuid1);
        bool dsdtGuid2 = guids.Contains(DsdtFreeformGuid2);
        rep.Checks.Add(new ClevoZen3Check
        {
            Name = "Dual DSDT (>=2 DSDT ACPI tables, or freeform GUIDs b510d76f-252f-4f0d-9ead-21f3f3562d5f & 2f970686-d025-42f8-b245-76513af1bbde)",
            ShortName = "Dual DSDT (b510d76f-252f-4f0d-9ead-21f3f3562d5f & 2f970686-d025-42f8-b245-76513af1bbde / 2 DSDT tables)",
            Passed = rep.DsdtCount >= 2 || (dsdtGuid1 && dsdtGuid2),
            Detail = $"{rep.DsdtCount} DSDT table(s) in the ACPI scan; freeform {DsdtFreeformGuid1}={(dsdtGuid1 ? "present" : "absent")}, {DsdtFreeformGuid2}={(dsdtGuid2 ? "present" : "absent")}",
        });

        bool nvdGuid = guids.Contains(NvdPegTbSsdtGuid);
        rep.Checks.Add(new ClevoZen3Check
        {
            Name = $"SSDT NvdPegTb freeform {NvdPegTbSsdtGuid} present",
            ShortName = $"SSDT NvdPegTb {NvdPegTbSsdtGuid}",
            Passed = nvdGuid || rep.NvdPegTbTable,
            Detail = $"freeform GUID={(nvdGuid ? "present" : "absent")}; ACPI SSDT OEM table 'NvdPegTb'={(rep.NvdPegTbTable ? "present" : "absent")}",
        });

        rep.Checks.Add(new ClevoZen3Check
        {
            Name = $"DMI board string {E20DmiString} present",
            ShortName = $"DMI board string {E20DmiString} (E20)",
            Passed = rep.E20Dmi,
            Detail = $"{E20DmiString}={(rep.E20Dmi ? "present" : "absent")} (E20 board string); {E22DmiString}={(rep.E22Dmi ? "present" : "absent")} (E22 board string)",
        });
    }

    internal static void Settle(ClevoZen3AuditReport rep)
    {
        bool allHybrid = rep.Checks.Count > 0 && rep.Checks.All(c => c.Passed);
        var b550Check = rep.Checks.FirstOrDefault(c => c.Name.StartsWith("B550 FCH pack absent", StringComparison.Ordinal));
        bool b550Present = b550Check != null && !b550Check.Passed;
        bool zen3Microcodes = rep.HasVermeer && rep.HasCezanne;

        bool looksE20 = string.Equals(rep.BoardName, "NH50Ax", StringComparison.OrdinalIgnoreCase)
                        || rep.BoardTokens.Contains("NH50Ax")
                        || rep.BiosVersion.Contains("1.07.07", StringComparison.OrdinalIgnoreCase);

        if (allHybrid)
        {
            rep.Verdict = ClevoZen3Verdict.HybridZen3Ready;
            rep.Explanation =
                "E22 (NH5xVR, B550) base firmware + B450 FCH PEI/DXE/SMM driver pack + E20 board glue " +
                "(ClevoDGPU, dual DSDT, NvdPegTb SSDT, E20 DMI). The PI V2 AGESA base and the Vermeer/Cezanne " +
                "microcodes are kept, so Ryzen 5000 (Vermeer) and 5000G (Cezanne) parts can POST on the NH5xAx B450 board.";
            return;
        }

        if (zen3Microcodes && b550Present)
        {
            rep.Verdict = ClevoZen3Verdict.BaseOnlyE22;
            rep.Explanation =
                "E22 (NH5xVR, B550) stock base: it has the PI V2 AGESA and Vermeer/Cezanne microcodes, but still " +
                "carries the B550 FchPromontoryPlus FCH drivers and the E22 DSDT/board strings — not E20-bootable.";
            foreach (var c in rep.Checks.Where(c => !c.Passed && !ReferenceEquals(c, b550Check)))
                rep.Missing.Add(c.MissingLabel);
            return;
        }

        if ((!rep.HasVermeer && !rep.HasCezanne) || looksE20)
        {
            rep.Verdict = ClevoZen3Verdict.E20StockBlocked;
            rep.Explanation =
                "NH50Ax (E20) stock image on AGESA Combo PI V1: the microcode set has no Vermeer " +
                "(0xA210/0xA212/0xA200) or Cezanne (0xA500) CPUID, and Combo PI V1 cannot bring up Ryzen 5000. " +
                "The hybrid image is needed and must be flashed with an SPI programmer (keep a full stock backup).";
            return;
        }

        rep.Verdict = ClevoZen3Verdict.Unknown;
        rep.Explanation =
            "NH5x-class Clevo image that matches neither the E20 stock, the E22 base nor the v11.x hybrid " +
            "module/microcode pattern — review the checklist items below.";
        rep.Missing.AddRange(rep.Checks.Where(c => !c.Passed).Select(c => c.MissingLabel));
    }

    // ---------------------------------------------------------------- byte helpers

    /// <summary>True when <paramref name="token"/> occurs as ASCII or UTF-16LE anywhere in <paramref name="rom"/>.</summary>
    internal static bool TokenPresent(byte[] rom, string token)
    {
        if (rom.Length == 0 || string.IsNullOrEmpty(token)) return false;
        if (rom.AsSpan().IndexOf(Encoding.ASCII.GetBytes(token)) >= 0) return true;
        return rom.AsSpan().IndexOf(Encoding.Unicode.GetBytes(token)) >= 0;
    }

    internal static int CountOccurrences(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length) return 0;
        int count = 0, pos = 0;
        while (pos <= haystack.Length - needle.Length)
        {
            int idx = haystack.AsSpan(pos).IndexOf(needle);
            if (idx < 0) break;
            count++;
            pos += idx + needle.Length;
        }
        return count;
    }

    /// <summary>
    /// Decodes the PEI firmware volume stored as a zlib stream inside an "AMD BIOS Reset Image (0x62)"
    /// region: a 0x100-byte wrapper header (compressed length dword at +0x14) followed by the stream.
    /// Returns the inflated firmware-volume bytes when the FV signature is present at +0x28, else null.
    /// </summary>
    internal static byte[]? TryDecodeResetImage(byte[] rom, int regionOffset, int regionLength)
    {
        if (rom == null || rom.Length < 0x100 || regionOffset < 0 || regionLength < 0x200) return null;
        long endLong = Math.Min((long)rom.Length, (long)regionOffset + regionLength);
        if (endLong - regionOffset < 0x200) return null;
        int end = (int)endLong;
        int payloadStart = regionOffset + 0x100;
        if (payloadStart + 0x40 > end) return null;

        byte[]? inflated = TryInflate(rom, payloadStart, end - payloadStart);
        if (inflated != null) return inflated;

        // Wrapper header layout drift: probe a short window for a zlib stream header.
        int probeEnd = Math.Min(end - 2, payloadStart + 0x200);
        for (int probe = payloadStart; probe < probeEnd; probe++)
        {
            if (rom[probe] != 0x78) continue;
            if (rom[probe + 1] is not (0x01 or 0x5E or 0x9C or 0xDA)) continue;
            inflated = TryInflate(rom, probe, end - probe);
            if (inflated != null) return inflated;
        }
        return null;
    }

    private const int MaxInflatedBytes = 0x2000000; // 32 MB guard

    private static byte[]? TryInflate(byte[] rom, int offset, int length)
    {
        if (offset < 0 || length < 2 || offset + length > rom.Length) return null;
        try
        {
            using var src = new MemoryStream(rom, offset, length, writable: false);
            using var zs = new ZLibStream(src, CompressionMode.Decompress);
            using var dst = new MemoryStream();
            byte[] buf = new byte[0x10000];
            int total = 0, n;
            while ((n = zs.Read(buf, 0, buf.Length)) > 0)
            {
                total += n;
                if (total > MaxInflatedBytes) return null;
                dst.Write(buf, 0, n);
            }
            if (total < 0x48) return null;
            byte[] outBytes = dst.ToArray();
            if (BinaryPrimitives.ReadUInt32LittleEndian(outBytes.AsSpan(0x28, 4)) != UefiGuids.FvSignature) return null;
            return outBytes;
        }
        catch
        {
            return null;
        }
    }
}
