using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// ACPI table OEM-ID patch recipe — wraps <c>tables acpi --patch-oem</c> with per-table 8-bit header
/// checksum repair. Rewrites the 6-byte OEM ID (<c>OemId</c>, ACPI offset 0x0A) and/or the 8-byte OEM
/// Table ID (<c>OemTableId</c>, offset 0x10) in place: shorter values are space-padded (0x20) exactly like
/// <see cref="AcpiTableParser.PatchOemIdsInCopy"/>, and the table checksum at offset 0x09 is recalculated
/// (a same-length OEM-ID change always invalidates it). Targets every ACPI table found in the raw ROM and
/// in decoded compressed/GUID_DEFINED sections (the CLI <c>--patch-oem</c> path only reaches raw tables);
/// tables inside compressed sections are rebuilt (recompressed) by the section rebuild path.
/// </summary>
public sealed class AcpiOemIdsRecipe : IParameterizedModRecipe
{
    private sealed class AcpiTableRef
    {
        public required int Index { get; init; }
        public required ScannableBuffer Buffer { get; init; }
        public required AcpiTableEntry Entry { get; init; }
    }

    private sealed class AcpiEdit
    {
        public required AcpiTableRef Ref { get; init; }
        public required byte[] OldHeader { get; init; }
        public required byte[] NewHeader { get; init; }
        public required string OldOemId { get; init; }
        public required string OldOemTableId { get; init; }
        public required string NewOemId { get; init; }
        public required string NewOemTableId { get; init; }
    }

    private sealed class AcpiAnalysis
    {
        public List<AcpiTableRef> Tables = new();
        public List<AcpiEdit> Edits = new();
        public List<string> Warnings = new();
        public string? Error;
        public string NewOemId = "";
        public string NewOemTableId = "";
        public bool RequestedAny;
        public bool SetOem;
        public bool SetTbl;
        public int SkippedCompressed;
        public int Selected;
    }

    public string Id => "uefi.acpi-oem-ids";
    public string Name => "ACPI Table OEM ID Patch (checksum repaired)";
    public string Description =>
        "Same-length ACPI OEM ID patch: rewrites the 6-byte OEMID (OemId, header +0x0A) and/or 8-byte OEM Table ID " +
        "(OemTableId, header +0x10) of ACPI tables in place (space-padded to 6/8 bytes) and repairs each table's 8-bit " +
        "header checksum. Wraps `tables acpi --patch-oem` as a recipe: pick tables with Signatures (comma list or ALL) or " +
        "0-based Tables indices from `tables acpi`, and IncludeCompressed to also patch tables inside compressed sections " +
        "(recompresses the owning module; same-length so pad files stay in place). '(unchanged)'/'(none)' leave a parameter unused.";
    public ModRecipeCategory Category => ModRecipeCategory.LicensingAcpi;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("OemId", "New ACPI OEM ID (6 chars)", NextModsHelpers.UnchangedValue, null,
            "New 6-character ACPI OEM ID (e.g. OEMID='ACME  ' or 'ACME'); shorter values are space-padded, longer than 6 chars is refused. '(unchanged)' = do not touch the OEM ID."),
        new("OemTableId", "New ACPI OEM Table ID (8 chars)", NextModsHelpers.UnchangedValue, null,
            "New 8-character ACPI OEM Table ID (header +0x10); shorter values are space-padded, longer than 8 chars is refused. '(unchanged)' = do not touch the OEM Table ID."),
        new("Signatures", "Table signatures", "ALL", null,
            "Comma-separated 4-character ACPI signatures to patch (e.g. 'SSDT,DSDT') or ALL for every table."),
        new("Tables", "Table indices", "All", null,
            "Comma-separated 0-based table indices exactly as listed by `tables <rom> acpi` (e.g. '0,2,5'), or All. Combined with Signatures when both are given."),
        new("IncludeCompressed", "Also patch compressed modules", "true", ["true", "false"],
            "true (default): also patch tables stored inside compressed/GUID_DEFINED sections (the owning section is recompressed). false: raw ROM tables only."),
    ];

    // ---------------------------------------------------------------- analysis

    private static List<AcpiTableRef> CollectTables(IFirmwareImage image)
    {
        var list = new List<AcpiTableRef>();
        int idx = 0;
        foreach (var buf in NextModsHelpers.CollectScannableBuffers(image))
        {
            foreach (var t in AcpiTableParser.ScanTables(buf.Buffer))
                list.Add(new AcpiTableRef { Index = idx++, Buffer = buf, Entry = t });
        }
        return list;
    }

    private static AcpiAnalysis Analyze(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        var a = new AcpiAnalysis();
        try
        {
            a.Tables = CollectTables(image);
            if (a.Tables.Count == 0) return a;

            string oemRaw = RecipeSetupHelpers.GetParam(parameters, "OemId", NextModsHelpers.NoneValue);
            string tblRaw = RecipeSetupHelpers.GetParam(parameters, "OemTableId", NextModsHelpers.NoneValue);
            bool setOem = !NextModsHelpers.IsUnset(oemRaw);
            bool setTbl = !NextModsHelpers.IsUnset(tblRaw);
            a.RequestedAny = setOem || setTbl;
            a.SetOem = setOem;
            a.SetTbl = setTbl;

            if (setOem)
            {
                if (oemRaw.Length < 1 || oemRaw.Length > 6 || !NextModsHelpers.IsAsciiPrintable(oemRaw))
                {
                    a.Error = $"OemId '{oemRaw}' is invalid: the ACPI OEMID field is 6 bytes, so supply 1..6 printable ASCII characters (shorter values are space-padded).";
                    return a;
                }
                a.NewOemId = oemRaw;
            }
            if (setTbl)
            {
                if (tblRaw.Length < 1 || tblRaw.Length > 8 || !NextModsHelpers.IsAsciiPrintable(tblRaw))
                {
                    a.Error = $"OemTableId '{tblRaw}' is invalid: the ACPI OEM Table ID field is 8 bytes, so supply 1..8 printable ASCII characters (shorter values are space-padded).";
                    return a;
                }
                a.NewOemTableId = tblRaw;
            }

            // Selectors
            string tablesSel = RecipeSetupHelpers.GetParam(parameters, "Tables", "All");
            HashSet<int>? wantedIndices = null;
            if (!NextModsHelpers.IsUnset(tablesSel) && !tablesSel.Equals("All", StringComparison.OrdinalIgnoreCase) && tablesSel != "*")
            {
                wantedIndices = new HashSet<int>();
                foreach (string part in tablesSel.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (part.Contains('-'))
                    {
                        string[] loHi = part.Split('-', StringSplitOptions.TrimEntries);
                        if (loHi.Length != 2 || !int.TryParse(loHi[0], out int lo) || !int.TryParse(loHi[1], out int hi) || lo < 0 || hi < lo)
                        {
                            a.Error = $"Tables selector '{tablesSel}' is invalid: use comma-separated 0-based indices or ranges (e.g. '0,2,5' or '37-39') or All.";
                            return a;
                        }
                        for (int k = lo; k <= hi; k++) wantedIndices.Add(k);
                    }
                    else if (int.TryParse(part, out int n) && n >= 0)
                    {
                        wantedIndices.Add(n);
                    }
                    else
                    {
                        a.Error = $"Tables selector '{tablesSel}' is invalid: use comma-separated 0-based indices (e.g. '0,2,5') or All.";
                        return a;
                    }
                }
            }

            string sigSel = RecipeSetupHelpers.GetParam(parameters, "Signatures", "ALL");
            HashSet<string>? wantedSigs = null;
            if (!sigSel.Equals("ALL", StringComparison.OrdinalIgnoreCase) && sigSel != "*")
            {
                wantedSigs = new HashSet<string>(StringComparer.Ordinal);
                foreach (string part in sigSel.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (part.Length is < 3 or > 4 || !NextModsHelpers.IsAsciiPrintable(part))
                    {
                        a.Error = $"Signatures selector '{sigSel}' is invalid: use comma-separated 4-character ACPI signatures (e.g. 'SSDT,DSDT') or ALL.";
                        return a;
                    }
                    wantedSigs.Add(part.PadRight(4));
                }
            }

            bool includeCompressed = RecipeSetupHelpers.GetBoolParam(parameters, "IncludeCompressed", true);

            var selected = new List<AcpiTableRef>();
            foreach (var t in a.Tables)
            {
                if (wantedIndices != null && !wantedIndices.Contains(t.Index)) continue;
                if (wantedSigs != null && !wantedSigs.Contains(t.Entry.Signature)) continue;
                if (!includeCompressed && !t.Buffer.IsRaw)
                {
                    a.SkippedCompressed++;
                    continue;
                }
                selected.Add(t);
            }
            a.Selected = selected.Count;

            if (selected.Count == 0)
            {
                if (a.SkippedCompressed > 0)
                    a.Error = $"all {a.SkippedCompressed} matching table(s) live inside compressed sections and IncludeCompressed=false — set IncludeCompressed=true or pick raw tables.";
                else
                    a.Error = $"no ACPI tables matched the selector (Signatures='{sigSel}', Tables='{tablesSel}'); available tables: {SigHistogram(a.Tables)} (indices 0..{a.Tables.Count - 1}).";
                return a;
            }

            if (!a.RequestedAny) return a;

            foreach (var t in selected)
            {
                byte[] orig = t.Buffer.Buffer.AsSpan(t.Entry.Offset, t.Entry.Length).ToArray();
                byte[] patched = AcpiTableParser.PatchOemIdsInCopy(orig, setOem ? a.NewOemId : null, setTbl ? a.NewOemTableId : null);
                bool changed = false;
                for (int i = 0; i < AcpiTableParser.SdtHeaderSize; i++)
                    if (orig[i] != patched[i]) { changed = true; break; }
                if (!changed) continue;

                a.Edits.Add(new AcpiEdit
                {
                    Ref = t,
                    OldHeader = orig[..AcpiTableParser.SdtHeaderSize],
                    NewHeader = patched[..AcpiTableParser.SdtHeaderSize],
                    OldOemId = t.Entry.OemId,
                    OldOemTableId = t.Entry.OemTableId,
                    NewOemId = setOem ? a.NewOemId : t.Entry.OemId,
                    NewOemTableId = setTbl ? a.NewOemTableId : t.Entry.OemTableId,
                });
            }
        }
        catch (Exception ex)
        {
            a.Error = ex.Message;
        }
        return a;
    }

    private static string SigHistogram(List<AcpiTableRef> tables) =>
        string.Join(", ", tables.GroupBy(t => t.Entry.Signature)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Key}×{g.Count()}"));

    private static string DescribeTarget(AcpiAnalysis a)
    {
        if (a.SetOem && a.SetTbl) return $"OEM ID='{a.NewOemId}' / OEM Table ID='{a.NewOemTableId}'";
        if (a.SetOem) return $"OEM ID='{a.NewOemId}', OEM Table ID unchanged";
        if (a.SetTbl) return $"OEM Table ID='{a.NewOemTableId}', OEM ID unchanged";
        return "no change";
    }

    // ---------------------------------------------------------------- preview / plan

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family))
            return new ModRecipePreview { IsApplicable = false, Summary = $"Not applicable to {image.Family} firmware." };

        var a = Analyze(image, parameters);
        if (a.Tables.Count == 0)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No ACPI tables found in this image (raw ROM or decoded compressed sections).",
            };

        int rawCount = a.Tables.Count(t => t.Buffer.IsRaw);
        int compCount = a.Tables.Count - rawCount;
        string found = $"Found {a.Tables.Count} ACPI table(s) ({rawCount} raw, {compCount} in compressed sections: {SigHistogram(a.Tables)})";

        if (a.Error != null)
            return new ModRecipePreview
            {
                IsApplicable = false,
                RiskLevel = SecuritySeverity.Warning,
                Summary = $"Refused: {found}: {a.Error}",
            };

        if (!a.RequestedAny)
        {
            var p0 = new ModRecipePreview
            {
                IsApplicable = true,
                RiskLevel = SecuritySeverity.Info,
                Summary = $"{found}; no OEM ID change requested — supply OemId (1..6 chars) and/or OemTableId (1..8 chars), " +
                          "optionally Signatures (e.g. SSDT,DSDT), Tables (0-based indices from `tables acpi`), IncludeCompressed.",
            };
            return p0;
        }

        if (a.Edits.Count == 0)
            return new ModRecipePreview
            {
                IsApplicable = false,
                RiskLevel = SecuritySeverity.Info,
                Summary = $"{found}; the selected table(s) already carry the requested OEM ID/Table ID — nothing to change.",
            };

        bool anyCompressed = a.Edits.Any(e => !e.Ref.Buffer.IsRaw);
        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = anyCompressed ? SecuritySeverity.Warning : SecuritySeverity.Info,
            Summary = $"{found}; {a.Edits.Count} table(s) will be patched (" + DescribeTarget(a) +
                      $"; space-padded to 6/8 bytes; 8-bit header checksum repaired per table" +
                      $"{(anyCompressed ? "; compressed owning sections rebuilt" : "")}).",
        };
        foreach (var e in a.Edits.Take(24))
        {
            preview.PlannedSteps.Add(
                $"[{e.Ref.Index,2}] {e.Ref.Entry.Signature} @0x{e.Ref.Entry.Offset:X} '{e.OldOemId}'/'{e.OldOemTableId}' -> " +
                $"'{e.NewOemId}'/'{e.NewOemTableId}' (csum repaired) ({e.Ref.Buffer.Source})");
        }
        if (a.Edits.Count > 24) preview.PlannedSteps.Add($"… and {a.Edits.Count - 24} more table(s).");
        if (a.SkippedCompressed > 0)
            preview.Warnings.Add($"{a.SkippedCompressed} table(s) inside compressed sections were skipped (IncludeCompressed=false).");
        if (anyCompressed)
            preview.Warnings.Add("Tables inside compressed/GUID_DEFINED sections are patched by rebuilding (recompressing) the owning section — " +
                                 "the edit is same-length so pad files stay in place when the LZMA stream fits the existing payload (verify reports FV pad-file invariance).");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family))
            return new ModRecipeResult { Success = false, Error = $"Not applicable to {image.Family} firmware." };

        var a = Analyze(image, parameters);
        if (a.Tables.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No ACPI tables found in this image." };
        if (a.Error != null)
            return new ModRecipeResult { Success = false, Error = a.Error };
        if (!a.RequestedAny)
            return new ModRecipeResult
            {
                Success = false,
                Error = "No ACPI OEM ID change requested — supply OemId (6 chars) and/or OemTableId (8 chars).",
            };
        if (a.Edits.Count == 0)
            return new ModRecipeResult { Success = false, Error = "Selected ACPI table(s) already carry the requested OEM ID/Table ID (nothing to change)." };

        var plan = new FirmwarePatchPlan();
        int seq = 0;
        int ops = 0;
        foreach (var e in a.Edits)
        {
            // Emit one op per contiguous differing header run (checksum @0x09, OEMID @0x0A..0x0F, OEM Table ID @0x10..0x17).
            int i = 0;
            const int hdr = AcpiTableParser.SdtHeaderSize;
            while (i < hdr)
            {
                if (e.OldHeader[i] == e.NewHeader[i]) { i++; continue; }
                int start = i;
                while (i < hdr && e.OldHeader[i] != e.NewHeader[i]) i++;
                byte[] prev = e.OldHeader[start..i];
                byte[] next = e.NewHeader[start..i];
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.OverwriteBytes,
                    TargetSectionOffset = e.Ref.Buffer.SectionOffset,
                    Offset = e.Ref.Buffer.PatchOffsetFor(e.Ref.Entry.Offset + start),
                    PreviousBytes = prev,
                    NewBytes = next,
                    Description = $"ACPI {e.Ref.Entry.Signature} [{e.Ref.Index}] header +0x{start:X2} -> OEM '{e.NewOemId}'/'{e.NewOemTableId}' ({e.Ref.Buffer.Source})",
                    Sequence = ++seq,
                });
                ops++;
            }
        }

        var result = new ModRecipeResult
        {
            Success = true,
            Summary = $"Scheduled OEM-ID patch for {a.Edits.Count} ACPI table(s) in {ops} header range(s) (checksums repaired per table).",
            Plan = plan,
        };
        result.Warnings.AddRange(a.Warnings);
        return result;
    }
}
