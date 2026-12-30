using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Engines.Legacy.AmiLegacy;

/// <summary>
/// Unified <see cref="ISetupModel"/> for AMIBIOS8 (and AMIBIOS6) Setup tables inside Module 0x1B (SLAB)
/// and localized string pools inside Module 0x21 (real `"GNAL"` language packs and `"AMIL"` tables).
/// Mirrors AMIBCP 3.x capabilities: viewing/toggling Show/Hide &amp; Access Level flags, editing Optimal/Failsafe
/// defaults, renaming strings in-place, and full undo support.
/// </summary>
public sealed class AmiLegacySetupModel : ISetupModel
{
    public const string SetupTableMagic = "AMIS"; // Synthetic/structured AMIBIOS8 Setup control table marker
    public const string StringPoolMagic = "AMIL"; // Synthetic/structured Language 0x21 string table marker
    public const string RealGnalMagic = "GNAL";   // Real AMIBIOS8 Core 8.00 Module 0x21 ("LANG" LE) marker

    private readonly byte[] _buffer1B;
    private readonly byte[]? _buffer21;
    private readonly Dictionary<ushort, StringSlot> _strings = new();
    private readonly List<SetupMenuEntry> _menuEntries = new();
    private readonly List<SetupForm> _forms = new();
    private readonly List<SetupQuestion> _allQuestions = new();
    private readonly List<SetupSuppression> _suppressions = new();
    private readonly List<SetupEdit> _pendingEdits = new();
    private readonly List<string> _diagnostics = new();
    private readonly List<Ami8SetupRecord> _records = new();
    private readonly Stack<Action> _undoStack = new();

    private bool _dirty1B;
    private bool _dirty21;

    private sealed class StringSlot
    {
        public ushort StringId { get; init; }
        public int Offset { get; init; }
        public int MaxByteLength { get; init; }
        public string Text { get; set; } = "";
    }

    private sealed class QuestionBinaryBinding
    {
        public int RecordOffset { get; init; }
        public int FlagsOffset { get; init; }
        public int OptimalOffset { get; init; }
        public int FailsafeOffset { get; init; }
        public bool IsRealEnumItem { get; init; }
        /// <summary>True for BOTH real 0x1B descriptor shapes (inline enum + choice/numeric) decoded by ParseRealCore8SetupItems.</summary>
        public bool IsRealRecord { get; init; }
    }

    public AmiLegacySetupModel(FirmwareFamily family, byte[] module1B, byte[]? module21, string sourceDesc)
    {
        Family = family;
        SourceDescription = sourceDesc;
        _buffer1B = (byte[])module1B.Clone();
        _buffer21 = module21 != null ? (byte[])module21.Clone() : null;

        if (_buffer21 != null)
            ParseStringPool21(_buffer21);
        ParseSetupTable1B(_buffer1B);
    }

    public FirmwareFamily Family { get; }
    public string SourceDescription { get; }
    public IReadOnlyList<SetupMenuEntry> MenuEntries => _menuEntries;
    public IReadOnlyList<SetupForm> Forms => _forms;
    public IReadOnlyList<SetupQuestion> AllQuestions => _allQuestions;
    public IReadOnlyList<SetupSuppression> Suppressions => _suppressions;
    public IReadOnlyList<SetupEdit> PendingEdits => _pendingEdits;
    public IReadOnlyList<string> Diagnostics => _diagnostics;

    /// <summary>Every decoded AMIBIOS8 Module 0x1B setup descriptor (inline enum + choice/numeric records).</summary>
    public IReadOnlyList<Ami8SetupRecord> SetupRecords => _records;

    public int EnumRecordCount => _records.Count(r => r.RecordKind == Ami8SetupRecordKind.Enum);
    public int NumericRecordCount => _records.Count(r => r.RecordKind != Ami8SetupRecordKind.Enum);

    public bool CanEditDefaults => _allQuestions.Any(q => q.EngineTag is QuestionBinaryBinding b && b.OptimalOffset >= 0);
    public bool CanToggleVisibility => _allQuestions.Any(q =>
        q.EngineTag is QuestionBinaryBinding b && b.FlagsOffset >= 0 && !(b.IsRealRecord && !b.IsRealEnumItem));
    public bool CanRenameStrings => _strings.Count > 0 && _buffer21 != null;
    public bool SupportsDualSyncDefaults => false;

    public bool Has1BEdits => _dirty1B;
    public bool Has21Edits => _dirty21;
    public int StringCount => _strings.Count;

    public byte[] GetUpdated1B() => (byte[])_buffer1B.Clone();
    public byte[]? GetUpdated21() => _buffer21 != null ? (byte[])_buffer21.Clone() : null;

    public string ResolveString(ushort id, string fallback = "") =>
        _strings.TryGetValue(id, out var slot) ? slot.Text : fallback;

    public bool SetOptimalDefault(SetupQuestion question, long newValue, out string message)
    {
        if (question.EngineTag is not QuestionBinaryBinding b || b.OptimalOffset < 0)
        {
            message = "Question has no editable AMIBIOS8 1B Optimal Default binding.";
            return false;
        }
        if (question.MinValue.HasValue && newValue < question.MinValue.Value ||
            question.MaxValue.HasValue && newValue > question.MaxValue.Value)
        {
            message = $"Value {newValue} is out of allowed range [{question.MinValue}..{question.MaxValue}].";
            return false;
        }

        long oldVal = question.OptimalDefault ?? _buffer1B[b.OptimalOffset];
        byte oldByte = _buffer1B[b.OptimalOffset];
        byte newByte = unchecked((byte)newValue);

        _buffer1B[b.OptimalOffset] = newByte;
        question.OptimalDefault = newValue;
        UpdateOptionFlags(question);
        _dirty1B = true;

        var edit = new SetupEdit
        {
            TargetId = question.Id,
            PropertyName = nameof(SetupQuestion.OptimalDefault),
            OldValue = oldVal.ToString(),
            NewValue = newValue.ToString(),
            Description = $"AMIBIOS8 Optimal Default for '{question.Name}': {oldVal} -> {newValue}",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            _buffer1B[b.OptimalOffset] = oldByte;
            question.OptimalDefault = oldVal;
            UpdateOptionFlags(question);
        });

        message = edit.Description;
        return true;
    }

    public bool SetFailsafeDefault(SetupQuestion question, long newValue, out string message)
    {
        if (question.EngineTag is not QuestionBinaryBinding b || b.FailsafeOffset < 0)
        {
            message = "Question has no editable AMIBIOS8 1B Failsafe Default binding.";
            return false;
        }
        if (question.MinValue.HasValue && newValue < question.MinValue.Value ||
            question.MaxValue.HasValue && newValue > question.MaxValue.Value)
        {
            message = $"Value {newValue} is out of allowed range [{question.MinValue}..{question.MaxValue}].";
            return false;
        }

        long oldVal = question.FailsafeDefault ?? _buffer1B[b.FailsafeOffset];
        byte oldByte = _buffer1B[b.FailsafeOffset];
        byte newByte = unchecked((byte)newValue);

        _buffer1B[b.FailsafeOffset] = newByte;
        question.FailsafeDefault = newValue;
        UpdateOptionFlags(question);
        _dirty1B = true;

        var edit = new SetupEdit
        {
            TargetId = question.Id,
            PropertyName = nameof(SetupQuestion.FailsafeDefault),
            OldValue = oldVal.ToString(),
            NewValue = newValue.ToString(),
            Description = $"AMIBIOS8 Failsafe Default for '{question.Name}': {oldVal} -> {newValue}",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            _buffer1B[b.FailsafeOffset] = oldByte;
            question.FailsafeDefault = oldVal;
            UpdateOptionFlags(question);
        });

        message = edit.Description;
        return true;
    }

    public bool SetAccessLevel(SetupQuestion question, SetupAccessLevel level, out string message)
    {
        if (question.EngineTag is not QuestionBinaryBinding b || b.FlagsOffset < 0)
        {
            message = "Question has no editable AMIBIOS8 1B visibility binding.";
            return false;
        }

        if (b.IsRealEnumItem)
        {
            // Real AMIBIOS8 Module 0x1B record: cfg bit 7 (0x80) is the always-set "present in Setup" flag
            // (0x81/0x82/0x83 on every inline-enum record, 0xC0-0xC5 on choice/numeric records) — it is NOT a
            // hide bit, so it is never cleared here. Visibility is controlled by the SLAB menu tree; only the
            // cfg low-nibble access tier (1 = User, 2 = Supervisor, 3 = OEM) is editable.
            if (level == SetupAccessLevel.Hidden)
            {
                message = $"AMIBIOS8 Module 0x1B record '{question.Name}' has no hide bit: cfg bit 7 (0x80) marks the record " +
                          "as present in Setup and is set on every decoded record (it is not a visibility flag). Item " +
                          "visibility is controlled by the SLAB menu tree, not by this descriptor.";
                return false;
            }

            byte oldCfg = _buffer1B[b.FlagsOffset];
            SetupAccessLevel oldTier = AccessLevelFromCfg(oldCfg);
            if (oldTier == level)
            {
                message = $"AMIBIOS8 Module 0x1B record '{question.Name}' is already at access tier {level} (cfg 0x{oldCfg:X2}).";
                return false;
            }

            byte newCfg = CfgForAccessLevel(oldCfg, level);
            _buffer1B[b.FlagsOffset] = newCfg;
            question.AccessLevel = level;
            _dirty1B = true;

            var recEdit = new SetupEdit
            {
                TargetId = question.Id,
                PropertyName = nameof(SetupQuestion.AccessLevel),
                OldValue = oldCfg.ToString("X2"),
                NewValue = newCfg.ToString("X2"),
                Description = $"AMIBIOS8 0x1B record access for '{question.Name}': cfg 0x{oldCfg:X2} -> 0x{newCfg:X2} ({oldTier} -> {level})",
            };
            _pendingEdits.Add(recEdit);
            _undoStack.Push(() =>
            {
                _buffer1B[b.FlagsOffset] = oldCfg;
                question.AccessLevel = oldTier;
            });
            foreach (var r in _records)
                if (r.QuestionId == question.Id) r.Cfg = newCfg;

            message = recEdit.Description;
            return true;
        }

        if (b.IsRealRecord)
        {
            // QC F7: real AMIBIOS8 choice/numeric 0x1B descriptors (cfg high nibble 0xC0 = record class) carry no
            // access tier and no visibility flag. Applying the synthetic AMIS bit layout wrote 0xC1 -> 0xC7 (outside
            // the documented 0xC0..0xC5 class range) and reported success with no effect on reload.
            byte cfgNow = _buffer1B[b.FlagsOffset];
            message = $"AMIBIOS8 Module 0x1B choice/numeric record '{question.Name}' carries no access tier or visibility " +
                      $"flag (cfg 0x{cfgNow:X2}: high nibble 0xC0 is the record class; only the SLAB menu tree controls " +
                      "visibility). Refusing to edit it.";
            return false;
        }

        SetupAccessLevel oldLevel = question.AccessLevel;
        SetupVisibility oldVis = question.Visibility;
        byte oldFlags = _buffer1B[b.FlagsOffset];

        byte newFlags;
        bool show = level != SetupAccessLevel.Hidden;
        {
            byte accessBits = level switch
            {
                SetupAccessLevel.Default => 0x00,
                SetupAccessLevel.User => 0x01,
                SetupAccessLevel.Supervisor => 0x02,
                SetupAccessLevel.Oem => 0x03,
                SetupAccessLevel.Hidden => 0x04,
                _ => 0x01,
            };
            newFlags = (byte)((oldFlags & 0xF0) | (accessBits << 1) | (show ? 0x01 : 0x00));
        }

        _buffer1B[b.FlagsOffset] = newFlags;
        question.AccessLevel = level;
        question.Visibility = show ? (oldVis & ~SetupVisibility.Suppressed) : (oldVis | SetupVisibility.Suppressed);
        foreach (var s in question.Suppressions)
            s.Active = !show;
        _dirty1B = true;

        var edit = new SetupEdit
        {
            TargetId = question.Id,
            PropertyName = nameof(SetupQuestion.AccessLevel),
            OldValue = oldLevel.ToString(),
            NewValue = level.ToString(),
            Description = $"AMIBIOS8 Access/Show for '{question.Name}': {oldLevel} -> {level}",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            _buffer1B[b.FlagsOffset] = oldFlags;
            question.AccessLevel = oldLevel;
            question.Visibility = oldVis;
            foreach (var s in question.Suppressions)
                s.Active = (oldVis & SetupVisibility.Suppressed) != 0;
        });

        message = edit.Description;
        return true;
    }

    public bool SetSuppressionActive(SetupSuppression suppression, bool active, out string message)
    {
        if (suppression.EngineTag is not SetupQuestion q)
        {
            message = "Suppression entry is not linked to an editable AMIBIOS8 setup question.";
            return false;
        }
        return SetAccessLevel(q, active ? SetupAccessLevel.Hidden : SetupAccessLevel.User, out message);
    }

    public bool RenameString(ushort stringId, string newText, out string message)
    {
        if (_buffer21 == null || !_strings.TryGetValue(stringId, out var slot))
        {
            message = $"String ID 0x{stringId:X4} not found in AMIBIOS8 Module 0x21.";
            return false;
        }

        byte[] newBytes = Encoding.ASCII.GetBytes(newText);
        if (newBytes.Length > slot.MaxByteLength)
        {
            message = $"New text length ({newBytes.Length}B) exceeds in-place string slot capacity ({slot.MaxByteLength}B) for 0x{stringId:X4}.";
            return false;
        }

        string oldText = slot.Text;
        byte[] oldSlice = _buffer21.AsSpan(slot.Offset, slot.MaxByteLength).ToArray();

        if (!LegacyBinaryHelpers.WriteAsciiInPlace(_buffer21, slot.Offset, slot.MaxByteLength, newText, 0x00))
        {
            message = $"AMIBIOS8 string slot 0x{stringId:X4} at +0x{slot.Offset:X} ({slot.MaxByteLength}B) cannot hold '{newText}'.";
            return false;
        }
        slot.Text = newText;
        RefreshStringsOnModel(stringId, newText);
        _dirty21 = true;

        var edit = new SetupEdit
        {
            TargetId = $"STR_0x{stringId:X4}",
            PropertyName = "String",
            OldValue = oldText,
            NewValue = newText,
            Description = $"AMIBIOS8 String 0x{stringId:X4}: '{oldText}' -> '{newText}'",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            oldSlice.CopyTo(_buffer21.AsSpan(slot.Offset));
            slot.Text = oldText;
            RefreshStringsOnModel(stringId, oldText);
        });

        message = edit.Description;
        return true;
    }

    public bool UndoLastEdit()
    {
        if (_undoStack.Count == 0) return false;
        _undoStack.Pop().Invoke();
        if (_pendingEdits.Count > 0)
            _pendingEdits.RemoveAt(_pendingEdits.Count - 1);
        return true;
    }

    public string? ExportRuntimeCommand(SetupQuestion question, long targetValue) => null;

    /// <summary>
    /// AMIBIOS8 Module 0x1B cfg byte: bit 7 (0x80) is set on EVERY decoded record (inline enums 0x81/0x82/0x83,
    /// choice/numeric 0xC0..0xC5) — it means "present in Setup", it is NOT a hide bit (research/mined-legacy-unlocks.md
    /// §3.3). The low nibble (1/2/3) is the access tier: 1 = User, 2 = Supervisor, 3 = OEM.
    /// </summary>
    public static SetupAccessLevel AccessLevelFromCfg(byte cfg) => (cfg & 0x03) switch
    {
        0x00 => SetupAccessLevel.Default,
        0x01 => SetupAccessLevel.User,
        0x02 => SetupAccessLevel.Supervisor,
        _ => SetupAccessLevel.Oem,
    };

    /// <summary>Returns <paramref name="cfg"/> with only the low two access-tier bits replaced (bit 7 / bit 6 untouched).</summary>
    public static byte CfgForAccessLevel(byte cfg, SetupAccessLevel level)
    {
        byte tier = level switch
        {
            SetupAccessLevel.Default => 0x00,
            SetupAccessLevel.User => 0x01,
            SetupAccessLevel.Supervisor => 0x02,
            SetupAccessLevel.Oem => 0x03,
            _ => 0x01,
        };
        return (byte)((cfg & 0xFC) | tier);
    }

    /// <summary>
    /// QC F8: true when <paramref name="cfg"/> keeps a decoded AMIBIOS8 Module 0x1B record inside the documented shape
    /// the parser accepts (inline enum: bit 7 set + low nibble 1..3; choice/numeric: 0xC0..0xC5). Other bit-7-set
    /// bytes (0x8F, 0x81 on a choice/numeric record, …) make the record disappear from Setup on reload.
    /// </summary>
    public static bool IsCfgValidForRecord(Ami8SetupRecordKind kind, byte cfg) =>
        kind == Ami8SetupRecordKind.Enum
            ? (cfg & 0x80) != 0 && (cfg & 0x0F) is >= 1 and <= 3
            : (cfg & 0xF0) == 0xC0 && (cfg & 0x0F) <= 0x05;

    /// <summary>Human-readable cfg shape requirement for a decoded 0x1B record kind.</summary>
    public static string DescribeCfgShapeRequirement(Ami8SetupRecordKind kind) =>
        kind == Ami8SetupRecordKind.Enum
            ? "inline-enum records need cfg 0x81/0x82/0x83 (bit 7 set, low nibble 1..3)"
            : "choice/numeric records need cfg 0xC0..0xC5 (high nibble 0xC, low nibble 0..5)";

    public Ami8SetupRecord? FindRecord(string questionId) =>
        _records.FirstOrDefault(r => string.Equals(r.QuestionId, questionId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Writes a raw AMIBIOS8 Module 0x1B cfg byte for one decoded record (length-preserving, undoable).
    /// Refuses to clear bit 7 (the always-set "present" flag) unless <paramref name="allowClearPresentBit"/> is set.
    /// </summary>
    public bool SetRecordCfg(string questionId, byte newCfg, out string message, bool allowClearPresentBit = false)
    {
        var record = FindRecord(questionId);
        if (record == null)
        {
            message = $"AMIBIOS8 Module 0x1B record '{questionId}' not found.";
            return false;
        }

        byte oldCfg = _buffer1B[record.CfgOffset];
        if (oldCfg == newCfg)
        {
            message = $"AMIBIOS8 0x1B record '{record.Prompt}' cfg already 0x{oldCfg:X2}.";
            return false;
        }
        if ((oldCfg & 0x80) != 0 && (newCfg & 0x80) == 0 && !allowClearPresentBit)
        {
            message = $"Refusing to clear cfg bit 7 on AMIBIOS8 0x1B record '{record.Prompt}' (0x{oldCfg:X2} -> 0x{newCfg:X2}): " +
                      "bit 7 is the always-set 'present in Setup' flag on every decoded record, not a hide bit.";
            return false;
        }
        if (!IsCfgValidForRecord(record.RecordKind, newCfg))
        {
            string kind = record.RecordKind == Ami8SetupRecordKind.Enum ? "inline-enum" : "choice/numeric";
            message = $"Refusing cfg 0x{newCfg:X2} for AMIBIOS8 0x1B {kind} record '{record.Prompt}' " +
                      $"(0x{oldCfg:X2} -> 0x{newCfg:X2}): {DescribeCfgShapeRequirement(record.RecordKind)}.";
            return false;
        }

        _buffer1B[record.CfgOffset] = newCfg;
        record.Cfg = newCfg;
        _dirty1B = true;

        var q = _allQuestions.FirstOrDefault(x => x.Id == record.QuestionId);
        SetupAccessLevel oldTier = q?.AccessLevel ?? SetupAccessLevel.Default;
        SetupAccessLevel newTier = AccessLevelFromCfg(newCfg);
        if (q != null) q.AccessLevel = newTier;

        var edit = new SetupEdit
        {
            TargetId = record.QuestionId,
            PropertyName = "Cfg",
            OldValue = oldCfg.ToString("X2"),
            NewValue = newCfg.ToString("X2"),
            Description = $"AMIBIOS8 0x1B record '{record.Prompt}' cfg 0x{oldCfg:X2} -> 0x{newCfg:X2}",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            _buffer1B[record.CfgOffset] = oldCfg;
            record.Cfg = oldCfg;
            if (q != null) q.AccessLevel = oldTier;
        });

        message = edit.Description;
        return true;
    }

    private void RefreshStringsOnModel(ushort stringId, string newText)
    {
        foreach (var f in _forms)
            if (f.TitleStringId == stringId) f.Title = newText;
        foreach (var m in _menuEntries)
        {
            var form = _forms.FirstOrDefault(f => f.FormId == m.FormId);
            if (form != null && form.TitleStringId == stringId) m.Title = newText;
        }
        foreach (var q in _allQuestions)
        {
            if (q.PromptStringId == stringId) q.Name = newText;
            if (q.HelpStringId == stringId) q.Help = newText;
            foreach (var opt in q.Options)
                if (opt.StringId == stringId) opt.Text = newText;
        }
    }

    private static void UpdateOptionFlags(SetupQuestion q)
    {
        foreach (var opt in q.Options)
        {
            opt.IsOptimalDefault = q.OptimalDefault.HasValue && opt.Value == q.OptimalDefault.Value;
            opt.IsFailsafeDefault = q.FailsafeDefault.HasValue && opt.Value == q.FailsafeDefault.Value;
        }
    }

    /// <summary>
    /// Parses Module 0x21 Language/Strings table:
    /// 1. Real AMIBIOS8 `"GNAL"` (`47 4E 41 4C`) language pack (`+0x18` uint16 offset table -> NUL-terminated ASCII strings)
    /// 2. Structured `"AMIL"` table (synthetic tests)
    /// 3. Generic NUL-terminated ASCII fallback scan
    /// </summary>
    private void ParseStringPool21(byte[] buf)
    {
        // 1. Real AMIBIOS8 "GNAL" language table (verified on ASUS X48 P5E3 & X58 Rampage II/III)
        int gnalOff = LegacyBinaryHelpers.IndexOfAscii(buf, RealGnalMagic);
        if (gnalOff >= 0 && gnalOff + 0x18 <= buf.Length)
        {
            // GNAL header layout (verified on ASUS X58 Rampage II/III, P6T, P45 P5Q, X38 P5E3):
            //   +0x00 "GNAL" (4B) | +0x04 language code ('SU' etc.) | +0x08 u32 0x18 (offset-table base)
            //   +0x18 u16[] string offsets — EACH OFFSET IS RELATIVE TO THE TABLE BASE (+0x18), not to the magic:
            //          string address = gnalOff + 0x18 + entry
            //   Reading `gnalOff + entry` shifts every string 0x18 bytes early (the old "ess a key" truncation).
            int tableBase = gnalOff + 0x18;
            int firstDataRel = int.MaxValue;
            int maxEntries = Math.Min(8192, (buf.Length - tableBase) / 2);

            for (int i = 0; i < maxEntries; i++)
            {
                int rel = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(tableBase + i * 2, 2));
                if (rel == 0) continue;
                int abs = tableBase + rel;
                if (abs < tableBase + 2 || abs >= buf.Length) break;
                if (rel < firstDataRel) firstDataRel = rel;
                // The offset table ends where the next entry would run into the string pool
                // (pool start = tableBase + smallest entry); the last entries are real strings.
                if (tableBase + (i + 1) * 2 > tableBase + firstDataRel) break;
            }

            if (firstDataRel < int.MaxValue)
            {
                int poolStart = tableBase + firstDataRel;
                int entryCount = firstDataRel / 2;
                int parsed = 0;
                for (int i = 0; i < entryCount && i < 0xFFFF; i++)
                {
                    int rel = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(tableBase + i * 2, 2));
                    if (rel == 0) continue;
                    int abs = tableBase + rel;
                    if (abs < poolStart || abs >= buf.Length) continue;

                    int end = abs;
                    while (end < buf.Length && buf[end] != 0) end++;
                    if (end == abs) continue;

                    // Validate mostly printable ASCII (allow CR/LF/TAB)
                    bool ok = true;
                    for (int p = abs; p < end; p++)
                    {
                        byte ch = buf[p];
                        if (ch < 0x20 && ch != 0x09 && ch != 0x0A && ch != 0x0D || ch > 0x7E)
                        {
                            ok = false;
                            break;
                        }
                    }
                    if (!ok) continue;

                    string text = Encoding.ASCII.GetString(buf, abs, end - abs);
                    ushort tokenId = (ushort)i;
                    _strings[tokenId] = new StringSlot
                    {
                        StringId = tokenId,
                        Offset = abs,
                        MaxByteLength = end - abs, // Strict in-place length safety on real GNAL pools
                        Text = text,
                    };
                    parsed++;
                }

                if (parsed >= 16)
                {
                    _diagnostics.Add($"Parsed {parsed} real AMIBIOS8 'GNAL' strings from Module 0x21 (@0x{gnalOff:X}).");
                    return;
                }
                _strings.Clear();
            }

            // GNAL fallback: sequential NUL-terminated ASCII strings after offset table
            ParseSequentialAsciiStrings(buf, Math.Min(buf.Length, gnalOff + 0x20));
            if (_strings.Count > 0)
            {
                _diagnostics.Add($"Scanned {_strings.Count} strings from real AMIBIOS8 'GNAL' Module 0x21.");
                return;
            }
        }

        // 2. Structured AMIL table
        int magicOff = LegacyBinaryHelpers.IndexOfAscii(buf, StringPoolMagic);
        if (magicOff >= 0 && magicOff + 8 <= buf.Length)
        {
            ushort count = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(magicOff + 4, 2));
            int tableOff = magicOff + 6;
            if (count > 0 && tableOff + count * 2 <= buf.Length)
            {
                for (ushort i = 0; i < count; i++)
                {
                    int strRel = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(tableOff + i * 2, 2));
                    int absOff = magicOff + strRel;
                    if (absOff >= buf.Length) continue;

                    int end = absOff;
                    while (end < buf.Length && buf[end] != 0) end++;
                    int nextStart = i + 1 < count
                        ? magicOff + BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(tableOff + (i + 1) * 2, 2))
                        : buf.Length;
                    // QC F14: a malformed / truncated offset table can point the next entry past the end of the buffer
                    // (which used to make MaxByteLength exceed it). Ignore out-of-range offsets and clamp to the buffer.
                    if (nextStart > buf.Length) nextStart = end + 1;
                    int maxLen = Math.Min(Math.Max(end - absOff, Math.Max(0, nextStart - absOff - 1)), buf.Length - absOff);

                    string text = Encoding.ASCII.GetString(buf, absOff, end - absOff);
                    _strings[(ushort)(i + 1)] = new StringSlot
                    {
                        StringId = (ushort)(i + 1),
                        Offset = absOff,
                        MaxByteLength = maxLen,
                        Text = text,
                    };
                }
                _diagnostics.Add($"Parsed {_strings.Count} AMIBIOS8 strings from Module 0x21 (AMIL table at 0x{magicOff:X}).");
                return;
            }
        }

        // 3. Generic sequential ASCII scan
        ParseSequentialAsciiStrings(buf, 0);
        if (_strings.Count > 0)
            _diagnostics.Add($"Scanned {_strings.Count} ASCII strings from Module 0x21.");
    }

    private void ParseSequentialAsciiStrings(byte[] buf, int startPos)
    {
        ushort id = 1;
        int pos = startPos;
        while (pos < buf.Length && id < 4096)
        {
            if (buf[pos] < 0x20 || buf[pos] > 0x7E)
            {
                pos++;
                continue;
            }
            int start = pos;
            while (pos < buf.Length && buf[pos] >= 0x20 && buf[pos] <= 0x7E) pos++;
            if (pos < buf.Length && buf[pos] == 0 && pos - start >= 2)
            {
                string s = Encoding.ASCII.GetString(buf, start, pos - start);
                _strings[id] = new StringSlot
                {
                    StringId = id,
                    Offset = start,
                    MaxByteLength = pos - start,
                    Text = s,
                };
                id++;
            }
            pos++;
        }
    }

    private void ParseSetupTable1B(byte[] buf)
    {
        int off = LegacyBinaryHelpers.IndexOfAscii(buf, SetupTableMagic);
        if (off >= 0 && off + 8 <= buf.Length)
        {
            ParseStructuredAmisTable(buf, off);
            return;
        }

        // Real AMIBIOS8 Core 8.00 Module 0x1B Setup enum items:
        // Pattern documented in gasseluk X58 / AMIBIOS8 research:
        //   0x01 | Token (u16 LE) | CmosIndexMask (u16 LE) | Cfg (u8) | Help (3B) | Label[0] (u16 LE) | Label[1] (u16 LE)
        // Cross-referenced against Module 0x21 'GNAL' string dictionary.
        if (_strings.Count > 0)
        {
            ParseRealCore8SetupItems(buf);
            return;
        }

        _diagnostics.Add("No structured AMIBIOS8 Setup control table located in Module 0x1B.");
    }

    /// <summary>
    /// Decodes the two AMIBIOS8 Module 0x1B setup descriptor shapes against the Module 0x21 GNAL dictionary
    /// (format verified on X58 Rampage II/III, P6T, Sabertooth; P45 P5Q; X38 P5E3):
    /// <code>
    ///   A. inline-option (enum):  01 | prompt uid u16 | cmos token u16 | cfg u8 | 02 | help uid u16 | nopts u8 | opt uid u16 * nopts
    ///   B. choice / numeric:      01 | prompt uid u16 | cmos token u16 | cfg u8 | 00 | aux uid u16      | extra u16
    /// </code>
    /// The old decoder read `token = u16@+1` (really the prompt uid), `label0/label1 = u16@+9/+11` (really nopts + the
    /// first option bytes) and required one of two labels to be one of 8 fixed words, so it could never match a real
    /// record (0 items on every ROM). cfg bit 7 (0x80) is set on every decoded record — it is NOT a hide bit; the low
    /// nibble carries the access tier (see <see cref="AccessLevelFromCfg"/>).
    /// </summary>
    private void ParseRealCore8SetupItems(byte[] buf)
    {
        var defaultForm = new SetupForm
        {
            FormId = 1,
            Title = "AMIBIOS8 Setup Items (Module 0x1B / GNAL)",
            SourceModule = "AMI8 Module 0x1B",
        };

        int enumCount = 0;
        int numericCount = 0;
        int pos = 0;

        while (pos + 11 <= buf.Length && _allQuestions.Count < 1024)
        {
            if (buf[pos] != 0x01) { pos++; continue; }

            ushort promptUid = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(pos + 1, 2));
            ushort cmosToken = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(pos + 3, 2));
            byte cfg = buf[pos + 5];
            byte sub = buf[pos + 6];

            if (!TryResolveGnal(promptUid, 90, out string promptText) || promptText.Length < 2)
            {
                pos++;
                continue;
            }

            // A. Inline-option (enum) record — help uid resolves (<= 400 chars), 2..24 option uids, all resolving (<= 60 chars).
            // QC F4: real inline-enum descriptors always carry cfg bit 7 (0x80 = "present in Setup": 0x81/0x82/0x83).
            // Without that check any 0x02 sub-opcode byte sequence whose short UIDs happen to resolve in GNAL was
            // accepted as a setup item (e.g. cfg 0x02/0x03 bytes inside string tables), producing bogus records that the
            // unlock recipes then patched. Require bit 7 and reject everything else.
            if (sub == 0x02 && (cfg & 0x80) != 0 && (cfg & 0x0F) is >= 1 and <= 3 && pos + 12 <= buf.Length)
            {
                ushort helpUid = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(pos + 7, 2));
                int nopts = buf[pos + 9];
                if (nopts is >= 2 and <= 24 && pos + 10 + 2 * nopts <= buf.Length &&
                    TryResolveGnal(helpUid, 400, out string helpText))
                {
                    var optUids = new ushort[nopts];
                    var optTexts = new string[nopts];
                    bool optsOk = true;
                    for (int k = 0; k < nopts; k++)
                    {
                        optUids[k] = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(pos + 10 + 2 * k, 2));
                        if (!TryResolveGnal(optUids[k], 60, out string optText)) { optsOk = false; break; }
                        optTexts[k] = CleanGnalText(optText);
                    }

                    if (optsOk)
                    {
                        string qid = $"AMI8_{pos:X5}";
                        var q = new SetupQuestion
                        {
                            Id = qid,
                            QuestionId = promptUid,
                            Kind = SetupQuestionKind.OneOf,
                            Name = CleanGnalText(promptText),
                            Help = CleanGnalText(helpText),
                            PromptStringId = promptUid,
                            HelpStringId = helpUid,
                            AccessLevel = AccessLevelFromCfg(cfg),
                            Visibility = SetupVisibility.Normal,
                            MinValue = 0,
                            MaxValue = nopts - 1,
                            Step = 1,
                            BinaryOffset = pos,
                            ParentForm = defaultForm,
                            VarRef = new SetupVarRef
                            {
                                IsLegacyCmos = true,
                                VarStoreName = "CMOS",
                                ByteOffset = (byte)(cmosToken & 0xFF),
                                CmosBitMask = (byte)((cmosToken >> 8) & 0xFF),
                                LegacyTokenId = promptUid,
                                BitWidth = CountBits((byte)((cmosToken >> 8) & 0xFF)),
                            },
                            EngineTag = new QuestionBinaryBinding
                            {
                                RecordOffset = pos,
                                FlagsOffset = pos + 5,
                                OptimalOffset = -1,
                                FailsafeOffset = -1,
                                IsRealEnumItem = true,
                                IsRealRecord = true,
                            },
                        };
                        for (int k = 0; k < nopts; k++)
                            q.Options.Add(new SetupOption { StringId = optUids[k], Text = optTexts[k], Value = k });

                        defaultForm.Questions.Add(q);
                        _allQuestions.Add(q);
                        _records.Add(new Ami8SetupRecord
                        {
                            QuestionId = qid,
                            RecordKind = Ami8SetupRecordKind.Enum,
                            RecordOffset = pos,
                            RecordLength = 10 + 2 * nopts,
                            PromptUid = promptUid,
                            CmosToken = cmosToken,
                            Cfg = cfg,
                            CfgOffset = pos + 5,
                            OptionCount = nopts,
                            Prompt = CleanGnalText(promptText),
                        });
                        enumCount++;
                        pos += 10 + 2 * nopts;
                        continue;
                    }
                }
            }

            // B. Choice / external-list (numeric) record — cfg high nibble 0xC0, sub 0x00, aux uid resolves (<= 400 chars).
            if (sub == 0x00 && (cfg & 0xF0) == 0xC0 && pos + 11 <= buf.Length)
            {
                ushort auxUid = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(pos + 7, 2));
                ushort extra = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(pos + 9, 2));
                if (TryResolveGnal(auxUid, 400, out string auxText))
                {
                    string qid = $"AMI8_{pos:X5}";
                    var q = new SetupQuestion
                    {
                        Id = qid,
                        QuestionId = promptUid,
                        Kind = SetupQuestionKind.Numeric,
                        Name = CleanGnalText(promptText),
                        Help = CleanGnalText(auxText),
                        PromptStringId = promptUid,
                        HelpStringId = auxUid,
                        // The 11-byte choice/numeric descriptors carry no access tier: their cfg high nibble 0xC0 is the
                        // record class (external option list / readout). Treated as User so the unlockers never edit them.
                        AccessLevel = SetupAccessLevel.User,
                        Visibility = SetupVisibility.Normal,
                        BinaryOffset = pos,
                        ParentForm = defaultForm,
                        VarRef = new SetupVarRef
                        {
                            IsLegacyCmos = true,
                            VarStoreName = "CMOS",
                            ByteOffset = (byte)(cmosToken & 0xFF),
                            CmosBitMask = (byte)((cmosToken >> 8) & 0xFF),
                            LegacyTokenId = promptUid,
                            BitWidth = CountBits((byte)((cmosToken >> 8) & 0xFF)),
                        },
                        EngineTag = new QuestionBinaryBinding
                        {
                            RecordOffset = pos,
                            FlagsOffset = pos + 5,
                            OptimalOffset = -1,
                            FailsafeOffset = -1,
                            IsRealRecord = true,
                        },
                    };
                    defaultForm.Questions.Add(q);
                    _allQuestions.Add(q);
                    _records.Add(new Ami8SetupRecord
                    {
                        QuestionId = qid,
                        RecordKind = Ami8SetupRecordKind.ChoiceOrNumeric,
                        RecordOffset = pos,
                        RecordLength = 11,
                        PromptUid = promptUid,
                        CmosToken = cmosToken,
                        Cfg = cfg,
                        CfgOffset = pos + 5,
                        OptionCount = 0,
                        Prompt = CleanGnalText(promptText),
                        Extra = extra,
                    });
                    numericCount++;
                    pos += 11;
                    continue;
                }
            }

            pos++;
        }

        // If Module 0x21 GNAL strings exist even when the 1B scan found 0 items, expose every GNAL string
        // so AMIBIOS8 language strings are still inspectable & renameable through Setup.
        if (defaultForm.Questions.Count > 0)
        {
            // Show the verified inline-enum descriptors (real Setup items) before the choice/numeric ones, which
            // include a handful of heuristic false positives from other tables inside SLAB.
            defaultForm.Questions.Sort((a, b) =>
            {
                bool aEnum = a.Kind == SetupQuestionKind.OneOf;
                bool bEnum = b.Kind == SetupQuestionKind.OneOf;
                if (aEnum != bEnum) return aEnum ? -1 : 1;
                return a.BinaryOffset.CompareTo(b.BinaryOffset);
            });
            _forms.Add(defaultForm);
            _menuEntries.Add(new SetupMenuEntry { FormId = 1, Title = defaultForm.Title, IsVisible = true });
            _diagnostics.Add(
                $"Decoded {enumCount} AMIBIOS8 Module 0x1B inline-enum record(s) + {numericCount} choice/numeric record(s) " +
                $"({defaultForm.Questions.Count} Setup item(s)) against {_strings.Count} GNAL strings.");
        }
        else if (_strings.Count > 0)
        {
            var strForm = new SetupForm
            {
                FormId = 1,
                Title = $"AMIBIOS8 Language Strings (GNAL, {_strings.Count} strings)",
                SourceModule = "AMI8 Module 0x21 (GNAL)",
            };
            foreach (var kv in _strings.OrderBy(k => k.Key))
            {
                strForm.Questions.Add(new SetupQuestion
                {
                    Id = $"GNAL_{kv.Key:X4}",
                    QuestionId = kv.Key,
                    Kind = SetupQuestionKind.String,
                    Name = kv.Value.Text,
                    PromptStringId = kv.Key,
                    AccessLevel = SetupAccessLevel.User,
                    Visibility = SetupVisibility.Normal,
                    BinaryOffset = kv.Value.Offset,
                    ParentForm = strForm,
                });
            }
            _forms.Add(strForm);
            _allQuestions.AddRange(strForm.Questions);
            _menuEntries.Add(new SetupMenuEntry { FormId = 1, Title = strForm.Title, IsVisible = true });
            _diagnostics.Add($"Exposed {strForm.Questions.Count} of {_strings.Count} real AMIBIOS8 GNAL strings from Module 0x21.");
        }
    }

    private bool TryResolveGnal(ushort uid, int maxLength, out string text)
    {
        text = "";
        if (!_strings.TryGetValue(uid, out var slot)) return false;
        string t = slot.Text;
        if (t.Length == 0 || t.Length > maxLength) return false;
        text = t;
        return true;
    }

    /// <summary>GNAL menu strings are fixed-width padded and use CR for line breaks — trim + flatten for display.</summary>
    private static string CleanGnalText(string text)
    {
        string flat = text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        int start = 0, end = flat.Length;
        while (start < end && flat[start] == ' ') start++;
        while (end > start && flat[end - 1] == ' ') end--;
        return flat.Substring(start, end - start);
    }

    private void ParseStructuredAmisTable(byte[] buf, int off)
    {
        ushort formCount = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 4, 2));
        ushort itemCount = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 6, 2));
        int cursor = off + 8;

        if (cursor + formCount * 8 + itemCount * 24 > buf.Length)
        {
            _diagnostics.Add($"AMIBIOS8 Setup table at 0x{off:X} exceeds Module 0x1B bounds.");
            return;
        }

        var formMap = new Dictionary<ushort, SetupForm>();
        for (int i = 0; i < formCount; i++)
        {
            ushort formId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(cursor + 0, 2));
            ushort titleId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(cursor + 2, 2));
            byte flags = buf[cursor + 4];
            bool visible = (flags & 0x01) != 0;

            var form = new SetupForm
            {
                FormId = formId,
                TitleStringId = titleId,
                Title = ResolveString(titleId, $"Menu 0x{formId:X2}"),
                SourceModule = "AMI8 Module 0x1B",
                AccessLevel = visible ? SetupAccessLevel.User : SetupAccessLevel.Hidden,
                Visibility = visible ? SetupVisibility.Normal : SetupVisibility.Suppressed,
            };
            _forms.Add(form);
            formMap[formId] = form;
            _menuEntries.Add(new SetupMenuEntry
            {
                EntryOffset = cursor,
                FormId = formId,
                Title = form.Title,
                IsVisible = visible,
            });
            cursor += 8;
        }

        int suppIndex = 0;
        for (int i = 0; i < itemCount; i++)
        {
            int recOff = cursor;
            ushort tokenId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(recOff + 0x00, 2));
            ushort formId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(recOff + 0x02, 2));
            ushort promptId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(recOff + 0x04, 2));
            ushort helpId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(recOff + 0x06, 2));
            byte ctrlType = buf[recOff + 0x08];
            byte flags = buf[recOff + 0x09];
            byte cmosOff = buf[recOff + 0x0A];
            byte cmosMask = buf[recOff + 0x0B];
            byte optDef = buf[recOff + 0x0C];
            byte failDef = buf[recOff + 0x0D];
            byte minVal = buf[recOff + 0x0E];
            byte maxVal = buf[recOff + 0x0F];
            ushort optCount = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(recOff + 0x10, 2));
            ushort firstOptStr = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(recOff + 0x12, 2));
            ushort targetForm = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(recOff + 0x14, 2));

            bool show = (flags & 0x01) != 0;
            int accessCode = (flags >> 1) & 0x07;
            var access = !show
                ? SetupAccessLevel.Hidden
                : accessCode switch
                {
                    0 => SetupAccessLevel.Default,
                    1 => SetupAccessLevel.User,
                    2 => SetupAccessLevel.Supervisor,
                    3 => SetupAccessLevel.Oem,
                    _ => SetupAccessLevel.Hidden,
                };

            var kind = ctrlType switch
            {
                1 => SetupQuestionKind.OneOf,
                2 => SetupQuestionKind.Numeric,
                3 => SetupQuestionKind.CheckBox,
                5 => SetupQuestionKind.SubmenuRef,
                _ => SetupQuestionKind.OneOf,
            };

            var q = new SetupQuestion
            {
                Id = $"AMI8_T{tokenId:X4}",
                QuestionId = tokenId,
                Kind = kind,
                Name = ResolveString(promptId, $"Token 0x{tokenId:X4}"),
                Help = ResolveString(helpId, ""),
                PromptStringId = promptId,
                HelpStringId = helpId,
                AccessLevel = access,
                Visibility = show ? SetupVisibility.Normal : SetupVisibility.Suppressed,
                OptimalDefault = optDef,
                FailsafeDefault = failDef,
                MinValue = minVal,
                MaxValue = maxVal,
                Step = 1,
                TargetFormId = targetForm != 0 ? targetForm : null,
                BinaryOffset = recOff,
                VarRef = new SetupVarRef
                {
                    IsLegacyCmos = true,
                    VarStoreName = "CMOS",
                    ByteOffset = cmosOff,
                    CmosBitMask = cmosMask,
                    LegacyTokenId = tokenId,
                    BitWidth = CountBits(cmosMask),
                },
                EngineTag = new QuestionBinaryBinding
                {
                    RecordOffset = recOff,
                    FlagsOffset = recOff + 0x09,
                    OptimalOffset = recOff + 0x0C,
                    FailsafeOffset = recOff + 0x0D,
                },
            };

            for (int o = 0; o < optCount; o++)
            {
                ushort strId = (ushort)(firstOptStr + o);
                long val = minVal + o;
                q.Options.Add(new SetupOption
                {
                    StringId = strId,
                    Text = ResolveString(strId, $"Option {val}"),
                    Value = val,
                    IsOptimalDefault = val == optDef,
                    IsFailsafeDefault = val == failDef,
                });
            }

            if (!show)
            {
                var supp = new SetupSuppression
                {
                    Index = suppIndex++,
                    Effect = SetupVisibility.Suppressed,
                    StartOffset = recOff + 0x09,
                    EndOffset = recOff + 0x0A,
                    Active = true,
                    CanToggle = true,
                    ConditionSummary = $"AMIBIOS8 Show=No (Flags=0x{flags:X2}, Access={access})",
                    EngineTag = q,
                };
                supp.ReferencedQuestionIds.Add(tokenId);
                q.Suppressions.Add(supp);
                _suppressions.Add(supp);
            }

            if (formMap.TryGetValue(formId, out var parentForm))
            {
                q.ParentForm = parentForm;
                parentForm.Questions.Add(q);
            }
            _allQuestions.Add(q);
            cursor += 24;
        }

        _diagnostics.Add($"Parsed {_forms.Count} AMIBIOS8 setup forms and {_allQuestions.Count} questions ({_suppressions.Count} hidden).");
    }

    private static int CountBits(byte mask)
    {
        if (mask == 0) return 8;
        int c = 0;
        for (int b = mask; b != 0; b >>= 1) c += b & 1;
        return c;
    }
}

/// <summary>AMIBIOS8 Module 0x1B setup descriptor shape.</summary>
public enum Ami8SetupRecordKind
{
    /// <summary>`01 | prompt uid | cmos token | cfg | 02 | help uid | nopts | option uids…` (inline option list).</summary>
    Enum = 0,
    /// <summary>`01 | prompt uid | cmos token | cfg | 00 | aux uid | extra` — option list lives in setup code (numeric/choice).</summary>
    ChoiceOrNumeric = 1,
}

/// <summary>A decoded AMIBIOS8 Module 0x1B setup descriptor (see research/mined-legacy-unlocks.md §3.3).</summary>
public sealed class Ami8SetupRecord
{
    public required string QuestionId { get; init; }
    public Ami8SetupRecordKind RecordKind { get; init; }
    public int RecordOffset { get; init; }
    public int RecordLength { get; init; }
    public ushort PromptUid { get; init; }
    public ushort CmosToken { get; init; }
    public byte Cfg { get; set; }
    public int CfgOffset { get; init; }
    public int OptionCount { get; init; }
    public ushort Extra { get; init; }
    public string Prompt { get; init; } = "";
}
