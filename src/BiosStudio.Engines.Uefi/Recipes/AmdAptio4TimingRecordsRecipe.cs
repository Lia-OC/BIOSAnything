using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// S6 <c>uefi.amd-aptio4-timing-records</c> - the ASUS Aptio IV DDR3 / DDR3L DRAM timing record array
/// (<c>VARSTORE_OCMR_TIMING_SETTINGS_NAME</c> = 93C483A1-D3FA-4E92-B437-733B2A346E23, AM3+ / FM2+ / AM1 / X79).
/// <para>
/// This is the replacement for the AM4 <c>uefi.amd-dram-timing-clamps</c> misfire on DDR3: every timing exists
/// twice inside a 41-byte record - a hidden <c>Numeric</c> value byte at <c>41*n</c> and the visible ASCII
/// <c>String</c> at <c>41*n+1</c> (record index = <c>byteOffset / 41</c>; the String field can start one or two
/// bytes past the value byte, e.g. X79 <c>DRAM REF Cycle Time</c> String +0xF8 / Numeric +0xF6 = record 6).
/// Record order is NOT portable (record 5 is <c>DRAM READ to PRE Time</c> on AM3+ but <c>DRAM COMMAND Mode</c> on
/// FM2+ and <c>DRAM Command Rate</c> on X79), so the match is by NAME and the pair is joined by record index.
/// </para>
/// <para>
/// OneOf records (<c>DRAM WRITE Recovery Time</c>, <c>DRAM REF Cycle Time</c>, <c>DRAM Refresh Rate</c>,
/// <c>DRAM Command Rate</c> on AM3+/FM2+) store an option index, not nanoseconds - they are unlocked (and shown)
/// but never written as a timing value. String questions are never default-rewritten (the BIOS text field reads
/// the ASCII String; the memory init consumes the Numeric byte), so the value write goes to the hidden Numeric.
/// </para>
/// </summary>
public sealed class AmdAptio4TimingRecordsRecipe : OldAmd2RecipeBase
{
    /// <summary>Bytes per timing record: 1 value byte + 40-byte ASCII buffer.</summary>
    public const int RecordStride = 41;

    /// <summary>DDR3 / DDR3L timing record names seen on the AM3+ / FM2+ / AM1 / X79 ASUS Aptio IV images.</summary>
    private static readonly Regex TimingName = new(
        @"^(DRAM\s+(?:CAS#\s+Latency|RAS#\s+to\s+CAS#\s+Delay|RAS#\s+PRE\s+Time|RAS#\s+ACT\s+Time" +
        @"|READ\s+to\s+PRE\s+Time|RAS#\s+to\s+RAS#\s+Delay|WRITE\s+to\s+READ\s+Delay(?:\s*\(DD\))?" +
        @"|CAS#\s+write\s+Latency|Row\s+Cycle\s+Time|READ\s+To\s+WRITE\s+Delay|WRITE\s+To\s+WRITE\s+Timing" +
        @"|READ\s+To\s+READ\s+Timing|WRITE\s+Recovery\s+Time|REF\s+Cycle\s+Time|Refresh\s+Rate" +
        @"|Refresh\s+Interval\s+Time|Command\s+Rate|COMMAND\s+Mode|FOUR\s+ACT\s+WIN\s+Time" +
        @"|CKE\s+Minimum\s+Pulse\s+Width|Write\s+Latency)" +
        @"|t(?:RRDR|RRDD|WWDR|WWDD|RWDR|RWDD|WRDR|WRDD|RWSR|CCDWR|CCD))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>DDR4-only timing names (AM4 boards expose these; no Aptio IV DDR3 table has them).</summary>
    private static readonly Regex Ddr4OnlyName = new(@"^t(?:FAW|RFC2|RFC4|REFI)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Parameter key → the exact record NAME it may write (only the six timings that exist by exact name across the wave).</summary>
    private static readonly (string Key, string Name)[] ParamNames =
    [
        ("Tcl", "DRAM CAS# Latency"),
        ("Trcd", "DRAM RAS# to CAS# Delay"),
        ("Trp", "DRAM RAS# PRE Time"),
        ("Tras", "DRAM RAS# ACT Time"),
        ("Trfc", "DRAM REF Cycle Time"),
        ("Trc", "DRAM Row Cycle Time"),
    ];

    public override string Id => "uefi.amd-aptio4-timing-records";
    public override string Name => "Aptio IV DDR3 DRAM Timing Records (41-byte Numeric+String pairs)";
    public override string Description =>
        "ASUS Aptio IV (AM3+ / FM2+ / AM1 / X79) DDR3 DRAM timing table in VARSTORE_OCMR_TIMING_SETTINGS_NAME (93c483a1): " +
        "each record is 41 bytes - a hidden Numeric value byte at 41*n and the visible ASCII String at 41*n+1. " +
        "Unlocks both halves of every named timing record (DRAM CAS# Latency, RAS# to CAS#, RAS# PRE, RAS# ACT, READ to PRE, " +
        "RAS# to RAS#, WRITE to READ, CAS# Write Latency, Row Cycle Time, FOUR ACT WIN, REF Cycle Time, Refresh Rate/Interval, " +
        "Command Rate/COMMAND Mode, WRITE Recovery, tRRDR/D, tWWDR/D, tRWDR/D, tWRDR/D, tRWSR, tCCD, tCCDWR ...) and exports " +
        "setup_var_cv / RU.efi commands. Mode=UnlockOnly (default) is a pure unhide; Mode=Apply writes Tcl / Trcd / Trp / Tras / " +
        "Trfc / Trc into the hidden Numeric default (0..255) of the record whose NAME matches exactly. OneOf records (option " +
        "index, not ns) and ASCII String fields are never rewritten. Rejects AM4/AM5/Intel images (no 93c483a1 store) and any " +
        "image carrying DDR4-only names (tFAW / tRFC2 / tRFC4).";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;
    protected override string TargetLabel => "Aptio IV DRAM timing record";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the records and exports setup_var_cv / RU.efi commands; Apply also writes the supplied timing values into the hidden Numeric defaults."),
        new("Tcl", "DRAM CAS# Latency", "Leave",
            Description: "Value for the 'DRAM CAS# Latency' record's hidden Numeric byte (0..255). Leave = unlock only."),
        new("Trcd", "DRAM RAS# to CAS# Delay", "Leave",
            Description: "Value for the 'DRAM RAS# to CAS# Delay' record's hidden Numeric byte (0..255). Leave = unlock only."),
        new("Trp", "DRAM RAS# PRE Time", "Leave",
            Description: "Value for the 'DRAM RAS# PRE Time' record's hidden Numeric byte (0..255). Leave = unlock only."),
        new("Tras", "DRAM RAS# ACT Time", "Leave",
            Description: "Value for the 'DRAM RAS# ACT Time' record's hidden Numeric byte (0..255). Leave = unlock only."),
        new("Trfc", "DRAM REF Cycle Time", "Leave",
            Description: "Value for the 'DRAM REF Cycle Time' record (0..255). Only written where that record is a String+Numeric pair (X79); the AM3+/FM2+ OneOf record stores an option index and is never written."),
        new("Trc", "DRAM Row Cycle Time", "Leave",
            Description: "Value for the 'DRAM Row Cycle Time' record's hidden Numeric byte (0..255). Leave = unlock only."),
    ];

    protected override string? Reject(IFirmwareImage image, UefiSetupModel setup)
    {
        var timing = setup.AllQuestions.Where(Aptio4VarStores.InTimingStore).ToList();
        if (timing.Count == 0)
            return "No ASUS Aptio IV DRAM timing varstore (93C483A1-D3FA-4E92-B437-733B2A346E23) - AM4/AM5/Intel consumer images keep DRAM timings in OCMR / CpuSetup.";
        if (!timing.Any(q => q.Kind == SetupQuestionKind.String && NameIs(q, "DRAM CAS# Latency")))
            return "No 'DRAM CAS# Latency' String record in the 93c483a1 timing varstore - not an Aptio IV DDR3 timing table.";
        if (setup.AllQuestions.Any(q => Ddr4OnlyName.IsMatch((q.Name ?? "").Trim())))
            return "DDR4-only timing names (tFAW / tRFC2 / tRFC4) present - DDR4 image, not the Aptio IV DDR3 timing table.";
        return null;
    }

    protected override string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode)
    {
        var parts = new List<string> { $"Mode={mode}" };
        foreach (var (key, _) in ParamNames)
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, key, "Leave");
            if (!IsLeave(raw)) parts.Add($"{key}={raw}");
        }
        return string.Join(", ", parts);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Timings tighter than the SPD / IFR minimum can stop POST: the hidden Numeric byte is what the memory init reads, and the visible ASCII String must be kept consistent when the value is edited in BIOS Setup.";
        yield return "OneOf timing records (DRAM WRITE Recovery Time / REF Cycle Time / Refresh Rate / Command Rate on AM3+ and FM2+) hold an option index, not nanoseconds - they are unlocked but never written as a timing value.";
    }

    protected override List<OldAmd2Item> Resolve(UefiSetupModel setup, bool apply, IReadOnlyDictionary<string, string>? parameters)
    {
        var timing = setup.AllQuestions.Where(Aptio4VarStores.InTimingStore).ToList();

        // Named records, collapsed by (kind, byteOffset): AM3+ ships 'DRAM WRITE Recovery Time' twice at +0xCD.
        var named = new List<SetupQuestion>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var q in timing)
        {
            if (q.Kind is not (SetupQuestionKind.String or SetupQuestionKind.OneOf or SetupQuestionKind.Numeric)) continue;
            if (q.VarRef == null || q.VarRef.ByteOffset < 0) continue;
            if (!TimingName.IsMatch((q.Name ?? "").Trim())) continue;
            if (seen.Add($"{q.Kind}:{q.VarRef.ByteOffset}")) named.Add(q);
        }

        // Hidden value bytes: unnamed Numerics in the same store, keyed by byte offset.
        var valueBytes = new Dictionary<int, SetupQuestion>();
        foreach (var q in timing)
        {
            if (q.Kind != SetupQuestionKind.Numeric) continue;
            if (!string.IsNullOrWhiteSpace(q.Name)) continue;
            if (q.VarRef == null || q.VarRef.ByteOffset < 0) continue;
            valueBytes[q.VarRef.ByteOffset] = q;
        }

        var items = new List<OldAmd2Item>();
        var claimed = new HashSet<int>();

        foreach (var q in named)
        {
            string name = (q.Name ?? "").Trim();
            int off = q.VarRef!.ByteOffset;

            if (q.Kind == SetupQuestionKind.String)
            {
                SetupQuestion? twin = FindValueByte(valueBytes, claimed, off);
                long? want = Requested(parameters, name, out string? note);

                if (twin == null)
                {
                    items.Add(new OldAmd2Item(q, null, false, "ASCII String record with no paired Numeric value byte - unlock only"));
                    continue;
                }

                claimed.Add(twin.VarRef!.ByteOffset);
                items.Add(new OldAmd2Item(q, null, false,
                    $"ASCII String field of record {twin.VarRef.ByteOffset / RecordStride} (value byte at +0x{twin.VarRef.ByteOffset:X2})"));

                long value = want ?? CurrentValue(twin) ?? 0;
                items.Add(new OldAmd2Item(twin, value, want.HasValue, note));
                continue;
            }

            if (q.Kind == SetupQuestionKind.Numeric)
            {
                long? want = Requested(parameters, name, out string? note);
                long value = want ?? CurrentValue(q) ?? 0;
                items.Add(new OldAmd2Item(q, value, want.HasValue, note));
                continue;
            }

            // OneOf record: the byte is an option index (Auto=0 / 90ns / 110ns ...), never a nanosecond value.
            items.Add(new OldAmd2Item(q, null, false,
                "OneOf record - stores an option index, not nanoseconds; unlocked only"));
        }

        return items;
    }

    /// <summary>The requested value for a named record, or null when the parameter is absent/"Leave"/out of range.</summary>
    private static long? Requested(IReadOnlyDictionary<string, string>? parameters, string name, out string? note)
    {
        note = null;
        foreach (var (key, paramName) in ParamNames)
        {
            if (!paramName.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (!TryIntParam(parameters, key, out int req)) return null;
            if (req < 0 || req > 255)
            {
                note = $"{key}={req} is outside the 0..255 IFR range - not applied";
                return null;
            }
            return req;
        }
        return null;
    }

    /// <summary>
    /// The hidden Numeric of the same 41-byte record: same record index (offset / 41), below the String field,
    /// not claimed by an earlier record, nearest to the String.
    /// </summary>
    private static SetupQuestion? FindValueByte(Dictionary<int, SetupQuestion> valueBytes, HashSet<int> claimed, int stringOffset)
    {
        if (stringOffset <= 0) return null;
        int rec = stringOffset / RecordStride;
        SetupQuestion? best = null;
        int bestOff = -1;
        foreach (var kv in valueBytes)
        {
            int off = kv.Key;
            if (off >= stringOffset || claimed.Contains(off)) continue;
            if (off / RecordStride != rec) continue;
            if (off > bestOff) { bestOff = off; best = kv.Value; }
        }
        return best;
    }
}
