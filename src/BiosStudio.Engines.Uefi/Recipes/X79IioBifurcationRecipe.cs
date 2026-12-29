using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// S9 <c>uefi.x79-iio-bifurcation</c> - X79 (Sandy Bridge-E / Ivy Bridge-E) IIO lane splitting and MMIOH window
/// (research/older-platforms-amd-x79.md §4 S9). This is the X79 analogue of the X299 <c>SocketIioConfig</c> IOU
/// knobs, but here the controls sit in the Aptio IV <c>Setup</c> varstore (ec87d643) directly.
/// <para>
/// Targets: <c>IOU1 - PCIe Port</c> (x4x4=0 / x8=1), <c>IOU2 - PCIe Port</c> and <c>IOU3 - PCIe Port</c>
/// (x4x4x4x4=0 / x4x4x8=1 / x8x4x4=2 / x8x8=3 / x16=4), <c>MMIOH Size</c> (1G ... 64G / 128G), plus the companions
/// <c>IOH Resource Selection Type</c> (Auto / Manual), <c>PCIEX16_n Link Speed</c> and the per-port
/// <c>PORT nA..nD Link Speed</c> selectors (GEN1/GEN2/GEN3, mostly Suppressed). Offsets move per board
/// (X79-DELUXE IOU2 = Setup+0x9A, P9X79 = Setup+0x99, qid 0x008D vs 0x008C), so everything is resolved by name.
/// </para>
/// </summary>
public sealed class X79IioBifurcationRecipe : OldAmd2RecipeBase
{
    private static readonly Regex IouName = new(@"^IOU([123])\s*-\s*PCIe\s+Port$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PcieX16SpeedName = new(@"^PCIEX16_\d+\s+Link\s+Speed$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PortSpeedName = new(@"^PORT\s+[123][ABCD]\s+Link\s+Speed$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] Iou1Options = ["Leave", "x4x4", "x8"];
    private static readonly string[] Iou23Options = ["Leave", "x4x4x4x4", "x4x4x8", "x8x4x4", "x8x8", "x16"];
    private static readonly string[] MmiohOptions = ["Leave", "1G", "2G", "4G", "8G", "16G", "32G", "64G", "128G"];

    public override string Id => "uefi.x79-iio-bifurcation";
    public override string Name => "X79 IIO PCIe Bifurcation (IOU1/2/3), MMIOH Size & Port Link Speed";
    public override string Description =>
        "X79 (LGA2011, ASUS Aptio IV Setup varstore ec87d643) IIO lane splitting: 'IOU1 - PCIe Port' (x4x4 / x8), " +
        "'IOU2 - PCIe Port' and 'IOU3 - PCIe Port' (x4x4x4x4 / x4x4x8 / x8x4x4 / x8x8 / x16), 'MMIOH Size' (1G ... 64G / 128G), " +
        "plus the companions 'IOH Resource Selection Type' (Auto / Manual), 'PCIEX16_n Link Speed' and the per-port " +
        "'PORT nA..nD Link Speed' selectors (GEN1/GEN2/GEN3, mostly Suppressed). Offsets move per board (IOU2 is Setup+0x9A " +
        "on X79-DELUXE, +0x99 on P9X79) so every control is resolved by name, never by qid. Mode=UnlockOnly (default) only " +
        "unhides them and exports setup_var_cv / RU.efi commands; Mode=Apply selects Iou1 / Iou2 / Iou3 / Mmioh by option text. " +
        "Gate: 'IOU1 - PCIe Port' + 'IOU2 - PCIe Port' present (X79 IIO signature).";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Danger;
    protected override string TargetLabel => "X79 IIO bifurcation";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the IIO controls and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults for the values supplied here."),
        new("Iou1", "IOU1 - PCIe Port", "Leave", Iou1Options,
            "Lane split for IOU1 (x4x4 = two x4 links, x8 = one x8 link). Leave = keep the ROM default."),
        new("Iou2", "IOU2 - PCIe Port", "Leave", Iou23Options,
            "Lane split for IOU2: x4x4x4x4 / x4x4x8 / x8x4x4 / x8x8 / x16. Leave = keep the ROM default (x16 on the stock ROM)."),
        new("Iou3", "IOU3 - PCIe Port", "Leave", Iou23Options,
            "Lane split for IOU3: x4x4x4x4 / x4x4x8 / x8x4x4 / x8x8 / x16. Leave = keep the ROM default (x16 on the stock ROM)."),
        new("Mmioh", "MMIOH Size", "Leave", MmiohOptions,
            "MMIOH window size: 1G ... 64G / 128G. Leave = keep the ROM default (64G)."),
    ];

    protected override string? Reject(IFirmwareImage image, UefiSetupModel setup) => X79Gates.RejectIioBifurcation(setup);

    protected override string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode)
    {
        var parts = new List<string> { $"Mode={mode}" };
        foreach (string key in new[] { "Iou1", "Iou2", "Iou3", "Mmioh" })
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, key, "Leave");
            if (!IsLeave(raw)) parts.Add($"{key}={raw}");
        }
        return string.Join(", ", parts);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Danger: a wrong IOU split on an occupied slot makes the GPU disappear (no POST video). x16 = one slot at 16 lanes, x8x8 = two slots at 8, x4x4x4x4 = four x4 links (needs a bifurcation riser on the slot).";
        yield return "The lane assignment is latched at PCIe root-port training: power the board fully off (AC off) after flashing so the new split takes effect on the next boot.";
        yield return "MMIOH Size above 64G needs 'Above 4G Decoding' enabled and a 64-bit OS; set 'IOH Resource Selection Type' = Manual to override the automatic MMIOH window.";
    }

    protected override List<OldAmd2Item> Resolve(UefiSetupModel setup, bool apply, IReadOnlyDictionary<string, string>? parameters)
    {
        var all = RecipePlatformGates.DistinctControls(setup.AllQuestions);
        var items = new List<OldAmd2Item>();

        foreach (var q in all)
        {
            if (q.Kind != SetupQuestionKind.OneOf) continue;
            string n = (q.Name ?? "").Trim();

            var iou = IouName.Match(n);
            if (iou.Success)
            {
                string key = $"Iou{iou.Groups[1].Value}";
                string raw = RecipeSetupHelpers.GetParam(parameters, key, "Leave");
                if (IsLeave(raw))
                {
                    items.Add(new OldAmd2Item(q, CurrentValue(q), false));
                }
                else if (TryExactLabel(q, raw, out long v))
                {
                    items.Add(new OldAmd2Item(q, v, true));
                }
                else
                {
                    items.Add(new OldAmd2Item(q, null, false,
                        $"{key}='{raw}' is not an option on this board ({string.Join(" / ", q.Options.Select(o => o.Text))})"));
                }
                continue;
            }

            if (n.Equals("MMIOH Size", StringComparison.OrdinalIgnoreCase))
            {
                string raw = RecipeSetupHelpers.GetParam(parameters, "Mmioh", "Leave");
                if (IsLeave(raw))
                {
                    items.Add(new OldAmd2Item(q, CurrentValue(q), false));
                }
                else if (TryExactLabel(q, raw, out long v))
                {
                    items.Add(new OldAmd2Item(q, v, true));
                }
                else
                {
                    items.Add(new OldAmd2Item(q, null, false,
                        $"Mmioh='{raw}' is not an option on this board ({string.Join(" / ", q.Options.Select(o => o.Text))})"));
                }
                continue;
            }

            if (n.Equals("IOH Resource Selection Type", StringComparison.OrdinalIgnoreCase))
            {
                items.Add(new OldAmd2Item(q, null, false, "Auto / Manual - unlock only (Manual is required to override MMIOH Size)"));
                continue;
            }

            if (PcieX16SpeedName.IsMatch(n) || PortSpeedName.IsMatch(n))
            {
                items.Add(new OldAmd2Item(q, null, false, "IIO port link-speed selector (GEN1 / GEN2 / GEN3) - unlock only"));
            }
        }

        return items;
    }
}
