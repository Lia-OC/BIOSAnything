using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Hii;

/// <summary>
/// One AMD processor-family variant: the AMD CBS + AMD Overclocking (AOD) + PBS form sets that a board
/// ships for one processor family (Raphael/Granite Ridge <c>RPL</c>, Phoenix <c>PHX</c>,
/// Strix/Krackan <c>STXKRK</c>; AM4 <c>ZP/RN/RV/SSP</c>). AM5 boards carry one CBS and one AOD form set
/// per family in the same Setup FV (research/am5-mods-deep-2026-12-27.md §0.1, §1.1; aptio-sim
/// <c>firmware-core/src/ami/variants.ts</c>); only the family of the installed CPU is bound at boot.
/// </summary>
public sealed class AmdVariantGroup
{
    /// <summary>Stable id used by <see cref="AmdVariantModel.ActiveVariantId"/> and the filter API, e.g. <c>cpu-rpl</c>.</summary>
    public required string Id { get; init; }

    /// <summary>Raw family code captured from the store/module/CPUID rule, e.g. <c>RPL</c>, <c>PHX</c>, <c>STXKRK</c>, <c>SSP</c>, <c>860F_A50F</c>.</summary>
    public required string Code { get; init; }

    /// <summary>Human label: CPU family names when CPUID evidence exists, else "Processor group &lt;CODE&gt;".</summary>
    public string Label { get; init; } = "";

    /// <summary>CPU families named by the merged AMD_NAMES CPUID table (Raphael (Zen 4), ...), when CPUID evidence exists.</summary>
    public List<string> CpuFamilies { get; } = new();

    /// <summary>CPUID family/model constants found in the variant's own module (masked 0FFF0F00h, e.g. 0xA60F).</summary>
    public List<int> CpuIds { get; } = new();

    /// <summary><see cref="FormPackageRec.Offset"/> of every form package that belongs to this variant.</summary>
    public List<int> Packages { get; } = new();

    /// <summary>VarStore names carried by this variant's form packages (e.g. AmdSetupRPL, AodSetupRpl).</summary>
    public List<string> VarStoreNames { get; } = new();

    /// <summary>HII module names that carry this variant's form packages.</summary>
    public List<string> Modules { get; } = new();

    /// <summary>FormSet GUIDs of this variant's form packages.</summary>
    public List<Guid> FormSetGuids { get; } = new();

    public override string ToString() => $"{Id} ({Label})";
}

/// <summary>
/// Exact duplicate form packages (byte-identical IFR + identical bound strings, same FormSet GUID):
/// e.g. ASUS ships three copies of every AM5 CBS/AOD form set, Gigabyte ships CbsSetupDxeRPL plus a
/// byte-identical GbtCrbCbsRPL. These are not separate processor variants.
/// </summary>
public sealed class AmdCopyInfo
{
    /// <summary><see cref="FormPackageRec.Offset"/> of the kept copy (first in the FV).</summary>
    public int FirstPackage { get; init; }

    /// <summary><see cref="FormPackageRec.Offset"/> values of the dropped duplicates.</summary>
    public List<int> Copies { get; } = new();

    public override string ToString() => $"0x{FirstPackage:X} <- {string.Join(",", Copies.Select(c => $"0x{c:X}"))}";
}

/// <summary>
/// One FFS module's byte range inside the decoded Setup FV plus the AMD CPUID constants its code
/// compares with or moves (<see cref="AmdVariantModel"/> uses this to label a variant when the varstore
/// and module names carry no family, as on some AM4 CbsSetupDxe copies).
/// </summary>
public sealed class AmdModuleSlice
{
    public int Start { get; init; }
    public int End { get; init; }
    public Guid Guid { get; init; }
    public string? Name { get; init; }

    /// <summary>Known AMD CPUID family/model constants (keys of the AMD_NAMES table, e.g. 0xA60F), sorted.</summary>
    public IReadOnlyList<int> CpuIds { get; init; } = Array.Empty<int>();

    public bool Contains(int offset) => offset >= Start && offset < End;
}

/// <summary>
/// Per-family AMD variant model (CBS / AOD / PBS): tags every form and question of a
/// <see cref="UefiSetupModel"/> with the processor-family variant that owns it, lists exact duplicate
/// copies, exposes an active-variant choice (<c>null</c> = unknown/auto) and a filter API.
/// <para>
/// <b>Integration point (UefiSetupModel.cs / CLI / GUI):</b> the model is cached per
/// <see cref="UefiSetupModel"/> instance by <see cref="AmdVariants.For(UefiSetupModel)"/> (a
/// <see cref="ConditionalWeakTable{TKey, TValue}"/> lookup keyed on the model instance), so the active
/// variant survives as long as the model does without touching <c>UefiSetupModel</c>:
/// <code>
/// var variants = AmdVariants.For(setup);        // or AmdHiiMerge.VariantsOf(setup)
/// variants.SetActiveVariant(null);               // unknown / auto: show every family
/// variants.SetActiveVariant("cpu-rpl");         // or variants.SetActiveVariantForCpuId(cpuFamily)
/// var active = variants.FilterQuestions(setup.AllQuestions);   // excludes other families + copies
/// var shown  = variants.FilterQuestions(setup.AllQuestions, includeOtherVariants: true); // Show all families
/// </code>
/// When <c>UefiSetupModel</c> gains <c>Variants</c> / <c>ActiveVariantId</c> / <c>SetActiveVariant</c>
/// properties, back them with these calls; <c>setup list/search --json</c> can emit
/// <see cref="VariantIdOfQuestion"/> and the GUI can show a processor-family selector.
/// </para>
/// <para>
/// <b>Active variant cannot be decided from the image alone.</b> Which per-family form set the firmware
/// binds is chosen at boot from the installed CPU's CPUID (aptio-sim <c>app/src/sim/simulation.ts</c> uses
/// the simulated CPU). Until a caller supplies the CPU (<see cref="SetActiveVariantForCpuId"/>) or a
/// variant id, <see cref="ActiveVariantId"/> stays <c>null</c> (= unknown/auto) and no form set is
/// filtered out; <see cref="ActiveVariantDeterminedFromImage"/> is always false.
/// </para>
/// </summary>
public sealed class AmdVariantModel
{
    private readonly Dictionary<int, string> _pkgVariant = new();
    private readonly Dictionary<int, string> _pkgLabel = new();
    private readonly HashSet<int> _copyPackages = new();
    private readonly Dictionary<int, int> _copyOf = new();
    private string? _active;

    internal AmdVariantModel(
        List<AmdVariantGroup> variants,
        List<AmdCopyInfo> copies,
        Dictionary<int, string> pkgVariant,
        Dictionary<int, string> pkgLabel,
        HashSet<int> copyPackages,
        Dictionary<int, int> copyOf)
    {
        Variants = variants;
        Copies = copies;
        _pkgVariant = pkgVariant;
        _pkgLabel = pkgLabel;
        _copyPackages = copyPackages;
        _copyOf = copyOf;
    }

    /// <summary>Empty model (no AMD per-family form sets): every filter is a no-op.</summary>
    public static AmdVariantModel Empty { get; } = new(new(), new(), new(), new(), new(), new());

    public IReadOnlyList<AmdVariantGroup> Variants { get; }
    public IReadOnlyList<AmdCopyInfo> Copies { get; }
    public bool HasVariants => Variants.Count > 0;

    /// <summary>
    /// Active processor-family variant id, or <c>null</c> for unknown/auto (no filtering).
    /// Set through <see cref="SetActiveVariant"/>; never guessed from the image.
    /// </summary>
    public string? ActiveVariantId => _active;

    /// <summary>True while the active variant is unknown/auto (all families are shown).</summary>
    public bool IsAuto => _active == null;

    /// <summary>False: the bound family depends on the installed CPU, not on the image bytes.</summary>
    public bool ActiveVariantDeterminedFromImage => false;

    /// <summary>Group for <see cref="ActiveVariantId"/>, or null when unknown/auto.</summary>
    public AmdVariantGroup? ActiveGroup => _active == null ? null : Variants.FirstOrDefault(v => v.Id == _active);

    public string? ActiveVariantLabel => ActiveGroup?.Label;

    /// <summary>
    /// Selects the active variant. Accepts <c>null</c>, <c>""</c>, <c>"auto"</c>, <c>"unknown"</c> or
    /// <c>"all"</c> to clear the choice (show every family), otherwise a variant <see cref="AmdVariantGroup.Id"/>
    /// (<c>cpu-rpl</c>) or <see cref="AmdVariantGroup.Code"/> (<c>RPL</c>), case-insensitive.
    /// Returns false (and leaves the choice untouched) when the value names no known variant.
    /// </summary>
    public bool SetActiveVariant(string? idOrAlias)
    {
        if (string.IsNullOrWhiteSpace(idOrAlias))
        {
            _active = null;
            return true;
        }
        string v = idOrAlias.Trim();
        if (v.Equals("auto", StringComparison.OrdinalIgnoreCase)
            || v.Equals("unknown", StringComparison.OrdinalIgnoreCase)
            || v.Equals("all", StringComparison.OrdinalIgnoreCase)
            || v.Equals("*", StringComparison.Ordinal))
        {
            _active = null;
            return true;
        }
        var g = Variants.FirstOrDefault(x => x.Id.Equals(v, StringComparison.OrdinalIgnoreCase))
             ?? Variants.FirstOrDefault(x => x.Code.Equals(v, StringComparison.OrdinalIgnoreCase));
        if (g == null) return false;
        _active = g.Id;
        return true;
    }

    /// <summary>
    /// Picks the variant for an installed CPU. <paramref name="cpuId"/> may be a raw AMD CPUID EAX
    /// (e.g. 0x00A60F10) or the masked family/model constant (0xA60F). Returns false and leaves the
    /// active choice unknown when no variant named that CPU family.
    /// </summary>
    public bool SetActiveVariantForCpuId(int cpuId)
    {
        string? id = VariantForCpuId(cpuId);
        if (id == null) return false;
        _active = id;
        return true;
    }

    /// <summary>Variant id whose module names <paramref name="cpuId"/> (raw CPUID or masked constant), or null.</summary>
    public string? VariantForCpuId(int cpuId)
    {
        int norm = AmdVariants.NormalizeCpuId(cpuId);
        foreach (var g in Variants)
        {
            if (g.CpuIds.Contains(cpuId) || g.CpuIds.Contains(norm)) return g.Id;
            foreach (var c in g.CpuIds)
                if (AmdVariants.NormalizeCpuId(c) == norm && AmdVariants.FamilyNameOf(c) != null) return g.Id;
        }
        return null;
    }

    /// <summary>Variant id of the form package at <paramref name="pkgOff"/> (follows copy → first copy), or null for shared sets (AMD PBS, AM4 AOD_SETUP).</summary>
    public string? VariantIdOfPackage(int pkgOff)
    {
        if (_pkgVariant.TryGetValue(pkgOff, out var id)) return id;
        if (_copyOf.TryGetValue(pkgOff, out int first) && _pkgVariant.TryGetValue(first, out id)) return id;
        return null;
    }

    /// <summary>Human label of the variant owning the package, or null (shared / untagged).</summary>
    public string? VariantLabelOfPackage(int pkgOff)
    {
        if (_pkgLabel.TryGetValue(pkgOff, out var l)) return l;
        if (_copyOf.TryGetValue(pkgOff, out int first) && _pkgLabel.TryGetValue(first, out l)) return l;
        return null;
    }

    /// <summary>Variant tag of a parsed form (per <see cref="BForm.PkgOff"/>), or null for shared sets.</summary>
    public string? VariantIdOfForm(BForm? form) => form == null ? null : VariantIdOfPackage(form.PkgOff);

    /// <summary>Variant tag of a parsed question (through its owning form), or null for shared sets.</summary>
    public string? VariantIdOfQuestion(BQ? q) => q?.Form == null ? null : VariantIdOfForm(q.Form);

    /// <summary>Variant tag of a contract-level question (through <see cref="SetupQuestion.EngineTag"/>), or null.</summary>
    public string? VariantIdOf(SetupQuestion? q) => q?.EngineTag is BQ bq ? VariantIdOfQuestion(bq) : null;

    /// <summary>Variant tag of a contract-level form (through <see cref="SetupForm.EngineTag"/>), or null.</summary>
    public string? VariantIdOfForm(SetupForm? form) => form?.EngineTag is BForm bf ? VariantIdOfForm(bf) : null;

    /// <summary>True when the package is a dropped exact duplicate of another form package.</summary>
    public bool IsCopyPackage(int pkgOff) => _copyPackages.Contains(pkgOff);

    /// <summary>True when the package belongs to a family variant other than <see cref="ActiveVariantId"/>; always false while auto/unknown.</summary>
    public bool IsInactivePackage(int pkgOff)
    {
        if (_active == null) return false;
        string? id = VariantIdOfPackage(pkgOff);
        return id != null && !id.Equals(_active, StringComparison.Ordinal);
    }

    public bool IsInactiveForm(BForm? form) => form != null && IsInactivePackage(form.PkgOff);

    public bool IsInactiveQuestion(BQ? q) => q?.Form != null && IsInactiveForm(q.Form);

    public bool IsInactive(SetupQuestion? q) => q?.EngineTag is BQ bq && IsInactiveQuestion(bq);

    public bool IsInactive(SetupForm? f) => f?.EngineTag is BForm bf && IsInactiveForm(bf);

    /// <summary>
    /// Filter API: keeps the forms of the active variant (plus untagged/shared sets such as AMD PBS and
    /// AM4 AOD_SETUP). With <paramref name="includeOtherVariants"/> true every family is kept (the
    /// "Show other families" view); exact duplicate copies are always dropped unless
    /// <paramref name="includeCopies"/> is true. With no active variant every non-copy form is kept.
    /// </summary>
    public IEnumerable<BForm> FilterForms(IEnumerable<BForm> forms, bool includeOtherVariants = false, bool includeCopies = false)
    {
        foreach (var f in forms)
        {
            if (!includeCopies && IsCopyPackage(f.PkgOff)) continue;
            if (!includeOtherVariants && IsInactiveForm(f)) continue;
            yield return f;
        }
    }

    /// <summary>Filter API for parsed questions (see <see cref="FilterForms"/>).</summary>
    public IEnumerable<BQ> FilterQuestions(IEnumerable<BQ> questions, bool includeOtherVariants = false, bool includeCopies = false)
    {
        foreach (var q in questions)
        {
            int pkgOff = q.Form?.PkgOff ?? -1;
            if (!includeCopies && pkgOff >= 0 && IsCopyPackage(pkgOff)) continue;
            if (!includeOtherVariants && IsInactiveQuestion(q)) continue;
            yield return q;
        }
    }

    /// <summary>Filter API for contract-level questions (<see cref="UefiSetupModel.AllQuestions"/>).</summary>
    public IEnumerable<SetupQuestion> FilterQuestions(IEnumerable<SetupQuestion> questions, bool includeOtherVariants = false, bool includeCopies = false)
    {
        foreach (var q in questions)
        {
            if (!includeCopies && q.EngineTag is BQ bq && IsCopyPackage(bq.Form?.PkgOff ?? -1)) continue;
            if (!includeOtherVariants && IsInactive(q)) continue;
            yield return q;
        }
    }

    /// <summary>Filter API for contract-level forms (<see cref="UefiSetupModel.Forms"/>).</summary>
    public IEnumerable<SetupForm> FilterForms(IEnumerable<SetupForm> forms, bool includeOtherVariants = false, bool includeCopies = false)
    {
        foreach (var f in forms)
        {
            if (!includeCopies && f.EngineTag is BForm bf && IsCopyPackage(bf.PkgOff)) continue;
            if (!includeOtherVariants && IsInactive(f)) continue;
            yield return f;
        }
    }

    /// <summary>True when the question/form is kept in the current view (active variant only).</summary>
    public bool IsVisibleInActiveView(SetupQuestion? q) => q != null && !IsInactive(q);
}

/// <summary>
/// AMD per-family variant detection (ports the rules of aptio-sim <c>packages/firmware-core/src/ami/variants.ts</c>
/// and <c>docs/ami-data-format.md</c> §6):
/// <list type="bullet">
/// <item>the family comes from the AMD variable name (<c>AmdSetupRPL</c>, <c>AmdSetupPHX</c>, <c>AmdSetupSTXKRK</c>,
/// <c>AodSetupRpl</c>, <c>AodSetupStx</c>, <c>AodSetupPhx</c>; AM4 <c>AmdSetup</c> carries no suffix),</item>
/// <item>else from the HII module name (<c>CbsSetupDxeRPL</c>, <c>CbsSetupDxePHX</c>, <c>CbsSetupDxeSTX</c>;
/// AM4 <c>CbsSetupDxeZP/RN/RV/SSP</c>),</item>
/// <item>else from the AMD CPUID family/model constants the module compares with
/// (<c>cmp/mov r32, imm32</c> with bytes <c>00 0F xx 00</c>, mask 0FFF0F00h), read from the module's bytes.</item>
/// </list>
/// Identical copies of one form set (same IFR bytes + same bound strings) are not variants: they are
/// reported once through <see cref="AmdVariantModel.Copies"/> and removed by <c>AmdHiiMerge</c>.
/// Codes that name the same setup groups merge (<c>STX</c>, <c>KRK</c> and <c>STXKRK</c>). AMD PBS
/// (<c>AMD_PBS_SETUP</c>) and the AM4 <c>AOD_SETUP</c> store are shared by every family and stay untagged.
/// </summary>
public static class AmdVariants
{
    /// <summary>AMD CPUID family/model (mask 0FFF0F00h, shifted right 8) → public processor family name.</summary>
    private static readonly Dictionary<int, string> AmdNames = new()
    {
        [0x800F] = "Summit Ridge / Pinnacle Ridge (Zen)",
        [0x810F] = "Raven Ridge / Picasso (Zen)",
        [0x820F] = "Dali (Zen)",
        [0x860F] = "Renoir (Zen 2)",
        [0x870F] = "Matisse (Zen 2)",
        [0xA20F] = "Vermeer (Zen 3)",
        [0xA50F] = "Cezanne (Zen 3)",
        [0xA60F] = "Raphael (Zen 4)",
        [0xA70F] = "Phoenix (Zen 4)",
        [0xB20F] = "Strix Point (Zen 5)",
        [0xB40F] = "Granite Ridge (Zen 5)",
        [0xB60F] = "Krackan Point (Zen 5)",
    };

    /// <summary>AMD reference setups: one per processor family, named by the variable (AM5) or only by the module (AM4).</summary>
    private static readonly Regex StoreRx = new(@"^A(?:md|od)Setup([A-Za-z0-9_]*)$", RegexOptions.Compiled);

    /// <summary>Module-name family suffix: <c>CbsSetupDxeRPL</c> → RPL, <c>CbsSetupDxeSSP</c> → SSP (AM4), <c>GbtCrbCbsRPL</c> → RPL.</summary>
    private static readonly Regex ModuleRx = new(@"(?:Setup|SetupDxe|Cbs)([A-Z]{2,8})$", RegexOptions.Compiled);

    private static readonly ConditionalWeakTable<UefiSetupModel, AmdVariantModel> Cache = new();

    /// <summary>Known AMD CPUID family constants (keys of AMD_NAMES).</summary>
    public static IReadOnlyCollection<int> KnownCpuIds => AmdNames.Keys;

    /// <summary>Public processor-family name for a masked AMD CPUID constant (e.g. 0xA60F → "Raphael (Zen 4)"), or null.</summary>
    public static string? FamilyNameOf(int cpuId) => AmdNames.TryGetValue(cpuId, out var n) ? n : null;

    /// <summary>Normalises a raw AMD CPUID EAX or masked constant to the AMD_NAMES key (mask 0FFF0F00h, &gt;&gt; 8).</summary>
    public static int NormalizeCpuId(int cpuId)
    {
        if (AmdNames.ContainsKey(cpuId)) return cpuId;
        return (int)(((uint)cpuId & 0x0FFF0F00u) >> 8);
    }

    /// <summary>True when the name is an AMD varstore that carries per-family content (AmdSetup*/AodSetup*, not AOD_SETUP/AMD_PBS_SETUP).</summary>
    public static bool IsAmdFamilyStoreName(string? name) => !string.IsNullOrEmpty(name) && StoreRx.IsMatch(name);

    /// <summary>True when the name is any AMD CBS / AOD / PBS varstore (used to recognise AMD form packages).</summary>
    public static bool IsAmdStoreName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return name.Contains("AmdSetup", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AodSetup", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AOD_SETUP", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AMD_PBS", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AmdCbs", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AmdPbs", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the module name is one of the AMD HII providers (same vocabulary as AmdHiiMerge).</summary>
    public static bool IsAmdModuleName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("CbsSetup", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AodDxe", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AodSetup", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AmdPbs", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AodSmm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Family code from an AMD variable name (<c>AmdSetupRPL</c> → RPL, <c>AodSetupStx</c> → STX, <c>AmdSetup</c> → ""), or null when the name is not an AMD family store.</summary>
    public static string? StoreFamilyCode(string? storeName)
    {
        if (string.IsNullOrEmpty(storeName)) return null;
        var m = StoreRx.Match(storeName);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    /// <summary>Family code from an HII module name (<c>CbsSetupDxeRPL</c> → RPL, <c>CbsSetupDxeSSP</c> → SSP), or null.</summary>
    public static string? ModuleFamilyCode(string? moduleName)
    {
        if (string.IsNullOrEmpty(moduleName)) return null;
        var m = ModuleRx.Match(moduleName);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// AMD CPUID family/model constants in a module's bytes: immediates of <c>cmp eax, imm32</c> (0x3D),
    /// <c>mov r32, imm32</c> (0xB8-0xBF) and <c>cmp r/m32, imm32</c> (0x81 /7) whose bytes are
    /// <c>00 0F xx 00</c> (family 0Fh with the model in AH), read as imm32 &gt;&gt; 8 (aptio-sim <c>cpuIdsIn</c>).
    /// Returns every hit including non-family values; use <see cref="KnownCpuIds"/> to filter.
    /// </summary>
    public static IReadOnlyList<int> CpuIdsIn(ReadOnlySpan<byte> module)
    {
        var found = new SortedSet<int>();
        for (int o = 2; o + 4 <= module.Length; o++)
        {
            if (module[o] != 0 || module[o + 1] != 0x0F || module[o + 3] != 0) continue;
            byte p = module[o - 1];
            if (p != 0x3D && !(p >= 0xB8 && p <= 0xBF) && !(module[o - 2] == 0x81 && p >= 0xF8)) continue;
            uint v = (uint)(module[o] | (module[o + 1] << 8) | (module[o + 2] << 16) | (module[o + 3] << 24)) >> 8;
            if (v != 0) found.Add((int)v);
        }
        return found.ToList();
    }

    /// <summary>Known AMD CPUID constants found in <paramref name="module"/> (AMD_NAMES keys only), sorted.</summary>
    public static IReadOnlyList<int> KnownCpuIdsIn(ReadOnlySpan<byte> module) =>
        CpuIdsIn(module).Where(c => AmdNames.ContainsKey(c)).ToList();

    /// <summary>VarStore names declared by a form package (opcodes 0x24 VarStore / 0x26 VarStoreEfi).</summary>
    public static List<string> StoreNamesOf(FormPackageRec pkg)
    {
        var names = new List<string>();
        foreach (var op in pkg.Ops)
        {
            if (op.Code is not (0x24 or 0x26)) continue;
            string? n = op.F?.VsName;
            if (!string.IsNullOrEmpty(n) && !names.Contains(n)) names.Add(n);
        }
        return names;
    }

    /// <summary>
    /// Signature of a form package's content: its IFR bytes plus its bound string map (language + id/text
    /// pairs). Two packages with the same signature are exact copies (same forms, questions, conditions,
    /// options and text).
    /// </summary>
    public static string ContentSignature(FormPackageRec pkg, byte[] blob)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (pkg.Offset >= 0 && pkg.Length > 0 && pkg.Offset + pkg.Length <= blob.Length)
            sha.AppendData(blob, pkg.Offset, pkg.Length);
        if (pkg.BoundStrings is { } sp)
        {
            sha.AppendData(Encoding.UTF8.GetBytes("|" + sp.Language + "|"));
            foreach (var kv in sp.Map.OrderBy(k => k.Key))
                sha.AppendData(Encoding.UTF8.GetBytes($"{kv.Key}={kv.Value}\u0001"));
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    /// <summary>
    /// Finds exact duplicate form packages among AMD form packages (identical IFR bytes + identical
    /// bound strings). Shared CBS/AOD/PBS sets are included. Returns one entry per duplicated content
    /// with the first (lowest-offset) package and the later copies.
    /// </summary>
    public static List<AmdCopyInfo> FindAmdCopies(IReadOnlyList<FormPackageRec> packages, byte[] blob)
    {
        var result = new List<AmdCopyInfo>();
        var bySig = new Dictionary<string, FormPackageRec>(StringComparer.Ordinal);
        foreach (var pkg in packages.OrderBy(p => p.Offset))
        {
            if (!IsAmdPackage(pkg)) continue;
            string sig = ContentSignature(pkg, blob);
            if (!bySig.TryGetValue(sig, out var first))
            {
                bySig[sig] = pkg;
                continue;
            }
            var info = result.FirstOrDefault(c => c.FirstPackage == first.Offset);
            if (info == null)
            {
                info = new AmdCopyInfo { FirstPackage = first.Offset };
                result.Add(info);
            }
            info.Copies.Add(pkg.Offset);
        }
        return result;
    }

    /// <summary>True when the form package belongs to an AMD HII module or declares an AMD varstore.</summary>
    public static bool IsAmdPackage(FormPackageRec pkg) =>
        IsAmdModuleName(pkg.ModuleName) || StoreNamesOf(pkg).Any(IsAmdStoreName);

    /// <summary>
    /// Registers the variant model for <paramref name="model"/> (called by AmdHiiMerge after building the
    /// model). Subsequent <see cref="For"/> calls return this instance, so <c>SetActiveVariant</c> sticks.
    /// </summary>
    public static void Register(UefiSetupModel model, AmdVariantModel variants)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(variants);
        Cache.AddOrUpdate(model, variants);
    }

    /// <summary>
    /// Cached variant model for <paramref name="model"/>: the one registered by AmdHiiMerge when the image
    /// was enriched, else a model built on demand from the form packages and varstore/module names
    /// (no module CPUID bytes are available on that path, so name-less AM4 copies stay untagged).
    /// </summary>
    public static AmdVariantModel For(UefiSetupModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (Cache.TryGetValue(model, out var cached)) return cached;
        var built = Build(model);
        Cache.AddOrUpdate(model, built);
        return built;
    }

    /// <summary>
    /// Builds the variant model from a <see cref="UefiSetupModel"/>. <paramref name="slices"/> supplies
    /// the FFS module byte ranges + CPUIDs (used by AmdHiiMerge); <paramref name="knownCopies"/> lists
    /// duplicate packages already removed from <paramref name="model"/>'s form packages.
    /// </summary>
    public static AmdVariantModel Build(
        UefiSetupModel model,
        IReadOnlyList<AmdModuleSlice>? slices = null,
        IReadOnlyList<AmdCopyInfo>? knownCopies = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        byte[] blob = model.Browser.SetupBlob;

        var copies = new List<AmdCopyInfo>();
        if (knownCopies != null)
            foreach (var c in knownCopies)
                copies.Add(Clone(c));
        else
            copies.AddRange(FindAmdCopies(model.FormPackages, blob));

        var copyOf = new Dictionary<int, int>();
        var copyPkgs = new HashSet<int>();
        foreach (var c in copies)
            foreach (var other in c.Copies)
            {
                copyPkgs.Add(other);
                copyOf[other] = c.FirstPackage;
            }

        // One member per form package that belongs to an AMD family store (AmdSetup*/AodSetup*).
        var members = new List<Member>();
        var formsByPkg = model.Browser.Forms.GroupBy(f => f.PkgOff).ToDictionary(g => g.Key, g => g.ToList());
        var packages = model.FormPackages.Where(p => !copyPkgs.Contains(p.Offset)).ToList();
        var memberCountByModule = packages.ToDictionary(
            p => p.Offset,
            p => packages.Count(x => (x.ModuleName ?? "") == (p.ModuleName ?? "")
                                 && StoreNamesOf(x).Any(n => IsAmdFamilyStoreName(n))));

        foreach (var pkg in packages)
        {
            var stores = StoreNamesOf(pkg);
            if (stores.Count == 0 && formsByPkg.TryGetValue(pkg.Offset, out var formsForStore))
                stores.AddRange(formsForStore.SelectMany(f => f.Questions).Select(q => q.VsName).Where(n => !string.IsNullOrEmpty(n)).Distinct());
            var familyStores = stores.Where(IsAmdFamilyStoreName).ToList();
            if (familyStores.Count == 0) continue;

            string storeCode = "";
            string? captured = null;
            foreach (var s in familyStores)
            {
                var c = StoreFamilyCode(s);
                if (c == null) continue;
                captured ??= c;
                if (c.Length > 0 && storeCode.Length == 0) storeCode = c;
            }
            string moduleCode = ModuleFamilyCode(pkg.ModuleName) ?? "";
            string code = storeCode.Length > 0 ? storeCode : moduleCode;

            // A module's CPUIDs only identify a family when the module carries exactly one family store
            // form set (a driver that carries all three families names all of them).
            var slice = slices?.FirstOrDefault(s => s.Contains(pkg.Offset));
            bool alone = memberCountByModule.TryGetValue(pkg.Offset, out int cnt) && cnt == 1;
            var cpuIds = alone && slice != null
                ? slice.CpuIds.Where(c => AmdNames.ContainsKey(c)).Distinct().OrderBy(c => c).ToList()
                : new List<int>();

            members.Add(new Member
            {
                Package = pkg,
                Code = code,
                StoreNames = familyStores,
                ModuleName = pkg.ModuleName ?? "",
                CpuIds = cpuIds,
                Forms = formsByPkg.TryGetValue(pkg.Offset, out var fs) ? fs : new List<BForm>(),
                FormSetGuid = fs?.FirstOrDefault()?.FormSetGuid ?? null,
            });
        }

        // Without any name code, the CPUIDs of the module tell the families apart.
        foreach (var m in members)
            if (m.Code.Length == 0 && !copyOf.ContainsKey(m.Package.Offset))
                m.Code = string.Join("_", m.CpuIds.Select(c => c.ToString("X")));
        // Copies take their first copy's code.
        foreach (var m in members)
            if (m.Code.Length == 0 && copyOf.TryGetValue(m.Package.Offset, out int first))
                m.Code = members.FirstOrDefault(x => x.Package.Offset == first)?.Code ?? "";

        // Group codes; STX / KRK / STXKRK name the same setup (3+ letter prefix/suffix rule).
        var groups = new List<(string Code, List<Member> Members)>();
        foreach (var m in members.OrderByDescending(x => x.Code.Length))
        {
            if (m.Code.Length == 0) continue;
            var g = groups.FirstOrDefault(x => x.Code == m.Code
                || (Regex.IsMatch(m.Code, "^[A-Z]{3,}$") && (x.Code.StartsWith(m.Code, StringComparison.Ordinal)
                                                          || x.Code.EndsWith(m.Code, StringComparison.Ordinal))));
            if (g.Code != null) g.Members.Add(m);
            else groups.Add((m.Code, new List<Member> { m }));
        }
        int OrderOf((string Code, List<Member> Members) g) =>
            g.Members.Min(m => IndexOfPackage(model.FormPackages, m.Package.Offset));
        groups.Sort((a, b) => OrderOf(a).CompareTo(OrderOf(b)));

        // Some drivers also name families of other groups: a family belongs to the driver that names the fewest.
        var owner = new Dictionary<int, (string Code, int Size)>();
        foreach (var g in groups)
            foreach (var m in g.Members)
                foreach (int c in m.CpuIds)
                    if (!owner.TryGetValue(c, out var o) || m.CpuIds.Count < o.Size)
                        owner[c] = (g.Code, m.CpuIds.Count);

        var variants = new List<AmdVariantGroup>();
        var pkgVariant = new Dictionary<int, string>();
        var pkgLabel = new Dictionary<int, string>();
        foreach (var g in groups)
        {
            string id = "cpu-" + g.Code.ToLowerInvariant();
            var families = owner.Where(kv => kv.Value.Code == g.Code)
                                .OrderBy(kv => kv.Key)
                                .Select(kv => AmdNames[kv.Key])
                                .ToList();
            var vg = new AmdVariantGroup
            {
                Id = id,
                Code = g.Code,
                Label = families.Count > 0 ? string.Join(", ", families) : $"Processor group {g.Code}",
            };
            vg.CpuFamilies.AddRange(families);
            foreach (var m in g.Members)
            {
                vg.Packages.Add(m.Package.Offset);
                foreach (var s in m.StoreNames) if (!vg.VarStoreNames.Contains(s)) vg.VarStoreNames.Add(s);
                if (!string.IsNullOrEmpty(m.ModuleName) && !vg.Modules.Contains(m.ModuleName)) vg.Modules.Add(m.ModuleName);
                if (m.FormSetGuid is Guid fg && !vg.FormSetGuids.Contains(fg)) vg.FormSetGuids.Add(fg);
                foreach (int c in m.CpuIds) if (!vg.CpuIds.Contains(c)) vg.CpuIds.Add(c);
                pkgVariant[m.Package.Offset] = id;
                pkgLabel[m.Package.Offset] = vg.Label;
            }
            vg.CpuIds.Sort();
            variants.Add(vg);
        }

        return new AmdVariantModel(variants, copies, pkgVariant, pkgLabel, copyPkgs, copyOf);
    }

    private static AmdCopyInfo Clone(AmdCopyInfo c)
    {
        var n = new AmdCopyInfo { FirstPackage = c.FirstPackage };
        n.Copies.AddRange(c.Copies);
        return n;
    }

    private static int IndexOfPackage(IReadOnlyList<FormPackageRec> list, int offset)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i].Offset == offset) return i;
        return int.MaxValue;
    }

    private sealed class Member
    {
        public required FormPackageRec Package { get; init; }
        public string Code { get; set; } = "";
        public List<string> StoreNames { get; init; } = new();
        public string ModuleName { get; init; } = "";
        public List<int> CpuIds { get; init; } = new();
        public List<BForm> Forms { get; init; } = new();
        public Guid? FormSetGuid { get; init; }
    }
}
