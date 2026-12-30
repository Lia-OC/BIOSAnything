using System.Globalization;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Legacy.AmiLegacy;

namespace BiosStudio.Engines.Legacy.Recipes;

/// <summary>
/// AMIBIOS8 Module 0x1B setup-record editor (`legacy.ami8-setup-record-edit`, UnlockOnly):
/// needs the GNAL string reader to be correct (real string address = `gnal + 0x18 + entry`), because every
/// 0x1B descriptor is validated against the Module 0x21 GNAL dictionary (prompt, help and option uids).
///
/// <para>Decoded record shapes (research/mined-legacy-unlocks.md §3.3):</para>
/// <list type="bullet">
/// <item>inline enum: <c>01 | prompt uid u16 | cmos token u16 | cfg u8 | 02 | help uid u16 | nopts u8 | option uids…</c></item>
/// <item>choice/numeric: <c>01 | prompt uid u16 | cmos token u16 | cfg u8 | 00 | aux uid u16 | extra u16</c></item>
/// </list>
/// <para>
/// The recipe only ever rewrites the single <c>cfg</c> byte of an existing record (never a record length, never a
/// string, never a bit outside the low-nibble access tier). <b>cfg bit 7 (0x80) is set on every decoded record</b>
/// (0x81/0x82/0x83 inline enums, 0xC0..0xC5 choice/numeric) — it marks the record as present in Setup and is NOT a
/// hide flag, so the recipe refuses to clear it. With no parameters it normalises every restricted record
/// (cfg low nibble 2 = Supervisor / 3 = OEM) to the User tier (low nibble 1, i.e. the plain 0x81/0xC1 form seen on
/// the majority of records); `--param Cfg=0xNN` writes an explicit cfg byte for the record named by `--param Item=`.
/// Clear CMOS after flashing so setup reloads the edited table.
/// </para>
/// </summary>
public sealed class Ami8SetupRecordEditRecipe : IParameterizedModRecipe
{
    public string Id => "legacy.ami8-setup-record-edit";
    public string Name => "AMIBIOS8 Module 0x1B Setup Record Editor (cfg / access tier)";
    public string Description =>
        "Decodes AMIBIOS8 Module 0x1B setup records against the Module 0x21 GNAL strings and edits one record's cfg " +
        "byte: normalises restricted Supervisor/OEM records to the User tier, or writes an explicit cfg value for a " +
        "named item. Length-preserving; never clears cfg bit 7 (the always-set 'present in Setup' flag).";
    public ModRecipeCategory Category => ModRecipeCategory.LegacyPatch;

    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } = new[]
    {
        FirmwareFamily.LegacyAmiBios8,
    };

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } = new[]
    {
        new ModRecipeParameter(
            "Item",
            "Setup item to edit (prompt substring, record id AMI8_xxxxx, or 0x<cmos token>)",
            "",
            null,
            "Blank = every restricted record (cfg low nibble 2/3). Required when Cfg is given."),
        new ModRecipeParameter(
            "Cfg",
            "Explicit cfg byte (hex, e.g. 0x81 / 0xC1; bit 7 must stay set; must keep the record shape)",
            "",
            null,
            "Blank = UnlockOnly: set the access tier of the selected record(s) to User (low nibble -> 1)."),
    };

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);

    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!TryGetModel(image, out var setup, out string? notApplicable))
        {
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = notApplicable!,
                RiskLevel = SecuritySeverity.Info,
            };
        }

        if (!TryBuildTargets(setup, parameters, out var targets, out byte? explicitCfg, out string? error))
        {
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = error!,
                RiskLevel = SecuritySeverity.Info,
            };
        }

        string mode = explicitCfg.HasValue
            ? $"write cfg 0x{explicitCfg.Value:X2}"
            : "set access tier User (cfg low nibble -> 1)";

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            Summary =
                $"AMIBIOS8 Module 0x1B: {setup.EnumRecordCount} inline-enum + {setup.NumericRecordCount} choice/numeric record(s) " +
                $"decoded against {setup.StringCount} GNAL strings; {targets.Count} record(s) selected -> {mode}.",
            RiskLevel = SecuritySeverity.Warning,
        };

        foreach (var (record, newCfg) in targets)
        {
            string what = record.RecordKind == Ami8SetupRecordKind.Enum
                ? $"enum, {record.OptionCount} option(s)"
                : "choice/numeric";
            preview.PlannedSteps.Add(
                $"0x1B+0x{record.RecordOffset:X5} '{record.Prompt}' (prompt uid 0x{record.PromptUid:X4}, CMOS token 0x{record.CmosToken:X4}, " +
                $"{what}): cfg 0x{record.Cfg:X2} -> 0x{newCfg:X2}");
        }

        preview.Warnings.Add(
            "cfg bit 7 (0x80) is set on every real AMIBIOS8 0x1B record (0x81/0x82/0x83 enum, 0xC0..0xC5 choice/numeric): " +
            "it marks 'present in Setup', it is NOT a hide flag, and this recipe never clears it.");
        preview.Warnings.Add(
            "The cfg low nibble (1/2/3) is modelled as the access tier (User/Supervisor/OEM); the encoding is not vendor-" +
            "documented, so re-check the Setup menus after flashing. Clear CMOS so setup reloads the edited table.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!TryGetModel(image, out var setup, out string? notApplicable))
            return new ModRecipeResult { Success = false, Error = notApplicable };

        if (!TryBuildTargets(setup, parameters, out var targets, out _, out string? error))
            return new ModRecipeResult { Success = false, Error = error };

        var plan = new FirmwarePatchPlan();
        var lines = new List<string>();
        int edited = 0;

        foreach (var (record, newCfg) in targets)
        {
            if (!setup.SetRecordCfg(record.QuestionId, newCfg, out string msg))
                continue;

            edited++;
            lines.Add(msg);
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.UpdateSetupDefaults,
                TargetNodeId = record.QuestionId,
                Description = msg,
            });
        }

        if (edited == 0)
            return new ModRecipeResult { Success = false, Error = "No AMIBIOS8 Module 0x1B setup record could be edited." };

        // QC F5: declare the Module 0x1B slot the cfg edit rewrites so the CLI post-write verifier sees the intended
        // range (declarative UpdateSetupDefaults operation — the rebuild ignores it).
        UnlockLegacyHiddenOptionsRecipe.AddLegacySetupRangeOps(plan, image, setup);

        return new ModRecipeResult
        {
            Success = true,
            Summary = $"Edited {edited} AMIBIOS8 Module 0x1B setup record(s): " + string.Join("; ", lines),
            Plan = plan,
        };
    }

    private static bool TryGetModel(IFirmwareImage image, out AmiLegacySetupModel setup, out string? why)
    {
        setup = null!;
        why = null;

        if (!(image.Family is FirmwareFamily.LegacyAmiBios8 or FirmwareFamily.LegacyAmiBios6))
        {
            why = $"Only applicable to Legacy AMIBIOS6/8 images (loaded image is {image.Family}).";
            return false;
        }
        if (image.Setup is not AmiLegacySetupModel model || model.SetupRecords.Count == 0)
        {
            why = "No AMIBIOS8 Module 0x1B setup records decoded (needs Module 0x1B + a Module 0x21 GNAL string table).";
            return false;
        }

        setup = model;
        return true;
    }

    private static bool TryBuildTargets(
        AmiLegacySetupModel setup,
        IReadOnlyDictionary<string, string>? parameters,
        out List<(Ami8SetupRecord Record, byte NewCfg)> targets,
        out byte? explicitCfg,
        out string? error)
    {
        targets = new List<(Ami8SetupRecord, byte)>();
        explicitCfg = null;
        error = null;

        string item = GetParameter(parameters, "Item");
        string cfgText = GetParameter(parameters, "Cfg");

        if (cfgText.Length > 0)
        {
            string hex = cfgText.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? cfgText[2..] : cfgText;
            if (!byte.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte cfgVal))
            {
                error = $"Cfg '{cfgText}' is not a hex byte (expected e.g. 0x81 or 0xC1).";
                return false;
            }
            if ((cfgVal & 0x80) == 0)
            {
                error = $"Cfg 0x{cfgVal:X2} clears cfg bit 7: on AMIBIOS8 Module 0x1B records bit 7 (0x80) is the always-set " +
                        "'present in Setup' flag (every real record is 0x81/0x82/0x83 or 0xC0..0xC5), not a hide bit. Refusing.";
                return false;
            }
            explicitCfg = cfgVal;
            if (item.Length == 0)
            {
                error = "With Cfg set, pass --param Item=<prompt substring | AMI8_xxxxx | 0x<cmos token>> to name the record.";
                return false;
            }
        }

        foreach (var record in setup.SetupRecords)
        {
            if (item.Length > 0 && !MatchesItem(record, item)) continue;

            byte newCfg;
            if (explicitCfg.HasValue)
            {
                if (!IsDocumentedShape(record))
                {
                    if (item.Length > 0)
                    {
                        error = $"Record '{record.Prompt}' (0x1B+0x{record.RecordOffset:X5}, cfg 0x{record.Cfg:X2}) does not have a documented " +
                                "AMIBIOS8 Module 0x1B record shape (inline enum 0x81/0x82/0x83 or choice/numeric 0xC0..0xC5); refusing to edit it.";
                        return false;
                    }
                    continue;
                }
                newCfg = explicitCfg.Value;
                // QC F8: validate the NEW cfg against the record's documented shape (not just the old one). Accepting e.g.
                // 0x8F on an inline enum or 0x81 on a choice/numeric record made the parser drop the item on reload.
                if (!AmiLegacySetupModel.IsCfgValidForRecord(record.RecordKind, newCfg))
                {
                    string kind = record.RecordKind == Ami8SetupRecordKind.Enum ? "inline-enum" : "choice/numeric";
                    error = $"Cfg 0x{newCfg:X2} does not match the AMIBIOS8 Module 0x1B {kind} record '{record.Prompt}' " +
                            $"(0x1B+0x{record.RecordOffset:X5}, cfg 0x{record.Cfg:X2}): " +
                            $"{AmiLegacySetupModel.DescribeCfgShapeRequirement(record.RecordKind)}. Refusing.";
                    return false;
                }
                if (newCfg == record.Cfg) continue;
            }
            else
            {
                // UnlockOnly: only the verified inline-enum descriptors (cfg 0x81/0x82/0x83) carry the access tier
                // (bit 7 = present, low nibble 1 = User / 2 = Supervisor / 3 = OEM). Choice/numeric records are left
                // alone. QC F4: the UnlockOnly path now applies the same documented-shape gate as the explicit-Cfg
                // path, so a record whose cfg has no bit 7 can never be rewritten.
                if (record.RecordKind != Ami8SetupRecordKind.Enum) continue;
                if (!IsDocumentedShape(record)) continue;
                if (AmiLegacySetupModel.AccessLevelFromCfg(record.Cfg) is not (SetupAccessLevel.Supervisor or SetupAccessLevel.Oem)) continue;
                newCfg = AmiLegacySetupModel.CfgForAccessLevel(record.Cfg, SetupAccessLevel.User);
                if (newCfg == record.Cfg) continue;
            }

            targets.Add((record, newCfg));
        }

        if (targets.Count == 0)
        {
            error = item.Length > 0
                ? $"No AMIBIOS8 Module 0x1B setup record matches '{item}'" +
                  (explicitCfg.HasValue ? $" with cfg 0x{explicitCfg.Value:X2}." : " at a restricted access tier.")
                : "No AMIBIOS8 Module 0x1B setup record sits at a restricted (Supervisor/OEM) access tier.";
            return false;
        }

        return true;
    }

    private static bool IsDocumentedShape(Ami8SetupRecord record) =>
        AmiLegacySetupModel.IsCfgValidForRecord(record.RecordKind, record.Cfg);

    private static bool MatchesItem(Ami8SetupRecord record, string item)
    {
        if (string.Equals(record.QuestionId, item, StringComparison.OrdinalIgnoreCase)) return true;
        if (item.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            ushort.TryParse(item[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort hex))
        {
            return record.CmosToken == hex || record.PromptUid == hex;
        }
        return record.Prompt.Contains(item, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetParameter(IReadOnlyDictionary<string, string>? parameters, string key)
    {
        if (parameters == null) return "";
        foreach (var kv in parameters)
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                return (kv.Value ?? "").Trim();
        return "";
    }
}
