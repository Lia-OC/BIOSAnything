using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Common;

/// <summary>
/// Classification of structured hardware/firmware tables discovered by <see cref="TableLocator"/>.
/// </summary>
public enum LocatedTableKind
{
    CpuIdTable = 0,
    PciHostBridgeDidTable = 1,
    SpiFlashJedecTable = 2,
    VoltageCeilingClamp = 3,
}

/// <summary>
/// Reference catalog entry for a common SPI NOR flash chip JEDEC / REMS ID.
/// </summary>
public sealed record SpiChipCatalogEntry(
    byte ManufacturerId,
    byte MemoryType,
    byte CapacityId,
    byte? RemsDeviceId,
    string Name,
    int SizeMbit)
{
    public string JedecHex => $"{ManufacturerId:X2} {MemoryType:X2} {CapacityId:X2}";
}

/// <summary>
/// Structured table hit reported by <see cref="TableLocator"/>.
/// </summary>
public sealed class LocatedTableEntry
{
    public LocatedTableKind Kind { get; init; }
    public string Name { get; init; } = "";
    public int Offset { get; init; }
    public int Length { get; init; }
    public string SourceModule { get; init; } = "";
    public string Details { get; init; } = "";
    public List<string> Items { get; } = new();
}

/// <summary>
/// Cross-vendor binary Table-Locator Assistant for real-world BIOS modding:
/// - Intel CPUID tables (PiSmmCpuDxeSmm: 0x406E0 / 0x506E0 / 0x806E0 / 0x906E0)
/// - Intel PCI Host Bridge DID tables (Intel 100/200-series PCIe x16 DID range: 0x3E0F..0x3EC2 / 0x590F..0x591F)
/// - SPI Flash JEDEC ID tables (Winbond/Macronix/SST/Spansion/GigaDevice + common JEDEC catalog)
/// - IFR Numeric Voltage ceiling clamps (1300mV 0x0514, 2000mV 0x07D0, 2135mV 0x0857)
/// </summary>
public static class TableLocator
{
    public static readonly IReadOnlyList<SpiChipCatalogEntry> KnownSpiChips = new SpiChipCatalogEntry[]
    {
        new(0xEF, 0x30, 0x15, 0x14, "Winbond W25X16", 16),
        new(0xEF, 0x40, 0x15, 0x14, "Winbond W25Q16", 16),
        new(0xEF, 0x40, 0x16, 0x15, "Winbond W25Q32BV/FV/JV", 32),
        new(0xEF, 0x40, 0x17, 0x16, "Winbond W25Q64FV/JV", 64),
        new(0xEF, 0x40, 0x18, 0x17, "Winbond W25Q128FV/JV", 128),
        new(0xEF, 0x40, 0x19, 0x18, "Winbond W25Q256FV/JV", 256),
        new(0xEF, 0x60, 0x18, 0x17, "Winbond W25Q128FW (1.8V)", 128),
        new(0xEF, 0x70, 0x18, 0x17, "Winbond W25Q128JV-IM", 128),
        new(0xC2, 0x20, 0x15, 0x14, "Macronix MX25L1605A/1606E", 16),
        new(0xC2, 0x20, 0x16, 0x15, "Macronix MX25L3205D/3206E", 32),
        new(0xC2, 0x20, 0x17, 0x16, "Macronix MX25L6406E/6473F", 64),
        new(0xC2, 0x20, 0x18, 0x17, "Macronix MX25L12873F/12875F", 128),
        new(0xC2, 0x20, 0x19, 0x18, "Macronix MX25L25635F/25645G", 256),
        new(0xBF, 0x25, 0x41, 0x41, "SST SST25VF016B", 16),
        new(0xBF, 0x25, 0x4A, 0x4A, "SST SST25VF032B", 32),
        new(0x01, 0x02, 0x15, 0x14, "Spansion S25FL016A", 16),
        new(0x1F, 0x46, 0x00, null, "Atmel AT26DF161", 16),
        new(0xC8, 0x40, 0x17, 0x16, "GigaDevice GD25Q64C", 64),
        new(0xC8, 0x40, 0x18, 0x17, "GigaDevice GD25Q128E", 128),
        new(0xC8, 0x40, 0x19, 0x18, "GigaDevice GD25Q256D", 256),
    };

    private static readonly uint[] SkylakeCoffeeCpuIds =
    {
        0x000406E0u, // Skylake-U/Y
        0x000506E0u, // Skylake-S/H
        0x000806E0u, // Kaby/Amber/Whiskey Lake-U
        0x000906E0u, // Kaby/Coffee Lake-S/H
    };

    private static readonly ushort[] HostBridgeDids =
    {
        0x191F, // SKL-S 4c
        0x590F, // KBL-S 2c
        0x591F, // KBL-S 4c
        0x3E0F, // CFL-S 2c
        0x3E1F, // CFL-S 4c
        0x3E30, // CFL-S 8c
        0x3EC2, // CFL-S 6c
    };

    public static SpiChipCatalogEntry? LookupSpiChip(byte mfr, byte memType, byte capId) =>
        KnownSpiChips.FirstOrDefault(c => c.ManufacturerId == mfr && c.MemoryType == memType && c.CapacityId == capId);

    /// <summary>
    /// Scans <paramref name="data"/> for CPUID tables, PCI Host Bridge DID tables, SPI Flash JEDEC tables,
    /// and IFR Numeric voltage ceiling clamps (1300mV / 2000mV / 2135mV).
    /// </summary>
    public static List<LocatedTableEntry> ScanBuffer(ReadOnlySpan<byte> data, string sourceModule = "ROM")
    {
        var results = new List<LocatedTableEntry>();
        ScanCpuIdTables(data, sourceModule, results);
        ScanPciHostBridgeDids(data, sourceModule, results);
        ScanSpiJedecTables(data, sourceModule, results);
        ScanVoltageClamps(data, sourceModule, results);
        return results;
    }

    private static void ScanCpuIdTables(ReadOnlySpan<byte> data, string src, List<LocatedTableEntry> results)
    {
        // Look for clusters of >= 2 distinct Skylake/Kaby/Coffee family/model IDs (0x000?06E0) within 64 bytes
        var hits = new List<(int Off, uint CpuId)>();
        for (int i = 0; i + 4 <= data.Length; i += 4)
        {
            if (data[i] == 0xE0 && data[i + 1] == 0x06 && data[i + 3] == 0x00)
            {
                uint v = BinaryCursor.ReadU32LE(data, i);
                if (Array.IndexOf(SkylakeCoffeeCpuIds, v) >= 0)
                    hits.Add((i, v));
            }
        }

        int idx = 0;
        while (idx < hits.Count)
        {
            int start = idx;
            var distinct = new HashSet<uint> { hits[idx].CpuId };
            int endOff = hits[idx].Off + 4;
            while (idx + 1 < hits.Count && hits[idx + 1].Off - hits[idx].Off <= 64)
            {
                idx++;
                distinct.Add(hits[idx].CpuId);
                endOff = hits[idx].Off + 4;
            }

            if (distinct.Count >= 2)
            {
                var entry = new LocatedTableEntry
                {
                    Kind = LocatedTableKind.CpuIdTable,
                    Name = "Intel Skylake/Coffee Lake CPUID Table",
                    Offset = hits[start].Off,
                    Length = endOff - hits[start].Off,
                    SourceModule = src,
                    Details = distinct.Contains(0x000906E0u)
                        ? "Includes Coffee Lake 0x000906E0"
                        : "Missing 0x000906E0 (candidate for PiSmmCpuDxeSmm 0x406E0 -> 0x906E0 spoof!)",
                };
                for (int k = start; k <= idx; k++)
                    entry.Items.Add($"0x{hits[k].CpuId:X8} @ +0x{hits[k].Off:X}");
                results.Add(entry);
            }
            idx++;
        }
    }

    private static void ScanPciHostBridgeDids(ReadOnlySpan<byte> data, string src, List<LocatedTableEntry> results)
    {
        var hits = new List<(int Off, ushort Did)>();
        for (int i = 0; i + 2 <= data.Length; i += 2)
        {
            byte hi = data[i + 1];
            if (hi is 0x3E or 0x59 or 0x19)
            {
                ushort v = BinaryCursor.ReadU16LE(data, i);
                if (Array.IndexOf(HostBridgeDids, v) >= 0)
                    hits.Add((i, v));
            }
        }

        int idx = 0;
        while (idx < hits.Count)
        {
            int start = idx;
            var distinct = new HashSet<ushort> { hits[idx].Did };
            int endOff = hits[idx].Off + 2;
            while (idx + 1 < hits.Count && hits[idx + 1].Off - hits[idx].Off <= 48)
            {
                idx++;
                distinct.Add(hits[idx].Did);
                endOff = hits[idx].Off + 2;
            }

            if (distinct.Count >= 3)
            {
                var entry = new LocatedTableEntry
                {
                    Kind = LocatedTableKind.PciHostBridgeDidTable,
                    Name = "Intel PCI Host Bridge (0:0:0) DID Table",
                    Offset = hits[start].Off,
                    Length = endOff - hits[start].Off,
                    SourceModule = src,
                    Details = $"{distinct.Count} Skylake/Kaby/Coffee Lake host bridge DIDs clustered",
                };
                foreach (ushort d in distinct.OrderBy(x => x))
                    entry.Items.Add($"0x{d:X4}");
                results.Add(entry);
            }
            idx++;
        }
    }

    private static void ScanSpiJedecTables(ReadOnlySpan<byte> data, string src, List<LocatedTableEntry> results)
    {
        // Find clusters of >= 2 distinct known 3-byte SPI JEDEC IDs within 256 bytes
        var hits = new List<(int Off, SpiChipCatalogEntry Chip)>();
        for (int i = 0; i + 3 <= data.Length; i++)
        {
            byte m = data[i];
            if (m is not (0xEF or 0xC2 or 0xBF or 0x01 or 0x1F or 0xC8))
                continue;
            var chip = LookupSpiChip(m, data[i + 1], data[i + 2]);
            if (chip != null)
            {
                hits.Add((i, chip));
                i += 2;
            }
        }

        int idx = 0;
        while (idx < hits.Count)
        {
            int start = idx;
            var names = new HashSet<string>(StringComparer.Ordinal) { hits[idx].Chip.Name };
            int endOff = hits[idx].Off + 3;
            while (idx + 1 < hits.Count && hits[idx + 1].Off - hits[idx].Off <= 256)
            {
                idx++;
                names.Add(hits[idx].Chip.Name);
                endOff = hits[idx].Off + 3;
            }

            if (names.Count >= 2)
            {
                var entry = new LocatedTableEntry
                {
                    Kind = LocatedTableKind.SpiFlashJedecTable,
                    Name = "SPI Flash JEDEC ID Table",
                    Offset = hits[start].Off,
                    Length = endOff - hits[start].Off,
                    SourceModule = src,
                    Details = $"{names.Count} SPI flash chips recognized",
                };
                for (int k = start; k <= idx; k++)
                    entry.Items.Add($"{hits[k].Chip.JedecHex} ({hits[k].Chip.Name}) @ +0x{hits[k].Off:X}");
                results.Add(entry);
            }
            idx++;
        }
    }

        /// <summary>
    /// Voltage ceiling values recognised by <see cref="ScanVoltageClamps"/>: the classic u16 mV
    /// ceilings, the extended u16 ceilings reported per board (VCORE/LGA1700/AM5/HEDT reports), and
    /// the u32 mV ceilings used by OCMR-style numerics (e.g. 130000 = 1.300 V).
    /// </summary>
    private static bool IsKnownVoltageCeiling(long v) => v switch
    {
        1300 or 2000 or 2135 => true,
        1520 or 1700 or 1720 or 1800 or 1900 or 1920 or 2070 or 2155 or 2400 or 2500 or 2550 or 2800 or 3000 => true,
        130000 or 135000 or 143500 or 150000 or 155000 or 156000 or 160000 or 170000 or 180000 or 200000
            or 207000 or 210000 or 215000 or 225000 or 250000 or 270000 or 280000 => true,
        _ => false,
    };

private static void ScanVoltageClamps(ReadOnlySpan<byte> data, string src, List<LocatedTableEntry> results)
    {
        // Scan for UEFI IFR Numeric opcodes (0x07, len 0x14/0x94 = u16 min/max/step, or 0x1A/0x9A = u32 min/max/step)
        // carrying well-known voltage ceiling values: 1300mV (0x0514), 2000mV (0x07D0), 2135mV (0x0857).
        for (int i = 0; i + 20 <= data.Length; i++)
        {
            if (data[i] != 0x07) continue;
            byte lenByte = (byte)(data[i + 1] & 0x7F);

            if (lenByte == 0x14 && i + 20 <= data.Length) // 16-bit Numeric (min @ +14, max @ +16, step @ +18)
            {
                byte flags = data[i + 13];
                if ((flags & 0x03) == 0x01) // UINT16
                {
                    ushort min = BinaryCursor.ReadU16LE(data, i + 14);
                    ushort max = BinaryCursor.ReadU16LE(data, i + 16);
                    ushort step = BinaryCursor.ReadU16LE(data, i + 18);
                    if (min < max && step is >= 1 and <= 50 && IsKnownVoltageCeiling(max))
                    {
                        var entry = new LocatedTableEntry
                        {
                            Kind = LocatedTableKind.VoltageCeilingClamp,
                            Name = $"IFR 16-bit Voltage Clamp (Max {max} mV)",
                            Offset = i,
                            Length = 20,
                            SourceModule = src,
                            Details = $"EFI_IFR_NUMERIC(u16): Min={min} mV, Max={max} mV (0x{max:X4}), Step={step} mV",
                        };
                        entry.Items.Add($"MaxOffset=+0x{i + 16:X} (0x{max:X4})");
                        results.Add(entry);
                        i += 19;
                    }
                }
            }
            else if (lenByte == 0x1A && i + 26 <= data.Length) // 32-bit Numeric (min @ +14, max @ +18, step @ +22)
            {
                byte flags = data[i + 13];
                if ((flags & 0x03) == 0x02) // UINT32
                {
                    uint min = BinaryCursor.ReadU32LE(data, i + 14);
                    uint max = BinaryCursor.ReadU32LE(data, i + 18);
                    uint step = BinaryCursor.ReadU32LE(data, i + 22);
                    if (min < max && step is >= 1 and <= 50 && IsKnownVoltageCeiling(max))
                    {
                        var entry = new LocatedTableEntry
                        {
                            Kind = LocatedTableKind.VoltageCeilingClamp,
                            Name = $"IFR 32-bit Voltage Clamp (Max {max} mV)",
                            Offset = i,
                            Length = 26,
                            SourceModule = src,
                            Details = $"EFI_IFR_NUMERIC(u32): Min={min} mV, Max={max} mV (0x{max:X8}), Step={step} mV",
                        };
                        entry.Items.Add($"MaxOffset=+0x{i + 18:X} (0x{max:X8})");
                        results.Add(entry);
                        i += 25;
                    }
                }
            }
        }
    }
}
