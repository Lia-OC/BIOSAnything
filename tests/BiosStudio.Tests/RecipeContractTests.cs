using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Tests;

/// <summary>
/// Cross-cutting contract tests for every <see cref="IModRecipe"/> registered by
/// <see cref="UefiEngineBootstrap.CreateRecipes"/> (2026-12-26 QC pass — see research/qc-tests-2026-12-26.md).
///
/// Two kinds of guarantees:
///   * metadata / parameter / preview contracts — unique kebab ids, bounded names, defined category,
///     well-formed <see cref="ModRecipeParameter"/> lists, and a <see cref="IModRecipe.Preview"/> that never
///     throws and always returns a non-null Summary on a tiny synthetic image;
///   * applicability-gate sanity — platform / chipset / OEM specific ids (uefi.intel-*, uefi.amd-*,
///     uefi.epyc-*, *-laptop-*, am4/am5, c621/hedt/x299/w790, intel-server-*) must NOT report
///     IsApplicable on a tiny neutral image that carries no chipset/vendor FFS markers and only a generic
///     Setup form set.
///
/// Every assertion is a "no new violations" ratchet: already-known violations live in a documented
/// exemption list and anything NOT listed fails the suite naming the recipe id + the exact rule. Fixed
/// exemptions are reported as stale on stdout ([INFO]) — prune them, never re-add them.
/// </summary>
public sealed class RecipeContractTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();
    private const string Setup = "Setup";

    private sealed record Violation(string Id, string Detail);

    private static void AssertNoNew(string area, List<Violation> violations, IReadOnlyDictionary<string, string> exemptions)
    {
        var unexpected = violations.Where(v => !exemptions.ContainsKey(v.Id)).ToList();
        var stale = exemptions.Keys.Where(k => violations.All(v => !v.Id.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (string s in stale)
            Console.WriteLine($"[INFO] {area}: exemption '{s}' no longer triggers — prune it from RecipeContractTests.");

        Assert.True(unexpected.Count == 0,
            $"{area}: {unexpected.Count} recipe contract violation(s) not in the documented exemption list: "
            + string.Join(" ;; ", unexpected.Take(12).Select(v => $"[{v.Id}] {v.Detail}"))
            + (unexpected.Count > 12 ? $" ;; ... and {unexpected.Count - 12} more" : ""));
    }

    // ================================================================ exemptions

    /// <summary>
    /// Recipes whose <see cref="IModRecipe.Name"/> is longer than the 90-char UI budget (measured 2026-12-26).
    /// Reported as defect D-RECIPE-1 in research/qc-tests-2026-12-26.md; grandfathered so the suite stays
    /// green while the owning wave shortens the string. Do NOT add new entries — shorten the Name instead.
    /// </summary>
    private static readonly Dictionary<string, string> NameLengthExemptions = new(StringComparer.OrdinalIgnoreCase)
    {
        // QC-fix (2026-12-27): the 7 wave-2 names were shortened to <= 90 chars; only these two files are
        // owned by another agent this round and keep their exemption until that pass shortens them.
        ["uefi.intel-vrm-digi"] = "105 chars (enumerates the DIGI+ VRM items)",
        ["uefi.epyc-memory-speed"] = "93 chars (DDR4-2933/3200 + DDR5-4400/4800)",
    };

    /// <summary>
    /// Parameters that carry neither a non-empty DefaultValue nor an AllowedValues list.
    /// EMPTY today: O-RECIPE-1 (research/qc-tests-2026-12-26.md) was fixed by giving the four
    /// uefi.amd-cbs-smu-power numerics the "Keep" sentinel default.
    /// </summary>
    private static readonly Dictionary<string, string> ParamValueDomainExemptions = new(StringComparer.OrdinalIgnoreCase)
    {
    };

    /// <summary>
    /// Platform/chipset/OEM-specific recipes that legitimately report IsApplicable on a tiny neutral image
    /// (i.e. a gate that is intentionally platform-agnostic). EMPTY today: every platform-specific recipe
    /// correctly rejects both neutral images. Add an entry ONLY with a comment explaining why the recipe is
    /// safe to offer on an image with no platform markers.
    /// </summary>
    private static readonly Dictionary<string, string> PlatformGateExemptions = new(StringComparer.OrdinalIgnoreCase)
    {
    };

    /// <summary>
    /// Generic (platform-agnostic) recipes that are ALLOWED to report IsApplicable on the neutral
    /// Setup-only image, because they key purely off generic knob names the neutral Setup happens to carry
    /// ("Fast Boot", "Hyper-Threading"). They only need those knob names — no chipset/vendor marker.
    /// Note: uefi.unlock-hidden-menus and uefi.ifr-true-flip are deliberately NOT listed: the neutral Setup
    /// has no hidden/suppressed items and no IFR-conditional OneOf, so they must report not-applicable.
    /// </summary>
    private static readonly Dictionary<string, string> NeutralImageGenericAllowList = new(StringComparer.OrdinalIgnoreCase)
    {
        ["uefi.csm-boot-cleanup"] = "generic boot-cleanup toggle, matches the neutral 'Fast Boot' question",
        ["uefi.fast-boot-disable"] = "generic toggle, matches the neutral 'Fast Boot' question",
        ["uefi.hyperthreading-cores"] = "generic toggle, matches the neutral 'Hyper-Threading' question",
    };

    // ================================================================ identity + metadata

    private static readonly Regex KebabId = new(@"^uefi\.[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [Fact]
    public void AllRecipes_HaveUniqueKebabIds_WithPlausiblePrefix()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes();
        Assert.True(recipes.Count > 0, "UefiEngineBootstrap.CreateRecipes() is empty");

        var violations = new List<Violation>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in recipes)
        {
            string id = r.Id ?? "";
            if (string.IsNullOrWhiteSpace(id))
            {
                violations.Add(new Violation($"<no-id:{r.GetType().Name}>", "Id is null/empty/whitespace"));
                continue;
            }
            if (!seen.Add(id))
                violations.Add(new Violation(id, $"duplicate Id (case-insensitive) — {r.GetType().Name}"));
            if (!id.StartsWith("uefi.", StringComparison.Ordinal))
                violations.Add(new Violation(id, "Id does not start with the 'uefi.' prefix"));
            else if (!KebabId.IsMatch(id))
                violations.Add(new Violation(id, "Id is not lowercase kebab after the 'uefi.' prefix (allowed: [a-z0-9] and single '-')"));
            if (id.Length > 64)
                violations.Add(new Violation(id, $"Id is {id.Length} chars (> 64)"));
        }

        AssertNoNew("RecipeContractTests.Ids", violations, new Dictionary<string, string>());
    }

    [Fact]
    public void AllRecipes_HaveBoundedName_AndNonEmptyDescription()
    {
        var violations = new List<Violation>();

        foreach (var r in UefiEngineBootstrap.CreateRecipes())
        {
            string id = string.IsNullOrWhiteSpace(r.Id) ? $"<no-id:{r.GetType().Name}>" : r.Id;

            string name = r.Name ?? "";
            if (string.IsNullOrWhiteSpace(name))
                violations.Add(new Violation(id, "Name is empty"));
            else
            {
                if (name.Length > 90)
                    violations.Add(new Violation(id, $"Name is {name.Length} chars (> 90): '{name}'"));
                if (!name.Equals(name.Trim(), StringComparison.Ordinal))
                    violations.Add(new Violation(id, "Name has leading/trailing whitespace"));
            }

            string desc = r.Description ?? "";
            if (string.IsNullOrWhiteSpace(desc))
                violations.Add(new Violation(id, "Description is empty"));
            else if (!desc.Equals(desc.Trim(), StringComparison.Ordinal))
                violations.Add(new Violation(id, "Description has leading/trailing whitespace"));
        }

        AssertNoNew("RecipeContractTests.NameAndDescription", violations, NameLengthExemptions);
    }

    [Fact]
    public void AllRecipes_DeclareDefinedCategory_AndSupportedFamilies()
    {
        var violations = new List<Violation>();

        foreach (var r in UefiEngineBootstrap.CreateRecipes())
        {
            string id = string.IsNullOrWhiteSpace(r.Id) ? $"<no-id:{r.GetType().Name}>" : r.Id;

            if (!Enum.IsDefined(typeof(ModRecipeCategory), r.Category))
                violations.Add(new Violation(id, $"Category {(int)r.Category} is not a defined ModRecipeCategory"));
            if (r.SupportedFamilies == null || r.SupportedFamilies.Count == 0)
                violations.Add(new Violation(id, "SupportedFamilies is empty (a recipe must declare where it can run)"));
            else if (r.SupportedFamilies.Any(f => !Enum.IsDefined(typeof(FirmwareFamily), f)))
                violations.Add(new Violation(id, "SupportedFamilies contains an undefined FirmwareFamily"));
        }

        AssertNoNew("RecipeContractTests.CategoryAndFamilies", violations, new Dictionary<string, string>());
    }

    // ================================================================ parameters

    [Fact]
    public void ParameterizedRecipes_ExposeWellFormedParameters()
    {
        var violations = new List<Violation>();
        var parameterized = 0;

        foreach (var r in UefiEngineBootstrap.CreateRecipes())
        {
            if (r is not IParameterizedModRecipe pr) continue;
            parameterized++;

            string id = string.IsNullOrWhiteSpace(r.Id) ? $"<no-id:{r.GetType().Name}>" : r.Id;
            var ps = pr.Parameters;
            if (ps == null || ps.Count == 0)
            {
                violations.Add(new Violation(id, "IParameterizedModRecipe exposes no Parameters"));
                continue;
            }

            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in ps)
            {
                if (p == null)
                {
                    violations.Add(new Violation(id, "null ModRecipeParameter entry"));
                    continue;
                }
                string key = p.Key ?? "";
                if (string.IsNullOrWhiteSpace(key))
                {
                    violations.Add(new Violation(id, "parameter with an empty Key"));
                    continue;
                }
                string where = $"{id}/{key}";

                if (!keys.Add(key))
                    violations.Add(new Violation(where, "duplicate parameter Key (case-insensitive)"));
                if (string.IsNullOrWhiteSpace(p.Label))
                    violations.Add(new Violation(where, "empty Label"));
                if (key != key.Trim() || key.Any(char.IsWhiteSpace))
                    violations.Add(new Violation(where, "Key contains whitespace"));

                string def = p.DefaultValue ?? "";
                var allowed = p.AllowedValues;
                if (allowed != null)
                {
                    if (allowed.Count == 0)
                    {
                        // An empty list is indistinguishable from "no list" for a UI, and a dropdown with zero
                        // entries cannot be rendered: free-text parameters must pass null instead.
                        violations.Add(new Violation(where, "AllowedValues is an empty list (pass null for free-text parameters)"));
                    }
                    else
                    {
                        var seenVals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (string a in allowed)
                        {
                            if (string.IsNullOrWhiteSpace(a))
                                violations.Add(new Violation(where, "AllowedValues contains an empty entry"));
                            else if (!seenVals.Add(a))
                                violations.Add(new Violation(where, $"AllowedValues contains a duplicate entry '{a}'"));
                        }
                        if (!string.IsNullOrWhiteSpace(def) && !allowed.Contains(def, StringComparer.OrdinalIgnoreCase))
                            violations.Add(new Violation(where, $"DefaultValue '{def}' is not one of AllowedValues [{string.Join(", ", allowed)}]"));
                    }
                }

                // The parameter must have a usable value domain: a non-empty default, or an option list.
                if (string.IsNullOrWhiteSpace(def) && (allowed == null || allowed.Count == 0))
                    violations.Add(new Violation(where, "parameter has neither a DefaultValue nor AllowedValues (UI would render an empty control)"));
            }
        }

        Assert.True(parameterized > 0, "expected at least one IParameterizedModRecipe in the registry");
        AssertNoNew("RecipeContractTests.Parameters", violations, ParamValueDomainExemptions);
    }

    // ================================================================ preview contract

    [Fact]
    public void AllRecipes_Preview_NeverThrows_AndAlwaysReturnsASummary()
    {
        var violations = new List<Violation>();

        foreach (var (imageName, img) in NeutralImages())
        {
            foreach (var r in UefiEngineBootstrap.CreateRecipes())
            {
                string id = string.IsNullOrWhiteSpace(r.Id) ? $"<no-id:{r.GetType().Name}>" : r.Id;

                try
                {
                    var prev = r.Preview(img);
                    if (prev == null)
                        violations.Add(new Violation(id, $"{imageName}: Preview returned null"));
                    else if (string.IsNullOrWhiteSpace(prev.Summary))
                        violations.Add(new Violation(id, $"{imageName}: Preview.Summary is empty"));
                }
                catch (Exception ex)
                {
                    violations.Add(new Violation(id, $"{imageName}: Preview threw {ex.GetType().Name}: {ex.Message}"));
                }

                if (r is IParameterizedModRecipe pr)
                {
                    try
                    {
                        // Defaults dictionary built defensively: a duplicate key must not masquerade as a Preview crash.
                        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var p in pr.Parameters ?? Array.Empty<ModRecipeParameter>())
                            if (!string.IsNullOrWhiteSpace(p?.Key)) defaults[p.Key] = p.DefaultValue ?? "";

                        var prev = pr.Preview(img, defaults);
                        if (prev == null)
                            violations.Add(new Violation(id, $"{imageName}: Preview(params=defaults) returned null"));
                        else if (string.IsNullOrWhiteSpace(prev.Summary))
                            violations.Add(new Violation(id, $"{imageName}: Preview(params=defaults).Summary is empty"));
                    }
                    catch (Exception ex)
                    {
                        violations.Add(new Violation(id, $"{imageName}: Preview(params=defaults) threw {ex.GetType().Name}: {ex.Message}"));
                    }
                }
            }
        }

        AssertNoNew("RecipeContractTests.Preview", violations, new Dictionary<string, string>());
    }

    // ================================================================ gate sanity

    /// <summary>
    /// Tokens that mark a recipe id as platform / chipset / OEM specific. Kept deliberately broad: a
    /// recipe that names a vendor or chipset generation must prove it can tell when it does NOT apply.
    /// </summary>
    private static readonly string[] PlatformTokens =
    {
        "intel-", "amd-", "epyc-",          // vendor / server families (uefi.intel-*, uefi.amd-*, uefi.epyc-*)
        "laptop", "mobile",                  // mobile-class gates
        "am4", "am5",                        // AMD desktop sockets
        "c621", "hedt", "x299", "w790",      // Intel HEDT / server chipsets
        "server",                             // Intel server wave
        "wrx80", "trx40", "trx50",            // AMD HEDT / workstation (Threadripper) waves
        "lga1155",                            // Sandy/Ivy Bridge wave
        "lga1150",                            // Haswell/Broadwell wave
        "x79",                                // X79 (LGA2011) wave + ME alt-disable strap
        "clevo",                              // Clevo NH5xAx Zen 3 hybrid audit
        "xeon",                               // Xeon E5 v3 turbo-unlock (0x306F2 microcode) recipe
        "z490",                               // ASRock Z490 BCLK unlock (BCLK IFR conditions + 150 MHz clamp + FSP-M UPD bits)
        "igpu", "gigabyte",                  // Intel iGPU DVMT / Gigabyte $BDR (vendor-owned code paths)
    };

    private static bool IsPlatformSpecific(IModRecipe r)
    {
        string id = (r.Id ?? "").ToLowerInvariant();
        return PlatformTokens.Any(t => id.Contains(t, StringComparison.Ordinal));
    }

    [Fact]
    public void PlatformSpecificRecipes_AreNotApplicable_OnTinyNeutralImages()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes();
        var platformSpecific = recipes.Where(IsPlatformSpecific).ToList();

        // Tripwire: if a rename ever makes the classifier collapse, the gate test would silently pass over nothing.
        Assert.True(platformSpecific.Count >= 40,
            $"platform-specific classifier matched only {platformSpecific.Count} of {recipes.Count} recipes — ids/comments drifted; " +
            "update PlatformTokens in RecipeContractTests.cs");

        var violations = new List<Violation>();
        foreach (var (imageName, img) in NeutralImages())
        {
            foreach (var r in platformSpecific)
            {
                string id = r.Id ?? $"<no-id:{r.GetType().Name}>";

                try
                {
                    var prev = r.Preview(img);
                    if (prev == null)
                        violations.Add(new Violation(id, $"{imageName}: Preview returned null"));
                    else if (prev.IsApplicable)
                        violations.Add(new Violation(id, $"{imageName}: IsApplicable=TRUE on a neutral image — {prev.Summary}"));
                }
                catch (Exception ex)
                {
                    violations.Add(new Violation(id, $"{imageName}: Preview threw {ex.GetType().Name}: {ex.Message}"));
                }

                if (r is IParameterizedModRecipe pr)
                {
                    try
                    {
                        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var p in pr.Parameters ?? Array.Empty<ModRecipeParameter>())
                            if (!string.IsNullOrWhiteSpace(p?.Key)) defaults[p.Key] = p.DefaultValue ?? "";

                        var prev = pr.Preview(img, defaults);
                        if (prev != null && prev.IsApplicable)
                            violations.Add(new Violation(id, $"{imageName}: IsApplicable=TRUE (params=defaults) on a neutral image — {prev.Summary}"));
                    }
                    catch (Exception ex)
                    {
                        violations.Add(new Violation(id, $"{imageName}: Preview(params=defaults) threw {ex.GetType().Name}: {ex.Message}"));
                    }
                }
            }
        }

        AssertNoNew("RecipeContractTests.PlatformGate", violations, PlatformGateExemptions);
    }

    [Fact]
    public void NeutralImages_OnlyGenericAllowListedRecipes_ReportApplicable()
    {
        var violations = new List<Violation>();
        var applicable = 0;

        foreach (var (imageName, img) in NeutralImages())
        {
            foreach (var r in UefiEngineBootstrap.CreateRecipes())
            {
                string id = string.IsNullOrWhiteSpace(r.Id) ? $"<no-id:{r.GetType().Name}>" : r.Id;

                ModRecipePreview? prev;
                try { prev = r.Preview(img); }
                catch (Exception ex)
                {
                    violations.Add(new Violation(id, $"{imageName}: Preview threw {ex.GetType().Name}: {ex.Message}"));
                    continue;
                }
                if (prev == null || !prev.IsApplicable) continue;

                applicable++;
                violations.Add(new Violation(id, $"{imageName}: claims IsApplicable on a neutral image — {prev.Summary}"));
            }
        }

        AssertNoNew("RecipeContractTests.NeutralApplicable", violations, NeutralImageGenericAllowList);
        Console.WriteLine($"[INFO] neutral images: {applicable} applicable recipe report(s), all allow-listed ({NeutralImageGenericAllowList.Count} entries).");
    }

    // ================================================================ neutral synthetic images

    /// <summary>
    /// Two tiny neutral images that carry NO platform/vendor/chipset marker FFS file, no chipset GUID, no
    /// microcode, no container wrapper (regions=0) and no vendor/board hint in the file name:
    ///   * "neutral-bare"    — a single 0x1000-byte UEFI FV header with no FFS files at all (Setup == null,
    ///                         detected family = UefiGeneric);
    ///   * "neutral-generic" — the same FV with exactly one FFS file: an AMI Setup form set holding three
    ///                         platform-agnostic questions (Bootup NumLock State / Fast Boot / Hyper-Threading).
    /// Built like the other tests' synthetic ROMs: one AMI Setup form set, one OneOf per question, option
    /// value = option index, option 0 = OptimalDefault.
    /// </summary>
    private static List<(string Name, UefiFirmwareImage Image)> NeutralImages()
    {
        byte[] bare = NeutralBareFv();
        byte[] generic = NeutralGenericSetupRom();

        var bareImg = (UefiFirmwareImage)Engine.Load(bare, "neutral-bare.rom", new ContainerInfo { PayloadLength = bare.Length }, Codecs);
        var genericImg = (UefiFirmwareImage)Engine.Load(generic, "neutral-generic.rom", new ContainerInfo { PayloadLength = generic.Length }, Codecs);

        Assert.Null(bareImg.Setup, "neutral-bare image must not parse a Setup form set (no FFS files)");
        Assert.NotNull(genericImg.Setup, "neutral-generic image must parse the synthetic Setup form set");

        return [("neutral-bare", bareImg), ("neutral-generic", genericImg)];
    }

    /// <summary>0x1000-byte UEFI FV header, no FFS files: no Setup, no chipset GUID, no microcode.</summary>
    private static byte[] NeutralBareFv()
    {
        byte[] buf = new byte[0x1000];
        buf.AsSpan().Fill(0xFF);
        new Guid("8C8CE578-8A3D-4F1C-9935-896185C32DD3").ToByteArray().CopyTo(buf, 0x10); // FFS2 FV signature
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0x20, 8), (ulong)buf.Length);
        Encoding.ASCII.GetBytes("_FVH").CopyTo(buf, 0x28);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x2C, 4), 0x00000800u);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x30, 2), 0x0048);
        buf[0x37] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x38, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x3C, 4), 0x1000);
        Checksums.FixSum16LEInPlace(buf.AsSpan(0, 0x48), 0x32);
        return buf;
    }

    private sealed record NeutralQ(string VarStore, string Name, string[] Options);

    /// <summary>FV (0x6000) with exactly one FFS file: an AMI Setup form set with generic knobs only.</summary>
    private static byte[] NeutralGenericSetupRom()
    {
        var questions = new[]
        {
            new NeutralQ(Setup, "Bootup NumLock State", ["On", "Off"]),
            new NeutralQ(Setup, "Fast Boot", ["Disabled", "Enabled"]),
            new NeutralQ(Setup, "Hyper-Threading", ["Disabled", "Enabled"]),
        };

        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "Neutral Setup", "Advanced" };
        var meta = new List<(int NameIdx, int[] OptIdx)>();
        foreach (var q in questions)
        {
            int ni = strs.Count; strs.Add(q.Name);
            strs.Add("help");
            var ois = new List<int>();
            foreach (var o in q.Options) { ois.Add(strs.Count); strs.Add(o); }
            meta.Add((ni, ois.ToArray()));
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
        static byte[] OneOf(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            byte[] d = new byte[15];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), ps);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hs);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), off);
            d[12] = 0; d[13] = 5; d[14] = 0;
            return d;
        }

        var fsData = new byte[20];
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);

        for (int i = 0; i < vsOrder.Count; i++)
        {
            byte[] vnBytes = Encoding.ASCII.GetBytes(vsOrder[i] + "\0");
            byte[] vs = new byte[20 + vnBytes.Length];
            new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32").TryWriteBytes(vs.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 0x400);
            Buffer.BlockCopy(vnBytes, 0, vs, 20, vnBytes.Length);
            Emit(0x24, false, vs);
        }
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });

        for (int i = 0; i < meta.Count; i++)
        {
            var m = meta[i];
            Emit(0x05, true, OneOf((ushort)(m.NameIdx + 1), (ushort)(m.NameIdx + 2), (ushort)(0x10 + i), VsId(questions[i].VarStore), (ushort)(0x10 + i)));
            for (int j = 0; j < m.OptIdx.Length; j++)
                Emit(0x09, false, new byte[] { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), j == 0 ? (byte)0x30 : (byte)0x00, 0, (byte)j });
            Emit(0x29, false);
        }
        Emit(0x29, false); Emit(0x29, false);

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
}
