using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Vendors;

/// <summary>
/// Parsed InsydeH2O $BVDT$ (BIOS Version Data Table) metadata.
/// </summary>
public sealed class InsydeBvdtInfo
{
    public int Offset { get; init; }
    public int SectionOffset { get; init; } = -1;
    public string Signature { get; init; } = "$BVDT$";
    public string KernelVersion { get; init; } = "";
    public string BiosVersion { get; init; } = "";
    public string BoardName { get; init; } = "";
    public List<string> ExtractedStrings { get; } = new();
}

/// <summary>
/// Candidate PE32 Advanced/Power tab lock site detected in InsydeH2O SetupUtility (FE3542FE).
/// </summary>
public sealed class InsydeTabLockSite
{
    public int SectionOffset { get; init; } = -1;
    public int OffsetInBuffer { get; init; }
    public byte[] OriginalBytes { get; init; } = Array.Empty<byte>();
    public byte[] PatchedBytes { get; init; } = Array.Empty<byte>();
    public string Description { get; init; } = "";
}

/// <summary>
/// InsydeH2O vendor adapter (Acer, HP Consumer, Lenovo IdeaPad/Legion, Toshiba, Framework):
/// extracts $BVDT$ metadata, scans $VSS NVRAM stores, discovers SetupUtility (FE3542FE) HII/IFR,
/// and scans/patches PE32 Advanced/Power tab lock patterns.
/// </summary>
public static class InsydeH2OAdapter
{
    private static readonly byte[] BvdtUpper = "$BVDT$"u8.ToArray();
    private static readonly byte[] BvdtLower = "$bvdt$"u8.ToArray();

    public static InsydeBvdtInfo? FindBvdt(byte[] rom, FfWalker? walker = null)
    {
        var raw = ScanBvdtBuffer(rom, sectionOffset: -1);
        if (raw != null) return raw;

        if (walker != null)
        {
            foreach (var v in walker.Vols)
                foreach (var f in v.Files)
                    foreach (var s in f.Sections)
                    {
                        byte[]? dec = walker.EnsureDecoded(s);
                        if (dec == null) continue;
                        var hit = ScanBvdtBuffer(dec, s.Off);
                        if (hit != null) return hit;
                    }
        }
        return null;
    }

    private static InsydeBvdtInfo? ScanBvdtBuffer(byte[] buf, int sectionOffset)
    {
        int idx = IndexOfSignature(buf, BvdtUpper);
        string sig = "$BVDT$";
        if (idx < 0) { idx = IndexOfSignature(buf, BvdtLower); sig = "$bvdt$"; }
        if (idx < 0) return null;

        int windowEnd = Math.Min(buf.Length, idx + 512);
        var strings = ExtractReadableStrings(buf, idx + 6, windowEnd);

        string kernelVer = "";
        if (idx + 0x10 <= buf.Length)
        {
            // Common Insyde $BVDT$ stores BCD/numeric kernel version bytes near +0x0A..+0x0E or ASCII strings
            kernelVer = strings.FirstOrDefault(s => s.Contains('.') && s.Length >= 4 && char.IsDigit(s[0])) ?? "";
        }
        string biosVer = strings.FirstOrDefault(s => s.StartsWith("V", StringComparison.OrdinalIgnoreCase) || s.StartsWith("F.", StringComparison.OrdinalIgnoreCase) || (s != kernelVer && s.Any(char.IsDigit))) ?? "";
        string boardName = strings.FirstOrDefault(s => s != kernelVer && s != biosVer && s.Length >= 3) ?? "";

        var info = new InsydeBvdtInfo
        {
            Offset = idx,
            SectionOffset = sectionOffset,
            Signature = sig,
            KernelVersion = kernelVer,
            BiosVersion = biosVer,
            BoardName = boardName,
        };
        info.ExtractedStrings.AddRange(strings);
        return info;
    }

    public static UefiSetupModel? DiscoverSetup(byte[] rom, FfWalker walker, CodecRegistry codecs)
    {
        byte[]? setupBlob = null;
        int setupSecOff = -1;
        int setupBlobOff = 0;
        string sourceDesc = "";
        List<StringPackageRec>? boundAllStrings = null;
        List<FormPackageRec>? boundAllForms = null;

        // 1. Multi-module per-FFS HII discovery inside compressed inner FVs:
        //    InsydeH2O splits Setup across SetupUtility (FE3542FE: Main/Advanced/Security/Power/Boot/Exit)
        //    AND companion DXE drivers (CbsSetupDxeSSP = AMD CBS, AmdPbsSetupDxe = AMD PBS, AodDxe,
        //    SecureBootMgrDxe, BootMaintDxe, RAIDXpert2, etc.) inside the same compressed DXE FV.
        //    Scanning per FFS file binds each FormPackage to its OWN module's en-US StringPackage
        //    (preventing Shell/BdsDxe string packages from hijacking Setup labels!) while keeping all
        //    offsets native to the single enclosing decompressed FV for safe FfRebuilder write-back.
        int bestModuleForms = 0;
        foreach (var v in walker.Vols)
            foreach (var f in v.Files)
                foreach (var s in f.Sections)
                {
                    byte[]? dec = walker.EnsureDecoded(s);
                    if (dec == null) continue;
                    var (ivol, _) = walker.GetOrWalkInnerFv(s);
                    if (ivol == null || ivol.Files.Count == 0) continue;

                    var modEntries = new List<(FfFile File, List<FormPackageRec> Forms, List<StringPackageRec> Strings)>();
                    int totalFormPkgs = 0;
                    foreach (var mf in ivol.Files)
                    {
                        int mfStart = mf.Off;
                        int mfEnd = Math.Min(dec.Length, mf.Off + (int)mf.Size);
                        if (mfStart < 0 || mfEnd - mfStart < 16) continue;

                        var mForms = HiiScan.ScanForms(dec, mfStart, mfEnd);
                        if (mForms.Count == 0) continue;

                        var mStrings = HiiScan.ScanStrings(dec, mfStart, mfEnd);
                        string modName = !string.IsNullOrEmpty(mf.UiName) ? mf.UiName : mf.Guid[..8];
                        foreach (var fp in mForms)
                        {
                            fp.ModuleName = modName;
                            fp.BoundStrings = HiiScan.BindBestStringPackage(fp, mStrings);
                        }
                        modEntries.Add((mf, mForms, mStrings));
                        totalFormPkgs += mForms.Count;
                    }

                    if (totalFormPkgs > bestModuleForms)
                    {
                        bestModuleForms = totalFormPkgs;
                        // Order SetupUtility (FE3542FE) FIRST, then AMD CBS/PBS/AOD/OEM Setup, then other modules
                        var ordered = modEntries
                            .OrderBy(e => InsydeModulePriority(e.File))
                            .ThenBy(e => e.File.Off)
                            .ToList();

                        var allF = new List<FormPackageRec>();
                        var allS = new List<StringPackageRec>();
                        foreach (var e in ordered)
                        {
                            // Inside SetupUtility, order Main -> Advanced -> Security -> Power -> Boot -> Exit -> others
                            var formsOrdered = e.File.Guid.StartsWith(UefiGuids.InsydeSetupGuidPrefix, StringComparison.OrdinalIgnoreCase)
                                ? e.Forms.OrderBy(SetupUtilityFormSetOrder).ThenBy(fp => fp.Offset).ToList()
                                : e.Forms;
                            allF.AddRange(formsOrdered);
                            allS.AddRange(e.Strings);
                        }

                        setupBlob = (byte[])dec.Clone();
                        setupSecOff = s.Off;
                        setupBlobOff = 0;
                        boundAllForms = allF;
                        boundAllStrings = allS;
                        sourceDesc = $"InsydeH2O Multi-Module HII ({ordered.Count} modules, {allF.Count} FormSets) sec 0x{s.Off:X8}";
                    }
                }

        // 2. Uncompressed outer FV check (e.g. single-FV or raw SetupUtility FE3542FE)
        if (setupBlob == null)
        {
            foreach (var v in walker.Vols)
                foreach (var f in v.Files)
                {
                    if (f.Guid.StartsWith(UefiGuids.InsydeSetupGuidPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        byte[] carved = HexUtil.Slice(rom, f.Off, (int)f.Size);
                        var mForms = HiiScan.ScanForms(carved);
                        if (mForms.Count > 0)
                        {
                            var mStrings = HiiScan.ScanStrings(carved);
                            string modName = !string.IsNullOrEmpty(f.UiName) ? f.UiName : "SetupUtility";
                            foreach (var fp in mForms)
                            {
                                fp.ModuleName = modName;
                                fp.BoundStrings = HiiScan.BindBestStringPackage(fp, mStrings);
                            }
                            setupBlob = carved;
                            setupSecOff = -1;
                            setupBlobOff = f.Off;
                            boundAllForms = mForms;
                            boundAllStrings = mStrings;
                            sourceDesc = $"InsydeH2O SetupUtility {f.Guid} raw FFS @0x{f.Off:X8}";
                            break;
                        }
                    }
                }
        }

        // 3. Fallback: scan most-HII decoded section or raw ROM
        if (setupBlob == null)
        {
            int best = 0;
            foreach (var v in walker.Vols)
                foreach (var f in v.Files)
                    foreach (var s in f.Sections)
                    {
                        if (s.Decoded == null) continue;
                        int cnt = HiiScan.ScanForms(s.Decoded).Count;
                        if (cnt > best)
                        {
                            best = cnt;
                            setupBlob = (byte[])s.Decoded.Clone();
                            setupSecOff = s.Off;
                            setupBlobOff = 0;
                            sourceDesc = $"InsydeH2O HII {f.Guid} sec 0x{s.Off:X8}";
                        }
                    }
        }

        if (setupBlob == null && HiiScan.ScanForms(rom).Count > 0)
        {
            setupBlob = (byte[])rom.Clone();
            setupSecOff = -1;
            setupBlobOff = 0;
            sourceDesc = "InsydeH2O Raw HII";
        }

        if (setupBlob == null) return null;

        var spkgs = boundAllStrings ?? HiiScan.ScanStrings(setupBlob);
        var fpkgs = boundAllForms ?? HiiScan.ScanForms(setupBlob);
        if (fpkgs.Count == 0) return null;

        var nvram = NvramDefaultsStore.ScanRom(rom, walker);
        return new UefiSetupModel(
            FirmwareFamily.UefiInsydeH2O,
            sourceDesc,
            setupBlob,
            setupSecOff,
            setupBlobOff,
            null,
            spkgs,
            fpkgs,
            nvramDefaults: nvram);
    }

    private static int InsydeModulePriority(FfFile f)
    {
        if (f.Guid.StartsWith(UefiGuids.InsydeSetupGuidPrefix, StringComparison.OrdinalIgnoreCase)) return 0;
        string n = f.UiName ?? "";
        if (n.Contains("SetupUtility", StringComparison.OrdinalIgnoreCase)) return 1;
        if (n.Contains("CbsSetup", StringComparison.OrdinalIgnoreCase)) return 2;
        if (n.Contains("AmdPbs", StringComparison.OrdinalIgnoreCase)) return 3;
        if (n.Contains("Aod", StringComparison.OrdinalIgnoreCase)) return 4;
        if (n.Contains("Clevo", StringComparison.OrdinalIgnoreCase) || n.Contains("Oem", StringComparison.OrdinalIgnoreCase)) return 5;
        if (n.Contains("SecureBoot", StringComparison.OrdinalIgnoreCase)) return 6;
        if (n.Contains("BootMaint", StringComparison.OrdinalIgnoreCase) || n.Contains("BootManager", StringComparison.OrdinalIgnoreCase)) return 7;
        if (n.Contains("RAID", StringComparison.OrdinalIgnoreCase)) return 8;
        return 10;
    }

    private static int SetupUtilityFormSetOrder(FormPackageRec fp)
    {
        var fso = fp.Ops.FirstOrDefault(o => o.Code == 0x0E);
        if (fso?.F?.FsTitle is ushort tid && fp.BoundStrings != null && fp.BoundStrings.Map.TryGetValue(tid, out var title))
        {
            if (title.Equals("Main", StringComparison.OrdinalIgnoreCase)) return 0;
            if (title.Equals("Advanced", StringComparison.OrdinalIgnoreCase)) return 1;
            if (title.Equals("Security", StringComparison.OrdinalIgnoreCase)) return 2;
            if (title.Equals("Power", StringComparison.OrdinalIgnoreCase)) return 3;
            if (title.Equals("Boot", StringComparison.OrdinalIgnoreCase)) return 4;
            if (title.Equals("Exit", StringComparison.OrdinalIgnoreCase)) return 5;
        }
        return 10;
    }

    /// <summary>
    /// Scans an InsydeH2O SetupUtility PE32 buffer for classic forum-documented Advanced/Power tab lock
    /// conditional-jump patterns guarding FormSet tab registration (e.g., `cmp byte ptr [reg+off], 0; jz ...`
    /// or `test al, al; jz ...` directly adjacent to hidden tab visibility guards).
    /// </summary>
    public static List<InsydeTabLockSite> ScanSetupUtilityTabLocks(byte[] peBytes, int sectionOffset = -1, int baseOffset = 0)
    {
        var sites = new List<InsydeTabLockSite>();
        if (peBytes.Length < 64) return sites;

        // Pattern 1: Classic Insyde Rev 3.x/5.x `test al, al; jz rel8` (84 C0 74 XX) or `cmp byte ptr [rax+XX], 0; jz` (80 78 XX 00 74 YY)
        // specifically preceded by a call/setup-access flag check inside SetupUtility PE32 text section
        // (Look for exact known InsydeH2O SetupUtility hidden-menu gate byte sequences: `74 xx 48 8B` / `80 7C 24 xx 00 74 yy` / `83 F8 01 75 xx`)
        byte[] patCmp1Jne = { 0x83, 0xF8, 0x01, 0x75 }; // cmp eax, 1; jne rel8 (AccessLevel check)
        byte[] patCmp0Jz = { 0x80, 0x78 };              // cmp byte ptr [rax+imm8], 0; jz rel8 (80 78 XX 00 74 YY)

        // Restrict strictly to executable PE sections (".text"): never fall back to raw byte scanning
        // for non-PE/TE blobs, where NOP-ing data/IFR/string bytes would corrupt the image (QC MED-04).
        if (!TryGetExecutableRanges(peBytes, out var execRanges) || execRanges.Count == 0)
            return sites;

        const int MaxSites = 24;
        foreach (var (rStart, rEnd) in execRanges)
        {
            int lo = Math.Max(0, rStart);
            int hi = Math.Min(peBytes.Length - 8, rEnd);
            for (int i = lo; i < hi && sites.Count < MaxSites; i++)
            {
                if (peBytes[i] == patCmp1Jne[0] && peBytes[i + 1] == patCmp1Jne[1]
                    && peBytes[i + 2] == patCmp1Jne[2] && peBytes[i + 3] == patCmp1Jne[3]
                    && peBytes[i + 4] >= 0x04 && peBytes[i + 4] <= 0x60)
                {
                    sites.Add(new InsydeTabLockSite
                    {
                        SectionOffset = sectionOffset,
                        OffsetInBuffer = baseOffset + i + 3,
                        OriginalBytes = new[] { peBytes[i + 3], peBytes[i + 4] },
                        PatchedBytes = new byte[] { 0x90, 0x90 }, // NOP out jne to force Advanced/Power tab registration
                        Description = $"Insyde SetupUtility AccessLevel gate (cmp eax,1; jne +0x{peBytes[i + 4]:X2}) @0x{baseOffset + i:X}",
                    });
                }
                else if (peBytes[i] == patCmp0Jz[0] && peBytes[i + 1] == patCmp0Jz[1]
                    && peBytes[i + 3] == 0x00 && peBytes[i + 4] == 0x74
                    && peBytes[i + 5] >= 0x04 && peBytes[i + 5] <= 0x60)
                {
                    sites.Add(new InsydeTabLockSite
                    {
                        SectionOffset = sectionOffset,
                        OffsetInBuffer = baseOffset + i + 4,
                        OriginalBytes = new[] { peBytes[i + 4], peBytes[i + 5] },
                        PatchedBytes = new byte[] { 0x90, 0x90 }, // NOP out jz guard
                        Description = $"Insyde SetupUtility flag gate (cmp [rax+0x{peBytes[i + 2]:X2}],0; jz +0x{peBytes[i + 5]:X2}) @0x{baseOffset + i:X}",
                    });
                }
            }
            if (sites.Count >= MaxSites) break;
        }
        return sites;
    }

    /// <summary>
    /// Parses the PE32 headers and returns the (start, end) file ranges of executable sections
    /// (IMAGE_SCN_MEM_EXECUTE) or the ".text" section. Empty when the buffer is not a valid PE.
    /// </summary>
    private static bool TryGetExecutableRanges(byte[] pe, out List<(int Start, int End)> ranges)
    {
        ranges = new List<(int, int)>();
        try
        {
            if (pe.Length < 0x40) return false;
            // SetupUtility blobs may start directly at MZ (0) or after FFS (24B) + PE32 section (4B) headers.
            int maxScan = Math.Min(512, pe.Length - 0x40);
            int mzOff = -1;
            int peOff = -1;
            for (int off = 0; off <= maxScan; off++)
            {
                if (pe[off] != (byte)'M' || pe[off + 1] != (byte)'Z') continue;
                int lfanew = BitConverter.ToInt32(pe, off + 0x3C);
                if (lfanew < 0x40 || lfanew > 0x1000) continue;
                int candPe = off + lfanew;
                if (candPe + 24 > pe.Length) continue;
                if (pe[candPe] == (byte)'P' && pe[candPe + 1] == (byte)'E' && pe[candPe + 2] == 0 && pe[candPe + 3] == 0)
                {
                    mzOff = off;
                    peOff = candPe;
                    break;
                }
            }
            if (mzOff < 0 || peOff < 0) return false;

            int numSections = BitConverter.ToUInt16(pe, peOff + 6);
            int optSize = BitConverter.ToUInt16(pe, peOff + 20);
            int secTable = peOff + 24 + optSize;
            if (numSections <= 0 || numSections > 32 || secTable < 0 || secTable + numSections * 40 > pe.Length)
                return false;

            for (int s = 0; s < numSections; s++)
            {
                int h = secTable + s * 40;
                string name = System.Text.Encoding.ASCII.GetString(pe, h, 8).TrimEnd('\0');
                int rawSize = BitConverter.ToInt32(pe, h + 16);
                int rawPtr = BitConverter.ToInt32(pe, h + 20);
                uint chars = BitConverter.ToUInt32(pe, h + 36);
                bool exec = (chars & 0x20000000u) != 0 || name.Equals(".text", StringComparison.OrdinalIgnoreCase);
                if (!exec || rawPtr <= 0 || rawSize <= 0) continue;
                int absStart = mzOff + rawPtr;
                long end = (long)absStart + rawSize;
                if (end > pe.Length) end = pe.Length;
                if (end - absStart >= 16)
                    ranges.Add((absStart, (int)end));
            }
            return ranges.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private static int IndexOfSignature(byte[] buf, byte[] sig)
    {
        for (int i = 0; i + sig.Length <= buf.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < sig.Length; j++)
                if (buf[i + j] != sig[j]) { match = false; break; }
            if (match) return i;
        }
        return -1;
    }

    private static List<string> ExtractReadableStrings(byte[] buf, int start, int end)
    {
        var list = new List<string>();
        // Extract ASCII runs >= 4 chars
        int i = start;
        while (i < end)
        {
            if (buf[i] >= 0x20 && buf[i] <= 0x7E)
            {
                int s = i;
                while (i < end && buf[i] >= 0x20 && buf[i] <= 0x7E) i++;
                if (i - s >= 4)
                {
                    string str = Encoding.ASCII.GetString(buf, s, i - s).Trim();
                    if (str.Length >= 4 && !list.Contains(str)) list.Add(str);
                }
            }
            else i++;
        }
        // Extract UTF-16LE runs >= 4 chars
        i = start;
        while (i + 1 < end)
        {
            if (buf[i] >= 0x20 && buf[i] <= 0x7E && buf[i + 1] == 0)
            {
                int s = i;
                while (i + 1 < end && buf[i] >= 0x20 && buf[i] <= 0x7E && buf[i + 1] == 0) i += 2;
                if (i - s >= 8)
                {
                    string str = Encoding.Unicode.GetString(buf, s, i - s).Trim();
                    if (str.Length >= 4 && !list.Contains(str)) list.Add(str);
                }
            }
            else i++;
        }
        return list;
    }
}
