using System.Runtime.InteropServices;

namespace BiosStudio.Codecs.Lzma;

/// <summary>
/// P/Invoke bridge to the native lzma7zenc.dll: 7-Zip 26.02's one-shot
/// LzmaEncode built /O2 /MT from diag/7zsrc-dl/C (source + build script:
/// native/lzma7zenc/). Same encoder core the managed Lzma7zEnc is a port of,
/// with the same one-shot data-size semantics (MemPrepare -> SetDataSize(srcLen)
/// before MatchFinder_Create, so hashMask derives from min(srcLen, dict) exactly
/// like the managed engine).
///
/// Speed (f4b 30.4 MB blob): native MT2 ~3.5 s vs managed MT ~4.6 s vs managed
/// ST ~10 s. Output is byte-identical across engines (corpus 5 blobs x ST/MT2 +
/// C-reference cross-checks + ROM ladders F4b/X670E).
///
/// Availability is probed once (static ctor): a missing/broken DLL sets
/// Available=false and every caller silently runs the managed engine, so the
/// feature degrades to pre-native behavior with zero code-path risk.
/// </summary>
public static class Lzma7zNative
{
    const int kVersion = 260201;

    [DllImport("lzma7zenc.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int Lzma7zVersion();

    [DllImport("lzma7zenc.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int Lzma7zEncode(byte[] src, uint srcLen, int lc, int lp, int pb,
        uint dictSize, int numThreads, int writeEndMark, byte[] dst, uint dstCap, out uint dstLen);

    [DllImport("lzma7zenc.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int Lzma7zEncodeEx(byte[] src, uint srcLen, int lc, int lp, int pb,
        uint dictSize, int numThreads, int writeEndMark, int fb, int mc, int level,
        byte[] dst, uint dstCap, out uint dstLen);

    /// <summary>True when the DLL exposes the effort-parameterised export (Lzma7zEncodeEx).</summary>
    static bool _hasEx;

    public static bool HasExtendedEncode => _hasEx;

    static bool ProbeEx()
    {
        if (!Available) return false;
        try
        {
            // Call with a zero-length input: cheapest possible probe of the export.
            byte[] empty = Array.Empty<byte>();
            byte[] buf = new byte[64];
            Lzma7zEncodeEx(empty, 0, 3, 0, 2, 1 << 16, 1, 0, 32, 32, 5, buf, 64, out _);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when the DLL loaded and its export answers with the expected version.</summary>
    public static readonly bool Available;

    /// <summary>Why the DLL is unusable (null when Available) — diagnostics only.</summary>
    public static readonly string? LoadError;

    static Lzma7zNative()
    {
        // Never throws: a failing static ctor would poison every later access with
        // TypeInitializationException, so all load failures land in Available/LoadError.
        try
        {
            Available = Lzma7zVersion() == kVersion;
            LoadError = Available ? null : "version mismatch";
        }
        catch (Exception ex)
        {
            Available = false;
            LoadError = ex is DllNotFoundException or EntryPointNotFoundException ? "dll not found" : ex.Message;
        }
        _hasEx = ProbeEx();
    }

    /// <summary>
    /// Native one-shot encode of src[0..srcLen). Returns false when the DLL is
    /// unavailable or the encoder errors — the caller then runs the managed
    /// engine. dst is capacity-sized (dstLen bytes valid); one headroom retry
    /// covers the practically-unreachable OUTPUT_EOF case.
    /// </summary>
    public static bool TryEncode(byte[] src, uint srcLen, int lc, int lp, int pb, uint dictSize,
        int numThreads, bool writeEndMark, out byte[] dst, out uint dstLen)
    {
        dst = Array.Empty<byte>();
        dstLen = 0;
        if (!Available) return false;

        // Harness sizing: len + len/2 + 4096 (LZMA1 worst case ~ +6.25% + header).
        uint cap = (uint)(srcLen + srcLen / 2 + 4096);
        byte[] buf = new byte[cap];
        int rc = Lzma7zEncode(src, srcLen, lc, lp, pb, dictSize, numThreads, writeEndMark ? 1 : 0, buf, cap, out dstLen);
        if (rc == 1)
        {
            uint cap2 = dstLen + Math.Max(65536u, srcLen / 16);
            if (cap2 <= cap) cap2 = cap * 2;
            buf = new byte[cap2];
            rc = Lzma7zEncode(src, srcLen, lc, lp, pb, dictSize, numThreads, writeEndMark ? 1 : 0, buf, cap2, out dstLen);
        }
        if (rc != 0) return false;
        dst = buf;
        return true;
    }

    /// <summary>
    /// Native encode with explicit effort (fb = fast bytes, mc = match cycles).
    /// Falls back to <see cref="TryEncode"/> (level-5 defaults) when the loaded DLL
    /// predates the Lzma7zEncodeEx export. Returns false when the DLL is unavailable
    /// or the encoder errors — the caller then runs the managed engine.
    /// </summary>
    public static bool TryEncodeEx(byte[] src, uint srcLen, int lc, int lp, int pb, uint dictSize,
        int numThreads, bool writeEndMark, int fastBytes, int matchCycles,
        out byte[] dst, out uint dstLen)
    {
        if (fastBytes <= 32 && matchCycles <= 32)
            return TryEncode(src, srcLen, lc, lp, pb, dictSize, numThreads, writeEndMark, out dst, out dstLen);

        dst = Array.Empty<byte>();
        dstLen = 0;
        if (!Available) return false;
        if (!_hasEx)
            return TryEncode(src, srcLen, lc, lp, pb, dictSize, numThreads, writeEndMark, out dst, out dstLen);

        int fb = Math.Clamp(fastBytes, 5, 273);
        int mc = Math.Clamp(matchCycles, 1, 1024);

        uint cap = (uint)(srcLen + srcLen / 2 + 4096);
        byte[] buf = new byte[cap];
        int rc = Lzma7zEncodeEx(src, srcLen, lc, lp, pb, dictSize, numThreads, writeEndMark ? 1 : 0,
            fb, mc, 5, buf, cap, out dstLen);
        if (rc == 1)
        {
            uint cap2 = dstLen + Math.Max(65536u, srcLen / 16);
            if (cap2 <= cap) cap2 = cap * 2;
            buf = new byte[cap2];
            rc = Lzma7zEncodeEx(src, srcLen, lc, lp, pb, dictSize, numThreads, writeEndMark ? 1 : 0,
                fb, mc, 5, buf, cap2, out dstLen);
        }
        if (rc != 0) return false;
        dst = buf;
        return true;
    }
}