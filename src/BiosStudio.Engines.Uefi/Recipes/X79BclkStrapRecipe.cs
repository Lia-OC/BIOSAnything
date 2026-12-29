using System.Globalization;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// S7 <c>uefi.x79-bclk-strap</c> - X79 (Sandy Bridge-E / Ivy Bridge-E) reference clock and CPU strap
/// (research/older-platforms-amd-x79.md §4 S7).
/// <para>
/// Both controls live in the ASUS OC MR store (<c>VARSTORE_OCMR_SETTINGS_NAME</c> = C05FBA7D...): <c>BCLK Frequency</c>
/// at OCMR+0x04 is an ASCII <c>String</c> (never rewritten by the engine - unlocked only) and <c>CPU Strap</c> at
/// OCMR+0x2C is a <c>OneOf</c> Auto=0 / 100MHz=1 / 125MHz=2 / 166MHz=3 / 250MHz=4, both Suppressed. The qids move
/// per board (X79-DELUXE BCLK 0x0488 / Strap 0x0489, P9X79 BCLK 0x048B / Strap 0x048C) while the offsets do not, so
/// the recipe resolves by varstore + name and takes the offset from the model. The strap is written before the
/// BCLK value: strap x BCLK is the real clock.
/// </para>
/// </summary>
public sealed class X79BclkStrapRecipe : OldAmd2RecipeBase
{
    private static readonly string[] StrapLabels = ["Auto", "100MHz", "125MHz", "166MHz", "250MHz"];

    public override string Id => "uefi.x79-bclk-strap";
    public override string Name => "X79 BCLK Frequency + CPU Strap (100/125/166/250 MHz) Selector";
    public override string Description =>
        "X79 (LGA2011, ASUS Aptio IV) reference clock: unlocks 'BCLK Frequency' (String, VARSTORE_OCMR_SETTINGS_NAME+0x04, " +
        "qid 0x0488 on X79-DELUXE / 0x048B on P9X79) and 'CPU Strap' (OneOf, OCMR+0x2C, qid 0x0489 / 0x048C: Auto=0, 100MHz=1, " +
        "125MHz=2, 166MHz=3, 250MHz=4), both Suppressed on the stock ROM. Mode=UnlockOnly (default) only unhides them and " +
        "exports setup_var_cv / RU.efi commands; Mode=Apply with Strap=... selects the strap by option TEXT. 'BCLK Frequency' " +
        "is an ASCII String field, so it is unlocked only - the preview reports the ASCII value to type (Bclk=105) but the " +
        "engine never rewrites String defaults. Gate: 'CPU Strap' + 'IOU2 - PCIe Port' present (X79 signature).";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Danger;
    protected override string TargetLabel => "X79 BCLK strap";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides BCLK Frequency and CPU Strap and exports runtime commands; Apply also rewrites the CPU Strap Optimal & Failsafe default to the Strap option."),
        new("Strap", "CPU Strap", "Leave", ["Leave", .. StrapLabels],
            "CPU Strap option to select (Auto / 100MHz / 125MHz / 166MHz / 250MHz), resolved by option text. Leave = keep the ROM default."),
        new("Bclk", "BCLK Frequency (MHz, hint only)", "Leave",
            Description: "Target BCLK in MHz (100..250, e.g. 105). BCLK Frequency is an ASCII String field: the preview reports the ASCII value to type in BIOS Setup / RU.efi, the recipe never rewrites String defaults."),
    ];

    protected override string? Reject(IFirmwareImage image, UefiSetupModel setup) => X79Gates.RejectBclkStrap(setup);

    protected override string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode)
    {
        string strap = RecipeSetupHelpers.GetParam(parameters, "Strap", "Leave");
        string bclk = RecipeSetupHelpers.GetParam(parameters, "Bclk", "Leave");
        return IsLeave(bclk) ? $"Mode={mode}, Strap={strap}" : $"Mode={mode}, Strap={strap}, Bclk={bclk}";
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Danger: the 125 / 166 / 250 MHz straps re-derive the PCIe and PCI clocks and only work when the board clockgen supports them; a non-standard strap on an unsupported board is a no-POST.";
        yield return "Set the strap before the BCLK value - the effective clock is strap x BCLK. BCLK overclocking moves the SATA/NVMe/PCIe clocks too: stay near 100 MHz PCIe or the drives drop off.";
    }

    protected override List<OldAmd2Item> Resolve(UefiSetupModel setup, bool apply, IReadOnlyDictionary<string, string>? parameters)
    {
        var items = new List<OldAmd2Item>();
        var all = RecipePlatformGates.DistinctControls(setup.AllQuestions);

        // CPU Strap first: the strap multiplies the BCLK and must be selected before the BCLK value is set.
        var strap = all.FirstOrDefault(q => q.Kind == SetupQuestionKind.OneOf && NameIs(q, "CPU Strap"));
        if (strap != null)
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "Strap", "Leave");
            if (IsLeave(raw))
            {
                long? cur = CurrentValue(strap);
                items.Add(new OldAmd2Item(strap, cur, false, "strap x BCLK = real clock; default is Auto"));
            }
            else if (TryExactLabel(strap, raw, out long val))
            {
                items.Add(new OldAmd2Item(strap, val, true, $"option '{raw}' resolved by text"));
            }
            else
            {
                items.Add(new OldAmd2Item(strap, null, false,
                    $"Strap '{raw}' is not an option on this board (expected one of {string.Join(" / ", StrapLabels)}) - unlocked only"));
            }
        }

        var bclk = all.FirstOrDefault(q => q.Kind == SetupQuestionKind.String && NameIs(q, "BCLK Frequency"));
        if (bclk != null)
        {
            string store = bclk.VarRef?.VarStoreName ?? "?";
            int off = bclk.VarRef?.ByteOffset ?? 0;
            string raw = RecipeSetupHelpers.GetParam(parameters, "Bclk", "Leave");
            string note;
            if (IsLeave(raw))
            {
                note = $"String field at {store}+0x{off:X2}: ASCII text, unlocked only (String defaults are never rewritten)";
            }
            else if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int mhz) && mhz is >= 100 and <= 250)
            {
                note = $"String field at {store}+0x{off:X2}: write ASCII '{mhz}' in BIOS Setup / RU.efi - String defaults are not rewritten";
            }
            else
            {
                note = $"String field at {store}+0x{off:X2}: Bclk '{raw}' is not an integer 100..250 MHz - unlocked only";
            }
            items.Add(new OldAmd2Item(bclk, null, false, note, EmitCommand: false));
        }

        return items;
    }
}
