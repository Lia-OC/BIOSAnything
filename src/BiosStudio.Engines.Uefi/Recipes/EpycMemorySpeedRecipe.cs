using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// EPYC memory target speed — force DDR4-2933/3200 (SP3) or DDR5-4400/4800 (SP5) instead of Auto
/// (research/recipe-specs-epyc-server.md §A6). Covers all six EPYC ROMs checked: H12SSL / H13SSL / H13DSH /
/// ROMED8 / TURIN2D24G / GENOAD8X (+MZ32). `Memory Clock` is two different unit schemes under one name:
/// data-rate labels (H12SSL "3200 MHz" = 48) and MCLK labels (ROMED8/TURIN/GENOAD8X "1600MHz" = 2 = DDR-3200),
/// while SP5 `Memory Target Speed` labels DDR3600..DDR4800 directly. The preview prints the interpretation and
/// never rounds to a neighbouring option.
/// </summary>
public sealed class EpycMemorySpeedRecipe : IParameterizedModRecipe
{
    private static readonly Regex TargetPattern = new(@"^Memory (Clock|Target Speed)$", RegexOptions.Compiled);
    private static readonly Regex DdrLabelRegex = new(@"^ddr(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Labels are "1600MHz" (ROMED8/TURIN/GENOAD8X) and "3200 MHz" (H12SSL) — allow optional whitespace.
    private static readonly Regex MhzLabelRegex = new(@"^(\d+)\s*mhz$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Id => "uefi.epyc-memory-speed";
    public string Name => "EPYC memory target speed — force DDR4-2933/3200 (SP3) or DDR5-4400/4800 (SP5) instead of Auto";
    public string Description =>
        "Sets 'Memory Clock' (H12SSL Setup+0xFB5, ROMED8/TURIN/GENOAD8X Setup) or 'Memory Target Speed' (H13SSL/H13DSH AmdSetup, 16-bit) to the requested DDR data rate instead of Auto, interpreting the data-rate, DDR<N> and MCLK (data rate / 2) label schemes, with POR/ceiling warnings and setup_var_cv runtime commands.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Speed", "DDR data rate (MT/s)", "Auto",
            ["Auto", "2133", "2400", "2667", "2933", "3200", "3600", "4000", "4400", "4800"],
            "Target DDR data rate. Labels equal to the rate (H12SSL '3200 MHz'), labels equal to half the rate (MCLK boards '1600MHz' = DDR-3200) and SP5 'DDR4800' labels are all resolved; a rate the ROM does not offer is skipped, never rounded."),
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly", "Apply"],
            "UnlockOnly leaves the ROM default untouched and exports the runtime setup_var_cv command; Apply also writes the Optimal/Failsafe default (set-default build PASS on the EPYC default store)."),
    ];

    /// <summary>
    /// AMD EPYC server platform proof (QC2-009): a real Embedded Firmware Structure header (or a $BHD/$BL2 BIOS
    /// directory), not just a bare $PSP directory. Pre-Zen FM2+/AM3+ boards such as the ASUS A88X-PRO 2603 expose
    /// a legacy $PSP directory (so <see cref="RecipeSetupHelpers.IsAmdPlatform"/> is true) with
    /// <c>EfsOffset == -1</c> and no BIOS directory; they are DDR3 consumer boards, never EPYC.
    /// </summary>
    private static bool HasServerEfs(IFirmwareImage image) =>
        AmdEfsParser.TryParse(image.RawBytes, out var efs)
        && efs != null
        && (efs.EfsOffset >= 0 || efs.Directories.Any(d => d.IsBiosDirectory));

    private static bool IsApplicablePlatform(IFirmwareImage image, UefiSetupModel setup) =>
        ServerGates.IsAmdServerPlatform(image, setup)
        && HasServerEfs(image)
        && setup.AllQuestions.Any(q => ServerGates.IsEditable(q) && TargetPattern.IsMatch(q.Name.Trim()));

    private static List<ServerGates.ControlGroup> FindGroups(UefiSetupModel setup)
    {
        var all = setup.AllQuestions.Where(q => ServerGates.IsEditable(q) && TargetPattern.IsMatch(q.Name.Trim())).ToList();
        // TURIN / GENOAD8X expose both the vendor Setup 'Memory Clock' (MCLK) and a suppressed CBS 'Memory Target
        // Speed' (DDR rate) copy. The vendor Setup control is the one the report verified (Setup+0x102 / +0x10D).
        if (all.Any(q => q.Name.Trim().Equals("Memory Clock", StringComparison.Ordinal)))
            all = all.Where(q => q.Name.Trim().Equals("Memory Clock", StringComparison.Ordinal)).ToList();
        return ServerGates.GroupControls(all);
    }

    /// <summary>
    /// Resolution order (report §A6): 1) DDR&lt;N&gt; label → N (SP5); 2) label "&lt;N&gt; MHz"/"&lt;N&gt;MHz" == Speed;
    /// 3) label == Speed/2 (MCLK boards); 4) Auto. Returns false (never rounds) when the requested rate is absent.
    /// </summary>
    internal static bool TryResolveSpeed(SetupQuestion q, string speedParam, out long value, out string interpretation, out string reason)
    {
        value = 0;
        interpretation = "";
        reason = "";
        string wanted = (speedParam ?? "Auto").Trim();

        if (wanted.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            var auto = q.Options.FirstOrDefault(o => !ServerGates.IsJunkLabel(o.Text)
                && ServerGates.NormalizeLabel(o.Text) == "auto");
            if (auto != null)
            {
                value = auto.Value;
                interpretation = "Auto";
                return true;
            }
            reason = "no Auto option";
            return false;
        }

        if (!int.TryParse(wanted, out int rate) || rate <= 0)
        {
            reason = $"'{speedParam}' is not a DDR data rate";
            return false;
        }

        // 1) DDR<N> label (SP5 Memory Target Speed)
        foreach (var o in q.Options)
        {
            if (ServerGates.IsJunkLabel(o.Text)) continue;
            var m = DdrLabelRegex.Match(ServerGates.NormalizeLabel(o.Text));
            if (m.Success && int.TryParse(m.Groups[1].Value, out int n) && n == rate)
            {
                value = o.Value;
                interpretation = ServerGates.NormalizeLabel(o.Text) == $"ddr{rate}" ? o.Text.Trim() : $"{o.Text.Trim()} (DDR{rate})";
                return true;
            }
        }

        // 2) rate label == Speed (H12SSL "3200 MHz" = 48)
        foreach (var o in q.Options)
        {
            if (ServerGates.IsJunkLabel(o.Text)) continue;
            var m = MhzLabelRegex.Match(ServerGates.NormalizeLabel(o.Text));
            if (m.Success && int.TryParse(m.Groups[1].Value, out int n) && n == rate)
            {
                value = o.Value;
                interpretation = $"{o.Text.Trim()} = DDR{rate}";
                return true;
            }
        }

        // 3) MCLK boards: label != Speed/2 (ROMED8/TURIN/GENOAD8X "1600MHz" = 2 = DDR-3200)
        foreach (var o in q.Options)
        {
            if (ServerGates.IsJunkLabel(o.Text)) continue;
            var m = MhzLabelRegex.Match(ServerGates.NormalizeLabel(o.Text));
            if (m.Success && int.TryParse(m.Groups[1].Value, out int n) && n * 2 == rate)
            {
                value = o.Value;
                interpretation = $"{o.Text.Trim()} = DDR{rate} (MCLK = data rate/2)";
                return true;
            }
        }

        string offered = string.Join(", ", q.Options.Where(o => !ServerGates.IsJunkLabel(o.Text)).Select(o => o.Text.Trim()));
        reason = $"DDR-{rate} is not offered by '{q.Name}' (options: {offered})";
        return false;
    }

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsApplicablePlatform(image, setup))
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "Not an AMD EPYC server image with a 'Memory Clock'/'Memory Target Speed' control — requires an AMD server identity (SEV-SNP / xGMI / PSP firmware markers in an AMD CBS store + real EFS/BIOS directory); Intel, AM4 consumer, AM5 and HEDT/workstation boards are not targeted.",
            };

        var groups = FindGroups(setup);
        if (groups.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No EPYC Memory Clock / Memory Target Speed option found in Setup IFR." };

        string speed = RecipeSetupHelpers.GetParam(parameters, "Speed", "Auto");
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = mode.Equals("Apply", StringComparison.OrdinalIgnoreCase);
        int hidden = groups.Count(ServerGates.GroupHidden);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Info,
            Summary = $"Found {groups.Count} AMD memory-speed option(s) ({hidden} hidden/locked): {string.Join(", ", groups.Select(g => g.Representative.Name.Trim()).Distinct())} (Speed={speed}, Mode={mode}).",
        };

        int resolved = 0;
        foreach (var g in groups)
        {
            var q = g.Representative;
            if (TryResolveSpeed(q, speed, out long target, out string interp, out string reason))
            {
                resolved++;
                preview.PlannedSteps.Add($"{q.Name} → {target} ({interp})" + (apply
                    ? " — set as Optimal & Failsafe default."
                    : " — runtime value; ROM default left unchanged (Mode=UnlockOnly)."));
                ServerGates.AppendRuntimeCommand(setup, q, target, preview.RuntimeCommands);
            }
            else
            {
                preview.PlannedSteps.Add($"{q.Name}: requested {speed} skipped — {reason}.");
                preview.Warnings.Add($"{q.Name}: {reason}; skipped — never rounded to a neighbour.");
            }
        }

        if (resolved == 0)
            preview.Warnings.Add($"No writable target: the requested speed '{speed}' is not offered on this ROM.");

        if (!speed.Equals("Auto", StringComparison.OrdinalIgnoreCase) && int.TryParse(speed, out int requested))
        {
            bool sp5Boost = groups.Any(g => g.Representative.Name.Trim().Equals("Memory Target Speed", StringComparison.OrdinalIgnoreCase));
            int ceiling = sp5Boost ? 4800 : 3200;
            if (requested > ceiling)
                preview.Warnings.Add($"Requested DDR-{requested} exceeds the CPU's official ceiling (~{ceiling} MT/s for this platform): exceeds POR; MRC may fail training and the board will down-train or halt.");
            preview.Warnings.Add("Forcing a memory speed above what the DIMMs/CPU are validated for can fail memory training; the board will fall back or hang.");
        }
        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Boot Guard / PSB detected: prefer the exported setup_var_cv command at runtime instead of reflashing SPI.");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsApplicablePlatform(image, setup))
            return new ModRecipeResult { Success = false, Error = "Not an AMD EPYC server image with a 'Memory Clock'/'Memory Target Speed' control (requires AMD server identity + EFS/BIOS directory; Intel, AM4, AM5 and HEDT are not targeted)." };

        var groups = FindGroups(setup);
        if (groups.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No EPYC Memory Clock / Memory Target Speed option found." };

        string speed = RecipeSetupHelpers.GetParam(parameters, "Speed", "Auto");
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = mode.Equals("Apply", StringComparison.OrdinalIgnoreCase);

        var runtimeCmds = new List<string>();
        int modified = 0, resolved = 0, skipped = 0;

        foreach (var g in groups)
        {
            var q = g.Representative;
            if (ServerGates.UnlockGroup(setup, g)) modified++;
            if (TryResolveSpeed(q, speed, out long target, out _, out _))
            {
                resolved++;
                ServerGates.AppendRuntimeCommand(setup, q, target, runtimeCmds);
                if (apply)
                {
                    if (setup.SetOptimalDefault(q, target, out _)) modified++;
                    if (setup.SetFailsafeDefault(q, target, out _)) modified++;
                }
            }
            else
            {
                skipped++;
            }
        }

        if (resolved == 0)
            return new ModRecipeResult { Success = false, Error = $"Requested speed '{speed}' is not offered on this ROM (skipped; never rounded to a neighbour)." };

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0 ? "No editable memory-speed target changed." : null,
            Summary = $"Prepared EPYC memory speed {speed} ({resolved} option(s) set, {skipped} skipped, {modified} change(s); Mode={mode}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}
