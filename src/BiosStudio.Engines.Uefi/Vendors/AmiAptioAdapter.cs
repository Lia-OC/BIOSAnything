using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Vendors;

/// <summary>
/// AMI Aptio IV &amp; V vendor adapter: discovers Setup (899407D7), SetupData (FE612B72),
/// AMITSE (B1DA0ADF), and NVRAM StdDefaults/MfgDefaults (4599D26F), handling both single-
/// and double-compressed Setup modules (<see cref="InnerPayloadCtx"/>) and container-class blobs.
/// </summary>
public static class AmiAptioAdapter
{
    public static UefiSetupModel? DiscoverSetup(byte[] rom, FfWalker walker, CodecRegistry codecs)
    {
        // 1. Find best Setup HII source (Setup GUID 899407D7 in decoded section -> inner FV -> raw FV -> most-HII fallback)
        byte[]? setupBlob = null;
        int setupSecOff = -1;
        int setupBlobOff = 0;
        int setupWritableLen = -1; // QC 2026-12-30 E2: writable prefix of the Setup blob (section payload length)
        InnerPayloadCtx? innerCtx = null;
        string sourceDesc = "";

        byte[]? setupDataBytes = null;
        int setupDataSecOff = -1;
        int setupDataBlobOff = -1;

        byte[]? amitseBytes = null;
        int amitseSecOff = -1;
        int amitseBlobOff = -1;

        var candidateSections = new List<(FfVolume Vol, FfFile File, FfSection Sec)>();
        foreach (var v in walker.Vols)
            foreach (var f in v.Files)
                foreach (var s in f.Sections)
                    if (s.Decoded != null || (s.Type is 0x01 or 0x02 && s.Codec != null))
                        candidateSections.Add((v, f, s));

        // Search decoded sections (largest first) for inner FV containing 899407D7 / FE612B72 / B1DA0ADF
        var decodedSections = new List<(FfVolume Vol, FfFile File, FfSection Sec)>();
        foreach (var entry in candidateSections.OrderByDescending(x => x.Sec.Decoded?.Length ?? (x.Sec.UncompressedLen > 0 ? (int)x.Sec.UncompressedLen : (int)x.Sec.Size)))
        {
            var (vol, outerFile, sec) = entry;
            byte[]? dec = walker.EnsureDecoded(sec);
            if (dec == null || dec.Length == 0) continue;
            decodedSections.Add(entry);

            var (ivol, _) = walker.GetOrWalkInnerFv(sec);
            if (ivol != null && ivol.Files.Count > 0)
            {
                if (setupBlob == null)
                {
                    var sf = ivol.Files.FirstOrDefault(f => f.Guid.StartsWith(UefiGuids.AmiSetupGuidPrefix, StringComparison.OrdinalIgnoreCase));
                    if (sf != null)
                    {
                        byte[] carved = HexUtil.Slice(dec, sf.Off, (int)sf.Size);
                        if (HiiScan.ScanForms(carved).Count > 0)
                        {
                            // Purley / C621 multi-module HII check: if SocketIioConfig (DD84017E) lives in a sibling FFS
                            // inside the same DXE FV rather than inside 899407D7, scan the full decoded FV blob so
                            // both Setup AND SocketIioConfig/IntelRCSetup forms are discovered and editable together!
                            bool hasSiblingIio = carved.AsSpan().IndexOf(UefiGuids.SocketIioConfigGuidBytes) < 0
                                              && dec.AsSpan().IndexOf(UefiGuids.SocketIioConfigGuidBytes) >= 0;
                            // Purley/C621 (X11DPH-T etc.): the Setup form set references FormIds that live in
                            // sibling HII modules inside the same DXE FV - SocketSetup (6B6FD380, CPU/socket) and
                            // IntelSetup (ABBCE13D, Server ME / PCH SATA). Scan the whole decoded FV so those
                            // forms and their questions resolve (TDP/PL1/PL2, voltages, NGN).
                            bool hasSiblingServer = (carved.AsSpan().IndexOf(UefiGuids.SocketSetupGuidBytes) < 0
                                                      && dec.AsSpan().IndexOf(UefiGuids.SocketSetupGuidBytes) >= 0)
                                                     || (carved.AsSpan().IndexOf(UefiGuids.IntelSetupGuidBytes) < 0
                                                      && dec.AsSpan().IndexOf(UefiGuids.IntelSetupGuidBytes) >= 0);
                            if (hasSiblingIio || hasSiblingServer)
                            {
                                setupBlob = (byte[])dec.Clone();
                                setupSecOff = sec.Off;
                                setupBlobOff = 0;
                                sourceDesc = $"AMI Setup {sf.Guid} + sibling SocketIioConfig in sec 0x{sec.Off:X8} ({sec.Codec})";
                            }
                            else
                            {
                                setupBlob = carved;
                                setupSecOff = sec.Off;
                                setupBlobOff = sf.Off;
                                sourceDesc = $"AMI Setup {sf.Guid} in sec 0x{sec.Off:X8} ({sec.Codec})";
                            }
                        }
                        else
                        {
                            // Double-compressed Setup file (Z17EX47 class)
                            var sub = FfRebuilder.TrySubstitute(dec, sf, ivol, codecs);
                            if (sub != null)
                            {
                                setupBlob = (byte[])sub.Payload.Clone();
                                setupSecOff = sec.Off;
                                setupBlobOff = 0;
                                innerCtx = sub;
                                sourceDesc = $"AMI Setup {sf.Guid} (double-compressed) in sec 0x{sec.Off:X8}";
                            }
                        }
                    }
                }

                if (setupDataBytes == null)
                {
                    var sdf = ivol.Files.FirstOrDefault(f => f.Guid.StartsWith(UefiGuids.AmiSetupDataGuidPrefix, StringComparison.OrdinalIgnoreCase));
                    if (sdf != null)
                    {
                        // QC D3: an AMI-LZMA-compressed SetupData FFS (MSI B850: FE612B72 → AMI-LZMA → 0x18
                        // FREEFORM_SUBTYPE_GUID section) must be fingerprinted from its decoded payload; the
                        // access write goes back through the nested-section rebuild in FfRebuilder.ApplyPlan.
                        byte[]? sdDec = null;
                        foreach (var sds in sdf.Sections)
                        {
                            if (sds.Type is not (0x01 or 0x02) || sds.Codec == null) continue;
                            sdDec = FfWalker.DecodeSectionAt(dec, sds.Off, codecs, out _, out _, out _, out _);
                            if (sdDec != null)
                            {
                                setupDataSecOff = sds.Off;
                                setupDataBlobOff = 0;
                                break;
                            }
                        }
                        if (sdDec != null)
                        {
                            setupDataBytes = sdDec;
                        }
                        else
                        {
                            setupDataBytes = HexUtil.Slice(dec, sdf.Off, (int)sdf.Size);
                            setupDataSecOff = sec.Off;
                            setupDataBlobOff = sdf.Off;
                        }
                    }
                }

                if (amitseBytes == null)
                {
                    var tse = ivol.Files.FirstOrDefault(f => f.Guid.StartsWith(UefiGuids.AmiTseGuidPrefix, StringComparison.OrdinalIgnoreCase));
                    if (tse != null)
                    {
                        amitseBytes = HexUtil.Slice(dec, tse.Off, (int)tse.Size);
                        amitseSecOff = sec.Off;
                        amitseBlobOff = tse.Off;
                    }
                }
            }

            // Outer file itself is 899407D7 (container-class blob / single compressed Setup module)
            if (setupBlob == null && outerFile.Guid.StartsWith(UefiGuids.AmiSetupGuidPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (HiiScan.ScanForms(dec).Count > 0)
                {
                    // QC D6: uncompressed DXE FV with individually AMI-LZMA-compressed HII modules (WS C621E
                    // SAGE class): the Setup module's own decoded payload only holds its own form set (57
                    // forms / 649 Q); the sibling HII FFS files of the same FV (SocketSetup 6B6FD380,
                    // IntelSetup ABBCE13D, ...) carry the rest of the menu tree. Merge their decoded payloads
                    // behind the Setup payload so the model matches the container-class boards (~464 forms).
                    var (merged, sibCount) = MergeSiblingHiiModules(vol, outerFile, dec, walker);
                    setupBlob = merged;
                    setupSecOff = sec.Off;
                    setupBlobOff = 0;
                    // Only the Setup module's own decoded payload is writable; the merged sibling HII payloads
                    // (appended behind it) are read-only views for form/question discovery.
                    setupWritableLen = dec.Length;
                    sourceDesc = $"AMI Setup {outerFile.Guid} container sec 0x{sec.Off:X8} ({sec.Codec})"
                               + (sibCount > 0 ? $" + {sibCount} sibling HII module(s) merged (read-only)" : "");
                }
            }
            if (setupDataBytes == null && outerFile.Guid.StartsWith(UefiGuids.AmiSetupDataGuidPrefix, StringComparison.OrdinalIgnoreCase))
            {
                setupDataBytes = (byte[])dec.Clone();
                setupDataSecOff = sec.Off;
                setupDataBlobOff = 0;
            }
            if (amitseBytes == null && outerFile.Guid.StartsWith(UefiGuids.AmiTseGuidPrefix, StringComparison.OrdinalIgnoreCase))
            {
                amitseBytes = (byte[])dec.Clone();
                amitseSecOff = sec.Off;
                amitseBlobOff = 0;
            }
        }

        // QC D3: Aptio V boards (WS X299 SAGE, ROG Rampage VI, ...) keep the SetupData records NOT in a
        // FE612B72 FFS file but as a 0x18 EFI_SECTION_FREEFORM_SUBTYPE_GUID section (sub-type GUID FE612B72)
        // inside the AMITSE (B1DA0ADF) module's AMI-LZMA payload, i.e. behind two compressed layers. Walk the
        // nested decoded structures for it so questions can be fingerprinted and access levels edited.
        if (setupDataBytes == null)
        {
            var nested = walker.EnumerateNestedSections(
                decodeOnly: f => f.Guid.StartsWith(UefiGuids.AmiTseGuidPrefix, StringComparison.OrdinalIgnoreCase)
                              || f.Guid.StartsWith(UefiGuids.AmiSetupDataGuidPrefix, StringComparison.OrdinalIgnoreCase));
            foreach (var ns in nested)
            {
                if (ns.Section.Type != 0x18 || ns.Section.ParsedGuid != UefiGuids.AmiSetupDataFfsGuid) continue;
                int dataOff = ns.Section.Off + (ns.Section.DataOffset != 0 ? ns.Section.DataOffset : ns.Section.HdrSize);
                int dataLen = (int)(ns.Section.Off + ns.Section.Size) - dataOff;
                if (dataLen <= 54 || dataOff < 0 || dataOff + dataLen > ns.HostBuffer.Length) continue;
                setupDataBytes = HexUtil.Slice(ns.HostBuffer, dataOff, dataLen);
                // Depth 1: the 0x18 section lives in the decoded payload of a ROM section → write target is that
                // ROM section. Depth 2 (X299): it lives inside a compressed section of a decoded container →
                // target that inner section; FfRebuilder rebuilds both layers.
                setupDataSecOff = ns.Depth <= 1 ? ns.OuterSectionOffset : ns.HostSectionOffset;
                setupDataBlobOff = dataOff;
                break;
            }
        }

        // C1.8: content fallback — setupdata is found by its "$SPF" signature, not only by FE612B72 GUID. Aptio IV
        // and early Aptio V keep it as a freeform/unknown-subtype section inside AMITSE or another module.
        if (setupDataBytes == null)
        {
            foreach (var (_, outerFile, sec) in decodedSections)
            {
                byte[]? dec = sec.Decoded;
                if (dec == null || dec.Length < SpfSetupData.HeaderSize) continue;
                var spf = SpfSetupData.TryFind(dec);
                if (spf == null) continue;
                setupDataBytes = dec;
                setupDataSecOff = sec.Off;
                setupDataBlobOff = 0;
                break;
            }
            if (setupDataBytes == null)
            {
                var spf = SpfSetupData.TryFind(rom);
                if (spf != null)
                {
                    int end = Math.Max(spf.Base + SpfSetupData.HeaderSize, spf.DataEnd);
                    int length = Math.Min(end - spf.Base, rom.Length - spf.Base);
                    if (length > 0)
                    {
                        setupDataBytes = HexUtil.Slice(rom, spf.Base, length);
                        setupDataSecOff = -1;
                        setupDataBlobOff = spf.Base;
                    }
                }
            }
        }

        // Check uncompressed outer FVs as well (e.g., synthetic ROMs or uncompressed DXE volumes)
        foreach (var v in walker.Vols)
        {
            foreach (var f in v.Files)
            {
                if (setupBlob == null && f.Guid.StartsWith(UefiGuids.AmiSetupGuidPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    byte[] carved = HexUtil.Slice(rom, f.Off, (int)f.Size);
                    if (HiiScan.ScanForms(carved).Count > 0)
                    {
                        setupBlob = carved;
                        setupSecOff = -1;
                        setupBlobOff = f.Off;
                        sourceDesc = $"AMI Setup {f.Guid} raw FFS @0x{f.Off:X8}";
                    }
                }
                if (setupDataBytes == null && f.Guid.StartsWith(UefiGuids.AmiSetupDataGuidPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    setupDataBytes = HexUtil.Slice(rom, f.Off, (int)f.Size);
                    setupDataSecOff = -1;
                    setupDataBlobOff = f.Off;
                }
                if (amitseBytes == null && f.Guid.StartsWith(UefiGuids.AmiTseGuidPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    amitseBytes = HexUtil.Slice(rom, f.Off, (int)f.Size);
                    amitseSecOff = -1;
                    amitseBlobOff = f.Off;
                }
            }
        }

        // Fallback (Gigabyte DUO-X / non-standard GUID): pick decoded section with most HII form packages
        if (setupBlob == null)
        {
            int bestCount = 0;
            foreach (var (_, outerFile, sec) in decodedSections)
            {
                var forms = HiiScan.ScanForms(sec.Decoded!);
                if (forms.Count > bestCount)
                {
                    bestCount = forms.Count;
                    setupBlob = (byte[])sec.Decoded!.Clone();
                    setupSecOff = sec.Off;
                    setupBlobOff = 0;
                    sourceDesc = $"UEFI HII {outerFile.Guid} sec 0x{sec.Off:X8} ({forms.Count} form pkg(s))";
                }
            }
        }

        // Final fallback: raw ROM HII scan (uncompressed generic / test ROM)
        if (setupBlob == null)
        {
            var rawForms = HiiScan.ScanForms(rom);
            if (rawForms.Count > 0)
            {
                setupBlob = (byte[])rom.Clone();
                setupSecOff = -1;
                setupBlobOff = 0;
                sourceDesc = $"Raw UEFI HII ({rawForms.Count} form pkg(s))";
            }
        }

        if (setupBlob == null) return null;

        var spkgs = HiiScan.ScanStrings(setupBlob);
        var fpkgs = HiiScan.ScanForms(setupBlob);
        if (fpkgs.Count == 0) return null;

        var nvram = NvramDefaultsStore.ScanRom(rom, walker);
        return new UefiSetupModel(
            FirmwareFamily.UefiAmiAptio,
            sourceDesc,
            setupBlob,
            setupSecOff,
            setupBlobOff,
            innerCtx,
            spkgs,
            fpkgs,
            setupDataBytes,
            setupDataSecOff,
            setupDataBlobOff,
            amitseBytes,
            amitseSecOff,
            amitseBlobOff,
            nvram,
            setupWritableLen);
    }

    /// <summary>
    /// QC D6: in an uncompressed DXE FV whose HII modules are individually AMI-LZMA-compressed (WS C621E
    /// SAGE class), the Setup module's decoded payload only carries its own form set (57 forms / 649 Q).
    /// Merge the decoded payloads of the sibling HII FFS files of the same FV behind it so the model sees
    /// the whole menu tree — the same form packages a container-class board (ROG Dominus, X299) exposes when
    /// the whole FV sits inside one decoded section.
    /// The siblings are read-only: writes go back into the Setup module's own section only. The model records the
    /// writable prefix length (<see cref="UefiSetupModel.SetupBlobWritableLength"/>) = the Setup payload length;
    /// raw/typed edits and splices beyond it are rejected, so a baked offset into a sibling module can never be
    /// silently clipped into a no-op build.
    /// </summary>
    private static (byte[] Blob, int Siblings) MergeSiblingHiiModules(FfVolume vol, FfFile setupFile, byte[] setupPayload, FfWalker walker)
    {
        var parts = new List<byte[]> { setupPayload };
        long total = setupPayload.Length;
        int siblings = 0;
        foreach (var f in vol.Files)
        {
            if (ReferenceEquals(f, setupFile)) continue;
            if (f.Guid.StartsWith(UefiGuids.AmiSetupDataGuidPrefix, StringComparison.OrdinalIgnoreCase) ||
                f.Guid.StartsWith(UefiGuids.AmiTseGuidPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var s in f.Sections)
            {
                if (s.Type is not (0x01 or 0x02) || s.Codec == null) continue;
                byte[]? dec = walker.EnsureDecoded(s);
                if (dec == null || dec.Length == 0) continue;
                if (HiiScan.ScanForms(dec).Count == 0 && HiiScan.ScanStrings(dec).Count == 0) continue;
                parts.Add(dec);
                total += dec.Length;
                siblings++;
                break; // one HII payload per module (the module's only compressed section)
            }
        }
        if (siblings == 0 || total > int.MaxValue) return ((byte[])setupPayload.Clone(), 0);
        var blob = new byte[total];
        int p = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, blob, p, part.Length);
            p += part.Length;
        }
        return (blob, siblings);
    }

    /// <summary>
    /// Bulk-unlocks all splicable SuppressIf/GrayOutIf/DisableIf scopes. Setupdata access flags are NOT rewritten
    /// in bulk: bit0 (shown) is the normal state on stock items and hiding comes from IFR conditions, while any
    /// access write would have to read-modify-write the flag byte; per-question access edits go through
    /// <see cref="UefiSetupModel.SetAccessLevel"/> instead.
    /// </summary>
    public static (int UnlockedSupps, int UpgradedAccess) UnlockAllHidden(UefiSetupModel setup)
    {
        int supps = 0;
        foreach (var s in setup.Suppressions)
        {
            if (s.Active && s.CanToggle && setup.SetSuppressionActive(s, false, out _))
                supps++;
        }
        return (supps, 0);
    }
}
