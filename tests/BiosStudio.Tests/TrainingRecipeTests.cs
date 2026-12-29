using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// Training recipe wave (research/memory-training-mods-deep-2026-12-27.md §4 C1–C4) — registration, platform gates,
/// option-text resolution, duplicate-copy handling and Apply/UnlockOnly behaviour of the four recipes registered from
/// Recipes\RecipeRegistryTraining.cs:
///   * uefi.intel-training-force-retrain  (C1) — MRC/Memory Fast Boot off, retrain + self-test on, fail policy,
///     MCH Full Check; Z890 SaSetup 'Fast Boot' rename; MRC Memory Scrubbing unlock-only; the Setup-varstore OS
///     "Fast Boot" is never matched;
///   * uefi.amd-training-force-retrain    (C2) — MCR / PDE / DTRR / Memory Fast Boot off, Valid Days = 1,
///     Mem Over Clock Fail Count = 0, retry/prompt; String twin + OC Retry Count skipped;
///   * uefi.intel-training-margin-unlock  (C3) — RMT (+Per Bit/Per Task/Loop Count), Retrain Margin Check, Margin
///     Check Limit=Both, GrayedOut Margin Limit Check L2 (trailing-space IFR name) / BDAT Memory Test Type,
///     BDAT ACPI Table Support, Time Measure, Mrc Training Loop Count (Numeric + String twin), MRC Memory Scrubbing;
///   * uefi.amd-training-nitro-extended   (C4) — Nitro/Robust/RX/TX/CL/bursts, RX2D/TX2D TrainOpt/DFE/step sizes,
///     DFE taps, DFE Read, gain bias / DFE Vref limits (kept), PHY/PMU pinning numerics, DDR PMU Training submenu ref.
/// Synthetic ROMs: one AMI Setup form set, OneOf questions (option value = option index, option 0 = optimal default),
/// Numeric questions (EFI_IFR_NUMERIC + EFI_IFR_DEFAULT) and EFI_IFR_STRING twins; SuppressIf / GrayOutIf TRUE scopes
/// for the hidden/GrayedOut items; an AMD EFS/$PSP wrapper for IsAmdPlatform.
/// </summary>
public sealed class TrainingRecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string SaSetup = "SaSetup";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";
    private const string AmdSetupRpl = "AmdSetupRPL";
    private const string AmdSetupPhx = "AmdSetupPHX";
    private const string AodSetupRpl = "AodSetupRpl";
    private const string AodSetupStx = "AodSetupStx";

    private const string C1 = "uefi.intel-training-force-retrain";
    private const string C2 = "uefi.amd-training-force-retrain";
    private const string C3 = "uefi.intel-training-margin-unlock";
    private const string C4 = "uefi.amd-training-nitro-extended";

    private static readonly string[] TrainingIds = [C1, C2, C3, C4];

    // ---------------------------------------------------------------- helpers

    private sealed record TestQ(
        string VarStore,
        string Name,
        string[] Options,
        bool Suppressed = false,
        bool Grayed = false,
        bool IsNumeric = false,
        bool IsString = false,
        bool IsRef = false,
        long Min = 0,
        long Max = 0,
        long Default = 0,
        int? Offset = null,
        int? RefFormId = null);

    private static TestQ Q(string varStore, string name, string[] options, bool suppressed = false, bool grayed = false, int? offset = null) =>
        new(varStore, name, options, suppressed, grayed, Offset: offset);

    private static TestQ N(string varStore, string name, long min, long max, long def = 0, bool suppressed = false, bool grayed = false, int? offset = null) =>
        new(varStore, name, [], suppressed, grayed, IsNumeric: true, Min: min, Max: max, Default: def, Offset: offset);

    private static TestQ S(string varStore, string name, int? offset = null) =>
        new(varStore, name, [], IsString: true, Offset: offset);

    private static TestQ R(string varStore, string name, int formId, bool suppressed = true, int? offset = null) =>
        new(varStore, name, [], suppressed, IsRef: true, Offset: offset, RefFormId: formId);

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "training.rom", string? boardIdHint = null)
    {
        var img = (UefiFirmwareImage)Engine.Load(rom, name,
            new ContainerInfo { PayloadLength = rom.Length, BoardIdHint = boardIdHint }, Codecs);
        Assert.NotNull(img.Setup);
        return img;
    }

    private static IModRecipe Recipe(string id) =>
        UefiEngineBootstrap.CreateRecipes().First(r => r.Id == id);

    private static IParameterizedModRecipe ParamRecipe(string id) => (IParameterizedModRecipe)Recipe(id);

    private static ModRecipePreview PreviewOf(byte[] rom, string id, params (string K, string V)[] prms)
    {
        var img = Fresh(rom);
        var r = Recipe(id);
        return r is IParameterizedModRecipe pr && prms.Length > 0
            ? pr.Preview(img, prms.ToDictionary(p => p.K, p => p.V))
            : r.Preview(img);
    }

    private static ModRecipeResult PlanOf(UefiFirmwareImage img, string id, params (string K, string V)[] prms)
    {
        var r = Recipe(id);
        var pd = prms.Length > 0 ? prms.ToDictionary(p => p.K, p => p.V) : null;
        return r is IParameterizedModRecipe pr ? pr.BuildPlan(img, pd) : r.BuildPlan(img);
    }

    private static UefiFirmwareImage ApplyAndReload(byte[] rom, string id, params (string K, string V)[] prms)
    {
        var img = Fresh(rom);
        var res = PlanOf(img, id, prms);
        Assert.True(res.Success, $"{id}: {res.Error ?? res.Summary}");
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, $"{id} rebuild failed: {built.Error}");
        Assert.True(built.Verification.Passed,
            $"{id} rebuild verification failed: " + string.Join(" | ", built.Verification.Checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}")));
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "training_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
    }

    private static List<SetupQuestion> FindAll(UefiFirmwareImage img, string name, string? varStore = null) =>
        img.Setup!.AllQuestions.Where(x =>
            x.Name.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)
            && (varStore == null || (x.VarRef?.VarStoreName ?? "").Equals(varStore, StringComparison.OrdinalIgnoreCase))).ToList();

    private static SetupQuestion Find(UefiFirmwareImage img, string name, string? varStore = null)
    {
        var q = FindAll(img, name, varStore).FirstOrDefault();
        Assert.True(q != null, $"question '{name}' ({varStore ?? "any varstore"}) not found. Available: "
                               + string.Join(" | ", img.Setup!.AllQuestions.Select(x => $"{x.Name.Trim()}@{x.VarRef?.VarStoreName}").Distinct()));
        return q!;
    }

    private static long Def(UefiFirmwareImage img, string name, string? varStore = null) =>
        Find(img, name, varStore).OptimalDefault ?? -999;

    /// <summary>Option text of the current Optimal default (OneOf) — the readable form of <see cref="Def"/>.</summary>
    private static string DefText(UefiFirmwareImage img, string name, string? varStore = null)
    {
        var q = Find(img, name, varStore);
        if (q.Kind != SetupQuestionKind.OneOf) return (q.OptimalDefault?.ToString() ?? "(none)");
        var opt = q.Options.FirstOrDefault(o => o.Value == q.OptimalDefault);
        return opt?.Text ?? $"(value {q.OptimalDefault})";
    }

    // ---------------------------------------------------------------- synthetic ROM builder

    /// <summary>
    /// AMI Setup form set with OneOf / Numeric / String / SubmenuRef questions. Optional second form (formId 0x2711,
    /// title "DDR PMU Training") is emitted when a SubmenuRef points at it, so the ref borrows that form's varstore.
    /// </summary>
    private static byte[] BuildRom(params TestQ[] questions)
    {
        bool needsPmuForm = questions.Any(q => q.IsRef && q.RefFormId == 0x2711);
        var all = questions.ToList();
        if (needsPmuForm)
            all.Add(Q(AodSetupRpl, "PMU Dummy", ["Auto", "Manual"], offset: 0x00));

        var vsOrder = new List<string>();
        foreach (var q in all)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "Training Setup", "Advanced", "DDR PMU Training" };
        var meta = new List<(int NameIdx, int HelpIdx, int[] OptIdx)>();
        foreach (var q in all)
        {
            int ni = q.Name.Length == 0 ? -1 : strs.Count;
            if (ni >= 0) strs.Add(q.Name);
            int hi = strs.Count; strs.Add("");
            var ois = new List<int>();
            foreach (var o in q.Options) { ois.Add(strs.Count); strs.Add(o); }
            meta.Add((ni, hi, ois.ToArray()));
        }

        using var sm = new MemoryStream();
        sm.Write(new byte[52]);
        foreach (var s in strs)
        {
            sm.WriteByte(0x14);
            byte[] u = Encoding.Unicode.GetBytes(s + "\0");
            sm.Write(u, 0, u.Length);
        }
        sm.WriteByte(0x00); sm.WriteByte(0x00);
        byte[] strPkg = sm.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(0, 4), (0x04u << 24) | (uint)strPkg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(4, 4), 0x34);
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(8, 4), 0x34);
        Encoding.ASCII.GetBytes("en-US").CopyTo(strPkg, 46);

        using var ops = new MemoryStream();
        void Emit(byte code, bool scope, byte[]? data = null)
        {
            ops.WriteByte(code);
            ops.WriteByte((byte)((2 + (data?.Length ?? 0)) | (scope ? 0x80 : 0)));
            if (data != null) ops.Write(data, 0, data.Length);
        }
        static void W16(byte[] d, int at, int v) => BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at, 2), (ushort)v);
        static byte[] OneOf(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            byte[] d = new byte[15];
            W16(d, 0, ps); W16(d, 2, hs); W16(d, 4, qid); W16(d, 6, vsid); W16(d, 8, off);
            d[12] = 0; d[13] = 5; d[14] = 0;
            return d;
        }
        static byte[] Numeric(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off, long min, long max)
        {
            // flags & 3 selects the min/max/step width: 0 = u8, 1 = u16, 2 = u32 (and therefore BitWidth).
            int mode = (max > 0xFFFF || min > 0xFFFF) ? 2 : (max <= 0xFF && min >= 0 ? 0 : 1);
            int gSize = mode switch { 0 => 1, 1 => 2, _ => 4 };
            byte[] d = new byte[12 + gSize * 3];
            W16(d, 0, ps); W16(d, 2, hs); W16(d, 4, qid); W16(d, 6, vsid); W16(d, 8, off);
            d[10] = 0;              // question flags
            d[11] = (byte)mode;
            void W(int at, long v)
            {
                if (gSize == 1) d[at] = (byte)v;
                else if (gSize == 2) BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at, 2), (ushort)v);
                else BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(at, 4), (uint)v);
            }
            W(12, min); W(12 + gSize, max); W(12 + gSize * 2, 1);
            return d;
        }
        static byte[] Default(ushort defaultId, long value, long max)
        {
            byte tag = max > 0xFFFF || value > 0xFFFF ? (byte)0x02 : (max <= 0xFF && value <= 0xFF ? (byte)0x00 : (byte)0x01);
            int size = tag == 0x02 ? 4 : tag == 0x01 ? 2 : 1;
            byte[] d = new byte[3 + size];
            W16(d, 0, defaultId);
            d[2] = tag; // EFI_IFR_TYPE_NUM_SIZE_8 / _16 / _32
            if (tag == 0x02) BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(3, 4), (uint)value);
            else if (tag == 0x01) BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(3, 2), (ushort)value);
            else d[3] = (byte)value;
            return d;
        }
        static byte[] StringQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            // EFI_IFR_STRING (0x1C): prompt, help, qid, vsid, varoff, question flags, min size, max size, flags.
            byte[] d = new byte[14];
            W16(d, 0, ps); W16(d, 2, hs); W16(d, 4, qid); W16(d, 6, vsid); W16(d, 8, off);
            d[10] = 0; d[11] = 1; d[12] = 16; d[13] = 0;
            return d;
        }
        static byte[] RefQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off, ushort formId)
        {
            // EFI_IFR_REF (0x0F): prompt, help, qid, vsid, varoff, question flags, form id.
            byte[] d = new byte[13];
            W16(d, 0, ps); W16(d, 2, hs); W16(d, 4, qid); W16(d, 6, vsid); W16(d, 8, off);
            d[10] = 0; W16(d, 11, formId);
            return d;
        }

        var fsData = new byte[20];
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);

        for (int i = 0; i < vsOrder.Count; i++)
        {
            string vn = vsOrder[i];
            Guid g = vn.Equals("SocketMemoryConfig", StringComparison.OrdinalIgnoreCase)
                ? UefiGuids.SocketMemoryConfigGuid
                : new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32");
            byte[] vnBytes = Encoding.ASCII.GetBytes(vn + "\0");
            byte[] vs = new byte[20 + vnBytes.Length];
            g.TryWriteBytes(vs.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 0x400);
            Buffer.BlockCopy(vnBytes, 0, vs, 20, vnBytes.Length);
            Emit(0x24, false, vs);
        }
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 }); // Form 0x2710, title "Advanced"

        void EmitQuestion(int i)
        {
            var m = meta[i];
            var q = all[i];
            ushort qid = (ushort)(0x10 + i);
            ushort off = (ushort)(q.Offset ?? (0x10 + i));
            ushort psid = (ushort)(m.NameIdx + 1);
            ushort hsid = (ushort)(m.HelpIdx + 1);
            ushort vsid = q.IsRef ? (ushort)0 : VsId(q.VarStore);

            if (q.Suppressed) { Emit(0x0A, true); ops.WriteByte(0x46); ops.WriteByte(0x02); }       // SuppressIf TRUE
            else if (q.Grayed) { Emit(0x19, true); ops.WriteByte(0x46); ops.WriteByte(0x02); }      // GrayOutIf TRUE

            if (q.IsNumeric)
            {
                Emit(0x07, true, Numeric(psid, hsid, qid, vsid, off, q.Min, q.Max));
                Emit(0x5B, false, Default(0x0000, q.Default, q.Max));
                Emit(0x29, false);
            }
            else if (q.IsString)
            {
                Emit(0x1C, true, StringQ(psid, hsid, qid, vsid, off));
                Emit(0x29, false);
            }
            else if (q.IsRef)
            {
                Emit(0x0F, true, RefQ(psid, hsid, qid, vsid, off, (ushort)(q.RefFormId ?? 0x2711)));
                Emit(0x29, false);
            }
            else
            {
                Emit(0x05, true, OneOf(psid, hsid, qid, vsid, off));
                for (int j = 0; j < m.OptIdx.Length; j++)
                    Emit(0x09, false, new byte[] { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), j == 0 ? (byte)0x30 : (byte)0x00, 0, (byte)j });
                Emit(0x29, false);
            }
            if (q.Suppressed || q.Grayed) Emit(0x29, false);
        }

        for (int i = 0; i < questions.Length; i++) EmitQuestion(i);
        Emit(0x29, false); // End main form
        if (needsPmuForm)
        {
            Emit(0x01, true, new byte[] { 0x11, 0x27, 0x03, 0x00 }); // Form 0x2711, title "DDR PMU Training"
            EmitQuestion(questions.Length); // the appended PMU Dummy question borrows the AodSetupRpl varstore
            Emit(0x29, false);
        }
        Emit(0x29, false); // End formset

        byte[] fbody = ops.ToArray();
        byte[] frmPkg = new byte[4 + fbody.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frmPkg.AsSpan(0, 4), (0x02u << 24) | (uint)frmPkg.Length);
        Buffer.BlockCopy(fbody, 0, frmPkg, 4, fbody.Length);
        byte[] payload = new byte[strPkg.Length + frmPkg.Length];
        Buffer.BlockCopy(strPkg, 0, payload, 0, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, payload, strPkg.Length, frmPkg.Length);
        byte[] setupFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupFfsGuid, 0x07, payload, 0x10, "Setup");

        int fvLen = 0x6000;
        byte[] fv = new byte[fvLen];
        Array.Fill(fv, (byte)0xFF);
        Array.Clear(fv, 0, 16);
        Buffer.BlockCopy(UefiGuids.Ffs2GuidBytes, 0, fv, 0x10, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(fv.AsSpan(0x20, 8), (ulong)fvLen);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x28, 4), UefiGuids.FvSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x2C, 4), 0x000108FFu);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x30, 2), 0x48);
        fv[0x37] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x38, 4), (uint)(fvLen / 0x1000));
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x3C, 4), 0x1000);
        Checksums.FixSum16LEInPlace(fv.AsSpan(0, 0x48), 0x32);
        Buffer.BlockCopy(setupFfs, 0, fv, 0x48, setupFfs.Length);
        return fv;
    }

    /// <summary>Same ROM wrapped in a minimal AMD EFS/$PSP container so IsAmdPlatform fires.</summary>
    private static byte[] WrapAmdEfs(byte[] fvBytes)
    {
        byte[] rom = new byte[0x24000 + fvBytes.Length];
        Array.Fill(rom, (byte)0xFF);
        BinaryCursor.WriteU32LE(rom, 0x20000, AmdEfsParser.EfsMagic);
        BinaryCursor.WriteU32LE(rom, 0x20020, 0x21000);
        Encoding.ASCII.GetBytes("$PSP").CopyTo(rom, 0x21000);
        BinaryCursor.WriteU32LE(rom, 0x21008, 1);
        rom[0x21010] = 0x00;
        BinaryCursor.WriteU32LE(rom, 0x21014, 0x100);
        BinaryCursor.WriteU64LE(rom, 0x21018, 0x22000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(0x21000, 32));
        Buffer.BlockCopy(fvBytes, 0, rom, 0x24000, fvBytes.Length);
        return rom;
    }

    // ---------------------------------------------------------------- fixtures

    /// <summary>z790hero-shaped Intel desktop: 10 targets + 1 unlock-only (MRC Memory Scrubbing) + 1 duplicate qid + OS Fast Boot.</summary>
    private static byte[] IntelZ790ShapeRom() => BuildRom(
        Q(Setup, "Fast Boot", ["Disabled", "Enabled"], offset: 0x02),                              // OS boot toggle — never matched
        Q(SaSetup, "MRC Fast Boot", ["Enabled", "Disabled"], offset: 0x191),                      // target (Disabled = 1)
        Q(SaSetup, "MRC Fast Boot", ["Enabled", "Disabled"], offset: 0x191),                      // duplicate HII qid copy
        Q(Ocmr, "MCH Full Check", ["Auto", "Enabled", "Disabled"], offset: 0x367),                // target -> Enabled
        Q(Ocmr, "MRC Memory Scrubbing", ["Auto", "Disabled", "Enabled"], suppressed: true, offset: 0x26A),
        Q(SaSetup, "MRC ULT Safe Config", ["Enabled", "Disabled"], offset: 0x23E),
        Q(SaSetup, "Safe Mode Support", ["Enabled", "Disabled"], offset: 0x1A0),
        Q(SaSetup, "Memory Test on Warm Boot", ["Disabled", "Enabled"], offset: 0x1A3),
        Q(SaSetup, "Retrain on Fast Fail", ["Disabled", "Enabled"], offset: 0x19E),
        Q(SaSetup, "Exit On Failure (MRC)", ["Enabled", "Disabled"], offset: 0x247),
        Q(SaSetup, "Force ColdReset", ["Enabled", "Disabled"], offset: 0x234),
        Q(SaSetup, "Memory Test", ["Disabled", "Enabled"], offset: 0x21C),
        Q(Ocmr, "Memory Test", ["Auto", "Disabled", "Enabled"], offset: 0x24E));

    /// <summary>Z890-shaped Intel desktop: 6 targets, the renamed SaSetup 'Fast Boot' (SaSetup+0x1C1) plus the OS one.</summary>
    private static byte[] IntelZ890ShapeRom() => BuildRom(
        Q(Setup, "Fast Boot", ["Enabled", "Disabled"], offset: 0x02),                              // OS toggle, must stay Enabled
        Q(SaSetup, "Fast Boot", ["Enabled", "Disabled"], offset: 0x1C1),                          // renamed MRC Fast Boot
        Q(SaSetup, "Retrain on Fast Fail", ["Disabled", "Enabled"], offset: 0x1CC),
        Q(SaSetup, "Memory Test on Warm Boot", ["Disabled", "Enabled"], offset: 0x1D6),
        Q(SaSetup, "Exit On Failure (MRC)", ["Enabled", "Disabled"], offset: 0x297),
        Q(SaSetup, "Force ColdReset", ["Enabled", "Disabled"], offset: 0x289),
        Q(Ocmr, "MCH Full Check", ["Auto", "Enabled", "Disabled"], offset: 0x3AB));

    /// <summary>z790hero-shaped margin set: 18 targets (RMT copies, numerics, GrayedOut L2/BDAT type, Suppressed scrubbing, String twin).</summary>
    private static byte[] IntelMarginShapeRom() => BuildRom(
        Q(SaSetup, "Rank Margin Tool", ["Disabled", "Enabled"], offset: 0x21B),
        Q(Ocmr, "Rank Margin Tool", ["Auto", "Disabled", "Enabled"], offset: 0x24D),
        Q(SaSetup, "Rank Margin Tool Per Bit", ["Disabled", "Enabled"], offset: 0x257),
        Q(Ocmr, "Rank Margin Tool Per Bit", ["Auto", "Disabled", "Enabled"], offset: 0x260),
        Q(SaSetup, "Rank Margin Tool Per Task", ["Disabled", "Enabled"], offset: 0x192),
        N(SaSetup, "Rank Margin Tool Loop Count", 0, 32, 0, offset: 0x1A2),
        Q(SaSetup, "Retrain Margin Check", ["Disabled", "Enabled"], offset: 0x21F),
        Q(Ocmr, "Retrain Margin Check", ["Auto", "Disabled", "Enabled"], offset: 0x251),
        Q(SaSetup, "Margin Check Limit", ["Disabled", "L1", "L2", "Both"], offset: 0x412),
        N(SaSetup, "Margin Limit Check L2 ", 1, 300, 100, grayed: true, offset: 0x413),           // IFR name carries a trailing space
        Q(SaSetup, "Memory Test", ["Disabled", "Enabled"], offset: 0x21C),
        Q(SaSetup, "Memory Test on Warm Boot", ["Disabled", "Enabled"], offset: 0x1A3),
        Q(SaSetup, "BDAT ACPI Table Support", ["Disabled", "Enabled"], offset: 0x02),
        Q(SaSetup, "BDAT Memory Test Type", ["Rank Margin Tool Rank", "Rank Margin Tool Bit", "Margin 2D"], grayed: true, offset: 0x1A1),
        Q(SaSetup, "Time Measure", ["Disabled", "Enabled"], offset: 0x190),
        Q(Ocmr, "MRC Memory Scrubbing", ["Auto", "Disabled", "Enabled"], suppressed: true, offset: 0x26A),
        N(Ocmr, "Mrc Training Loop Count", 0, 32, 0, suppressed: true, offset: 0x36C),
        S(Ocmr, "Mrc Training Loop Count", offset: 0x2704));

    /// <summary>AMD retrain set: 14 targets across AmdSetup/AodSetup/OCMR/Setup, a String twin, a keep numeric and OC Retry Count.</summary>
    private static byte[] AmdRetrainShapeRom() => WrapAmdEfs(BuildRom(
        Q(AmdSetupRpl, "Memory Context Restore", ["Auto", "Enabled", "Disabled"], offset: 0x26C),
        Q(AmdSetupPhx, "Memory Context Restore", ["Auto", "Enabled", "Disabled"], offset: 0x437),
        Q(Ocmr, "Memory Context Restore", ["Auto", "Disabled", "Enabled"], offset: 0x32B),
        Q(AmdSetupRpl, "Power Down Enable", ["Disabled", "Enabled", "Auto"], offset: 0x16F),
        Q(AodSetupRpl, "Power Down Enable", ["Disabled", "Enabled", "Auto"], offset: 0x93),
        Q(Ocmr, "Power Down Enable", ["Auto", "Disabled", "Enabled"], offset: 0x32A),
        Q(AmdSetupRpl, "DDR Training Runtime Reduction", ["Disabled", "Enabled", "Auto"], offset: 0x35B),
        Q(Setup, "Memory Fast Boot", ["Enabled", "Disabled"], suppressed: true, grayed: true, offset: 0x178),
        N(Setup, "Memory Context Restore Valid Days", 1, 255, 30, suppressed: true, offset: 0x7D3),
        N(Ocmr, "Mem Over Clock Fail Count", 0, 10, 0, suppressed: true, offset: 0x30F),
        S(Ocmr, "Mem Over Clock Fail Count", offset: 0x1D3D),                                     // String twin — skipped
        Q(Setup, "Full Memory Training Prompt Message", ["Disabled", "Enabled"], suppressed: true, offset: 0x7D4),
        N(Setup, "Full Memory Training Prompt Message Times(Seconds)", 0, 255, 5, suppressed: true, offset: 0x7D5),
        Q(Setup, "Memory Failure Retry", ["Disabled", "Enabled"], offset: 0x14A),
        N(Setup, "Memory Failure Retry Count", 0, 10, 2, offset: 0x14B),
        Q(Setup, "OC Retry Count", ["Disabled", "1", "2", "3"], suppressed: true, offset: 0x71))); // deliberately not a target

    /// <summary>AM5 Nitro-extended set: 28 targets (all kept copies + one SubmenuRef unlock-only extra) + a non-matching name.</summary>
    private static byte[] Am5NitroShapeRom() => WrapAmdEfs(BuildRom(
        Q(AodSetupRpl, "DDR5 Nitro Mode", ["Auto", "Enable", "Disable"], offset: 0x1B2),
        Q(AodSetupRpl, "DDR5 Robust Training Mode", ["Auto", "Enable", "Disable"], suppressed: true, offset: 0x1B3),
        Q(AodSetupRpl, "Nitro RX Data", ["Auto", "1", "2", "Disable"], offset: 0x1B4),
        Q(AodSetupRpl, "Nitro TX Data", ["Auto", "0", "1", "2", "3", "Disable"], offset: 0x1B5),
        Q(AodSetupRpl, "Nitro Control Line", ["Auto", "0", "1", "Disable"], offset: 0x1B6),
        Q(AodSetupRpl, "Nitro Rx Burst Length", ["Auto", "1x", "2x", "4x", "8x"], offset: 0x1B7),
        Q(AodSetupRpl, "Nitro Tx Burst Length", ["Auto", "1x", "2x", "4x", "8x"], offset: 0x1B8),
        Q(AodSetupRpl, "Nitro DFE Vref Offset Limits", ["Auto", "Disable"], suppressed: true, offset: 0x1D8),
        Q(AodSetupRpl, "Nitro TxDFE Gain Bias P0", ["Auto", "DFE Gain Bias Step 0", "DFE Gain Bias Step 1"], suppressed: true, offset: 0x20D),
        Q(AodSetupRpl, "Nitro RxDFE Gain Bias", ["Auto", "DFE Gain Bias Step 1"], suppressed: true, offset: 0x20E),
        Q(AmdSetupRpl, "RX2D_TrainOpt", ["Auto", "Manual"], offset: 0x35E),
        Q(AmdSetupRpl, "RX2D_DFE", ["Auto", "Disable", "Enable"], suppressed: true, offset: 0x360),
        Q(AmdSetupRpl, "RX2D Voltage Step Size (2^n)", ["1 DAC steps per loop", "2 DAC steps per loop"], suppressed: true, offset: 0x361),
        Q(AmdSetupRpl, "TX2D_TrainOpt", ["Auto", "Manual"], offset: 0x363),
        Q(AmdSetupRpl, "TX2D_DFE", ["Auto", "Disable", "Enable"], suppressed: true, offset: 0x35F),
        Q(AmdSetupRpl, "TX2D Voltage Step Multiplier", ["No Multiply", "Multiply DAC step size by 16"], suppressed: true, offset: 0x366),
        Q(AmdSetupRpl, "RX DFE Taps", ["Auto", "1 Tap", "2 Taps", "3 Taps", "4 Taps"], offset: 0x368),
        Q(AmdSetupRpl, "TX DFE Taps", ["Auto", "1 Tap", "2 Taps", "3 Taps", "4 Taps"], offset: 0x2CF),
        Q(AmdSetupRpl, "DFE Read Training", ["Auto", "Enable", "Disable"], offset: 0x178),
        N(AodSetupRpl, "PHY VrefDAC0 P0", 0, 255, 0, offset: 0x20A),
        Q(AodSetupRpl, "PHY VrefDAC0 P0 Control", ["Auto", "Manual"], offset: 0x208),
        N(AodSetupStx, "PHY RX Data P0", 0, 15, 15, suppressed: true, offset: 0x203),
        Q(AodSetupStx, "PHY RX Data P0 Ctrl", ["Auto", "Manual"], suppressed: true, offset: 0x202),
        Q(AodSetupStx, "Disable Auto Precharge", ["Auto", "Enabled", "Disabled"], suppressed: true, offset: 0x201),
        Q(Ocmr, "DDR5 Nitro Mode", ["Auto", "Enabled", "Disabled"], suppressed: true, offset: 0x33F),
        Q(Ocmr, "Nitro RX Data", ["Auto", "1", "2", "Disabled"], suppressed: true, offset: 0x341),
        N(Ocmr, "ARdPtrInitVal P0", 0, 15, 0, suppressed: true, offset: 0x39E),
        Q(Ocmr, "ARdPtrInitVal P0 Control", ["Auto", "Manual"], offset: 0x39D),
        R(AodSetupRpl, "DDR PMU Training", 0x2711, suppressed: true, offset: 0x00),
        Q(AodSetupRpl, "Memory Context Restore", ["Auto", "Enabled", "Disabled"], offset: 0x300))); // AM5 marker, not a C4 target

    // ---------------------------------------------------------------- 1. registration + parameters

    [Fact]
    public void TrainingRecipes_AreRegistered_OnceEach_WithUniqueKebabIds()
    {
        var all = UefiEngineBootstrap.CreateRecipes();
        foreach (string id in TrainingIds)
        {
            var hits = all.Where(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(1, hits.Count, $"'{id}' must be registered exactly once (found {hits.Count})");
            Assert.True(hits[0].Id.Length <= 64, $"{id} is longer than 64 chars");
            Assert.True(hits[0].Name.Length <= 90, $"{id} Name is {hits[0].Name.Length} chars (> 90)");
            Assert.False(string.IsNullOrWhiteSpace(hits[0].Description), $"{id} Description is empty");
        }
        // No duplicate ids anywhere in the registry.
        var dupes = all.GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.True(dupes.Count == 0, "duplicate recipe ids: " + string.Join(", ", dupes));
    }

    [Fact]
    public void TrainingRecipes_Parameters_DefaultToUnlockOnly_AndPresetsAreDeclared()
    {
        foreach (string id in TrainingIds)
        {
            var p = ParamRecipe(id);
            var mode = p.Parameters.FirstOrDefault(x => x.Key == "Mode");
            Assert.True(mode != null, $"{id} has no Mode parameter");
            Assert.Equal("UnlockOnly", mode!.DefaultValue, $"{id} Mode default");
            Assert.True(mode.AllowedValues != null && mode.AllowedValues.Contains("Apply") && mode.AllowedValues.Contains("UnlockOnly"),
                $"{id} Mode allowed values: {string.Join("|", mode.AllowedValues ?? Array.Empty<string>())}");
        }

        var c1Preset = ParamRecipe(C1).Parameters.First(x => x.Key == "Preset");
        Assert.Equal("FullRetrain", c1Preset.DefaultValue);
        Assert.True(c1Preset.AllowedValues!.SequenceEqual(new[] { "FullRetrain", "Keep" }));

        var c3Preset = ParamRecipe(C3).Parameters.First(x => x.Key == "Preset");
        Assert.Equal("Diagnostic", c3Preset.DefaultValue);
        Assert.True(c3Preset.AllowedValues!.SequenceEqual(new[] { "Diagnostic", "Keep" }));

        var c4Preset = ParamRecipe(C4).Parameters.First(x => x.Key == "Preset");
        Assert.Equal("Training", c4Preset.DefaultValue);
        Assert.True(c4Preset.AllowedValues!.SequenceEqual(new[] { "Training", "Keep" }));

        Assert.True(ParamRecipe(C2).Parameters.All(x => x.Key != "Preset"), "C2 has no Preset (family-wide retrain only)");
    }

    [Fact]
    public void TrainingRecipes_InvalidModeValue_IsRejected()
    {
        var prev = PreviewOf(IntelZ790ShapeRom(), C1, ("Mode", "Applyy"));
        Assert.False(prev.IsApplicable);
        Assert.Contains("invalid value", prev.Summary);
    }

    // ---------------------------------------------------------------- 2. C1 Intel force retrain

    [Fact]
    public void IntelForceRetrain_Z790Shape_FindsTenTargets_UnlockOnlyScrubbing_AndSkipsOsFastBoot()
    {
        var prev = PreviewOf(IntelZ790ShapeRom(), C1);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("Found 10 Intel full-retrain option(s)", prev.Summary);
        Assert.Contains("Mode=UnlockOnly; Preset=FullRetrain", prev.Summary);
        Assert.Contains("Plus 1 unlock-only item(s): MRC Memory Scrubbing", prev.Summary);
        Assert.Contains("Plus 1 duplicate HII qid copy(ies)", prev.Summary);

        // Steps: 10 targets + 1 unlock-only + 1 duplicate-copy note.
        Assert.Equal(12, prev.PlannedSteps.Count, string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Unlock 'MRC Memory Scrubbing'")), string.Join(" | ", prev.PlannedSteps));
        Assert.Equal(11, prev.RuntimeCommands.Count); // 10 targets + scrubbing, deduped by varstore+offset

        // The Setup-varstore OS "Fast Boot" (Setup+0x2) is never turned into a runtime command.
        Assert.True(prev.RuntimeCommands.Any(c => c.StartsWith("MRC Fast Boot:") && c.Contains("setup_var_cv SaSetup:0x191")),
            string.Join(" | ", prev.RuntimeCommands));
        Assert.False(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x2 ")), string.Join(" | ", prev.RuntimeCommands));
    }

    [Fact]
    public void IntelForceRetrain_Z890Shape_UsesSaSetupFastBoot_NotOsFastBoot()
    {
        var prev = PreviewOf(IntelZ890ShapeRom(), C1);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 6 Intel full-retrain option(s)", prev.Summary);
        Assert.Contains("Fast Boot", prev.Summary);
        Assert.True(prev.RuntimeCommands.Any(c => c.StartsWith("Fast Boot:") && c.Contains("setup_var_cv SaSetup:0x1C1")),
            string.Join(" | ", prev.RuntimeCommands));
        Assert.False(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x2 ")), string.Join(" | ", prev.RuntimeCommands));

        var after = ApplyAndReload(IntelZ890ShapeRom(), C1, ("Mode", "Apply"));
        Assert.Equal("Disabled", DefText(after, "Fast Boot", SaSetup));   // Z890 MRC Fast Boot renamed -> Disabled
        Assert.Equal("Enabled", DefText(after, "Fast Boot", Setup));     // OS boot toggle untouched
        Assert.Equal("Enabled", DefText(after, "Retrain on Fast Fail"));
        Assert.Equal("Enabled", DefText(after, "Memory Test on Warm Boot"));
        Assert.Equal("Disabled", DefText(after, "Exit On Failure (MRC)"));
        Assert.Equal("Disabled", DefText(after, "Force ColdReset"));
        Assert.Equal("Enabled", DefText(after, "MCH Full Check"));
    }

    [Fact]
    public void IntelForceRetrain_Apply_SetsEveryTarget_ByOptionText_AndUnlocksScrubbingAndDuplicate()
    {
        byte[] rom = IntelZ790ShapeRom();
        var before = Fresh(rom);
        Assert.Equal("Enabled", DefText(before, "MRC Fast Boot", SaSetup));
        Assert.Equal("Enabled", DefText(before, "MRC ULT Safe Config"));
        Assert.Equal("Enabled", DefText(before, "Exit On Failure (MRC)"));
        Assert.Equal("Suppressed", Find(before, "MRC Memory Scrubbing", Ocmr).Visibility.ToString());

        var after = ApplyAndReload(rom, C1, ("Mode", "Apply"));

        Assert.Equal("Disabled", DefText(after, "MRC Fast Boot", SaSetup));
        Assert.Equal("Enabled", DefText(after, "MCH Full Check", Ocmr));
        Assert.Equal("Disabled", DefText(after, "MRC ULT Safe Config"));
        Assert.Equal("Disabled", DefText(after, "Safe Mode Support"));
        Assert.Equal("Enabled", DefText(after, "Memory Test on Warm Boot"));
        Assert.Equal("Enabled", DefText(after, "Retrain on Fast Fail"));
        Assert.Equal("Disabled", DefText(after, "Exit On Failure (MRC)"));
        Assert.Equal("Disabled", DefText(after, "Force ColdReset"));
        Assert.Equal("Enabled", DefText(after, "Memory Test", SaSetup));
        Assert.Equal("Enabled", DefText(after, "Memory Test", Ocmr));

        // MRC Memory Scrubbing: unlocked only, default stays Auto.
        var scrubbing = Find(after, "MRC Memory Scrubbing", Ocmr);
        Assert.Equal(SetupVisibility.Normal, scrubbing.Visibility);
        Assert.Equal("Auto", DefText(after, "MRC Memory Scrubbing", Ocmr));

        // Both HII copies of MRC Fast Boot at SaSetup+0x191 were written and unlocked.
        var copies = FindAll(after, "MRC Fast Boot", SaSetup);
        Assert.True(copies.Count >= 2, $"expected the duplicate SaSetup MRC Fast Boot copies, got {copies.Count}");
        foreach (var copy in copies)
        {
            Assert.Equal(SetupVisibility.Normal, copy.Visibility);
            Assert.Equal("Disabled", copy.Options.First(o => o.Value == copy.OptimalDefault).Text);
        }

        // OS Fast Boot untouched.
        Assert.Equal("Disabled", DefText(after, "Fast Boot", Setup)); // default option 0 was Disabled in this fixture

        // Failsafe defaults moved together with Optimal.
        Assert.Equal(Def(after, "MRC Fast Boot", SaSetup), Find(after, "MRC Fast Boot", SaSetup).FailsafeDefault ?? -1);
    }

    [Fact]
    public void IntelForceRetrain_DefaultUnlockOnly_UnhidesButLeavesDefaults()
    {
        byte[] rom = IntelZ790ShapeRom();
        var img = Fresh(rom);
        var res = PlanOf(img, C1); // no params -> Mode=UnlockOnly
        Assert.True(res.Success, res.Error ?? res.Summary);
        Assert.Contains("Mode=UnlockOnly", res.Summary);
        Assert.True(res.RuntimeCommands.Count > 0);

        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);
        Assert.True(built.Verification.Passed);
        var after = (UefiFirmwareImage)Engine.Load(built.OutputBytes, "c1_unlock.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
        Assert.Equal("Enabled", DefText(after, "MRC Fast Boot", SaSetup));       // default untouched
        Assert.Equal("Enabled", DefText(after, "MRC ULT Safe Config"));
        Assert.Equal(SetupVisibility.Normal, Find(after, "MRC Memory Scrubbing", Ocmr).Visibility); // still unhidden
    }

    [Fact]
    public void IntelForceRetrain_PresetKeep_UnlocksOnly()
    {
        var after = ApplyAndReload(IntelZ790ShapeRom(), C1, ("Mode", "Apply"), ("Preset", "Keep"));
        Assert.Equal("Enabled", DefText(after, "MRC Fast Boot", SaSetup));
        Assert.Equal("Enabled", DefText(after, "MRC ULT Safe Config"));
        Assert.Equal("Enabled", DefText(after, "Exit On Failure (MRC)"));
        Assert.Equal(SetupVisibility.Normal, Find(after, "MRC Memory Scrubbing", Ocmr).Visibility);
    }

    // ---------------------------------------------------------------- 3. C2 AMD force retrain

    [Fact]
    public void AmdForceRetrain_FindsTargets_SkipsStringTwinAndOcRetryCount()
    {
        var prev = PreviewOf(AmdRetrainShapeRom(), C2);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("Found 14 AMD full-retrain option(s)", prev.Summary);
        Assert.Contains("Mode=UnlockOnly", prev.Summary);
        Assert.DoesNotContain("OC Retry Count", string.Join(" | ", prev.PlannedSteps));
        Assert.Equal(14, prev.PlannedSteps.Count, string.Join(" | ", prev.PlannedSteps));
        // String twin of Mem Over Clock Fail Count is skipped by kind; the Numeric copy provides the command.
        Assert.True(prev.RuntimeCommands.Any(c => c.StartsWith("Mem Over Clock Fail Count:")), string.Join(" | ", prev.RuntimeCommands));
        Assert.True(prev.RuntimeCommands.Any(c => c.StartsWith("Memory Context Restore:") && c.Contains("setup_var_cv AmdSetupRPL:0x26C")),
            string.Join(" | ", prev.RuntimeCommands));
        Assert.True(prev.RuntimeCommands.Any(c => c.StartsWith("Memory Context Restore Valid Days:")), string.Join(" | ", prev.RuntimeCommands));
    }

    [Fact]
    public void AmdForceRetrain_Apply_SetsRetrainValues_AndLeavesRetryCounts()
    {
        byte[] rom = AmdRetrainShapeRom();
        var before = Fresh(rom);
        Assert.Equal("Auto", DefText(before, "Memory Context Restore", AmdSetupRpl));
        Assert.Equal(30, Def(before, "Memory Context Restore Valid Days"));
        Assert.Equal("Enabled", DefText(before, "Memory Fast Boot", Setup));

        var after = ApplyAndReload(rom, C2, ("Mode", "Apply"));

        Assert.Equal("Disabled", DefText(after, "Memory Context Restore", AmdSetupRpl));
        Assert.Equal("Disabled", DefText(after, "Memory Context Restore", AmdSetupPhx));
        Assert.Equal("Disabled", DefText(after, "Memory Context Restore", Ocmr));
        Assert.Equal("Disabled", DefText(after, "Power Down Enable", AmdSetupRpl));
        Assert.Equal("Disabled", DefText(after, "Power Down Enable", AodSetupRpl));
        Assert.Equal("Disabled", DefText(after, "Power Down Enable", Ocmr));
        Assert.Equal("Disabled", DefText(after, "DDR Training Runtime Reduction", AmdSetupRpl));
        Assert.Equal("Disabled", DefText(after, "Memory Fast Boot", Setup));
        Assert.Equal(1, Def(after, "Memory Context Restore Valid Days"));
        Assert.Equal(0, Def(after, "Mem Over Clock Fail Count", Ocmr));
        Assert.Equal("Enabled", DefText(after, "Full Memory Training Prompt Message", Setup));
        Assert.Equal(5, Def(after, "Full Memory Training Prompt Message Times(Seconds)", Setup)); // kept
        Assert.Equal("Enabled", DefText(after, "Memory Failure Retry", Setup));
        Assert.Equal(2, Def(after, "Memory Failure Retry Count", Setup));                      // kept

        // OC Retry Count was never a target: default untouched.
        Assert.Equal("Disabled", DefText(after, "OC Retry Count", Setup));
        // Hidden MSI-style knobs are now visible.
        Assert.Equal(SetupVisibility.Normal, Find(after, "Memory Fast Boot", Setup).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "Memory Context Restore Valid Days", Setup).Visibility);
    }

    [Fact]
    public void AmdForceRetrain_ValidDays_IsClampedToNumericMinimum()
    {
        byte[] rom = WrapAmdEfs(BuildRom(
            Q(AmdSetupRpl, "Memory Context Restore", ["Auto", "Enabled", "Disabled"], offset: 0x26C),
            N(Setup, "Memory Context Restore Valid Days", 5, 255, 30, suppressed: true, offset: 0x7D3)));
        var after = ApplyAndReload(rom, C2, ("Mode", "Apply"));
        Assert.Equal(5, Def(after, "Memory Context Restore Valid Days")); // 1 clamped to the 5..255 IFR range
    }

    // ---------------------------------------------------------------- 4. C3 Intel margin unlock

    [Fact]
    public void IntelMarginUnlock_FindsAllCopies_IncludesTrailingSpaceL2_StringTwin_AndSuppressedScrubbing()
    {
        var prev = PreviewOf(IntelMarginShapeRom(), C3);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("Found 18 Intel margin-diagnostic option(s)", prev.Summary);
        Assert.Contains("Mode=UnlockOnly; Preset=Diagnostic", prev.Summary);
        Assert.Equal(18, prev.PlannedSteps.Count, string.Join(" | ", prev.PlannedSteps));
        // The Numeric copy and the String twin are both matched; only the String step says "String twin".
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Mrc Training Loop Count") && s.Contains("String twin")),
            string.Join(" | ", prev.PlannedSteps));
        Assert.Equal(prev.PlannedSteps.Count(s => s.Contains("Mrc Training Loop Count")), 2, string.Join(" | ", prev.PlannedSteps));
        // 17 non-String targets export runtime commands; the String twin never does.
        Assert.Equal(17, prev.RuntimeCommands.Count);
        Assert.False(prev.RuntimeCommands.Any(c => c.StartsWith("Mrc Training Loop Count:") && c.Contains("0x2704")),
            string.Join(" | ", prev.RuntimeCommands));
        Assert.True(prev.RuntimeCommands.Any(c => c.StartsWith("Mrc Training Loop Count:") && c.Contains("0x36C")),
            string.Join(" | ", prev.RuntimeCommands));
    }

    [Fact]
    public void IntelMarginUnlock_ApplyDiagnostic_EnablesRmtBdat_AndUnlocksGrayedOutAndSuppressedItems()
    {
        byte[] rom = IntelMarginShapeRom();
        var before = Fresh(rom);
        Assert.Equal(SetupVisibility.GrayedOut, Find(before, "Margin Limit Check L2", SaSetup).Visibility);
        Assert.Equal(SetupVisibility.GrayedOut, Find(before, "BDAT Memory Test Type", SaSetup).Visibility);
        Assert.Equal(SetupVisibility.Suppressed, Find(before, "MRC Memory Scrubbing", Ocmr).Visibility);
        Assert.Equal(SetupVisibility.Suppressed, FindAll(before, "Mrc Training Loop Count", Ocmr).First(q => q.Kind == SetupQuestionKind.Numeric).Visibility);
        var twinBefore = FindAll(before, "Mrc Training Loop Count", Ocmr).First(q => q.Kind == SetupQuestionKind.String);
        Assert.True(twinBefore.OptimalDefault == null, $"String twin should have no IFR default in the fixture, got {twinBefore.OptimalDefault}");

        var after = ApplyAndReload(rom, C3, ("Mode", "Apply"), ("Preset", "Diagnostic"));

        Assert.Equal("Enabled", DefText(after, "Rank Margin Tool", SaSetup));
        Assert.Equal("Enabled", DefText(after, "Rank Margin Tool", Ocmr));
        Assert.Equal("Enabled", DefText(after, "Rank Margin Tool Per Bit", SaSetup));
        Assert.Equal("Enabled", DefText(after, "Rank Margin Tool Per Bit", Ocmr));
        Assert.Equal("Enabled", DefText(after, "Rank Margin Tool Per Task", SaSetup));
        Assert.Equal("Enabled", DefText(after, "Retrain Margin Check", SaSetup));
        Assert.Equal("Enabled", DefText(after, "Retrain Margin Check", Ocmr));
        Assert.Equal("Both", DefText(after, "Margin Check Limit", SaSetup));
        Assert.Equal("Enabled", DefText(after, "Memory Test", SaSetup));
        Assert.Equal("Enabled", DefText(after, "Memory Test on Warm Boot", SaSetup));
        Assert.Equal("Enabled", DefText(after, "BDAT ACPI Table Support", SaSetup));
        Assert.Equal("Margin 2D", DefText(after, "BDAT Memory Test Type", SaSetup));
        Assert.Equal("Enabled", DefText(after, "Time Measure", SaSetup));

        // Numerics kept at their firmware defaults, not invented.
        Assert.Equal(0, Def(after, "Rank Margin Tool Loop Count", SaSetup));
        Assert.Equal(100, Def(after, "Margin Limit Check L2", SaSetup));
        Assert.Equal(0, Def(after, "Mrc Training Loop Count", Ocmr));
        Assert.Equal("Auto", DefText(after, "MRC Memory Scrubbing", Ocmr));

        // GrayedOut / Suppressed items are now visible.
        Assert.Equal(SetupVisibility.Normal, Find(after, "Margin Limit Check L2", SaSetup).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "BDAT Memory Test Type", SaSetup).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "MRC Memory Scrubbing", Ocmr).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "Mrc Training Loop Count", Ocmr).Visibility);

        // String twin: unlocked, no default was written.
        var twin = FindAll(after, "Mrc Training Loop Count", Ocmr).First(q => q.Kind == SetupQuestionKind.String);
        Assert.Equal(SetupVisibility.Normal, twin.Visibility);
        Assert.True(twin.OptimalDefault == null || twin.OptimalDefault == 0, $"String twin default changed: {twin.OptimalDefault}");
    }

    [Fact]
    public void IntelMarginUnlock_PresetKeep_AppliesNoValues()
    {
        var after = ApplyAndReload(IntelMarginShapeRom(), C3, ("Mode", "Apply"), ("Preset", "Keep"));
        Assert.Equal("Disabled", DefText(after, "Rank Margin Tool", SaSetup));
        Assert.Equal("Disabled", DefText(after, "Retrain Margin Check", SaSetup));
        Assert.Equal("Disabled", DefText(after, "Margin Check Limit", SaSetup));
        Assert.Equal("Rank Margin Tool Rank", DefText(after, "BDAT Memory Test Type", SaSetup));
        // Visibility is still unlocked in Keep mode.
        Assert.Equal(SetupVisibility.Normal, Find(after, "Margin Limit Check L2", SaSetup).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "BDAT Memory Test Type", SaSetup).Visibility);
    }

    // ---------------------------------------------------------------- 5. C4 AMD AM5 Nitro extended

    [Fact]
    public void AmdNitroExtended_FindsAllTargets_PlusPmuSubmenuUnlockOnlyExtra()
    {
        var prev = PreviewOf(Am5NitroShapeRom(), C4);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("Found 28 AM5 extended Nitro/PHY training option(s)", prev.Summary);
        Assert.Contains("Mode=UnlockOnly; Preset=Training", prev.Summary);
        Assert.Contains("Plus 1 unlock-only item(s): DDR PMU Training", prev.Summary);
        // 28 target steps + 1 unlock-only step.
        Assert.Equal(29, prev.PlannedSteps.Count, string.Join(" | ", prev.PlannedSteps));
        Assert.Equal(28, prev.RuntimeCommands.Count);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Unlock 'DDR PMU Training'")), string.Join(" | ", prev.PlannedSteps));
    }

    [Fact]
    public void AmdNitroExtended_ApplyTraining_SetsNitroFamily_KeepsGainBiasAndPinning_UnlocksPmuSubmenu()
    {
        byte[] rom = Am5NitroShapeRom();
        var before = Fresh(rom);
        Assert.Equal("Auto", DefText(before, "DDR5 Nitro Mode", AodSetupRpl));
        Assert.Equal(SetupVisibility.Suppressed, Find(before, "DDR5 Robust Training Mode", AodSetupRpl).Visibility);

        var after = ApplyAndReload(rom, C4, ("Mode", "Apply"), ("Preset", "Training"));

        // Nitro family (both varstores), resolved by option text per copy.
        Assert.Equal("Enable", DefText(after, "DDR5 Nitro Mode", AodSetupRpl));
        Assert.Equal("Enabled", DefText(after, "DDR5 Nitro Mode", Ocmr));
        Assert.Equal("Enable", DefText(after, "DDR5 Robust Training Mode", AodSetupRpl));
        Assert.Equal("1", DefText(after, "Nitro RX Data", AodSetupRpl));
        Assert.Equal("1", DefText(after, "Nitro RX Data", Ocmr));
        Assert.Equal("2", DefText(after, "Nitro TX Data", AodSetupRpl));
        Assert.Equal("1", DefText(after, "Nitro Control Line", AodSetupRpl));
        Assert.Equal("8x", DefText(after, "Nitro Rx Burst Length", AodSetupRpl));
        Assert.Equal("8x", DefText(after, "Nitro Tx Burst Length", AodSetupRpl));

        // 2D training controls: TrainOpt Manual, DFE Enable, step sizes kept.
        Assert.Equal("Manual", DefText(after, "RX2D_TrainOpt", AmdSetupRpl));
        Assert.Equal("Manual", DefText(after, "TX2D_TrainOpt", AmdSetupRpl));
        Assert.Equal("Enable", DefText(after, "RX2D_DFE", AmdSetupRpl));
        Assert.Equal("Enable", DefText(after, "TX2D_DFE", AmdSetupRpl));
        Assert.Equal("1 DAC steps per loop", DefText(after, "RX2D Voltage Step Size (2^n)", AmdSetupRpl));
        Assert.Equal("No Multiply", DefText(after, "TX2D Voltage Step Multiplier", AmdSetupRpl));

        // DFE taps + DFE read.
        Assert.Equal("4 Taps", DefText(after, "RX DFE Taps", AmdSetupRpl));
        Assert.Equal("4 Taps", DefText(after, "TX DFE Taps", AmdSetupRpl));
        Assert.Equal("Enable", DefText(after, "DFE Read Training", AmdSetupRpl));

        // Kept at firmware defaults (never invented): gain bias, DFE Vref limits, pinning numerics/preambles.
        Assert.Equal("Auto", DefText(after, "Nitro DFE Vref Offset Limits", AodSetupRpl));
        Assert.Equal("Auto", DefText(after, "Nitro TxDFE Gain Bias P0", AodSetupRpl));
        Assert.Equal("Auto", DefText(after, "Nitro RxDFE Gain Bias", AodSetupRpl));
        Assert.Equal(0, Def(after, "PHY VrefDAC0 P0", AodSetupRpl));
        Assert.Equal("Auto", DefText(after, "PHY VrefDAC0 P0 Control", AodSetupRpl));
        Assert.Equal(15, Def(after, "PHY RX Data P0", AodSetupStx));
        Assert.Equal("Auto", DefText(after, "PHY RX Data P0 Ctrl", AodSetupStx));
        Assert.Equal("Auto", DefText(after, "Disable Auto Precharge", AodSetupStx));
        Assert.Equal(0, Def(after, "ARdPtrInitVal P0", Ocmr));
        Assert.Equal("Auto", DefText(after, "ARdPtrInitVal P0 Control", Ocmr));

        // DDR PMU Training submenu refs unlocked (Suppressed -> Normal); hidden targets too.
        Assert.Equal(SetupVisibility.Normal, Find(after, "DDR5 Robust Training Mode", AodSetupRpl).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "Nitro DFE Vref Offset Limits", AodSetupRpl).Visibility);
        var refs = after.Setup!.AllQuestions.Where(q => q.Kind == SetupQuestionKind.SubmenuRef
            && q.Name.Trim().Equals("DDR PMU Training", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(refs.Count > 0, "expected the DDR PMU Training SubmenuRef");
        Assert.True(refs.All(r => r.Visibility == SetupVisibility.Normal), string.Join(",", refs.Select(r => r.Visibility)));

        // AM5 marker question outside the pattern was not touched.
        Assert.Equal("Auto", DefText(after, "Memory Context Restore", AodSetupRpl));
    }

    [Fact]
    public void AmdNitroExtended_PresetKeep_AppliesNoValues()
    {
        var after = ApplyAndReload(Am5NitroShapeRom(), C4, ("Mode", "Apply"), ("Preset", "Keep"));
        Assert.Equal("Auto", DefText(after, "DDR5 Nitro Mode", AodSetupRpl));
        Assert.Equal("Auto", DefText(after, "Nitro RX Data", AodSetupRpl));
        Assert.Equal("Auto", DefText(after, "DFE Read Training", AmdSetupRpl));
        Assert.Equal(SetupVisibility.Normal, Find(after, "DDR5 Robust Training Mode", AodSetupRpl).Visibility);
    }

    // ---------------------------------------------------------------- 6. platform gates

    [Fact]
    public void IntelTrainingRecipes_RejectAmdHedtAndLaptopImages()
    {
        // AMD image carrying the same knob names: both Intel recipes must refuse.
        byte[] amd = WrapAmdEfs(IntelZ790ShapeRom());
        foreach (string id in new[] { C1, C3 })
        {
            var prev = PreviewOf(amd, id);
            Assert.False(prev.IsApplicable, $"{id} must refuse an AMD image: {prev.Summary}");
            Assert.Contains("Intel desktop only", prev.Summary);
        }

        // Intel HEDT / Purley: SocketMemoryConfig varstore (labels are string-desynced there).
        byte[] hedt = BuildRom(
            Q(SaSetup, "MRC Fast Boot", ["Enabled", "Disabled"], offset: 0x191),
            Q("SocketMemoryConfig", "Rank Margin Tool", ["Disabled", "Enabled"], offset: 0x40));
        foreach (string id in new[] { C1, C3 })
            Assert.False(PreviewOf(hedt, id).IsApplicable, $"{id} must refuse an Intel HEDT/Purley image");

        // OEM laptop hint (Clevo $NH50Ax board id): same reference labels, still refused.
        foreach (string id in new[] { C1, C3 })
        {
            var prev = Recipe(id).Preview(Fresh(IntelZ790ShapeRom(), "laptop.rom", boardIdHint: "NH50Ax"));
            Assert.False(prev.IsApplicable, $"{id} must refuse an OEM laptop: {prev.Summary}");
        }
    }

    [Fact]
    public void AmdTrainingRecipes_RejectIntelAndNonAm5Images()
    {
        // C2 refuses Intel desktops.
        var c2 = PreviewOf(IntelZ790ShapeRom(), C2);
        Assert.False(c2.IsApplicable);
        Assert.Contains("AMD-only", c2.Summary);

        // C4 refuses Intel desktops even when the Setup IFR spells 'DDR5' in a matching name
        // (RecipeSetupHelpers.IsAm5Platform is TRUE there — the AMD AOD/CBS marker veto must reject it).
        byte[] intelDdr5 = BuildRom(
            Q(SaSetup, "DDR5 Nitro Mode", ["Auto", "Enable", "Disable"], offset: 0x280),
            Q(SaSetup, "Nitro RX Data", ["Auto", "1", "2", "Disable"], offset: 0x281),
            Q(SaSetup, "DDR5 DFE Gain", ["Auto", "Enabled"], offset: 0x282));
        var c4Intel = PreviewOf(intelDdr5, C4);
        Assert.False(c4Intel.IsApplicable, $"C4 must refuse an Intel DDR5 image: {c4Intel.Summary}");
        Assert.Contains("AMD AM5 only", c4Intel.Summary);

        // C4 refuses an AM4 image (EFS + AmdSetup, no DDR5/EXPO/MCR/DTRR marker).
        byte[] am4 = WrapAmdEfs(BuildRom(
            Q(AmdSetupRpl, "Power Down Enable", ["Disabled", "Enabled", "Auto"], offset: 0x16F),
            Q("AmdSetup", "FCLK Frequency", ["Auto", "1600MHz"], offset: 0x10),
            Q("AmdSetup", "ProcODT", ["Auto", "40 Ohm"], offset: 0x100)));
        var c4Am4 = PreviewOf(am4, C4);
        Assert.False(c4Am4.IsApplicable, $"C4 must refuse an AM4 image: {c4Am4.Summary}");
        Assert.Contains("AMD AM5 only", c4Am4.Summary);

        // C2 still accepts that AM4 image (it has Power Down Enable).
        var c2Am4 = PreviewOf(am4, C2);
        Assert.True(c2Am4.IsApplicable, c2Am4.Summary);
        Assert.Contains("Found 1 AMD full-retrain option(s)", c2Am4.Summary);
    }

    [Fact]
    public void NeutralSyntheticRom_AllTrainingRecipesNotApplicable()
    {
        byte[] rom = BuildRom(Q(Setup, "Hyper-Threading", ["Disabled", "Enabled"]));
        foreach (string id in TrainingIds)
        {
            var prev = PreviewOf(rom, id);
            Assert.False(prev.IsApplicable, $"{id} must not apply to a neutral synthetic ROM: {prev.Summary}");
            var res = PlanOf(Fresh(rom), id);
            Assert.False(res.Success, $"{id} BuildPlan must fail on a neutral synthetic ROM: {res.Summary}");
        }
    }

    // ---------------------------------------------------------------- 7. duplicate HII copies

    [Fact]
    public void DuplicateQidCopy_IsUnlockedAndSet_ButCountedOnce()
    {
        byte[] rom = BuildRom(
            Q(SaSetup, "MRC Fast Boot", ["Enabled", "Disabled"], offset: 0x191),
            Q(SaSetup, "MRC Fast Boot", ["Enabled", "Disabled"], suppressed: true, offset: 0x191));
        var prev = PreviewOf(rom, C1);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 1 Intel full-retrain option(s)", prev.Summary);
        Assert.Contains("Plus 1 duplicate HII qid copy(ies)", prev.Summary);

        var after = ApplyAndReload(rom, C1, ("Mode", "Apply"));
        var copies = FindAll(after, "MRC Fast Boot", SaSetup);
        Assert.Equal(2, copies.Count);
        Assert.True(copies.All(c => c.Visibility == SetupVisibility.Normal), string.Join(",", copies.Select(c => c.Visibility)));
        Assert.True(copies.All(c => c.Options.First(o => o.Value == c.OptimalDefault).Text == "Disabled"),
            string.Join(",", copies.Select(c => c.OptimalDefault)));
    }
}
