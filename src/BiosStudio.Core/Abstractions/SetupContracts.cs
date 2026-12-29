namespace BiosStudio.Core.Abstractions;

/// <summary>
/// Unified setup question/item control types spanning UEFI HII IFR and Legacy BIOS setup tables.
/// </summary>
public enum SetupQuestionKind
{
    Unknown = 0,
    OneOf = 1,
    Numeric = 2,
    CheckBox = 3,
    String = 4,
    SubmenuRef = 5,
    Action = 6,
    OrderedList = 7,
    Date = 8,
    Time = 9,
    Password = 10,
    Text = 11,
    Subtitle = 12,
}

/// <summary>
/// Setup menu/item access level (AMI Aptio / AMIBCP / AMIBIOS8 / Phoenix / Award).
/// </summary>
public enum SetupAccessLevel
{
    Default = 0,
    User = 1,
    Supervisor = 2,
    Oem = 3,
    Hidden = 4,
}

/// <summary>
/// Effective visibility and editability state of a setup form or question.
/// </summary>
[Flags]
public enum SetupVisibility
{
    Normal = 0,
    Suppressed = 1 << 0,
    GrayedOut = 1 << 1,
    Disabled = 1 << 2,
    ShowOnly = 1 << 3,
    HiddenByFirmwareCode = 1 << 4,
    OrphanedForm = 1 << 5,
}

/// <summary>
/// Backing variable storage reference for a setup question:
/// either a UEFI NVRAM VarStore (Guid + Name + ByteOffset + BitWidth) or a Legacy CMOS/NVRAM token
/// (Award _ITEM.BIN CMOS offset/bitmask, AMIBIOS8 token, Phoenix BCPNV token).
/// </summary>
public sealed class SetupVarRef
{
    public bool IsLegacyCmos { get; init; }
    public ushort VarStoreId { get; init; }
    public string VarStoreName { get; init; } = "";
    public Guid? VarStoreGuid { get; init; }
    public int ByteOffset { get; init; }
    public int BitWidth { get; init; } = 8;
    public byte? CmosBitMask { get; init; }
    public byte? CmosBitShift { get; init; }
    public ushort? LegacyTokenId { get; init; }

    /// <summary>
    /// Generates a copy-pasteable `setup_var_cv` command for zero-flash runtime unlocking via modGRUBShell / setup_var.efi.
    /// </summary>
    public string? FormatSetupVarCommand(ulong targetValue)
    {
        if (IsLegacyCmos || string.IsNullOrWhiteSpace(VarStoreName)) return null;
        int byteWidth = Math.Max(1, (BitWidth + 7) / 8);
        return $"setup_var_cv {VarStoreName}:0x{ByteOffset:X} 0x{byteWidth:X} 0x{targetValue:X}";
    }

    /// <summary>
    /// Generates concise RU.efi navigation instructions for runtime NVRAM editing.
    /// </summary>
    public string? FormatRuEfiHint(ulong targetValue)
    {
        if (IsLegacyCmos || string.IsNullOrWhiteSpace(VarStoreName)) return null;
        return $"RU.efi: Alt+= -> {VarStoreName} -> Offset 0x{ByteOffset:X} -> Value 0x{targetValue:X} -> Ctrl+W";
    }
}

/// <summary>
/// A single selectable choice within a OneOf / Enum setup question.
/// </summary>
public sealed class SetupOption
{
    public string Text { get; set; } = "";
    public ushort StringId { get; init; }
    public long Value { get; set; }
    public bool IsOptimalDefault { get; set; }
    public bool IsFailsafeDefault { get; set; }
    public int ValueOffset { get; init; } = -1;
    public int ValueSize { get; init; }
    public object? EngineTag { get; set; }
}

/// <summary>
/// Describes a suppression / gray-out / disable condition attached to one or more setup items.
/// </summary>
public sealed class SetupSuppression
{
    public int Index { get; init; }
    public SetupVisibility Effect { get; init; } = SetupVisibility.Suppressed;
    public int StartOffset { get; init; } = -1;
    public int EndOffset { get; init; } = -1;
    public bool Active { get; set; } = true;
    public bool CanToggle { get; init; }
    public string ConditionSummary { get; init; } = "";
    public List<ushort> ReferencedQuestionIds { get; } = new();
    public object? EngineTag { get; set; }
}

/// <summary>
/// Unified setup question/option record shared across UEFI IFR and Legacy BIOS setup tables.
/// </summary>
public sealed class SetupQuestion
{
    public string Id { get; init; } = "";
    public ushort QuestionId { get; init; }
    public SetupQuestionKind Kind { get; init; }
    public string Name { get; set; } = "";
    public string Help { get; set; } = "";
    public ushort PromptStringId { get; init; }
    public ushort HelpStringId { get; init; }
    public SetupVarRef? VarRef { get; init; }
    public SetupAccessLevel AccessLevel { get; set; } = SetupAccessLevel.Default;
    public SetupVisibility Visibility { get; set; } = SetupVisibility.Normal;
    public long? OptimalDefault { get; set; }
    public long? FailsafeDefault { get; set; }
    public long? MinValue { get; set; }
    public long? MaxValue { get; set; }
    public long? Step { get; set; }
    public ushort? TargetFormId { get; init; }
    public int BinaryOffset { get; init; } = -1;
    public List<SetupOption> Options { get; } = new();
    public List<SetupSuppression> Suppressions { get; } = new();
    public SetupForm? ParentForm { get; set; }
    public object? EngineTag { get; set; }

    // ---- Evaluated visibility (additive; as-shipped defaults snapshot, no runtime NVRAM) -----------------
    // These never replace the static recipe-facing Visibility/Suppressions fields above. They are the
    // tri-state evaluation of each SuppressIf / GrayOutIf / DisableIf scope against the default values
    // (CondEval/CondVisibility): true = the scope holds now, false = does not hold, "uncertain" = the
    // condition cannot be decided from the image (references a runtime/string question, etc.).
    /// <summary>True when a SuppressIf scope evaluates true against the as-shipped defaults.</summary>
    public bool EvalSuppressedNow { get; set; }
    /// <summary>True when a GrayOutIf scope evaluates true against the as-shipped defaults (own or inherited from a menu link's target form).</summary>
    public bool EvalGrayedNow { get; set; }
    /// <summary>True when a DisableIf scope evaluates true at setup start.</summary>
    public bool EvalDisabledAtBoot { get; set; }
    /// <summary>True when a submenu link inherits its target form's suppression.</summary>
    public bool EvalLinkHidden { get; set; }
    /// <summary>True when the SetupData access flags hide the item (control+0x1C bit 0 clear).</summary>
    public bool EvalAccessHidden { get; set; }
    /// <summary>True when at least one scope evaluates Unknown — "cannot tell from this image".</summary>
    public bool EvalUncertain { get; set; }
    /// <summary>One-line evaluated state, e.g. "hidden (suppressIf; uncertain)". Empty when never evaluated.</summary>
    public string EvalSummary { get; set; } = "";
    /// <summary>Evaluated reason text, e.g. "Hidden while: when 'Ai Overclock Tuner' is one of ['Auto']".</summary>
    public string EvalWhy { get; set; } = "";
}

/// <summary>
/// A setup screen / menu page containing questions and submenu references.
/// </summary>
public sealed class SetupForm
{
    public ushort FormId { get; init; }
    public ushort TitleStringId { get; init; }
    public string Title { get; set; } = "";
    public Guid? FormSetGuid { get; init; }
    public string? SourceModule { get; init; }
    public SetupAccessLevel AccessLevel { get; set; } = SetupAccessLevel.Default;
    public SetupVisibility Visibility { get; set; } = SetupVisibility.Normal;
    public List<SetupQuestion> Questions { get; } = new();
    public List<ushort> ReferencedByFormIds { get; } = new();
    public object? EngineTag { get; set; }

    // ---- Evaluated visibility (additive; as-shipped defaults snapshot) -----------------------------------
    public bool EvalSuppressedNow { get; set; }
    public bool EvalGrayedNow { get; set; }
    public bool EvalDisabledAtBoot { get; set; }
    public bool EvalUncertain { get; set; }
    public string EvalSummary { get; set; } = "";
    public string EvalWhy { get; set; } = "";
}

/// <summary>
/// Top-level setup tab / menu entry (e.g., AMITSE menu table, Insyde tabs, Award pages, Phoenix Major Offset Jump Table).
/// </summary>
public sealed class SetupMenuEntry
{
    public int EntryOffset { get; init; } = -1;
    public ushort FormId { get; set; }
    public string Title { get; set; } = "";
    public bool IsVisible { get; set; } = true;

    // ---- Root-menu provenance (additive; filled by the AMITSE/$SPF root-menu builder) --------------------
    /// <summary>Form-set GUID of the page behind this tab (AMITSE 32-byte records / $SPF form-set table).</summary>
    public Guid? FormSetGuid { get; init; }
    /// <summary>How the entry was derived: page-list / order-list / setupdata-order / guid-list-order / form-set-package-order / legacy / excluded.</summary>
    public string Source { get; init; } = "";
    /// <summary>Host module GUID the entry was read from (AMITSE B1DA0ADF or EsaFull A2DF5376), empty for $SPF/package-order entries.</summary>
    public Guid ModuleGuid { get; init; }
    /// <summary>Index of the decoded host payload/section the entry lives in (-1 when not applicable).</summary>
    public int SectionIndex { get; init; } = -1;
    /// <summary>
    /// True when <see cref="EntryOffset"/> indexes the undecoded AMITSE blob handed to the model (legacy scan), so
    /// <c>SetMenuEntryFormId</c> can patch it in place. False for entries derived from a decoded/LZMA-compressed
    /// AMITSE PE payload or a $SPF table (their offsets are into the decoded payload, not the editable blob).
    /// </summary>
    public bool CanWriteFormId { get; init; } = true;
}

/// <summary>
/// Recorded user modification against a setup model (for changelog, undo/redo, and dual-sync write-back).
/// </summary>
public sealed class SetupEdit
{
    public string TargetId { get; init; } = "";
    public string PropertyName { get; init; } = "";
    public string OldValue { get; init; } = "";
    public string NewValue { get; init; } = "";
    public string Description { get; init; } = "";
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Universal setup editor contract implemented by AMI Aptio, InsydeH2O, Phoenix SCT,
/// Legacy AMIBIOS8 (1B/21), Award (_ITEM.BIN), and Phoenix Legacy (TEMPLAT/STRINGS).
/// </summary>
public interface ISetupModel
{
    FirmwareFamily Family { get; }
    string SourceDescription { get; }
    IReadOnlyList<SetupMenuEntry> MenuEntries { get; }
    IReadOnlyList<SetupForm> Forms { get; }
    IReadOnlyList<SetupQuestion> AllQuestions { get; }
    IReadOnlyList<SetupSuppression> Suppressions { get; }
    IReadOnlyList<SetupEdit> PendingEdits { get; }
    IReadOnlyList<string> Diagnostics { get; }

    bool CanEditDefaults { get; }
    bool CanToggleVisibility { get; }
    bool CanRenameStrings { get; }
    bool SupportsDualSyncDefaults { get; }

    bool SetOptimalDefault(SetupQuestion question, long newValue, out string message);
    bool SetFailsafeDefault(SetupQuestion question, long newValue, out string message);
    bool SetAccessLevel(SetupQuestion question, SetupAccessLevel level, out string message);
    bool SetSuppressionActive(SetupSuppression suppression, bool active, out string message);
    bool RenameString(ushort stringId, string newText, out string message);
    bool UndoLastEdit();

    /// <summary>Exports `setup_var_cv` / `RU.efi` commands for a question (or null if unsupported, e.g., legacy CMOS).</summary>
    string? ExportRuntimeCommand(SetupQuestion question, long targetValue);
}
