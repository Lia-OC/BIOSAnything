using System.Globalization;
using System.Text;

namespace BiosStudio.Core.Patching;

/// <summary>
/// Target domain of a universal patch rule (UEFI FFS section vs Legacy BIOS module).
/// </summary>
public enum PatchTargetKind
{
    UefiSection = 0,
    LegacyModule = 1,
}

/// <summary>
/// Matching mode of a patch rule (`P:` pattern search vs `O:` fixed offset write).
/// </summary>
public enum PatchRuleKind
{
    Pattern = 0,
    Offset = 1,
}

/// <summary>
/// Single UEFIPatch-compatible binary patch rule supporting nibble wildcards (`.`) in find patterns
/// AND nibble preservation (`.`) in replace patterns across both UEFI FFS sections and Legacy BIOS modules.
/// </summary>
public sealed class PatchRule
{
    public int LineNumber { get; init; }
    public string RawLine { get; init; } = "";
    public string? Comment { get; init; }
    public PatchTargetKind TargetKind { get; init; }

    /// <summary>UEFI FFS File GUID (when <see cref="TargetKind"/> is <see cref="PatchTargetKind.UefiSection"/>).</summary>
    public Guid? FileGuid { get; init; }

    /// <summary>UEFI Section Type byte (0x10..0x1C) when <see cref="TargetKind"/> is <see cref="PatchTargetKind.UefiSection"/>.</summary>
    public byte? SectionType { get; init; }

    /// <summary>Legacy module selector (e.g. "0x1B", "0x15", "0x55", "0x5000", "B00") for Legacy rules.</summary>
    public string? LegacyModuleSelector { get; init; }

    public PatchRuleKind Kind { get; init; }

    /// <summary>Target byte offset inside section/module body when <see cref="Kind"/> is <see cref="PatchRuleKind.Offset"/>.</summary>
    public int? TargetOffset { get; init; }

    public string FindPatternHex { get; init; } = "";
    public string ReplacePatternHex { get; init; } = "";

    public byte[] FindBytes { get; init; } = Array.Empty<byte>();
    public byte[] FindMask { get; init; } = Array.Empty<byte>();
    public byte[] ReplaceBytes { get; init; } = Array.Empty<byte>();
    public byte[] ReplaceMask { get; init; } = Array.Empty<byte>();

    public int ByteLength => ReplaceBytes.Length;

    public string TargetLabel => TargetKind == PatchTargetKind.UefiSection
        ? $"{FileGuid?.ToString().ToUpperInvariant()} 0x{SectionType ?? 0:X2}"
        : $"MOD:{LegacyModuleSelector}";
}

/// <summary>
/// Single concrete byte match/application produced by a <see cref="PatchRule"/>.
/// </summary>
public sealed class PatchRuleHit
{
    public PatchRule Rule { get; init; } = null!;
    public int Offset { get; init; }
    public byte[] OriginalBytes { get; init; } = Array.Empty<byte>();
    public byte[] PatchedBytes { get; init; } = Array.Empty<byte>();
    public string TargetDescription { get; init; } = "";
}

/// <summary>
/// Aggregated hit counts, diagnostics, and matched offsets from evaluating or applying a set of <see cref="PatchRule"/>s.
/// </summary>
public sealed class PatchApplySummary
{
    public int TotalRules { get; set; }
    public int MatchedRules { get; set; }
    public int UnmatchedRules { get; set; }
    public int TotalHits { get; set; }
    public List<PatchRuleHit> Hits { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();

    /// <summary>UEFIPatch-style compact summary: `[totalHits/matchedRules/unmatchedRules]`.</summary>
    public string CompactStats => $"[{TotalHits}/{MatchedRules}/{UnmatchedRules}]";
}

/// <summary>
/// Universal UEFIPatch-compatible `patches.txt` parser, nibble-wildcard matcher, and nibble-preserving applier.
/// Supports:
/// - UEFI lines: `&lt;FileGuid&gt; &lt;SecTypeHex 10..1C&gt; P|O:&lt;findOrOffset&gt;:&lt;replace&gt;`
/// - Legacy lines: `MOD:&lt;HexIdOrClass&gt; P|O:&lt;findOrOffset&gt;:&lt;replace&gt;`
/// - `.` nibble wildcard in `&lt;find&gt;` AND `.` nibble preservation in `&lt;replace&gt;`!
/// </summary>
public static class UniversalPatchEngine
{
    private static readonly HashSet<byte> AllowedUefiSectionTypes = new()
    {
        0x10, // PE32
        0x11, // PIC
        0x12, // TE
        0x13, // DXE_DEPEX
        0x14, // VERSION
        0x15, // USER_INTERFACE
        0x16, // COMPATIBILITY16
        0x18, // FREEFORM_SUBTYPE_GUID
        0x19, // RAW
        0x1B, // PEI_DEPEX
        0x1C, // SMM_DEPEX
    };

    public static bool IsAllowedUefiSectionType(byte sectionType) => AllowedUefiSectionTypes.Contains(sectionType);

    /// <summary>
    /// Parses a UEFIPatch-style `patches.txt` document (tolerant of trailing whitespace, blank lines, and `#` comments).
    /// </summary>
    public static List<PatchRule> ParsePatchesText(string text, out List<string> errors)
    {
        errors = new List<string>();
        var rules = new List<PatchRule>();
        if (string.IsNullOrEmpty(text))
            return rules;

        string? pendingComment = null;
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            int lineNo = i + 1;
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0)
            {
                pendingComment = null;
                continue;
            }
            if (trimmed.StartsWith('#'))
            {
                string c = trimmed.TrimStart('#').Trim();
                if (!string.IsNullOrEmpty(c))
                    pendingComment = pendingComment == null ? c : $"{pendingComment} | {c}";
                continue;
            }

            // Strip inline '#' comment if present
            int hashIdx = trimmed.IndexOf('#');
            string? inlineComment = null;
            if (hashIdx >= 0)
            {
                inlineComment = trimmed[(hashIdx + 1)..].Trim();
                trimmed = trimmed[..hashIdx].Trim();
            }

            if (TryParseSingleRule(trimmed, lineNo, inlineComment ?? pendingComment, out var rule, out string? err) && rule != null)
            {
                rules.Add(rule);
            }
            else
            {
                errors.Add($"Line {lineNo}: {err}");
            }

            pendingComment = null;
        }

        return rules;
    }

    public static PatchRule ParseSingleRule(string line)
    {
        if (!TryParseSingleRule(line.Trim(), 1, null, out var rule, out string? error) || rule == null)
            throw new FormatException($"Invalid patch rule '{line}': {error}");
        return rule;
    }

    public static bool TryParseSingleRule(
        string trimmedLine,
        int lineNumber,
        string? comment,
        out PatchRule? rule,
        out string? error)
    {
        rule = null;
        error = null;

        string[] tokens = trimmedLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2)
        {
            error = "Expected '<GUID> <SecHex> P|O:...' or 'MOD:<Id> P|O:...'.";
            return false;
        }

        PatchTargetKind targetKind;
        Guid? fileGuid = null;
        byte? secType = null;
        string? legacySel = null;
        string patchSpec;

        if (tokens[0].StartsWith("MOD:", StringComparison.OrdinalIgnoreCase))
        {
            targetKind = PatchTargetKind.LegacyModule;
            legacySel = tokens[0][4..].Trim();
            if (string.IsNullOrEmpty(legacySel))
            {
                error = "Missing legacy module selector after 'MOD:'.";
                return false;
            }
            patchSpec = tokens[1];
        }
        else
        {
            if (tokens.Length < 3)
            {
                error = "UEFI patch rule requires 3 tokens: <GUID> <SecTypeHex> <P|O:...>.";
                return false;
            }
            if (!Guid.TryParse(tokens[0], out var g))
            {
                error = $"Invalid File GUID '{tokens[0]}'.";
                return false;
            }
            string secHex = tokens[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? tokens[1][2..] : tokens[1];
            if (!byte.TryParse(secHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte st))
            {
                error = $"Invalid section type hex '{tokens[1]}'.";
                return false;
            }
            if (!AllowedUefiSectionTypes.Contains(st))
            {
                error = $"Section type 0x{st:X2} is not in the UEFIPatch whitelist (10,11,12,13,14,15,16,18,19,1B,1C).";
                return false;
            }

            targetKind = PatchTargetKind.UefiSection;
            fileGuid = g;
            secType = st;
            patchSpec = tokens[2];
        }

        string[] specParts = patchSpec.Split(':');
        if (specParts.Length != 3)
        {
            error = $"Patch spec '{patchSpec}' must have format P:<find>:<replace> or O:<hexOffset>:<replace>.";
            return false;
        }

        string mode = specParts[0].ToUpperInvariant();
        string arg1 = specParts[1];
        string repHex = specParts[2].ToUpperInvariant();

        if (!TryParseNibblePattern(repHex, out byte[] repBytes, out byte[] repMask, out string? repErr))
        {
            error = $"Invalid replace pattern: {repErr}";
            return false;
        }

        if (mode == "P")
        {
            string findHex = arg1.ToUpperInvariant();
            if (!TryParseNibblePattern(findHex, out byte[] findBytes, out byte[] findMask, out string? findErr))
            {
                error = $"Invalid find pattern: {findErr}";
                return false;
            }
            if (findBytes.Length != repBytes.Length)
            {
                error = $"Find pattern length ({findBytes.Length} B) does not match replace pattern length ({repBytes.Length} B).";
                return false;
            }
            if (findBytes.Length == 0)
            {
                error = "Pattern cannot be empty.";
                return false;
            }

            rule = new PatchRule
            {
                LineNumber = lineNumber,
                RawLine = trimmedLine,
                Comment = comment,
                TargetKind = targetKind,
                FileGuid = fileGuid,
                SectionType = secType,
                LegacyModuleSelector = legacySel,
                Kind = PatchRuleKind.Pattern,
                FindPatternHex = findHex,
                ReplacePatternHex = repHex,
                FindBytes = findBytes,
                FindMask = findMask,
                ReplaceBytes = repBytes,
                ReplaceMask = repMask,
            };
            return true;
        }

        if (mode == "O")
        {
            string offStr = arg1.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? arg1[2..] : arg1;
            if (!int.TryParse(offStr, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int off) || off < 0)
            {
                error = $"Invalid hex offset '{arg1}'.";
                return false;
            }
            if (repBytes.Length == 0)
            {
                error = "Replace pattern cannot be empty.";
                return false;
            }

            rule = new PatchRule
            {
                LineNumber = lineNumber,
                RawLine = trimmedLine,
                Comment = comment,
                TargetKind = targetKind,
                FileGuid = fileGuid,
                SectionType = secType,
                LegacyModuleSelector = legacySel,
                Kind = PatchRuleKind.Offset,
                TargetOffset = off,
                ReplacePatternHex = repHex,
                ReplaceBytes = repBytes,
                ReplaceMask = repMask,
            };
            return true;
        }

        error = $"Unknown patch mode '{mode}'; expected 'P' or 'O'.";
        return false;
    }

    /// <summary>
    /// Formats rules back to UEFIPatch-compatible `patches.txt` text (with optional trailing space for UEFIPatch 0.28.0 compatibility).
    /// </summary>
    public static string FormatPatchesText(IEnumerable<PatchRule> rules, bool uefiPatchCompatTrailingSpace = true)
    {
        var sb = new StringBuilder();
        string trail = uefiPatchCompatTrailingSpace ? " " : "";
        foreach (var r in rules)
        {
            if (!string.IsNullOrWhiteSpace(r.Comment))
                sb.AppendLine($"# {r.Comment}");

            string target = r.TargetKind == PatchTargetKind.UefiSection
                ? $"{r.FileGuid?.ToString().ToUpperInvariant()} {r.SectionType ?? 0:X2}"
                : $"MOD:{r.LegacyModuleSelector}";
            string spec = r.Kind == PatchRuleKind.Pattern
                ? $"P:{r.FindPatternHex}:{r.ReplacePatternHex}"
                : $"O:{r.TargetOffset ?? 0:X}:{r.ReplacePatternHex}";
            sb.AppendLine($"{target} {spec}{trail}");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Finds all byte offsets in <paramref name="buffer"/> matching <paramref name="rule"/> (nibble-masked).
    /// </summary>
    public static List<int> FindMatches(ReadOnlySpan<byte> buffer, PatchRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var offsets = new List<int>();

        if (rule.Kind == PatchRuleKind.Offset)
        {
            int off = rule.TargetOffset ?? -1;
            if (off >= 0 && off <= buffer.Length - rule.ReplaceBytes.Length)
                offsets.Add(off);
            return offsets;
        }

        byte[] pat = rule.FindBytes;
        byte[] mask = rule.FindMask;
        int len = pat.Length;
        if (len == 0 || len > buffer.Length)
            return offsets;

        // Anchor optimization: pick first fully-known byte (mask == 0xFF) if any
        int anchorIdx = -1;
        byte anchorByte = 0;
        for (int i = 0; i < len; i++)
        {
            if (mask[i] == 0xFF)
            {
                anchorIdx = i;
                anchorByte = pat[i];
                break;
            }
        }

        int limit = buffer.Length - len;
        if (anchorIdx >= 0)
        {
            int pos = 0;
            while (pos <= limit)
            {
                int foundRel = buffer.Slice(pos + anchorIdx, limit - pos + 1).IndexOf(anchorByte);
                if (foundRel < 0) break;
                int cand = pos + foundRel;
                if (MatchesAt(buffer, cand, pat, mask))
                    offsets.Add(cand);
                pos = cand + 1;
            }
        }
        else
        {
            for (int cand = 0; cand <= limit; cand++)
            {
                if (MatchesAt(buffer, cand, pat, mask))
                    offsets.Add(cand);
            }
        }

        return offsets;
    }

    /// <summary>
    /// Applies a set of <see cref="PatchRule"/>s to a copy of <paramref name="originalBody"/>,
    /// preserving original nibbles wherever `.` appears in the replace pattern.
    /// </summary>
    public static PatchApplySummary ApplyRulesToBuffer(
        ReadOnlySpan<byte> originalBody,
        IEnumerable<PatchRule> rules,
        string targetDescription,
        out byte[] patchedBody)
    {
        patchedBody = originalBody.ToArray();
        var summary = new PatchApplySummary();

        foreach (var rule in rules)
        {
            summary.TotalRules++;

            if (rule.Kind == PatchRuleKind.Offset)
            {
                int off = rule.TargetOffset ?? -1;
                if (off < 0 || off > patchedBody.Length - rule.ReplaceBytes.Length)
                {
                    summary.UnmatchedRules++;
                    summary.Errors.Add($"Line {rule.LineNumber}: Offset 0x{off:X}+{rule.ReplaceBytes.Length} out of bounds for {targetDescription} (len 0x{patchedBody.Length:X}).");
                    continue;
                }

                byte[] origSlice = patchedBody.AsSpan(off, rule.ReplaceBytes.Length).ToArray();
                byte[] newSlice = ApplyMaskedWrite(patchedBody.AsSpan(off, rule.ReplaceBytes.Length), rule.ReplaceBytes, rule.ReplaceMask);
                summary.MatchedRules++;
                summary.TotalHits++;
                summary.Hits.Add(new PatchRuleHit
                {
                    Rule = rule,
                    Offset = off,
                    OriginalBytes = origSlice,
                    PatchedBytes = newSlice,
                    TargetDescription = targetDescription,
                });
                continue;
            }

            // Pattern match on current buffer state (sequential semantics matching UEFIPatch)
            var matches = FindMatches(patchedBody, rule);
            if (matches.Count == 0)
            {
                summary.UnmatchedRules++;
                continue;
            }

            summary.MatchedRules++;
            foreach (int off in matches)
            {
                byte[] origSlice = patchedBody.AsSpan(off, rule.ReplaceBytes.Length).ToArray();
                byte[] newSlice = ApplyMaskedWrite(patchedBody.AsSpan(off, rule.ReplaceBytes.Length), rule.ReplaceBytes, rule.ReplaceMask);
                summary.TotalHits++;
                summary.Hits.Add(new PatchRuleHit
                {
                    Rule = rule,
                    Offset = off,
                    OriginalBytes = origSlice,
                    PatchedBytes = newSlice,
                    TargetDescription = targetDescription,
                });
            }
        }

        return summary;
    }

    private static bool MatchesAt(ReadOnlySpan<byte> buf, int offset, byte[] pat, byte[] mask)
    {
        for (int i = 0; i < pat.Length; i++)
        {
            if ((buf[offset + i] & mask[i]) != pat[i])
                return false;
        }
        return true;
    }

    private static byte[] ApplyMaskedWrite(Span<byte> dest, byte[] repBytes, byte[] repMask)
    {
        byte[] result = new byte[repBytes.Length];
        for (int i = 0; i < repBytes.Length; i++)
        {
            byte merged = (byte)((dest[i] & ~repMask[i]) | (repBytes[i] & repMask[i]));
            dest[i] = merged;
            result[i] = merged;
        }
        return result;
    }

    public static bool TryParseNibblePattern(string hex, out byte[] bytes, out byte[] mask, out string? error)
    {
        bytes = Array.Empty<byte>();
        mask = Array.Empty<byte>();
        error = null;

        if ((hex.Length & 1) != 0)
        {
            error = $"Hex pattern length ({hex.Length}) must be even.";
            return false;
        }

        int n = hex.Length / 2;
        bytes = new byte[n];
        mask = new byte[n];

        for (int i = 0; i < n; i++)
        {
            char hi = hex[i * 2];
            char lo = hex[i * 2 + 1];

            byte b = 0;
            byte m = 0;

            if (hi != '.')
            {
                int v = HexVal(hi);
                if (v < 0) { error = $"Invalid hex symbol '{hi}'."; return false; }
                b |= (byte)(v << 4);
                m |= 0xF0;
            }

            if (lo != '.')
            {
                int v = HexVal(lo);
                if (v < 0) { error = $"Invalid hex symbol '{lo}'."; return false; }
                b |= (byte)v;
                m |= 0x0F;
            }

            bytes[i] = b;
            mask[i] = m;
        }

        return true;
    }

    private static int HexVal(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'A' and <= 'F' => c - 'A' + 10,
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => -1,
    };
}
