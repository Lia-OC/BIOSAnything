# BIOSAnything — Universal BIOS Editor

<p align="center"><img src="docs/logo.svg" alt="BIOSAnything logo" width="140"></p>

A zero-dependency **.NET 9** universal desktop & laptop firmware editor, inspector, patcher, and anti-brick verifier spanning **modern UEFI** and **Legacy BIOS** platforms — featuring a dark graphite Windows Studio GUI (`BIOSAnything.exe`) and a scriptable headless CLI (`BIOSAnythingCli.exe`).

---

## Supported Firmware Formats & Platforms

### Modern UEFI
- **AMI Aptio IV & V** (desktop & laptop: ASUS, ASRock, MSI, Gigabyte, EVGA, Clevo, Supermicro) — full FFSv2/v3, LZMA1 (with native `lzma7zenc.dll` acceleration), LZMA86 (x86 BCJ), Tiano, EFI 1.1, Brotli, Zlib/AMD-Zlib, GZip, 3-layer Setup (`Setup` IFR + `AMITSE` + `SetupData` + `StdDefaults` NVAR).
- **InsydeH2O** (Acer, HP, Lenovo IdeaPad/Legion, Framework, Clevo) — `$BVDT$` metadata, `$VSS` variable store, `SetupUtility` HII/IFR & PE32 tab-lock analyzer.
- **Phoenix SecureCore Technology (SCT)** (Lenovo ThinkPad, Samsung, Fujitsu) — HII/IFR discovery & `BCP`/`VPD` metadata.
- **Generic EDK2 / UEFI PI** Firmware Volumes (`_FVH`).

### Legacy BIOS
- **AMIBIOS6 & AMIBIOS8 (`AMIBIOSC0800` Core 8.00)** — real 20-byte module chains, 8-byte AMI-LH5 framing, `0x1B` SLAB sub-modules, `0x21` `"GNAL"` strings, `0x06` `"_AMIDMI_"`, `0x11` Intel microcode, `0x20` PCI OpROMs, `0x0E`/`0x3C` GIF/BMP logos, `0x55` PE32 Memory Init, `$BCS` 32-bit BootBlock checksum, and 2 MB ↔ 4 MB dual-mirrored SPI images.
- **Award 4.51PG & Phoenix-Award 6.00PG** — LHA Level-0/1 (`-lh5-`/`-lh0-`), CBROM extract/replace/insert/delete, MODBIN6 `_ITEM.BIN` & `_EN_CODE.BIN` Setup editing, EPA/`AWBM` logos, `NCPUCODE.BIN` with `0xFF` shrink hygiene, and 4-layer Award checksums.
- **PhoenixBIOS 4.0 / FirstBIOS** — `.WPH` trailer unwrap/rewrap, `BCP` chain (`BCPSYS`/`BCPVPD`/`BCPNV`/`BCPSM`), 27-byte module chains, `LZINT`/`LZSS`/`LH5`, `TEMPLAT`/`STRINGS` Setup editing, and ThinkPad `1802`/`1804` & HP `104` wireless whitelist scanner.

### Outer Containers & Chip Flash Layouts
- **Capsules & Wrappers:** ASUS / AMI Aptio `.CAP` (variable `0x50`/`0x800`/`0x1000`/`0x2000` headers + Flashback re-wrap), Standard UEFI & FMP capsules, Dell `PFS.HDR.` (raw & Zlib-compressed + CRC-32) & `$RBU` `.HDR`, Insyde `$_IFLASH_*`, HP signed headers/trailers, Lenovo `.FL1`/`.FL2`, Phoenix `.WPH`.
- **Intel SPI Flash Descriptor (IFD v1 & v2):** `FREG0`–`FREG15`, `FLMSTR1`–`FLMSTR3` lock detection & safe Host unlock, `PCHSTRP0` HAP / `MeAltDisable`, VSCC SPI JEDEC table, and **Intel ME / CSME `$FPT`** partition & `$MN2` version parser.
- **AMD EFS / PSP / BIOS Directories:** EFS Gen 1 & AM5 Gen 2 (`0x55AA55AA`), `$PSP`, `$PL2`, `2PSP`, `$BHD`, `$BL2`, `2BHD`, AM5 32-byte Image Slot Headers (`0x48`/`0x4A` → `$PL2` → `0x49` `$BL2`), Fletcher-32 checksum recalculation, and `$PS1`-wrapped Zen 4/5 microcodes.

---

## Key Features

- **6-Tab Dark Graphite Studio GUI (`BiosStudio.App`)**:
  1. **Dashboard & Security Audit:** Visual flash region map, Intel ME/HAP & AMD AM5 summaries, zero-flash OEM unlock hints (AMD CBS/PBS form-browser route, Lenovo `!cE`, Fujitsu, `zedk`), and live Boot Guard / FIT / BIOS Guard / AMD PSB / HP Sure Start risk badges.
  2. **Universal Setup & Menu Editor:** Unified form tree, readable *"Why Suppressed / Locked?"* (`SuppressIf`, `GrayOutIf`, `DisableIf`, Access Level, Legacy visibility), Failsafe & Optimal default editing, in-place string renaming, and one-click `setup_var_cv` / `RU.efi` / `AMISetupWriter` export.
  3. **Firmware Explorer & Hex/Module Manager:** Universal tree with paged Hex+ASCII viewer, FV free-space inspector, extract/replace/delete, and polarity-safe `.efi` → `.ffs` (`NX_COMPAT` + auto `0xF8`/`0x07` State) & RAW code-cave injection.
  4. **Modding & Patch Studio:** Community `IModRecipe` runner — 143 UEFI + legacy recipes incl. Unlock Hidden Menus, CFG/OC Lock, UnderVolt Protection/CEP, DRAM-VDIMM voltage & fan unlocks, MMIO/Above 4G, ReBAR + ReBarDxe inject, NVMe DXE inject, PCIe Bifurcation/ASPM, DVMT/Aperture, Memory Training, Power/Thermal limits, AMD PBO/SoC, Flash-Lock Prep, CSM cleanup, Intel SMM CPUID Spoof, Gigabyte `$BDR` bypass, legacy SPI chip patch, plus the setup-toggle pack: **Virtualization (VT-x/VT-d/IOMMU/SVM), XMP/DOCP/EXPO, Speed Shift (HWP), C-States/C1E/EIST, Spread Spectrum, TPM 2.0/fTPM/PTT, Legacy USB/XHCI hand-off, Hyper-Threading & core controls, SATA AHCI + VMD/RST off, Secure Boot disable, AC power-loss → Power On, Fast Boot disable, AM5 Memory Context Restore/Power Down, Intel MRC Fast Boot, Intel Memory Training Algorithms** — full **UEFIPatch `patches.txt` Engine** (`.` nibble wildcards & nibble preservation + built-in packs), and **Table Locator & Crossflash Toolkit** (CPUID, SPI JEDEC, PCI DID, Voltage Clamps, Flash-Lock Detector, 2-ROM Diff, 2 MB → 4 MB Mirror).
  7. **GPU VBIOS Tools — PCI-E 2.0 Link-Speed Mod:** standalone dialog (Dashboard quick action, no motherboard ROM needed) for legacy NVIDIA VBIOS dumps: Tesla 1.0 (`0x8C→0xFD`), Tesla 2.0 (`0x107→0xFD`), Fermi (`0x68+=2`, `0x6B-=2`) with auto generation detection, live byte-change preview, checksum repair and atomic Save-As.
  5. **Hardware Tables:** Intel (+FIT sync) & AMD (`$BHD`/`$PS1`) CPU microcode, PCI Option ROMs, ACPI (`SLIC` 2.1, `MSDM`, SDT), SMBIOS/DMI (including compressed sections & `_AMIDMI_`), Intel ME `$FPT`, and discrete GPU VBIOS/GOP.
  6. **Boot Logos & Theme Recolor:** 6 UEFI vendor image models + Legacy Award EPA/`AWBM` & AMIBIOS8 GIF/BMP logos, single-slot HSV recolor with gray protection, and whole-theme batch color remap.
- **Anti-Brick Pre-Flash Verification & Recovery Sheet:**
  - Byte-exact no-edit Tier-0 preservation, gap-mode LZMA1/Tiano rebuild, FIT Type `0x01`/`0x07` pointer audit, FV pad-file byte invariance (pad-file shift guard), protected-range overlap blocking (Boot Guard IBB, AMD PSB, Legacy BootBlock), and companion `flash_and_recovery.md` export (SHA-256, Flashback filenames, FPT/AFU/flashrom commands, FPT Error `26`/`280`/`318`/`368` fixes, CH341A 3.3 V / 1.8 V & Clear CMOS checklist).

---

## Build, Run & Test (100% Offline, Zero NuGet Dependencies)

Requires **.NET 9 SDK** (`net9.0` / `net9.0-windows`).

```powershell
# Build entire multi-project solution (Release)
dotnet build BIOSAnything.sln -c Release

# Launch Dark Studio Desktop GUI
.\src\BiosStudio.App\bin\Release\net9.0-windows\BIOSAnything.exe

# Run full automated test suite (98 tests across Core, Codecs, UEFI, Legacy & CLI)
dotnet run --project tests\BiosStudio.Tests\BiosStudio.Tests.csproj -c Release
```

---

## CLI Quick Reference (`BIOSAnythingCli`)

Both `BIOSAnythingCli.exe` and `BIOSAnything.exe <subcommand|--flag>` support headless automation with `--json`, `--force`, `--mt <N>`, and `--engine=cs|native`:

```powershell
# Inspect, security audit, and unwrap vendor capsules
BIOSAnythingCli inspect <rom> [--json]
BIOSAnythingCli security <rom> [--unlock-ifd <out>]
BIOSAnythingCli unwrap <input.cap|.wph|.fd|.pfs> <out.bin>

# Firmware tree, free space & module management
BIOSAnythingCli tree <rom> [--depth N] [--filter TEXT]
BIOSAnythingCli tree free-space <rom>
BIOSAnythingCli extract <rom> <node-id> <out> [--raw]
BIOSAnythingCli replace <rom> <node-id> <payload> <out>
BIOSAnythingCli insert <rom> <parent-id> <payload> <out> [--guid <g>] [--type RAW|PE32|DXE]
BIOSAnythingCli delete <rom> <node-id> <out>

# Universal Setup editor, Flash-Lock detector & Mod Recipes
BIOSAnythingCli setup <rom> list | search <q> | why <qid> | unhide <qid|all> <out>
BIOSAnythingCli setup <rom> set-access <qid> <User|Hidden> <out>
BIOSAnythingCli setup <rom> set-default <qid> <optimal|failsafe> <val> <out>
BIOSAnythingCli setup <rom> export-setupvar --out <vars.txt>
BIOSAnythingCli setup <rom> flash-locks
BIOSAnythingCli recipes <rom> list | preview <id> | apply <id> <out> [--param k=v]

# UEFIPatch engine, Table Locator, Intel ME, Microcode, Logos & Tables
BIOSAnythingCli patch packs
BIOSAnythingCli patch <rom> <patches.txt|pack-id> [out] [--dry-run] [-p "<rule>"]
BIOSAnythingCli scan-tables <rom>
BIOSAnythingCli me <rom> [--extract-me <out>] [--replace-me <file> <out>] [--set-hap on|off <out>]
BIOSAnythingCli ucode <rom> list | extract <idx> <out> | swap <donor-rom> <out>
BIOSAnythingCli images <rom> list | extract <slot> <out> | swap <slot> <img-file> <out>
BIOSAnythingCli tables <rom> acpi|dmi|oprom [--extract <idx> <out>] [--patch-oem ...]

# Packaging, Crossflash diff, Legacy 4 MB mirror & Pre-Flash verification
BIOSAnythingCli package <rom> <out> [--rewrap <orig.cap>] [--recovery-sheet]
BIOSAnythingCli diff <romA> <romB>
BIOSAnythingCli legacy mirror4m <2mb-rom> <4mb-out>
BIOSAnythingCli verify <orig-rom> <mod-rom> [--by-module]

# Exit codes: 0 ok · 1 usage/lookup error · 2 build/safety refusal · 3 verification did not pass (use --force to accept)
# Output is written atomically (tmp + rename); the input ROM is never overwritten in place unless --force is given.

# GPU VBIOS PCI-E 2.0 link-speed mod (legacy NVIDIA Tesla 1.0 / Tesla 2.0 / Fermi)
BIOSAnythingCli gpu-pcie2 <nvidia-vbios.rom> <out.rom> [--gen tesla1|tesla2|fermi]

# Test suite (92 tests) and audit notes
dotnet run --project tests\BiosStudio.Tests\BiosStudio.Tests.csproj -c Release
# see docs\AUDIT-2026-12-23.md
```

Legacy v1 flags (`--walk`, `--hii`, `--browser`, `--suppwhy`, `--romsave`, `--rename`, `--imglist`, `--imgswap`, `--ucodelist`, `--ucodeswap`, `--selftest`) remain supported for backward compatibility.

---

## Project Architecture

See [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) for the full 7-project dependency layout:
- `src/BiosStudio.Core` — Frozen contracts, primitives, containers (IFD/ME/AMD EFS/Capsules), security analyzer, UEFIPatch engine, Table Locator, ACPI/SMBIOS/OpROM/GPU VBIOS parsers, Recovery Sheet generator.
- `src/BiosStudio.Codecs` — 13 UEFI & Legacy codecs (`LZMA1` ST/MT/native, `LZMA86`, `Tiano`, `EFI 1.1`, `Zlib`, `AMD-Zlib`, `GZip`, `Brotli`, `LZH -lh5-/-lh0-`, `Phoenix LZINT/LZSS`, `LegacyLogoCodec`).
- `src/BiosStudio.Engines.Uefi` — Pure `net9.0` UEFI FFS/FV rebuilder, HII/IFR Setup, AMI/Insyde/Phoenix SCT adapters, DXE injector, UEFIPatch executor, 6-model Image Engine, Intel & AMD Microcode, Mod Recipes.
- `src/BiosStudio.Engines.Legacy` — Pure `net9.0` AMIBIOS6/8 Core 8.00, Award 4.51PG/6.00PG, Phoenix 4.0/FirstBIOS engines, Setup models, Legacy Patch Executor, and Recipes.
- `src/BiosStudio.Cli` — Universal headless CLI (`BIOSAnythingCli`).
- `src/BiosStudio.App` — Dark graphite WinForms Studio (`BIOSAnything`) + isolated `GdiImageRasterizer`.
- `tests/BiosStudio.Tests` — Zero-dependency reflection-based automated test runner.

## License

See [`LICENSE.txt`](LICENSE.txt) and [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt).
