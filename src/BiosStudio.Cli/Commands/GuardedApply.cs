using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Safety;

namespace BiosStudio.Cli.Commands;

/// <summary>
/// QC2-006: the single guarded write path for every CLI command that mutates a firmware image.
/// Before this helper only <c>patch</c> and <c>recipes apply</c> enforced the safety layer; <c>setup</c> edits,
/// <c>insert</c>/<c>delete</c>/<c>replace</c>, <c>ucode</c>/<c>images</c>/<c>logo swap</c> and <c>me --replace-me/--set-hap</c>
/// rebuilt and wrote the image with no guard, no <c>--yes</c> policy check and no post-write verifier.
///
/// Enforcement order (identical for every command, and identical to the order <c>patch</c> / <c>recipes apply</c>
/// already used):
///   1. protected-region write guard (deny-by-default; <c>--allow-protected-regions</c> overrides);
///   2. risk-confirmation policy (<c>--yes</c>) — evaluated before the rebuild, applied after it so that a rebuild
///      which turns out byte-identical (e.g. <c>replace</c> with the same payload) needs no confirmation;
///   3. rebuild (<see cref="IFirmwareImage.Rebuild"/>), or a direct byte write for raw-region commands;
///   4. post-write self-check (intended-range coverage + FFS/FV checksum + pad invariance) unless disabled;
///   5. <see cref="CliRuntime.WriteBuildResult"/> (backup-on-write, atomic write, exit 3 on a failed verification).
/// </summary>
internal static class GuardedApply
{
    /// <summary>
    /// Guards, rebuilds, verifies and writes a plan via <see cref="IFirmwareImage.Rebuild"/>.
    /// </summary>
    /// <param name="declaredRisk">Risk the caller declares for this modification (recipes/packs use their own level).</param>
    /// <param name="isPack">True when <paramref name="declaredRisk"/> comes from a patch pack (only affects the policy wording).</param>
    /// <param name="afterBuild">Optional callback run after the rebuild + verify, before the file is written (e.g. runtime commands).</param>
    /// <param name="verifyAfterWrite">Pass false only for engines that apply their own relocations and cannot express their intended ranges as a plan (microcode engines).</param>
    /// <param name="guardPlan">Optional alternate plan used for the protected-region guard and risk policy when the rebuild plan's
    /// op geometry is not the byte range the edit consumes (e.g. <c>insert</c>: the rebuild plan anchors InsertNode on the FV base
    /// while the new file is written into the FV's trailing free space). The rebuild and post-write verifier still use <paramref name="plan"/>.</param>
    /// <param name="extraJson">Optional object whose properties are appended to the --json result document (e.g. recipe runtime commands).</param>
    public static int Apply(
        LoadedFirmware fw,
        FirmwarePatchPlan plan,
        string outPath,
        CliGlobalOptions opts,
        SecuritySeverity declaredRisk = SecuritySeverity.Info,
        bool isPack = false,
        Action<BuildResult>? afterBuild = null,
        bool verifyAfterWrite = true,
        FirmwarePatchPlan? guardPlan = null,
        object? extraJson = null)
    {
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{fw.Path}'.", 1);
        return ApplyWith(fw, plan, () => fw.Image.Rebuild(plan), outPath, opts, declaredRisk, isPack, afterBuild, verifyAfterWrite, guardPlan, extraJson);
    }

    /// <summary>
    /// Same guarded path as <see cref="Apply"/>, for engines that produce the rebuilt bytes themselves
    /// (e.g. <c>ucode swap</c> → <see cref="IMicrocodeEngine.ApplyPlan"/>) while <paramref name="plan"/> still declares
    /// the intended byte ranges for the guard and the confirmation policy.
    /// </summary>
    public static int ApplyWith(
        LoadedFirmware fw,
        FirmwarePatchPlan plan,
        Func<BuildResult> rebuild,
        string outPath,
        CliGlobalOptions opts,
        SecuritySeverity declaredRisk = SecuritySeverity.Info,
        bool isPack = false,
        Action<BuildResult>? afterBuild = null,
        bool verifyAfterWrite = true,
        FirmwarePatchPlan? guardPlan = null,
        object? extraJson = null)
    {
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{fw.Path}'.", 1);
        return ApplyCore(fw, plan, outPath, opts, declaredRisk, isPack, verifyAfterWrite, rebuild, afterBuild, guardPlan, extraJson);
    }

    /// <summary>
    /// Guards, verifies and writes bytes produced without <see cref="IFirmwareImage.Rebuild"/> (e.g.
    /// <c>me --replace-me</c> / <c>me --set-hap</c>). <paramref name="plan"/> must describe the intended byte ranges
    /// (<see cref="PatchOperationKind.OverwriteBytes"/> with PreviousBytes/NewBytes) so the guard and the
    /// intended-range verifier can see them.
    /// </summary>
    public static int ApplyDirect(
        LoadedFirmware fw,
        FirmwarePatchPlan plan,
        byte[] outputBytes,
        string outPath,
        CliGlobalOptions opts,
        SecuritySeverity declaredRisk = SecuritySeverity.Info,
        bool isPack = false,
        string summary = "",
        Action<BuildResult>? afterBuild = null)
    {
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{fw.Path}'.", 1);
        byte[] baseline = fw.Image.RawBytes;
        return ApplyCore(fw, plan, outPath, opts, declaredRisk, isPack, verifyAfterWrite: true,
            rebuild: () => new BuildResult
            {
                Success = true,
                OutputBytes = outputBytes,
                SizePreserved = outputBytes.Length == baseline.Length,
                ZeroShiftGapMode = true,
                Summary = summary,
                Verification = new VerificationResult(),
            },
            afterBuild: afterBuild);
    }

    /// <summary>
    /// Single intended-range plan for a contiguous raw write (e.g. an Intel ME region replacement or the 4-byte
    /// descriptor strap word) — one <see cref="SafetyEdit"/> for the guard / verifier instead of one per changed byte run.
    /// </summary>
    public static FirmwarePatchPlan PlanRange(int offset, int length, string label)
    {
        var plan = new FirmwarePatchPlan();
        if (offset < 0 || length <= 0) return plan;
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            Offset = offset,
            NewBytes = new byte[length],
            Description = label,
        });
        return plan;
    }

    private static int ApplyCore(
        LoadedFirmware fw,
        FirmwarePatchPlan plan,
        string outPath,
        CliGlobalOptions opts,
        SecuritySeverity declaredRisk,
        bool isPack,
        bool verifyAfterWrite,
        Func<BuildResult> rebuild,
        Action<BuildResult>? afterBuild,
        FirmwarePatchPlan? guardPlan = null,
        object? extraJson = null)
    {
        IFirmwareImage image = fw.Image!;

        // The engine-level protected-range override must agree with the guard override flags: --allow-protected-regions
        // previously only opened the guard while the engine rebuild (FfRebuilder / legacy BootBlock invariants) still
        // refused unless --force. --force alone no longer opens a blocked zone because the guard is checked first.
        plan.AllowProtectedRangeOverride |= opts.Force || opts.AllowProtectedRegions;

        // ---- 1. Protected-region write guard (deny-by-default) ----
        // QC fix 2026-12-30 (F21): callers whose rebuild-plan geometry is not the byte range the edit consumes
        // (insert writes into the FV trailing free space, not at the FV base) pass an explicit guardPlan.
        FirmwarePatchPlan policyPlan = guardPlan ?? plan;
        SafetyGateResult guard = SafetyWiring.EvaluateGuard(image, fw.Detection, fw.Security, policyPlan);
        // QC fix 2026-12-30 (F22): every non-zero --json path carries exitCode.
        if (guard.IsBlocked && !opts.AllowProtectedRegions)
        {
            if (opts.Json) CliRuntime.WriteJson(new { Success = false, Error = "protected-region guard blocked the apply", ExitCode = 2, Guard = guard });
            else SafetyWiring.PrintGuardRefusal(guard, dryRun: false);
            return 2;
        }
        if (guard.IsBlocked)
            Console.Error.WriteLine("[WARN] --allow-protected-regions: writing into blocked protected regions (guard override active).");
        else if (!guard.IsClean && !opts.Json)
            Console.WriteLine(guard.RenderText());

        // ---- 2. Risk-confirmation policy (decided after the rebuild, see below) ----
        RiskConfirmation confirm = BiosRiskPolicy.Evaluate(fw.Security, declaredRisk, policyPlan, guard, fw.Detection.Container.WrapperKind, isPack);

        // ---- 3. Rebuild ----
        BuildResult build = rebuild();
        if (!build.Success)
            return CliRuntime.WriteBuildResult(build, outPath, opts, sourcePath: fw.Path, sourceBytes: fw.OriginalBytes);

        bool noOp = build.OutputBytes.Length == image.RawBytes.Length
                    && build.OutputBytes.AsSpan().SequenceEqual(image.RawBytes);

        if (confirm.Required && !opts.Yes && !noOp)
        {
            if (opts.Json) CliRuntime.WriteJson(new { Success = false, Error = "risk confirmation required (--yes)", ExitCode = 2, Confirmation = confirm, Guard = guard });
            else SafetyWiring.PrintConfirmationRefusal(confirm);
            return 2;
        }
        if (confirm.Required && noOp && !opts.Yes && !opts.Json)
            Console.WriteLine("  [INFO] rebuild produced a byte-identical image — no bytes changed, --yes confirmation not required.");
        else if (confirm.Required && opts.Yes)
            Console.Error.WriteLine($"[CONFIRM] --yes accepted: {string.Join("; ", confirm.Reasons)}");

        // ---- 4. Post-write self-check ----
        WriteReport? writeReport = null;
        if (verifyAfterWrite && opts.VerifyOutput)
        {
            writeReport = SafetyWiring.VerifyAfterWrite(image, plan, build.OutputBytes);
            if (writeReport != null) SafetyWiring.AttachWriteReport(build, writeReport);
        }

        afterBuild?.Invoke(build);

        // ---- 5. Backup + atomic write + exit code ----
        // fw.Path is always the primary input: commands that load a second ROM (e.g. `ucode swap` donor) must never
        // let the backup/rollback copy or the in-place check resolve to the donor image.
        return CliRuntime.WriteBuildResult(build, outPath, opts, sourcePath: fw.Path, writeReport: writeReport, sourceBytes: fw.OriginalBytes, extraJson: extraJson);
    }

    /// <summary>
    /// Builds an intended-range plan from the byte diff between two equal-length (or length-changing) buffers.
    /// Used for raw-region commands that do not go through a plan (Intel ME region replacement, HAP strap edit, ACPI/DMI/OpROM
    /// in-place edits) so the guard and the post-write verifier see exactly what was written.
    /// </summary>
    public static FirmwarePatchPlan PlanFromDiff(byte[] before, byte[] after, string label)
    {
        var plan = new FirmwarePatchPlan();
        if (before == null || after == null) return plan;

        if (before.Length != after.Length)
        {
            // Length change: the affected span is everything from the first difference to the end of the longer buffer.
            int common = Math.Min(before.Length, after.Length);
            int first = 0;
            while (first < common && before[first] == after[first]) first++;
            int len = Math.Max(before.Length, after.Length) - first;
            var prev = first < before.Length ? before.AsSpan(first, before.Length - first).ToArray() : Array.Empty<byte>();
            var next = first < after.Length ? after.AsSpan(first, after.Length - first).ToArray() : Array.Empty<byte>();
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                Offset = first,
                PreviousBytes = prev,
                NewBytes = next,
                Description = label,
            });
            return plan;
        }

        int i = 0;
        while (i < after.Length)
        {
            if (before[i] == after[i]) { i++; continue; }
            int start = i;
            while (i < after.Length && before[i] != after[i]) i++;
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                Offset = start,
                PreviousBytes = before.AsSpan(start, i - start).ToArray(),
                NewBytes = after.AsSpan(start, i - start).ToArray(),
                Description = label,
            });
        }
        return plan;
    }
}
