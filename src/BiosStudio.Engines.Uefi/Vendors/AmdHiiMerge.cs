using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Vendors;

/// <summary>
/// QC D14: AMI Aptio merges the Setup HII module (899407D7) with sibling HII modules only for the
/// SocketIioConfig / SocketSetup / IntelSetup GUIDs. AMD platforms keep the AMD CBS (<c>CbsSetupDxeSSP</c>
/// on AM4, <c>CbsSetupDxeRPL/PHX/STX</c> on AM5), AMD Overclocking (<c>AodDxe</c> 442BA91E on AM5 /
/// <c>AodSetupDxe</c> 07D279A1·55538D1E·A2702A3C on AM4/HEDT), AMD PBS (<c>AmdPbsSetupDxe</c> BBB77CB9)
/// and AodSmm (B54299AD) modules in the same decompressed DXE FV as Setup, so all of their
/// forms/questions are invisible to the Setup model (no Curve Optimizer / PBO / DDR5 Nitro /
/// Memory Context Restore on ASRock, GB, AM4).
/// This helper detects those modules in the decoded inner FV that holds Setup and re-discovers the
/// whole FV per FFS module (the same per-module string binding InsydeH2O uses), promoting the model's
/// blob to the full decoded FV so offsets stay native for write-back (like the SocketIioConfig path).
/// <para>
/// <b>AMD per-family variant model (AM5/AM4 CBS/AOD form sets).</b> AM5 boards carry one AMD CBS and one
/// AMD Overclocking form set per processor family (<c>AmdSetupRPL</c>/<c>AmdSetupPHX</c>/<c>AmdSetupSTXKRK</c>,
/// <c>AodSetupRpl</c>/<c>AodSetupStx</c>/<c>AodSetupPhx</c>); AM4 carries one CBS form set per family under the
/// shared <c>AmdSetup</c> variable. Merging them all with no family tag used to produce indistinguishable
/// duplicate prompts, and ASUS/Gigabyte also ship byte-identical copies of every CBS/AOD package. On every
/// successful merge this helper therefore:
/// <list type="number">
/// <item>removes exact duplicate copies (identical IFR bytes + identical bound strings — e.g. ASUS's three
/// ASM CBS copies, Gigabyte's <c>GbtCrbCbs*</c> copies) from the merged model, keeping the first copy;</item>
/// <item>builds an <see cref="AmdVariantModel"/> (CPU family from the varstore name, else the module name,
/// else CPUID constants in the module bytes) and registers it against the returned
/// <see cref="UefiSetupModel"/> via <see cref="AmdVariants.Register"/>.</item>
/// </list>
/// The model still holds every *distinct* family form set: which family the firmware actually binds is
/// decided at boot from the installed CPU's CPUID, so the active variant cannot be decided from the image
/// alone. Callers present one family at a time through <see cref="VariantsOf"/> /
/// <see cref="SetActiveVariant"/> / <see cref="ActiveQuestions"/> — the integration point for
/// <c>UefiSetupModel</c> (owned elsewhere), the CLI and the GUI; see <see cref="AmdVariantModel"/>.
/// </para>
/// </summary>
public static class AmdHiiMerge
{
    // AM5 per-family AMD CBS HII modules (research/am5-mods-deep-2026-12-27.md §0.1, §1.2). ASUS carries
    // these GUIDs with no FFS UI name, so without these mappings they showed up as bare hex GUIDs.
    private static readonly Guid Am5CbsSetupRplGuid = new("2848A12F-3F86-47C7-81D8-D3FD47B205B2");
    private static readonly Guid Am5CbsSetupPhxGuid = new("95BA4462-7EF0-49A3-9702-6896C39E414C");
    private static readonly Guid Am5CbsSetupStxGuid = new("61F0BA73-93A9-419D-BD69-ADE3C5D5217B");

    private static readonly Guid[] HiiModuleGuids =
    [
        UefiGuids.AmdCbsSetupDxeGuid,
        Am5CbsSetupRplGuid,
        Am5CbsSetupPhxGuid,
        Am5CbsSetupStxGuid,
        UefiGuids.Am5AodDxeGuid,
        UefiGuids.Am4AodSetupDxeGuid1,
        UefiGuids.Am4AodSetupDxeGuid2,
        UefiGuids.Am4AodSetupDxeGuid3,
        UefiGuids.AmdPbsSetupDxeGuid,
        UefiGuids.Am5AodSmmGuid, // AodSmm has no HII forms but ships in the same FV; presence is harmless
    ];

    private static bool IsAmdModuleName(string? name) => AmdVariants.IsAmdModuleName(name);

    private static string FriendlyName(FfFile mf)
    {
        if (!string.IsNullOrEmpty(mf.UiName)) return mf.UiName;
        if (mf.ParsedGuid is Guid g)
        {
            if (g == UefiGuids.AmdCbsSetupDxeGuid) return "CbsSetupDxeSSP";
            if (g == Am5CbsSetupRplGuid) return "CbsSetupDxeRPL";
            if (g == Am5CbsSetupPhxGuid) return "CbsSetupDxePHX";
            if (g == Am5CbsSetupStxGuid) return "CbsSetupDxeSTX";
            if (g == UefiGuids.Am5AodDxeGuid) return "AodDxe";
            if (g == UefiGuids.Am4AodSetupDxeGuid1 || g == UefiGuids.Am4AodSetupDxeGuid2 || g == UefiGuids.Am4AodSetupDxeGuid3)
                return "AodSetupDxe";
            if (g == UefiGuids.AmdPbsSetupDxeGuid) return "AmdPbsSetupDxe";
            if (g == UefiGuids.Am5AodSmmGuid) return "AodSmm";
        }
        return mf.Guid[..8];
    }

    public static UefiSetupModel? Enrich(UefiSetupModel? model, FfWalker walker)
    {
        if (model == null) return null;
        // InsydeH2O already discovers every HII module per FFS in one decoded inner FV.
        if (model.Family == FirmwareFamily.UefiInsydeH2O) return model;
        // Double-compressed Setup uses InnerPayloadCtx offsets relative to the inner payload — do not promote.
        if (model.InnerPayload != null) return model;
        if (model.SetupSectionOffset < 0) return model;

        // Idempotence: already enriched when form packages carry an AMD module name.
        if (model.FormPackages.Any(fp => IsAmdModuleName(fp.ModuleName))) return model;

        FfSection? targetSec = null;
        foreach (var v in walker.Vols)
        {
            foreach (var f in v.Files)
            {
                foreach (var s in f.Sections)
                {
                    if (s.Off == model.SetupSectionOffset) { targetSec = s; break; }
                }
                if (targetSec != null) break;
            }
            if (targetSec != null) break;
        }
        if (targetSec == null) return model;

        byte[]? dec = walker.EnsureDecoded(targetSec);
        if (dec == null || dec.Length == 0) return model;
        var (ivol, _) = walker.GetOrWalkInnerFv(targetSec);
        if (ivol == null || ivol.Files.Count < 2) return model;

        // Only promote when the current setup blob is a slice of this decoded FV (carved Setup FFS).
        byte[] cur = model.Browser.SetupBlob;
        int curOff = model.SetupBlobOffset;
        if (curOff < 0 || cur.Length == 0 || curOff + cur.Length > dec.Length) return model;
        if (!dec.AsSpan(curOff, cur.Length).SequenceEqual(cur)) return model;
        if (curOff == 0 && cur.Length == dec.Length) return model; // already the full decoded FV

        // Trigger only when an AMD HII module actually lives in this decoded FV.
        if (!ivol.Files.Any(f => HiiModuleGuids.Contains(f.ParsedGuid))) return model;

        // Re-discover every HII module per FFS file, binding each FormPackage to its own module's
        // string packages (same policy as InsydeH2O multi-module discovery). Each module also records
        // its byte range + AMD CPUID constants for the per-family variant model.
        var modules = new List<(List<FormPackageRec> Forms, List<StringPackageRec> Strings)>();
        var slices = new List<AmdModuleSlice>();
        var foundNames = new List<string>();
        foreach (var mf in ivol.Files.OrderBy(f => f.Off))
        {
            int start = mf.Off;
            int end = Math.Min(dec.Length, mf.Off + (int)mf.Size);
            if (start < 0 || end - start < 16) continue;

            var mForms = HiiScan.ScanForms(dec, start, end);
            if (mForms.Count == 0) continue;
            var mStrings = HiiScan.ScanStrings(dec, start, end);
            string modName = FriendlyName(mf);
            foreach (var fp in mForms)
            {
                fp.ModuleName = modName;
                fp.BoundStrings = HiiScan.BindBestStringPackage(fp, mStrings);
            }
            modules.Add((mForms, mStrings));
            slices.Add(new AmdModuleSlice
            {
                Start = start,
                End = end,
                Guid = mf.ParsedGuid,
                Name = modName,
                CpuIds = AmdVariants.KnownCpuIdsIn(dec.AsSpan(start, end - start)),
            });
            if (mf.ParsedGuid is Guid g && HiiModuleGuids.Contains(g) && !foundNames.Contains(modName))
                foundNames.Add(modName);
        }

        var allForms = new List<FormPackageRec>();
        foreach (var (forms, _) in modules) allForms.AddRange(forms);
        if (allForms.Count == 0) return model;
        if (!allForms.Any(f => IsAmdModuleName(f.ModuleName))) return model;

        // Collapse exact duplicate copies (identical IFR bytes + identical bound strings) so the merged
        // model stops showing the same CBS/AOD form set two or three times with no way to tell them apart.
        // The discarded offsets/copies stay recorded in the variant model (AmdVariantModel.Copies).
        var copies = AmdVariants.FindAmdCopies(allForms, dec);
        var dropped = new HashSet<int>();
        foreach (var c in copies) dropped.UnionWith(c.Copies);

        var keptForms = new List<FormPackageRec>();
        var keptStrings = new List<StringPackageRec>();
        foreach (var (forms, strings) in modules)
        {
            var kept = forms.Where(f => !dropped.Contains(f.Offset)).ToList();
            if (kept.Count == 0) continue; // every form package of this module was a duplicate copy
            keptForms.AddRange(kept);
            keptStrings.AddRange(strings);
        }
        if (keptForms.Count == 0) return model;

        string desc = $"{model.SourceDescription} + AMD HII ({foundNames.Count} module(s): {string.Join(", ", foundNames)})";
        var enriched = new UefiSetupModel(
            model.Family,
            desc,
            dec,
            model.SetupSectionOffset,
            0,
            null,
            keptStrings,
            keptForms,
            model.SetupDataBytes,
            model.SetupDataSectionOffset,
            model.SetupDataBlobOffset,
            model.AmitseBytes,
            model.AmitseSectionOffset,
            model.AmitseBlobOffset,
            model.NvramDefaults);

        // Build + register the per-family variant model against the returned instance (AmdVariantModel is
        // keyed per UefiSetupModel in a ConditionalWeakTable, so the active-variant choice persists
        // without adding state to UefiSetupModel).
        AmdVariants.Register(enriched, AmdVariants.Build(enriched, slices, copies));
        return enriched;
    }

    /// <summary>
    /// Variant model for <paramref name="model"/> (the registered one after <see cref="Enrich"/>, else a
    /// lazily built one). Null-safe. Integration point for UefiSetupModel / CLI / GUI — see
    /// <see cref="AmdVariantModel"/> for the active-variant choice and the filter API.
    /// </summary>
    public static AmdVariantModel VariantsOf(UefiSetupModel? model) =>
        model == null ? AmdVariantModel.Empty : AmdVariants.For(model);

    /// <summary>Active AMD processor-family variant id of <paramref name="model"/>, or null for unknown/auto.</summary>
    public static string? ActiveVariantId(UefiSetupModel? model) => VariantsOf(model).ActiveVariantId;

    /// <summary>
    /// Chooses the active AMD variant for <paramref name="model"/>: <c>null</c>/<c>"auto"</c>/<c>"unknown"</c>
    /// clears the choice (every family shown), otherwise a variant id or family code (e.g. <c>cpu-rpl</c>, <c>RPL</c>).
    /// Returns false when the value names no known variant.
    /// </summary>
    public static bool SetActiveVariant(UefiSetupModel? model, string? variantId) =>
        model != null && VariantsOf(model).SetActiveVariant(variantId);

    /// <summary>Chooses the active AMD variant from an installed CPU's CPUID (raw EAX or masked family constant).</summary>
    public static bool SetActiveVariantForCpuId(UefiSetupModel? model, int cpuId) =>
        model != null && VariantsOf(model).SetActiveVariantForCpuId(cpuId);

    /// <summary>
    /// Questions of the active variant: shared sets (AMD PBS, AM4 AOD_SETUP) plus the selected family,
    /// without exact duplicate copies. With no active variant every distinct family is returned. Pass
    /// <see cref="AmdVariants"/>'s filter directly for <c>includeOtherVariants</c>/<c>includeCopies</c>.
    /// </summary>
    public static IReadOnlyList<SetupQuestion> ActiveQuestions(UefiSetupModel? model) =>
        model == null ? Array.Empty<SetupQuestion>() : VariantsOf(model).FilterQuestions(model.AllQuestions).ToList();

    /// <summary>Forms of the active variant (see <see cref="ActiveQuestions"/>).</summary>
    public static IReadOnlyList<SetupForm> ActiveForms(UefiSetupModel? model) =>
        model == null ? Array.Empty<SetupForm>() : VariantsOf(model).FilterForms(model.Forms).ToList();
}
