using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Safety;
using BiosStudio.Core.Security;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Safety;

namespace BiosStudio.Cli.Commands;

/// <summary>
/// Shared glue between the CLI command handlers and the safety layer (protected-region guard,
/// post-write verification, risk confirmation). Kept in one small file so the command handlers
/// only need a couple of call sites each.
/// </summary>
internal static class SafetyWiring
{
    /// <summary>
    /// Evaluates the protected-region write guard for a planned edit set (UEFI engine or generic legacy mapper).
    /// The legacy mapper anchors module pattern patches on the module's ROM slot and skips Intel IFD zones for the
    /// legacy families (QC2-004).
    /// </summary>
    public static SafetyGateResult EvaluateGuard(IFirmwareImage image, FirmwareDetectionResult detection, SecurityReport security, FirmwarePatchPlan plan)
    {
        if (image is UefiFirmwareImage uefi)
            return UefiWriteGuard.EvaluatePlan(uefi, plan);
        var family = detection.Family != FirmwareFamily.Unknown ? detection.Family : image.Family;
        return BiosSafetyGate.Evaluate(detection.Unwrap.Payload, detection.Container, security,
            BiosSafetyGate.EditsFromPlan(plan, image), family: family);
    }

    /// <summary>
    /// Runs the post-write self-check (intended-range coverage + checksum / pad checks). For a legacy rebuild the
    /// owning module-chain region is supplied as a layout-shift window: the legacy engines re-encode a patched module
    /// and may relocate it, relinking every following module's NextLinkPos/checksum — those moved bytes are layout
    /// shift, validated by the engine's own invariants (FullReparse, BCS, protected holes, BootBlock), not strays
    /// (QC2-004: a checksum-clean legacy rebuild used to exit 3 with ~1300 "stray change(s)").
    /// </summary>
    public static WriteReport? VerifyAfterWrite(IFirmwareImage image, FirmwarePatchPlan plan, byte[] output)
    {
        if (output == null || output.Length == 0) return null;
        if (image is UefiFirmwareImage uefi)
            return UefiWriteGuard.VerifyWrite(uefi, plan, output);
        var windows = PostWriteVerifier.LegacyLayoutShiftWindows(image, plan);
        return PostWriteVerifier.Verify(image.RawBytes, output, BiosSafetyGate.EditsFromPlan(plan, image), null, "Legacy", windows);
    }

    /// <summary>Folds the write report into the build verification so WriteBuildResult exits 3 on stray/checksum failure.</summary>
    public static void AttachWriteReport(BuildResult build, WriteReport report)
    {
        build.Verification.Checks.Add(new VerificationCheck
        {
            Name = "Post-write: intended-range coverage",
            Passed = report.StrayChanges.Count == 0,
            Detail = report.StrayChanges.Count == 0
                ? "every changed byte lies inside an intended rule/recipe range"
                : $"{report.StrayChanges.Count} stray change(s) outside any intended range: " +
                  string.Join(", ", report.StrayChanges.Take(4).Select(s => $"0x{s.Offset:X8}+0x{s.Length:X}")),
        });

        foreach (var c in report.Checks)
        {
            if (c.Name.Equals("Image length preserved", StringComparison.OrdinalIgnoreCase)) continue;
            build.Verification.Checks.Add(new VerificationCheck
            {
                Name = "Post-write: " + c.Name,
                Passed = c.Passed,
                Detail = c.Detail,
            });
        }
    }

    /// <summary>Prints the guard refusal block (text) or a compact note; the caller returns a non-zero exit code.</summary>
    public static void PrintGuardRefusal(SafetyGateResult guard, bool dryRun)
    {
        Console.Error.WriteLine(dryRun
            ? "Refusing: dry-run protected-region guard reports edits inside blocked regions (apply would be refused)."
            : "Refusing to apply: protected-region write guard BLOCKED these edits:");
        Console.Error.WriteLine(guard.RenderText());
        Console.Error.WriteLine("Override with --allow-protected-regions only if you know these regions are safe to rewrite (requires a full verified SPI backup).");
    }

    /// <summary>Prints the risk-confirmation refusal block (text).</summary>
    public static void PrintConfirmationRefusal(RiskConfirmation confirm)
    {
        Console.Error.WriteLine("Refusing to apply: this modification is high-risk and requires explicit confirmation.");
        Console.Error.WriteLine(confirm.RenderText());
        Console.Error.WriteLine("Pass --yes to confirm after reviewing the checklist above.");
    }
}
