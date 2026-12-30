using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Ffs;

/// <summary>
/// Same-region replacement inside a decoded section blob (e.g., image swap or direct section patch).
/// </summary>
public sealed class BlobPatch
{
    public int Off { get; init; }
    public byte[] Data { get; init; } = Array.Empty<byte>();
    public string What { get; init; } = "";
    public int Seq { get; init; }
}

/// <summary>
/// Context for double-compressed Setup files whose HII/IFR payload sits behind a nested
/// LZMA section inside the decoded blob (fixes v1 SecRomOff=-1 write-back gap).
/// </summary>
public sealed class InnerPayloadCtx
{
    public int FileOff { get; init; }
    public int FileLen { get; init; }
    public int FileHdr { get; init; }
    public int SecOff { get; init; }
    public int SecLen { get; init; }
    public int SecHdr { get; init; }
    public int PayOff { get; init; }
    public int StreamOff { get; init; }
    public int StreamLen { get; init; }
    public int PostLen { get; init; }
    public int FvOff { get; init; }
    public byte Props { get; init; }
    public uint Dic { get; init; }
    public byte[] Decoded { get; init; } = Array.Empty<byte>();
    public byte[] Pre { get; init; } = Array.Empty<byte>();
    public byte[] Post { get; init; } = Array.Empty<byte>();
    public byte[] Payload { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// Detailed diagnostic report from a single section rebuild operation.
/// </summary>
public sealed class FfRebuildReport
{
    public byte[] Rom { get; set; } = Array.Empty<byte>();
    public byte[] Blob { get; set; } = Array.Empty<byte>();
    public int SecOff { get; set; }
    public int DecOff { get; set; }
    public uint OrigSecSize { get; set; }
    public uint NewSecSize { get; set; }
    public uint OrigFileSize { get; set; }
    public uint NewFileSize { get; set; }
    public bool SizeFieldsKept { get; set; }
    public int OrigPayloadLen { get; set; }
    public int FramedLen { get; set; }
    public int Splices { get; set; }
    public int ActedSplices { get; set; }
    public int InnerPatchedFiles { get; set; }
    public int InnerPatchedSections { get; set; }
    public bool InnerFv { get; set; }
    public bool GapPreserved { get; set; }
    public int GapStart { get; set; }
    public int GapLen { get; set; }
    public List<(int Off, int Len, byte[] Val, string What)> PatchedFields { get; } = new();
    public List<string> Warnings { get; } = new();
    public string Desc { get; set; } = "";
}

/// <summary>
/// Universal UEFI Firmware Volume / FFS rebuilder.
/// Preserves all hardware-validated v1 RomWriter invariants (Tier-0 verbatim no-edit, marked-first gap mode,
/// _FIT_ island-preserving mixed gaps, factory-validated FileIcRule/DataCksumRule, OutOff coordinate mapping,
/// InnerPayloadCtx double-compressed Setup support) and adds TianoGuid/AMD-Zlib/Brotli/LZMA86 re-encoding,
/// multi-section transactional <see cref="ApplyPlan"/>, and MMTool-class FFS Extract/Replace/Insert/Delete.
/// </summary>
public static class FfRebuilder
{
    private sealed class Acted
    {
        public int Off, Delta, PrevLen;
    }

    /// <summary>
    /// Returns true if the section can be re-encoded back into the ROM (includes TianoGuid AD8012A3,
    /// AMI-LZMA, LZMA-HP/MS, LZMA86, Tiano/EFI1.1, AMD-Zlib, Brotli, GZip, and RAW).
    /// </summary>
    public static bool ReEncodable(ReadOnlySpan<byte> rom, FfSection sec, CodecRegistry? codecs = null)
    {
        if (sec.Decoded == null) return false;
        var reg = codecs ?? CodecRegistry.Default;

        if (sec.Type == 0x01)
        {
            return sec.Codec switch
            {
                "RAW" => true,
                "AMI-LZMA" => CanEncode(reg, CodecId.Lzma),
                "LZMAF86" => CanEncode(reg, CodecId.Lzma86),
                "TIANO" => CanEncode(reg, CodecId.Tiano),
                "EFI11" => CanEncode(reg, CodecId.Efi11) || CanEncode(reg, CodecId.Tiano),
                _ => false,
            };
        }

        if (sec.Type == 0x02 && sec.Guid != null)
        {
            int gOff = sec.Off + sec.HdrSize;
            if (UefiGuids.IsLzmaGuided(rom, gOff)) return CanEncode(reg, CodecId.Lzma);
            if (UefiGuids.GuidEquals(rom, gOff, UefiGuids.TianoGuidBytes)) return CanEncode(reg, CodecId.Tiano) || CanEncode(reg, CodecId.Efi11);
            if (UefiGuids.GuidEquals(rom, gOff, UefiGuids.LzmaF86GuidBytes)) return CanEncode(reg, CodecId.Lzma86);
            if (UefiGuids.IsAmdZlibGuided(rom, gOff)) return true; // CodecRegistry or built-in BCL
            if (UefiGuids.GuidEquals(rom, gOff, UefiGuids.BrotliGuidBytes)) return true;
            if (UefiGuids.GuidEquals(rom, gOff, UefiGuids.GzipGuidBytes)) return true;
        }
        return false;
    }

    private static bool CanEncode(CodecRegistry reg, CodecId id) =>
        reg.TryGet(id, out var c) && c != null && c.CanEncode;

    /// <summary>
    /// Rebuilds the ROM after modifying the decoded payload of section <paramref name="secOff"/>.
    /// </summary>
    public static FfRebuildReport Rebuild(
        byte[] rom,
        int secOff,
        byte[] work,
        int decOff,
        IReadOnlyList<SpliceEvent> evs,
        IReadOnlyList<BlobPatch>? patches = null,
        CodecRegistry? codecs = null)
    {
        var reg = codecs ?? CodecRegistry.Default;
        var rep = new FfRebuildReport { SecOff = secOff, DecOff = decOff, Splices = evs.Count };

        var rw = new FfWalker(rom, reg);
        var loc = rw.LocateSection(secOff)
            ?? throw new InvalidOperationException($"No FFS section covering ROM offset 0x{secOff:X8} (walked {rw.Vols.Count} volumes).");
        var vol = loc.Vol;
        var file = loc.File;
        var sec = loc.Sec;
        if (sec.Off != secOff)
            rep.Warnings.Add($"secOff 0x{secOff:X8} lies inside section 0x{sec.Off:X8}; using section start");
        if (!ReEncodable(rom, sec, reg))
            throw new InvalidOperationException($"Section 0x{sec.Off:X8} is not re-encodable (type={sec.Type:X2}, codec={sec.Codec ?? "-"}).");
        if (sec.Decoded == null)
            throw new InvalidOperationException($"Section 0x{sec.Off:X8}: decode failed - cannot rebuild.");

        byte[] decoded = sec.Decoded;
        int pay = sec.Off + sec.DataOffset;
        int secEnd = sec.Off + (int)sec.Size;
        int origPayloadLen = (int)sec.Size - sec.DataOffset;
        rep.OrigSecSize = sec.Size;
        rep.OrigFileSize = file.Size;
        rep.OrigPayloadLen = origPayloadLen;

        // -- 2. Place work blob back into decoded blob.
        byte[] full;
        if (decOff == 0 && work.Length != decoded.Length)
        {
            full = (byte[])work.Clone();
        }
        else
        {
            if (decOff < 0 || decOff + work.Length > decoded.Length)
                throw new InvalidOperationException($"decOff 0x{decOff:X8} + work {work.Length:N0} B exceeds decoded blob {decoded.Length:N0} B.");
            full = new byte[decoded.Length];
            Buffer.BlockCopy(decoded, 0, full, 0, decoded.Length);
            Buffer.BlockCopy(work, 0, full, decOff, work.Length);
        }

        // -- 2b. Tier-0 VERBATIM no-edit fallback (zero movement on any board).
        if (evs.Count == 0 && (patches == null || patches.Count == 0)
            && full.Length == decoded.Length && full.AsSpan().SequenceEqual(decoded))
        {
            rep.Rom = (byte[])rom.Clone();
            rep.Blob = (byte[])decoded.Clone();
            rep.NewSecSize = sec.Size;
            rep.NewFileSize = file.Size;
            rep.SizeFieldsKept = true;
            rep.Desc = $"sec 0x{sec.Off:X8} payload {origPayloadLen:N0}->{origPayloadLen:N0} [verbatim no-edit] file 0x{file.Off:X8} size {file.Size:N0}, zero movement";
            return rep;
        }

        // -- 3. Materialize splices in blob coordinates.
        var shifted = new List<SpliceEvent>(evs.Count);
        foreach (var e in evs)
            shifted.Add(new SpliceEvent { Off = e.Off + decOff, Prev = e.Prev, Next = e.Next, Desc = e.Desc });

        var (blob, matWarns) = Splicer.Materialize(full, shifted, out var outOffs);
        foreach (var w in matWarns) rep.Warnings.Add("materialize: " + w);

        var acted = new List<Acted>();
        long netDelta = 0;
        for (int i = 0; i < shifted.Count; i++)
        {
            if (outOffs[i] < 0) continue;
            int d = shifted[i].Next.Length - shifted[i].Prev.Length;
            acted.Add(new Acted { Off = shifted[i].Off, Delta = d, PrevLen = shifted[i].Prev.Length });
            netDelta += d;
        }
        rep.ActedSplices = acted.Count;
        acted.Sort((a, b) => a.Off.CompareTo(b.Off));
        if ((long)blob.Length - full.Length != netDelta)
            throw new InvalidOperationException($"Materialize net {blob.Length - full.Length:+#;-#;0} != sum of acted deltas {netDelta:+#;-#;0}.");

        // -- 4. Inner FV walk (original coords) & size-field attribution.
        var patchOff = new List<int>();
        var patchLen = new List<int>();
        var patchVal = new List<byte[]>();
        var patchWhat = new List<string>();
        var innerCksum = new List<(FfFile F, long NewSize, int Rule)>();

        void AddPatch(int origOff, int len, byte[] val, string what)
        {
            foreach (var a in acted)
            {
                bool hits = a.PrevLen > 0
                    ? a.Off < origOff + len && a.Off + a.PrevLen > origOff
                    : a.Off > origOff && a.Off < origOff + len;
                if (hits)
                    throw new InvalidOperationException($"Splice event @0x{a.Off:X8} intersects {what} at 0x{origOff:X8} ({len} B).");
            }
            int oo = OutOff(origOff, acted);
            patchOff.Add(oo);
            patchLen.Add(len);
            patchVal.Add(val);
            patchWhat.Add(what);
            rep.PatchedFields.Add((oo, len, val, what));
        }

        var (ivol, _) = FfWalker.WalkInnerFv(full, reg);
        bool inner = ivol != null && ivol.Files.Count > 0;
        rep.InnerFv = inner;
        var allFiles = new List<FfFile>();
        var fileDelta = new Dictionary<int, long>();

        if (!inner)
        {
            rep.Warnings.Add("decoded blob has no walkable inner FV - inner size fields not patched");
        }
        else
        {
            var allVols = new List<FfVolume>();
            void Collect(FfVolume? v)
            {
                if (v == null) return;
                allVols.Add(v);
                foreach (var f in v.Files) { allFiles.Add(f); if (f.EmbeddedVol != null) Collect(f.EmbeddedVol); }
            }
            Collect(ivol);

            foreach (var v in allVols)
            {
                long fv = ReadLe64(full, v.Off + 0x20);
                long d = 0;
                foreach (var a in acted)
                    if (a.Off >= v.Off && a.Off < v.Off + fv) d += a.Delta;
                if (d == 0) continue;
                AddPatch(v.Off + 0x20, 8, LeBytes(fv + d, 8), $"FvLen @0x{v.Off + 0x20:X8}");

                // The Sum16 base-header checksum covers FvLen: keep the inner FV header valid after the size edit.
                int fvHdrLen = BinaryPrimitives.ReadUInt16LittleEndian(full.AsSpan(v.Off + 0x30, 2));
                if (fvHdrLen >= 0x38 && v.Off + fvHdrLen <= full.Length)
                {
                    byte[] fvHdr = new byte[fvHdrLen];
                    Buffer.BlockCopy(full, v.Off, fvHdr, 0, fvHdrLen);
                    WriteLe(fvHdr, 0x20, fv + d, 8);
                    ushort fvCk = Checksums.FixSum16LEInPlace(fvHdr, 0x32);
                    if ((ushort)ReadLe16(full, v.Off + 0x32) != fvCk)
                        AddPatch(v.Off + 0x32, 2, LeBytes(fvCk, 2), $"inner FV header checksum @0x{v.Off + 0x32:X8}");
                }
            }

            foreach (var v in allVols)
            {
                if (v.Off < 8) continue;
                if (full[v.Off - 8] != 0xFF || full[v.Off - 7] != 0xFF || full[v.Off - 6] != 0xFF) continue;
                long fv = ReadLe64(full, v.Off + 0x20);
                long d = 0;
                foreach (var a in acted)
                    if (a.Off >= v.Off && a.Off < v.Off + fv) d += a.Delta;
                if (d == 0) continue;
                long es = ReadLe32(full, v.Off - 4);
                if (es + d < 0 || es + d > 0xFFFFFFFF)
                    throw new InvalidOperationException($"ext-hdr ExtSize @0x{v.Off - 4:X8}: patched size {es + d} out of u32 range.");
                AddPatch(v.Off - 4, 4, LeBytes(es + d, 4), $"ext-hdr ExtSize @0x{v.Off - 4:X8}");
            }

            var secDelta = new Dictionary<int, long>();
            int unattributed = 0;
            foreach (var a in acted)
            {
                FfFile? ff = null;
                foreach (var f in allFiles)
                    if (a.Off >= f.Off && a.Off < f.Off + (int)f.Size) { ff = f; break; }
                if (ff == null) { unattributed++; continue; }
                fileDelta[ff.Off] = fileDelta.TryGetValue(ff.Off, out long fd) ? fd + a.Delta : a.Delta;

                FfSection? ss = null;
                foreach (var s in ff.Sections)
                    if (a.Off >= s.Off && a.Off < s.Off + (int)s.Size) { ss = s; break; }
                if (ss != null) secDelta[ss.Off] = secDelta.TryGetValue(ss.Off, out long sd) ? sd + a.Delta : a.Delta;
            }
            if (unattributed > 0)
                rep.Warnings.Add($"{unattributed} splice event(s) not inside any inner file (gap/free space)");

            foreach (var f in allFiles)
            {
                if (!fileDelta.TryGetValue(f.Off, out long d) || d == 0) continue;
                long nv = (long)f.Size + d;
                if (nv < 0 || nv > 0xFFFFFFFF) throw new InvalidOperationException($"inner file 0x{f.Off:X8}: patched size {nv} out of range.");
                int so = f.HdrSize == 24 ? 20 : 24, sn = f.HdrSize == 24 ? 3 : (f.HdrSize == 28 ? 4 : 8);
                byte[] fhdr = new byte[f.HdrSize];
                Buffer.BlockCopy(full, f.Off, fhdr, 0, f.HdrSize);
                int icRule = FileIcRule(fhdr, f.HdrSize);
                WriteLe(fhdr, so, nv, sn);
                AddPatch(f.Off + so, sn, fhdr[so..(so + sn)], $"inner file Size @0x{f.Off + so:X8}");
                if (icRule > 0)
                {
                    FileIcFix(fhdr, f.HdrSize, icRule);
                    AddPatch(f.Off + 16, 1, new[] { fhdr[16] }, $"inner file IC lo @0x{f.Off + 16:X8}");
                }
                else
                    rep.Warnings.Add($"inner file 0x{f.Off:X8}: IntegrityCheck lo NOT recomputed");

                if ((f.Attr & 0x40) != 0)
                {
                    int tRule = DataCksumRule(full[f.Off + 0x11], full, f.Off + f.HdrSize, (int)f.Size - f.HdrSize);
                    if (tRule >= 0) innerCksum.Add((f, nv, tRule));
                    else rep.Warnings.Add($"inner file 0x{f.Off:X8}: data checksum NOT recomputed");
                }
                rep.InnerPatchedFiles++;
            }

            foreach (var f in allFiles)
            {
                foreach (var s in f.Sections)
                {
                    if (!secDelta.TryGetValue(s.Off, out long d) || d == 0) continue;
                    long nv = (long)s.Size + d;
                    if (nv < 0 || nv > 0xFFFFFF) throw new InvalidOperationException($"inner section 0x{s.Off:X8}: patched size {nv} out of range.");
                    if (s.HdrSize == 4) AddPatch(s.Off, 3, LeBytes(nv, 3), $"inner section Size @0x{s.Off:X8}");
                    else if (s.HdrSize == 8) AddPatch(s.Off + 4, 4, LeBytes(nv, 4), $"inner section Size @0x{s.Off + 4:X8}");
                    rep.InnerPatchedSections++;
                }
            }
        }

        // -- 5. Apply size-field patches (sorted, non-overlapping).
        if (patchOff.Count > 0)
        {
            var order = Enumerable.Range(0, patchOff.Count).OrderBy(i => patchOff[i]).ToArray();
            int prevEnd = -1;
            foreach (int i in order)
            {
                if (patchOff[i] < prevEnd)
                    throw new InvalidOperationException($"Patched fields overlap at output 0x{patchOff[i]:X8} ({patchWhat[i]}).");
                prevEnd = patchOff[i] + patchLen[i];
            }
            foreach (int i in order) Buffer.BlockCopy(patchVal[i], 0, blob, patchOff[i], patchLen[i]);
        }

        // -- 5b. Blob-level patches (dedup last-wins by Seq when sharing Off).
        if (patches != null && patches.Count > 0)
        {
            var deduped = patches
                .GroupBy(p => p.Off)
                .Select(g => g.OrderBy(x => x.Seq).Last())
                .ToList();

            var ptrans = new List<(int OutOff, BlobPatch Pt)>();
            foreach (var pt in deduped)
            {
                if (pt.Off < 0 || pt.Off + pt.Data.Length > full.Length)
                    throw new InvalidOperationException($"Blob patch '{pt.What}' @0x{pt.Off:X8}+{pt.Data.Length:N0} outside original blob.");
                foreach (var a in acted)
                {
                    bool hits = a.PrevLen > 0
                        ? a.Off < pt.Off + pt.Data.Length && a.Off + a.PrevLen > pt.Off
                        : a.Off > pt.Off && a.Off < pt.Off + pt.Data.Length;
                    if (hits)
                        throw new InvalidOperationException($"Splice event @0x{a.Off:X8} intersects blob patch '{pt.What}' at 0x{pt.Off:X8}.");
                }
                int oo = OutOff(pt.Off, acted);
                if (oo + pt.Data.Length > blob.Length)
                    throw new InvalidOperationException($"Blob patch '{pt.What}' shifted outside blob bounds.");
                ptrans.Add((oo, pt));
            }
            var porder = ptrans.OrderBy(t => t.OutOff).ToList();
            for (int i = 1; i < porder.Count; i++)
                if (porder[i].OutOff < porder[i - 1].OutOff + porder[i - 1].Pt.Data.Length)
                    throw new InvalidOperationException($"Blob patches overlap: '{porder[i - 1].Pt.What}' and '{porder[i].Pt.What}'.");
            foreach (var (oo, pt) in ptrans) Buffer.BlockCopy(pt.Data, 0, blob, oo, pt.Data.Length);
        }

        // Inner-file data checksums on final blob content.
        foreach (var (f, nv, rule) in innerCksum)
        {
            int hOut = OutOff(f.Off, acted);
            int ckLen = (int)nv - f.HdrSize - (rule == 1 ? 2 : 0);
            if (hOut < 0 || hOut + nv > blob.Length || ckLen < 0)
                throw new InvalidOperationException($"inner file 0x{f.Off:X8}: data-checksum range out of blob.");
            blob[hOut + 0x11] = Cksum8(blob, hOut + f.HdrSize, ckLen);
        }

        // Inner-FV FFS files edited in place (blob patch / in-place work edit, no splice): the splice-driven list
        // above never sees them, so re-derive their attributed data checksum (and header IntegrityCheck when the
        // header itself was touched) on the final blob content. Only a same-length rebuild keeps the blob
        // coordinates comparable with the original decoded payload.
        if (inner && full.Length == decoded.Length)
        {
            foreach (var f in allFiles)
            {
                if (fileDelta.TryGetValue(f.Off, out long fd) && fd != 0) continue; // size edited: handled above
                int len = (int)f.Size;
                if (f.HdrSize < 24 || len < f.HdrSize || f.Off < 0 || f.Off + len > decoded.Length) continue;
                int hOut = OutOff(f.Off, acted);
                if (hOut < 0 || hOut + len > blob.Length) continue;
                if (blob.AsSpan(hOut, len).SequenceEqual(decoded.AsSpan(f.Off, len))) continue;

                bool headerChanged = false;
                for (int i = 0; i < f.HdrSize; i++)
                {
                    if (i is 0x10 or 0x11) continue;
                    if (blob[hOut + i] != decoded[f.Off + i]) { headerChanged = true; break; }
                }
                if (headerChanged)
                {
                    int icRule = FileIcRule(HexUtil.Slice(decoded, f.Off, f.HdrSize), f.HdrSize);
                    if (icRule > 0)
                    {
                        byte[] h1 = HexUtil.Slice(blob, hOut, f.HdrSize);
                        FileIcFix(h1, f.HdrSize, icRule);
                        blob[hOut + 16] = h1[16];
                    }
                    else rep.Warnings.Add($"inner file 0x{f.Off:X8}: header IntegrityCheck NOT recomputed");
                }

                if ((f.Attr & 0x40) == 0) continue;
                int dRule = DataCksumRule(decoded[f.Off + 0x11], decoded, f.Off + f.HdrSize, len - f.HdrSize);
                if (dRule < 0)
                {
                    rep.Warnings.Add($"inner file 0x{f.Off:X8}: data checksum NOT recomputed");
                    continue;
                }
                blob[hOut + 0x11] = Cksum8(blob, hOut + f.HdrSize, len - f.HdrSize - (dRule == 1 ? 2 : 0));
            }
        }

        // -- 6. Re-encode blob using the section's original codec & parameters.
        var (framed, marked, gap, encInfo) = EncodeSectionPayload(rom, sec, pay, origPayloadLen, blob, reg, rep.Warnings);
        int newSecSize = gap ? (int)sec.Size : (int)sec.Size - origPayloadLen + framed.Length;
        rep.NewSecSize = (uint)newSecSize;
        rep.FramedLen = framed.Length;
        rep.SizeFieldsKept = gap;

        // -- 7. Outer FV rebuild with fill-byte detection & island-preserving mixed gap.
        byte fill = vol.EmptyByte;
        byte[]? gapOrig = null;
        if (vol.Files.Count > 0)
        {
            var lf = vol.Files[^1];
            int lastEnd = Math.Min(UefiGuids.Align8(lf.Off + (int)lf.Size), vol.Vend);
            if (lastEnd < vol.Vend)
            {
                bool allFF = true, all00 = true;
                long nFF = 0;
                for (int i = lastEnd; i < vol.Vend; i++)
                {
                    byte b = rom[i];
                    if (b != 0xFF) allFF = false;
                    if (b != 0x00) all00 = false;
                    if (b == 0xFF) nFF++;
                }
                if (allFF) fill = 0xFF;
                else if (all00) fill = 0x00;
                else
                {
                    fill = nFF * 2 > vol.Vend - lastEnd ? (byte)0xFF : (byte)0x00;
                    gapOrig = new byte[vol.Vend - lastEnd];
                    Buffer.BlockCopy(rom, lastEnd, gapOrig, 0, gapOrig.Length);
                    rep.GapPreserved = true;
                    rep.GapStart = lastEnd;
                    rep.GapLen = gapOrig.Length;
                    rep.Warnings.Add($"mixed free space 0x{lastEnd:X8}..0x{vol.Vend:X8}: fill=0x{fill:X2}, gap tail preserved verbatim");
                }
            }
        }

        long newFileSize = (long)file.Size + (newSecSize - (int)sec.Size);
        if (newFileSize < 0 || newFileSize > 0xFFFFFFFF)
            throw new InvalidOperationException($"Target file patched size {newFileSize} out of range.");

        // Fixed-address/XIP and non-default-alignment files must never be silently relocated by the
        // sequential FV body relayout below (which shifts every file after the target when the section
        // grows/shrinks). Predict each file's new offset and refuse the same way ReplaceFfsFile does.
        if (vol.Files.Count > 0)
        {
            int predict = vol.BodyOff;
            foreach (var pf in vol.Files)
            {
                if ((long)pf.Off + pf.Size > rom.Length) break;
                if (!ReferenceEquals(pf, file) && predict != pf.Off
                    && (IsRelocationProtected(pf, vol) || (pf.Attr & 0x38) != 0))
                    throw new InvalidOperationException(
                        $"Shifting relayout would relocate fixed/XIP file {pf.Guid} at 0x{pf.Off:X8} to 0x{predict:X8}; " +
                        $"refusing to rebuild this FV (target file at 0x{file.Off:X8} cannot grow in place).");
                long sz = ReferenceEquals(pf, file) ? newFileSize : pf.Size;
                predict = UefiGuids.Align8((int)(predict + sz));
            }
        }

        using var body = new MemoryStream();
        for (int i = 0; i < vol.Files.Count; i++)
        {
            var f = vol.Files[i];
            if ((long)f.Off + f.Size > rom.Length) break;
            if (!ReferenceEquals(f, file))
            {
                body.Write(rom, f.Off, (int)f.Size);
                int aEnd = (int)(vol.BodyOff + body.Position);
                for (int j = aEnd; j < UefiGuids.Align8(aEnd); j++) body.WriteByte(fill);
            }
            else
            {
                byte[] hdr = new byte[f.HdrSize];
                Buffer.BlockCopy(rom, f.Off, hdr, 0, f.HdrSize);
                int icRule = FileIcRule(hdr, f.HdrSize);
                switch (f.HdrSize)
                {
                    case 24: WriteLe(hdr, 20, newFileSize, 3); break;
                    case 28: WriteLe(hdr, 24, newFileSize, 4); break;
                    case 32: WriteLe(hdr, 24, newFileSize, 8); break;
                    default: throw new InvalidOperationException($"Unexpected HdrSize {f.HdrSize}.");
                }
                if (icRule > 0) FileIcFix(hdr, f.HdrSize, icRule);
                else if (newFileSize != file.Size)
                    rep.Warnings.Add($"target file 0x{f.Off:X8}: IntegrityCheck lo NOT recomputed");

                body.Write(hdr, 0, hdr.Length);
                int cursor = f.Off + f.HdrSize;
                foreach (var s in f.Sections)
                {
                    if (s.Off < cursor) throw new InvalidOperationException($"section 0x{s.Off:X8} overlaps previous section.");
                    if (s.Off > cursor) body.Write(rom, cursor, s.Off - cursor);
                    if (ReferenceEquals(s, sec))
                    {
                        byte[] shdr = new byte[s.HdrSize];
                        Buffer.BlockCopy(rom, s.Off, shdr, 0, s.HdrSize);
                        if (s.HdrSize == 4) WriteLe(shdr, 0, newSecSize, 3);
                        else WriteLe(shdr, 4, newSecSize, 4);
                        body.Write(shdr, 0, shdr.Length);

                        int payOff = s.Off + s.DataOffset;
                        if (payOff > s.Off + s.HdrSize)
                        {
                            int bhLen = payOff - (s.Off + s.HdrSize);
                            if (s.Type == 0x01 && bhLen >= 5)
                            {
                                byte[] bh = new byte[bhLen];
                                Buffer.BlockCopy(rom, s.Off + s.HdrSize, bh, 0, bhLen);
                                WriteLe(bh, 0, blob.Length, 4);
                                body.Write(bh, 0, bhLen);
                            }
                            else body.Write(rom, s.Off + s.HdrSize, bhLen);
                        }
                        body.Write(framed, 0, framed.Length);
                        int secEndOld = s.Off + (int)s.Size;
                        for (int j = payOff + framed.Length; j < secEndOld; j++) body.WriteByte(fill);
                        cursor = secEndOld;
                    }
                    else
                    {
                        body.Write(rom, s.Off, (int)s.Size);
                        cursor = s.Off + (int)s.Size;
                    }
                }

                int fEndOld = f.Off + (int)f.Size;
                if (cursor < fEndOld) body.Write(rom, cursor, fEndOld - cursor);

                long fileStartBody = f.Off - vol.BodyOff;
                if (body.Position - fileStartBody != newFileSize)
                    throw new InvalidOperationException($"target file 0x{f.Off:X8}: written {body.Position - fileStartBody} != patched {newFileSize}.");

                if ((f.Attr & 0x40) != 0)
                {
                    int dcRule = DataCksumRule(rom[f.Off + 0x11], rom, f.Off + f.HdrSize, (int)f.Size - f.HdrSize);
                    if (dcRule >= 0)
                    {
                        long bodyStart = fileStartBody + f.HdrSize;
                        long left = body.Position - bodyStart - (dcRule == 1 ? 2 : 0);
                        long posRestore = body.Position;
                        body.Position = bodyStart;
                        byte[] tmp = new byte[left];
                        _ = body.Read(tmp, 0, tmp.Length);
                        byte ck = Cksum8(tmp, 0, tmp.Length);
                        body.Position = fileStartBody + 0x11;
                        body.WriteByte(ck);
                        body.Position = posRestore;
                    }
                    else rep.Warnings.Add($"target file 0x{f.Off:X8}: data checksum NOT recomputed");
                }

                int newFEnd = (int)(f.Off + newFileSize);
                int padEnd = UefiGuids.Align8(newFEnd);
                for (int j = newFEnd; j < padEnd; j++) body.WriteByte(fill);
                rep.NewFileSize = (uint)newFileSize;
            }
        }

        long need = (long)(vol.Vend - vol.BodyOff) - body.Length;
        if (need < 0)
            throw new InvalidOperationException($"Rebuilt FV body is {-need:N0} bytes longer than available FV capacity - FV full.");
        if (need > 0)
        {
            if (gapOrig != null)
            {
                int g0 = gapOrig.Length;
                if (need >= g0)
                {
                    for (int j = 0; j < need - g0; j++) body.WriteByte(fill);
                    body.Write(gapOrig, 0, g0);
                }
                else
                {
                    int drop = g0 - (int)need;
                    for (int j = 0; j < drop; j++)
                        if (gapOrig[j] != fill)
                            throw new InvalidOperationException($"Gap-preserving tail: growth would overwrite non-fill data at 0x{rep.GapStart + j:X8}.");
                    body.Write(gapOrig, drop, g0 - drop);
                }
            }
            else
            {
                byte[] fillBuf = new byte[need];
                Array.Fill(fillBuf, fill);
                body.Write(fillBuf, 0, fillBuf.Length);
            }
        }

        byte[] bodyBuf = body.ToArray();
        byte[] romOut = new byte[rom.Length];
        Buffer.BlockCopy(rom, 0, romOut, 0, vol.BodyOff); // Prefix + FV header verbatim
        Buffer.BlockCopy(bodyBuf, 0, romOut, vol.BodyOff, bodyBuf.Length);
        Buffer.BlockCopy(rom, vol.Vend, romOut, vol.Vend, rom.Length - vol.Vend);

        rep.Rom = romOut;
        rep.Blob = blob;
        string modeNote = !gap ? "GROWN+shift"
            : framed.Length == origPayloadLen ? "exact"
            : $"gap {origPayloadLen - framed.Length:N0} B{(marked ? ", endMark" : ", unmarked")}";
        rep.Desc = $"sec 0x{sec.Off:X8} payload {origPayloadLen:N0}->{framed.Length:N0} [{modeNote}] ({encInfo}), " +
                   $"file 0x{file.Off:X8} size {file.Size:N0}->{newFileSize:N0}, {acted.Count}/{evs.Count} splices, fill=0x{fill:X2}";
        return rep;
    }

    private static (byte[] Framed, bool Marked, bool Gap, string Info) EncodeSectionPayload(
        byte[] rom,
        FfSection sec,
        int pay,
        int origPayloadLen,
        byte[] blob,
        CodecRegistry reg,
        List<string> warnings)
    {
        // Tiano / EFI 1.1 (both Type 0x01 and GUID-defined Tiano AD8012A3!)
        if (sec.Codec is "TIANO" or "EFI11")
        {
            var cid = sec.Codec == "EFI11" ? CodecId.Efi11 : CodecId.Tiano;
            var codec = reg.TryGet(cid, out var c) && c != null && c.CanEncode ? c : reg.GetRequired(CodecId.Tiano);
            var r = codec.Encode(blob);
            if (!r.Success) throw new InvalidOperationException($"Tiano/EFI11 encode failed: {r.Error}");
            return (r.Data, true, r.Data.Length <= origPayloadLen, sec.Codec);
        }

        // AMD-Zlib (0x100 header + Zlib)
        if (sec.Codec == "AMD-ZLIB")
        {
            if (reg.TryGet(CodecId.AmdZlib, out var ac) && ac != null && ac.CanEncode)
            {
                var r = ac.Encode(blob);
                if (!r.Success) throw new InvalidOperationException($"AMD-Zlib encode failed: {r.Error}");
                return (r.Data, true, r.Data.Length <= origPayloadLen, "AMD-ZLIB");
            }
            using var ms = new MemoryStream();
            using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                zs.Write(blob, 0, blob.Length);
            byte[] zbytes = ms.ToArray();
            byte[] framed = new byte[0x100 + zbytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(framed.AsSpan(0x14, 4), (uint)zbytes.Length);
            Buffer.BlockCopy(zbytes, 0, framed, 0x100, zbytes.Length);
            return (framed, true, framed.Length <= origPayloadLen, "AMD-ZLIB");
        }

        // Brotli (8B uncompressed size + 8B scratch + Brotli stream)
        if (sec.Codec == "BROTLI")
        {
            if (reg.TryGet(CodecId.Brotli, out var bc) && bc != null && bc.CanEncode)
            {
                var r = bc.Encode(blob);
                if (!r.Success) throw new InvalidOperationException($"Brotli encode failed: {r.Error}");
                return (r.Data, true, r.Data.Length <= origPayloadLen, "BROTLI");
            }
            using var ms = new MemoryStream();
            using (var bs = new BrotliStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                bs.Write(blob, 0, blob.Length);
            byte[] bbytes = ms.ToArray();
            byte[] framed = new byte[16 + bbytes.Length];
            BinaryPrimitives.WriteUInt64LittleEndian(framed.AsSpan(0, 8), (ulong)blob.Length);
            Buffer.BlockCopy(bbytes, 0, framed, 16, bbytes.Length);
            return (framed, true, framed.Length <= origPayloadLen, "BROTLI");
        }

        // GZip
        if (sec.Codec == "GZIP")
        {
            using var ms = new MemoryStream();
            using (var gs = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                gs.Write(blob, 0, blob.Length);
            byte[] gbytes = ms.ToArray();
            return (gbytes, true, gbytes.Length <= origPayloadLen, "GZIP");
        }

        // RAW uncompressed
        if (sec.Codec == "RAW")
        {
            return ((byte[])blob.Clone(), true, blob.Length <= origPayloadLen, "RAW");
        }

        // LZMA86
        if (sec.Codec == "LZMAF86")
        {
            var c86 = reg.GetRequired(CodecId.Lzma86);
            var r = c86.Encode(blob);
            if (!r.Success) throw new InvalidOperationException($"LZMA86 encode failed: {r.Error}");
            return (r.Data, true, r.Data.Length <= origPayloadLen, "LZMAF86");
        }

        // AMI-LZMA (marked-first gap-mode cascade, preserving factory props & dict).
        // Factory AMI-LZMA sections are compressed at different effort levels across vendors/boards:
        //   level-5 class  fb=32/mc=32   (e.g. ASRock Z890, X670E)
        //   ultra class    fb=273/mc=152 (e.g. ASUS Z390 M11G: re-encode is byte-identical to factory)
        // If the default level-5 stream is bigger than the factory payload we escalate the
        // encoder effort so the rebuilt section still fits in place (zero-shift gap mode) instead
        // of growing and shifting every following FFS file / FFS_PAD (pad-file shift class bug).
        byte props = rom[pay];
        uint dic = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(pay + 1, 4));
        var lzma = reg.GetRequired(CodecId.Lzma);
        (int Fb, int Mc)[] ladder = { (32, 32), (64, 48), (128, 80), (273, 152) };
        CodecResult? best = null;
        bool bestMarked = false;
        int bestFb = 32, bestMc = 32;
        int baseLen = 0;
        foreach (var (fb, mc) in ladder)
        {
            foreach (bool marked in new[] { true, false })
            {
                var res = lzma.Encode(blob, new CodecOptions
                {
                    LzmaProps = props,
                    DictionarySize = dic,
                    WriteEndMark = marked,
                    AllowNativeAccelerator = true,
                    ThreadCount = Math.Max(1, Math.Min(2, Environment.ProcessorCount)),
                    LzmaFastBytes = fb,
                    LzmaMatchCycles = mc,
                });
                if (!res.Success)
                {
                    if (fb == 32 && !marked)
                        throw new InvalidOperationException($"LZMA encode failed: {res.Error}");
                    continue;
                }
                if (fb == 32 && marked) baseLen = res.Data.Length;
                if (best == null || res.Data.Length < best.Data.Length)
                {
                    best = res;
                    bestMarked = marked;
                    bestFb = fb;
                    bestMc = mc;
                }
                if (res.Data.Length <= origPayloadLen)
                {
                    if (fb > 32 || mc > 32)
                        warnings.Add($"LZMA escalated to fb={fb}/mc={mc}: level-5 stream was {baseLen - origPayloadLen:N0} B over the factory payload; kept section in place (zero-shift)");
                    if (!marked && res.Data.Length < origPayloadLen)
                        warnings.Add($"unmarked LZMA stream {origPayloadLen - res.Data.Length:N0} B short of payload region");
                    return (res.Data, marked, true, $"LZMA props=0x{props:X2} dic=0x{dic:X} fb={fb} mc={mc}");
                }
            }
        }

        // Nothing fit even at maximum effort: hand back the smallest stream (caller grows/shifts).
        warnings.Add($"LZMA compression ladder (levels 5..ultra) could not fit the factory payload: smallest stream is {best!.Data.Length - origPayloadLen:N0} B over {origPayloadLen:N0} B — section will grow and following FFS files will shift");
        return (best.Data, bestMarked, false, $"LZMA props=0x{props:X2} dic=0x{dic:X} fb={bestFb} mc={bestMc}");
    }

    /// <summary>
    /// One phase-3 rebuild target: the section offset a group of <see cref="PatchOperation"/>s addresses and,
    /// for a nested (depth-2) target, the outer ROM section whose decoded container holds it.
    /// </summary>
    private sealed class Phase3Group
    {
        public int SecOff;
        public int OuterSectionOffset = -1;
        public List<PatchOperation> Ops = new();
    }

    /// <summary>
    /// True when every blob-overwriting operation in <paramref name="ops"/> describes bytes that are really
    /// present at its offset in the decoded section payload. Used to tell a genuine top-level section from a
    /// coincidence when a section offset has to be re-resolved (see <see cref="TryLocateNestedSection"/>).
    /// </summary>
    private static bool SectionMatchesOps(byte[] decoded, IReadOnlyList<PatchOperation> ops)
    {
        foreach (var op in ops)
        {
            if (op.Kind is not (PatchOperationKind.OverwriteBytes or PatchOperationKind.UpdateSetupDefaults)) continue;
            if (op.PreviousBytes.Length == 0) continue;
            if (op.Offset < 0 || op.Offset > decoded.Length) return false;
            int cmp = Math.Min(op.PreviousBytes.Length, decoded.Length - op.Offset);
            if (cmp <= 0 || !decoded.AsSpan(op.Offset, cmp).SequenceEqual(op.PreviousBytes.AsSpan(0, cmp))) return false;
        }
        return true;
    }

    /// <summary>
    /// QC D3: locates a section that lives inside the decoded payload of a container section (depth-2
    /// layout: ROM section → decoded FV buffer → file → section). Returns the host buffer, the enclosing
    /// file, the section and its decoded payload so <see cref="ApplyPlan"/> can rebuild both layers.
    /// QC2-001: when <paramref name="ops"/> is supplied, the candidate whose decoded payload actually holds
    /// the op <see cref="PatchOperation.PreviousBytes"/> is preferred — inner section offsets are plain
    /// numbers inside a decoded buffer and can coincide across containers (e.g. a 64 MB W790 image).
    /// </summary>
    public static (int OuterSectionOffset, byte[] Host, FfFile File, FfSection Sec, byte[] Decoded, int FvOff)?
        TryLocateNestedSection(byte[] rom, int secOff, CodecRegistry? codecs = null, IReadOnlyList<PatchOperation>? ops = null)
    {
        var reg = codecs ?? CodecRegistry.Default;
        var w = new FfWalker(rom, reg, eagerDecode: false);
        w.ScanImage();
        (int OuterSectionOffset, byte[] Host, FfFile File, FfSection Sec, byte[] Decoded, int FvOff)? first = null;
        foreach (var v in w.Vols)
        foreach (var f in v.Files)
        foreach (var s in f.Sections)
        {
            if (s.Type is not (0x01 or 0x02) || s.Codec == null) continue;
            var host = w.EnsureDecoded(s);
            if (host == null || host.Length < 0x48) continue;
            var (iv, io) = w.GetOrWalkInnerFv(s);
            if (!FfWalker.IsRealInnerVolume(host, iv)) continue;
            foreach (var cf in iv!.Files)
            foreach (var cs in cf.Sections)
            {
                if (cs.Off != secOff || cs.Type is not (0x01 or 0x02)) continue;
                var dec = FfWalker.DecodeSectionAt(host, cs.Off, reg, out _, out _, out _, out _);
                if (dec == null || dec.Length == 0) continue;
                var hit = (s.Off, host, cf, cs, dec, io);
                if (ops == null) return hit;
                if (SectionMatchesOps(dec, ops)) return hit;
                first ??= hit;
            }
        }
        return first;
    }

    /// <summary>
    /// Builds an <see cref="InnerPayloadCtx"/> for a compressed section inside a decoded container buffer
    /// (depth-2 write). Only the 13-byte framed LZMA layouts (GUID_DEFINED AMI-LZMA / compressed type 2) can
    /// be re-encoded by <see cref="RebuildPayload"/>.
    /// </summary>
    public static InnerPayloadCtx? TryInnerPayloadCtx(byte[] host, FfFile file, FfSection sec, int fvOff, CodecRegistry? codecs = null)
    {
        var reg = codecs ?? CodecRegistry.Default;
        if (sec.Type is not (0x01 or 0x02)) return null;
        if (sec.HdrSize is not (4 or 8)) return null;
        if (file.HdrSize is not (24 or 28 or 32)) return null;

        int hdrBody = sec.Off + sec.HdrSize;
        if (sec.Type == 0x02)
        {
            if (!UefiGuids.IsLzmaGuided(host, hdrBody)) return null;
        }
        else
        {
            if (hdrBody + 5 > host.Length || host[hdrBody + 4] != 2) return null; // AMI-LZMA compressed section
        }

        byte[]? decoded = FfWalker.DecodeSectionAt(host, sec.Off, reg, out _, out _, out _, out _);
        if (decoded == null || decoded.Length == 0) return null;

        int fileOff = file.Off;
        int fileEnd = fileOff + (int)file.Size;
        int pay = sec.Off + (sec.DataOffset != 0 ? sec.DataOffset : sec.HdrSize);
        int secEnd = sec.Off + (int)sec.Size;
        if (pay < sec.Off + sec.HdrSize || pay + 13 > fileEnd) return null;
        if (secEnd > fileEnd || secEnd < pay + 13) return null;
        long usize = ReadLe64(host, pay + 5);
        if (usize != decoded.Length || usize <= 0) return null;

        return new InnerPayloadCtx
        {
            FileOff = fileOff,
            FileLen = (int)file.Size,
            FileHdr = file.HdrSize,
            SecOff = sec.Off,
            SecLen = (int)sec.Size,
            SecHdr = sec.HdrSize,
            PayOff = pay,
            StreamOff = pay + 13,
            StreamLen = secEnd - (pay + 13),
            PostLen = fileEnd - secEnd,
            FvOff = fvOff,
            Props = host[pay],
            Dic = BinaryPrimitives.ReadUInt32LittleEndian(host.AsSpan(pay + 1, 4)),
            Decoded = host,
            Pre = HexUtil.Slice(host, fileOff, pay + 13 - fileOff),
            Post = fileEnd > secEnd ? HexUtil.Slice(host, secEnd, fileEnd - secEnd) : Array.Empty<byte>(),
            Payload = decoded,
        };
    }

    /// <summary>
    /// Detects a double-compressed Setup file inside a decoded FV blob (Z17EX47-class layouts).
    /// </summary>
    public static InnerPayloadCtx? TrySubstitute(byte[] blob, FfFile setupF, FfVolume ivol, CodecRegistry? codecs = null)
    {
        FfSection? best = null;
        foreach (var s in setupF.Sections)
        {
            if (s.Type != 0x02 || s.Codec != "AMI-LZMA") continue;
            if (s.Decoded == null)
            {
                var dec = FfWalker.DecodeSectionAt(blob, s.Off, codecs, out _, out _, out _, out _);
                if (dec != null) { s.Decoded = dec; s.DecodedLen = dec.Length; }
            }
            if (s.Decoded != null && s.Decoded.Length > 0
                && (best == null || s.Decoded.Length > best.Decoded!.Length))
                best = s;
        }
        if (best == null || best.Decoded == null) return null;
        if (best.HdrSize is not (4 or 8)) return null;
        if (setupF.HdrSize is not (24 or 28 or 32)) return null;

        int fileOff = setupF.Off;
        int fileEnd = fileOff + (int)setupF.Size;
        int pay = best.Off + best.DataOffset;
        int secEnd = best.Off + (int)best.Size;
        if (pay < best.Off + best.HdrSize || pay + 13 > fileEnd) return null;
        if (secEnd > fileEnd || secEnd < pay + 13) return null;

        long usize = ReadLe64(blob, pay + 5);
        if (usize != best.Decoded.Length || usize <= 0) return null;
        if (HiiScan.ScanStrings(best.Decoded).Count == 0 && HiiScan.ScanForms(best.Decoded).Count == 0) return null;

        return new InnerPayloadCtx
        {
            FileOff = fileOff,
            FileLen = (int)setupF.Size,
            FileHdr = setupF.HdrSize,
            SecOff = best.Off,
            SecLen = (int)best.Size,
            SecHdr = best.HdrSize,
            PayOff = pay,
            StreamOff = pay + 13,
            StreamLen = secEnd - (pay + 13),
            PostLen = fileEnd - secEnd,
            FvOff = ivol.Off,
            Props = blob[pay],
            Dic = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(pay + 1, 4)),
            Decoded = blob,
            Pre = HexUtil.Slice(blob, fileOff, pay + 13 - fileOff),
            Post = fileEnd > secEnd ? HexUtil.Slice(blob, secEnd, fileEnd - secEnd) : Array.Empty<byte>(),
            Payload = best.Decoded,
        };
    }

    /// <summary>
    /// Rebuilds a double-compressed inner Setup payload back into its parent decoded blob and outer ROM.
    /// Fixes v1's Attr offset check (0x13 = 19, not 0x19).
    /// </summary>
    public static FfRebuildReport RebuildPayload(
        byte[] rom,
        int secOff,
        byte[] work,
        IReadOnlyList<SpliceEvent> evs,
        InnerPayloadCtx ctx,
        CodecRegistry? codecs = null)
    {
        var reg = codecs ?? CodecRegistry.Default;
        var (pm, pmWarns) = Splicer.Materialize(work, evs);

        var lzma = reg.GetRequired(CodecId.Lzma);
        var enc = lzma.Encode(pm, new CodecOptions
        {
            LzmaProps = ctx.Props,
            DictionarySize = ctx.Dic,
            WriteEndMark = false,
            AllowNativeAccelerator = true,
        });
        if (!enc.Success || enc.Data.Length < 13)
            throw new InvalidOperationException($"Inner payload LZMA re-encode failed: {enc.Error}");

        byte[] framed = enc.Data;
        byte[] stream = framed[13..];
        int preLen = ctx.StreamOff - ctx.FileOff;
        int newFileLen = preLen + stream.Length + ctx.PostLen;
        byte[] fileBytes = new byte[newFileLen];
        Buffer.BlockCopy(ctx.Pre, 0, fileBytes, 0, preLen);
        Buffer.BlockCopy(stream, 0, fileBytes, preLen, stream.Length);
        Buffer.BlockCopy(ctx.Post, 0, fileBytes, preLen + stream.Length, ctx.Post.Length);
        WriteLe(fileBytes, ctx.PayOff + 5 - ctx.FileOff, pm.Length, 8);

        long newSecLen = (long)(ctx.PayOff - ctx.SecOff) + 13 + stream.Length;
        if (newSecLen < 0 || newSecLen > 0xFFFFFF)
            throw new InvalidOperationException($"Inner section size {newSecLen:N0} exceeds u24 field.");

        int so = ctx.FileHdr == 24 ? 20 : 24;
        int sn = ctx.FileHdr == 24 ? 3 : (ctx.FileHdr == 28 ? 4 : 8);
        int icRule = FileIcRule(fileBytes, ctx.FileHdr);
        WriteLe(fileBytes, so, newFileLen, sn);

        var notes = new List<string>();
        foreach (var w in pmWarns) notes.Add("payload materialize: " + w);
        if (icRule > 0) FileIcFix(fileBytes, ctx.FileHdr, icRule);
        else notes.Add($"Setup file IntegrityCheck lo NOT recomputed (hdr[16]=0x{fileBytes[16]:X2})");

        // Fixed offset: EFI_FFS_FILE_HEADER.Attributes is at +0x13 (19), not +0x19!
        if ((ctx.Decoded[ctx.FileOff + 0x13] & 0x40) != 0)
        {
            int dcRule = DataCksumRule(ctx.Decoded[ctx.FileOff + 0x11], ctx.Decoded, ctx.FileOff + ctx.FileHdr, ctx.FileLen - ctx.FileHdr);
            if (dcRule >= 0)
                fileBytes[0x11] = Cksum8(fileBytes, ctx.FileHdr, fileBytes.Length - ctx.FileHdr - (dcRule == 1 ? 2 : 0));
            else
                notes.Add("Setup file data checksum NOT recomputed");
        }

        int secSizeOff = ctx.SecOff - ctx.FileOff + (ctx.SecHdr == 4 ? 0 : 4);
        WriteLe(fileBytes, secSizeOff, newSecLen, ctx.SecHdr == 4 ? 3 : 4);

        long delta = (long)newFileLen - ctx.FileLen;
        byte[] blob2 = new byte[ctx.Decoded.Length + (int)delta];
        Buffer.BlockCopy(ctx.Decoded, 0, blob2, 0, ctx.FileOff);
        Buffer.BlockCopy(fileBytes, 0, blob2, ctx.FileOff, fileBytes.Length);
        Buffer.BlockCopy(ctx.Decoded, ctx.FileOff + ctx.FileLen, blob2, ctx.FileOff + newFileLen, ctx.Decoded.Length - (ctx.FileOff + ctx.FileLen));

        int fvLenOff = ctx.FvOff + 0x20;
        long fv = ReadLe64(ctx.Decoded, fvLenOff);
        WriteLe(blob2, fvLenOff, fv + delta, 8);
        // The inner FV base-header Sum16 covers FvLen. Rebuild's own inner-FV header pass is gated on
        // splice-derived deltas (here there are none - the splice is already folded into blob2), so
        // recompute the Sum16 header checksum here to keep the inner FV header valid after the size edit.
        if (ctx.FvOff >= 0 && ctx.FvOff + 0x38 <= ctx.Decoded.Length)
        {
            int fvHdrLen = BinaryPrimitives.ReadUInt16LittleEndian(ctx.Decoded.AsSpan(ctx.FvOff + 0x30, 2));
            if (fvHdrLen >= 0x38 && ctx.FvOff + fvHdrLen <= blob2.Length)
            {
                byte[] fvHdr = new byte[fvHdrLen];
                Buffer.BlockCopy(blob2, ctx.FvOff, fvHdr, 0, fvHdrLen);
                ushort fvCk = Checksums.FixSum16LEInPlace(fvHdr, 0x32);
                WriteLe(blob2, ctx.FvOff + 0x32, fvCk, 2);
            }
        }
        if (ctx.FvOff >= 8 && ctx.Decoded[ctx.FvOff - 8] == 0xFF && ctx.Decoded[ctx.FvOff - 7] == 0xFF && ctx.Decoded[ctx.FvOff - 6] == 0xFF)
        {
            long es = ReadLe32(ctx.Decoded, ctx.FvOff - 4);
            WriteLe(blob2, ctx.FvOff - 4, es + delta, 4);
        }

        var rep = Rebuild(rom, secOff, blob2, 0, Array.Empty<SpliceEvent>(), null, reg);
        rep.Splices = evs.Count;
        rep.ActedSplices = evs.Count;
        rep.Warnings.InsertRange(0, notes);
        rep.Desc = $"inner-payload sub: stream {ctx.StreamLen:N0}->{stream.Length:N0}, file 0x{ctx.FileOff:X8} delta {delta:+0;-0;0} B | outer: " + rep.Desc;
        return rep;
    }

    // =========================================================================
    // MMTool-class FFS operations: Extract, Replace, Insert, Delete
    // =========================================================================

    /// <summary>
    /// Extracts raw or decompressed payload bytes for a firmware node.
    /// </summary>
    public static byte[]? ExtractNode(byte[] rom, FirmwareNode node, bool decompressed, CodecRegistry? codecs = null)
    {
        if (decompressed && node.DecodedPayload != null)
            return (byte[])node.DecodedPayload.Clone();

        // For inner-FV leaf files/sections, sec.Off / file.Off are offsets inside the nearest
        // enclosing decompressed ancestor buffer, NOT inside the raw outer ROM (QC HIGH-03).
        byte[] backing = FindAncestorDecodedBuffer(node) ?? rom;

        if (node.EngineTag is FfSection sec)
        {
            if (decompressed && sec.Decoded != null) return (byte[])sec.Decoded.Clone();
            int start = sec.Off + (decompressed ? sec.HdrSize : 0);
            int len = (int)sec.Size - (decompressed ? sec.HdrSize : 0);
            if (start >= 0 && len >= 0 && start + len <= backing.Length)
                return HexUtil.Slice(backing, start, len);
        }
        else if (node.EngineTag is FfFile file)
        {
            int start = file.Off + (decompressed ? file.HdrSize : 0);
            int len = (int)file.Size - (decompressed ? file.HdrSize : 0);
            if (start >= 0 && len >= 0 && start + len <= backing.Length)
                return HexUtil.Slice(backing, start, len);
        }
        else if (node.Offset >= 0 && node.Length > 0 && node.Offset + node.Length <= backing.Length)
        {
            return HexUtil.Slice(backing, node.Offset, node.Length);
        }
        return null;
    }

    private static byte[]? FindAncestorDecodedBuffer(FirmwareNode node)
    {
        for (var p = node.Parent; p != null; p = p.Parent)
        {
            if (p.DecodedPayload != null) return p.DecodedPayload;
            if (p.EngineTag is FfSection { Decoded: not null } ps) return ps.Decoded;
        }
        return null;
    }

    /// <summary>
    /// Builds a valid FFSv2 file (24-byte header + optional DEPEX + payload section + optional UI name section)
    /// ready for <see cref="InsertFfsFile"/> (e.g., injecting NvmExpressDxe or ReBarDxe).
    /// </summary>
    public static byte[] BuildFfsFile(
        Guid fileGuid,
        byte fileType,
        byte[] payload,
        byte payloadSectionType = 0x10,
        string? uiName = null,
        byte[]? depex = null,
        bool useDataChecksum = false,
        byte emptyByte = 0xFF)
    {
        using var body = new MemoryStream();

        void WriteSection(byte secType, byte[] data)
        {
            while ((body.Position & 3) != 0) body.WriteByte(0x00);
            int total = 4 + data.Length;
            if (total < 0xFFFFFF)
            {
                body.WriteByte((byte)(total & 0xFF));
                body.WriteByte((byte)((total >> 8) & 0xFF));
                body.WriteByte((byte)((total >> 16) & 0xFF));
                body.WriteByte(secType);
            }
            else
            {
                total = 8 + data.Length;
                body.WriteByte(0xFF); body.WriteByte(0xFF); body.WriteByte(0xFF); body.WriteByte(secType);
                body.Write(LeBytes(total, 4), 0, 4);
            }
            body.Write(data, 0, data.Length);
        }

        if (depex is { Length: > 0 })
            WriteSection(0x13, depex); // EFI_SECTION_DXE_DEPEX

        if (fileType == 0x01) // RAW file has no section headers
            body.Write(payload, 0, payload.Length);
        else
            WriteSection(payloadSectionType, payload);

        if (!string.IsNullOrEmpty(uiName) && fileType != 0x01)
        {
            byte[] nameBytes = Encoding.Unicode.GetBytes(uiName + "\0");
            WriteSection(0x15, nameBytes); // EFI_SECTION_USER_INTERFACE
        }

        byte[] bodyBytes = body.ToArray();
        int totalSize = 24 + bodyBytes.Length;
        if (totalSize >= 0xFFFFFF)
            throw new InvalidOperationException($"FFS file size {totalSize:N0} exceeds FFSv2 24-bit limit.");

        byte[] ffs = new byte[totalSize];
        fileGuid.TryWriteBytes(ffs.AsSpan(0, 16));
        ffs[18] = fileType;
        ffs[19] = useDataChecksum ? (byte)0x40 : (byte)0x00;
        WriteLe(ffs, 20, totalSize, 3);
        ffs[23] = emptyByte == 0xFF ? (byte)0xF8 : (byte)0x07; // EFI_FILE_DATA_VALID | HEADER_VALID | HEADER_CONSTRUCTION
        Buffer.BlockCopy(bodyBytes, 0, ffs, 24, bodyBytes.Length);

        // Header checksum (excluding [16], [17], [23])
        FileIcFix(ffs, 24, rule: 2);
        // Data checksum
        ffs[17] = useDataChecksum ? Cksum8(ffs, 24, bodyBytes.Length) : (byte)0xAA;
        return ffs;
    }

    /// <summary>
    /// Inserts a complete FFS file into the trailing free space of the specified Firmware Volume
    /// (preserving any Volume Top File at the end of the FV and respecting 8-byte alignment).
    /// </summary>
    public static byte[] InsertFfsFile(byte[] rom, int fvOff, byte[] ffsFileBytes, CodecRegistry? codecs = null)
    {
        if (ffsFileBytes.Length < 24)
            throw new InvalidOperationException("FFS file must be at least 24 bytes.");

        var w = new FfWalker(rom, codecs);
        var vol = w.WalkFv(fvOff) ?? throw new InvalidOperationException($"No valid Firmware Volume at 0x{fvOff:X8}.");

        // Ensure FFS State byte polarity matches the target FV
        byte[] ffs = (byte[])ffsFileBytes.Clone();
        ffs[23] = vol.EmptyByte == 0xFF ? (byte)0xF8 : (byte)0x07;
        FileIcFix(ffs, 24, rule: 2);

        int insertAt;
        int spaceEnd = vol.Vend;

        // Check if the last walked file is a Volume Top File (must remain flush at Vend)
        FfFile? lastFile = vol.Files.Count > 0 ? vol.Files[^1] : null;
        if (lastFile != null && lastFile.Guid.StartsWith(UefiGuids.VolumeTopFileGuidPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"FV 0x{fvOff:X8} ends with a fixed Volume Top File (VTF); insert into a DXE FV or free gap before VTF.");
        }

        if (vol.FreeSpaceOffset >= 0)
        {
            insertAt = vol.BodyOff + UefiGuids.Align8(vol.FreeSpaceOffset - vol.BodyOff);
        }
        else if (lastFile != null)
        {
            insertAt = vol.BodyOff + UefiGuids.Align8((lastFile.Off + (int)lastFile.Size) - vol.BodyOff);
        }
        else
        {
            insertAt = vol.BodyOff;
        }

        int alignedEnd = vol.BodyOff + UefiGuids.Align8((insertAt + ffs.Length) - vol.BodyOff);
        if (alignedEnd > spaceEnd)
            throw new InvalidOperationException($"FV 0x{fvOff:X8} has insufficient free space (need {alignedEnd - insertAt:N0} B, available {Math.Max(0, spaceEnd - insertAt):N0} B).");

        // Verify target span is genuinely empty (never overwrite an embedded island such as _FIT_)
        for (int i = insertAt; i < alignedEnd; i++)
        {
            if (rom[i] != vol.EmptyByte)
                throw new InvalidOperationException($"FV 0x{fvOff:X8}: byte at 0x{i:X8} is 0x{rom[i]:X2} != empty 0x{vol.EmptyByte:X2}; refusing to overwrite non-empty data.");
        }

        byte[] output = (byte[])rom.Clone();
        Buffer.BlockCopy(ffs, 0, output, insertAt, ffs.Length);
        return output;
    }

    /// <summary>
    /// Deletes an FFS file by replacing it with an FFS_PAD file (same size, preserving all subsequent offsets
    /// for zero-shift safety) or erasing to FV EmptyByte when it is the last file in the FV.
    /// </summary>
    public static byte[] DeleteFfsFile(byte[] rom, int ffsOff, CodecRegistry? codecs = null)
    {
        var w = new FfWalker(rom, codecs);
        w.ScanImage();
        FfVolume? ownerVol = null;
        FfFile? target = null;
        int targetIdx = -1;

        foreach (var v in w.Vols)
        {
            for (int i = 0; i < v.Files.Count; i++)
            {
                if (v.Files[i].Off == ffsOff) { ownerVol = v; target = v.Files[i]; targetIdx = i; break; }
            }
            if (target != null) break;
        }
        if (ownerVol == null || target == null)
            throw new InvalidOperationException($"No FFS file found at 0x{ffsOff:X8}.");
        if (target.IsFixedOrXip)
            throw new InvalidOperationException($"Refusing to delete fixed/XIP/VTF FFS file {target.Guid} at 0x{ffsOff:X8}.");

        byte[] output = (byte[])rom.Clone();
        bool isLast = targetIdx == ownerVol.Files.Count - 1;
        if (isLast)
        {
            // Last file in FV: safe to erase directly to FV empty byte
            Array.Fill(output, ownerVol.EmptyByte, target.Off, (int)target.Size);
        }
        else
        {
            // Middle file: turn into a valid FFS_PAD (0xF0) of IDENTICAL size so zero downstream files shift!
            Array.Fill(output, ownerVol.EmptyByte, target.Off, (int)target.Size);
            // Zero GUID for pad file (standard EDK2 convention)
            Array.Clear(output, target.Off, 16);
            output[target.Off + 18] = 0xF0; // EFI_FV_FILETYPE_FFS_PAD
            output[target.Off + 19] = 0x00;
            WriteLe(output, target.Off + 20, target.Size, 3);
            output[target.Off + 23] = ownerVol.EmptyByte == 0xFF ? (byte)0xF8 : (byte)0x07;
            byte[] hdr = output[target.Off..(target.Off + 24)];
            FileIcFix(hdr, 24, rule: 2);
            hdr[17] = 0xAA;
            Buffer.BlockCopy(hdr, 0, output, target.Off, 24);
        }
        return output;
    }

    /// <summary>
    /// Replaces an FFS file in place (when new size <= old size + trailing pad) or replaces an entire
    /// compressed section's decoded payload via <see cref="Rebuild"/>.
    /// </summary>
    public static byte[] ReplaceFfsFile(byte[] rom, int ffsOff, byte[] replacementFfs, CodecRegistry? codecs = null)
    {
        if (replacementFfs.Length < 24)
            throw new InvalidOperationException("Replacement FFS file must be at least 24 bytes.");

        var w = new FfWalker(rom, codecs);
        w.ScanImage();
        FfVolume? ownerVol = null;
        FfFile? target = null;
        int targetIdx = -1;
        foreach (var v in w.Vols)
        {
            for (int i = 0; i < v.Files.Count; i++)
                if (v.Files[i].Off == ffsOff) { ownerVol = v; target = v.Files[i]; targetIdx = i; break; }
            if (target != null) break;
        }
        if (ownerVol == null || target == null)
            throw new InvalidOperationException($"No FFS file found at 0x{ffsOff:X8}.");

        byte[] output = (byte[])rom.Clone();
        int oldSpanEnd = ownerVol.BodyOff + UefiGuids.Align8((target.Off + (int)target.Size) - ownerVol.BodyOff);
        bool isLast = targetIdx == ownerVol.Files.Count - 1;
        int maxEnd = isLast ? ownerVol.Vend : ownerVol.Files[targetIdx + 1].Off;

        byte[] rep = (byte[])replacementFfs.Clone();
        rep[23] = ownerVol.EmptyByte == 0xFF ? (byte)0xF8 : (byte)0x07;
        FileIcFix(rep, 24, rule: 2);

        if (target.Off + rep.Length <= maxEnd)
        {
            int newAlignedEnd = ownerVol.BodyOff + UefiGuids.Align8((target.Off + rep.Length) - ownerVol.BodyOff);
            if (!isLast && newAlignedEnd < maxEnd)
            {
                int remGap = maxEnd - newAlignedEnd;
                if (remGap >= 24)
                {
                    // Place replacement and fill remaining gap before next file with a valid FFS_PAD so zero files shift!
                    Array.Fill(output, ownerVol.EmptyByte, target.Off, maxEnd - target.Off);
                    Buffer.BlockCopy(rep, 0, output, target.Off, rep.Length);
                    Array.Clear(output, newAlignedEnd, 16);
                    output[newAlignedEnd + 18] = 0xF0;
                    output[newAlignedEnd + 19] = 0x00;
                    WriteLe(output, newAlignedEnd + 20, remGap, 3);
                    output[newAlignedEnd + 23] = ownerVol.EmptyByte == 0xFF ? (byte)0xF8 : (byte)0x07;
                    byte[] ph = output[newAlignedEnd..(newAlignedEnd + 24)];
                    FileIcFix(ph, 24, rule: 2);
                    ph[17] = 0xAA;
                    Buffer.BlockCopy(ph, 0, output, newAlignedEnd, 24);
                    return output;
                }
            }
            if (isLast || newAlignedEnd == maxEnd)
            {
                Array.Fill(output, ownerVol.EmptyByte, target.Off, (isLast ? Math.Max(oldSpanEnd, newAlignedEnd) : maxEnd) - target.Off);
                Buffer.BlockCopy(rep, 0, output, target.Off, rep.Length);
                return output;
            }
        }

        // Fallback: rebuild entire FV body shifting non-fixed files if room exists in FV free space.
        // This path rewrites the whole FV body back-to-back and pads with EmptyByte, so refuse unless the
        // free space is uniformly erased (no data islands such as the FIT table) and no OTHER file is
        // fixed/XIP (it would be silently relocated).
        if (target.IsFixedOrXip)
            throw new InvalidOperationException($"Cannot shift fixed/XIP FFS file {target.Guid} at 0x{ffsOff:X8}.");
        foreach (var other in ownerVol.Files)
        {
            if (!ReferenceEquals(other, target) && other.IsFixedOrXip)
                throw new InvalidOperationException(
                    $"Shifting fallback would relocate fixed/XIP file {other.Guid} at 0x{other.Off:X8}; refusing to rebuild this FV.");
        }
        int freeCheckStart = ownerVol.Files.Count > 0
            ? ownerVol.BodyOff + UefiGuids.Align8((ownerVol.Files[^1].Off + (int)ownerVol.Files[^1].Size) - ownerVol.BodyOff)
            : ownerVol.BodyOff;
        int fvEnd = Math.Min(ownerVol.Vend, rom.Length);
        for (int ci = freeCheckStart; ci < fvEnd; ci++)
        {
            if (rom[ci] != ownerVol.EmptyByte)
                throw new InvalidOperationException(
                    $"FV free space is not uniformly erased at 0x{ci:X8} (data island / FIT table?) — refusing the destructive shifting rebuild.");
        }

        using var ms = new MemoryStream();
        for (int i = 0; i < ownerVol.Files.Count; i++)
        {
            var f = ownerVol.Files[i];
            if (i == targetIdx)
                ms.Write(rep, 0, rep.Length);
            else
                ms.Write(rom, f.Off, (int)f.Size);
            int curEnd = (int)(ownerVol.BodyOff + ms.Position);
            int padTo = ownerVol.BodyOff + UefiGuids.Align8(curEnd - ownerVol.BodyOff);
            for (int j = curEnd; j < padTo; j++) ms.WriteByte(ownerVol.EmptyByte);
        }
        long need = (ownerVol.Vend - ownerVol.BodyOff) - ms.Length;
        if (need < 0)
            throw new InvalidOperationException($"Replacement FFS exceeds FV 0x{ownerVol.Off:X8} capacity by {-need:N0} bytes.");
        for (long j = 0; j < need; j++) ms.WriteByte(ownerVol.EmptyByte);
        Buffer.BlockCopy(ms.ToArray(), 0, output, ownerVol.BodyOff, (int)ms.Length);
        return output;
    }

    // =========================================================================
    // Transactional Multi-Section FirmwarePatchPlan Executor
    // =========================================================================

    /// <summary>
    /// Executes a transactional <see cref="FirmwarePatchPlan"/> across multiple sections/files in safe order:
    ///   1. Same-size raw overwrites (`OverwriteBytes` with `TargetSectionOffset < 0`)
    ///   2. FFS structural operations (`DeleteNode`, `ReplaceNode`, `InsertNode`)
    ///   3. Compressed section rebuilds grouped by `TargetSectionOffset` and applied in DESCENDING offset order!
    /// </summary>
    public static BuildResult ApplyPlan(
        byte[] rom,
        FirmwarePatchPlan plan,
        CodecRegistry? codecs = null,
        SecurityReport? security = null)
    {
        ArgumentNullException.ThrowIfNull(rom);
        ArgumentNullException.ThrowIfNull(plan);

        var reg = codecs ?? CodecRegistry.Default;
        var warnings = new List<string>();
        var touchedRanges = new List<(int Offset, int Length)>();

        if (plan.IsEmpty)
        {
            return new BuildResult
            {
                Success = true,
                OutputBytes = (byte[])rom.Clone(),
                SizePreserved = true,
                ZeroShiftGapMode = true,
                Summary = "No-op plan: returned verbatim clone of input image.",
                Verification = VerifyBasic(rom, rom, reg),
            };
        }

        // Security gate check before applying mutations
        var touchedProtected = new List<ProtectedRange>();
        if (security != null && security.ProtectedRanges.Count > 0)
        {
            foreach (var op in plan.Operations)
            {
                int off = op.TargetSectionOffset >= 0 ? op.TargetSectionOffset : op.Offset;
                int len = Math.Max(1, Math.Max(op.NewBytes.Length, op.PreviousBytes.Length));
                touchedRanges.Add((off, len));
            }
            touchedProtected.AddRange(security.CheckModifiedRanges(touchedRanges));
            if (touchedProtected.Any(p => p.Severity >= SecuritySeverity.CriticalBrickRisk) && !plan.AllowProtectedRangeOverride)
            {
                var blocked = BuildResult.Fail(
                    $"Blocked: patch modifies {touchedProtected.Count} hardware-protected range(s) ({string.Join(", ", touchedProtected.Select(p => p.Name))}). Set AllowProtectedRangeOverride=true to override.");
                blocked.TouchedProtectedRanges.AddRange(touchedProtected);
                return blocked;
            }
        }

        byte[] current = (byte[])rom.Clone();
        bool allGapMode = true;
        var summaryParts = new List<string>();

        try
        {
            // Phase 1: Direct raw byte overwrites & setup/NVRAM default updates (outside compressed sections)
            foreach (var op in plan.Operations.Where(o => o.TargetSectionOffset < 0 &&
                         (o.Kind == PatchOperationKind.OverwriteBytes || o.Kind == PatchOperationKind.UpdateSetupDefaults)))
            {
                if (op.Offset < 0 || op.Offset + op.NewBytes.Length > current.Length)
                    return BuildResult.Fail($"Overwrite out of range at 0x{op.Offset:X8} ({op.Description}).");
                if (op.PreviousBytes.Length > 0 && !current.AsSpan(op.Offset, op.PreviousBytes.Length).SequenceEqual(op.PreviousBytes))
                    warnings.Add($"overwrite prev mismatch at 0x{op.Offset:X8} ({op.Description})");
                Buffer.BlockCopy(op.NewBytes, 0, current, op.Offset, op.NewBytes.Length);
                summaryParts.Add($"raw@0x{op.Offset:X8} ({op.NewBytes.Length}B)");
            }

            // Phase 1b: Raw length-neutral splices (e.g., SuppressIf/GrayOutIf/DisableIf in uncompressed Setup FFS)
            var rawSplices = plan.Operations
                .Where(o => o.TargetSectionOffset < 0 && o.Kind == PatchOperationKind.SpliceRegion)
                .Select(o => new SpliceEvent { Off = o.Offset, Prev = o.PreviousBytes, Next = o.NewBytes, Desc = o.Description })
                .ToList();
            if (rawSplices.Count > 0)
            {
                long netRawDelta = rawSplices.Sum(s => (long)s.Delta);
                if (netRawDelta != 0)
                    return BuildResult.Fail($"Raw-ROM splices have non-zero net delta ({netRawDelta:+#;-#;0} B); use ReplaceNode or compressed rebuild.");
                var (matRaw, rawMatWarns) = Splicer.Materialize(current, rawSplices);
                warnings.AddRange(rawMatWarns);
                current = matRaw;
                summaryParts.Add($"raw-splices({rawSplices.Count})");
            }

            // Phase 2: FFS Delete / Replace / Insert at raw FV level
            foreach (var op in plan.Operations.Where(o => o.TargetSectionOffset < 0 && o.Kind == PatchOperationKind.DeleteNode))
            {
                current = DeleteFfsFile(current, op.Offset, reg);
                summaryParts.Add($"delete@0x{op.Offset:X8}");
            }
            foreach (var op in plan.Operations.Where(o => o.TargetSectionOffset < 0 && o.Kind == PatchOperationKind.ReplaceNode))
            {
                current = ReplaceFfsFile(current, op.Offset, op.NewBytes, reg);
                summaryParts.Add($"replace@0x{op.Offset:X8}");
            }
            foreach (var op in plan.Operations.Where(o => o.TargetSectionOffset < 0 && o.Kind == PatchOperationKind.InsertNode))
            {
                current = InsertFfsFile(current, op.Offset, op.NewBytes, reg);
                summaryParts.Add($"insert@FV:0x{op.Offset:X8}");
            }

            // Phase 3: compressed-section rebuilds. Every target group resolves to one of:
            //   * an "outer" ROM-level section (the ops' blob offsets are relative to its decoded payload), or
            //   * a "nested" section that lives inside a decoded container (Aptio V depth-2 layout:
            //     AMI-LZMA container → decoded FV → AMITSE file → AMI-LZMA → section stream → 0x18 SetupData).
            // Outer groups are rebuilt FIRST in descending ROM-offset order; nested groups run afterwards,
            // descending by their enclosing outer section then by inner offset.
            // Why (QC2-001): a nested rebuild re-encodes its whole enclosing container, which changes the
            // decoded container's layout and shifts every container-relative blob offset. Running the nested
            // group first (its inner offset is numerically larger than the outer section's ROM offset on X299)
            // made the following outer blob rewrite fail its SectionMatchesOps check and the target vanished
            // ("Target section 0x0034B1D8 not found during plan replay", R6EE / WS X299 SAGE).
            // Nested targets are rebased over the splice deltas the outer group materialised.
            var phase3 = plan.Operations
                .Where(o => o.TargetSectionOffset >= 0)
                .GroupBy(o => o.TargetSectionOffset)
                .Select(g => new Phase3Group { SecOff = g.Key, Ops = g.OrderBy(o => o.Sequence).ToList() })
                .ToList();

            var outerGroups = new List<Phase3Group>();
            var nestedGroups = new List<Phase3Group>();
            foreach (var grp in phase3)
            {
                if (grp.Ops.Any(o => o.EnginePayload is InnerPayloadRebuildRequest))
                {
                    outerGroups.Add(grp);
                    continue;
                }
                var probe = new FfWalker(current, reg).LocateSection(grp.SecOff);
                if (probe.HasValue && probe.Value.Sec.Decoded != null && SectionMatchesOps(probe.Value.Sec.Decoded, grp.Ops))
                {
                    outerGroups.Add(grp);
                    continue;
                }
                var nl = TryLocateNestedSection(current, grp.SecOff, reg, grp.Ops);
                if (nl is { } n)
                {
                    grp.OuterSectionOffset = n.OuterSectionOffset;
                    nestedGroups.Add(grp);
                }
                else
                {
                    // Unresolved: keep it on the outer path so the error message stays the standard one.
                    outerGroups.Add(grp);
                }
            }

            // Splice deltas an outer rebuild materialised in its decoded container (original coordinates),
            // used to rebase nested targets that sit after a splice.
            var outerSpliceShift = new Dictionary<int, List<(int Off, int Delta)>>();

            foreach (var grp in outerGroups.OrderByDescending(g => g.SecOff))
            {
                int secOff = grp.SecOff;
                var ops = grp.Ops;

                // Check for InnerPayloadCtx double-compressed Setup rebuild
                var innerOp = ops.FirstOrDefault(o => o.EnginePayload is InnerPayloadRebuildRequest);
                if (innerOp?.EnginePayload is InnerPayloadRebuildRequest ireq)
                {
                    var rep = RebuildPayload(current, secOff, ireq.Work, ireq.Splices, ireq.Context, reg);
                    current = rep.Rom;
                    allGapMode &= rep.SizeFieldsKept;
                    warnings.AddRange(rep.Warnings);
                    summaryParts.Add(rep.Desc);
                    continue;
                }

                // Decode target section freshly from current ROM
                var w = new FfWalker(current, reg);
                var loc = w.LocateSection(secOff);
                byte[]? work = null;
                if (loc.HasValue && loc.Value.Sec.Decoded != null && SectionMatchesOps(loc.Value.Sec.Decoded, ops))
                {
                    work = (byte[])loc.Value.Sec.Decoded.Clone();
                }
                else
                {
                    throw new InvalidOperationException($"Target section 0x{secOff:X8} not found during plan replay.");
                }

                var splices = new List<SpliceEvent>();
                var blobPatches = new List<BlobPatch>();
                ApplySectionOps(ops, ref work, splices, blobPatches, secOff, warnings, reg);

                // QC D6: a Setup blob may carry merged read-only sibling HII modules behind the section
                // payload. Only splices that fall inside the real section payload can be materialised.
                if (splices.Count > 0)
                {
                    int inRange = splices.Count(sp => sp.Off >= 0 && sp.Off <= work.Length && sp.Off + sp.Prev.Length <= work.Length);
                    if (inRange < splices.Count)
                    {
                        warnings.Add($"Section 0x{secOff:X8}: skipped {splices.Count - inRange} splice(s) outside the section payload (merged sibling HII modules are read-only).");
                        splices = splices.Where(sp => sp.Off >= 0 && sp.Off <= work.Length && sp.Off + sp.Prev.Length <= work.Length).ToList();
                    }
                }

                // Nested targets that live in this container must be rebased over the splices this group
                // materialises. Dry-run the splice materialisation on the same blob Rebuild() will splice.
                if (splices.Count > 0 && work.Length == loc.Value.Sec.Decoded.Length
                    && nestedGroups.Any(n => n.OuterSectionOffset == secOff))
                {
                    Splicer.Materialize(work, splices, out var outOffs);
                    var acted = new List<(int Off, int Delta)>();
                    for (int i = 0; i < splices.Count; i++)
                        if (outOffs[i] >= 0) acted.Add((splices[i].Off, splices[i].Delta));
                    acted.Sort((a, b) => a.Off.CompareTo(b.Off));
                    outerSpliceShift[secOff] = acted;
                }

                var secRep = Rebuild(current, secOff, work, 0, splices, blobPatches, reg);
                current = secRep.Rom;
                allGapMode &= secRep.SizeFieldsKept;
                warnings.AddRange(secRep.Warnings);
                summaryParts.Add(secRep.Desc);
            }

            // QC D3 / QC2-001: nested (depth-2) targets — a compressed section inside a decoded container.
            // Re-resolve through the container rebuilt by phase 3a and rebuild both layers
            // (inner payload re-encode → container file/FV fields → outer ROM section).
            foreach (var grp in nestedGroups
                         .OrderByDescending(g => g.OuterSectionOffset)
                         .ThenByDescending(g => g.SecOff))
            {
                int secOff = grp.SecOff;
                if (outerSpliceShift.TryGetValue(grp.OuterSectionOffset, out var acted) && acted.Count > 0)
                    secOff = Splicer.TranslateOffset(secOff, acted);
                var ops = grp.Ops;

                var nested = TryLocateNestedSection(current, secOff, reg, ops);
                if (nested is not { } nl)
                    throw new InvalidOperationException($"Target section 0x{grp.SecOff:X8} not found during plan replay.");

                var ctx = TryInnerPayloadCtx(nl.Host, nl.File, nl.Sec, nl.FvOff, reg)
                    ?? throw new InvalidOperationException($"Nested section 0x{secOff:X8} is not an LZMA-framed payload and cannot be re-encoded.");
                var innerWork = (byte[])nl.Decoded.Clone();
                var innerSplices = new List<SpliceEvent>();
                var innerPatches = new List<BlobPatch>();
                ApplySectionOps(ops, ref innerWork, innerSplices, innerPatches, grp.SecOff, warnings, reg);
                var nrep = RebuildPayload(current, nl.OuterSectionOffset, innerWork, innerSplices, ctx, reg);
                current = nrep.Rom;
                allGapMode &= nrep.SizeFieldsKept;
                warnings.AddRange(nrep.Warnings);
                summaryParts.Add("nested " + nrep.Desc);
            }

            // Phase 4: final top-level FFS checksum fix-up. Raw default writes, raw splices and compressed-section
            // rebuilds edit FFS payload bytes in place, so no structural path recomputes the owning file's checksum
            // for them. Runs on the finished image so it covers every edit that landed in the same file.
            FixFfsChecksums(rom, current, reg, warnings, plan);

            // Applies a group's operations to a decoded section payload. The blob-overwrite guard refuses a
            // write whose PreviousBytes do not match the section content (a merged HII blob that does not
            // belong to this section) and clips a blob that runs past the section payload.
            void ApplySectionOps(List<PatchOperation> ops, ref byte[] work, List<SpliceEvent> splices, List<BlobPatch> blobPatches, int secOff, List<string> warnings, CodecRegistry reg)
            {
                foreach (var op in ops)
                {
                    switch (op.Kind)
                    {
                        case PatchOperationKind.ReplaceSectionContent:
                            work = (byte[])op.NewBytes.Clone();
                            break;
                        case PatchOperationKind.OverwriteBytes:
                        case PatchOperationKind.UpdateSetupDefaults:
                        {
                            if (op.Offset < 0 || op.Offset > work.Length)
                                throw new InvalidOperationException($"Section 0x{secOff:X8} overwrite @0x{op.Offset:X8} out of range.");
                            // Long arithmetic: a crafted huge NewBytes length must not wrap int past the clip guard.
                            bool overflows = (long)op.Offset + op.NewBytes.Length > work.Length;
                            if (op.PreviousBytes.Length > 0)
                            {
                                int cmp = Math.Min(op.PreviousBytes.Length, work.Length - op.Offset);
                                bool prefixOk = cmp > 0 && work.AsSpan(op.Offset, cmp).SequenceEqual(op.PreviousBytes.AsSpan(0, cmp));
                                if (overflows)
                                {
                                    if (!prefixOk)
                                        throw new InvalidOperationException($"Section 0x{secOff:X8} content mismatch at 0x{op.Offset:X8} ({op.Description}) — refusing to write a blob that is not this section's payload.");
                                    warnings.Add($"Section 0x{secOff:X8}: {op.NewBytes.Length - (work.Length - op.Offset):N0} blob byte(s) beyond the section payload skipped (merged sibling HII modules are read-only).");
                                }
                                else if (!prefixOk)
                                {
                                    warnings.Add($"overwrite prev mismatch inside section 0x{secOff:X8} @0x{op.Offset:X8} ({op.Description})");
                                }
                            }
                            int writeLen = Math.Min(op.NewBytes.Length, work.Length - op.Offset);
                            Buffer.BlockCopy(op.NewBytes, 0, work, op.Offset, writeLen);
                            break;
                        }
                        case PatchOperationKind.SpliceRegion:
                            splices.Add(new SpliceEvent
                            {
                                Off = op.Offset,
                                Prev = op.PreviousBytes,
                                Next = op.NewBytes,
                                Desc = op.Description,
                            });
                            break;
                        case PatchOperationKind.ReplaceNode:
                        case PatchOperationKind.UpdateMicrocode:
                            blobPatches.Add(new BlobPatch
                            {
                                Off = op.Offset,
                                Data = op.NewBytes,
                                What = op.Description,
                                Seq = op.Sequence,
                            });
                            break;
                        case PatchOperationKind.InsertNode:
                        {
                            var (ivol, ivOff) = FfWalker.WalkInnerFv(work, reg);
                            if (ivol == null)
                                throw new InvalidOperationException($"Section 0x{secOff:X8} has no inner FV for InsertNode.");
                            work = InsertFfsFile(work, ivOff, op.NewBytes, reg);
                            break;
                        }
                        case PatchOperationKind.DeleteNode:
                            work = DeleteFfsFile(work, op.Offset, reg);
                            break;
                    }
                }
            }

            var verify = VerifyBasic(rom, current, reg);
            var res = new BuildResult
            {
                Success = true,
                OutputBytes = current,
                SizePreserved = current.Length == rom.Length,
                ZeroShiftGapMode = allGapMode,
                Summary = string.Join(" | ", summaryParts),
                Verification = verify,
            };
            res.Warnings.AddRange(warnings);
            res.TouchedProtectedRanges.AddRange(touchedProtected);
            return res;
        }
        catch (Exception ex)
        {
            return BuildResult.Fail(ex.Message, warnings);
        }
    }

    /// <summary>
    /// Recomputes FFS checksums for top-level files whose bytes were edited in place (no structural rebuild):
    /// the <c>EFI_FFS_ATTRIB_CHECKSUM</c> (0x40) data checksum when payload bytes changed, and the header
    /// IntegrityCheck low byte when header bytes changed. The data-checksum rule (whole body, or body minus its
    /// trailing 2-byte trailer) is detected on the original file so a factory convention is never guessed.
    /// Runs on the finished image so it sees every edit that landed in the same file; each derived byte is also
    /// recorded in <paramref name="plan"/> so the post-write intended-range map accounts for it.
    /// </summary>
    private static void FixFfsChecksums(byte[] baseline, byte[] image, CodecRegistry reg, List<string> warnings, FirmwarePatchPlan plan)
    {
        if (baseline.Length != image.Length) return;

        FfWalker w0;
        FfWalker w1;
        try
        {
            w0 = new FfWalker(baseline, reg, eagerDecode: false);
            w0.ScanImage();
            w1 = new FfWalker(image, reg, eagerDecode: false);
            w1.ScanImage();
        }
        catch (Exception ex)
        {
            warnings.Add("FFS checksum fix-up: volume walk failed: " + ex.Message);
            return;
        }

        int seq = plan.Operations.Count;
        void RecordFix(int at, byte oldByte, byte newByte, string what)
        {
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                Offset = at,
                PreviousBytes = new[] { oldByte },
                NewBytes = new[] { newByte },
                Description = $"FFS {what} fix-up @0x{at:X8}",
                Sequence = ++seq,
            });
        }

        foreach (var v1 in w1.Vols)
        {
            var v0 = w0.Vols.FirstOrDefault(v => v.Off == v1.Off);
            if (v0 == null) continue;

            foreach (var f1 in v1.Files)
            {
                if (f1.FileType is 0xF0 or 0xFE) continue;
                int off = f1.Off, hdr = f1.HdrSize, size = (int)f1.Size;
                if (hdr < 24 || size < hdr || off < 0 || off + size > image.Length) continue;

                // Same slot and shape in the input image: a file that moved or changed size came out of a
                // structural path that owns its header (and its checksums) already.
                var f0 = v0.Files.FirstOrDefault(x => x.Off == off);
                if (f0 == null || f0.FileType != f1.FileType || f0.Attr != f1.Attr
                    || f0.HdrSize != hdr || f0.Size != f1.Size) continue;

                bool headerChanged = false;
                for (int i = 0; i < hdr; i++)
                {
                    if (i is 0x10 or 0x11) continue;
                    if (baseline[off + i] != image[off + i]) { headerChanged = true; break; }
                }
                bool dataChanged = false;
                for (int i = hdr; i < size; i++)
                    if (baseline[off + i] != image[off + i]) { dataChanged = true; break; }
                if (!headerChanged && !dataChanged) continue;

                if (headerChanged)
                {
                    int icRule = FileIcRule(HexUtil.Slice(baseline, off, hdr), hdr);
                    if (icRule > 0)
                    {
                        byte[] h1 = HexUtil.Slice(image, off, hdr);
                        FileIcFix(h1, hdr, icRule);
                        if (h1[16] != image[off + 16])
                        {
                            image[off + 16] = h1[16];
                            RecordFix(off + 0x10, baseline[off + 16], h1[16], "header checksum");
                        }
                    }
                    else warnings.Add($"FFS 0x{off:X8}: header IntegrityCheck NOT recomputed");
                }

                if (!dataChanged || (f1.Attr & 0x40) == 0) continue;
                int bodyLen = size - hdr;
                int dRule = DataCksumRule(baseline[off + 0x11], baseline, off + hdr, bodyLen);
                if (dRule < 0)
                {
                    warnings.Add($"FFS 0x{off:X8}: data checksum NOT recomputed");
                    continue;
                }
                byte ck = Cksum8(image, off + hdr, bodyLen - (dRule == 1 ? 2 : 0));
                if (ck != image[off + 0x11])
                {
                    image[off + 0x11] = ck;
                    RecordFix(off + 0x11, baseline[off + 0x11], ck, "data checksum");
                }
            }
        }
    }

    public static VerificationResult VerifyBasic(byte[] baseline, byte[] rebuilt, CodecRegistry? codecs = null)
    {
        var v = new VerificationResult();
        v.Checks.Add(new VerificationCheck
        {
            Name = "Image length preserved",
            Passed = baseline.Length == rebuilt.Length,
            Detail = $"{rebuilt.Length:N0} B vs baseline {baseline.Length:N0} B",
        });

        var w0 = new FfWalker(baseline, codecs, eagerDecode: false);
        w0.ScanImage();
        var w1 = new FfWalker(rebuilt, codecs, eagerDecode: false);
        w1.ScanImage();

        v.Checks.Add(new VerificationCheck
        {
            Name = "UEFI volumes re-walkable",
            Passed = w1.Vols.Count >= w0.Vols.Count && w1.Vols.Count > 0,
            Detail = $"volumes {w1.Vols.Count} (baseline {w0.Vols.Count}), files {w1.CountFiles()} (baseline {w0.CountFiles()})",
        });

        // Pad-file invariance guard: FFS_PAD files must stay at the same offset/size/bytes.
        // A compressed-section rebuild that GROWS shifts every following file, which is the
        // exact silent-brick class this guard exists for — fail the build verification loudly.
        var (padOk, padCount, padDetail) = UefiPatchExecutor.VerifyPadFilesUnchanged(baseline, rebuilt, codecs);
        v.Checks.Add(new VerificationCheck
        {
            Name = "FV Pad-File Invariance (pad-file invariance guard)",
            Passed = padOk,
            Detail = padDetail,
        });

        var diff = ByteDiff.Compare(baseline, rebuilt);
        v.Checks.Add(new VerificationCheck
        {
            Name = "Diff summary",
            Passed = true,
            Detail = diff.IsIdentical ? "0 bytes changed (byte-identical)" : $"{diff.TotalChangedBytes:N0} bytes changed across {diff.Ranges.Count} range(s)",
        });

        // Fixed-address/XIP and non-default-alignment files must keep their offset/size. A rebuild that
        // grows a compressed section shifts following files; refuse to call that verified when one of those
        // files is fixed/XIP/aligned (the pad guard only catches 0xFF/0xFE pad files).
        if (baseline.Length != rebuilt.Length)
        {
            v.Checks.Add(new VerificationCheck
            {
                Name = "Fixed/XIP File Invariance (fixed-address guard)",
                Passed = true,
                Detail = "image length changed; fixed-address offsets not comparable",
            });
        }
        else
        {
            var fixedMoves = new List<string>();
            int fixedCount = 0;
            foreach (var v0 in w0.Vols)
            {
                var v1 = w1.Vols.FirstOrDefault(x => x.Off == v0.Off);
                if (v1 == null) continue;
                foreach (var f0 in v0.Files)
                {
                    if (f0.FileType is 0xF0 or 0xFE) continue;
                    if (!IsRelocationProtected(f0, v0) && (f0.Attr & 0x38) == 0) continue;
                    fixedCount++;
                    var f1 = v1.Files.FirstOrDefault(x => x.Off == f0.Off && x.Guid == f0.Guid);
                    if (f1 == null)
                        fixedMoves.Add($"{f0.Guid} @0x{f0.Off:X8} moved/removed");
                    else if (f1.Size != f0.Size)
                        fixedMoves.Add($"{f0.Guid} @0x{f0.Off:X8} size 0x{f0.Size:X}->0x{f1.Size:X}");
                }
            }
            v.Checks.Add(new VerificationCheck
            {
                Name = "Fixed/XIP File Invariance (fixed-address guard)",
                Passed = fixedMoves.Count == 0,
                Detail = fixedCount == 0
                    ? "0 fixed/XIP or aligned files present"
                    : fixedMoves.Count == 0
                        ? $"{fixedCount} fixed/XIP or aligned file(s) kept offset/size"
                        : $"{fixedMoves.Count}/{fixedCount} relocated: {string.Join("; ", fixedMoves.Take(6))}",
            });
        }

        return v;
    }

    // ---- Helpers & Factory-Validated Checksums ----

    /// <summary>
    /// True when relocating <paramref name="f"/> inside <paramref name="v"/> can break a fixed-address / XIP
    /// contract: FFS_ATTRIB_FIXED, VTF, SECURITY_CORE/PEI_CORE file types, or a PEIM in a PEI-phase volume.
    /// PEIM-typed files in a mixed DXE volume (main FVs that also carry DXE drivers) are not XIP-dispatched
    /// there and have always been shifted by compressed-section growth.
    /// </summary>
    private static bool IsRelocationProtected(FfFile f, FfVolume v)
    {
        if ((f.Attr & 0x04) != 0) return true;
        if (f.Guid.StartsWith(UefiGuids.VolumeTopFileGuidPrefix, StringComparison.OrdinalIgnoreCase)) return true;
        if (f.FileType is 0x03 or 0x04) return true;
        if (f.FileType == 0x06)
        {
            bool mixedDxe = v.Files.Any(x => x.FileType is 0x05 or 0x07 or 0x09 or 0x0A);
            return !mixedDxe;
        }
        return false;
    }

    private static int OutOff(int y, List<Acted> acted)
    {
        int lo = 0, hi = acted.Count - 1, idx = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (acted[mid].Off <= y) { idx = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        long sum = 0;
        for (int i = 0; i <= idx; i++) sum += acted[i].Delta;
        long r = (long)y + sum;
        if (r < 0 || r > int.MaxValue) throw new InvalidOperationException($"outOff(0x{y:X8}) = {r} out of range.");
        return (int)r;
    }

    private static long ReadLe64(byte[] d, int o) => (long)BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(o, 8));
    private static long ReadLe32(byte[] d, int o) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o, 4));
    private static long ReadLe16(byte[] d, int o) => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o, 2));

    private static byte[] LeBytes(long v, int n)
    {
        byte[] r = new byte[n];
        for (int i = 0; i < n; i++) { r[i] = (byte)(v & 0xFF); v >>= 8; }
        return r;
    }

    private static void WriteLe(byte[] d, int o, long v, int n)
    {
        for (int i = 0; i < n; i++) { d[o + i] = (byte)(v & 0xFF); v >>= 8; }
    }

    /// <summary>
    /// Validates which FFS header IntegrityCheck.Header rule reproduces the factory header byte.
    /// The State byte is at fixed offset 23 for every header shape (24/28/32 bytes), so the spec rule
    /// (R2) excludes bytes 16..17 and byte 23; R1 is the tolerant 24-byte variant that also sums State.
    /// </summary>
    public static int FileIcRule(byte[] hdr, int hdrSize)
    {
        if (hdrSize < 18 || hdrSize > hdr.Length) return -1;
        byte ic = hdr[16];
        long s1 = 0, s2 = 0;
        for (int i = 0; i < hdrSize; i++)
        {
            if (i >= 16 && i < 18) continue;
            s1 += hdr[i];
            if (i != 23) s2 += hdr[i];
        }
        if ((-s2 & 0xFF) == ic) return 2;
        if (hdrSize == 24 && (-s1 & 0xFF) == ic) return 1;
        return -1;
    }

    public static void FileIcFix(byte[] hdr, int hdrSize, int rule)
    {
        long s = 0;
        for (int i = 0; i < hdrSize; i++)
        {
            if (i >= 16 && i < 18) continue;
            // State (+23) is excluded by rule 2 and always for large (28/32-byte) headers.
            if (i == 23 && (rule == 2 || hdrSize >= 28)) continue;
            s += hdr[i];
        }
        hdr[16] = (byte)(-s & 0xFF);
    }

    public static byte Cksum8(byte[] data, int off, int len) =>
        Checksums.FixSum8(data.AsSpan(off, len));

    public static int DataCksumRule(byte stored, byte[] data, int off, int len)
    {
        if (stored == Cksum8(data, off, len)) return 0;
        if (len >= 2 && stored == Cksum8(data, off, len - 2)) return 1;
        return -1;
    }
}

/// <summary>
/// Payload carried by a <see cref="PatchOperation"/> when rebuilding a double-compressed Setup file.
/// </summary>
public sealed class InnerPayloadRebuildRequest
{
    public required InnerPayloadCtx Context { get; init; }
    public required byte[] Work { get; init; }
    public required List<SpliceEvent> Splices { get; init; }
}
