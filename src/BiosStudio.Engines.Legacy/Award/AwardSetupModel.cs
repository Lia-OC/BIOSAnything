using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Engines.Legacy.Award;

/// <summary>
/// MODBIN6-compatible <see cref="ISetupModel"/> for Award 4.51PG and Phoenix-Award 6.00PG.
/// Parses `_ITEM.BIN` (30-byte / 32-byte setup records with Normal/ShowOnly/Disabled/Hidden visibility flags,
/// CMOS register offset + bitmask + shift, Optimal/Failsafe defaults) and `_EN_CODE.BIN` string table
/// embedded inside Module 0x5000 (`original.tmp`), plus BIOS Sign-On message editing.
/// <para>
/// Real Phoenix-Award 6.00PG builds keep the setup tables in SEPARATE CBROM modules: `_ITEM.BIN` (0x40B5) holds
/// a 16-byte <c>_ITEM.BIN\0…</c> name header followed by 25-byte (0x19) <c>MenuItem</c> rows
/// (<c>ItemStatus u16, ItemName u16, ChipsetReg u16, ChipsetRegMask u16, CMOSLoc u8, CMOSMask u16, FirstItemString
/// u16, MinVal u16, MaxVal u16, ItemX u8, ItemY u8, PowerOnDefault u16, SetupDefault u16, HelpString u16</c>);
/// ItemStatus bit 0x0008 = hidden, 0x0004 = show-only. Those external modules are parsed by
/// <see cref="ParseRealItemTable"/> and written back through <see cref="GetUpdatedItemBin"/>.
/// </para>
/// </summary>
public sealed class AwardSetupModel : ISetupModel
{
    public const string ItemTableMagic = "_ITM";    // Embedded _ITEM.BIN table signature
    public const string EnCodeMagic = "_ENC";       // Embedded _EN_CODE.BIN string dictionary signature
    public const string SignOnMagic = "SIGN:";      // Optional explicit sign-on tag (also detects "Award Modular BIOS" / "Phoenix - AwardBIOS")
    public const string RealItemModuleMagic = "_ITEM.BIN";
    public const string RealEnCodeModuleMagic = "_EN_CODE.BIN";

    /// <summary>Real 25-byte (0x19) <c>MenuItem</c> row stride used by the `_ITEM.BIN` module.</summary>
    public const int RealMenuItemStride = 25;
    /// <summary>Length of the <c>_ITEM.BIN\0…</c> module name header that precedes the first `MenuItem` row.</summary>
    public const int RealItemHeaderLength = 0x10;
    /// <summary>Real `MenuItem` ItemStatus bits: 0x0008 = hidden/disabled, 0x0004 = show-only (read-only).</summary>
    public const ushort RealItemStatusHidden = 0x0008;
    public const ushort RealItemStatusShowOnly = 0x0004;
    /// <summary>
    /// QC F9: documented ItemStatus bits accepted by the real `_ITEM.BIN` row walk — 0x0004 show-only, 0x0008 hidden,
    /// 0x0010 / 0x0020 (row capability flags seen on real Phoenix-Award 6.00PG tables, e.g. 0x0010 / 0x0014 rows).
    /// Bits outside this mask mark the variable-length tail that follows the 25-byte MenuItem table.
    /// </summary>
    public const ushort RealItemStatusKnownMask = 0x003C;

    private readonly byte[] _originalTmp;
    private readonly byte[]? _itemBinBuf;
    private readonly byte[]? _enCodeBuf;
    private readonly bool _originalTmpWasZeroSum;
    private readonly Dictionary<ushort, StringSlot> _strings = new();
    private readonly List<SetupMenuEntry> _menuEntries = new();
    private readonly List<SetupForm> _forms = new();
    private readonly List<SetupQuestion> _allQuestions = new();
    private readonly List<SetupSuppression> _suppressions = new();
    private readonly List<SetupEdit> _pendingEdits = new();
    private readonly List<string> _diagnostics = new();
    private readonly Stack<Action> _undoStack = new();

    private bool _dirty;
    private bool _dirtyItemBin;

    public string SignOnMessage { get; private set; } = "";
    public int SignOnOffset { get; private set; } = -1;
    public int SignOnMaxLength { get; private set; }

    /// <summary>Number of real 25-byte `_ITEM.BIN` MenuItem rows decoded from the external module.</summary>
    public int RealItemRecordCount { get; private set; }

    private sealed class StringSlot
    {
        public ushort StringId { get; init; }
        public int Offset { get; init; }
        public int MaxByteLength { get; init; }
        public string Text { get; set; } = "";
    }

    private sealed class AwardItemBinding
    {
        public int RecordOffset { get; init; }
        public int RecordLength { get; init; } // 30 (0x1E) or 32 (0x20)
        public int StatusFlagsOffset => RecordOffset + 0x00;
        public int FailsafeOffset => RecordOffset + 0x0D;
        public int OptimalOffset => RecordOffset + 0x0E;
        /// <summary>True for a real `_ITEM.BIN` 25-byte MenuItem row (status bits 0x0008 hidden / 0x0004 show-only, buffer = _itemBinBuf).</summary>
        public bool IsRealMenuItem { get; init; }
    }

    public AwardSetupModel(FirmwareFamily family, byte[] originalTmp, string sourceDesc, byte[]? externalEnCode = null, byte[]? externalItemBin = null)
    {
        Family = family;
        SourceDescription = sourceDesc;
        _originalTmp = (byte[])originalTmp.Clone();
        _itemBinBuf = externalItemBin != null ? (byte[])externalItemBin.Clone() : null;
        _enCodeBuf = externalEnCode != null ? (byte[])externalEnCode.Clone() : null;
        _originalTmpWasZeroSum = _originalTmp.Length > 0 && Checksums.VerifySum8(_originalTmp);

        DetectSignOnMessage();
        ParseEnCodeStrings(externalEnCode ?? _originalTmp);
        ParseItemTable(externalItemBin ?? _originalTmp, isExternalItemModule: externalItemBin != null);
    }

    public FirmwareFamily Family { get; }
    public string SourceDescription { get; }
    public IReadOnlyList<SetupMenuEntry> MenuEntries => _menuEntries;
    public IReadOnlyList<SetupForm> Forms => _forms;
    public IReadOnlyList<SetupQuestion> AllQuestions => _allQuestions;
    public IReadOnlyList<SetupSuppression> Suppressions => _suppressions;
    public IReadOnlyList<SetupEdit> PendingEdits => _pendingEdits;
    public IReadOnlyList<string> Diagnostics => _diagnostics;

    // QC F11: real `_ITEM.BIN` 25-byte MenuItem rows only support visibility edits (SetOptimalDefault/SetFailsafeDefault
    // reject them), so the flag must be false when every decoded question is a real row.
    public bool CanEditDefaults => _allQuestions.Any(q => q.EngineTag is AwardItemBinding b && !b.IsRealMenuItem);
    public bool CanToggleVisibility => _allQuestions.Count > 0;
    public bool CanRenameStrings => _strings.Count > 0;
    public bool SupportsDualSyncDefaults => false;
    public bool HasEdits => _dirty || _dirtyItemBin;

    /// <summary>True when `original.tmp` (Module 0x5000) bytes were edited (synthetic `_ITM`/`_ENC` tables or Sign-On).</summary>
    public bool HasOriginalTmpEdits => _dirty;

    /// <summary>True when the external `_ITEM.BIN` module payload was edited (real 25-byte MenuItem rows).</summary>
    public bool HasItemBinEdits => _dirtyItemBin;

    /// <summary>
    /// Returns updated `original.tmp` bytes with its internal 8-bit zero-sum checksum restored if stock was zero-sum.
    /// </summary>
    public byte[] GetUpdatedOriginalTmp()
    {
        var copy = (byte[])_originalTmp.Clone();
        if (_originalTmpWasZeroSum && copy.Length > 0)
            Checksums.FixSum8InPlace(copy, copy.Length - 1);
        return copy;
    }

    /// <summary>Returns the updated external `_ITEM.BIN` module payload (null when the build has no `_ITEM.BIN` module).</summary>
    public byte[]? GetUpdatedItemBin() => _itemBinBuf != null ? (byte[])_itemBinBuf.Clone() : null;

    /// <summary>External `_EN_CODE.BIN` module payload (string table; read-only today — its string base is unresolved).</summary>
    public byte[]? GetEnCodeModule() => _enCodeBuf != null ? (byte[])_enCodeBuf.Clone() : null;

    public bool SetSignOnMessage(string newMessage, out string message)
    {
        if (SignOnOffset < 0 || SignOnMaxLength <= 0)
        {
            message = "BIOS Sign-On message was not located in original.tmp.";
            return false;
        }
        byte[] bytes = Encoding.ASCII.GetBytes(newMessage);
        if (bytes.Length > SignOnMaxLength)
        {
            message = $"Sign-On message ({bytes.Length} chars) exceeds allocated slot ({SignOnMaxLength} chars).";
            return false;
        }

        string oldMsg = SignOnMessage;
        byte[] oldSlice = _originalTmp.AsSpan(SignOnOffset, SignOnMaxLength).ToArray();
        if (!LegacyBinaryHelpers.WriteAsciiInPlace(_originalTmp, SignOnOffset, SignOnMaxLength, newMessage, 0x00))
        {
            message = $"Award Sign-On slot at +0x{SignOnOffset:X} ({SignOnMaxLength}B) cannot hold '{newMessage}'.";
            return false;
        }
        SignOnMessage = newMessage;
        _dirty = true;

        var edit = new SetupEdit
        {
            TargetId = "AWARD_SIGNON",
            PropertyName = nameof(SignOnMessage),
            OldValue = oldMsg,
            NewValue = newMessage,
            Description = $"Award BIOS Sign-On: '{oldMsg}' -> '{newMessage}'",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            oldSlice.CopyTo(_originalTmp.AsSpan(SignOnOffset));
            SignOnMessage = oldMsg;
        });

        message = edit.Description;
        return true;
    }

    public bool SetOptimalDefault(SetupQuestion question, long newValue, out string message)
    {
        if (question.EngineTag is not AwardItemBinding b || b.IsRealMenuItem)
        {
            message = "Question has no editable Award _ITEM.BIN binding.";
            return false;
        }
        if (question.MinValue.HasValue && newValue < question.MinValue.Value ||
            question.MaxValue.HasValue && newValue > question.MaxValue.Value)
        {
            message = $"Value {newValue} outside range [{question.MinValue}..{question.MaxValue}].";
            return false;
        }

        long oldVal = question.OptimalDefault ?? _originalTmp[b.OptimalOffset];
        byte oldByte = _originalTmp[b.OptimalOffset];
        _originalTmp[b.OptimalOffset] = unchecked((byte)newValue);
        question.OptimalDefault = newValue;
        UpdateOptionFlags(question);
        _dirty = true;

        var edit = new SetupEdit
        {
            TargetId = question.Id,
            PropertyName = nameof(SetupQuestion.OptimalDefault),
            OldValue = oldVal.ToString(),
            NewValue = newValue.ToString(),
            Description = $"Award Optimal Default for '{question.Name}': {oldVal} -> {newValue}",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            _originalTmp[b.OptimalOffset] = oldByte;
            question.OptimalDefault = oldVal;
            UpdateOptionFlags(question);
        });

        message = edit.Description;
        return true;
    }

    public bool SetFailsafeDefault(SetupQuestion question, long newValue, out string message)
    {
        if (question.EngineTag is not AwardItemBinding b || b.IsRealMenuItem)
        {
            message = "Question has no editable Award _ITEM.BIN binding.";
            return false;
        }
        if (question.MinValue.HasValue && newValue < question.MinValue.Value ||
            question.MaxValue.HasValue && newValue > question.MaxValue.Value)
        {
            message = $"Value {newValue} outside range [{question.MinValue}..{question.MaxValue}].";
            return false;
        }

        long oldVal = question.FailsafeDefault ?? _originalTmp[b.FailsafeOffset];
        byte oldByte = _originalTmp[b.FailsafeOffset];
        _originalTmp[b.FailsafeOffset] = unchecked((byte)newValue);
        question.FailsafeDefault = newValue;
        UpdateOptionFlags(question);
        _dirty = true;

        var edit = new SetupEdit
        {
            TargetId = question.Id,
            PropertyName = nameof(SetupQuestion.FailsafeDefault),
            OldValue = oldVal.ToString(),
            NewValue = newValue.ToString(),
            Description = $"Award Failsafe Default for '{question.Name}': {oldVal} -> {newValue}",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            _originalTmp[b.FailsafeOffset] = oldByte;
            question.FailsafeDefault = oldVal;
            UpdateOptionFlags(question);
        });

        message = edit.Description;
        return true;
    }

    /// <summary>
    /// Updates MODBIN6 visibility bits in StatusFlags (0x00) for the synthetic embedded `_ITM` table:
    /// Bit 0 (0x0001) = Hidden / Disabled, Bit 1 (0x0002) = Show Only (Read-Only).
    /// Setting User/Default clears both bits (Normal editable state).
    /// For a real `_ITEM.BIN` 25-byte MenuItem row the documented bits are used instead: 0x0008 = hidden/disabled,
    /// 0x0004 = show-only; both are cleared for the normal editable state.
    /// </summary>
    public bool SetAccessLevel(SetupQuestion question, SetupAccessLevel level, out string message)
    {
        if (question.EngineTag is not AwardItemBinding b)
        {
            message = "Question has no editable Award _ITEM.BIN binding.";
            return false;
        }

        if (b.IsRealMenuItem)
            return SetRealMenuItemAccessLevel(question, b, level, out message);

        ushort oldFlags = BinaryPrimitives.ReadUInt16LittleEndian(_originalTmp.AsSpan(b.StatusFlagsOffset, 2));
        SetupAccessLevel oldLevel = question.AccessLevel;
        SetupVisibility oldVis = question.Visibility;

        ushort newFlags = level switch
        {
            SetupAccessLevel.Hidden => (ushort)((oldFlags & ~0x0003) | 0x0001),
            SetupAccessLevel.Oem => (ushort)((oldFlags & ~0x0003) | 0x0002),       // Show Only
            _ => (ushort)(oldFlags & ~0x0003),                                      // Normal editable
        };

        BinaryPrimitives.WriteUInt16LittleEndian(_originalTmp.AsSpan(b.StatusFlagsOffset, 2), newFlags);
        question.AccessLevel = level;
        question.Visibility = level switch
        {
            SetupAccessLevel.Hidden => SetupVisibility.Suppressed | SetupVisibility.Disabled,
            SetupAccessLevel.Oem => SetupVisibility.ShowOnly,
            _ => SetupVisibility.Normal,
        };
        foreach (var s in question.Suppressions)
            s.Active = level == SetupAccessLevel.Hidden || level == SetupAccessLevel.Oem;
        _dirty = true;

        var edit = new SetupEdit
        {
            TargetId = question.Id,
            PropertyName = nameof(SetupQuestion.AccessLevel),
            OldValue = oldLevel.ToString(),
            NewValue = level.ToString(),
            Description = $"Award MODBIN6 StatusFlags for '{question.Name}': 0x{oldFlags:X4} -> 0x{newFlags:X4} ({level})",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            BinaryPrimitives.WriteUInt16LittleEndian(_originalTmp.AsSpan(b.StatusFlagsOffset, 2), oldFlags);
            question.AccessLevel = oldLevel;
            question.Visibility = oldVis;
            foreach (var s in question.Suppressions)
                s.Active = oldVis != SetupVisibility.Normal;
        });

        message = edit.Description;
        return true;
    }

    /// <summary>
    /// Real Award `_ITEM.BIN` 25-byte MenuItem row visibility edit. ItemStatus (u16 @+0) uses documented bits
    /// 0x0008 = hidden/disabled and 0x0004 = show-only; the "normal, editable" state clears both (other bits are
    /// preserved). Writes into the external `_ITEM.BIN` module payload, which the Award rebuild re-encodes in place.
    /// </summary>
    private bool SetRealMenuItemAccessLevel(SetupQuestion question, AwardItemBinding b, SetupAccessLevel level, out string message)
    {
        if (_itemBinBuf == null || b.StatusFlagsOffset < 0 || b.StatusFlagsOffset + 2 > _itemBinBuf.Length)
        {
            message = "Award `_ITEM.BIN` module payload is not available for this question.";
            return false;
        }

        ushort oldStatus = BinaryPrimitives.ReadUInt16LittleEndian(_itemBinBuf.AsSpan(b.StatusFlagsOffset, 2));
        SetupAccessLevel oldLevel = question.AccessLevel;
        SetupVisibility oldVis = question.Visibility;

        ushort newStatus = level switch
        {
            SetupAccessLevel.Hidden => (ushort)((oldStatus & ~(RealItemStatusHidden | RealItemStatusShowOnly)) | RealItemStatusHidden),
            SetupAccessLevel.Oem => (ushort)((oldStatus & ~(RealItemStatusHidden | RealItemStatusShowOnly)) | RealItemStatusShowOnly),
            _ => (ushort)(oldStatus & ~(RealItemStatusHidden | RealItemStatusShowOnly)),
        };

        if (newStatus == oldStatus)
        {
            message = $"Award `_ITEM.BIN` item '{question.Name}' is already {level} (ItemStatus 0x{oldStatus:X4}).";
            return false;
        }

        BinaryPrimitives.WriteUInt16LittleEndian(_itemBinBuf.AsSpan(b.StatusFlagsOffset, 2), newStatus);
        question.AccessLevel = level;
        question.Visibility = level switch
        {
            SetupAccessLevel.Hidden => SetupVisibility.Suppressed | SetupVisibility.Disabled,
            SetupAccessLevel.Oem => SetupVisibility.ShowOnly,
            _ => SetupVisibility.Normal,
        };
        foreach (var s in question.Suppressions)
            s.Active = level == SetupAccessLevel.Hidden || level == SetupAccessLevel.Oem;
        _dirtyItemBin = true;

        var edit = new SetupEdit
        {
            TargetId = question.Id,
            PropertyName = nameof(SetupQuestion.AccessLevel),
            OldValue = oldLevel.ToString(),
            NewValue = level.ToString(),
            Description = $"Award `_ITEM.BIN` ItemStatus for '{question.Name}' @+0x{b.StatusFlagsOffset:X}: " +
                          $"0x{oldStatus:X4} -> 0x{newStatus:X4} ({level})",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            BinaryPrimitives.WriteUInt16LittleEndian(_itemBinBuf.AsSpan(b.StatusFlagsOffset, 2), oldStatus);
            question.AccessLevel = oldLevel;
            question.Visibility = oldVis;
            foreach (var s in question.Suppressions)
                s.Active = oldVis != SetupVisibility.Normal;
        });

        message = edit.Description;
        return true;
    }

    public bool SetSuppressionActive(SetupSuppression suppression, bool active, out string message)
    {
        if (suppression.EngineTag is not SetupQuestion q)
        {
            message = "Suppression is not bound to an Award setup item.";
            return false;
        }
        return SetAccessLevel(q, active ? SetupAccessLevel.Hidden : SetupAccessLevel.User, out message);
    }

    public bool RenameString(ushort stringId, string newText, out string message)
    {
        if (!_strings.TryGetValue(stringId, out var slot))
        {
            message = $"String ID 0x{stringId:X4} not found in Award _EN_CODE.BIN.";
            return false;
        }

        byte[] newBytes = Encoding.ASCII.GetBytes(newText);
        if (newBytes.Length > slot.MaxByteLength)
        {
            message = $"New string ({newBytes.Length}B) exceeds in-place capacity ({slot.MaxByteLength}B).";
            return false;
        }

        string oldText = slot.Text;
        byte[] oldSlice = _originalTmp.AsSpan(slot.Offset, slot.MaxByteLength).ToArray();
        if (!LegacyBinaryHelpers.WriteAsciiInPlace(_originalTmp, slot.Offset, slot.MaxByteLength, newText, 0x00))
        {
            message = $"Award _EN_CODE string slot 0x{stringId:X4} at +0x{slot.Offset:X} ({slot.MaxByteLength}B) cannot hold '{newText}'.";
            return false;
        }
        slot.Text = newText;
        RefreshStrings(stringId, newText);
        _dirty = true;

        var edit = new SetupEdit
        {
            TargetId = $"ENC_0x{stringId:X4}",
            PropertyName = "String",
            OldValue = oldText,
            NewValue = newText,
            Description = $"Award _EN_CODE String 0x{stringId:X4}: '{oldText}' -> '{newText}'",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            oldSlice.CopyTo(_originalTmp.AsSpan(slot.Offset));
            slot.Text = oldText;
            RefreshStrings(stringId, oldText);
        });

        message = edit.Description;
        return true;
    }

    public bool UndoLastEdit()
    {
        if (_undoStack.Count == 0) return false;
        _undoStack.Pop().Invoke();
        if (_pendingEdits.Count > 0) _pendingEdits.RemoveAt(_pendingEdits.Count - 1);
        return true;
    }

    public string? ExportRuntimeCommand(SetupQuestion question, long targetValue) => null;

    private void DetectSignOnMessage()
    {
        int idx = LegacyBinaryHelpers.IndexOfAscii(_originalTmp, "Phoenix - AwardBIOS");
        if (idx < 0) idx = LegacyBinaryHelpers.IndexOfAscii(_originalTmp, "Award Modular BIOS");
        if (idx < 0)
        {
            int tag = LegacyBinaryHelpers.IndexOfAscii(_originalTmp, SignOnMagic);
            if (tag >= 0) idx = tag + SignOnMagic.Length;
        }

        if (idx >= 0 && idx < _originalTmp.Length)
        {
            int end = idx;
            int limit = Math.Min(_originalTmp.Length, idx + 80);
            while (end < limit && _originalTmp[end] != 0) end++;
            SignOnOffset = idx;
            SignOnMessage = Encoding.ASCII.GetString(_originalTmp, idx, end - idx);
            // Include trailing NUL padding up to 64/80 bytes if present
            int padEnd = end;
            while (padEnd < limit && _originalTmp[padEnd] == 0) padEnd++;
            SignOnMaxLength = Math.Max(end - idx, Math.Max(0, padEnd - idx - 1));
        }
    }

    private void ParseEnCodeStrings(byte[] buf)
    {
        int off = LegacyBinaryHelpers.IndexOfAscii(buf, EnCodeMagic);
        if (off >= 0 && off + 6 <= buf.Length)
        {
            ushort count = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 4, 2));
            int tableOff = off + 6;
            if (count > 0 && tableOff + count * 2 <= buf.Length)
            {
                for (ushort i = 0; i < count; i++)
                {
                    int rel = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(tableOff + i * 2, 2));
                    int abs = off + rel;
                    if (abs >= buf.Length) continue;
                    int end = abs;
                    while (end < buf.Length && buf[end] != 0) end++;
                    int nextStart = i + 1 < count
                        ? off + BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(tableOff + (i + 1) * 2, 2))
                        : buf.Length;
                    // QC F14: a malformed / truncated offset table can point the next entry past the end of the
                    // buffer (which used to make MaxByteLength exceed it). Ignore such an offset — the slot is then
                    // just the NUL-terminated string itself — and always clamp to the remaining buffer.
                    if (nextStart > buf.Length) nextStart = end + 1;
                    int maxLen = Math.Min(Math.Max(end - abs, Math.Max(0, nextStart - abs - 1)), buf.Length - abs);
                    _strings[(ushort)(i + 1)] = new StringSlot
                    {
                        StringId = (ushort)(i + 1),
                        Offset = abs,
                        MaxByteLength = maxLen,
                        Text = Encoding.ASCII.GetString(buf, abs, end - abs),
                    };
                }
                _diagnostics.Add($"Parsed {_strings.Count} Award _EN_CODE.BIN strings at 0x{off:X}.");
            }
        }
    }

    private void ParseItemTable(byte[] buf, bool isExternalItemModule)
    {
        int off = LegacyBinaryHelpers.IndexOfAscii(buf, ItemTableMagic);
        if (off < 0 || off + 8 > buf.Length)
        {
            if (isExternalItemModule && LegacyBinaryHelpers.IndexOfAscii(buf, RealItemModuleMagic, 0) >= 0)
            {
                ParseRealItemTable(buf);
                return;
            }
            _diagnostics.Add("No structured Award _ITEM.BIN table located inside original.tmp.");
            return;
        }

        // Header: "_ITM" (4B), uint16 recordSize (30 or 32), uint16 itemCount
        ushort recSize = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 4, 2));
        ushort itemCount = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 6, 2));
        if (recSize != 30 && recSize != 32) recSize = 30;

        int cursor = off + 8;
        if (cursor + itemCount * recSize > buf.Length)
        {
            _diagnostics.Add($"Award _ITEM.BIN table at 0x{off:X} truncated.");
            return;
        }

        var pageForms = new Dictionary<byte, SetupForm>();
        int suppIdx = 0;

        for (int i = 0; i < itemCount; i++)
        {
            int r = cursor + i * recSize;
            ushort statusFlags = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(r + 0x00, 2));
            ushort labelId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(r + 0x02, 2));
            ushort helpId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(r + 0x04, 2));
            byte menuPage = buf[r + 0x06];
            byte itemType = buf[r + 0x09];
            byte cmosOff = buf[r + 0x0A];
            byte cmosMask = buf[r + 0x0B];
            byte cmosShift = buf[r + 0x0C];
            byte failsafe = buf[r + 0x0D];
            byte optimal = buf[r + 0x0E];
            byte minVal = buf[r + 0x0F];
            byte maxVal = buf[r + 0x10];
            ushort optStrBase = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(r + 0x11, 2));

            bool isHidden = (statusFlags & 0x0001) != 0;
            bool isShowOnly = (statusFlags & 0x0002) != 0;

            var access = isHidden
                ? SetupAccessLevel.Hidden
                : isShowOnly
                    ? SetupAccessLevel.Oem
                    : SetupAccessLevel.User;

            var vis = isHidden
                ? (SetupVisibility.Suppressed | SetupVisibility.Disabled)
                : isShowOnly
                    ? SetupVisibility.ShowOnly
                    : SetupVisibility.Normal;

            var kind = itemType switch
            {
                1 => SetupQuestionKind.SubmenuRef,
                2 => SetupQuestionKind.OneOf,
                3 => SetupQuestionKind.Numeric,
                4 => SetupQuestionKind.String,
                _ => SetupQuestionKind.OneOf,
            };

            if (!pageForms.TryGetValue(menuPage, out var form))
            {
                string pageTitle = GetStandardAwardPageTitle(menuPage);
                form = new SetupForm
                {
                    FormId = menuPage,
                    Title = pageTitle,
                    SourceModule = "Award _ITEM.BIN (0x5000)",
                };
                pageForms[menuPage] = form;
                _forms.Add(form);
                _menuEntries.Add(new SetupMenuEntry
                {
                    EntryOffset = r,
                    FormId = menuPage,
                    Title = pageTitle,
                    IsVisible = true,
                });
            }

            var q = new SetupQuestion
            {
                Id = $"AWD_ITEM_{i:D3}",
                QuestionId = (ushort)(i + 1),
                Kind = kind,
                Name = ResolveString(labelId, $"Item #{i}"),
                Help = ResolveString(helpId, ""),
                PromptStringId = labelId,
                HelpStringId = helpId,
                AccessLevel = access,
                Visibility = vis,
                OptimalDefault = optimal,
                FailsafeDefault = failsafe,
                MinValue = minVal,
                MaxValue = maxVal,
                Step = 1,
                BinaryOffset = r,
                ParentForm = form,
                VarRef = new SetupVarRef
                {
                    IsLegacyCmos = true,
                    VarStoreName = "CMOS",
                    ByteOffset = cmosOff,
                    CmosBitMask = cmosMask,
                    CmosBitShift = cmosShift,
                    BitWidth = CountBits(cmosMask),
                },
                EngineTag = new AwardItemBinding
                {
                    RecordOffset = r,
                    RecordLength = recSize,
                },
            };

            if (optStrBase > 0 && maxVal >= minVal && maxVal - minVal <= 16)
            {
                for (int v = minVal; v <= maxVal; v++)
                {
                    ushort optStrId = (ushort)(optStrBase + (v - minVal));
                    q.Options.Add(new SetupOption
                    {
                        StringId = optStrId,
                        Text = ResolveString(optStrId, $"Value {v}"),
                        Value = v,
                        IsOptimalDefault = v == optimal,
                        IsFailsafeDefault = v == failsafe,
                    });
                }
            }

            if (isHidden || isShowOnly)
            {
                var supp = new SetupSuppression
                {
                    Index = suppIdx++,
                    Effect = isHidden ? (SetupVisibility.Suppressed | SetupVisibility.Disabled) : SetupVisibility.ShowOnly,
                    StartOffset = r,
                    EndOffset = r + 2,
                    Active = true,
                    CanToggle = true,
                    ConditionSummary = isHidden
                        ? $"Award _ITEM.BIN Hidden/Disabled (StatusFlags=0x{statusFlags:X4}, CMOS 0x{cmosOff:X2} & 0x{cmosMask:X2})"
                        : $"Award _ITEM.BIN Show-Only (StatusFlags=0x{statusFlags:X4})",
                    EngineTag = q,
                };
                supp.ReferencedQuestionIds.Add(q.QuestionId);
                q.Suppressions.Add(supp);
                _suppressions.Add(supp);
            }

            form.Questions.Add(q);
            _allQuestions.Add(q);
        }

        _diagnostics.Add($"Parsed {_allQuestions.Count} Award _ITEM.BIN records ({recSize}B stride, {_suppressions.Count} hidden/show-only).");
    }

    /// <summary>
    /// Decodes the real Phoenix-Award 6.00PG `_ITEM.BIN` module (CBROM module 0x40B5): a 16-byte `_ITEM.BIN\0…` name
    /// header followed by 25-byte (0x19) `MenuItem` rows:
    /// <c>ItemStatus u16, ItemName u16, ChipsetReg u16, ChipsetRegMask u16, CMOSLoc u8, CMOSMask u16, FirstItemString
    /// u16, MinVal u16, MaxVal u16, ItemX u8, ItemY u8, PowerOnDefault u16, SetupDefault u16, HelpString u16</c>.
    /// Only the leading run of well-formed rows is accepted — the walk stops at the first row that breaks the documented
    /// field invariants (ItemStatus bits within <see cref="RealItemStatusKnownMask"/>, ChipsetReg is 0 or a 0xF8xx+
    /// chipset register, MinVal &lt;= MaxVal (full u16 range — hidden rows carry MaxVal 0x0FFF), CMOSLoc != 0) because the
    /// module switches to other (variable-length) record types after its first table. Item names / help are
    /// `_EN_CODE.BIN` string UIDs whose string base needs a per-build calibration that is not available, so the raw UID is
    /// shown in the item name (unlock still needs only ItemStatus).
    /// </summary>
    private void ParseRealItemTable(byte[] buf)
    {
        int first = LegacyBinaryHelpers.IndexOfAscii(buf, RealItemModuleMagic, 0);
        if (first < 0 || first > 4)
        {
            _diagnostics.Add("External _ITEM.BIN module does not start with the '_ITEM.BIN' name header; no Award setup items decoded.");
            return;
        }

        int headerEnd = first + RealItemHeaderLength;
        var form = new SetupForm
        {
            FormId = 1,
            Title = "Award _ITEM.BIN Setup Items",
            SourceModule = "Award _ITEM.BIN (Module 0x40B5)",
        };

        int recordIndex = 0;
        for (int off = headerEnd; off + RealMenuItemStride <= buf.Length; off += RealMenuItemStride)
        {
            ushort status = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 0x00, 2));
            ushort nameUid = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 0x02, 2));
            ushort chipsetReg = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 0x04, 2));
            byte cmosLoc = buf[off + 0x08];
            ushort cmosMask = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 0x09, 2));
            ushort minVal = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 0x0D, 2));
            ushort maxVal = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 0x0F, 2));
            ushort helpUid = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 0x17, 2));

            // QC F9: accept the documented ItemStatus bits (0x0004/0x0008/0x0010/0x0020) and the full u16 MinVal/MaxVal
            // range — hidden rows on real 99FXAUD3.10e carry ItemStatus 0x0008 with MaxVal 0x0FFF and rows 9/10 carry
            // 0x0010/0x0014; the old `(status & 0xFFF0) == 0 && maxVal <= 0xFF` gate stopped at row 9 of 266 and never
            // decoded/unlocked hidden rows 12–13. Stop only on structural invariants (chipset register / CMOSLoc).
            bool plausible = (status & ~RealItemStatusKnownMask) == 0
                && (chipsetReg == 0 || chipsetReg >= 0xF800)
                && minVal <= maxVal
                && cmosLoc != 0;
            if (!plausible) break;

            bool isHidden = (status & RealItemStatusHidden) != 0;
            bool isShowOnly = (status & RealItemStatusShowOnly) != 0;
            var access = isHidden
                ? SetupAccessLevel.Hidden
                : isShowOnly ? SetupAccessLevel.Oem : SetupAccessLevel.User;
            var vis = isHidden
                ? (SetupVisibility.Suppressed | SetupVisibility.Disabled)
                : isShowOnly ? SetupVisibility.ShowOnly : SetupVisibility.Normal;

            string label = ResolveString(nameUid, "");
            string name = label.Length > 0 ? label : $"Menu Item #{recordIndex} (label 0x{nameUid:X4})";

            var q = new SetupQuestion
            {
                Id = $"AWD_ITEM_{recordIndex:D3}",
                QuestionId = (ushort)(recordIndex + 1),
                Kind = SetupQuestionKind.OneOf,
                Name = name,
                Help = ResolveString(helpUid, ""),
                PromptStringId = nameUid,
                HelpStringId = helpUid,
                AccessLevel = access,
                Visibility = vis,
                MinValue = minVal,
                MaxValue = maxVal,
                Step = 1,
                BinaryOffset = off,
                ParentForm = form,
                VarRef = new SetupVarRef
                {
                    IsLegacyCmos = true,
                    VarStoreName = "CMOS",
                    ByteOffset = cmosLoc,
                    CmosBitMask = (byte)(cmosMask & 0xFF),
                    BitWidth = CountBits((byte)(cmosMask & 0xFF)),
                },
                EngineTag = new AwardItemBinding
                {
                    RecordOffset = off,
                    RecordLength = RealMenuItemStride,
                    IsRealMenuItem = true,
                },
            };

            if (isHidden || isShowOnly)
            {
                var supp = new SetupSuppression
                {
                    Index = _suppressions.Count,
                    Effect = isHidden ? (SetupVisibility.Suppressed | SetupVisibility.Disabled) : SetupVisibility.ShowOnly,
                    StartOffset = off,
                    EndOffset = off + 2,
                    Active = true,
                    CanToggle = true,
                    ConditionSummary = $"Award _ITEM.BIN ItemStatus=0x{status:X4} (CMOS 0x{cmosLoc:X2} & 0x{cmosMask:X4})",
                    EngineTag = q,
                };
                supp.ReferencedQuestionIds.Add(q.QuestionId);
                q.Suppressions.Add(supp);
                _suppressions.Add(supp);
            }

            form.Questions.Add(q);
            _allQuestions.Add(q);
            recordIndex++;
        }

        if (recordIndex == 0)
        {
            _diagnostics.Add("No well-formed 25-byte Award _ITEM.BIN MenuItem rows found.");
            return;
        }

        RealItemRecordCount = recordIndex;
        _forms.Add(form);
        _menuEntries.Add(new SetupMenuEntry
        {
            EntryOffset = headerEnd,
            FormId = 1,
            Title = form.Title,
            IsVisible = true,
        });
        _diagnostics.Add($"Decoded {recordIndex} real Award _ITEM.BIN 25-byte MenuItem row(s) ({_suppressions.Count} hidden/show-only) from the external module payload.");
    }

    private string ResolveString(ushort id, string fallback) =>
        _strings.TryGetValue(id, out var s) ? s.Text : fallback;

    private void RefreshStrings(ushort id, string newText)
    {
        foreach (var q in _allQuestions)
        {
            if (q.PromptStringId == id) q.Name = newText;
            if (q.HelpStringId == id) q.Help = newText;
            foreach (var o in q.Options)
                if (o.StringId == id) o.Text = newText;
        }
    }

    private static void UpdateOptionFlags(SetupQuestion q)
    {
        foreach (var o in q.Options)
        {
            o.IsOptimalDefault = q.OptimalDefault.HasValue && o.Value == q.OptimalDefault.Value;
            o.IsFailsafeDefault = q.FailsafeDefault.HasValue && o.Value == q.FailsafeDefault.Value;
        }
    }

    private static string GetStandardAwardPageTitle(byte pageId) => pageId switch
    {
        0 => "Standard CMOS Features",
        1 => "Advanced BIOS Features",
        2 => "Advanced Chipset Features",
        3 => "Integrated Peripherals",
        4 => "Power Management Setup",
        5 => "PnP/PCI Configurations",
        6 => "PC Health Status",
        7 => "Frequency/Voltage Control",
        _ => $"Award Setup Page {pageId}",
    };

    private static int CountBits(byte mask)
    {
        if (mask == 0) return 8;
        int c = 0;
        for (int b = mask; b != 0; b >>= 1) c += b & 1;
        return c;
    }
}
