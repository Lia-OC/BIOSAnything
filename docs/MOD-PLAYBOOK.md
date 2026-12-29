# BIOSAnything — Desktop + laptop modding playbook (full-tier, BIOS-level & hardware-level)

> Exported 2026-12-23 from the project research notes §24 (source list at the end). Community research notes — every hardware mod and voltage change is at your own risk; verify on a bench flash / with a multimeter.

## 24. Desktop + laptop modding playbook — full-tier, BIOS-level & hardware-level (added 2026-12-23, web research)

> Compiled from: NotebookTalk P775TM1-G modded-BIOS thread, bios-mods "CLEVO BIOS Mods" thread, NBRchive EVOC P870DM3 review, Win-RAID guides (Tongfang unlock 33133, InsydeH2O unlock 40081, Coffee Lake CPU-mod 32344, AMITSE/setupdata 35706, setup-editor 91500, Gigabyte G5 MF/KF unlock 120586), community projects (Lenovo Legion T5 unlock, JINGSHA X99 memory-timings unlock, InsydeH2O advanced-settings tools, runtime setup patchers, universal USB form browser, NVIDIA vBIOS editors, GPU power-policy fixes, Clevo EC tools), oldrigrevive CPU-mod guide, ThinkWiki custom-BIOS/whitelist pages, overclock.net (AM5 VSOC UEFIPatch, X58 Xeon club), TechPowerUp/OCWorkbench/Phoronix volt-mod guides. Every recipe below is tagged with its BIOSAnything automation status; "candidate" = not yet automated.

### 24.1 What "full-tier" means (feature checklist from published hand-tuned-mod descriptions)

A full-tier mod = a model-specific, hand-tuned firmware for Clevo (and some MSI/Tongfang) laptops. Community descriptions give a concrete target feature list for a "full" mod stack:

- **Breadth:** deep customization for CPU, RAM, GPU, TPM, I/O, sound, display, MUX — not just a few unlocked menus.
- **Sub-options:** over/underclocking, voltages, power limits, amperage limits, suspend timings, enable/disable switches, DRAM timings (incl. tertiary timings and command rate that stock firmware silently ignores).
- **Firmware refreshes:** Intel ME firmware update, CPU microcode updates, iGPU VBIOS + GOP updates, RAID Option ROM updates (with TRIM), RAM/GPU settings.
- **Hardware enablement:** RAM speeds above the stock cap (e.g. >3200 MT/s DDR4 on a 9th-gen laptop), newer CPUs on older boards (e.g. i9-9900K in a Z170 laptop), GPU upgrades (GTX 1080 → RTX 2080/3080 MXM where board/heatsink allow).
- **Under-the-hood tuning:** remove peak power/voltage throttling caps; hard-coded TDP & Turbo time limits (PL1/PL2/Tau); ICCMAX/amperage limits; 1T command rate for 4 SO-DIMMs; "4 DIMM 1866 MHz+" bug fix; Intel XTU support enabled; XMP profile support; Speed Shift enabled; CSM toggle; AES/VT toggles; hibernation toggle; keyboard-backlight default colour; custom boot logo; 3D Vision licence fixes; Kepler GPU black-screen fix (HW ID 710x reporting).
- **Modded laptop VBIOS:** power-throttle disabled, over-voltage slider up to 1.2 V, thermal slider, core-OC slider limit raised, power-consumption meter enabled, 3D voltage baseline stabilised (matched across SLI cards), thermal protection ~92 °C, FurMark protection.
- **Acquisition reality:** model- and device-specific (tied to unit / service tag), via partner shops or direct donations; for many Clevo models the community equivalent is a **community-modded BIOS** (unlocked menus, ME/microcode/VBIOS updates, throttle fixes).

BIOSAnything mapping: the 39 built-in UEFI recipes (+ 4 legacy) cover much of the setup-option tier (unlock hidden, defaults, CFG/UV/OC locks, memory training, power limits, PBO, MMIO/ReBAR, NVMe, bifurcation, voltage/fan unlocks); the firmware-module tier (microcode/ME/VBIOS/GOP replacement, AMITSE linking, opcode patches) is partly engine functionality and candidate recipes (see §24.7).

### 24.2 Mod-family taxonomy — the master playbook table

| Family | Typical mods | Where the data lives | Method / recipe | BIOSAnything status |
|---|---|---|---|---|
| **A. Hidden menu/item reveal** | Unlock Advanced/Chipset/Power tabs; unhide 2000+ suppressed questions; reveal "Memory Timings & Voltage Override" | IFR suppression (`SuppressIf`), `GrayOutIf`, Access Level; AMITSE PE32 visible/blocked form-ID lists; SetupData access byte; Insyde `SetupUtility` code compares | IFR hex patch (`0A 82 46 02` → `0A 82 47 02`); AMITSE hex edit / web setup editor / AMIBCP access level; Insyde opcode patches; in-memory runtime patcher; USB form browser; `AmiSetupFormSetVar` NVRAM var | ✅ `uefi.unlock-hidden-menus` (IFR suppressions + SetupData access + Insyde tab-gates), `uefi.power-thermal-unlock`, `uefi.memory-training-unlock`; candidates: AMITSE linker, Insyde opcode library |
| **B. Default value changes** | Set a setting's Optimal/Failsafe default; change NVRAM current value | SetupData 30/32-byte records (per QuestionID); NVRAM varstores (`Setup`, `CpuSetup`, `PchSetup`, `AmdCbsSetup`…); external defaults copies | `setup_var_cv` / `RU.efi` / grub-mod-setup_var / H2OUVE `-sv vars.txt` / SCEWIN-AMISCE; AMIBCP SetupData edit | ✅ every recipe writes ROM defaults + exports runtime commands (`setup_var_cv`, `amisetupwriter`, `RU.efi`) |
| **C. Voltage unlocks & limits** | **BIOS-level VDIMM/DRAM voltage** (hidden tiers up to 1.65/2.5/2.7 V), SoC/VDDCR_SOC, VccSA/VccIO, Vcore offsets, VRIN, SPD write enable, "Memory Voltage Override" (mV), AM5 VSOC offset | IFR `OneOf` option lists + hidden forms; Setup/RC-setup driver limit constants; AGESA/PMFW caps; SPD write bit | Unhide option list (recipe); **board-specific limit patch** (compare immediate / widened table) for tiers beyond stock list; AMITSE link hidden form; UEFIPatch; see §24.3 | ✅ `uefi.dram-voltage-unlock` (**new this pass** — unhide, optional Max tier), `uefi.memory-training-unlock`, `uefi.undervolt-protection-unlock`, `uefi.mmio-4g-allocation`; candidates: voltage-limit patches per board |
| **D. Clock / ratio / OC limits** | CPU ratio limits, BCLK, XTU Interface, "Overclocking Feature", PL1/PL2/Tau, ICCMAX, sync-all-cores, AMD PBO/CO/CBS, LN2 mode | IFR options; RC-setup/OEM modules; EC/ME limits | `uefi.undervolt-protection-unlock`, `uefi.power-thermal-unlock`, `uefi.amd-pbo-co-soc-unlock`, `uefi.speed-shift-epp`, `uefi.cstate-c1e-stability`, `uefi.spread-spectrum-disable` | ✅ 6 recipes |
| **E. Memory** | XMP/DOCP/EXPO, SPD write protection off, timing menus (primary/tertiary), 1T command rate, frequency cap above stock, 128 GB limit, memory training menus | IFR options; SPD on DIMM; memory-init module constants (CPU-mod tool "RAM 128Gb support", "Default RAM frequency") | `uefi.xmp-docp-expo`, `uefi.memory-training-unlock`; CPU-mod-style module patches (candidate) | ✅ 2 recipes + parsers |
| **F. CPU compatibility** | Microcode add/update/downgrade, CPUID/SMM tables, SKU hack, sync cores, Init 8+ CPUs, ACPI tables >8 threads, PCIe x16 patch, PCIe 1440, NO_CAP fix, ME recovery fix, FD locks | Microcode FFS volumes; SMM/DXE CPU drivers; ACPI tables; ME region | community CPU-mod tool (patches/fixes); manual module edits; BIOSAnything microcode engines + `uefi.intel-smm-cpuid-spoof` | ✅ microcode engines + SMM CPUID spoof recipe; candidate: CPU-mod patch suite (GUID-matched UEFIPatch pack) |
| **G. ME / CSME / security** | HAP disable, ME cleaning, ME version swap, BIOS Lock/FPRR unlock, Secure Boot toggle, TPM/PTT, fTPM | IFD `PCHSTRP0` HAP bit; ME `$FPT`/`$MN2`; IFD FLMSTR; setup vars | me_cleaner-style; HAP bit flip; `uefi.flash-lock-prep`, `uefi.tpm-ftpm-ptt-enable`; `IntelMeParser` engine | ✅ engine + 2 recipes; CLI `me --set-hap on|off` |
| **H. Storage / PCIe** | NVMe DXE injection, NVMe Option ROM (legacy), PCIe bifurcation, ReBAR + Above 4G, VMD, RAID OROM updates | FFS modules; FV free space; Setup vars | `uefi.nvme-dxe-inject`, `uefi.rebar-enabler`, `uefi.pcie-aspm-mmio`, `uefi.mmio-4g-allocation` | ✅ 4 recipes |
| **I. GPU VBIOS / GOP** | Desktop NVIDIA/AMD VBIOS (power limits, voltage, fan), laptop NVIDIA VBIOS (TGP/current/fan tables), **PCIe 2.0 link-speed mod** (Tesla/Fermi), iGPU VBIOS/GOP updates, runtime-loaded VBIOS instead of flash | VBIOS ROM files; iGPU VBIOS/GOP modules in BIOS | `gpu-pcie2` CLI + GPU VBIOS dialog (GUI); community vBIOS editors, GPU power-policy tools, nvflash/AMDVBFlash | ✅ PCI-E 2.0 mod (CLI + GUI dialog); candidate: laptop VBIOS power/fan editor, iGPU GOP/VBIOS update |
| **J. Display / boot art** | Boot logo/splash, gallery, keyboard-light colour default | Image slots (UEFI), EPA/AWBM (legacy) | Customize tab / `logo swap` | ✅ |
| **K. Locks & whitelists** | Wi-Fi whitelist removal (ThinkPad/HP), battery whitelist, vendor-locked module checks | Setup/whitelist module code; HII data | Module binary patch / pre-modded BIOS; hardware clip dump | ⏳ candidate (vendor-specific patch sets) |
| **L. EC-level (laptops)** | Fan curves / fan max mode, battery charge threshold, power modes, keyboard backlight, MUX | Embedded controller (ports 0x62/0x66; ACPI/WMI: Clevo `CLV0001`/DCHU `_DSM`, WMI `WMBB.BB` `0x68`/`0x69`; Uniwill WMI `AcpiTest_MULong`) | Runtime tools: clevo-thermald, fan-control, MechControl-RE, ClevoControl, clevo-acpi-dkms, PyECClevo; **not a BIOS edit** | ⏳ out of BIOS scope (EC layer) — §24.6 |
| **M. SMBIOS / DMI / ACPI** | Serial/UUID/MAC transfer, model spoof, MSDM key, SLIC 2.1–2.6, DSDT patches (16 logical CPUs), hackintosh ACPI | SMBIOS structures, MSDM/SLIC tables, DSDT/SSDT | CPU-mod tool "Personal Data"; `SmbiosDmiParser`/`AcpiTableParser`; AmiBoardInfo DSDT patching | ✅ parsers/editors; candidate recipe: SLIC 2.6 insert |
| **N. Legacy (Award/AMIBIOS8)** | Microcode update (CBROM155 `/nc_cpucode`, MMTool 4.50/5.02), hidden options via AMIBCP 3.46, old VDIMM unlock mods (DFI 4 V), SLIC | CBROM modules; `$BCS`; legacy setup tables | Legacy engine (+ microcode engine) | ✅ legacy engine + SPI chip patch recipe |
| **O. Hardware** | VDIMM/VCore/VDroop pot mods, 3.3 V-rail VDIMM wire mod, pin mods (Coffee Lake), BGA1440 adapters, SPI clip programming, shunt mods, MXM upgrades | PCB | Soldering / bench work | ❌ manual — see §24.6 |

### 24.3 BIOS-level VDIMM / voltage unlock — deep dive

"VDIMM mod" exists in two very different forms: **BIOS-level** (unlock hidden voltage tiers / lift a firmware cap) and **hardware-level** (feedback-divider pot, 3.3 V rail wire, resistor swap). How to find and lift a BIOS-level cap:

**Where a voltage limit can live (in order of likelihood):**
1. **IFR option list (`OneOf`)**: the hidden tier already exists (e.g. `DRAM Voltage` options Auto, 1.20 V … 1.65 V, or old boards' hidden "up to 2.7 V / 4.0 V" entries) but the option list, the whole question, or its submenu is suppressed/unlinked. Fix = unhide the question + link the menu (AMITSE) + optionally set default; recipe `uefi.dram-voltage-unlock` (UnlockOnly / Apply + SetVoltage=Max), or manual hex.
2. **NVRAM / defaults**: the option exists but the ROM default or the "external defaults" copy locks it, or access level < User. Fix = SetupData access byte (AMITSE/SetupData) or NVRAM write (`setup_var`/H2OUVE/AMISCE).
3. **Code-side cap in the Setup/RC-setup driver**: a voltage table or clamp constant in the PE32 (e.g. `cmp eax, 0x2A` max index — widen the immediate). On modern AMI this is often in the RC setup DXE ("IntelRCSetup") or the hidden `Memory Timings & Voltage Override` form. Requires IDA/Ghidra + UEFIPatch pattern or module replacement. **Not guessed by BIOSAnything** — candidate board patch packs.
4. **Platform caps you cannot patch from Setup**: AGESA/PMFW (AM5 SoC max 1.3 V after the Ryzen 7000 SoC-voltage issue; X3D 1.3 V), Intel ME/VRM limits, DDR5 PMIC (VDD/VDDQ via I²C — needs `SPD Write Disable = FALSE` and PMIC-aware tools), laptop EC limits.
5. **Hardware** (see §24.6): SVID/VID feedback, VRM controller DAC, sense resistor.

**Documented examples:**
- **DFI LanParty NF3/NF4 (Award)**: unofficial "4.0 V VDIMM" BIOS exposed 2.5–4.0 V options in 0.1 V steps; the board derived VDIM from the 3.3 V rail, so >3.2 V required a 3.3 V-rail mod; Asus TUSL2-C had a jumper forcing 3.6/3.4 V ranges.
- **ASRock K7S8X** resistor table: Vmem 2.7 V stock; 2.8 V = Rmem 2.2 kΩ + Rtt 8.2 kΩ; 2.9 V = 1 kΩ + 6.2 kΩ; 3.0 V = 680 Ω + 5.1 kΩ (parallel to R2370 / R2449).
- **Chinese X99 boards (JINGSHA X99S-D4-PLUS etc.)**: the full **"Memory Timings & Voltage Override"** form exists in the firmware but is not linked into IntelRCSetup → relink via AMITSE form-ID lists. Same class as X79/X58 hidden voltage-table mods.
- **Lenovo Legion T5 26IRB8 (AMI Aptio V)**: `unlock_bios.py` sets NVRAM variable `AmiSetupFormSetVar = 0x01` (GUID `{E102C8AA-0F10-4A0E-90A7-A6F816089BB7}`, NV|BS|RT) which switches the BIOS from stripped consumer menus to the full setup — revealing **Memory Voltage (VDD) / VDDQ override in mV** and memory OC menus; also sets **SPD Write Disable = FALSE** (PCH-IO) because factory TRUE blocks DDR5 PMIC voltage reprogramming (XMP failing at 1.1 V).
- **ASUS AM5 (e.g. 2204)**: community UEFIPatch lines against AmiSetup (`899407D7-99FE-43D8-9A21-79EC328CAC21`) unconditionally unlock the SoC Voltage offset mode (and positive offset) so VSOC offset can push past the 1.3 V cap; procedure: set 1300 mV under AMD Overclocking → SOC Voltage, then main-page VSOC offset +0.05 V steps (see overclock.net AM5 DDR5 OC thread — copy the exact 3-line block from there; do not retype from memory). **Warning: AM5 SoC >1.3 V is outside AMD's firmware guardrails and has caused SoC/CPU degradation — bench/LN2 only.**
- **AM5 SoC cap history**: AGESA combo changed SoC max from 1.4 V → 1.3 V (X3D 1.3 V); AOD menu limited to 1.3 V unless LN2 mode; bios mods that unlock the offset are the only way past it (plus eCLK).
- **Hidden "Memory Voltage Override"** (AMI Aptio V laptop/desktop): numeric mV overrides (0 = no override) for VDD/VDDQ — needs DDR5 PMIC write support and hidden-menu unlock (web setup editor / AMITSE) on OEM boards.
- **X58 Xeon / DDR3**: VTT ("QPI/DRAM voltage") must stay within ~0.5 V of VDIMM (e.g. 1.65 V VDIMM / 1.35 V VTT = 0.3 V differential ideal); uncore = 2× memory ratio (+1 allowed); some Xeon steppings need microcode ≥ 0x1D (1E pre-Spectre / 1F post) to honour uncore multipliers; Xeon turbo multipliers blocked when MSR_PLATFORM_INFO[28] = 0.
- **AM4/AM5 DDR4/DDR5**: DDR5 VDD/VDDQ daily 1.35–1.40 V, 1.40–1.45 V enthusiast, >1.5 V bench only; DDR4 VDDR 1.35–1.5 V; VCCSA/VCCIO ≤ ~1.35/1.25 V (varies by IMC).

**Procedure to lift a BIOS-level VDIMM cap (manual recipe):**
1. Dump BIOS region (`FPT -bios -d`), extract Setup PE32, AMITSE PE32 and AMITSESetupData (a community extractor; keep As-Is/Body types straight — `.sct` = as-is, `.efi`/body = extract body).
2. an IFR extractor → find `DRAM Voltage` / `Memory Voltage` / `VDIMM` question: QuestionID, VarStore offset, option list (max value), suppression state (`SuppressIf`, `GrayOutIf`).
3. If suppressed/blocked: IFR hex (`0A 82 46 02` → `0A 82 47 02` flips one "Suppress If True" to False), or recompute suppression; make Access Level=User in SetupData; add the form to the visible list in AMITSE (or swap a visible form ID with the hidden one).
4. If all options are present but capped by the list: search the table in the Setup/RC module (values often stored as mV or 10 mV units) and extend it / raise the clamp. Board-specific; test on a bench flash.
5. If the cap is above BIOS (AGESA/PMFW/PMIC/hardware) → cannot be fixed in firmware; go to hardware §24.6.
6. Verify with a multimeter / HWiNFO (VDDQ/VDD rails) and run DDR stress (TM5/HCI/OCCT) — never ship an untested voltage default.

### 24.4 Laptop playbook (by vendor / firmware family)

**24.4.1 InsydeH2O (Acer, Lenovo IdeaPad/Legion, HP, Clevo/Tongfang/Uniwill, MSI, ASUS TUF/ROG some, Fujitsu, Samsung…)**
- **Runtime (no flash, reversible):**
  - **In-memory runtime setup patcher**: boot its `BOOTX64.efi` + runtime patch config from a FAT32 USB; patches the loaded Setup module in memory (pattern replace ops) and boots the BIOS UI unlocked. Community config collections cover Acer 2020+ Intel, Lenovo Legion pre-2026 Intel+AMD, Clevo NH/NP/PD/V, etc. Disable Secure Boot first. An older lightweight runtime-patcher build avoids newer-build hangs on some 12th-gen Insyde HII DBs (Gigabyte G5 MF/KF = Clevo NP50RNx guide); configs list `Op` lines with hex patterns.
  - **Universal USB form browser**: replacement FormBrowser → opens **AMD CBS / AMD PBS / AMD Overclocking** HII directly (AMD laptops/handhelds/prebuilts, Steam Deck; not 6000-series Rembrandt OneXPlayer). On AMD Tongfang/Maingear Vector: in RU.efi set `NvLockMailbox`=00 and Runtime variable protection=00.
  - **RU.efi / setup_var (grub-mod-setup_var)**: write individual Setup variable bytes (`Alt+=` in RU; `setup_var`, `setup_var2`, `setup_var_3`; H2OUVE `GET VARS.bat` + `-sv vars.txt` for Insyde).
- **Persistent (flash) routes:**
  - **Module edits (community extractors)**: replace Setup PE32 (visibility/suppression), AMITSE PE32 (visible/blocked form lists — Tongfang/Insyde guide 33133), SetupData access bytes; or Insyde `SetupUtility` code: **Acer A515-56** guide — modify `A01ODMDxe` byte `0x16EA: 74 → EB`; **Insyde advanced menu patch** (Lenovo ideapad 520-15IKB) — UEFIPatch-format instruction patch that always shows the hidden menu; **Clevo NHxxDPx "show all"** — replace an "always false" compare in SetupUtility with true.
  - **Flashing Insyde**: dump with `FPTW64.exe -bios -d biosreg.bin` using FPT matching the ME generation (Error 621 = wrong FPT version), reflash `FPTW64.exe -bios -f mod.bin`; or Insyde Flashit (Clevo/Tongfang OEM packages).
  - **BIOS Lock / FPRR**: read offsets from IFR (`BIOS Lock`, `Flash Protection Range Registers`), write 00 via H2OUVE `vars.txt` (PchSetup GUID `4570B7F1-ADE8-4943-8DC3-406472842384`; example offsets 0x1C and 0x683 in the Acer guide) before FPT region flashing.
  - **Lenovo Insyde NVRAM unlocker** — Windows tool flipping Lenovo Insyde "advanced" NVRAM flags (model-specific).
- **Hidden hotkeys** (try before modding): `Fn+Tab` ×3 (Acer), `Right Ctrl + Right Alt + F2`, `Ctrl+Alt+Shift+F1`, `Shift+Ctrl+Alt+F7` (Phoenix/LG), Insyde secret sequences `F4 4 R F V` / `F5 5 T G B` / `F6 6 Y H N`, `A+F10`, `Ctrl+F2`.

**24.4.2 AMI Aptio V laptops (MSI, Gigabyte, some Asus/Lenovo Legion AMD, Tongfang-with-AMI, Chinese…)**
- Same Aptio playbook as desktop: `AMITSE` form-ID lists, `AMITSE/SetupData` access + Fail-Safe/Optimal bytes, `Setup` PE32 suppression strings, `AmiBoardInfo` DSDT.
- Tools: community firmware extractors (older engine + IFR extractor), a **web setup editor** (Setup IFR + Setup PE32 + AMITSE + SetupData) or AMIBCP 5.x. `AmiSetupFormSetVar` NVRAM var (GUID E102C8AA-…) unlocks consumer-stripped menus.
- `AMITSE` editing: find the main form-set ID, identify "visible" and "blocked" ID blocks, swap a hidden form for a visible one in the list, zero-fill leftovers exactly (never change file length).
- Flash: FPT `-bios -f` (after BIOS Lock off) or vendor updater; recovery via vendor file + Flashback/USB.

**24.4.3 Clevo / Tongfang / Uniwill (gaming laptops — the hand-tuned-mod ecosystem)**
- Unlock: Insyde SetupUtility / AMITSE / SetupData per Win-RAID 33133; community-modded BIOS equivalents exist.
- **EC layer** (fan curves, fan modes, battery charge limit, keyboard backlight, MUX): Clevo EC via ports `0x66`/`0x62`, WMI `WMBB.BB` (duty `0x68` set, `0x69` auto, `0x6e` read) or ACPI `CLV0001` / DCHU `_DSM`; Uniwill/Tongfang WMI `AcpiTest_MULong` (duty 0–200). OSS community tools exist for Clevo EC monitoring, fan control and battery control (clevo-thermald, fan-control, MechControl-RE, ClevoControl, clevo-acpi-dkms, PyECClevo, clevo-control-center-linux, CustomClevoController). Safety: keep a watchdog / revert to EC auto (`0x69`); on Windows EC port I/O needs WinRing0/InpOutx64 or WMI.
- Full-tier feature list: §24.1; Clevo-specific "Clevo auto shutdown fix" (Z370, Coffee Lake CPU mod) for ME-disabled boot.

**24.4.4 Lenovo ThinkPad (legacy Phoenix / AMIBIOS)**
- Wi-Fi whitelist: patch the `1802`/`1804` check / whitelist module; dump with CH341A + SOIC8 clip (or FPT if unlocked); ThinkWiki "Custom BIOS" lists pre-modded BIOSes (T420/T520/W520/X220/T440 …); community-modded legacy BIOSes for X300/T60… (SATA II + IDA + SLIC 2.1 + whitelist); T440/T440s trick: older official BIOS installer (WinFlash64 `/sd /file …FL1`) contains no whitelist; T60: `ph161700.exe` DOS flasher.
- Old ThinkPads also had the **Advanced menu hidden** — older modded BIOS adds it.
- Newer ThinkPad/LOQ: runtime patch configs (Lenovo Legion/LOQ pre-2026 cfg) and `AmiSetupFormSetVar` on recent AMI Legion desktops.

**24.4.5 Others quick notes**
- **HP**: runtime patch configs for HP Envy/Omen (community tools; methods documented on Win-RAID).
- **Dell**: `PFS/HDR` package unpack, service-mode/boot-block reset; whitelist on old Inspiron/Vostro.
- **Gigabyte laptops (G5/G7 = Clevo)**: runtime patcher + Clevo NP50 suppress offsets; VT-d disable trick for undervolting unlock.
- **MSI**: AMI Aptio; advanced menu unlock via AMITSE/web setup editor; CPU-mod tool "MSI abnormal ME warning" fix; EC fan via vendor tools.
- **Acer**: Nitro/Aspire — `Fn+Tab` hidden combos; A515-56 guide (FPT + H2OUVE + A01ODMDxe 0x16EA→0xEB); runtime patch configs.
- **ASUS ROG/TUF laptops**: mostly Insyde; runtime patch configs / opcode patches; Armoury Crate EC.

### 24.5 Desktop playbook

- **LGA1151 100/200 + Coffee Lake (community CPU-mod tool):** dump BIOS + MAC → replace ME with 11.8.77.3664 corporate (cut) or 11.7.0.3307 for ASUS downgradability + set HAP **Disabled** → update iGPU VBIOS (1062) / GOP (9.0.1107) → add microcodes for the target CPU (906EA/906EB/906EC/906ED per revision; keep 506E3/906E9 for rollback) → apply patches (PCIe x16, SKU hack, sync cores, init 8+ CPUs, ACPI tables) → fixes (16t support, PCIe 1440 for BGA1440 6c/12t, NO_CAP on ASUS 1xxx/2xxx, ME recovery, FD locks) → EXTRA (MSI ME warning, Clevo shutdown, RAM 128 GB, SPD write protection, HEX→DEC CPU count) → NVRAM (BIOS Lock, HT, default RAM freq) → Personal Data (MAC) → flash with old CPU, boot, then pinmod (U0/P0/R0 need pinmod; B0 none) and install new CPU. ME ≤ 11.7.1xxx required for some; ME disabled ⇒ PTT/fTPM unavailable, boot slightly slower. Chipsets: 100/200 (H110/B150/Q150/H170/Q170/Z170/C232/C236, B250…Z270) work; 300: H310C/B365/Z370 work, H310/B360/H370/Q370/Z390 do **not**; Z170/Z270 only OC-capable chipsets.
- **LGA1151 300-series:** reverse (Skylake/Kaby on 300) rarely needed; Z370/B365/H310C work.
- **LGA1700 (Z690/Z790/B660) + AM5 (B650/X670/X870/B850):** unlock hidden memory-OC and voltage menus; Undervolt Protection / CFG Lock / OC Lock (recipes exist); ReBAR/Above 4G; AM5 SoC offset unlock patch (§24.3); "Memory Voltage Override" mV fields need PMIC/SPD-write; PBO/CO/CBS recipes; LN2 mode voltage ranges.
- **X58 / X79 / X99 / X299 (HEDT, incl. Chinese boards):** Xeon turbo unlock (microcode + MSR_PLATFORM_INFO[28], uncore 2× mem +1, VTT/VDIMM rule); hidden "Memory Timings & Voltage Override" form relink (X99); X58 VDIMM/VTT option tiers; X79/X99 Turbo Boost unlock for v3 Xeons via BIOS; VDIMM 2.7 V-style option-table unlocks on classic AMI/Award boards (DFI 4 V, Asrock).
- **OEM desktops (Lenovo Legion T5 26IRB8, Dell, HP, Acer prebuilts):** NVRAM `AmiSetupFormSetVar` var (AMI Aptio V) + SPD Write Disable; runtime patcher; `AMITSE` unlock. Many OEM boards have Boot Guard → flashing mod BIOS bricks; prefer runtime (in-memory patcher / USB form browser / setup_var).
- **Legacy Award / AMIBIOS8 / Phoenix (Core 2 / Nehalem / Westmere era):** Award: CBROM 155 microcode (`/nc_cpucode NCPUCODE.BIN`), CBROM module replace, `$BCS` checksum, hidden options via AMIBCP 3.46; AMIBIOS8: MMTool 3.22n1 microcode & AMIBCP 3.46; old voltage-mod friendly boards (DFI/Abit/EPoX) — hidden VDIMM tables to 3 V+.

### 24.6 Hardware-mod playbook (when the BIOS-level runs out)

**Voltage mods:**
- **VDIMM (DDR1–DDR3 era):** (a) wire the 3.3 V rail directly to DIMM slot VDD pin (Phoronix "Universal 3.3 V VDIMM mod" — solder to pin 7 / ATX orange wire; most boards, 3.6 V max rating on RAM); (b) pot/trimmer on the VRM feedback (TechPowerUp DFI/EPoX guides: 50–100 kΩ trimmer between feedback pin and ground; lower R = higher V); (c) resistor-pair tables (K7S8X: §24.3).
- **VCore / VDroop / VTT / VPLL / VDD / chipset:** pot on Vcore feedback or VID/DAC pin; VDroop mod via VID pad; OVP-disable pot (removes over-voltage protection so the pot can push higher); DFI NFII guide: 50K VCore, 50K OVP, 50K VDD, 100K VDimm / 50K VDD; VNB/VMCH mods.
- **DDR4/DDR5:** DDR4 VDDR VRM feedback mods exist but risky; DDR5 is PMIC-based (VDD/VDDQ/VPP controlled digitally by the PMIC) — **no pot mods**; use BIOS override + `SPD Write Disable=FALSE` + PMIC tools.
- **Method:** measure real voltage at output caps/MOSFETs with DMM after every change; pot at maximum resistance before first boot; OVP often trips at ~+10–15 %; add cooling to RAM/VRMs.

**Pin mods & adapters:**
- **LGA1151 Coffee Lake pinmod** (U0/P0/R0 on 100/200 boards) — kapton tape / copper bridge; tables per CPU revision (Win-RAID 32344, oldrigrevive mod guides).
- **LGA1151 "mutant" BGA1440 CPUs** (QNCT/QQLT/QQLS/QTJ1/QTJ2/QTJ0, CC150) — socket adapters; need 906EA/906EC/906ED microcode + PCIe 1440 fix for 6c/12t.
- **Xeon pin mods** (LGA1150/1151 Xeon E3/E-2100), **LGA2011/2011-v3** Xeon turbo unlock.
- **Direct-die/BGA** rework for laptop CPU/GPU upgrades (e.g. Clevo MXM GTX 1080 → RTX 2080/3080), heatsink mods.

**SPI / firmware:**
- **CH341A + SOIC8 clip** (3.3 V, 1.8 V adapter for 1.8 V flash), ASProgrammer/flashrom; always read + verify twice, keep backup; in-circuit clip can fail on powered rails (battery removed, power cord disconnected; external 3.3 V may be needed).
- **Dual-BIOS / recovery**: Gigabyte dual bios (M_BIOS/B_BIOS), Asus CrashFree, MSI M-Flash, Dell/HP recovery USB, vendor Flashback, Clevo/Phoenix "crisis" file name in PEI recovery module.
- **ME cleaning / HAP** (me_cleaner / `me --set-hap`), BIOS Lock/FPRR off via setup vars.

**Cooling/other:** repaste (liquid metal caution: Al heatsinks), VRM pads, thermal putty, fan curve via EC tools.

### 24.7 BIOSAnything recipe coverage & candidate recipes

**Built-in recipes now (39 UEFI + 4 legacy):**
`uefi.unlock-hidden-menus`, `uefi.ifr-true-flip` (0x46->0x47 operator flip), `uefi.intel-mem-training-unhide` (memory-training/SA GV unhide), `uefi.cfg-oc-lock-unlock`, `uefi.undervolt-protection-unlock`, `uefi.mmio-4g-allocation`, `uefi.mobile-gpu-4070m-fix`, `uefi.gigabyte-bdr-bypass`, `uefi.igpu-dvmt-aperture`, `uefi.sata-ahci-vmd`, `uefi.secure-boot-disable`, `uefi.ac-power-loss-on`, `uefi.fast-boot-disable`, `uefi.am5-mcr-fast-boot`, `uefi.intel-mrc-fast-boot`, `uefi.intel-mem-training-algos`, `uefi.asus-am4-soc-override`, `uefi.msi-am4-soc-override`, `uefi.gb-am4-soc-voltage`, `uefi.asrock-am4-soc-fixed`, `uefi.memory-training-unlock`, `uefi.amd-pbo-co-soc-unlock`, `uefi.power-thermal-unlock`, `uefi.flash-lock-prep`, `uefi.csm-boot-cleanup`, `uefi.rebar-enabler`, `uefi.nvme-dxe-inject`, `uefi.pcie-aspm-mmio`, `uefi.intel-smm-cpuid-spoof`, `uefi.virtualization-passthrough`, `uefi.xmp-docp-expo`, `uefi.speed-shift-epp`, `uefi.cstate-c1e-stability`, `uefi.spread-spectrum-disable`, `uefi.tpm-ftpm-ptt-enable`, `uefi.usb-legacy-boot`, `uefi.hyperthreading-cores`, **`uefi.dram-voltage-unlock`** (new), **`uefi.fan-control-unlock`** (new); legacy: `legacy.unlock-hidden-options`, `legacy.spi-chip-patch`, `legacy.signed-on`, `legacy.whitelist`.

**Candidates (from this research):**
1. `uefi.amitse-menu-link` — AMITSE PE32 visible/blocked form-ID list edit (relink hidden forms like "Memory Timings & Voltage Override"; Tongfang/Chinese X99/OEM).
2. `uefi.insyde-advanced-unlock` — opcode-pattern library (SetupUtility/GUID-specific `Setup` PE32 patches; runtime-patch-equivalent patterns as UEFIPatch rules; the A01ODMDxe `16EA→EB` class of edits).
3. `uefi.microcode-refresh` — wrap the existing microcode engines as an all-in-one "update/insert microcode" recipe (per-CPUID).
4. `uefi.igpu-vbios-gop-update` — replace iGPU VBIOS/GOP modules with known-good versions (CPU-mod-tool equivalents).
5. `uefi.spd-write-unlock` — set "SPD Write Disable" false (PCH-IO) / remove module write-protect bits (DDR5 PMIC, memory OC).
6. `uefi.laptop-memory-unlock` — reveal/unhide memory frequency + tools submenus; raise laptop memory-speed caps.
7. `uefi.bios-lock-fprr` — exists as FlashLockPrep; extend with H2OUVE var offsets export.
8. `uefi.whitelist-remove` — per-vendor Wi-Fi whitelist patch packs (ThinkPad classic modules; 1802/1804).
9. `uefi.slic-msdm` — SLIC 2.1/2.6 / MSDM insert (parsers exist).
10. `uefi.hap-disable` — set IFD HAP bit (engine exists in CLI `me --set-hap`; make a plan op).
11. `uefi.power-amperage-limits` — ICCMAX / PL1/PL2/Tau numeric sets (extends PowerThermal).
12. Laptop GPU: VBIOS power-limit edits, fan curves (third-party tools; BIOSAnything currently only parses VBIOS + PCIe 2.0 mod).

### 24.8 Sources (key URLs)

- notebooktalk.net/topic/125-official-clevo-x170km-g-thread/
- winraid.level1techs.com/t/guide-how-to-unlock-an-insydeh2o-bios/40081
- winraid.level1techs.com/t/guide-howto-unlock-a-tongfang-chassis-bios/33133
- winraid.level1techs.com/t/guide-gigabyte-g5-mf-kf-series-complete-bios-unlock/120586
- winraid.level1techs.com/t/non-gui-way-to-un-hide-bios-options/35706
- winraid.level1techs.com/t/tool-uefi-editor/91500 (AMITSE block lists)
- winraid.level1techs.com/t/guide-coffeelake-cpus-on-skylake-kabylake-mbs/32344
- oldrigrevive.com/lga-1151/coffee-mod-guide/ (CPU-mod guide feature/fix descriptions)
- oldrigrevive.com/lga-2011-3/unlock-ram-timings-x99
- thinkwiki.org/wiki/Custom_BIOS, thinkwiki.org/wiki/Problem_with_unauthorized_MiniPCI_network_card; notthebe.ee/blog/removing-the-wifi-whitelist; elitemacx86.com T440/T440s whitelist guide; bios-mods.com X131e whitelist guide; eloydegen.com/blog/posts/t60-remove-whitelist
- techpowerup.com/articles/overclocking/voltmods/125 (DFI 4V VDimm), /96 (Chaintech ZNF3 VDimm), /113 (DFI NFII Ultra-B), /140 (ECS nForce4-A939)
- phoronix.com/review/29 (Universal 3.3V VDIMM mod); ocworkbench.com K7S8X voltage mods (resistor tables)
- community.hwbot.org/topic/71325 (Asus TUSL2-C/CUSL2 VDIMM jumper mods)
- overclock.net AM5 DDR5 OC thread (VSOC UEFIPatch), igorslab AGESA SoC 1.3 V caps, skatterbencher AM5 OC guides
- superuser.com/questions/1711770 (Insyde hotkeys); InsydeH2O secret unlock combos

---
