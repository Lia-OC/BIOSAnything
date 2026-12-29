using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Engines.Legacy.PhoenixLegacy;

/// <summary>
/// PhoenixBIOS 4.0 / FirstBIOS <see cref="ISetupModel"/> backed by `TEMPLAT0.ROM` (Major Offset Jump Table,
/// menu/item visibility &amp; suppression flags), `STRINGS0.ROM` (tokenized string dictionary), `BCPNV` (default tokens),
/// and `BCPVPD` (editable DMI/OEM strings).
/// </summary>
public sealed class PhoenixSetupModel : ISetupModel
{
    public const string TemplateMagic = "PTMP"; // Phoenix TEMPLAT0 structured jump/menu table signature
    public const string StringsMagic = "PSTR";  // Phoenix STRINGS0 dictionary signature

    private readonly byte[] _templat;
    private readonly byte[]? _stringsBuf;
    private readonly byte[]? _bcpVpdBuf;
    private readonly int _bcpVpdRomOffset;

    private readonly Dictionary<ushort, StringSlot> _strings = new();
    private readonly Dictionary<string, DmiStringSlot> _dmiStrings = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SetupMenuEntry> _menuEntries = new();
    private readonly List<SetupForm> _forms = new();
    private readonly List<SetupQuestion> _allQuestions = new();
    private readonly List<SetupSuppression> _suppressions = new();
    private readonly List<SetupEdit> _pendingEdits = new();
    private readonly List<string> _diagnostics = new();
    private readonly Stack<Action> _undoStack = new();

    private bool _dirtyTemplat;
    private bool _dirtyStrings;
    private bool _dirtyVpd;

    private sealed class StringSlot
    {
        public ushort StringId { get; init; }
        public int Offset { get; init; }
        public int MaxByteLength { get; init; }
        public string Text { get; set; } = "";
    }

    public sealed class DmiStringSlot
    {
        public string Key { get; init; } = "";
        public int OffsetInVpd { get; init; }
        public int MaxByteLength { get; init; }
        public string Value { get; set; } = "";
    }

    private sealed class PhoenixItemBinding
    {
        public int FlagsOffset { get; init; }
        public int DefaultOffset { get; init; }
        public int MenuJumpEntryOffset { get; init; } = -1;
        public bool IsMenuToggle { get; init; }
    }

    public PhoenixSetupModel(
        byte[] templat0,
        byte[]? strings0,
        PhoenixBcpBlock? bcpVpd,
        string sourceDesc)
    {
        SourceDescription = sourceDesc;
        _templat = (byte[])templat0.Clone();
        _stringsBuf = strings0 != null ? (byte[])strings0.Clone() : null;
        _bcpVpdBuf = bcpVpd != null ? (byte[])bcpVpd.RawBytes.Clone() : null;
        _bcpVpdRomOffset = bcpVpd?.RomOffset ?? -1;

        if (_stringsBuf != null)
            ParseStrings(_stringsBuf);
        if (_bcpVpdBuf != null)
            ParseBcpVpdDmiStrings(_bcpVpdBuf);
        ParseTemplate(_templat);
    }

    public FirmwareFamily Family => FirmwareFamily.LegacyPhoenix;
    public string SourceDescription { get; }
    public IReadOnlyList<SetupMenuEntry> MenuEntries => _menuEntries;
    public IReadOnlyList<SetupForm> Forms => _forms;
    public IReadOnlyList<SetupQuestion> AllQuestions => _allQuestions;
    public IReadOnlyList<SetupSuppression> Suppressions => _suppressions;
    public IReadOnlyList<SetupEdit> PendingEdits => _pendingEdits;
    public IReadOnlyList<string> Diagnostics => _diagnostics;
    public IReadOnlyDictionary<string, DmiStringSlot> DmiStrings => _dmiStrings;

    public bool CanEditDefaults => _allQuestions.Count > 0;
    public bool CanToggleVisibility => _allQuestions.Count > 0 || _menuEntries.Count > 0;
    public bool CanRenameStrings => _strings.Count > 0 && _stringsBuf != null;
    public bool SupportsDualSyncDefaults => false;

    public bool HasTemplatEdits => _dirtyTemplat;
    public bool HasStringsEdits => _dirtyStrings;
    public bool HasVpdEdits => _dirtyVpd;
    public int BcpVpdRomOffset => _bcpVpdRomOffset;

    public byte[] GetUpdatedTemplat() => (byte[])_templat.Clone();
    public byte[]? GetUpdatedStrings() => _stringsBuf != null ? (byte[])_stringsBuf.Clone() : null;
    public byte[]? GetUpdatedBcpVpd() => _bcpVpdBuf != null ? (byte[])_bcpVpdBuf.Clone() : null;

    public bool SetDmiString(string key, string newValue, out string message)
    {
        if (_bcpVpdBuf == null || !_dmiStrings.TryGetValue(key, out var slot))
        {
            message = $"Phoenix BCPVPD DMI key '{key}' not found.";
            return false;
        }
        byte[] newBytes = Encoding.ASCII.GetBytes(newValue);
        if (newBytes.Length > slot.MaxByteLength)
        {
            message = $"New DMI value ({newBytes.Length}B) exceeds BCPVPD slot capacity ({slot.MaxByteLength}B).";
            return false;
        }

        string oldVal = slot.Value;
        byte[] oldSlice = _bcpVpdBuf.AsSpan(slot.OffsetInVpd, slot.MaxByteLength).ToArray();
        if (!LegacyBinaryHelpers.WriteAsciiInPlace(_bcpVpdBuf, slot.OffsetInVpd, slot.MaxByteLength, newValue, 0x00))
        {
            message = $"Phoenix BCPVPD slot '{key}' at +0x{slot.OffsetInVpd:X} ({slot.MaxByteLength}B) cannot hold '{newValue}'.";
            return false;
        }
        slot.Value = newValue;
        _dirtyVpd = true;

        var edit = new SetupEdit
        {
            TargetId = $"BCPVPD_{key}",
            PropertyName = key,
            OldValue = oldVal,
            NewValue = newValue,
            Description = $"Phoenix BCPVPD DMI '{key}': '{oldVal}' -> '{newValue}'",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            oldSlice.CopyTo(_bcpVpdBuf.AsSpan(slot.OffsetInVpd));
            slot.Value = oldVal;
        });

        message = edit.Description;
        return true;
    }

    public bool SetOptimalDefault(SetupQuestion question, long newValue, out string message)
    {
        if (question.EngineTag is not PhoenixItemBinding b || b.DefaultOffset < 0)
        {
            message = "Phoenix setup item has no editable default binding.";
            return false;
        }
        if (question.MinValue.HasValue && newValue < question.MinValue.Value ||
            question.MaxValue.HasValue && newValue > question.MaxValue.Value)
        {
            message = $"Value {newValue} outside allowed range [{question.MinValue}..{question.MaxValue}].";
            return false;
        }

        long oldVal = question.OptimalDefault ?? _templat[b.DefaultOffset];
        byte oldByte = _templat[b.DefaultOffset];
        _templat[b.DefaultOffset] = unchecked((byte)newValue);
        question.OptimalDefault = newValue;
        foreach (var o in question.Options) o.IsOptimalDefault = o.Value == newValue;
        _dirtyTemplat = true;

        var edit = new SetupEdit
        {
            TargetId = question.Id,
            PropertyName = nameof(SetupQuestion.OptimalDefault),
            OldValue = oldVal.ToString(),
            NewValue = newValue.ToString(),
            Description = $"Phoenix Default for '{question.Name}': {oldVal} -> {newValue}",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            _templat[b.DefaultOffset] = oldByte;
            question.OptimalDefault = oldVal;
            foreach (var o in question.Options) o.IsOptimalDefault = o.Value == oldVal;
        });

        message = edit.Description;
        return true;
    }

    public bool SetFailsafeDefault(SetupQuestion question, long newValue, out string message) =>
        SetOptimalDefault(question, newValue, out message);

    public bool SetAccessLevel(SetupQuestion question, SetupAccessLevel level, out string message)
    {
        if (question.EngineTag is not PhoenixItemBinding b)
        {
            message = "Phoenix setup item has no editable visibility binding.";
            return false;
        }

        byte oldFlags = _templat[b.FlagsOffset];
        SetupAccessLevel oldLevel = question.AccessLevel;
        SetupVisibility oldVis = question.Visibility;

        // Phoenix TEMPLAT flags: Bit 0 (0x01) = Visible, Bit 1 (0x02) = Suppressed/Hidden, Bit 2 (0x04) = ReadOnly
        byte newFlags = level switch
        {
            SetupAccessLevel.Hidden => (byte)((oldFlags & ~0x07) | 0x02),
            SetupAccessLevel.Oem => (byte)((oldFlags & ~0x07) | 0x05),    // Visible + ReadOnly
            _ => (byte)((oldFlags & ~0x07) | 0x01),                        // Visible + Editable
        };

        _templat[b.FlagsOffset] = newFlags;
        question.AccessLevel = level;
        question.Visibility = level == SetupAccessLevel.Hidden
            ? SetupVisibility.Suppressed
            : level == SetupAccessLevel.Oem
                ? SetupVisibility.ShowOnly
                : SetupVisibility.Normal;

        // If this question's parent menu was hidden, also unhide the menu entry in Major Offset Jump Table
        SetupForm? parent = question.ParentForm;
        SetupMenuEntry? menuEntry = parent != null ? _menuEntries.FirstOrDefault(m => m.FormId == parent.FormId) : null;
        byte? oldMenuFlags = null;
        int menuFlagOff = -1;
        if (level != SetupAccessLevel.Hidden && menuEntry != null && !menuEntry.IsVisible && menuEntry.EntryOffset >= 0 && menuEntry.EntryOffset + 4 < _templat.Length)
        {
            menuFlagOff = menuEntry.EntryOffset + 4;
            oldMenuFlags = _templat[menuFlagOff];
            _templat[menuFlagOff] = (byte)((oldMenuFlags.Value & ~0x02) | 0x01);
            menuEntry.IsVisible = true;
            if (parent != null)
            {
                parent.AccessLevel = SetupAccessLevel.User;
                parent.Visibility = SetupVisibility.Normal;
            }
        }

        foreach (var s in question.Suppressions)
            s.Active = level == SetupAccessLevel.Hidden;
        _dirtyTemplat = true;

        var edit = new SetupEdit
        {
            TargetId = question.Id,
            PropertyName = nameof(SetupQuestion.AccessLevel),
            OldValue = oldLevel.ToString(),
            NewValue = level.ToString(),
            Description = $"Phoenix TEMPLAT visibility for '{question.Name}': {oldLevel} -> {level}",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            _templat[b.FlagsOffset] = oldFlags;
            question.AccessLevel = oldLevel;
            question.Visibility = oldVis;
            foreach (var s in question.Suppressions)
                s.Active = (oldVis & SetupVisibility.Suppressed) != 0;
            if (oldMenuFlags.HasValue && menuFlagOff >= 0)
            {
                _templat[menuFlagOff] = oldMenuFlags.Value;
                if (menuEntry != null) menuEntry.IsVisible = false;
                if (parent != null)
                {
                    parent.AccessLevel = SetupAccessLevel.Hidden;
                    parent.Visibility = SetupVisibility.Suppressed;
                }
            }
        });

        message = edit.Description;
        return true;
    }

    public bool SetSuppressionActive(SetupSuppression suppression, bool active, out string message)
    {
        if (suppression.EngineTag is not SetupQuestion q)
        {
            message = "Suppression is not bound to an editable Phoenix TEMPLAT item.";
            return false;
        }
        return SetAccessLevel(q, active ? SetupAccessLevel.Hidden : SetupAccessLevel.User, out message);
    }

    public bool RenameString(ushort stringId, string newText, out string message)
    {
        if (_stringsBuf == null || !_strings.TryGetValue(stringId, out var slot))
        {
            message = $"String ID 0x{stringId:X4} not found in Phoenix STRINGS0.ROM.";
            return false;
        }

        byte[] bytes = Encoding.ASCII.GetBytes(newText);
        if (bytes.Length > slot.MaxByteLength)
        {
            message = $"New text ({bytes.Length}B) exceeds STRINGS0 in-place capacity ({slot.MaxByteLength}B).";
            return false;
        }

        string oldText = slot.Text;
        byte[] oldSlice = _stringsBuf.AsSpan(slot.Offset, slot.MaxByteLength).ToArray();
        if (!LegacyBinaryHelpers.WriteAsciiInPlace(_stringsBuf, slot.Offset, slot.MaxByteLength, newText, 0x00))
        {
            message = $"Phoenix STRINGS0 slot 0x{stringId:X4} at +0x{slot.Offset:X} ({slot.MaxByteLength}B) cannot hold '{newText}'.";
            return false;
        }
        slot.Text = newText;
        RefreshStrings(stringId, newText);
        _dirtyStrings = true;

        var edit = new SetupEdit
        {
            TargetId = $"PSTR_0x{stringId:X4}",
            PropertyName = "String",
            OldValue = oldText,
            NewValue = newText,
            Description = $"Phoenix STRINGS0 0x{stringId:X4}: '{oldText}' -> '{newText}'",
        };
        _pendingEdits.Add(edit);
        _undoStack.Push(() =>
        {
            oldSlice.CopyTo(_stringsBuf.AsSpan(slot.Offset));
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

    private void ParseStrings(byte[] buf)
    {
        int off = LegacyBinaryHelpers.IndexOfAscii(buf, StringsMagic);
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
                    int next = i + 1 < count
                        ? off + BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(tableOff + (i + 1) * 2, 2))
                        : buf.Length;
                    // QC F14: a malformed / truncated PSTR offset table can point the next entry past the end of the
                    // buffer. Ignore out-of-range offsets and clamp the slot to the remaining buffer.
                    if (next > buf.Length) next = end + 1;
                    int maxLen = Math.Min(Math.Max(end - abs, Math.Max(0, next - abs - 1)), buf.Length - abs);
                    _strings[(ushort)(i + 1)] = new StringSlot
                    {
                        StringId = (ushort)(i + 1),
                        Offset = abs,
                        MaxByteLength = maxLen,
                        Text = Encoding.ASCII.GetString(buf, abs, end - abs),
                    };
                }
                _diagnostics.Add($"Parsed {_strings.Count} Phoenix STRINGS0 entries.");
                return;
            }
        }

        // Fallback ASCII scan
        ushort id = 1;
        int pos = 0;
        while (pos < buf.Length && id < 4096)
        {
            if (buf[pos] < 0x20 || buf[pos] > 0x7E) { pos++; continue; }
            int start = pos;
            while (pos < buf.Length && buf[pos] >= 0x20 && buf[pos] <= 0x7E) pos++;
            if (pos < buf.Length && buf[pos] == 0 && pos - start >= 2)
            {
                _strings[id] = new StringSlot
                {
                    StringId = id,
                    Offset = start,
                    MaxByteLength = pos - start,
                    Text = Encoding.ASCII.GetString(buf, start, pos - start),
                };
                id++;
            }
            pos++;
        }
    }

    private void ParseBcpVpdDmiStrings(byte[] vpd)
    {
        // BCPVPD layout: 8-byte BCP header ("BCPVPD", ver, len), followed by tagged NUL-terminated DMI fields or Key=Value strings
        int pos = 8;
        int idx = 0;
        while (pos < vpd.Length)
        {
            if (vpd[pos] < 0x20 || vpd[pos] > 0x7E) { pos++; continue; }
            int start = pos;
            while (pos < vpd.Length && vpd[pos] >= 0x20 && vpd[pos] <= 0x7E) pos++;
            if (pos < vpd.Length && vpd[pos] == 0 && pos - start >= 3)
            {
                int padEnd = pos;
                while (padEnd < vpd.Length && vpd[padEnd] == 0) padEnd++;
                string raw = Encoding.ASCII.GetString(vpd, start, pos - start);
                int eq = raw.IndexOf('=');
                if (eq > 0)
                {
                    string key = raw[..eq];
                    string val = raw[(eq + 1)..];
                    int valOff = start + eq + 1;
                    int maxLen = Math.Max(val.Length, Math.Max(0, padEnd - valOff - 1));
                    _dmiStrings[key] = new DmiStringSlot { Key = key, OffsetInVpd = valOff, MaxByteLength = maxLen, Value = val };
                }
                else
                {
                    string key = idx switch { 0 => "Manufacturer", 1 => "Product", 2 => "Version", 3 => "SerialNumber", _ => $"VPD_{idx}" };
                    int maxLen = Math.Max(raw.Length, Math.Max(0, padEnd - start - 1));
                    _dmiStrings[key] = new DmiStringSlot { Key = key, OffsetInVpd = start, MaxByteLength = maxLen, Value = raw };
                    idx++;
                }
            }
            pos++;
        }
    }

    /// <summary>
    /// Parses Phoenix TEMPLAT0 Major Offset Jump Table &amp; Item Records:
    /// Header: "PTMP" (4B), uint16 menuCount, uint16 itemCount
    /// Major Offset Jump Table (8B per menu): uint16 menuId, uint16 titleStrId, byte flags (Bit0=Visible, Bit1=Hidden), byte reserved, uint16 targetOffset
    /// Item record (20B):
    ///   0x00 uint16 tokenId
    ///   0x02 uint16 menuId
    ///   0x04 uint16 labelStrId
    ///   0x06 uint16 helpStrId
    ///   0x08 byte   itemType (1=OneOf, 2=Numeric, 3=CheckBox, 5=SubmenuRef)
    ///   0x09 byte   flags (Bit0=Visible, Bit1=Suppressed/Hidden, Bit2=ReadOnly)
    ///   0x0A byte   defaultValue
    ///   0x0B byte   minValue
    ///   0x0C byte   maxValue
    ///   0x0D byte   optionCount
    ///   0x0E uint16 firstOptStrId
    ///   0x10 uint16 nvramOffset
    ///   0x12 uint16 targetMenuId
    /// </summary>
    private void ParseTemplate(byte[] buf)
    {
        int off = LegacyBinaryHelpers.IndexOfAscii(buf, TemplateMagic);
        if (off < 0 || off + 8 > buf.Length)
        {
            _diagnostics.Add("No structured Phoenix TEMPLAT0 jump table located.");
            return;
        }

        ushort menuCount = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 4, 2));
        ushort itemCount = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 6, 2));
        int cursor = off + 8;

        if (cursor + menuCount * 8 + itemCount * 20 > buf.Length)
        {
            _diagnostics.Add($"Phoenix TEMPLAT0 table at 0x{off:X} exceeds module bounds.");
            return;
        }

        var formMap = new Dictionary<ushort, SetupForm>();
        for (int i = 0; i < menuCount; i++)
        {
            int mOff = cursor;
            ushort menuId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(mOff + 0, 2));
            ushort titleId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(mOff + 2, 2));
            byte flags = buf[mOff + 4];
            bool visible = (flags & 0x01) != 0 && (flags & 0x02) == 0;

            var form = new SetupForm
            {
                FormId = menuId,
                TitleStringId = titleId,
                Title = ResolveString(titleId, $"Menu {menuId}"),
                SourceModule = "Phoenix TEMPLAT0.ROM",
                AccessLevel = visible ? SetupAccessLevel.User : SetupAccessLevel.Hidden,
                Visibility = visible ? SetupVisibility.Normal : SetupVisibility.Suppressed,
            };
            _forms.Add(form);
            formMap[menuId] = form;
            _menuEntries.Add(new SetupMenuEntry
            {
                EntryOffset = mOff,
                FormId = menuId,
                Title = form.Title,
                IsVisible = visible,
            });
            cursor += 8;
        }

        int suppIdx = 0;
        for (int i = 0; i < itemCount; i++)
        {
            int r = cursor;
            ushort tokenId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(r + 0x00, 2));
            ushort menuId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(r + 0x02, 2));
            ushort labelId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(r + 0x04, 2));
            ushort helpId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(r + 0x06, 2));
            byte itemType = buf[r + 0x08];
            byte flags = buf[r + 0x09];
            byte defVal = buf[r + 0x0A];
            byte minVal = buf[r + 0x0B];
            byte maxVal = buf[r + 0x0C];
            byte optCount = buf[r + 0x0D];
            ushort firstOptStr = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(r + 0x0E, 2));
            ushort nvOff = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(r + 0x10, 2));
            ushort targetMenu = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(r + 0x12, 2));

            bool hidden = (flags & 0x02) != 0 || (flags & 0x01) == 0;
            bool readOnly = (flags & 0x04) != 0;

            var access = hidden ? SetupAccessLevel.Hidden : readOnly ? SetupAccessLevel.Oem : SetupAccessLevel.User;
            var vis = hidden ? SetupVisibility.Suppressed : readOnly ? SetupVisibility.ShowOnly : SetupVisibility.Normal;
            var kind = itemType switch
            {
                1 => SetupQuestionKind.OneOf,
                2 => SetupQuestionKind.Numeric,
                3 => SetupQuestionKind.CheckBox,
                5 => SetupQuestionKind.SubmenuRef,
                _ => SetupQuestionKind.OneOf,
            };

            var q = new SetupQuestion
            {
                Id = $"PHX_T{tokenId:X4}",
                QuestionId = tokenId,
                Kind = kind,
                Name = ResolveString(labelId, $"Token 0x{tokenId:X4}"),
                Help = ResolveString(helpId, ""),
                PromptStringId = labelId,
                HelpStringId = helpId,
                AccessLevel = access,
                Visibility = vis,
                OptimalDefault = defVal,
                FailsafeDefault = defVal,
                MinValue = minVal,
                MaxValue = maxVal,
                Step = 1,
                TargetFormId = targetMenu != 0 ? targetMenu : null,
                BinaryOffset = r,
                VarRef = new SetupVarRef
                {
                    IsLegacyCmos = true,
                    VarStoreName = "BCPNV",
                    ByteOffset = nvOff,
                    LegacyTokenId = tokenId,
                    BitWidth = 8,
                },
                EngineTag = new PhoenixItemBinding
                {
                    FlagsOffset = r + 0x09,
                    DefaultOffset = r + 0x0A,
                },
            };

            for (int o = 0; o < optCount; o++)
            {
                ushort sid = (ushort)(firstOptStr + o);
                long v = minVal + o;
                q.Options.Add(new SetupOption
                {
                    StringId = sid,
                    Text = ResolveString(sid, $"Option {v}"),
                    Value = v,
                    IsOptimalDefault = v == defVal,
                    IsFailsafeDefault = v == defVal,
                });
            }

            if (hidden)
            {
                var supp = new SetupSuppression
                {
                    Index = suppIdx++,
                    Effect = SetupVisibility.Suppressed,
                    StartOffset = r + 0x09,
                    EndOffset = r + 0x0A,
                    Active = true,
                    CanToggle = true,
                    ConditionSummary = $"Phoenix TEMPLAT0 Hidden (Flags=0x{flags:X2}, Token=0x{tokenId:X4})",
                    EngineTag = q,
                };
                supp.ReferencedQuestionIds.Add(tokenId);
                q.Suppressions.Add(supp);
                _suppressions.Add(supp);
            }

            if (formMap.TryGetValue(menuId, out var parentForm))
            {
                q.ParentForm = parentForm;
                parentForm.Questions.Add(q);
            }
            _allQuestions.Add(q);
            cursor += 20;
        }

        _diagnostics.Add($"Parsed {_forms.Count} Phoenix menus and {_allQuestions.Count} items ({_suppressions.Count} hidden).");
    }

    private string ResolveString(ushort id, string fallback) =>
        _strings.TryGetValue(id, out var s) ? s.Text : fallback;

    private void RefreshStrings(ushort id, string newText)
    {
        foreach (var f in _forms) if (f.TitleStringId == id) f.Title = newText;
        foreach (var q in _allQuestions)
        {
            if (q.PromptStringId == id) q.Name = newText;
            if (q.HelpStringId == id) q.Help = newText;
            foreach (var o in q.Options) if (o.StringId == id) o.Text = newText;
        }
    }
}
