using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Applicability gates shared by recipe classes (kept out of the shared base classes so a gate change
/// only touches the recipes that opt in). See research/recipe-applicability-matrix.md.
/// </summary>
public static class RecipePlatformGates
{
    /// <summary>
    /// True when the question is a real, user-editable Setup control backed by a resolved VarStore:
    /// one of OneOf / CheckBox / Numeric, a VarStore name that is not the unresolved "-" placeholder
    /// (AMD CBS / AOD / PBS refs before the HII merge), and — for OneOf — an actual option list.
    /// Rejects suppressed SubmenuRef / Action / Text stubs and option-less OneOf entries that used to
    /// make a recipe READY when nothing could be edited.
    /// </summary>
    public static bool IsEditableOption(SetupQuestion q) =>
        q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric
        && q.VarRef != null
        && !string.IsNullOrEmpty(q.VarRef.VarStoreName)
        && q.VarRef.VarStoreName != "-"
        && (q.Kind != SetupQuestionKind.OneOf || q.Options.Count > 0);

    /// <summary>
    /// Collapses repeated HII copies of the same control (AMI boards often ship the same form in two
    /// modules, e.g. SocketPowerManagementConfig+0x3 twice or two AOD_SETUP copies on Clevo laptops):
    /// identical VarStoreId + byte offset + kind = one control, keep the first.
    /// </summary>
    public static List<SetupQuestion> DistinctControls(IEnumerable<SetupQuestion> questions)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SetupQuestion>();
        foreach (var q in questions)
        {
            // The option list is part of the identity: ASUS ships several "Ai Overclock Tuner" variant copies at
            // the same VarStore offset (Auto/Manual, .../XMP I/XMP II, .../ROG Certified) and only some of them
            // expose the XMP choice, so two questions with different option sets are NOT duplicates.
            string opts = q.Options.Count == 0
                ? "-"
                : string.Join(",", q.Options.Select(o => $"{o.Text}={o.Value}"));
            string key = q.VarRef != null && q.VarRef.ByteOffset >= 0 && !string.IsNullOrEmpty(q.VarRef.VarStoreName)
                ? $"vs:{q.VarRef.VarStoreId}:{q.VarRef.VarStoreName}:{q.VarRef.ByteOffset}:{q.Kind}:{q.VarRef.BitWidth}:{opts}"
                : $"q:{q.Name.Trim()}:{q.QuestionId}:{q.Kind}:{opts}";
            if (seen.Add(key)) result.Add(q);
        }
        return result;
    }

    /// <summary>Intel UEFI platform (i.e. not AMD EFS/PSP or AMD CBS/AOD/PBS varstores).</summary>
    public static bool IsIntelPlatform(IFirmwareImage image, UefiSetupModel? setup = null) =>
        !RecipeSetupHelpers.IsAmdPlatform(image, setup);

    /// <summary>True when the question exposes a real option list containing the requested text fragment.</summary>
    public static bool HasOptionContaining(SetupQuestion q, string fragment) =>
        q.Options.Count > 0 && q.Options.Any(o => o.Text.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
