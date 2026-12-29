# BIOSAnything — Universal BIOS Editor Architecture

## 1. Design Principles

1. **Zero External NuGet Dependencies:** Every project builds 100% offline against the built-in **.NET 9 SDK** (`net9.0` for core/codecs/engines/CLI/tests, `net9.0-windows` for WinForms UI).
2. **Preserve Hardware-Verified v1 Fidelity:** Existing v1 byte-exact codecs (`Lzma7zEnc`, `Tiano`/`TianoPack`), gap-mode `RomWriter`, `FfWalker`, reference-model HII/IFR parser, `SuppWhy`, 6-model `ImageSwapCore`, and `UcodeSwap` are ported into modular projects without breaking their byte invariants.
3. **Pure-Managed Engine Isolation:** All core models, codecs, UEFI engines, and Legacy engines target `net9.0` with **zero `System.Drawing` / WinForms references**. Pixel rasterization is abstracted behind `IImageRasterizer` (implemented via GDI+ strictly in `BiosStudio.App`).
4. **Universal Layered Pipeline:**
   ```text
   Input File -> Container Unwrapper (Capsule/PFS/IFLASH/WPH)
              -> Flash Layout Map (Intel IFD / AMD EFS+PSP+BHD / Legacy BootBlock+Holes)
              -> Security & Anti-Brick Audit (BootGuard FIT/KM/BPM/IBB, BIOS Guard PFAT, AMD PSB, RSA/PKCS#7)
              -> Firmware Engine Dispatch (UEFI Aptio/Insyde/Phoenix SCT/EDK2 | Legacy AMI6/8, Award, Phoenix 4.0)
              -> Unified Views (Firmware Tree, Setup Browser, Microcode, Images/Logos, ACPI/SMBIOS/OpROM, Mod Recipes)
              -> Transactional Rebuild & Pre-Flash Verification (Checksums + Diff Window + Protected-Range Gate)
   ```

---

## 2. Solution Layout & Dependency DAG

```text
BIOSAnything.sln
├── src/
│   ├── BiosStudio.Core           (net9.0)          -> [no dependencies]
│   ├── BiosStudio.Codecs         (net9.0)          -> Core (+ copies native/lzma7zenc/lzma7zenc.dll)
│   ├── BiosStudio.Engines.Uefi   (net9.0)          -> Core, Codecs
│   ├── BiosStudio.Engines.Legacy (net9.0)          -> Core, Codecs
│   ├── BiosStudio.Cli            (net9.0, Exe)     -> Core, Codecs, Engines.Uefi, Engines.Legacy
│   └── BiosStudio.App            (net9.0-windows)  -> Core, Codecs, Engines.Uefi, Engines.Legacy, Cli
└── tests/
    └── BiosStudio.Tests          (net9.0, Exe)     -> Core, Codecs, Engines.Uefi, Engines.Legacy, Cli
```

> **Legacy v1 Reference Files:** The original root `.cs` files and `BiosEditor.csproj` were kept in the repo root during Wave 3 porting so workers could port directly from them without merge conflicts; they are not part of the current tree (the ported `src/BiosStudio.*` projects are the implementation of record).

---

## 3. Frozen Core Contracts (`src/BiosStudio.Core/`)

| Namespace / Folder | Files | Purpose |
|---|---|---|
| `BiosStudio.Core.Abstractions` | `CompressionContracts.cs` | `CodecId`, `CodecOptions`, `CodecResult`, `ICompressionCodec`, `CodecRegistry` |
| `BiosStudio.Core.Abstractions` | `FirmwareContracts.cs` | `FirmwareFamily`, `WrapperKind`, `FlashRegionKind`, `FirmwareNodeKind`, `FlashRegion`, `ContainerInfo`, `FirmwareNode`, `IFirmwareImage`, `IFirmwareEngine`, `FirmwareEngineRegistry` |
| `BiosStudio.Core.Abstractions` | `SetupContracts.cs` | `SetupQuestionKind`, `SetupAccessLevel`, `SetupVisibility`, `SetupVarRef` (+ `setup_var_cv`/`RU.efi` formatting), `SetupOption`, `SetupSuppression`, `SetupQuestion`, `SetupForm`, `SetupMenuEntry`, `SetupEdit`, `ISetupModel` |
| `BiosStudio.Core.Abstractions` | `SecurityContracts.cs` | `SecuritySeverity`, `BootGuardProfile`, `BootGuardStatus`, `ProtectedRange`, `SecurityFinding`, `SecurityReport`, `ISecurityAnalyzer` |
| `BiosStudio.Core.Abstractions` | `MicrocodeContracts.cs` | `CpuArch`, `MicrocodeEntry`, `MicrocodeMatchDecision`, `MicrocodeAction`, `MicrocodePlan`, `IMicrocodeEngine` |
| `BiosStudio.Core.Abstractions` | `ImageContracts.cs` | `ImageFormatKind`, `ImageSlotModelKind`, `ImageSlot`, `ImageSwapResult`, `RawBitmap`, `IImageRasterizer`, `IImageSlotEngine` |
| `BiosStudio.Core.Abstractions` | `ModdingContracts.cs` | `PatchOperationKind`, `PatchOperation`, `FirmwarePatchPlan`, `BuildResult`, `VerificationCheck`, `VerificationResult`, `ModRecipeCategory`, `ModRecipePreview`, `ModRecipeResult`, `IModRecipe` |
| `BiosStudio.Core.Common.Primitives` | `BinaryCursor.cs`, `Checksums.cs`, `HexUtil.cs`, `Splicer.cs`, `BlobDoc.cs`, `ByteDiff.cs` | Bounds-checked LE/BE cursor, Sum8/Sum16LE/Sum32LE/Fletcher32/CRC16-ARC/CRC32, hex/digest helpers, coordinate-preserving `Splicer`, copy-on-write `BlobDoc`, `ByteDiff` window verifier. |

---

## 4. Parallel Swarm Ownership Map (Wave 3+)

To guarantee zero edit conflicts across concurrent workers:

| Worker / Role | Exclusive Directories Owned | Deliverables |
|---|---|---|
| **Core Platform (`core-eng`)** | `src/BiosStudio.Core/Containers/`<br>`src/BiosStudio.Core/Security/`<br>`src/BiosStudio.Core/Common/` *(excluding `Primitives/`)* | Intel IFD v1/v2, AMD EFS/`$PSP`/`$BHD`, vendor capsule unwrappers (AMI/ASUS `.CAP`, UEFI FMP, Dell PFS/`.HDR`, HP `.SIG`, Insyde `$_IFLASH`/`$BVDT$`, Lenovo `.FL1`/`.FL2`, Phoenix `.WPH`), BootGuard/FIT/BIOS Guard/AMD PSB analyzers, PCI Option ROM/GOP, ACPI (SLIC/MSDM/DSDT), SMBIOS/DMI parsers. |
| **Compression (`codec-eng`)** | `src/BiosStudio.Codecs/` | Port v1 LZMA1 (`Lzma`, `Lzma7zEnc`, `Mt`, `Native`, `OuterPy`) & Tiano/EFI 1.1 (`Tiano`, `TianoPack`); add LZMA86 (+ x86 BCJ), Zlib/AMD-Zlib (decode+encode), GZip, Brotli, pure-C# LZH `-lh5-`/`-lh0-`, Phoenix `LZINT`/`LZSS`, wire `CodecsBootstrap`. |
| **UEFI Engine (`uefi-eng`)** | `src/BiosStudio.Engines.Uefi/` | Port & generalize `FfWalker` (deduped with `FfSecDecode`), gap-mode `RomWriter` + FFS insert/replace/delete, HII/IFR/`StrRename`/`FormBrowser`/`SuppWhy` (+ Dual-Sync `StdDefaults` NVAR & `SetupData`/`AMITSE` in-ROM write-back, `GrayOutIf`/`DisableIf`, InsydeH2O & Phoenix SCT adapters), 6-model `ImageSwapCore` (via `IImageRasterizer`), Intel + AMD microcode, UEFI mod recipes (CFG/OC Lock, ReBAR, NVMe, Insyde unlock). |
| **Legacy Engine (`legacy-eng`)** | `src/BiosStudio.Engines.Legacy/` | AMIBIOS6/8 (`AMIBIOSC`, `1B` SLAB, `21` strings, Setup/DMI/OpROM/Microcode), Award 4.51PG / Phoenix-Award 6.00PG (LHA Level-0/1 container, CBROM module manager, MODBIN6 `_ITEM.BIN`/`_EN_CODE.BIN`, `AWBM`/EPA), Phoenix 4.0/FirstBIOS (27B headers, `BCP*` chain, `TEMPLAT0`/`STRINGS0`/`SETUP0`, ThinkPad `1802`/HP `104` whitelist recipes), 7 anti-brick invariants. |
| **CLI & App (`app-eng` / `cli-eng`)** | `src/BiosStudio.Cli/`<br>`src/BiosStudio.App/` | Universal CLI commands (preserving v1 flags + universal `inspect`/`extract`/`replace`/`security`/`setup`/`recipe`), GDI+ `GdiImageRasterizer`, modular dark WinForms UI decomposing `HiiEditorForm` into universal Firmware Tree + Setup Browser + Security Banner + Customization Hub + Microcode/Module/Recipe tools. |
| **Tests (`tests`)** | `tests/BiosStudio.Tests/` | Each worker adds focused `*Tests.cs` files inside `tests/BiosStudio.Tests/` using `[Fact]` and `Assert` (zero NuGet deps). |
