using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// ASRock Z490 (AQUA-class AMI Aptio V) locked-CPU BCLK unlock.
///
/// The mod has four parts, all reproduced here:
///  1. Setup IFR: the "BCLK Frequency" / "BCLK PCIE/DMI Frequency" numeric items sit behind
///     SuppressIf / GrayOutIf conditions that compare hidden 8-bit helper variables
///     (aDefaultSetupConfig[0], SetupCpuFeatures[0x03]/[0x2E], SystemAccess[0]) against 0 or 1.
///     Those comparisons are rewritten to 0xFFFF (impossible for an 8-bit field) so the blocking
///     terms can never be true — the items show up on locked CPUs too.
///  2. Setup PE32: the code that clamps the Setup "BCLK Frequency" value after reading
///     MSR 0x194 (FLEX_RATIO) uses a 102.9375 MHz ceiling (0x0FB4FF in 10 kHz units); it is raised
///     to 150 MHz (0x16E360). Two compiled forms exist: the AQUA 1.40-1.60 "mov eax,imm32 + shr/and/cmp
///     tail" form and the newer Z490 AQUA 1.90+/Taichi/Steel Legend/Extreme4 "cmp dword [r8+disp], threshold;
///     jb; mov dword [r8+disp], ceiling" form (both immediates are patched: compare -> 0x16E361,
///     store -> 0x16E360).
///  3. FSP-M UPD defaults: the ASRock "CMLUPD_M" template bytes 0x1E2 (1 -> 0) and 0x1F0 (0 -> 1).
///  4. FspInitPreMem: the two "movzx eax, byte [edi+0x1E2/0x1F0]" reads that map those template
///     fields into a UPD flag dword (bit1 / bit19) are replaced with MOV EAX,0 / MOV EAX,1.
///
/// Gate: the image must carry the ASRock vendor string AND a positive Z490 / Comet Lake identity
/// (the "$CMLFSP$" FSP marker or a "Z490" board string). ASRock Z390 (CFL), Z590 (RKL) and Z97
/// images are rejected even though they share the BCLK condition layout.
///
/// Hardware notes (no firmware change can replace them): the board has an external SMBus clock
/// generator; program CPU BCLK at SMBus 0x2D/0x2E and PCIe BCLK at 0x36/0x37 from the OS, raising
/// both together (PCIe BCLK is the limiting side). Flash through USB BIOS Flashback (file named
/// creative.rom); the official BIOS is the recovery path. Boards without the clock generator still
/// stop around 102.75 MHz.
/// </summary>
public sealed class AsrockZ490BclkUnlockRecipe : IModRecipe
{
    private const uint ClampOldDefault = 0x000FB4FF; // 102.9375 MHz in 10 kHz units
    private const uint ClampNew = 0x0016E360;        // 150.0 MHz in 10 kHz units

    private static readonly byte[] ClampTail =
        { 0x48, 0xC1, 0xEF, 0x11, 0x40, 0x80, 0xE7, 0x07, 0x40, 0x80, 0xFF, 0x07 };
    private static readonly byte[] Rdmsr194 = { 0xB9, 0x94, 0x01, 0x00, 0x00, 0x0F, 0x32 };

    private static readonly byte[] FspInitPat1 =
        { 0x0F, 0xB6, 0x87, 0xE2, 0x01, 0x00, 0x00, 0x03, 0xC0, 0x33, 0x43, 0x1C, 0x83, 0xE0, 0x02, 0x31, 0x43, 0x1C };
    private static readonly byte[] FspInitPat2 =
        { 0x0F, 0xB6, 0x87, 0xF0, 0x01, 0x00, 0x00, 0xC1, 0xE0, 0x13, 0x33, 0x43, 0x1C, 0x25, 0x00, 0x00, 0x08, 0x00, 0x31, 0x43, 0x1C };
    private static readonly byte[] FspInitNew1 = { 0xB8, 0x00, 0x00, 0x00, 0x00, 0x90, 0x90 };
    private static readonly byte[] FspInitNew2 = { 0xB8, 0x01, 0x00, 0x00, 0x00, 0x90, 0x90 };

    private static readonly byte[] UpdTemplateMarker = Encoding.ASCII.GetBytes("CMLUPD_M");
    private static readonly byte[] AsrockMarker = Encoding.ASCII.GetBytes("ASRock");
    private static readonly byte[] CmlFspMarker = Encoding.ASCII.GetBytes("$CMLFSP$");
    private static readonly byte[] Z490BoardMarker = Encoding.ASCII.GetBytes("Z490");

    public string Id => "uefi.asrock-z490-bclk-unlock";
    public string Name => "ASRock Z490 BCLK Unlock (hidden BCLK items + 150 MHz clamp)";
    public string Description =>
        "Locked-Comet-Lake BCLK unlock for ASRock Z490 (AQUA-class) AMI Aptio V BIOS: neutralises the IFR " +
        "SuppressIf/GrayOutIf conditions that hide the BCLK Frequency / BCLK PCIE/DMI Frequency items, raises the " +
        "MSR 0x194 FLEX_RATIO-gated setup clamp from 102.9375 MHz to 150 MHz, and lifts the two FSP-M UPD BCLK bits " +
        "(CMLUPD_M template + FspInitPreMem). The external SMBus clock generator is programmed from the OS afterwards " +
        "(CPU BCLK 0x2D/0x2E, PCIe BCLK 0x36/0x37). Flash via USB BIOS Flashback.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    // ------------------------------------------------------------------ scan model

    private sealed class BlobEditPlan
    {
        public int Offset { get; init; }
        public byte[] New { get; init; } = Array.Empty<byte>();
        public string Description { get; init; } = "";
    }

    private sealed class RawEditPlan
    {
        public int Offset { get; init; }
        public byte[] Old { get; init; } = Array.Empty<byte>();
        public byte[] New { get; init; } = Array.Empty<byte>();
        public string Description { get; init; } = "";
    }

    private sealed class Scan
    {
        public bool Asrock;
        public bool CometLakeIdentity;
        public int IfrScopes;
        public int IfrSuppressed;
        public int IfrGrayed;
        public int IfrOperands;
        public int IfrAlreadyDead;
        public bool ClampFound;
        public int ClampEdits;
        public bool ClampIsPair;
        public uint ClampOld;
        public bool ClampAt150;
        public bool FspTemplateFound;
        public bool TemplateEdit1E2;
        public bool TemplateEdit1F0;
        public bool FspInitFound;
        public int FspInitEdits;
        public readonly List<BlobEditPlan> BlobEdits = new();
        public readonly List<RawEditPlan> RawEdits = new();
        public int TemplateEdits => (TemplateEdit1E2 ? 1 : 0) + (TemplateEdit1F0 ? 1 : 0);
        public int TotalEdits => BlobEdits.Count + RawEdits.Count;
    }

    private sealed class TreeNode
    {
        public byte Code;
        public IfrOp? Op;
        public TreeNode? A;
        public TreeNode? B;
    }

    private static string CleanName(string s) =>
        s.Replace('\u001b', ' ').Replace('{', ' ').Replace('}', ' ');

    private static bool IsBclkFrequencyName(string cleaned) =>
        cleaned.Contains("BCLK", StringComparison.OrdinalIgnoreCase) &&
        cleaned.Contains("Frequency", StringComparison.OrdinalIgnoreCase);

    /// <summary>Postfix (EqIdVal / And / Or) expression -> the leaves whose comparison must be made impossible so the
    /// whole expression can never be true (And: falsify one side, Or: falsify both sides). Null when unsupported.</summary>
    private static List<IfrOp>? MakeFalseLeaves(List<IfrOp> expr)
    {
        var stack = new Stack<TreeNode>();
        foreach (var op in expr)
        {
            if (op.Code == 0x12) stack.Push(new TreeNode { Code = 0x12, Op = op });
            else if (op.Code is 0x15 or 0x16)
            {
                if (stack.Count < 2) return null;
                var b = stack.Pop();
                var a = stack.Pop();
                stack.Push(new TreeNode { Code = op.Code, A = a, B = b });
            }
            else return null;
        }
        if (stack.Count != 1) return null;

        var leaves = new List<IfrOp>();
        void MakeFalse(TreeNode n)
        {
            if (n.Code == 0x12) { if (n.Op != null) leaves.Add(n.Op); }
            else if (n.Code == 0x15) MakeFalse(n.A!);
            else { MakeFalse(n.A!); MakeFalse(n.B!); }
        }
        MakeFalse(stack.Peek());
        return leaves;
    }

    private static int FindBytes(byte[] hay, byte[] needle)
    {
        if (needle.Length == 0 || hay.Length < needle.Length) return -1;
        for (int i = 0; i + needle.Length <= hay.Length; i++)
            if (hay.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        return -1;
    }

    // ------------------------------------------------------------------ clamp recognisers

    /// <summary>Form A (AQUA 1.40-1.60, Z490 Pro4 1.50): <c>B8 imm32</c> followed by the
    /// <c>shr rdi,0x11; and dil,7; cmp dil,7</c> tail, with an <c>rdmsr 0x194</c> in the preceding 40 bytes.</summary>
    private static bool TryScanClampFormA(byte[] blob, Scan s)
    {
        for (int i = 0; i + 5 + ClampTail.Length <= blob.Length; i++)
        {
            if (blob[i] != 0xB8) continue;
            if (!blob.AsSpan(i + 5, ClampTail.Length).SequenceEqual(ClampTail)) continue;
            bool rdmsrPre = false;
            for (int j = Math.Max(0, i - 40); j + Rdmsr194.Length <= i; j++)
                if (blob.AsSpan(j, Rdmsr194.Length).SequenceEqual(Rdmsr194)) { rdmsrPre = true; break; }
            if (!rdmsrPre) continue;

            uint imm = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(i + 1, 4));
            if (imm < 0x10000 || imm > 0x400000) continue; // plausible 10 kHz-units ceiling (6.5..400 MHz)
            s.ClampFound = true;
            s.ClampOld = imm;
            s.ClampAt150 = imm == ClampNew;
            if (imm != ClampNew)
            {
                s.ClampEdits++;
                s.BlobEdits.Add(new BlobEditPlan
                {
                    Offset = i + 1,
                    New = BitConverter.GetBytes(ClampNew),
                    Description = $"Setup PE32: BCLK clamp {imm / 10000.0:0.####} -> 150 MHz (MSR 0x194 FLEX_RATIO gate)",
                });
            }
            return true;
        }
        return false;
    }

    /// <summary>Form C (Z490 AQUA 1.90/2.10, Z490 Taichi 1.90, Steel Legend 1.90, Extreme4 1.70):
    /// <c>41 81 B8 disp32 cmpImm32</c> (cmp dword [r8+disp], ceiling+1) ... <c>41 C7 80 disp32 storeImm32</c>
    /// (mov dword [r8+disp], ceiling) within 32 bytes, after an <c>rdmsr 0x194</c>. Both immediates are patched:
    /// compare -> <c>ClampNew + 1</c>, store -> <c>ClampNew</c>.</summary>
    private static bool TryScanClampFormC(byte[] blob, Scan s)
    {
        for (int i = 0; i + 11 <= blob.Length; i++)
        {
            if (blob[i] != 0x41 || blob[i + 1] != 0x81 || blob[i + 2] != 0xB8) continue;
            uint cmpImm = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(i + 7, 4));
            if (cmpImm < 0x10001 || cmpImm > 0x400001) continue;

            bool rdmsrPre = false;
            for (int j = Math.Max(0, i - 64); j + Rdmsr194.Length <= i; j++)
                if (blob.AsSpan(j, Rdmsr194.Length).SequenceEqual(Rdmsr194)) { rdmsrPre = true; break; }
            if (!rdmsrPre) continue;

            uint disp = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(i + 3, 4));
            int movIdx = -1;
            int movEnd = Math.Min(blob.Length, i + 32);
            for (int k = i + 11; k + 11 <= movEnd; k++)
            {
                if (blob[k] != 0x41 || blob[k + 1] != 0xC7 || blob[k + 2] != 0x80) continue;
                if (BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(k + 3, 4)) == disp) { movIdx = k; break; }
            }
            if (movIdx < 0) continue;

            uint storeImm = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(movIdx + 7, 4));
            if (storeImm < 0x10000 || storeImm > 0x400000) continue;
            if (storeImm + 1 != cmpImm) continue; // the compare is the (ceiling + 1) threshold

            s.ClampFound = true;
            s.ClampIsPair = true;
            s.ClampOld = storeImm;
            s.ClampAt150 = storeImm == ClampNew && cmpImm == ClampNew + 1;
            if (storeImm != ClampNew)
            {
                s.ClampEdits++;
                s.BlobEdits.Add(new BlobEditPlan
                {
                    Offset = movIdx + 7,
                    New = BitConverter.GetBytes(ClampNew),
                    Description = $"Setup PE32: BCLK clamp store [r8+0x{disp:X}] {storeImm / 10000.0:0.####} -> 150 MHz (MSR 0x194 FLEX_RATIO gate)",
                });
            }
            if (cmpImm != ClampNew + 1)
            {
                s.ClampEdits++;
                s.BlobEdits.Add(new BlobEditPlan
                {
                    Offset = i + 7,
                    New = BitConverter.GetBytes(ClampNew + 1),
                    Description = $"Setup PE32: BCLK clamp compare [r8+0x{disp:X}] {cmpImm / 10000.0:0.####} -> 150 MHz threshold (MSR 0x194 FLEX_RATIO gate)",
                });
            }
            return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ scan

    private static Scan ScanImage(IFirmwareImage image, UefiSetupModel setup)
    {
        var s = new Scan();
        byte[] raw = image.RawBytes;
        s.Asrock = FindBytes(raw, AsrockMarker) >= 0;
        s.CometLakeIdentity = FindBytes(raw, CmlFspMarker) >= 0 || FindBytes(raw, Z490BoardMarker) >= 0;

        byte[] blob = setup.GetSetupBlobSnapshot();

        // 1) IFR: neutralise the blocking EqIdVal comparisons around the BCLK frequency items.
        var seenValOffsets = new HashSet<int>();
        var seenScopes = new HashSet<BSupp>();
        foreach (var q in setup.AllQuestions)
        {
            string nm = CleanName(q.Name);
            if (!IsBclkFrequencyName(nm)) continue;

            foreach (var sup in q.Suppressions)
            {
                if (sup.Effect != SetupVisibility.Suppressed && sup.Effect != SetupVisibility.GrayedOut) continue;
                if (sup.EngineTag is not BSupp bs || bs.Ops == null || bs.OpIdx < 0) continue;
                if (!CondEval.TryGetConditionRange(bs.Ops, bs.OpIdx, out int cs, out int ce)) continue;

                var expr = new List<IfrOp>();
                bool pure = true;
                for (int k = cs; k < ce; k++)
                {
                    var op = bs.Ops[k];
                    if (op.Code == 0x29) continue; // trailing End that closes the condition scope
                    if (op.Code is not (0x12 or 0x15 or 0x16)) { pure = false; break; }
                    expr.Add(op);
                }
                if (!pure || expr.Count == 0) continue;

                var leaves = MakeFalseLeaves(expr);
                if (leaves == null) continue;

                bool scopeEdited = false;
                foreach (var leaf in leaves)
                {
                    if (leaf.DataLen < 4) continue;
                    int valOff = leaf.DataOff + 2;
                    if (valOff + 2 > blob.Length) continue;
                    ushort qid = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(leaf.DataOff, 2));
                    ushort oldVal = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(valOff, 2));

                    // The comparison value is only impossible when the referenced helper field is narrower than 16 bits.
                    var helper = setup.AllQuestions.FirstOrDefault(x => x.QuestionId == qid);
                    bool narrow = helper != null &&
                                  ((helper.VarRef?.BitWidth ?? 16) <= 8 || (helper.MaxValue ?? 0xFFFF) <= 255);
                    if (!narrow) continue;

                    if (oldVal == 0xFFFF)
                    {
                        if (seenValOffsets.Add(valOff)) s.IfrAlreadyDead++;
                        continue;
                    }
                    if (!seenValOffsets.Add(valOff)) { scopeEdited = true; continue; }

                    s.BlobEdits.Add(new BlobEditPlan
                    {
                        Offset = valOff,
                        New = new byte[] { 0xFF, 0xFF },
                        Description = $"IFR: EqIdVal helper 0x{qid:X4} {oldVal} -> 0xFFFF ({sup.Effect} scope gating '{nm.Trim()}')",
                    });
                    scopeEdited = true;
                }
                if (scopeEdited && seenScopes.Add(bs))
                {
                    s.IfrScopes++;
                    if (sup.Effect == SetupVisibility.GrayedOut) s.IfrGrayed++; else s.IfrSuppressed++;
                }
            }
        }
        s.IfrOperands = s.BlobEdits.Count;

        // 2) Setup PE32: the MSR 0x194 FLEX_RATIO-gated BCLK clamp immediate(s) - two compiled forms.
        if (!TryScanClampFormA(blob, s))
            TryScanClampFormC(blob, s);

        // 3) FSP-M UPD defaults template ("CMLUPD_M") — byte 0x1E2 -> 0, byte 0x1F0 -> 1.
        int hit = FindBytes(raw, UpdTemplateMarker);
        if (hit >= 0 && hit + 0x1F1 <= raw.Length && raw[hit] == (byte)'C')
        {
            byte b1 = raw[hit + 0x1E2];
            byte b2 = raw[hit + 0x1F0];
            if (b1 <= 1 && b2 <= 1)
            {
                s.FspTemplateFound = true;
                if (b1 != 0x00)
                {
                    s.TemplateEdit1E2 = true;
                    s.RawEdits.Add(new RawEditPlan
                    {
                        Offset = hit + 0x1E2, Old = new[] { b1 }, New = new byte[] { 0x00 },
                        Description = "CMLUPD_M FSP-M UPD template byte 0x1E2 -> 0",
                    });
                }
                if (b2 != 0x01)
                {
                    s.TemplateEdit1F0 = true;
                    s.RawEdits.Add(new RawEditPlan
                    {
                        Offset = hit + 0x1F0, Old = new[] { b2 }, New = new byte[] { 0x01 },
                        Description = "CMLUPD_M FSP-M UPD template byte 0x1F0 -> 1",
                    });
                }
            }
        }

        // 4) FspInitPreMem: force the UPD flag dword bits from the same two template bytes.
        int h1 = FindBytes(raw, FspInitPat1);
        int h2 = FindBytes(raw, FspInitPat2);
        if (h1 >= 0)
        {
            s.FspInitFound = true;
            s.FspInitEdits++;
            s.RawEdits.Add(new RawEditPlan
            {
                Offset = h1, Old = FspInitPat1[..7], New = FspInitNew1,
                Description = "FspInitPreMem: FSP-M UPD flag bit1 = 0 (template field 0x1E2 ignored)",
            });
        }
        if (h2 >= 0)
        {
            s.FspInitFound = true;
            s.FspInitEdits++;
            s.RawEdits.Add(new RawEditPlan
            {
                Offset = h2, Old = FspInitPat2[..7], New = FspInitNew2,
                Description = "FspInitPreMem: FSP-M UPD flag bit19 = 1 (template field 0x1F0 ignored)",
            });
        }

        return s;
    }

    // ------------------------------------------------------------------ messages

    private static string TemplateSummary(Scan s)
    {
        if (s.TemplateEdit1E2 && s.TemplateEdit1F0) return "0x1E2 -> 0, 0x1F0 -> 1";
        if (s.TemplateEdit1E2) return "0x1E2 -> 0";
        if (s.TemplateEdit1F0) return "0x1F0 -> 1";
        return "";
    }

    private static string BuildAlreadyMessage(Scan s)
    {
        bool anyEvidence = s.IfrAlreadyDead > 0 || s.ClampFound || s.FspTemplateFound;
        if (!anyEvidence)
            return "No ASRock Z490 BCLK unlock pattern found (BCLK condition scopes: 0, MSR 0x194 clamp pattern: missing).";

        var parts = new List<string>();
        if (s.IfrAlreadyDead > 0)
            parts.Add($"{s.IfrAlreadyDead} IFR EqIdVal operand(s) already 0xFFFF");
        if (s.ClampFound)
            parts.Add(s.ClampAt150
                ? "MSR 0x194 clamp already at 150 MHz"
                : $"MSR 0x194 clamp at {s.ClampOld / 10000.0:0.####} MHz");
        else
            parts.Add("MSR 0x194 clamp pattern not found - BCLK ceiling stays at the stock value");
        if (s.FspTemplateFound)
            parts.Add(s.TemplateEdits == 0
                ? "FSP-M UPD template already at target"
                : "FSP-M UPD template");

        return "ASRock Z490 BCLK unlock already applied: " + string.Join("; ", parts) +
               (s.ClampFound && s.ClampAt150 && s.TemplateEdits == 0 ? " - nothing to change." : ".");
    }

    private static string MissingClampWarning =>
        "MSR 0x194 BCLK clamp pattern not found - the firmware BCLK ceiling stays at the stock value; " +
        "only the IFR / FSP-M UPD edits are applied.";

    private static string TemplateOnlyWarning =>
        "FspInitPreMem BCLK bit-forcing pattern not found - only the CMLUPD_M template byte(s) are changed " +
        "(template-only FSP-M edit on this build).";

    // ------------------------------------------------------------------ recipe contract

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "No editable UEFI HII/IFR Setup model found." };

        var s = ScanImage(image, setup);
        if (!s.Asrock)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "ASRock firmware not detected (vendor string missing) - this recipe targets the ASRock Z490 " +
                          "(AQUA-class) AMI Aptio V BCLK unlock layout.",
            };
        if (!s.CometLakeIdentity)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "ASRock firmware detected, but no Z490 / Comet Lake identity ($CMLFSP$ FSP marker or Z490 board " +
                          "string) - this recipe targets ASRock Z490 (AQUA-class) AMI Aptio V BCLK layouts only; " +
                          "Z390 / Z590 / Z97 and other generations are not supported.",
            };
        if (s.TotalEdits == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = BuildAlreadyMessage(s) };

        var summaryParts = new List<string>
        {
            $"ASRock Z490 BCLK unlock: {s.IfrScopes} IFR scope(s) neutralised ({s.IfrSuppressed} SuppressIf, " +
            $"{s.IfrGrayed} GrayOutIf; {s.IfrOperands} EqIdVal operand(s) -> 0xFFFF)",
        };
        if (s.ClampFound)
            summaryParts.Add($"clamp {s.ClampOld / 10000.0:0.####} -> 150 MHz");
        if (s.TemplateEdits > 0)
            summaryParts.Add($"FSP-M UPD template {TemplateSummary(s)}");
        if (s.FspInitFound)
            summaryParts.Add($"FspInitPreMem bit forcing ({s.FspInitEdits} site(s))");

        var p = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = string.Join(", ", summaryParts) + ".",
        };
        if (s.IfrScopes > 0)
            p.PlannedSteps.Add($"IFR: rewrite {s.IfrOperands} EqIdVal operand(s) to 0xFFFF in {s.IfrScopes} " +
                               $"SuppressIf/GrayOutIf scope(s) gating the BCLK Frequency / BCLK PCIE/DMI Frequency items " +
                               $"(the blocking terms can never be true, so locked CPUs see the items).");
        if (s.ClampEdits > 0)
        {
            if (s.ClampIsPair)
                p.PlannedSteps.Add($"Setup PE32: BCLK clamp compare immediate {s.ClampOld + 1:X} -> {ClampNew + 1:X} " +
                                   $"and store immediate {s.ClampOld:X} -> {ClampNew:X} " +
                                   $"({s.ClampOld / 10000.0:0.####} -> 150 MHz).");
            else
                p.PlannedSteps.Add($"Setup PE32: BCLK clamp immediate {s.ClampOld:X} -> {ClampNew:X} " +
                                   $"({s.ClampOld / 10000.0:0.####} -> 150 MHz).");
        }
        if (s.TemplateEdits > 0)
        {
            string bytes = s.TemplateEdit1E2 && s.TemplateEdit1F0
                ? "byte 0x1E2 -> 0, byte 0x1F0 -> 1"
                : s.TemplateEdit1E2
                    ? "byte 0x1E2 -> 0"
                    : "byte 0x1F0 -> 1";
            p.PlannedSteps.Add($"FSP-M UPD defaults: CMLUPD_M template {bytes}.");
        }
        if (s.FspInitFound)
            p.PlannedSteps.Add("FspInitPreMem: force the UPD flag dword bit1 = 0 and bit19 = 1 (MOV EAX,imm + NOPs).");

        p.Warnings.Add("BCLK OC needs the board's external SMBus clock generator: program CPU BCLK (SMBus 0x2D/0x2E) and " +
                       "PCIe BCLK (0x36/0x37) from the OS with an SMBus tool and raise both together - PCIe BCLK is the " +
                       "limiting side; unbuffered clock-gen writes are needed.");
        p.Warnings.Add("Flash via the board's USB BIOS Flashback (FAT32 stick, file named creative.rom, Flashback port); " +
                       "keep the official BIOS for recovery.");
        p.Warnings.Add("Only boards with the external clock generator can go past the UEFI limit - boards without it " +
                       "(e.g. Z590 OC Formula) still halt near 102.75 MHz.");
        if (!s.ClampFound)
            p.Warnings.Add(MissingClampWarning);
        if (s.TemplateEdits > 0 && !s.FspInitFound)
            p.Warnings.Add(TemplateOnlyWarning);
        return p;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "No editable UEFI Setup model loaded." };

        var s = ScanImage(image, setup);
        if (!s.Asrock)
            return new ModRecipeResult { Success = false, Error = "ASRock vendor string not found in the image." };
        if (!s.CometLakeIdentity)
            return new ModRecipeResult
            {
                Success = false,
                Error = "ASRock firmware detected but no Z490 / Comet Lake identity ($CMLFSP$ or Z490 board string) - " +
                        "refusing to edit a non-Z490 ASRock image.",
            };
        if (s.TotalEdits == 0)
            return new ModRecipeResult
            {
                Success = false,
                Error = BuildAlreadyMessage(s),
            };

        foreach (var e in s.BlobEdits)
        {
            if (!setup.ApplySetupBlobRawEdit(e.Offset, e.New, e.Description))
                return new ModRecipeResult
                {
                    Success = false,
                    Error = $"Setup blob edit failed at 0x{e.Offset:X}: {e.Description}",
                };
        }

        var plan = setup.BuildPatchPlan();
        int seq = plan.Operations.Count == 0 ? 0 : plan.Operations.Max(o => o.Sequence);
        foreach (var r in s.RawEdits)
        {
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                TargetSectionOffset = -1,
                Offset = r.Offset,
                PreviousBytes = r.Old,
                NewBytes = r.New,
                Description = r.Description,
                Sequence = ++seq,
            });
        }

        var result = new ModRecipeResult
        {
            Success = !plan.IsEmpty,
            Error = plan.IsEmpty ? "BCLK unlock produced no patch operation." : null,
            Summary = $"Planned {plan.Operations.Count} operation(s): {s.BlobEdits.Count} Setup-blob edit(s) " +
                      $"(IFR operands: {s.IfrOperands}, clamp: {s.ClampEdits}) and {s.RawEdits.Count} raw image edit(s) " +
                      $"(FSP-M UPD template: {s.TemplateEdits}, FspInitPreMem: {s.FspInitEdits}).",
            Plan = plan,
        };
        result.Warnings.Add("After flashing, raise CPU and PCIe BCLK together over SMBus (CPU 0x2D/0x2E, PCIe 0x36/0x37); keep the official BIOS for USB Flashback recovery.");
        if (!s.ClampFound)
            result.Warnings.Add(MissingClampWarning);
        if (s.TemplateEdits > 0 && !s.FspInitFound)
            result.Warnings.Add(TemplateOnlyWarning);
        return result;
    }
}
