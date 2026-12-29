using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// WRX80 CBS / AOD NUMA-per-socket (NPS) and memory interleaving rows (research/wrx80-modding.md §8.2
/// <c>uefi.wrx80-cbs-nps</c>, §4.1/§4.2).
/// <para>
/// Every WRX80 vendor exposes the same selectors twice: in AMD CBS (<c>AmdSetup</c> varstore 0x5000 -
/// <c>NUMA nodes per socket</c> q0x0041 @+0xBA with options NPS0/NPS1/NPS2/NPS4/Auto, <c>Memory interleaving</c>
/// q0x0042 @+0xBB, <c>Memory interleaving size</c> q0x0043 @+0xBC, <c>ACPI SRAT L3 Cache As NUMA Domain</c>
/// q0x0046 @+0xBF, <c>ACPI SLIT Distance Control</c> q0x0047 @+0xC0, <c>Chipselect Interleaving</c> q0x00C1 @+0x11F)
/// and in the AMD Overclocking page (<c>AOD_SETUP</c> - <c>NUMA nodes per socket</c> menu ref q0x000F plus the OneOf
/// q0x0086 @+0x168, suppressed and greyed, with the SAME options in the opposite order: Auto first). Supermicro
/// additionally ships vendor Setup copies (q0x274A / 0x2740 / 0x2741 ...) on its own memory page.
/// </para>
/// <para>
/// Values are always resolved by option TEXT (the AOD copy lists Auto before NPS0..NPS4, the CBS copy lists Auto
/// last, so an index or value guess would pick the wrong node count). <c>Mode=UnlockOnly</c> (default) only clears
/// the suppression/access predicates and exports runtime commands; <c>Mode=Apply</c> writes <c>Nps=NPS1|NPS2|NPS4|
/// NPS0|Auto</c>, <c>Interleaving=Disabled|Auto</c> and <c>InterleaveSize=256 Bytes|512 Bytes|1 KB|2 KB|Auto</c>.
/// </para>
/// </summary>
public sealed class Wrx80CbsNpsRecipe : Wrx80Base
{
    private static readonly Regex Pattern = new(
        @"^(NUMA nodes per socket|Memory interleaving|Memory interleaving size|ACPI SRAT L3 Cache As NUMA Domain" +
        @"|ACPI SLIT Distance Control|Chipselect Interleaving)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.wrx80-cbs-nps";
    public override string Name => "WRX80 CBS/AOD NUMA nodes per socket (NPS) & memory interleaving unlock";
    public override string Description =>
        "Unlocks and optionally sets the WRX80 NUMA / interleaving selectors of the shared AGESA HII modules: " +
        "'NUMA nodes per socket' (CBS AmdSetup+0xBA, q0x0041, options NPS0/NPS1/NPS2/NPS4/Auto - plus the suppressed " +
        "AOD menu ref q0x000F and the AOD copy q0x0086 at AOD_SETUP+0x168, which lists the same options in the " +
        "opposite order), 'Memory interleaving' (+0xBB), 'Memory interleaving size' (+0xBC), 'ACPI SRAT L3 Cache As " +
        "NUMA Domain' (+0xBF), 'ACPI SLIT Distance Control' (+0xC0) and 'Chipselect Interleaving' (+0x11F), plus " +
        "Supermicro's vendor Setup copies (q0x274A / 0x2740 / 0x2741 ...). Mode=UnlockOnly (default) only unhides and " +
        "exports setup_var_cv / amisetupwriter commands; Mode=Apply writes Nps=NPS1|NPS2|NPS4|NPS0|Auto, " +
        "Interleaving=Disabled|Auto and InterleaveSize=256 Bytes|512 Bytes|1 KB|2 KB|Auto by option TEXT (never by " +
        "index - the AOD and CBS option orders differ). Target identity is name + (VarStore, offset).";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the NPS / interleaving rows and exports runtime commands; Apply also rewrites the defaults of the rows a parameter names."),
        new("Nps", "NUMA nodes per socket", "Keep", ["Keep", "NPS1", "NPS2", "NPS4", "NPS0", "Auto"],
            "Written in Mode=Apply to 'NUMA nodes per socket' by option label on every copy (CBS, AOD and Supermicro's Setup copy). NPS1 = one NUMA node per socket, NPS4 = four nodes per socket on 8-channel WRX80. Keep (default) leaves it unchanged."),
        new("Interleaving", "Memory interleaving", "Keep", ["Keep", "Disabled", "Auto"],
            "Written in Mode=Apply to 'Memory interleaving' by option label (Disabled / Auto). Keep (default) leaves it unchanged."),
        new("InterleaveSize", "Memory interleaving size", "Keep", ["Keep", "256 Bytes", "512 Bytes", "1 KB", "2 KB", "Auto"],
            "Written in Mode=Apply to 'Memory interleaving size' by option label. Only takes effect with interleaving enabled. Keep (default) leaves it unchanged."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "WRX80 NUMA/NPS";
    protected override bool IncludeStrings => false;
    protected override bool IncludeNumeric => false;
    protected override bool IncludeCheckBox => true;
    protected override bool IncludeSubmenuRefs => true;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        apply ? SecuritySeverity.Warning : SecuritySeverity.Info;

    /// <summary>AMD CBS, the AOD overclocking page and (Supermicro only) the vendor Setup copies.</summary>
    protected override bool ExtraMatches(SetupQuestion q) =>
        Wrx80Gates.IsCbsStore(q) || Wrx80Gates.IsAodStore(q) || Wrx80Gates.IsSetupStore(q);

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Nps={RecipeSetupHelpers.GetParam(p, "Nps", "Keep")}, Interleaving={RecipeSetupHelpers.GetParam(p, "Interleaving", "Keep")}, " +
        $"InterleaveSize={RecipeSetupHelpers.GetParam(p, "InterleaveSize", "Keep")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Wrx80Target target, out string? note)
    {
        target = default;
        note = null;
        string n = CleanName(q);

        (string key, string label)? knob = n.ToLowerInvariant() switch
        {
            "numa nodes per socket" => ("Nps", "NUMA nodes per socket"),
            "memory interleaving" => ("Interleaving", "Memory interleaving"),
            "memory interleaving size" => ("InterleaveSize", "Memory interleaving size"),
            _ => null,
        };
        if (knob is null || q.Kind != SetupQuestionKind.OneOf)
            return TryCurrent(q, out target);

        string want = RecipeSetupHelpers.GetParam(parameters, knob.Value.key, "Keep");
        if (!apply || IsKeep(want)) return TryCurrent(q, out target);

        if (TryResolveByText(q, want, out long v))
        {
            target = new Wrx80Target(v, true);
            return true;
        }
        note = $"'{want}' is not offered by this selector (options: {string.Join(", ", q.Options.Select(o => o.Text.Trim()))})";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "NPS splits the 8 channels of an sWRX8 socket into 1, 2 or 4 NUMA nodes per socket (NPS1 = one node per socket, NPS4 = four nodes of 2 channels each). Fewer nodes give lower latency for most workloads; NPS4 helps NUMA-aware HPC and VFIO pinning. WRX80 offers NPS0/NPS1/NPS2/NPS4/Auto only - there is no NPS8 option.";
        yield return "Changing NPS rewrites the ACPI SRAT/SLIT tables: the OS sees the new topology only after a cold boot, and a VM / benchmark pinned to the old node layout will not match.";
        yield return "The same selector exists twice: CBS (AmdSetup+0xBA) and the AOD overclocking page (AOD_SETUP+0x168, options in the opposite order). The recipe writes both - and Supermicro's Setup copies - by option text, keyed on name + (VarStore, offset), so each variable byte is planned once.";
        yield return "'ACPI SRAT L3 Cache As NUMA Domain', 'ACPI SLIT Distance Control' and 'Chipselect Interleaving' are unlocked only; their values are left at the firmware default.";
    }
}
