using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Length-preserving DMI/SMBIOS string edits inside the AMI DMI blob (FFS GUID DAF4BF89-CE71-4917-B522-C89D32FBC59F).
/// <para>
/// On AMI Aptio IV/V the DMI strings live in a proprietary AMI pool wrapped in a GUID_DEFINED [AMI-LZMA]
/// section — <c>tables dmi</c> returns 0 structures because there is no anchored _SM3_/_SM_ entry point.
/// The recipe locates the blob, parses the SMBIOS structure stream inside it (stream start is probed, the
/// Z170 blob carries a 0x14-byte AMI header) and rewrites only string bytes in place: the replacement is
/// padded with ASCII spaces (0x20) to the existing string length and the NUL terminator is preserved.
/// Values longer than the existing field are refused — a length change alters the LZMA stream size and
/// shifts the following FFS files (measured: +4 B growth fails FV Pad-File Invariance).
/// </para>
/// </summary>
public sealed class DmiStringEditRecipe : IParameterizedModRecipe
{
    private sealed record NamedField(string Key, byte Type, string FieldName, string Label, string Description);

    private static readonly NamedField[] NamedFields =
    [
        new("BiosVendor", 0, "Vendor", "BIOS vendor",
            "Type 0 BIOS Vendor (e.g. 'American Megatrends Inc.'). '(unchanged)' = leave as is."),
        new("BiosVersion", 0, "BiosVersion", "BIOS version",
            "Type 0 BIOS Version string (e.g. '3802'). '(unchanged)' = leave as is."),
        new("BiosReleaseDate", 0, "ReleaseDate", "BIOS release date",
            "Type 0 BIOS Release Date (e.g. '03/15/2018', 10 chars max). '(unchanged)' = leave as is."),
        new("Manufacturer", 1, "Manufacturer", "System manufacturer",
            "Type 1 System Manufacturer (e.g. 'System manufacturer' -> 'ACME Corp'). '(unchanged)' = leave as is."),
        new("ProductName", 1, "ProductName", "System product name",
            "Type 1 System Product Name. '(unchanged)' = leave as is."),
        new("SystemVersion", 1, "Version", "System version",
            "Type 1 System Version. '(unchanged)' = leave as is."),
        new("SerialNumber", 1, "SerialNumber", "System serial number",
            "Type 1 System Serial Number. '(unchanged)' = leave as is."),
        new("BoardManufacturer", 2, "Manufacturer", "Baseboard manufacturer",
            "Type 2 Baseboard Manufacturer. '(unchanged)' = leave as is."),
        new("BoardProduct", 2, "Product", "Baseboard product",
            "Type 2 Baseboard Product. '(unchanged)' = leave as is."),
        new("BoardSerial", 2, "SerialNumber", "Baseboard serial number",
            "Type 2 Baseboard Serial Number. '(unchanged)' = leave as is."),
        new("Find", 255, "", "Find text",
            "Generic: exact text of any SMBIOS string to find (use together with Replace). '(none)' = unused."),
        new("Replace", 255, "", "Replace text",
            "Generic: replacement for Find (same length or shorter — shorter values are space-padded). '(none)' = unused."),
    ];

    public string Id => "uefi.dmi-string-edit";
    public string Name => "DMI / SMBIOS String Edit (length-preserving)";
    public string Description =>
        "Rewrites DMI/SMBIOS strings inside the AMI DMI blob (FFS DAF4BF89-CE71-4917-B522-C89D32FBC59F, a GUID_DEFINED " +
        "[AMI-LZMA] section on Aptio IV/V) with strict length-preserving semantics: the new value is space-padded (0x20) " +
        "to the existing string length and keeps its NUL terminator; longer values are refused (growth changes the LZMA " +
        "stream size and shifts following FFS files — FV pad-file invariance fails). Named fields (Manufacturer, " +
        "ProductName, BiosVersion, SerialNumber, BoardProduct, ...) or a generic Find/Replace pair; '(unchanged)'/'(none)' " +
        "leave a parameter unused.";
    public ModRecipeCategory Category => ModRecipeCategory.Custom;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
        NamedFields.Select(f => new ModRecipeParameter(
            f.Key,
            f.Label,
            f.Key is "Find" or "Replace" ? NextModsHelpers.NoneValue : NextModsHelpers.UnchangedValue,
            null,
            f.Description)).ToList();

    // ---------------------------------------------------------------- analysis model

    private sealed class DmiEdit
    {
        public required SmbiosStringEntry Entry { get; init; }
        public required string FieldLabel { get; init; }
        public required string OldValue { get; init; }
        public required string NewValue { get; init; }
        public required byte[] OldBytes { get; init; }
        public required byte[] NewBytes { get; init; }
    }

    private sealed class DmiAnalysis
    {
        public ImageBlobLocation? Location;
        public List<SmbiosStructure> Structures = new();
        public int StreamStart;
        public List<DmiEdit> Edits = new();
        public string? Error;
        public bool RequestedAny;
    }

    private static DmiAnalysis Analyze(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        var a = new DmiAnalysis();
        try
        {
            a.Location = NextModsHelpers.FindAmiDmiBlob(image);
            if (a.Location == null) return a;

            a.Structures = NextModsHelpers.ParseDmiStructures(a.Location.Blob, out a.StreamStart);
            if (a.Structures.Count == 0)
            {
                a.Error = $"DMI blob found in {a.Location.Description} but no SMBIOS structure stream could be parsed inside it.";
                return a;
            }

            foreach (var nf in NamedFields)
            {
                if (nf.Type == 255) continue;
                string val = RecipeSetupHelpers.GetParam(parameters, nf.Key, NextModsHelpers.UnchangedValue);
                if (NextModsHelpers.IsUnset(val)) continue;
                a.RequestedAny = true;
                AddNamedEdit(a, nf, val);
                if (a.Error != null) return a;
            }

            string find = RecipeSetupHelpers.GetParam(parameters, "Find", NextModsHelpers.NoneValue);
            string repl = RecipeSetupHelpers.GetParam(parameters, "Replace", NextModsHelpers.NoneValue);
            bool hasFind = !NextModsHelpers.IsUnset(find);
            bool hasRepl = !NextModsHelpers.IsUnset(repl);
            if (hasFind || hasRepl)
            {
                a.RequestedAny = true;
                if (!hasFind || !hasRepl)
                {
                    a.Error = "Find and Replace must be supplied together (generic string edit).";
                    return a;
                }
                AddFindReplaceEdits(a, find, repl);
            }
        }
        catch (Exception ex)
        {
            a.Error = ex.Message;
        }
        return a;
    }

    private static void AddNamedEdit(DmiAnalysis a, NamedField nf, string value)
    {
        var entries = a.Structures
            .Where(s => s.Type == nf.Type)
            .SelectMany(s => s.Strings)
            .Where(e => e.FieldName.Equals(nf.FieldName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (entries.Count == 0)
        {
            a.Error = $"field Type {nf.Type} {nf.FieldName} ({nf.Label}) is not present in the DMI blob " +
                      $"(fields present: {DescribeFieldNames(a.Structures)}).";
            return;
        }

        foreach (var e in entries)
        {
            if (!TryAddEdit(a, e, $"{nf.Label} (Type {nf.Type} {nf.FieldName})", value)) return;
        }
    }

    private static void AddFindReplaceEdits(DmiAnalysis a, string find, string repl)
    {
        var matches = new List<SmbiosStringEntry>();
        foreach (var s in a.Structures)
        {
            foreach (var e in s.Strings)
            {
                if (e.Value.Equals(find, StringComparison.Ordinal)
                    || e.Value.TrimEnd().Equals(find, StringComparison.Ordinal))
                    matches.Add(e);
            }
        }

        if (matches.Count == 0)
        {
            var sample = a.Structures.SelectMany(s => s.Strings)
                .Select(e => e.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct()
                .Take(8)
                .Select(v => $"'{v}'");
            a.Error = $"Find text '{find}' was not found in any DMI/SMBIOS string (sample: {string.Join(", ", sample)}).";
            return;
        }

        foreach (var e in matches)
        {
            string label = $"String Type {e.StructureType} {e.FieldName}";
            if (!TryAddEdit(a, e, label, repl)) return;
        }
    }

    private static bool TryAddEdit(DmiAnalysis a, SmbiosStringEntry entry, string fieldLabel, string value)
    {
        if (!NextModsHelpers.IsAsciiPrintable(value))
        {
            a.Error = $"value '{value}' for {fieldLabel} contains non-printable/non-ASCII characters (DMI strings are 7-bit ASCII).";
            return false;
        }

        int newLen = value.Length;
        if (newLen > entry.ByteLength)
        {
            a.Error = $"value '{value}' is {newLen} B but {fieldLabel} holds only {entry.ByteLength} B in place " +
                      $"(over by +{newLen - entry.ByteLength} B) — growth is refused: the DMI blob is an AMI-LZMA section and any " +
                      $"length change recompresses it and shifts the following FFS files (FV pad-file invariance fails). " +
                      $"Use a value of at most {entry.ByteLength} characters.";
            return false;
        }

        byte[] padded = new byte[entry.ByteLength];
        Array.Fill(padded, (byte)' ');
        Encoding.ASCII.GetBytes(value, padded);

        byte[] old = a.Location!.Blob.AsSpan(entry.Offset, entry.ByteLength).ToArray();
        if (old.AsSpan().SequenceEqual(padded)) return true; // identical value — no-op

        a.Edits.RemoveAll(e => e.Entry.Offset == entry.Offset);
        a.Edits.Add(new DmiEdit
        {
            Entry = entry,
            FieldLabel = fieldLabel,
            OldValue = entry.Value,
            NewValue = value,
            OldBytes = old,
            NewBytes = padded,
        });
        return true;
    }

    private static string DescribeFieldNames(List<SmbiosStructure> structures)
    {
        var names = new List<string>();
        foreach (byte t in new byte[] { 0, 1, 2 })
        {
            var f = structures.Where(s => s.Type == t).SelectMany(s => s.Strings)
                .Select(e => $"Type{t}.{e.FieldName}").Distinct().Take(8);
            names.AddRange(f);
        }
        return string.Join(", ", names);
    }

    private static List<string> DescribeFieldValues(List<SmbiosStructure> structures)
    {
        var lines = new List<string>();
        foreach (byte t in new byte[] { 0, 1, 2 })
        {
            var entries = structures.Where(s => s.Type == t).SelectMany(s => s.Strings).ToList();
            if (entries.Count == 0) continue;
            lines.Add($"Type {t} fields: " + string.Join(" | ", entries.Select(e => $"{e.FieldName}='{e.Value}' ({e.ByteLength} B)")));
        }
        return lines;
    }

    // ---------------------------------------------------------------- preview / plan

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family))
            return new ModRecipePreview { IsApplicable = false, Summary = $"Not applicable to {image.Family} firmware." };

        var a = Analyze(image, parameters);
        if (a.Location == null)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No AMI DMI/SMBIOS blob (FFS DAF4BF89-CE71-4917-B522-C89D32FBC59F) found in this image.",
            };

        string found = $"Found DMI blob {a.Location.Blob.Length:N0} B ({a.Structures.Count} SMBIOS structure(s), stream @0x{a.StreamStart:X}) " +
                       $"in {a.Location.Description}";
        if (a.Error != null)
            return new ModRecipePreview
            {
                IsApplicable = false,
                RiskLevel = SecuritySeverity.Warning,
                Summary = $"Refused: {found}: {a.Error}",
            };

        if (!a.RequestedAny)
        {
            var preview = new ModRecipePreview
            {
                IsApplicable = true,
                RiskLevel = SecuritySeverity.Warning,
                Summary = $"{found}; no string edits requested — supply one or more of BiosVendor, BiosVersion, BiosReleaseDate, " +
                          "Manufacturer, ProductName, SystemVersion, SerialNumber, BoardManufacturer, BoardProduct, BoardSerial, " +
                          "or Find/Replace (values must be same-length or shorter; shorter values are space-padded in place).",
            };
            foreach (string line in DescribeFieldValues(a.Structures)) preview.PlannedSteps.Add(line);
            preview.Warnings.Add("Length-preserving only: shortened values are space-padded (0x20) and NUL-terminated; longer values are refused (growth shifts FFS files and fails FV pad-file invariance).");
            return preview;
        }

        if (a.Edits.Count == 0)
            return new ModRecipePreview
            {
                IsApplicable = false,
                RiskLevel = SecuritySeverity.Warning,
                Summary = $"{found}; the requested value(s) already match the current DMI strings — nothing to change.",
            };

        var p = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"{found}; {a.Edits.Count} length-preserving string edit(s) planned: " +
                      string.Join("; ", a.Edits.Select(e => $"{e.FieldLabel} '{e.OldValue}' -> '{e.NewValue}'")),
        };
        foreach (var e in a.Edits)
        {
            int pad = e.Entry.ByteLength - e.NewValue.Length;
            p.PlannedSteps.Add($"Type {e.Entry.StructureType} {e.FieldLabel}: '{e.OldValue}' -> '{e.NewValue}' " +
                               $"({e.Entry.ByteLength} B in place, {pad} B space pad, NUL kept) @ blob+0x{e.Entry.Offset:X}.");
        }
        if (a.Location.IsCompressed)
            p.Warnings.Add("DMI blob is inside a compressed section — the owning section is rebuilt (recompressed) after the in-place edit; " +
                           "the length-preserving edit keeps the LZMA stream in place (verify reports FV pad-file invariance PASS).");
        else
            p.Warnings.Add("DMI blob is raw ROM data — patched in place with no recompression.");
        return p;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family))
            return new ModRecipeResult { Success = false, Error = $"Not applicable to {image.Family} firmware." };

        var a = Analyze(image, parameters);
        if (a.Location == null)
            return new ModRecipeResult { Success = false, Error = "No AMI DMI/SMBIOS blob (FFS DAF4BF89-CE71-4917-B522-C89D32FBC59F) found in this image." };
        if (a.Error != null)
            return new ModRecipeResult { Success = false, Error = a.Error };
        if (!a.RequestedAny)
            return new ModRecipeResult
            {
                Success = false,
                Error = "No DMI string edits requested — supply Manufacturer=..., ProductName=..., BiosVersion=..., SerialNumber=... or Find/Replace.",
            };
        if (a.Edits.Count == 0)
            return new ModRecipeResult { Success = false, Error = "Requested DMI string value(s) already match the current strings (nothing to change)." };

        var plan = new FirmwarePatchPlan();
        int seq = 0;
        foreach (var e in a.Edits)
        {
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                TargetSectionOffset = a.Location.SectionOffset,
                Offset = a.Location.PatchOffsetFor(e.Entry.Offset),
                PreviousBytes = e.OldBytes,
                NewBytes = e.NewBytes,
                Description = $"DMI string {e.FieldLabel}: '{e.OldValue}' -> '{e.NewValue}'",
                Sequence = ++seq,
            });
        }

        return new ModRecipeResult
        {
            Success = true,
            Summary = $"Scheduled {a.Edits.Count} length-preserving DMI string edit(s) in {a.Location.Description}.",
            Plan = plan,
        };
    }
}
