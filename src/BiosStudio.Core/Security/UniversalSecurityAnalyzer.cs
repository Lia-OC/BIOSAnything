using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;

namespace BiosStudio.Core.Security;

/// <summary>
/// Parsed entry from an Intel Firmware Interface Table (FIT).
/// </summary>
public sealed class IntelFitEntry
{
    public ulong Address { get; init; }
    public int SizeField { get; init; }
    public ushort Version { get; init; }
    public byte Type { get; init; }
    public bool ChecksumValidFlag { get; init; }
    public byte Checksum { get; init; }
    public int FileOffset { get; init; } = -1;
}

/// <summary>
/// Universal anti-brick security and signing analyzer:
/// - Intel FIT + Boot Guard (BtG/CBnT: Type 0x02 ACM, 0x0B __KEYM__, 0x0C __ACBP__ + __IBBS__ IBB segments)
/// - Intel BIOS Guard (PFAT / _AMIPFAT / BGUP)
/// - AMD Platform Secure Boot (PSB: $PSP Type 0x05 BIOS RTM public key + 0x07 BIOS RTM signature only;
///   0x0A OEM public key / 0x0B soft fuse chain are generic AMD boilerplate and not PSB evidence)
/// - Intel Flash Descriptor master locks (FLMSTR1)
/// - Vendor capsule/RSA signatures (AMI, Dell PFS, Insyde $_IFLASH_BIOSCER, HP, Lenovo .FL1, UEFI RSA2048-SHA256)
/// - Legacy BootBlock immutable region guards
/// </summary>
public sealed class UniversalSecurityAnalyzer : ISecurityAnalyzer
{
    private static ReadOnlySpan<byte> FitHeaderMagic => "_FIT_   "u8;
    private static ReadOnlySpan<byte> KeyManifestMagic => "__KEYM__"u8;
    private static ReadOnlySpan<byte> BpmMagic => "__ACBP__"u8;
    private static ReadOnlySpan<byte> IbbsMagic => "__IBBS__"u8;
    private static ReadOnlySpan<byte> AmiPfatMagic => "_AMIPFAT"u8;
    private static ReadOnlySpan<byte> BgupMagic => "BGUP"u8;
    private static ReadOnlySpan<byte> IFlashBiosCer => "$_IFLASH_BIOSCER"u8;
    private static ReadOnlySpan<byte> HpSureStartA => "HP Sure Start"u8;
    private static ReadOnlySpan<byte> HpSureStartB => "SureStart"u8;
    private static readonly byte[] Rsa2048Sha256SectionGuidBytes = new Guid("A7717414-C616-4977-9420-844712A735BF").ToByteArray();

    public string AnalyzerName => "Universal Anti-Brick Security Analyzer";

    /// <summary>
    /// Runs all platform security analyzers and returns a complete <see cref="SecurityReport"/>.
    /// </summary>
    public SecurityReport AnalyzeFull(ReadOnlySpan<byte> imageBytes, ContainerInfo container)
    {
        var protectedRanges = new List<ProtectedRange>();
        var findings = new List<SecurityFinding>();

        // 1. Intel FIT & Boot Guard
        var bootGuard = AnalyzeIntelBootGuard(imageBytes, container, protectedRanges, findings);

        // 2. Intel BIOS Guard (PFAT / BGUP) — requires an Intel platform and a structural (non-text) magic
        bool biosGuard = AnalyzeIntelBiosGuard(imageBytes, container, bootGuard.FitPresent, findings);

        // 3. AMD PSB
        bool amdPsb = AnalyzeAmdPsb(imageBytes, protectedRanges, findings);

        // 4. Intel IFD Lock Check
        AnalyzeIntelIfdLocks(imageBytes, findings);

        // 5. Vendor Capsule / RSA Signatures / Partial Update / Legacy BootBlock / HP Sure Start
        var (hasCapSig, capSigKind) = AnalyzeVendorSignaturesAndBoundaries(imageBytes, container, protectedRanges, findings);
        AnalyzeHpSureStart(imageBytes, findings);

        var report = new SecurityReport
        {
            BootGuard = bootGuard,
            IntelBiosGuardPresent = biosGuard,
            AmdPsbSigned = amdPsb,
            HasCapsuleSignature = hasCapSig,
            CapsuleSignatureKind = capSigKind,
        };
        report.ProtectedRanges.AddRange(protectedRanges);
        report.Findings.AddRange(findings);
        return report;
    }

    /// <inheritdoc />
    public void Analyze(ReadOnlySpan<byte> imageBytes, ContainerInfo container, SecurityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var full = AnalyzeFull(imageBytes, container);
        foreach (var seg in full.BootGuard.HashedIbbSegments)
        {
            if (!report.BootGuard.HashedIbbSegments.Any(s => s.Offset == seg.Offset && s.Length == seg.Length))
                report.BootGuard.HashedIbbSegments.Add(seg);
        }
        report.ProtectedRanges.AddRange(full.ProtectedRanges);
        report.Findings.AddRange(full.Findings);
    }

    /// <summary>
    /// Converts an Intel FIT entry Size field to bytes. Per the Intel FIT spec (ID 599500, Table 4-1),
    /// SIZE is the span of the component in 16-byte paragraphs for every component type.
    /// </summary>
    private static long FitSpanBytes(int sizeField, long fallback)
        => sizeField > 0 ? (long)sizeField * 16 : fallback;

    private static BootGuardStatus AnalyzeIntelBootGuard(
        ReadOnlySpan<byte> imageBytes,
        ContainerInfo container,
        List<ProtectedRange> protectedRanges,
        List<SecurityFinding> findings)
    {
        int biosEnd = DetermineBiosEndOffset(imageBytes, container);
        if (biosEnd < 0x100 || biosEnd > imageBytes.Length)
            return new BootGuardStatus();

        // Read FIT pointer at BIOS_END - 0x40 (0xFFFFFFC0)
        uint fitPtr = BinaryCursor.ReadU32LE(imageBytes, biosEnd - 0x40);
        int fitOffset = TranslateX86TopAddress(fitPtr, biosEnd);

        if (fitOffset < 0 || fitOffset + 16 > biosEnd || !imageBytes.Slice(fitOffset, 8).SequenceEqual(FitHeaderMagic))
        {
            // Fallback scan in top 4MB of BIOS region for "_FIT_   " header
            int scanStart = Math.Max(0, biosEnd - Math.Min(biosEnd, 0x400000));
            int rel = imageBytes.Slice(scanStart, biosEnd - scanStart).IndexOf(FitHeaderMagic);
            if (rel < 0)
                return new BootGuardStatus();
            fitOffset = scanStart + rel;
        }

        if (fitOffset + 16 > biosEnd)
            return new BootGuardStatus();

        int entryCount = BinaryCursor.ReadU24LE(imageBytes, fitOffset + 8);
        byte hdrTypeCv = imageBytes[fitOffset + 14];
        byte hdrType = (byte)(hdrTypeCv & 0x7F);
        bool cvBit = (hdrTypeCv & 0x80) != 0;

        if (hdrType != 0x00 || entryCount < 1 || entryCount > 512 || fitOffset + entryCount * 16 > biosEnd)
            return new BootGuardStatus();

        if (cvBit && !Checksums.VerifySum8(imageBytes.Slice(fitOffset, entryCount * 16)))
        {
            findings.Add(new SecurityFinding
            {
                Code = "INTEL_FIT_BAD_CHECKSUM",
                Severity = SecuritySeverity.Warning,
                Title = "Intel FIT Header Checksum Mismatch",
                Details = $"FIT table at 0x{fitOffset:X} ({entryCount} entries) has C_V=1 but fails 8-bit zero-sum check.",
                Offset = fitOffset,
                Length = entryCount * 16,
            });
        }

        protectedRanges.Add(new ProtectedRange
        {
            Name = "Intel FIT Table",
            Offset = fitOffset,
            Length = entryCount * 16,
            Severity = SecuritySeverity.Danger,
            Reason = "Firmware Interface Table controls early CPU microcode, ACM, and Boot Guard loading; never overwrite or corrupt.",
        });

        bool hasAcm = false;
        bool hasKm = false;
        bool hasBpm = false;
        bool kmPlaceholder = false;
        bool bpmPlaceholder = false;
        bool unexpectedKmData = false;
        bool unexpectedBpmData = false;
        int bpmOffset = -1;
        int bpmSize = 0;
        byte bpmStructVersion = 0;
        byte bpmRevision = 0;
        byte bpmRevocation = 0;
        byte acmRevocation = 0;

        for (int i = 1; i < entryCount; i++)
        {
            int eOff = fitOffset + i * 16;
            ulong addr = BinaryCursor.ReadU64LE(imageBytes, eOff);
            int sizeField = BinaryCursor.ReadU24LE(imageBytes, eOff + 8);
            byte type = (byte)(imageBytes[eOff + 14] & 0x7F);

            int fOff = addr <= 0xFFFFFFFFUL ? TranslateX86TopAddress((uint)addr, biosEnd) : -1;

            switch (type)
            {
                case 0x02: // Startup ACM
                    hasAcm = true;
                    if (fOff >= 0)
                    {
                        // Per Intel FIT spec (ID 599500 Table 4-1), Size is the span in 16-byte paragraphs
                        // for every entry type, not a byte count.
                        int acmLen = (int)Math.Min(FitSpanBytes(sizeField, 0x10000), (long)biosEnd - fOff);
                        if (acmLen > 0)
                        {
                            protectedRanges.Add(new ProtectedRange
                            {
                                Name = "Intel Startup ACM (FIT 0x02)",
                                Offset = fOff,
                                Length = acmLen,
                                Severity = SecuritySeverity.CriticalBrickRisk,
                                Reason = "Intel-signed Startup Authenticated Code Module.",
                            });
                        }
                    }
                    break;

                case 0x07: // BIOS Startup Module (IBB No-Fly Zone)
                    if (fOff >= 0)
                    {
                        // Per Intel FIT spec, Type 0x07 Size is in 16-byte paragraphs
                        int ibbLen = (int)Math.Min(FitSpanBytes(sizeField, 0x10000), (long)biosEnd - fOff);
                        if (ibbLen > 0)
                        {
                            protectedRanges.Add(new ProtectedRange
                            {
                                Name = $"Intel FIT Type 0x07 IBB Startup Module (0x{addr:X8})",
                                Offset = fOff,
                                Length = ibbLen,
                                Severity = SecuritySeverity.CriticalBrickRisk,
                                Reason = "FIT Type 0x07 BIOS Startup Module (IBB No-Fly Zone). Modifying bytes inside Type 0x07 IBB risks immediate Boot Guard / TXT verification failure.",
                            });
                        }
                    }
                    break;

                case 0x0B: // Key Manifest (__KEYM__)
                    if (fOff >= 0 && sizeField > 0 && fOff + 8 <= biosEnd && imageBytes.Slice(fOff, 8).SequenceEqual(KeyManifestMagic))
                    {
                        hasKm = true;
                        int kmLen = (int)Math.Min(FitSpanBytes(sizeField, 0x400), (long)biosEnd - fOff);
                        protectedRanges.Add(new ProtectedRange
                        {
                            Name = "Intel Boot Guard Key Manifest (__KEYM__)",
                            Offset = fOff,
                            Length = kmLen,
                            Severity = SecuritySeverity.CriticalBrickRisk,
                            Reason = "Hardware-verified OEM Key Manifest (FIT Type 0x0B).",
                        });
                    }
                    else if (fOff >= 0)
                    {
                        // FIT 0x0B entries are commonly placeholders whose target is erased (0xFF) or zeroed:
                        // GB Z890 MASTER / GB W790 AI TOP (size 0, target 0xFF) and Clevo P7xx (size 0x241,
                        // target 0x00). Those are Boot Guard NOT provisioned — not a manifest (G4).
                        int probe = (int)Math.Min(FitSpanBytes(sizeField, 16), (long)biosEnd - fOff);
                        if (probe <= 0 || IsErasedOrZero(imageBytes.Slice(fOff, probe)))
                            kmPlaceholder = true;
                        else
                        {
                            hasKm = true;          // non-erased data that is not a manifest: keep UnknownConfigured
                            unexpectedKmData = true;
                        }
                    }
                    break;

                case 0x0C: // Boot Policy Manifest (__ACBP__)
                    if (fOff >= 0 && sizeField > 0 && fOff + 8 <= biosEnd && imageBytes.Slice(fOff, 8).SequenceEqual(BpmMagic))
                    {
                        hasBpm = true;
                        bpmOffset = fOff;
                        // Per Intel FIT spec, Size is in 16-byte paragraphs: the __IBBS__ element lives
                        // past the __ACBP__ header inside this span, so it must cover the full manifest.
                        bpmSize = (int)Math.Min(FitSpanBytes(sizeField, 0x2000), (long)biosEnd - fOff);
                        if (fOff + 0x12 <= biosEnd)
                        {
                            bpmStructVersion = imageBytes[fOff + 0x08];
                            bpmRevision = imageBytes[fOff + 0x0E];
                            bpmRevocation = imageBytes[fOff + 0x0F];
                            acmRevocation = imageBytes[fOff + 0x10];
                        }
                        protectedRanges.Add(new ProtectedRange
                        {
                            Name = "Intel Boot Guard Boot Policy Manifest (__ACBP__)",
                            Offset = fOff,
                            Length = bpmSize,
                            Severity = SecuritySeverity.CriticalBrickRisk,
                            Reason = "Hardware-verified Boot Policy Manifest (FIT Type 0x0C).",
                        });
                    }
                    else if (fOff >= 0)
                    {
                        int probe = (int)Math.Min(FitSpanBytes(sizeField, 16), (long)biosEnd - fOff);
                        if (probe <= 0 || IsErasedOrZero(imageBytes.Slice(fOff, probe)))
                            bpmPlaceholder = true;
                        else
                        {
                            hasBpm = true;
                            unexpectedBpmData = true;
                        }
                    }
                    break;
            }
        }

        var hashedSegments = new List<ProtectedRange>();
        uint ibbsFlags = 0;

        if (bpmOffset >= 0 && bpmSize >= 16)
        {
            TryParseBpmIbbs(
                imageBytes.Slice(bpmOffset, bpmSize),
                biosEnd,
                out ibbsFlags,
                hashedSegments);
        }

        BootGuardProfile profile = ClassifyBootGuardProfile(hasKm, hasBpm, unexpectedKmData || unexpectedBpmData, hashedSegments.Count);

        string flagsDecoded = DecodeIbbsFlags(ibbsFlags);
        bool placeholderOnly = (kmPlaceholder || bpmPlaceholder) && !hasKm && !hasBpm;

        string summary = profile switch
        {
            BootGuardProfile.NotPresent => placeholderOnly
                ? "FIT 0x0B/0x0C entries are erased placeholders (size 0 / all-FF or all-00 target; no __KEYM__/__ACBP__ magic) — Boot Guard not provisioned."
                : "FIT present; Boot Guard manifests (0x0B/0x0C) not found.",
            BootGuardProfile.Disabled => "Boot Guard manifests present, 0 hashed IBB segments (Disabled / no hashed IBB; verified-vs-measured policy is fused).",
            BootGuardProfile.Provisioned => $"Intel Boot Guard manifests present (BPM struct v0x{bpmStructVersion:X2}, BPM revision {bpmRevision}, ACM revocation {acmRevocation}); {hashedSegments.Count} hashed IBB segment(s). Verified-vs-Measured is fused in CPU FPF and not determinable from the ROM — check intelmetool -b / ACM_POLICY_STATUS. IBBS Flags=0x{ibbsFlags:X} ({flagsDecoded}).",
            BootGuardProfile.MeasuredOnly => "Intel Boot Guard Measured-Only mode detected (TPM measurement only; no verified-boot halt).",
            BootGuardProfile.Verified => $"Intel Boot Guard Verified Boot detected ({hashedSegments.Count} hashed IBB segment(s)).",
            BootGuardProfile.VerifiedAndMeasured => $"Intel Boot Guard Verified + Measured Boot detected ({hashedSegments.Count} hashed IBB segment(s)).",
            BootGuardProfile.ForceVerified => $"Intel Boot Guard Force Verified Boot (FVE) detected ({hashedSegments.Count} hashed IBB segment(s)).",
            BootGuardProfile.ForceVerifiedAndMeasured => $"Intel Boot Guard Force Verified + Measured Boot (FVME) detected ({hashedSegments.Count} hashed IBB segment(s)).",
            _ => "Intel Boot Guard FIT 0x0B/0x0C entries reference non-erased data that is not a valid __KEYM__/__ACBP__ manifest (corrupt or unrecognised) — treat as provisioned.",
        };

        var status = new BootGuardStatus
        {
            FitPresent = true,
            FitOffset = fitOffset,
            HasStartupAcm = hasAcm,
            HasKeyManifest = hasKm,
            HasBootPolicyManifest = hasBpm,
            KeyManifestPlaceholder = kmPlaceholder,
            BootPolicyManifestPlaceholder = bpmPlaceholder,
            BpmStructVersion = bpmStructVersion,
            BpmRevision = bpmRevision,
            BpmRevocation = bpmRevocation,
            AcmRevocation = acmRevocation,
            IbbsFlags = ibbsFlags,
            IbbsFlagsDecoded = flagsDecoded,
            Profile = profile,
            Summary = summary,
        };
        status.HashedIbbSegments.AddRange(hashedSegments);
        protectedRanges.AddRange(hashedSegments);

        if (placeholderOnly)
        {
            findings.Add(new SecurityFinding
            {
                Code = "INTEL_BOOT_GUARD_PLACEHOLDER",
                Severity = SecuritySeverity.Info,
                Title = "Intel Boot Guard FIT entries are placeholders (not provisioned)",
                Details = $"FIT 0x0B/0x0C entries exist but their targets are erased ({(kmPlaceholder ? "0x0B KM: size 0 / all-FF or all-00" : "0x0C BPM: size 0 / all-FF or all-00")}); no __KEYM__/__ACBP__/__IBBS__ bytes are present. Boot Guard is not provisioned on this image — not a brick risk.",
                Offset = fitOffset,
                Length = entryCount * 16,
            });
        }

        if (profile is BootGuardProfile.Verified or BootGuardProfile.VerifiedAndMeasured or
                       BootGuardProfile.ForceVerified or BootGuardProfile.ForceVerifiedAndMeasured or
                       BootGuardProfile.UnknownConfigured or BootGuardProfile.Provisioned)
        {
            findings.Add(new SecurityFinding
            {
                Code = "INTEL_BOOT_GUARD_VERIFIED",
                Severity = SecuritySeverity.CriticalBrickRisk,
                Title = $"Intel Boot Guard Active ({profile})",
                Details = $"{summary} Modifying any byte inside a hashed __IBBS__ segment causes an immediate hardware boot halt (brick), even when flashed via external SPI programmer.",
                Recommendation = "Do NOT modify hashed IBB regions. For Setup changes on Boot-Guard-locked laptops, prefer zero-flash runtime variable tools (setup_var / RU.efi) or verify that DXE edits lie strictly outside hashed IBB & PEI-to-DXE hash checks.",
                Offset = bpmOffset >= 0 ? bpmOffset : fitOffset,
                Length = bpmSize > 0 ? bpmSize : entryCount * 16,
            });
        }
        else if (profile == BootGuardProfile.MeasuredOnly)
        {
            findings.Add(new SecurityFinding
            {
                Code = "INTEL_BOOT_GUARD_MEASURED",
                Severity = SecuritySeverity.Warning,
                Title = "Intel Boot Guard Measured-Only Mode",
                Details = summary,
                Recommendation = "BitLocker/TPM PCR0 values will change if boot firmware is modified; suspend BitLocker before flashing.",
                Offset = bpmOffset >= 0 ? bpmOffset : fitOffset,
                Length = bpmSize > 0 ? bpmSize : entryCount * 16,
            });
        }

        return status;
    }

    private static bool IsErasedOrZero(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return true;
        bool allZero = true, allFF = true;
        foreach (byte b in data)
        {
            if (b != 0x00) allZero = false;
            if (b != 0xFF) allFF = false;
            if (!allZero && !allFF) return false;
        }
        return true;
    }

    private static string DecodeIbbsFlags(uint flags)
    {
        var parts = new List<string>();
        if ((flags & 0x1u) != 0) parts.Add("ENABLE_VTD");
        if ((flags & 0x2u) != 0) parts.Add("INITIAL_MEASURE_LOC3");
        if ((flags & 0x4u) != 0) parts.Add("AUTHORITY_MEASURE");
        if ((flags & ~0x7u) != 0) parts.Add($"reserved(0x{flags & ~0x7u:X})");
        return parts.Count == 0 ? "none" : string.Join("|", parts);
    }

    private static bool TryParseBpmIbbs(
        ReadOnlySpan<byte> bpmSlice,
        int biosEnd,
        out uint ibbsFlags,
        List<ProtectedRange> hashedSegments)
    {
        ibbsFlags = 0;
        int ibbsOff = bpmSlice.IndexOf(IbbsMagic);
        if (ibbsOff < 0 || ibbsOff + 0x20 > bpmSlice.Length)
            return false;

        var ibbs = bpmSlice.Slice(ibbsOff);
        // Header: 0x00 StructureId[8] "__IBBS__", 0x08 StructVersion, 0x09 SetNumber/Rsvd, 0x0A ElementSize(u16)
        // 0x0C Reserved(1) + SetNumber(1) + PBET(1) + Reserved(1) (or Flags at 0x10 in standard BtG/CBnT)
        ushort elemSize = BinaryCursor.ReadU16LE(ibbs, 0x0A);
        int ibbsLen = elemSize >= 0x20 && elemSize <= ibbs.Length ? elemSize : ibbs.Length;
        ibbs = ibbs.Slice(0, ibbsLen);

        ibbsFlags = BinaryCursor.ReadU32LE(ibbs, 0x10);

        // Scan for valid BPM_IBB_SEGMENT array preceded by SegmentCount (1 byte):
        // Each BPM_IBB_SEGMENT is 12 bytes: uint16 Reserved (0), uint16 Flags (0=Hashed, 1=NonHashed), uint32 Base, uint32 Size
        // First try structured parse past standard BtG/CBnT fixed prefix (offset >= 0x14), searching backward/forward for SegmentCount + N valid segments.
        for (int pos = 0x14; pos + 1 + 12 <= ibbs.Length; pos++)
        {
            byte segCount = ibbs[pos];
            if (segCount == 0 || segCount > 16)
                continue;
            int tableStart = pos + 1;
            int tableBytes = segCount * 12;
            if (tableStart + tableBytes > ibbs.Length)
                continue;

            bool allValid = true;
            var candidateSegs = new List<(ushort Flags, uint Base, uint Size, int FileOff)>();
            for (int s = 0; s < segCount; s++)
            {
                int sOff = tableStart + s * 12;
                ushort rsvd = BinaryCursor.ReadU16LE(ibbs, sOff);
                ushort flags = BinaryCursor.ReadU16LE(ibbs, sOff + 2);
                uint segBase = BinaryCursor.ReadU32LE(ibbs, sOff + 4);
                uint segSize = BinaryCursor.ReadU32LE(ibbs, sOff + 8);

                if (rsvd != 0 || flags > 1 || segBase < 0xFC000000u || segSize < 0x1000u || segSize > 0x04000000u ||
                    (ulong)segBase + segSize > 0x100000000UL)
                {
                    allValid = false;
                    break;
                }

                int fileOff = TranslateX86TopAddress(segBase, biosEnd);
                if (fileOff < 0 || fileOff + (int)segSize > biosEnd)
                {
                    allValid = false;
                    break;
                }

                candidateSegs.Add((flags, segBase, segSize, fileOff));
            }

            // Confirm trailing bytes align cleanly with end of IBBS element (0..8 bytes padding) or next "__" element tag
            int afterTable = tableStart + tableBytes;
            bool cleanEnd = (ibbs.Length - afterTable <= 8) ||
                            (afterTable + 2 <= ibbs.Length && ibbs[afterTable] == (byte)'_' && ibbs[afterTable + 1] == (byte)'_');

            if (allValid && cleanEnd && candidateSegs.Count == segCount)
            {
                int idx = 0;
                foreach (var (flags, segBase, segSize, fileOff) in candidateSegs)
                {
                    if ((flags & 1) == 0) // Bit 0 == 0 => HASHED by Boot Guard!
                    {
                        hashedSegments.Add(new ProtectedRange
                        {
                            Name = $"Boot Guard Hashed IBB Segment #{idx} (0x{segBase:X8})",
                            Offset = fileOff,
                            Length = (int)segSize,
                            Severity = SecuritySeverity.CriticalBrickRisk,
                            Reason = $"Hashed by Intel Boot Guard BPM __IBBS__ (Base=0x{segBase:X8}, Size=0x{segSize:X}). Any modification causes hardware boot halt.",
                        });
                    }
                    idx++;
                }
                return true;
            }
        }

        return true;
    }

    private static BootGuardProfile ClassifyBootGuardProfile(
        bool hasKm,
        bool hasBpm,
        bool unexpectedManifestData,
        int hashedSegmentCount)
    {
        // NOTE: the IBBS Flags dword (offset +0x10) is NOT {measured, verified, forced} — per Intel's
        // IBB_ELEMENT those bits are ENABLE_VTD (0x1), INITIAL_MEASURE_LOC3 (0x2) and AUTHORITY_MEASURE
        // (0x4). Verified-vs-Measured (and Force) is the CPU FPF profile (MFIT profile 5 = FVME) and is
        // not visible in the ROM, so a ROM-only tool must not claim either. All three provisioned boards
        // in the corpus carry Flags == 0x3 and were previously mislabelled "VerifiedAndMeasured".
        if (!hasKm && !hasBpm)
            return unexpectedManifestData ? BootGuardProfile.UnknownConfigured : BootGuardProfile.NotPresent;

        if (unexpectedManifestData)
            return BootGuardProfile.UnknownConfigured;

        if (hasKm != hasBpm)
            return BootGuardProfile.UnknownConfigured; // partial manifests: cannot trust the segment list

        if (hashedSegmentCount == 0)
            return BootGuardProfile.Disabled;

        return BootGuardProfile.Provisioned;
    }

    private static bool IsPrintableAscii(byte b) => b >= 0x20 && b <= 0x7E;

    /// <summary>
    /// Finds a magic string that appears as a standalone binary token (neighbours are not printable ASCII),
    /// so text mentions like "ERR_BAD_BGUP" or "Finished BGUP flashing" are not treated as structures.
    /// </summary>
    private static int FindBinaryMagic(ReadOnlySpan<byte> data, ReadOnlySpan<byte> magic)
    {
        int from = 0;
        while (from + magic.Length <= data.Length)
        {
            int rel = data.Slice(from).IndexOf(magic);
            if (rel < 0) return -1;
            int pos = from + rel;
            bool leftOk = pos == 0 || !IsPrintableAscii(data[pos - 1]);
            bool rightOk = pos + magic.Length >= data.Length || !IsPrintableAscii(data[pos + magic.Length]);
            if (leftOk && rightOk) return pos;
            from = pos + 1;
        }
        return -1;
    }

    private static bool IsIntelPlatform(ReadOnlySpan<byte> imageBytes, ContainerInfo container, bool fitPresent)
    {
        // AMD firmware can contain AMI/Insyde strings ("_AMIPFAT", "BGUP" error text) but cannot have Intel
        // BIOS Guard. Reject AMD EFS/PSP images before looking at Intel markers.
        if (AmdEfsParser.TryParse(imageBytes, out _)) return false;
        if (imageBytes.IndexOf("$PSP"u8) >= 0 && imageBytes.IndexOf("$BHD"u8) >= 0) return false;
        if (imageBytes.IndexOf("$PSP"u8) >= 0 && imageBytes.IndexOf("$BL2"u8) >= 0) return false;

        if (container.Regions.Any(r => r.Kind is FlashRegionKind.FlashDescriptor or FlashRegionKind.IntelMe))
            return true;
        if (IntelFlashDescriptor.TryParse(imageBytes, out _)) return true;
        if (fitPresent) return true;
        if (imageBytes.IndexOf("$FPT"u8) >= 0 && imageBytes.IndexOf("$MN2"u8) >= 0) return true;
        if (imageBytes.IndexOf("CSME"u8) >= 0) return true;
        return false;
    }

    private static bool AnalyzeIntelBiosGuard(
        ReadOnlySpan<byte> imageBytes,
        ContainerInfo container,
        bool fitPresent,
        List<SecurityFinding> findings)
    {
        int pfatOff = FindBinaryMagic(imageBytes, AmiPfatMagic);
        int bgupOff = pfatOff < 0 ? FindBinaryMagic(imageBytes, BgupMagic) : -1;

        if (pfatOff < 0 && bgupOff < 0)
            return false;

        int foundOff = pfatOff >= 0 ? pfatOff : bgupOff;
        string sig = pfatOff >= 0 ? "_AMIPFAT" : "BGUP";

        if (!IsIntelPlatform(imageBytes, container, fitPresent))
        {
            // Previously a bare string anywhere in the image fired INTEL_BIOS_GUARD on AMD boards
            // (ASUS ROG G513QY "_AMIPFAT", Lenovo P16s AMD "BGUP" UI strings). Downgrade to Info.
            findings.Add(new SecurityFinding
            {
                Code = "BIOS_GUARD_MARKERS_NON_INTEL",
                Severity = SecuritySeverity.Info,
                Title = $"'{sig}' marker on a non-Intel / unidentified platform — ignored",
                Details = $"Found binary '{sig}' token at 0x{foundOff:X} but the image has no Intel platform markers (IFD/FIT/CSME) or is an AMD EFS/PSP image. Not reporting Intel BIOS Guard.",
                Offset = foundOff,
                Length = sig.Length,
            });
            return false;
        }

        findings.Add(new SecurityFinding
        {
            Code = "INTEL_BIOS_GUARD",
            Severity = SecuritySeverity.Danger,
            Title = $"Intel BIOS Guard (PFAT / {sig}) Detected",
            Details = $"Found '{sig}' structure at 0x{foundOff:X} on an Intel platform. BIOS Guard blocks unsigned software SPI writes (AFU/FPT/EZ-Flash) via CPU-authenticated BGUP scripts — every flash-update packet must be OEM-signed.",
            Recommendation = "Use an external hardware SPI programmer (if Boot Guard is disabled) or a platform-specific BIOS Guard bypass.",
            Offset = foundOff,
            Length = sig.Length,
        });
        return true;
    }

    private static bool AnalyzeAmdPsb(
        ReadOnlySpan<byte> imageBytes,
        List<ProtectedRange> protectedRanges,
        List<SecurityFinding> findings)
    {
        if (!AmdEfsParser.TryParse(imageBytes, out var efs) || efs == null)
            return false;

        bool hasRtmKey = false;
        bool hasRtmSig = false;
        bool hasOemKey = false;
        bool hasSoftFuse = false;
        int sigOff = -1;
        int pspTables = 0;
        int pspEntries = 0;
        var pspTypes = new HashSet<byte>();
        int firstPspOffset = int.MaxValue;

        foreach (var dir in efs.Directories)
        {
            if (dir.IsBiosDirectory) continue;
            pspTables++;
            if (dir.FileOffset >= 0 && dir.FileOffset < firstPspOffset) firstPspOffset = dir.FileOffset;
            foreach (var e in dir.Entries)
            {
                pspEntries++;
                pspTypes.Add(e.Type);
                if (e.Type == 0x05) { hasRtmKey = true; if (sigOff < 0) sigOff = e.FileOffset; }
                if (e.Type == 0x07) { hasRtmSig = true; if (sigOff < 0) sigOff = e.FileOffset; }
                if (e.Type == 0x0A) { hasOemKey = true; }
                if (e.Type == 0x0B) { hasSoftFuse = true; }
            }
        }
        int pspOffset = firstPspOffset == int.MaxValue ? (efs.EfsOffset >= 0 ? efs.EfsOffset : 0) : firstPspOffset;
        string typeList = pspTypes.Count == 0 ? "none" : string.Join(",", pspTypes.OrderBy(t => t).Select(t => $"0x{t:X2}"));

        // A partial / BIOS-only update image (e.g. a Lenovo .FL1) carries only $PSP Image Slot Header entries
        // (0x48 / 0x4A) and no decodable primary/$PL2 PSP directory. PSB signing (0x05 / 0x07) cannot be
        // judged from such an image — report that explicitly instead of letting "Not detected" imply clean.
        bool hasPspDirectoryEvidence = pspTypes.Any(t => t is not (0x48 or 0x4A));
        if (!hasPspDirectoryEvidence)
        {
            if (pspEntries > 0)
            {
                findings.Add(new SecurityFinding
                {
                    Code = "AMD_PSB_UNDETERMINED",
                    Severity = SecuritySeverity.Info,
                    Title = "AMD PSB state cannot be judged from this image ($PSP carries only Image Slot Headers, no PSP directory)",
                    Details = $"AMD $PSP directory: {pspTables} table(s), {pspEntries} entries, types [{typeList}] — all Image Slot Header "
                              + $"entries (0x48/0x4A). The primary PSP directory (or the $PL2 it points at) is not present in this "
                              + $"partial/BIOS-only image, so PSB entries (0x05 BIOS RTM public key, 0x07 BIOS RTM signature) cannot be read. "
                              + $"This is NOT evidence that the image is PSB-free.",
                    Recommendation = "Judge PSB from a full SPI dump (or the vendor image that contains the PSP directory) and check PSB_STATUS on the CPU (SMN 0x10994 bit 24 / rdmsr 0xC00110A2 bit 0 / Platbox) before flashing a modified image on a PSB-family (Lenovo/Dell/HP) machine.",
                    Offset = pspOffset,
                });
            }
            return false;
        }

        // 0x0A OEM public key and 0x0B soft fuse chain are generic AMD boilerplate that appear on every
        // consumer board (AM4/AM5/WRX80/EPYC) and are NOT PSB evidence. PSB-ready images carry the
        // BIOS RTM public key (0x05) and the BIOS RTM signature (0x07); 0x07 is the signature that
        // fails boot on a PSB-fused CPU.
        if (!hasRtmKey && !hasRtmSig)
        {
            findings.Add(new SecurityFinding
            {
                Code = "AMD_PSB_NOT_PROVISIONED",
                Severity = SecuritySeverity.Info,
                Title = "AMD PSB not provisioned — parsed $PSP directory has no 0x05 / 0x07 entries",
                Details = $"AMD $PSP directories parsed: {pspTables} table(s), {pspEntries} entries, types [{typeList}]. "
                          + $"BIOS RTM public key (0x05)={hasRtmKey}, BIOS RTM signature (0x07)={hasRtmSig} — neither PSB signing entry is present, "
                          + $"so this image is not PSB-signed / PSB-ready. OEM public key (0x0A)={hasOemKey} and soft fuse chain (0x0B)={hasSoftFuse} "
                          + $"are generic AMD boilerplate and are NOT PSB evidence.",
                Recommendation = "Firmware-side result only: PSB fuse state is a CPU/OTP property and cannot be read from the ROM. Verify PSB_STATUS on the target CPU (SMN 0x10994 bit 24 / rdmsr 0xC00110A2 bit 0 / Platbox) before assuming PSB is inactive on a Lenovo/Dell/HP machine; keep an unmodified SPI backup.",
                Offset = pspOffset,
            });
            return false;
        }

        // 0x07 (BIOS RTM signature) is the object that fails boot on a PSB-fused CPU; 0x05 alone is only
        // the public key (Danger: PSB not fully provisioned).
        bool psbSigned = hasRtmSig;
        var severity = hasRtmSig ? SecuritySeverity.CriticalBrickRisk : SecuritySeverity.Danger;

        findings.Add(new SecurityFinding
        {
            Code = psbSigned ? "AMD_PSB_SIGNED" : "AMD_PSB_KEY_ONLY",
            Severity = severity,
            Title = !psbSigned
                ? "AMD PSP BIOS RTM public key present (no BIOS RTM signature) — PSB not fully provisioned"
                : hasRtmKey
                    ? "AMD Platform Secure Boot (PSB) BIOS RTM key + signature present"
                    : "AMD Platform Secure Boot (PSB) BIOS RTM signature present (0x05 key entry absent)",
            Details = $"AMD $PSP directory: BIOS RTM public key (0x05)={hasRtmKey}, BIOS RTM signature (0x07)={hasRtmSig}. "
                      + $"OEM public key (0x0A)={hasOemKey} and soft fuse chain (0x0B)={hasSoftFuse} are generic AMD boilerplate and are NOT PSB evidence. "
                      + (psbSigned
                          ? "If the CPU has PSB OTP fuses blown (common on Lenovo/Dell/HP Ryzen), modifying the BIOS Reset Image ($BHD 0x62) will prevent boot."
                          : "The BIOS Reset Image signature (0x07) is absent, so the image is not PSB-signed; check PSB_STATUS on the CPU before flashing."),
            Recommendation = "Verify whether the target CPU has PSB fused (SMN PSB_STATUS 0x10994 bit 24 / rdmsr 0xC00110A2 bit 0 / Platbox) before flashing a modified ROM; keep an unmodified SPI backup.",
            Offset = sigOff >= 0 ? sigOff : efs.EfsOffset,
        });

        if (hasRtmSig)
        {
            var seen = new HashSet<(int Offset, int Length)>();
            foreach (var b in efs.AllBiosEntries)
            {
                if (b.Type == 0x62 && b.FileOffset >= 0 && b.FileOffset < imageBytes.Length && b.Size > 0)
                {
                    if (!b.IsCompressed && (long)b.FileOffset + b.Size > imageBytes.Length)
                        continue;
                    int protLen = b.IsCompressed
                        ? (int)Math.Min(b.Size, (uint)(imageBytes.Length - b.FileOffset))
                        : (int)b.Size;
                    if (protLen <= 0 || !seen.Add((b.FileOffset, protLen))) continue;
                    protectedRanges.Add(new ProtectedRange
                    {
                        Name = "AMD PSB-Signed BIOS Reset Image ($BHD 0x62)",
                        Offset = b.FileOffset,
                        Length = protLen,
                        Severity = severity,
                        Reason = "Signed by AMD BIOS RTM signature ($PSP Type 0x07); fails boot on PSB-fused CPUs if modified.",
                    });
                }
            }
        }

        return psbSigned;
    }

    private static void AnalyzeIntelIfdLocks(ReadOnlySpan<byte> imageBytes, List<SecurityFinding> findings)
    {
        if (!IntelFlashDescriptor.TryParse(imageBytes, out var ifd) || ifd == null)
            return;

        if (!ifd.IsHostAccessUnlocked && ifd.HostMaster != null)
        {
            findings.Add(new SecurityFinding
            {
                Code = "INTEL_IFD_LOCKED",
                Severity = SecuritySeverity.Warning,
                Title = $"Intel Flash Descriptor (IFD v{ifd.Version}) Regions Locked",
                Details = $"FLMSTR1 (0x{ifd.HostMaster.RawValue:X8}) restricts Host CPU read/write access to one or more SPI regions (ReadMask=0x{ifd.HostMaster.ReadAccessMask:X}, WriteMask=0x{ifd.HostMaster.WriteAccessMask:X}).",
                Recommendation = "Software flashing of Descriptor/ME/GbE regions will fail unless unlocked via IntelFlashDescriptor.UnlockHostAccess() and flashed externally or via HDA_SDO pin override.",
                Offset = ifd.HostMaster.Offset,
                Length = 4,
            });
        }
    }

    private static (bool HasSignature, string? Kind) AnalyzeVendorSignaturesAndBoundaries(
        ReadOnlySpan<byte> imageBytes,
        ContainerInfo container,
        List<ProtectedRange> protectedRanges,
        List<SecurityFinding> findings)
    {
        bool hasSig = container.IsSigned;
        string? sigKind = container.IsSigned ? container.WrapperKind.ToString() : null;

        if (imageBytes.IndexOf(IFlashBiosCer) >= 0)
        {
            hasSig = true;
            sigKind ??= "Insyde $_IFLASH_BIOSCER";
        }
        else if (imageBytes.IndexOf(Rsa2048Sha256SectionGuidBytes) >= 0)
        {
            hasSig = true;
            sigKind ??= "UEFI RSA2048-SHA256 Signed Section";
        }

        if (hasSig)
        {
            findings.Add(new SecurityFinding
            {
                Code = "VENDOR_CAPSULE_SIGNATURE",
                Severity = SecuritySeverity.Warning,
                Title = $"Vendor Signature Detected ({sigKind})",
                Details = "Flash-time vendor signature (PKCS#7/RSA) is present. Built-in OEM flash utilities reject modified images.",
                Recommendation = "Strip outer wrapper and flash via hardware SPI programmer (when Boot Guard/PSB are disabled) or use vendor recovery/FlashBack if unsigned flashing is allowed.",
            });
        }

        if (container.IsPartialUpdate)
        {
            findings.Add(new SecurityFinding
            {
                Code = "PARTIAL_UPDATE_IMAGE",
                Severity = SecuritySeverity.Danger,
                Title = "Partial BIOS Update Image (Not a Full SPI Dump)",
                Details = "Image does not contain an Intel Flash Descriptor or AMD EFS and appears to be a BIOS-region-only update.",
                Recommendation = "NEVER flash directly to an erased SPI chip with a programmer; splice this BIOS region into a full factory SPI dump preserving IFD, ME, GbE, and VPD/DMI.",
            });
        }

        foreach (var r in container.Regions)
        {
            if (r.Kind == FlashRegionKind.BootBlock && r.Length > 0)
            {
                protectedRanges.Add(new ProtectedRange
                {
                    Name = r.Name,
                    Offset = r.Offset,
                    Length = r.Length,
                    Severity = SecuritySeverity.CriticalBrickRisk,
                    Reason = "Legacy BIOS BootBlock contains the x86 reset vector (FFFF:FFF0) and crisis recovery stub. Modifying it risks permanent brick.",
                });
            }
        }

        return (hasSig, sigKind);
    }

    /// <summary>
    /// Parses all Intel FIT entries from <paramref name="imageBytes"/> using the architectural pointer at BIOS_END - 0x40
    /// (with fallback scan for "_FIT_   ").
    /// </summary>
    public static List<IntelFitEntry> ParseFitEntries(
        ReadOnlySpan<byte> imageBytes,
        ContainerInfo? container,
        out int fitOffset,
        out bool checksumValid)
    {
        var entries = new List<IntelFitEntry>();
        fitOffset = -1;
        checksumValid = true;

        int biosEnd = DetermineBiosEndOffset(imageBytes, container ?? new ContainerInfo());
        if (biosEnd < 0x100 || biosEnd > imageBytes.Length)
            return entries;

        uint fitPtr = BinaryCursor.ReadU32LE(imageBytes, biosEnd - 0x40);
        int off = TranslateX86TopAddress(fitPtr, biosEnd);
        if (off < 0 || off + 16 > biosEnd || !imageBytes.Slice(off, 8).SequenceEqual(FitHeaderMagic))
        {
            int scanStart = Math.Max(0, biosEnd - Math.Min(biosEnd, 0x400000));
            int rel = imageBytes.Slice(scanStart, biosEnd - scanStart).IndexOf(FitHeaderMagic);
            if (rel < 0) return entries;
            off = scanStart + rel;
        }

        if (off + 16 > biosEnd) return entries;
        int count = BinaryCursor.ReadU24LE(imageBytes, off + 8);
        byte hdrTypeCv = imageBytes[off + 14];
        if ((hdrTypeCv & 0x7F) != 0x00 || count < 1 || count > 512 || off + count * 16 > biosEnd)
            return entries;

        fitOffset = off;
        bool cv = (hdrTypeCv & 0x80) != 0;
        checksumValid = !cv || Checksums.VerifySum8(imageBytes.Slice(off, count * 16));

        for (int i = 0; i < count; i++)
        {
            int eOff = off + i * 16;
            ulong addr = BinaryCursor.ReadU64LE(imageBytes, eOff);
            int sz = BinaryCursor.ReadU24LE(imageBytes, eOff + 8);
            ushort ver = BinaryCursor.ReadU16LE(imageBytes, eOff + 12);
            byte typeCv = imageBytes[eOff + 14];
            byte csum = imageBytes[eOff + 15];
            int fOff = i > 0 && addr <= 0xFFFFFFFFUL ? TranslateX86TopAddress((uint)addr, biosEnd) : (i == 0 ? off : -1);

            entries.Add(new IntelFitEntry
            {
                Address = addr,
                SizeField = sz,
                Version = ver,
                Type = (byte)(typeCv & 0x7F),
                ChecksumValidFlag = (typeCv & 0x80) != 0,
                Checksum = csum,
                FileOffset = fOff,
            });
        }

        return entries;
    }

    /// <summary>
    /// Post-mod FIT pointer auditor: verifies FIT header checksum and confirms every Type 0x01 (Microcode)
    /// and Type 0x07 (IBB) entry still points to valid structures inside the image.
    /// </summary>
    public static VerificationCheck ValidateFitPointers(ReadOnlySpan<byte> imageBytes, ContainerInfo? container = null)
    {
        var entries = ParseFitEntries(imageBytes, container, out int fitOff, out bool csumOk);
        if (fitOff < 0 || entries.Count == 0)
        {
            return new VerificationCheck
            {
                Name = "Intel FIT Pointer Audit",
                Passed = true,
                Detail = "No Intel FIT table present",
            };
        }

        int ucodeTotal = 0, ucodeValid = 0, ibbTotal = 0, ibbValid = 0;
        var issues = new List<string>();
        if (!csumOk) issues.Add("FIT header C_V checksum invalid");

        int biosEnd = DetermineBiosEndOffset(imageBytes, container ?? new ContainerInfo());
        foreach (var e in entries)
        {
            if (e.Type == 0x01) // Microcode
            {
                ucodeTotal++;
                if (e.FileOffset >= 0 && e.FileOffset + 48 <= biosEnd)
                {
                    uint hdrVer = BinaryCursor.ReadU32LE(imageBytes, e.FileOffset);
                    uint ldrRev = BinaryCursor.ReadU32LE(imageBytes, e.FileOffset + 0x14);
                    // Unused FIT microcode slot pointing to erased 0xFF flash is normal on some boards; only flag non-erased garbage
                    if ((hdrVer == 1 && ldrRev == 1) || hdrVer == 0xFFFFFFFFu)
                        ucodeValid++;
                    else
                        issues.Add($"FIT Type 0x01 @ 0x{e.FileOffset:X} invalid uCode hdr (ver=0x{hdrVer:X})");
                }
                else
                {
                    issues.Add($"FIT Type 0x01 addr 0x{e.Address:X} out of ROM bounds");
                }
            }
            else if (e.Type == 0x07) // BIOS Startup Module (IBB)
            {
                ibbTotal++;
                int ibbBytes = e.SizeField * 16;
                if (e.FileOffset >= 0 && ibbBytes > 0 && e.FileOffset + ibbBytes <= biosEnd)
                    ibbValid++;
                else
                    issues.Add($"FIT Type 0x07 IBB addr 0x{e.Address:X} (size 0x{ibbBytes:X}) out of ROM bounds");
            }
        }

        return new VerificationCheck
        {
            Name = "Intel FIT Pointer Audit",
            Passed = issues.Count == 0,
            Detail = issues.Count == 0
                ? $"FIT @ 0x{fitOff:X}: checksum OK, uCode {ucodeValid}/{ucodeTotal} valid, IBB {ibbValid}/{ibbTotal} valid"
                : string.Join("; ", issues),
        };
    }

    private static void AnalyzeHpSureStart(ReadOnlySpan<byte> imageBytes, List<SecurityFinding> findings)
    {
        int off = imageBytes.IndexOf(HpSureStartA);
        if (off < 0) off = imageBytes.IndexOf(HpSureStartB);
        if (off < 0) return;

        findings.Add(new SecurityFinding
        {
            Code = "HP_SURE_START",
            Severity = SecuritySeverity.CriticalBrickRisk,
            Title = "HP Sure Start Hardware Self-Healing Detected",
            Details = $"Found HP Sure Start marker at 0x{off:X}. Commercial HP platforms store a hardware-verified backup Boot Block on a secondary EC SPI chip and automatically overwrite modified main-flash boot code.",
            Recommendation = "Treat this image as hardware-locked/unmoddable for persistent flash edits; inspect read-only or use zero-flash runtime tools where permitted.",
            Offset = off,
        });
    }

    private static int DetermineBiosEndOffset(ReadOnlySpan<byte> imageBytes, ContainerInfo container)
    {
        int imgLen = imageBytes.Length;
        var bios = container.Regions.FirstOrDefault(r => r.Kind == FlashRegionKind.Bios && r.Length > 0 && r.EndOffset <= imgLen);
        if (bios != null)
            return bios.EndOffset;

        if (IntelFlashDescriptor.TryParse(imageBytes, out var ifd) && ifd != null)
        {
            var ifdBios = ifd.Regions.FirstOrDefault(r => r.Index == 1 && r.IsUsed && r.Length > 0);
            if (ifdBios != null && ifdBios.Base + ifdBios.Length <= imgLen)
                return ifdBios.Base + ifdBios.Length;
        }

        return imgLen;
    }

    private static int TranslateX86TopAddress(uint physAddr, int biosEnd)
    {
        if (physAddr < 0xF0000000u)
            return -1;
        ulong distFromTop = 0x100000000UL - physAddr;
        long off = biosEnd - (long)distFromTop;
        return off >= 0 && off < biosEnd ? (int)off : -1;
    }
}
