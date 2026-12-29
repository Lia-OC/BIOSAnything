# Technical Research Specification: Intel Optane DC Persistent Memory (PMEM) on C621/HEDT, Cross-Platform HEDT Modding, and BIOS-Level Memory Training Tuning for RAM OC

**Author:** `research-uefi`  
**Date:** 2026-12-25  
**Target Codebase:** `UEFIStudio.sln` (`.NET 9`, `BiosStudio.Core`, `BiosStudio.Engines.Uefi`, `BiosStudio.Cli`, `BiosStudio.App`)  
**Evidence Grounding:** Synthesized from Intel Purley/Whitley/Eagle Stream & AMD AGESA technical specifications, BIOS modding forum methodologies (Win-RAID/Level1Techs, ServeTheHome, Overclock.net, GitHub), and byte-verified ROM findings in the project research notes (`ddr5-mods.md`, `memory-training-bios.md`, `4070m-linux-fix-README.md`).

---

## 1. Intel Optane DC Persistent Memory (PMEM / DCPMM / Apache Pass / Barlow Pass) on C621 (Purley) & HEDT

### 1.1 Hardware, Silicon & Population Prerequisites

| Platform / Chipset | Socket | Supported CPU Stepping (CPUID) | Supported PMEM Generation | Incompatible CPUs (Silicon-Blocked) |
|---|---|---|---|---|
| **Intel C621 (Purley)** | LGA3647 | **2nd Gen Xeon Scalable (Cascade Lake-SP `0x50657`)** | **100-Series (*Apache Pass*, DDR-T 2666)** | 1st Gen Skylake-SP (`0x50654`), **Xeon W-3175X** (Skylake-SP HEDT silicon/microcode lacks DDR-T IMC enablement) |
| **Intel C621A (Whitley)** | LGA4189 | **3rd Gen Xeon Scalable (Ice Lake-SP `0x606A6`)** | **200-Series (*Barlow Pass*, DDR-T 3200)** | Cooper Lake (`0x5065B` uses 4S/8S Cedar Island), Xeon W-3300 (disabled DDR-T fuse) |
| **Intel C741 / W790 (Eagle Stream)** | LGA4677 | **4th Gen Xeon Scalable (Sapphire Rapids `0x806F8`)** | **300-Series (*Crow Pass*, DDR-T2 — discontinued)** | Xeon W-2400/W-3400 (W790 workstation SKUs lack Crow Pass support) |
| **Intel X299 (Basin Falls)** | LGA2066 | Skylake-X / Cascade Lake-X (`0x50654`/`0x50657` HEDT) | **None** (4-channel IMC lacks DDR-T protocol & ADR pins) | All Core-X SKUs |

#### Mandatory DDR4 + PMEM Population & Ratio Rules (C621 Purley)
1. **Symmetric Population per Socket:** Valid 6-channel configurations per socket are **2-2-2** (6× DDR4 + 6× PMEM), **2-2-1** (4× DDR4 + 2× PMEM or 6× DDR4 + 4× PMEM), **2-1-1** (6× DDR4 + 2× PMEM), and **1-1-1** (6× DDR4 + 1× PMEM for App Direct only). Every populated iMC must contain at least one DDR4 RDIMM/LRDIMM (PMEM cannot boot standalone without DDR4).
2. **Slot Placement:** On 2-DPC boards (12 slots/socket, e.g., Gigabyte C621 AORUS XTREME / ASUS Dominus Extreme), DDR4 MUST occupy the **farther (blue/primary, Slot 0)** slot of each channel and Optane PMEM occupies **Slot 1** (or vice versa per board silkscreen — never mix slot order across channels).
3. **2LM (Memory Mode) Capacity Ratio:** Standard Intel Purley MRC enforces a **1:4 to 1:16** DDR4-to-PMEM capacity ratio (e.g., 64 GB DDR4 caching 512 GB PMEM = 1:8). Ratios outside 1:4..1:16 log MRC warnings or degrade cache hit rate / refuse 2LM goal creation.
4. **Operational Modes:**
   - **1LM (App Direct / Persistent):** DDR4 = volatile RAM; PMEM = byte-addressable persistent memory (`fsdax`/`devdax`/block namespaces via `ndctl`). Total addressable memory = `DDR4 + PMEM`.
   - **2LM (Memory Mode):** DDR4 acts as a hardware-managed direct-mapped L4 cache for PMEM; OS sees **only** PMEM capacity as volatile RAM.
   - **Mixed Mode:** Splits PMEM capacity by percentage between 2LM (Memory Mode) and App Direct.
5. **ADR / eADR (Asynchronous DRAM Refresh):**
   - **ADR** (Purley C621): Hardware signal (`ADR_COMPLETE` / `PCH_ADR_TRIGGER`) flushes memory-controller write-pending queues (WPQ) into PMEM non-volatile media on power loss. Required for App Direct persistence guarantees.
   - **eADR** (Whitley C621A+): Extends flush domain to CPU L1/L2/L3 caches (requires platform PSU/battery hold-up >= 100 ms).

---

### 1.2 Purley / C621 BIOS Setup VarStores, Hidden IFR Options & ACPI/DXE Stack

#### Core Purley / Whitley NVRAM VarStores
| VarStore Name | Canonical GUID (EFI Wire) | Role |
|---|---|---|
| `SocketMemoryConfig` | `98CF19ED-4109-4681-B79D-9196757C7824` | Memory topology, 1LM/2LM/App Direct, ADR, NVDIMM/Crystal Ridge, interleaving, MRC training, RMT, AdvMemTest, Patrol Scrub, timings |
| `SocketCommonRcConfig` | `4402CA38-808F-4279-CEC0-059C9C9C1F3E` | MMIOH Base, MMIOH Granularity Size, MMCFG Base/Size, Isoc/NUMA/SNC topology |
| `SocketIioConfig` | `DD84017E-7F52-48F9-B16E-50ED9E0DBE27` | IOU0–IOU3 PCIe bifurcation, IIO ASPM, VT-d, VMD, NTB |
| `SocketProcessorCoreConfig` | `07013588-C789-4E12-A7C3-88FAFAE79F7C` | HT/SMT, VMX/TXT, Core Disable Mask, TSEG, L2/DCU prefetchers |
| `SocketPowerManagementConfig` | `A1047342-BDBA-4DAE-A67A-40979B65C7F8` | EIST, Turbo, Config TDP, Package C-States, AVX-512 P1 ratio / AVX offsets |
| `IntelRCSetup` / `Setup` | `EC87D643-EBA4-4BB5-A1E5-3F3E36B20DA9` | Top-level AMI Setup container referencing Socket/PCH/IIO forms |
| `FnvSetup` / `DcpmmSetup` / `CrystalRidge` | Vendor-specific (e.g. `4B3082A3-80C6-4D7E-9CD0-583917265DF1`) | Crystal Ridge / Falcon Valley (FNV) PMEM management HII FormSet (`ipmctl` goal provisioning, security passphrase, factory reset) |

#### Exact Hidden Purley/C621 Setup Options for Optane PMEM Enablement
| Setup Option Name (IFR Prompt Patterns) | VarStore | Recommended Value (App Direct / `ipmctl`) | Recommended Value (2LM Memory Mode) | Purpose |
|---|---|---|---|---|
| `Volatile Memory Mode` | `SocketMemoryConfig` | `1LM` (0) | `2LM` (1) or `Auto` (2) | Selects 1LM (App Direct) vs 2LM (Memory Mode) |
| `Persistent Memory` / `App Direct` / `App Direct Mode` | `SocketMemoryConfig` | `Enabled` / `App Direct` | `Disabled` (or `Mixed`) | Enables PMEM App Direct region mapping |
| `ADR` / `Enable ADR` / `ADR Data Save Mode` / `Legacy ADR Mode` | `SocketMemoryConfig` | `Enabled` / `Batterybacked or NVDIMM` | `Enabled` | Enables WPQ flush on power fail (required for App Direct) |
| `NVDIMM` / `Crystal Ridge` / `DDRT` / `AEP` / `DCPMM` Support | `SocketMemoryConfig` | `Enabled` | `Enabled` | Enables DDR-T training & Crystal Ridge DXE initialization |
| `Security Freeze Lock` / `Disable Freeze Lock` / `Freeze Lock` | `SocketMemoryConfig` / `FnvSetup` | **`Disabled`** (unlock for `ipmctl` provisioning!) | `Disabled` during setup | Prevents BIOS from locking DIMM security registers before OS `ipmctl` runs |
| `Factory Reset` / `Clear Policy` / `Erase Arm` | `SocketMemoryConfig` / `FnvSetup` | `Disabled` (normal) / `Enabled` (1-shot wipe) | `Disabled` | Resets stale PMEM PCD/goal metadata from previous server |
| `IMC Interleaving` / `Channel Interleaving` / `App Direct Granularity` | `SocketMemoryConfig` | `Auto` / `4KB` (App Direct) | `Auto` / `2-way` or `Auto` | Controls PMEM interleave sets across iMCs & channels |
| `SNC` / `Sub NUMA Clustering` / `SNC Enable` | `SocketCommonRcConfig` | `Disabled` (or `Enable SNC2`) | `Disabled` (uniform 2LM) | Splits LLC + iMC into 2 NUMA clusters; disable for simpler 2LM/multi-GPU mapping |
| `Patrol Scrub` / `Demand Scrub` / `ECC Support` | `SocketMemoryConfig` | `Enabled` (required for PMEM RAS) | `Enabled` | **Warning:** Purley MRC requires ECC enabled when PMEM is populated; disabling ECC can halt PMEM init |
| `ARS` / `Address Range Scrub` / `CR QoS` / `Publish ARS` | `SocketMemoryConfig` | `Enabled` (or `Disabled` for faster boot) | `Disabled` (faster boot) | Background media error scrub for PMEM |
| `Above 4G Decoding` + `MMIO High Base` + `MMIO High Granularity` | `SocketCommonRcConfig` / `Setup` | `Enabled`, `56T`/`40T`, `256G`/`512G` | `Enabled`, `56T`/`40T`, `256G`/`512G` | **CRITICAL:** PMEM SPA ranges + multi-GPU BAR1 share the 46-bit (64 TiB) Skylake-E/Cascade Lake-SP physical address space! |

#### Mandatory ACPI Tables & UEFI FFS Modules for OS (`ipmctl` / `ndctl`) Discovery
- **ACPI Tables** (dynamically built at boot by Crystal Ridge DXE):
  - **`NFIT`** (*NVDIMM Firmware Interface Table*): Mandatory — exposes SPA (System Physical Address) ranges, Region Mapping, Interleave tables, SMBIOS handles, Control Regions, and Block Data Windows. Without `NFIT`, Linux `libnvdimm` / `ndctl` / `ipmctl` see **zero** PMEM devices.
  - **`PCAT`** (*Platform Capabilities Access Table*): Exposes supported interleave sizes, 1LM/2LM/App Direct capability flags, and runtime goal-update capability.
  - **`PMTT`** (*Platform Memory Topology Table*): Describes socket -> iMC -> channel -> DIMM physical hierarchy for NUMA/PMEM tools.
  - **`HMAT`** (*Heterogeneous Memory Attribute Table*): Exposes DDR4 vs PMEM bandwidth/latency tiers to Linux `tiering` / `numactl`.
- **UEFI PEI/DXE/SMM FFS Modules** (to audit in `UEFIStudio` Firmware Tree):
  - `CrystalRidgeDxe` / `CrystalRidgeSmm` / `CrystalRidgePei` / `CrystalRidgeProtocol`
  - `FnvDxe` / `FnvAccess` / `NvmDimm` / `JedecNvdimm` / `NvdimmSmm` / `Nfit` / `Pcat`
  - `Ipmctl` / `DcpmmSetup` HII driver (optional — `ipmctl` in OS/UEFI Shell can provision goals even without BIOS GUI menus as long as `CrystalRidgeDxe` + `NFIT` + `PCAT` are active!).

#### Why Workstation C621 Boards (Gigabyte C621 AORUS XTREME / ASUS Dominus Extreme / EVGA SR-3 Dark) Fail or Hide PMEM — & Modding Methodology
1. **CPU Check First (Hard Silicon Gate):** If a Skylake-SP (`0x50654`) or **Xeon W-3175X** is installed, PMEM **cannot** train regardless of BIOS mods. A **Cascade Lake-SP (`0x50657`)** Xeon Scalable CPU (e.g., Xeon Gold 62xx / Platinum 82xx) is mandatory.
2. **Hidden IFR Menus:** Workstation C621 AMI Aptio V ROMs often retain Intel's Purley Reference Code (`SocketMemoryConfig`) with PMEM/ADR/NVDIMM options **Suppressed** or `Access=Default` (hidden in Q-Flash/BIOS UI). Unlocking those IFR scopes + setting `Volatile Memory Mode`, `Persistent Memory`, `ADR`, and `Disable Freeze Lock` via `UEFIStudio` or `setup_var_cv` is Step 1.
3. **Stripped `CrystalRidgeDxe` / `CrystalRidgeSmm` / `NFIT`:** Enthusiast workstation vendors sometimes strip `CrystalRidgeDxe` / `CrystalRidgeSmm` from the DXE FV while leaving PEI DDR-T init intact (or strip both).
   - **Diagnostic Check:** `UEFIStudio` should scan the ROM's FFS tree + strings for `CrystalRidge`, `NFIT`, `PCAT`, `FNV`, `DDRT`, `NVDIMM` and report a 3-tier PMEM readiness verdict:
     - **Tier 1 (Ready — Hidden IFR Only):** `CrystalRidgeDxe` + `NFIT`/`PCAT` strings present, Cascade Lake-SP `0x50657` microcode present -> unlock `SocketMemoryConfig` IFR options + disable `Security Freeze Lock` + configure `MMIOH`.
     - **Tier 2 (Partial — DXE Stripped):** PEI DDR-T / `SocketMemoryConfig` present, but `CrystalRidgeDxe` missing -> warn user that transplanting `CrystalRidgeDxe`/`CrystalRidgeSmm` from a matching Purley C621 server donor (same Intel RC/AGESA revision, e.g. Supermicro X11SPi/X11DPi or Gigabyte MD71/MU71) into DXE FV free space is required.
     - **Tier 3 (Incompatible Hardware/ROM):** Non-Purley/Whitley chipset or missing `0x50657`/`0x606A6` microcode -> block recipe cleanly.

---

## 2. Comprehensive HEDT Platforms Modding Methodologies (Intel & AMD)

| Platform | Socket / Arch | Primary Setup VarStores | Key Hidden Mod Targets | Firmware / Flash Quirks |
|---|---|---|---|---|
| **Intel X58** | LGA1366 (Nehalem/Westmere) | Legacy AMIBIOS8 (`0x1B` SLAB) / Award 6.00PG | Xeon X56xx/W36xx microcode (`0x206C2`), BCLK straps, Uncore ratio, PCIe OpROMs, SPI flash W25Q32BV 4 MB mirror | AMIBIOS8 `$BCS` 32-bit checksum; dual 2 MB mirror on 4 MB SPI |
| **Intel X79** | LGA2011 (SNB-E / IVB-E) | `Setup` (`EC87D643`), `AMITSESetup` | NVMe `NvmExpressDxe`, `ReBarDxe`, `CFG Lock` (`0xE2` in `PowerManagement`), Turbo Boost Unlock (`V3` not applicable; E5-16xx/26xx), `Above 4G` | AMI Aptio IV; BIOS Lock / FPRR often unlocked via `FPT` or `setup_var` |
| **Intel X99** | LGA2011-3 (HSW-E / BDW-E) | `Setup`, `IntelRCSetup` | **Haswell-EP Turbo Boost Unlock (`S3TurboTool` / `FFS` microcode strip + DXE driver)**, `ReBarDxe`, `NvmExpressDxe`, `Above 4G`, `CFG Lock` (`PowerMgmtDxe`), `IOU` bifurcation | **X99-CH8 `0x00` FV Erase Polarity Trap (`State=0x07`!)**; `NBPEI` 36-bit -> 39-bit HOB patch for ReBAR |
| **Intel X299** | LGA2066 (SKL-X / CLX-X) | `Setup`, `CpuSetup`, `SaSetup`, `PchSetup` | Mesh/Uncore ratio & voltage, AVX2/AVX-512 negative offsets, VRM `ICCMAX` / `SVID`, `IOU` PCIe bifurcation, `CFG Lock` (`PpmInitialize`), `Above 4G`, `MMIOH` | AMI Aptio V; some boards enforce BootGuard Profile 3/5 or Capsule RSA |
| **Intel C621 (Purley)** | LGA3647 (SKL-SP / CLX-SP) | `SocketMemoryConfig`, `SocketCommonRcConfig`, `SocketIioConfig`, `SocketProcessorCoreConfig`, `SocketPowerManagementConfig`, `IntelRCSetup` | **MMIOH Base (`56T`/`40T`) + Granularity (`256G`/`512G`)**, **Global IIO/Per-Port ASPM & ClockPM** (4070M fix), **Optane PMEM / Crystal Ridge**, **AVX-512 P1 ratio / Power Limit unlock**, **SNC / NUMA**, **IOU0–3 Bifurcation**, **RMT / AdvMemTest / Patrol Scrub** | Multi-module HII (`SocketIioConfig` may live in sibling FFS); **Gigabyte `$BDR` (`56E14F88` `+0x63: 01->02`)** flash bypass |
| **Intel C621A (Whitley)** | LGA4189 (ICX-SP) | Same 5 `Socket*Config` VarStores + `PchSetup` | AVX-512 P1 throttle fix (`SocketPowerManagementConfig` via `setup_var` / `dmpstore`), Optane 200-series (*Barlow Pass*) + `eADR`, PCIe Gen4 `IOU` bifurcation, `SNC2`/`SNC4`, `MMIOH` | Often AMI Aptio V with stricter BIOS Guard / Capsule signing; `setup_var` / `RU.efi` preferred for zero-flash |
| **Intel W790 (Eagle Stream)** | LGA4677 (SPR-WS / EMR-WS) | `Socket*Config` + `CpuSetup` / `SaSetup` | DDR5 RDIMM OC (4/8-channel), `Above 4G` / `MMIOH`, `SNC`, AVX-512/AMX power limits, `PCIe Gen5` bifurcation & ASPM | **Strict Intel Boot Guard + BIOS Guard** — prefer zero-flash `setup_var_cv` / `RU.efi` over SPI flash |
| **AMD X399 / TRX40 / WRX80** | sTR4 / sTRX4 / sWRX8 (Zen 1–3 TR) | `AmdCbsSetup`, `AmdPbsSetup`, `AodSetup`, `Setup` | `PBO Advanced`, `Curve Optimizer`, `PPT`/`TDC`/`EDC`, `NPS1`/`NPS2`/`NPS4` NUMA nodes per socket, `PCIe Bifurcation` (`x4x4x4x4`), `Above 4G`, `SR-IOV`, `TSME` disable, `APCB` memory tuning | **WRX80 Lenovo/OEM often enables AMD PSB** (hardware-fused!); a universal USB form-browser works where SPI is locked |
| **AMD TRX50 / WRX90** | sTR5 (Zen 4/5 TR 7000/9000) | `AmdCbsSetup`, `AmdPbsSetup`, `AodDXE` (`442BA91E`), `OCMR_SETTINGS` | DDR5 RDIMM 4/8-channel OC, `DDR5 Nitro Mode`, `Memory Context Restore`, `Power Down`, `NPS`, `PBO`/`CO`/`Curve Shaper`, `VSOC` & `VDDIO` limits, `PCIe Gen5` bifurcation | 64 MB SPI with AM5/SP5-class `$PSP`/`$PL2`/`$BL2` + `$PS1` signed microcodes + dual `APCB` (`0x60`/`0x68`) |

---

## 3. Tweaking Memory Training Algorithms Through BIOS Editing for Better RAM OC

### 3.1 Intel MRC (`SaSetup` / `OCMR_SETTINGS` / `SocketMemoryConfig`)

On Intel desktop (LGA1151–LGA1851) and HEDT (X299/C621), MRC executes in PEI (`SiInitPreMemFsp` FSP-M on LGA1700/1851; `MemInit`/`MrcPeim` on Purley/X299). **No stable binary patch of the training algorithm itself exists in public modding**, but BIOS Setup exposes **57–74 individual per-stage MRC algorithm switches** plus fast-boot, retry, RTL/IOL, ODT, refresh, and FSP voltage-clamp controls:

#### A. Per-Stage Intel MRC Training Algorithm Switches (`Memory Training Algorithms` Form)
- **Command / Control / Early Init:** `Early Command Training` (`ECT`), `SenseAmp Offset Training` (`SOT`), `Early ReadMPR Timing Centering 2D`, `Read MPR Training` (`RDMPRT`), `Receive Enable Training` (`RCVET`), `Jedec Write Leveling` (`JWRL`), `Late Command Training` (`LCT`), `Command Voltage Centering` (`CMDVC`), `CA ODT Optimization` (Z890).
- **1D & 2D Read/Write Eye Centering:** `Early Write Time Centering 2D` (`EWRTC2D`), `Early Read Time Centering 2D` (`ERDTC2D`), `Write Timing Centering 1D` (`WRTC1D`), `Write Voltage Centering 1D` (`WRVRT1D`), `Read Timing Centering 1D` (`RDTC1D`), `Read Voltage Centering 1D` (`RDVRT1D`), `Unmatched Write Time Centering 1D` (Z890), `Write Timing Centering 2D` (`WRTC2D`), `Read Timing Centering 2D` (`RDTC2D`), `Write Voltage Centering 2D` (`WRVRT2D`), `Read Voltage Centering 2D` (`RDVRT2D`), `RxVref Per-Bit Training` (Z890).
- **Signal Integrity, ODT, Equalization, DFE & CTLE:** `Dimm ODT Training*` (`DIMMODTT`), `DIMM RON Training*` (`DIMMRONT`), `DIMM CA ODT Training`, `Write Drive Strength/Equalization 2D*` (`WRDSEQT`), `Write Slew Rate Training*` (`WRSRT`), `Read ODT Training*`, `Read DQS ODT Training*`, `Read DQ ODT Training`, `Read Equalization Training`, `Read Amplifier Training*`, `Read CTLE Training` (Z890), `DIMM DFE Training`, `EARLY DIMM DFE Training`, `Duty Cycle Correction Training` (`DCC`), `DRAM DCA Training`, `DQS OFFSET ADJUST Training`, `TxDqTCO`/`TxDqsTCO`/`ClkTCO Comp Training`, `View Pin Calibration`, `Post Package Repair`.
- **Latency & Turnaround Training:** `Round Trip Latency` (`RTL`), `Turn Around Timing Training` (`TAT`), `Max RTT_WR`.

#### B. OC-Critical MRC Control & Diagnostic Knobs
1. **Disable Fast Boot for Manual OC Training:** `MRC Fast Boot` / `Fast Boot` (`SaSetup`) / `Memory Fast Boot` (`Setup`, MSI 5-value: `Auto/Disabled/Enabled/No Training/Slow Training`) -> **Disabled / Slow Training** when dialing in high-frequency RAM so MRC executes full 2D shmoo training instead of replaying stale cached training!
2. **Stability & Failsafe Knobs:** `Retrain on Fast Fail` (`Enabled`), `Exit On Failure (MRC)`, `MRC ULT Safe Config` (`Disabled` for OC), `Safe Mode Support`, `Memory Failure Retry` / `Memory OC Retry Count` (`2`–`3` retries before CMOS fallback), `Force ColdReset`, `Realtime Memory Timing` (`Enabled` for OS timing tools like Asrock Timing Configurator / Intel XTU), `Memory Scrambler`, `DLL Weak Lock`.
3. **RTL & IOL Tuning (`SaSetup` / `OCMR_SETTINGS`):** `Round Trip Latency` (`Enabled`), `IO Latency` (`IOL`), `RTL Init Value`, `IOL Offset`, `Max IOL`, `MC-ODT` — locking symmetric RTL/IOL across channels and stepping down 1–2 cycles cuts AIDA64 latency significantly.
4. **Refresh & ECC Overhead (Desktop + Purley/HEDT):**
   - `MC Refresh Rate` (`NORMAL`/`1x`/`2x`/`4x`), `Fine Granularity Refresh` (Z890 GB), `Per Bank Refresh`, `Opportunistic Self Refresh`, `DRAM Refresh Interval` (`tREFI`), `Refresh Hp Wm / Panic Wm / Abr Release`.
   - `ECC Support` / `In-Band ECC` (`IBECC`) / Purley `Patrol Scrub` / `Demand Scrub` -> disabling `Patrol Scrub` & `IBECC` removes background controller overhead for OC benchmarking (**never** disable ECC when Optane PMEM is installed!).
   - Purley/C621 Diagnostics: **`Rank Margin Tool` (`RMT`)** (`Per Bit` / `Per Task` / `Loop Count`), **`AdvMemTest`** (boot-time rank pattern test), `BDAT Memory Test Type`, `SNC` (`Disabled` for uniform latency).
5. **Z890 CUDIMM/CKD & Verified Binary DDR5 1.435 V FSP-M Clamp:**
   - **Z890 CUDIMM/CKD:** `CKD Configuration`, `CKD PLL Mode` (`Auto/ByPass/Single PLL/Dual PLL`), `CKD ICT Input Clock Termination`, `Force CKD Bypass`, plus per-DIMM `Dimm0/1 RttWr/RttNomRd/RttNomWr/RttPark/RttParkDqs`.
   - **Verified Binary DDR5 1.435 V -> 2.070 V Clamp (`SiInitPreMemFsp`):**
     - **LGA1700 (Z690/Z790 ASUS & Gigabyte):** `D9117BD7-0807-4F38-B773-AD86A791EAFC 12 P:BA9B050000:BA16080000`
     - **LGA1851 (Z890/B860 ASUS & Gigabyte):** `5B7CC220-E183-481C-87F4-27A92D8DB88F 12 P:BA9B050000:BA16080000` (byte-verified 2 hits on Z890 HERO / B860-F / GB Z890 MASTER!).
     - **SPD Hub Write Protect (`PchSetup`):** `SPD Write Disable` (`TRUE=1 -> FALSE=0`).

---

### 3.2 AMD AGESA (AM4 / AM5 / TRX40 / WRX80 / TRX50 / WRX90) — ABL, CBS & APCB

On AMD Ryzen/Threadripper/EPYC, DDR training executes inside the **AGESA Boot Loader (ABL)** on the PSP before x86 reset release, reading **APCB** tokens from SPI flash and saving trained context to **APOB** (`MemContext`).

#### A. Binary `APCB` Structure in `$BHD` / `$BL2` (Types `0x60` Main & `0x68` Backup)
- **Dual Redundant Copies:** AMD PSP directories (`$BHD`/`$BL2`) store APCB in **Type `0x60`** (Active/Main) and **Type `0x68`** (Backup/Recovery). Any binary edit MUST update **both** copies AND recalculate their checksums (`CheckSumByte` in APCB header + `$BHD`/`$BL2` Fletcher-32), otherwise the PSP rejects the modified APCB and falls back or hangs!
- **Header & Group Layout:**
  - Header signature: `"APCB"` (`0x42435041`, v2/v3) or `"ECB2"` (extended v3.1), followed by `SizeOfHeader`, `Version`, `SizeOfApcb`, `UniqueApcbInstance`, `CheckSumByte` (8-bit sum-to-zero over entire APCB).
  - Logical Groups (`GroupId` + `SizeOfGroup`):
    - **`MEMG` (`0x3004` / Memory Group):** Onboard SPD maps, DIMM topology, `ProcODT`, `RttNom`/`RttWr`/`RttPark`, `CadBus`/`DataBus` drive strengths, `AddrCmdSetup`, `CsOdtSetup`, `CkeSetup`.
    - **`TOKN` (`0x3000` / Token Group):** Key-value UID tokens (`APCB_TOKEN_UID_*`) for `Bool`/`Byte`/`Word`/`Dword` ABL defaults (`MEM_MBIST`, `MEM_TSME`, `MEM_OVERCLOCK_FAIL_CNT`, `MEM_DATA_POISON`, `MEM_SCRAMBLE`, `MEM_CONTEXT_RESTORE`, `MEM_POWER_DOWN`).

#### B. Verified AMD AGESA Setup IFR Memory OC Knobs (`OCMR_SETTINGS` / `Setup` / `AmdCbs` / `AmdPbs`)
| Option Group | Exact IFR Names | OC Recommendation & Caveats |
|---|---|---|
| **MCR & Power Down Parity** | `Memory Context Restore`, `Memory Context Restore Valid Days` (1–255, def 30), `Power Down Enable` | **Mandatory Parity Rule:** On AM5, `MCR` and `Power Down Enable` MUST match (`Both Enabled` for fast boot, or `Both Disabled` for lowest latency & full retraining). Mismatch causes `MEMORY_MANAGEMENT` BSOD! |
| **DDR5 Nitro & Robust Training** | `DDR5 Nitro Mode`, `DDR5 Robust Training Mode`, `Nitro RX Data`, `Nitro TX Data`, `Nitro Control Line`, `Nitro Rx/Tx Burst Length` (1x–8x), `Nitro DFE Vref Offset Limits`, `Nitro TxDFE Gain Bias P0`, `Nitro RxDFE Gain Bias`, `DDR Training Runtime Reduction` | **Often IFR-Suppressed!** Unlocking `DDR5 Nitro Mode` + `DDR5 Robust Training Mode` (and disabling `DDR Training Runtime Reduction`) stabilizes DDR5 7600–8000+ MT/s. |
| **2D DFE, PMU & ODT** | `DDR PMU Training` (`Read/Write Preamble P0`, `PHY VrefDAC0/1`, `PMU DQ Vref`, `ARdPtrInitVal`), `Processor ODT Impedance`, `Dram ODT impedance RTT_NOM_WR/RD/RTT_WR/RTT_PARK/DQS_RTT_PARK`, `RX2D_DFE`, `TX2D_DFE`, `TX/RX DFE Taps` | Static ODT/drive-strength & 2D DFE training overrides. |
| **Controller & Security Overhead** | `UCLK DIV1 MODE` (`UCLK=MEMCLK`), `BankGroupSwap` (`BGS`) / `BGS Alt`, `TSME` (`Transparent Secure Memory Encryption`), `Data Scramble`, `Gear Down Mode` (AM4 critical; AM5 negligible) | Disabling `TSME` & `Data Scramble` reduces memory latency; `UCLK=MEMCLK` (`1:1`) critical up to DDR5-6400; `BGS Alt` preferred for gaming. |
| **PMIC & Voltage Controls** | `DRAM High Voltage Mode` (MSI: `PMIC Stepping Control`), `PMIC Force Continuous Current Mode` (ASUS AM5), `Enable Platform PMIC Control` (MSI AM5), `VDDIO`/`VDDQ`/`VDDP`/`VDDG`/`VSOC` | Unlocks >1.435 V PMIC headroom and finer 5 mV stepping where PMIC supports unlocked mode. |

---

## 4. Concrete Engineering Blueprint for `UEFIStudio.sln`

### 4.1 New Strictly Platform-Gated UEFI Recipes (`src/BiosStudio.Engines.Uefi/Recipes/`)

1. **`C621OptanePmemEnableRecipe` (`uefi.c621-pmem-enable`)** — `IParameterizedModRecipe`:
   - **Display Name:** `"Intel C621 / Purley Optane DC PMEM (DCPMM) Enablement"`
   - **Strict Applicability Guard:** Intel non-AMD UEFI ROM (`!AmdEfsParser.TryParse`) AND (`SocketMemoryConfig` GUID `98CF19ED-...` OR `SocketIioConfig` `DD84017E-...` OR >=1 PMEM/ADR/NVDIMM/CrystalRidge Setup question present).
   - **Built-In Diagnostics (in `Preview.Warnings` & `Summary`):**
     - Checks Cascade Lake-SP (`0x50657`) / Ice Lake-SP (`0x606A6`) microcode presence (warns clearly if only Skylake-SP `0x50654` / W-3175X is present!).
     - Scans FFS tree & decoded sections for `CrystalRidge` / `FnvDxe` / `NFIT` / `PCAT` / `PMTT` modules (reports Tier 1 Ready vs Tier 2 Stripped DXE!).
   - **Parameters:**
     - `PmemMode`: `AppDirect` (default) | `MemoryMode2LM` | `UnlockOnly`
     - `DisableFreezeLock`: `true` (default, required for `ipmctl`) | `false`
     - `EnableAdr`: `true` (default) | `false`
     - `ConfigureMmioh`: `true` (default: `Above4G=Enabled`, `MMIOH Base=56T/40T`, `Granularity=256G/512G`) | `false`
   - **Setup Regex Matchers:** `(Volatile\s*Memory\s*Mode|Persistent\s*Memory|App\s*Direct|\bADR\b|ADR\s*Data\s*Save|NVDIMM|Crystal\s*Ridge|DDRT|DCPMM|Freeze\s*Lock|Factory\s*Reset|Address\s*Range\s*Scrub|\bARS\b|IMC\s*Interleaving|Channel\s*Interleaving|Sub\s*NUMA|SNC\s*Enable)`.
   - **Runtime Commands:** Emits per-question `setup_var_cv` / `RU.efi` / `amisetupwriter` + post-boot `ipmctl show -dimm` / `ipmctl create -goal PersistentMemoryType=AppDirect` / `ndctl list` verification checklist!

2. **`IntelMrcMemoryTrainingOcRecipe` (`uefi.intel-mrc-memory-training-oc`)** — `IParameterizedModRecipe`:
   - **Display Name:** `"Intel MRC Memory Training & RAM OC Unlock (RTL/IOL/2D/CKD/ODT)"`
   - **Strict Applicability Guard:** Intel non-AMD UEFI ROM AND finds >= 1 MRC training algorithm, Fast Boot, RTL/IOL, RMT, CKD, or per-DIMM ODT question.
   - **Parameters:**
     - `Profile`: `UnlockAllTrainingMenus` (default) | `FullOcTrainingNoFastBoot` (disables `MRC Fast Boot`, enables 2D centering + `Retrain on Fast Fail` + `Realtime Memory Timing`) | `LowLatencyBench` (also disables `IBECC` / `Patrol Scrub` / `Opportunistic Self Refresh`)
     - `UnlockSpdWrite`: `false` (default) | `true` (sets `SPD Write Disable -> FALSE`)
   - **Expanded Regex Matchers:** Covers all 74 Z690/Z790/Z890 MRC stages (`Early Command Training`, `SenseAmp Offset`, `Read MPR`, `Receive Enable`, `Jedec Write Leveling`, `Time Centering`, `Voltage Centering`, `Dimm ODT`, `DIMM RON`, `Write Slew Rate`, `Read Equalization`, `Read CTLE`, `DIMM DFE`, `RxVref`, `Round Trip Latency`, `Turn Around Timing`, `MRC Fast Boot`, `Memory Fast Boot`, `Retrain on Fast Fail`, `Realtime Memory Timing`, `Rank Margin Tool`, `CKD PLL Mode`, `Force CKD Bypass`, `Dimm0 Rtt`, `MC Refresh Rate`, `Fine Granularity Refresh`, `SPD Write Disable`, `High DRAM Voltage Mode`, `DRAM High Voltage Mode`, `Special PMIC Unlock`).

3. **`HedtPurleyMemoryOcRecipe` (`uefi.hedt-purley-memory-oc`)** — `IParameterizedModRecipe`:
   - **Display Name:** `"HEDT / Purley Xeon Memory & Uncore OC Unlock (RMT/SNC/Scrub/AVX)"`
   - **Strict Applicability Guard:** Intel non-AMD UEFI ROM with `SocketMemoryConfig` / `SocketCommonRcConfig` / `SocketPowerManagementConfig` / `SocketIioConfig` OR Xeon/HEDT microcode (`0x306F2`/`0x406F1`/`0x50654`/`0x50657`/`0x606A6`).
   - **Parameters:**
     - `SncMode`: `Keep` (default) | `Disabled` | `SNC2`
     - `DisablePatrolScrub`: `false` (default — warns if PMEM is present!) | `true`
     - `UnlockRmtAndAdvMemTest`: `true` (default) | `false`
   - **Targets:** Unlocks `Rank Margin Tool`, `AdvMemTest`, `Turnaround` timings, `Patrol Scrub`, `Demand Scrub`, `SNC` / `Sub NUMA Clustering`, `Memory Interleaving`, `Mesh`/`Uncore` ratio, and `AVX-512` P1 / offset controls in `SocketPowerManagementConfig`.

4. **`AmdAgesaMemoryOcRecipe` (`uefi.amd-agesa-memory-oc`)** — `IParameterizedModRecipe`:
   - **Display Name:** `"AMD AGESA Memory Training & DDR5 Nitro / MCR / ODT OC"`
   - **Strict Applicability Guard:** Strictly AMD (`AmdEfsParser.TryParse` OR `AodDXE` `442BA91E` OR `AmdCbs`/`AmdPbs` varstores — NEVER shows on Intel!).
   - **Parameters:**
     - `McrPowerDownPreset`: `Keep` (default) | `FastBootBothEnabled` (`MCR=Enabled` + `PowerDown=Enabled` — enforces mandatory parity!) | `LowLatencyBothDisabled` (`MCR=Disabled` + `PowerDown=Disabled` + `DTRR=Disabled`)
     - `EnableNitroAndRobust`: `UnlockOnly` (default) | `EnableBoth` (unlocks & enables `DDR5 Nitro Mode` + `DDR5 Robust Training Mode`)
     - `DisableTsme`: `false` (default) | `true`
   - **Expanded Regex Matchers:** `Memory Context Restore`, `Valid Days`, `Power Down Enable`, `DDR Training Runtime Reduction`, `DDR5 Nitro Mode`, `Nitro RX|TX|Control|DFE`, `DDR5 Robust Training`, `DDR PMU Training`, `RX2D_DFE`, `TX2D_DFE`, `Processor ODT`, `RTT_NOM|RTT_WR|RTT_PARK`, `UCLK DIV1`, `BankGroupSwap`, `TSME`, `Data Scramble`, `PMIC Force Continuous Current`, `Enable Platform PMIC Control`, `DRAM High Voltage Mode`, `PMIC VDD.*Stepping`.

5. **Extend Existing `MemoryTrainingUnlockRecipe` (`uefi.memory-training-unlock`):**
   - Broaden its regex (currently misses `Nitro`, `Robust`, `DFE`, `Vref`, `ODT`, `Preamble`, `Valid Days`, `Retry`, `Runtime Reduction`, `Fast Boot`, `CKD`, `RMT`, `RTL`, `IOL`, `Turn Around` — found only 2 items on B850 vs 30+ real hidden training items!).

### 4.2 New Diagnostics & Binary Scanners (`BiosStudio.Core` & `BiosStudio.Engines.Uefi`)

1. **`AmdApcbParser` (`BiosStudio.Core/Containers/AmdApcbParser.cs`):**
   - Parses `$BHD` / `$BL2` Type `0x60` (Main) and `0x68` (Backup) `APCB` / `ECB2` headers, verifies 8-bit sum-to-zero `CheckSumByte`, enumerates `MEMG` / `TOKN` groups, and surfaces APCB Main/Backup sync status in `inspect`, `DashboardView`, and `HardwareTablesView`.
2. **`PmemFirmwareAnalyzer` (`BiosStudio.Engines.Uefi/Vendors/PmemFirmwareAnalyzer.cs`):**
   - Detects Purley/Whitley `SocketMemoryConfig` (`98CF19ED-...`), Cascade Lake-SP (`0x50657`) / Ice Lake-SP (`0x606A6`) microcodes, `CrystalRidgeDxe` / `FnvDxe` / `NFIT` / `PCAT` / `PMTT` presence, and outputs a structured readiness report (Tier 1 / Tier 2 / Tier 3).
3. **New Built-In `PatchPackLibrary` Entry (`intel-z890-ddr5-clamp-2070`):**
   - `5B7CC220-E183-481C-87F4-27A92D8DB88F 12 P:BA9B050000:BA16080000` (Z890/B860 ASUS & Gigabyte 1.435 V -> 2.070 V DDR5 FSP-M clamp unlock, complementing `D9117BD7-...` for Z690/Z790!).
4. **Update `UefiGuids.cs`:** Add `SocketMemoryConfigGuid` (`98CF19ED-4109-4681-B79D-9196757C7824`), `SocketCommonRcConfigGuid` (`4402CA38-808F-4279-CEC0-059C9C9C1F3E`), `SocketProcessorCoreConfigGuid` (`07013588-C789-4E12-A7C3-88FAFAE79F7C`), `SocketPowerManagementConfigGuid` (`A1047342-BDBA-4DAE-A67A-40979B65C7F8`), `SiInitPreMemLga1700Guid` (`D9117BD7-0807-4F38-B773-AD86A791EAFC`), and `SiInitPreMemZ890Guid` (`5B7CC220-E183-481C-87F4-27A92D8DB88F`).

---

## 5. Summary of Prioritized Implementation Order
1. **P0 (High-Impact Immediate Value):** Extend `MemoryTrainingUnlockRecipe` regex + implement `C621OptanePmemEnableRecipe` (`uefi.c621-pmem-enable`), `IntelMrcMemoryTrainingOcRecipe` (`uefi.intel-mrc-memory-training-oc`), `HedtPurleyMemoryOcRecipe` (`uefi.hedt-purley-memory-oc`), and `AmdAgesaMemoryOcRecipe` (`uefi.amd-agesa-memory-oc`).
2. **P1 (Diagnostics & Core Parsers):** Add `PmemFirmwareAnalyzer` (Tier 1/2/3 Crystal Ridge/NFIT/PCAT/CPUID check), `AmdApcbParser` (`$BHD` `0x60`/`0x68` Main+Backup checksum & group scanner), and `intel-z890-ddr5-clamp-2070` in `PatchPackLibrary`.
3. **P2 (UI Integration):** Surface PMEM Tier badge & APCB Main/Backup status on `DashboardView` / `HardwareTablesView`, and add quick-action/preset support for Memory Training OC & C621 PMEM.
