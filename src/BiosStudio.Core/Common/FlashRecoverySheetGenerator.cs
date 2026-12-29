using System.Security.Cryptography;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;

namespace BiosStudio.Core.Common;

/// <summary>
/// Generates a companion `flash_and_recovery.md` safety sheet alongside any saved/packaged modded BIOS image
/// containing SHA-256 hashes, vendor Flashback filenames, FPT/AFU/flashrom commands, FPT Error 26/280/318/368
/// remediation, CH341A 3.3V/1.8V adapter warnings, and post-flash Clear CMOS instructions.
/// </summary>
public static class FlashRecoverySheetGenerator
{
    public static string Generate(
        ReadOnlySpan<byte> originalBytes,
        ReadOnlySpan<byte> modifiedBytes,
        string sourceFileName,
        string outputFileName,
        FirmwareDetectionResult detection,
        SecurityReport security,
        IntelMeInfo? meInfo = null,
        VerificationResult? verification = null,
        IEnumerable<string>? modNotes = null)
    {
        string origSha = Convert.ToHexString(SHA256.HashData(originalBytes));
        string modSha = Convert.ToHexString(SHA256.HashData(modifiedBytes));
        var diff = ByteDiff.Compare(originalBytes, modifiedBytes);

        var sb = new StringBuilder();
        sb.AppendLine($"# Flash & Recovery Sheet — `{outputFileName}`");
        sb.AppendLine();
        sb.AppendLine("## 1. Image Provenance & Integrity");
        sb.AppendLine($"- **Original Image:** `{sourceFileName}` ({originalBytes.Length:N0} B) — SHA-256: `{origSha}`");
        sb.AppendLine($"- **Modified Image:** `{outputFileName}` ({modifiedBytes.Length:N0} B) — SHA-256: `{modSha}`");
        sb.AppendLine($"- **Byte Delta:** {(diff.IsIdentical ? "Byte-identical (0 bytes changed)" : $"{diff.TotalChangedBytes:N0} byte(s) changed across {diff.Ranges.Count} range(s)")}");
        sb.AppendLine($"- **Firmware Family:** `{detection.Family}` (Confidence: {detection.Confidence}%)");
        sb.AppendLine($"- **Outer Wrapper:** `{detection.Container.WrapperKind}` — {detection.Container.Description}");
        if (detection.IntelIfd != null)
            sb.AppendLine($"- **Intel IFD:** v{detection.IntelIfd.Version}, Host FLMSTR1={(detection.IntelIfd.IsHostAccessUnlocked ? "UNLOCKED" : "LOCKED")}, {detection.IntelIfd.HapFlagName}={(detection.IntelIfd.HapOrMeAltDisableSet?.ToString() ?? "Unknown")}");
        if (meInfo != null)
            sb.AppendLine($"- **Intel ME/CSME:** v{meInfo.VersionString} ({meInfo.SkuHint}), {meInfo.Partitions.Count} `$FPT` partition(s), Checksum={(meInfo.FptChecksumValid ? "OK" : "BAD")}");
        if (detection.AmdEfs != null)
            sb.AppendLine($"- **AMD EFS:** @ 0x{detection.AmdEfs.EfsOffset:X}, {detection.AmdEfs.Directories.Count} PSP/BIOS director(y/ies)");

        if (modNotes != null)
        {
            var notesList = modNotes.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            if (notesList.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 2. Applied Modifications");
                foreach (var n in notesList) sb.AppendLine($"- {n}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## 3. Anti-Brick Security Verdict");
        sb.AppendLine($"- **Highest Severity:** `{security.HighestSeverity}` (Brick Risk: `{security.HasBrickRisk}`)");
        sb.AppendLine($"- **Intel Boot Guard:** `{security.BootGuard.Profile}` — {security.BootGuard.Summary}");
        sb.AppendLine($"- **Intel BIOS Guard (PFAT):** {(security.IntelBiosGuardPresent ? "PRESENT (blocks unsigned software flashing)" : "Not detected")}");
        sb.AppendLine($"- **AMD PSB:** {(security.AmdPsbSigned ? "SIGNED ($PSP 0x05/0x07 — DO NOT flash onto PSB-fused CPUs!)" : "Not detected")}");
        sb.AppendLine($"- **Vendor Signature:** {(security.HasCapsuleSignature ? security.CapsuleSignatureKind ?? "Present" : "None")}");

        foreach (var f in security.Findings)
            sb.AppendLine($"- **[{f.Severity}] `{f.Code}`:** {f.Title} — {f.Recommendation ?? f.Details}");

        if (verification != null && verification.Checks.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 4. Pre-Flash Verification Checks");
            foreach (var c in verification.Checks)
                sb.AppendLine($"- `[{(c.Passed ? "PASS" : "FAIL")}]` **{c.Name}:** {c.Detail}");
        }

        sb.AppendLine();
        sb.AppendLine("## 5. Recommended Flashing Methods");
        AppendVendorFlashGuidance(sb, detection, outputFileName);

        sb.AppendLine();
        sb.AppendLine("### External Hardware SPI Programmer (Universal Unbrick / Locked Platforms)");
        sb.AppendLine("- **Programmer Warning:** If using a **CH341A**, ensure the **3.3 V data-line hardware mod** is applied (unmodified black CH341A outputs 5 V on data pins!). Use a **1.8 V level-shifter adapter** for 1.8 V SPI chips (common on AMD AM4/AM5 & modern laptops — e.g., `W25Q128FW`/`MX25U*`).");
        sb.AppendLine("```bash");
        sb.AppendLine("# 1. Dump twice and verify byte-identical backup BEFORE erasing:");
        sb.AppendLine("flashrom -p ch341a_spi -r backup1.bin");
        sb.AppendLine("flashrom -p ch341a_spi -r backup2.bin");
        sb.AppendLine("diff -s backup1.bin backup2.bin");
        sb.AppendLine("# 2. Write modified image and verify:");
        sb.AppendLine($"flashrom -p ch341a_spi -w \"{outputFileName}\"");
        sb.AppendLine("```");

        sb.AppendLine();
        sb.AppendLine("## 6. Intel FPT Error Remediation Cheat-Sheet");
        sb.AppendLine("| FPT Error | Cause | Remediation |");
        sb.AppendLine("|---|---|---|");
        sb.AppendLine("| **Error 26** | `FLMSTR1` / Flash Descriptor locks ME/FD read-write | Flash BIOS region only (`fptw64 -bios -f ...`), or unlock `FLMSTR1` with hardware programmer / HDA_SDO pin override. |");
        sb.AppendLine("| **Error 280** | `BIOS Lock` (`BLE`) or `FPRR` / `SMI Lock` enabled in Setup | Run `BIOSAnythingCli setup flash-locks <rom>`, disable `BIOS Lock` + `FPRR` via `setup_var_cv` / `AMISetupWriter` in EFI shell, reboot, and retry. |");
        sb.AppendLine("| **Error 318** | ME region locked or incompatible FPT version | Match FPT major version to CSME major version (e.g., CSME 11 -> FPT 11.x); use `-bios` if only BIOS changed. |");
        sb.AppendLine("| **Error 368** | Flash Protection Range Registers (`PR0`–`PR4`) / BIOS Guard PFAT active | Disable `FPRR` via `setup_var_cv` if PFAT is absent; if `_AMIPFAT` BIOS Guard is active, flash via USB Flashback or external SPI programmer. |");

        sb.AppendLine();
        sb.AppendLine("## 7. Mandatory Post-Flash Checklist");
        sb.AppendLine("1. Perform a full **AC cold power cycle** (unplug PSU / disconnect battery for 30 seconds).");
        sb.AppendLine("2. **Clear CMOS** (jumper/button) and execute **Load Optimized Defaults** so updated Optimal/Failsafe defaults propagate into NVRAM/CMOS.");
        sb.AppendLine("3. First boot after memory/ME/AGESA edits may take 1–3 minutes of memory training — do not interrupt power.");
        sb.AppendLine("4. Verify backup file (`backup1.bin`) is stored safely off-machine before changing any voltage/OC settings.");

        return sb.ToString();
    }

    private static void AppendVendorFlashGuidance(StringBuilder sb, FirmwareDetectionResult detection, string outName)
    {
        string vendor = (detection.Container.VendorHint ?? "").ToUpperInvariant();
        if (vendor.Contains("ASUS") || detection.Container.WrapperKind == WrapperKind.AsusCap)
        {
            sb.AppendLine("- **ASUS USB BIOS Flashback:** Re-wrap with original `.CAP` header (`BIOSAnythingCli package <raw> <board>.CAP --rewrap <orig.CAP>`), format a USB 2.0 stick as **FAT32 (MBR)**, rename to the board's exact Flashback filename (e.g., `M11G.CAP`, `SZ790E.CAP`, `B850MAYW.CAP`, `Z10PEWS.CAP`), insert into the Flashback port, and hold the Flashback button for 3 seconds.");
            sb.AppendLine($"- **Intel FPT (if BIOS Guard/Lock disabled):** `FPTW64.exe -bios -f \"{outName}\"` (followed by `FPTW64.exe -greset` if ME/FD changed).");
        }
        else if (detection.AmdEfs != null)
        {
            sb.AppendLine("- **ASRock / AMD AM5 Flashback:** Format FAT32 USB stick, rename to **`CREATIVE.ROM`** for ASRock Flashback (or **`PSPBIOS.IMG`** for BIOSUBU). On MSI use **`MSI.ROM`**; on Gigabyte use **`GIGABYTE.bin`**.");
        }
        else if (detection.Family is FirmwareFamily.LegacyAmiBios6 or FirmwareFamily.LegacyAmiBios8)
        {
            sb.AppendLine($"- **Legacy AMIBIOS8 (`AFUDOS` / `AFUWIN`):** `AFUDOS \"{outName}\" /P /B /N /C` — **WARNING:** `AFU` often skips Module `0x55` (Memory Init) and BootBlock SPI drivers; use an external SPI programmer for Module `0x55` or 4 MB mirrored ROMs!");
        }
        else if (detection.Family is FirmwareFamily.LegacyAward or FirmwareFamily.LegacyPhoenixAward)
        {
            sb.AppendLine($"- **Legacy Award (`AWDFLASH`):** `AWDFLASH \"{outName}\" /py /sn /cc /cd /cp /wb` (ensure BootBlock was not altered unless intentional).");
        }
        else
        {
            sb.AppendLine($"- **Intel FPT (when unlocked):** `FPTW64.exe -bios -f \"{outName}\"`");
            sb.AppendLine($"- **AMI Aptio IV (`AFUWIN` 3.05.04):** `AFUWINx64.exe \"{outName}\" /GAN` (Aptio IV only; not supported on Aptio V).");
        }
    }
}
