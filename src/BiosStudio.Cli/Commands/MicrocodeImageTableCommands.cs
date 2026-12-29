using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;

namespace BiosStudio.Cli.Commands;

internal static class MicrocodeImageTableCommands
{
    // ---- ucode ----

    public static int RunUcode(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 2)
            return CliRuntime.Fail(opts, "Usage: ucode <rom> <list|extract <idx> <out>|swap <donor-rom> <out>> [--force] [--json]", 1);

        var fw = CliRuntime.LoadFirmware(args[0]);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{args[0]}'.", 1);

        var targetEngine = CliRuntime.ResolveMicrocodeEngine(fw.Image);
        var entries = new List<MicrocodeEntry>();
        if (targetEngine != null)
        {
            try { entries.AddRange(targetEngine.Scan(fw.Image)); }
            catch { /* non-applicable arch */ }
        }

        string action = args[1].ToLowerInvariant();
        if (action == "list")
        {
            if (args.Length > 2)
                return CliRuntime.Fail(opts, $"Unexpected argument '{args[2]}' for 'ucode list'. Usage: ucode <rom> list [--json]", 2);
            if (opts.Json)
            {
                CliRuntime.WriteJson(entries.Select((e, i) => new
                {
                    Index = i,
                    e.Arch,
                    CpuId = $"0x{e.PrimaryCpuId:X8}",
                    Revision = $"0x{e.Revision:X8}",
                    PlatformFlags = $"0x{e.PlatformFlags:X2}",
                    e.DateDisplay,
                    e.Format,
                    e.RomOffset,
                    e.TotalSize,
                    e.LocationDescription,
                }));
                return 0;
            }

            Console.WriteLine($"CPU Microcode Entries ({entries.Count}):");
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                Console.WriteLine($"  [{i,2}] {e.Arch,-5} CPUID=0x{e.PrimaryCpuId:X8} Rev=0x{e.Revision:X8} Flags=0x{e.PlatformFlags:X2} Date={e.DateDisplay,-10} Size={e.TotalSize,7:N0} B @ 0x{e.RomOffset:X} ({e.Format}) {e.LocationDescription}");
            }
            return 0;
        }

        if (action == "extract")
        {
            if (args.Length < 4 || !int.TryParse(args[2], out int idx) || idx < 0 || idx >= entries.Count)
                return CliRuntime.Fail(opts, $"Usage: ucode <rom> extract <idx 0..{Math.Max(0, entries.Count - 1)}> <out>", 1);
            if (args.Length > 4)
                return CliRuntime.Fail(opts, $"Unexpected argument '{args[4]}' for 'ucode extract'.", 2);

            var entry = entries[idx];
            if (CliRuntime.CheckSafeOutputPath(args[0], args[3], opts) is string pathErr)
                return CliRuntime.Fail(opts, pathErr, 2);
            File.WriteAllBytes(args[3], entry.RawBytes);
            if (opts.Json)
                CliRuntime.WriteJson(new { Success = true, Index = idx, OutputPath = args[3], Bytes = entry.RawBytes.Length, entry.PrimaryCpuId, entry.Revision });
            else
                Console.WriteLine($"Extracted microcode [{idx}] CPUID=0x{entry.PrimaryCpuId:X8} Rev=0x{entry.Revision:X8} ({entry.RawBytes.Length:N0} B) -> {args[3]}");
            return 0;
        }

        if (action == "swap")
        {
            if (args.Length < 4)
                return CliRuntime.Fail(opts, "Usage: ucode <rom> swap <donor-rom> <out> [--force]", 1);
            if (args.Length > 4)
                return CliRuntime.Fail(opts, $"Unexpected argument '{args[4]}' for 'ucode swap'. Usage: ucode <rom> swap <donor-rom> <out> [--force]", 2);

            var donorFw = CliRuntime.LoadFirmware(args[2]);
            // Loading the donor overwrites CliRuntime.LastLoadedPath/LastLoadedBytes; restore the primary input so any
            // fallback (backup source / in-place check) still resolves to the TARGET ROM, never the donor.
            CliRuntime.LastLoadedPath = fw.Path;
            if (donorFw.Image == null)
                return CliRuntime.Fail(opts, $"No firmware engine recognized donor ROM '{args[2]}'.", 1);

            if (targetEngine == null)
                return CliRuntime.Fail(opts, "No microcode engine available for this firmware.", 1);

            var donorEngine = CliRuntime.ResolveMicrocodeEngine(donorFw.Image) ?? targetEngine;
            var donorEntries = donorEngine.Scan(donorFw.Image);
            var plan = targetEngine.PlanSwap(fw.Image, donorEntries, forceEraMismatch: opts.Force);

            if (!opts.Json)
            {
                Console.WriteLine($"Microcode Swap Plan: EraCompatible={plan.EraCompatible} ({plan.EraVerdict}), Swaps={plan.SwapCount}");
                foreach (var line in plan.ReportLines) Console.WriteLine($"  {line}");
                foreach (var w in plan.Warnings) Console.WriteLine($"  [WARN] {w}");
            }

            if (plan.IsNoOp)
            {
                if (opts.Json)
                    CliRuntime.WriteJson(new { Success = true, Swaps = 0, NoOp = true });
                else
                    Console.WriteLine("No microcode swaps needed (target is already up to date).");
                return 0;
            }

            // QC2-006: the microcode engines edit ROM bytes directly (they take no FirmwarePatchPlan), so declare the
            // swap slots as intended ranges: the protected-region guard blocks swaps that land in protected regions
            // (e.g. a Boot Guard hashed IBB / microcode inside the boot block) and the swap is a structural FV edit,
            // so it needs --yes. The engine itself re-verifies the rebuilt FV (FfRebuilder.VerifyBasic); an
            // intended-range post-write verify is not possible for relocating swaps (FIT/FFS header rewrites).
            var guardPlan = BuildMicrocodeSwapPlan(plan);
            if (!opts.Json && opts.VerifyOutput)
                Console.WriteLine("  [INFO] post-write intended-range verify is skipped for microcode swaps (the microcode engine rewrites FV/FIT metadata itself).");
            return GuardedApply.ApplyWith(fw, guardPlan, () => targetEngine.ApplyPlan(fw.Image, plan), args[3], opts, verifyAfterWrite: false);
        }

        return CliRuntime.Fail(opts, $"Unknown 'ucode' subcommand: {action}", 1);
    }

    /// <summary>
    /// QC2-006: descriptive plan for a microcode swap (the microcode engines apply their own byte edits). Raw-hosted
    /// microcode maps to its ROM slot; compressed-section hosts are keyed by section offset so the guard maps them
    /// to the enclosing FFS file that gets re-encoded.
    /// </summary>
    private static FirmwarePatchPlan BuildMicrocodeSwapPlan(MicrocodePlan swapPlan)
    {
        var plan = new FirmwarePatchPlan();
        foreach (var act in swapPlan.Actions)
        {
            if (act.Decision != MicrocodeMatchDecision.Swap || act.Target == null || act.Replacement == null) continue;
            var t = act.Target;
            string desc = $"Microcode swap CPUID 0x{t.PrimaryCpuId:X8} rev 0x{t.Revision:X8} -> rev 0x{act.Replacement.Revision:X8}";
            if (t.RomOffset >= 0)
            {
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.UpdateMicrocode,
                    Offset = t.RomOffset,
                    PreviousBytes = t.RawBytes,
                    NewBytes = act.Replacement.RawBytes,
                    Description = desc,
                });
                continue;
            }

            int secOff = (t.EngineTag as BiosStudio.Engines.Uefi.Microcode.IntelUcodeHit)?.SecOff ?? -1;
            if (secOff < 0) continue;
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.UpdateMicrocode,
                TargetSectionOffset = secOff,
                Offset = Math.Max(0, t.BlobOffset),
                PreviousBytes = t.RawBytes,
                NewBytes = act.Replacement.RawBytes,
                Description = desc + " (compressed host)",
            });
        }
        return plan;
    }

    // ---- images ----

    public static int RunImages(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 2)
            return CliRuntime.Fail(opts, "Usage: images <rom> <list|extract <slot> <out>|swap <slot> <img-file> <out>> [--force] [--json]", 1);

        var fw = CliRuntime.LoadFirmware(args[0]);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{args[0]}'.", 1);

        var imgEngine = CliRuntime.ResolveImageSlotEngine(fw.Image);
        var slots = new List<(IImageSlotEngine Engine, ImageSlot Slot)>();
        if (imgEngine != null)
        {
            try
            {
                foreach (var s in imgEngine.Scan(fw.Image))
                    slots.Add((imgEngine, s));
            }
            catch { /* non-applicable engine */ }
        }

        string action = args[1].ToLowerInvariant();
        if (action == "list")
        {
            if (args.Length > 2)
                return CliRuntime.Fail(opts, $"Unexpected argument '{args[2]}' for 'images list'. Usage: images <rom> list [--json]", 2);
            if (opts.Json)
            {
                CliRuntime.WriteJson(slots.Select((x, i) => new
                {
                    Index = i,
                    x.Slot.Model,
                    x.Slot.Format,
                    x.Slot.Width,
                    x.Slot.Height,
                    x.Slot.Offset,
                    x.Slot.ByteBudget,
                    x.Slot.TwinCount,
                    x.Slot.Description,
                }));
                return 0;
            }

            Console.WriteLine($"Embedded Image / Logo Slots ({slots.Count}):");
            for (int i = 0; i < slots.Count; i++)
            {
                var s = slots[i].Slot;
                Console.WriteLine($"  [{i,2}] {s.Format,-10} {s.Width,4}x{s.Height,-4} Budget={s.ByteBudget,8:N0} B @ 0x{s.Offset:X} ({s.Model}) {s.Description}");
            }
            return 0;
        }

        if (action == "extract")
        {
            if (args.Length < 4 || !int.TryParse(args[2], out int idx) || idx < 0 || idx >= slots.Count)
                return CliRuntime.Fail(opts, $"Usage: images <rom> extract <slot 0..{Math.Max(0, slots.Count - 1)}> <out>", 1);
            if (args.Length > 4)
                return CliRuntime.Fail(opts, $"Unexpected argument '{args[4]}' for 'images extract'.", 2);

            var slot = slots[idx].Slot;
            if (CliRuntime.CheckSafeOutputPath(args[0], args[3], opts) is string pathErr)
                return CliRuntime.Fail(opts, pathErr, 2);
            File.WriteAllBytes(args[3], slot.OriginalImageBytes);
            if (opts.Json)
                CliRuntime.WriteJson(new { Success = true, Index = idx, OutputPath = args[3], Bytes = slot.OriginalImageBytes.Length, slot.Format, slot.Width, slot.Height });
            else
                Console.WriteLine($"Extracted image slot [{idx}] ({slot.Format}, {slot.Width}x{slot.Height}, {slot.OriginalImageBytes.Length:N0} B) -> {args[3]}");
            return 0;
        }

        if (action == "swap")
        {
            if (args.Length < 5 || !int.TryParse(args[2], out int idx) || idx < 0 || idx >= slots.Count)
                return CliRuntime.Fail(opts, $"Usage: images <rom> swap <slot 0..{Math.Max(0, slots.Count - 1)}> <img-file> <out>", 1);
            if (args.Length > 5)
                return CliRuntime.Fail(opts, $"Unexpected argument '{args[5]}' for 'images swap'.", 2);

            var (eng, slot) = slots[idx];
            byte[] replacement = File.ReadAllBytes(args[3]);
            var swapRes = eng.PrepareSwap(slot, replacement, rasterizer: null, progress: msg => { if (!opts.Json) Console.WriteLine($"  {msg}"); });
            if (!swapRes.Success)
                return CliRuntime.Fail(opts, $"Image swap preparation failed: {swapRes.Error}", 1);

            var plan = new FirmwarePatchPlan();
            plan.Operations.AddRange(swapRes.Operations);
            plan.Notes.Add(swapRes.Summary);
            return GuardedApply.Apply(fw, plan, args[4], opts);
        }

        return CliRuntime.Fail(opts, $"Unknown 'images' subcommand: {action}", 1);
    }

    // ---- tables (ACPI / SMBIOS DMI / PCI Option ROM — raw + decompressed sections/modules!) ----

    public static int RunTables(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 2)
            return CliRuntime.Fail(opts, "Usage: tables <rom> <acpi|dmi|oprom> [--extract <idx> <out>] [--patch-oem <idx> <oemId> [oemTableId] <out>] [--edit-dmi <type> <field> <value> <out>] [--replace-oprom <idx> <file> <out>] [--json]", 1);

        var fw = CliRuntime.LoadFirmware(args[0]);
        byte[] payload = fw.Detection.Unwrap.Payload;
        string kind = args[1].ToLowerInvariant();
        string[] rest = args.Skip(2).ToArray();

        return kind switch
        {
            "acpi" => RunAcpiTables(fw, payload, rest, opts),
            "dmi" or "smbios" => RunDmiTables(fw, payload, rest, opts),
            "oprom" or "pci" => RunOpRomTables(fw, payload, rest, opts),
            _ => UnknownTableKind(kind, opts),
        };
    }

    internal static List<(string Source, byte[] Buffer, bool IsRaw)> CollectScannableBuffers(LoadedFirmware fw, byte[] rawPayload) =>
        CollectScannableBuffersDetailed(fw, rawPayload).Select(x => (x.Source, x.Buffer, x.IsRaw)).ToList();

    internal static List<(string Source, byte[] Buffer, bool IsRaw, FirmwareNode? Owner)> CollectScannableBuffersDetailed(LoadedFirmware fw, byte[] rawPayload)
    {
        var list = new List<(string, byte[], bool, FirmwareNode?)> { ("RAW", rawPayload, true, null) };
        if (fw.Image == null) return list;

        var nodes = new List<FirmwareNode>();
        Wave6Commands.CollectAllNodes(fw.Image.RootNode, nodes);
        var seenHashes = new HashSet<string> { ContentKey(rawPayload) };

        foreach (var n in nodes)
        {
            byte[]? dec = null;
            if (n.DecodedPayload is { Length: >= 36 })
            {
                dec = n.DecodedPayload;
            }
            else if (n.Kind is FirmwareNodeKind.LegacyModule or FirmwareNodeKind.OptionRom or FirmwareNodeKind.AcpiTable or FirmwareNodeKind.SmbiosTable
                     || (n.Kind == FirmwareNodeKind.FfsSection && n.Codec != CodecId.None))
            {
                try { dec = fw.Image.ReadNodePayload(n, decompressed: true); }
                catch { dec = null; }
            }

            if (dec is { Length: >= 36 } && seenHashes.Add(ContentKey(dec)))
                list.Add(($"{n.Name} ({n.Id})", dec, false, n));
        }

        return list;
    }

    private static string ContentKey(byte[] buffer)
    {
        // Length + SHA-256: two nodes exposing the same decoded blob (nested FV representations)
        // must not be scanned twice, or every table would be counted/printed twice.
        Span<byte> hash = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(buffer, hash);
        return $"{buffer.Length}:{Convert.ToHexString(hash)}";
    }

    private static int RunAcpiTables(LoadedFirmware fw, byte[] payload, string[] rest, CliGlobalOptions opts)
    {
        int? extractIdx = null; string? extractOut = null;
        int? patchIdx = null; string? patchOemId = null, patchOemTableId = null, patchOut = null;
        for (int i = 0; i < rest.Length; i++)
        {
            string tok = rest[i];
            if (tok.Equals("--extract", StringComparison.OrdinalIgnoreCase))
            {
                if (extractIdx != null || patchIdx != null)
                    return CliRuntime.Fail(opts, "Specify only one table action (--extract or --patch-oem).", 2);
                if (i + 2 >= rest.Length || !int.TryParse(rest[i + 1], out int xi) || CliRuntime.IsOptionToken(rest[i + 2]))
                    return CliRuntime.Fail(opts, $"--extract requires <idx> <out> (got a malformed value near '{(i + 1 < rest.Length ? rest[i + 1] : "<missing>")}').", 2);
                extractIdx = xi; extractOut = rest[i + 2]; i += 2;
            }
            else if (tok.Equals("--patch-oem", StringComparison.OrdinalIgnoreCase))
            {
                if (extractIdx != null || patchIdx != null)
                    return CliRuntime.Fail(opts, "Specify only one table action (--extract or --patch-oem).", 2);
                if (i + 3 >= rest.Length || !int.TryParse(rest[i + 1], out int pi))
                    return CliRuntime.Fail(opts, $"--patch-oem requires <idx> <oemId> [oemTableId] <out> (got a malformed value near '{(i + 1 < rest.Length ? rest[i + 1] : "<missing>")}').", 2);
                string oemId = rest[i + 2];
                bool hasTableId = i + 4 < rest.Length && !CliRuntime.IsOptionToken(rest[i + 4]) && !CliRuntime.IsOptionToken(rest[i + 3]);
                if (hasTableId)
                {
                    patchOemTableId = rest[i + 3];
                    patchOut = rest[i + 4];
                    i += 4;
                }
                else
                {
                    if (CliRuntime.IsOptionToken(rest[i + 3]))
                        return CliRuntime.Fail(opts, "--patch-oem requires <idx> <oemId> [oemTableId] <out>.", 2);
                    patchOemTableId = null;
                    patchOut = rest[i + 3];
                    i += 3;
                }
                patchIdx = pi; patchOemId = oemId;
            }
            else if (CliRuntime.IsOptionToken(tok))
            {
                return CliRuntime.Fail(opts, $"Unknown option '{tok}' for 'tables acpi'. Usage: tables <rom> acpi [--extract <idx> <out>] [--patch-oem <idx> <oemId> [oemTableId] <out>] [--json]", 2);
            }
            else
            {
                return CliRuntime.Fail(opts, $"Unexpected argument '{tok}' for 'tables acpi'. Usage: tables <rom> acpi [--extract <idx> <out>] [--patch-oem <idx> <oemId> [oemTableId] <out>] [--json]", 2);
            }
        }

        var buffers = CollectScannableBuffers(fw, payload);
        var rsdps = new List<(string Source, AcpiRsdpEntry Entry)>();
        var tables = new List<(string Source, byte[] Buffer, bool IsRaw, AcpiTableEntry Entry)>();

        foreach (var (src, buf, isRaw) in buffers)
        {
            foreach (var r in AcpiTableParser.ScanRsdp(buf))
                rsdps.Add((src, r));
            foreach (var t in AcpiTableParser.ScanTables(buf))
                tables.Add((src, buf, isRaw, t));
        }

        if (extractIdx is int eIdx)
        {
            if (eIdx < 0 || eIdx >= tables.Count)
                return CliRuntime.Fail(opts, "Invalid ACPI table index.", 1);
            var (src, buf, _, t) = tables[eIdx];
            if (CliRuntime.CheckSafeOutputPath(fw.Path, extractOut!, opts) is string pathErr)
                return CliRuntime.Fail(opts, pathErr, 2);
            int length = Math.Min(t.Length, Math.Max(0, buf.Length - t.Offset));
            byte[] data = buf.AsSpan(t.Offset, length).ToArray();
            File.WriteAllBytes(extractOut!, data);
            if (opts.Json)
                CliRuntime.WriteJson(new { Success = true, Index = eIdx, OutputPath = extractOut, Bytes = data.Length, t.Signature, Source = src });
            else
                Console.WriteLine($"Extracted ACPI '{t.Signature}' from {src} ({data.Length} B) -> {extractOut}");
            return 0;
        }

        if (patchIdx is int pIdx)
        {
            if (pIdx < 0 || pIdx >= tables.Count)
                return CliRuntime.Fail(opts, "Invalid ACPI table index.", 1);
            var (src, buf, isRaw, t) = tables[pIdx];
            if (!isRaw)
            {
                return CliRuntime.Fail(opts,
                    $"ACPI table {pIdx} '{t.Signature}' is stored inside a compressed/decompressed buffer ({src}); in-place --patch-oem is not supported for compressed tables. " +
                    "Extract the owning section ('extract <rom> <node-id>'), edit it, and rebuild with 'replace'.", 2);
            }
            byte[] origTbl = buf.AsSpan(t.Offset, t.Length).ToArray();
            byte[] patchedTbl = AcpiTableParser.PatchOemIdsInCopy(origTbl, patchOemId!, patchOemTableId);
            byte[] updatedRom = AcpiTableParser.ReplaceTableInCopy(payload, t, patchedTbl, repairChecksum: true);
            string acpiSummary = $"Patched ACPI '{t.Signature}' OemId='{patchOemId}'{(patchOemTableId != null ? $" OemTableId='{patchOemTableId}'" : "")} + checksum repaired";
            // QC2-006: raw payload edit → guarded write path (guard → --yes policy → verify → backup) when possible.
            if (GuardedRawWrite(fw, payload, updatedRom, patchOut!, opts, $"ACPI {t.Signature} OEM id patch", acpiSummary) is int acpiRc)
                return acpiRc;
            return FallbackRawWrite(fw, updatedRom, patchOut!, opts, acpiSummary);
        }

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                Rsdps = rsdps.Select(x => new { x.Source, x.Entry }),
                Tables = tables.Select((x, i) => new { Index = i, x.Source, x.Entry }),
            });
            return 0;
        }

        Console.WriteLine($"ACPI RSDP Entries ({rsdps.Count}):");
        foreach (var (src, r) in rsdps)
            Console.WriteLine($"  [{src}] @ 0x{r.Offset:X}: Rev={r.Revision} OemId='{r.OemId}' RSDT=0x{r.RsdtAddress:X8} XSDT=0x{r.XsdtAddress:X} Csum={(r.ChecksumValid && r.ExtendedChecksumValid ? "OK" : "BAD")}");

        Console.WriteLine($"ACPI Tables ({tables.Count}):");
        for (int i = 0; i < tables.Count; i++)
        {
            var (src, _, _, t) = tables[i];
            string extra = t.Msdm != null ? $" Key={t.Msdm.ProductKey}"
                : (t.Slic != null ? $" SLIC={t.Slic.MarkerOemId}/{t.Slic.MarkerOemTableId} ({t.Slic.PubKeyMagic})" : "");
            Console.WriteLine($"  [{i,2}] {t.Signature,-4} @ 0x{t.Offset:X8} Len={t.Length,6:N0} B Rev={t.Revision} OEM='{t.OemId}'/'{t.OemTableId}' Csum={(t.ChecksumValid ? "OK" : "BAD")}{extra} ({src})");
        }
        return 0;
    }

    private static int RunDmiTables(LoadedFirmware fw, byte[] payload, string[] rest, CliGlobalOptions opts)
    {
        byte? editType = null; string? editField = null, editValue = null, editOut = null;
        for (int i = 0; i < rest.Length; i++)
        {
            string tok = rest[i];
            if (tok.Equals("--edit-dmi", StringComparison.OrdinalIgnoreCase))
            {
                if (editType != null)
                    return CliRuntime.Fail(opts, "Specify --edit-dmi only once.", 2);
                if (i + 4 >= rest.Length || !byte.TryParse(rest[i + 1], out byte sType))
                    return CliRuntime.Fail(opts, $"--edit-dmi requires <type 0..255> <field> <value> <out> (got a malformed value near '{(i + 1 < rest.Length ? rest[i + 1] : "<missing>")}').", 2);
                for (int k = 2; k <= 4; k++)
                {
                    if (CliRuntime.IsOptionToken(rest[i + k]))
                        return CliRuntime.Fail(opts, "--edit-dmi requires <type> <field> <value> <out>.", 2);
                }
                editType = sType;
                editField = rest[i + 2];
                editValue = rest[i + 3];
                editOut = rest[i + 4];
                i += 4;
            }
            else if (CliRuntime.IsOptionToken(tok))
            {
                return CliRuntime.Fail(opts, $"Unknown option '{tok}' for 'tables dmi'. Usage: tables <rom> dmi [--edit-dmi <type> <field> <value> <out>] [--json]", 2);
            }
            else
            {
                return CliRuntime.Fail(opts, $"Unexpected argument '{tok}' for 'tables dmi'. Usage: tables <rom> dmi [--edit-dmi <type> <field> <value> <out>] [--json]", 2);
            }
        }

        var buffers = CollectScannableBuffersDetailed(fw, payload);
        var eps = new List<(string Source, SmbiosEntryPoint Ep)>();
        var structures = new List<(string Source, bool IsRaw, byte[] Buffer, FirmwareNode? Owner, SmbiosStructure Struct)>();

        foreach (var (src, buf, isRaw, owner) in buffers)
        {
            int structuresBefore = structures.Count;
            int epsBefore = eps.Count;

            foreach (var ep in SmbiosDmiParser.ScanEntryPoints(buf))
            {
                eps.Add((src, ep));
                int tblOff = (int)(ep.TableAddress < (ulong)buf.Length ? ep.TableAddress : 0);
                if (tblOff > 0 && tblOff + 4 < buf.Length)
                {
                    foreach (var s in SmbiosDmiParser.ParseStructureStream(buf, tblOff, (int)ep.TableLength))
                        structures.Add((src, isRaw, buf, owner, s));
                }
            }

            // Detect real AMIBIOS8 "_AMIDMI_" raw SMBIOS pools inside decompressed 0x06 DMI modules or raw ROM
            int amiDmiOff = buf.AsSpan().IndexOf("_AMIDMI_"u8);
            if (amiDmiOff >= 0 && amiDmiOff + 16 < buf.Length)
            {
                int streamStart = amiDmiOff + 8;
                // Skip optional 4-8 byte header before first Type 0/1/2 structure if needed
                for (int probe = streamStart; probe <= Math.Min(streamStart + 32, buf.Length - 8); probe++)
                {
                    byte t = buf[probe];
                    byte len = buf[probe + 1];
                    if (t <= 4 && len >= 8 && len <= 0x40)
                    {
                        var parsed = SmbiosDmiParser.ParseStructureStream(buf, probe, buf.Length - probe);
                        if (parsed.Count > 0 && parsed.Any(s => s.Strings.Count > 0))
                        {
                            foreach (var s in parsed) structures.Add(($"{src} [_AMIDMI_]", isRaw, buf, owner, s));
                            break;
                        }
                    }
                }
            }

            // UEFI images ship no _SM_ entry point in the ROM: the DMI data module holds a raw structure pool
            // inside a compressed/decompressed section. Scan for it when the buffer produced nothing yet.
            if (eps.Count == epsBefore && structures.Count == structuresBefore)
            {
                foreach (var pool in SmbiosDmiParser.ScanStructurePools(buf))
                {
                    foreach (var s in pool.Structures)
                        structures.Add(($"{src} [structure-pool @0x{pool.Offset:X}]", isRaw, buf, owner, s));
                }
            }
        }

        if (editType is byte edType)
        {
            var hit = structures
                .Where(x => x.Struct.Type == edType)
                .SelectMany(x => x.Struct.Strings.Select(st => (x, st)))
                .FirstOrDefault(p => p.st.FieldName.Equals(editField, StringComparison.OrdinalIgnoreCase));
            if (hit.st == null)
                return CliRuntime.Fail(opts, $"SMBIOS Type {edType} field '{editField}' not found in any SMBIOS structure pool on this image.", 1);

            var (ownerEntry, target) = hit;
            string summary = $"Edited SMBIOS Type {edType}.{editField} ('{target.Value}' -> '{editValue}')";
            try
            {
                if (ownerEntry.IsRaw)
                {
                    byte[] updated = SmbiosDmiParser.EditStringInPlaceCopy(payload, target, editValue!);
                    // QC2-006: raw payload edit → guarded write path.
                    if (GuardedRawWrite(fw, payload, updated, editOut!, opts, $"SMBIOS Type {edType}.{editField} edit", summary) is int dmiRc)
                        return dmiRc;
                    return FallbackRawWrite(fw, updated, editOut!, opts, summary);
                }

                byte[] editedBuffer = SmbiosDmiParser.EditStringInPlaceCopy(ownerEntry.Buffer, target, editValue!);
                if (ownerEntry.Owner is FirmwareNode { Kind: FirmwareNodeKind.FfsSection } secNode && secNode.Codec != CodecId.None)
                {
                    // Compressed UEFI section: rebuild the owning section through the guarded FFS replace path.
                    var secPlan = new FirmwarePatchPlan();
                    secPlan.Operations.Add(new PatchOperation
                    {
                        Kind = PatchOperationKind.ReplaceSectionContent,
                        Description = summary,
                        TargetNodeId = secNode.Id,
                        TargetSectionOffset = secNode.Offset,
                        Offset = 0,
                        NewBytes = editedBuffer,
                        EnginePayload = secNode,
                    });
                    return GuardedApply.Apply(fw, secPlan, editOut!, opts,
                        afterBuild: _ => { if (!opts.Json) Console.WriteLine($"{summary} -> {editOut}"); });
                }
                if (ownerEntry.Owner is FirmwareNode modNode &&
                    modNode.Kind is FirmwareNodeKind.LegacyModule or FirmwareNodeKind.SmbiosTable or FirmwareNodeKind.AcpiTable &&
                    modNode.Codec != CodecId.None)
                {
                    // Compressed legacy module (e.g. AMIBIOS8 0x06 DMI Data): rebuild the module through the guarded path.
                    var modPlan = new FirmwarePatchPlan();
                    modPlan.Operations.Add(new PatchOperation
                    {
                        Kind = PatchOperationKind.ReplaceNode,
                        Description = summary,
                        TargetNodeId = modNode.Id,
                        Offset = modNode.Offset,
                        NewBytes = editedBuffer,
                        EnginePayload = modNode,
                    });
                    return GuardedApply.Apply(fw, modPlan, editOut!, opts,
                        afterBuild: _ => { if (!opts.Json) Console.WriteLine($"{summary} -> {editOut}"); });
                }
                return CliRuntime.Fail(opts,
                    $"SMBIOS Type {edType}.{editField} is stored inside '{ownerEntry.Source}' which is not a replaceable FFS section or legacy module; " +
                    "extract the owning node ('extract <rom> <node-id>'), edit it, and rebuild it via 'replace'.", 1);
            }
            catch (InvalidOperationException ex)
            {
                return CliRuntime.Fail(opts, ex.Message, 1);
            }
        }

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                EntryPoints = eps.Select(x => new { x.Source, x.Ep }),
                Structures = structures.Select(x => new { x.Source, x.Struct }),
            });
            return 0;
        }

        Console.WriteLine($"SMBIOS Entry Points ({eps.Count}):");
        foreach (var (src, ep) in eps)
            Console.WriteLine($"  [{src}] @ 0x{ep.Offset:X}: SMBIOS {(ep.IsSmbios3 ? "3.x" : "2.x")} v{ep.MajorVersion}.{ep.MinorVersion} TableAddr=0x{ep.TableAddress:X} Len={ep.TableLength} Csum={(ep.ChecksumValid && ep.IntermediateChecksumValid ? "OK" : "BAD")}");

        Console.WriteLine($"SMBIOS Structures ({structures.Count}):");
        foreach (var (src, _, _, _, s) in structures)
        {
            Console.WriteLine($"  Type {s.Type,3} ({s.TypeName}) Handle=0x{s.Handle:X4} @ 0x{s.Offset:X} [{src}]");
            foreach (var (k, v) in s.Fields)
                Console.WriteLine($"    {k}: {v}");
        }
        return 0;
    }

    private static int RunOpRomTables(LoadedFirmware fw, byte[] payload, string[] rest, CliGlobalOptions opts)
    {
        int? extractIdx = null; string? extractOut = null;
        int? replaceIdx = null; string? replaceFile = null, replaceOut = null;
        for (int i = 0; i < rest.Length; i++)
        {
            string tok = rest[i];
            if (tok.Equals("--extract", StringComparison.OrdinalIgnoreCase))
            {
                if (extractIdx != null || replaceIdx != null)
                    return CliRuntime.Fail(opts, "Specify only one table action (--extract or --replace-oprom).", 2);
                if (i + 2 >= rest.Length || !int.TryParse(rest[i + 1], out int xi) || CliRuntime.IsOptionToken(rest[i + 2]))
                    return CliRuntime.Fail(opts, "--extract requires <idx> <out> for 'tables oprom'.", 2);
                extractIdx = xi; extractOut = rest[i + 2]; i += 2;
            }
            else if (tok.Equals("--replace-oprom", StringComparison.OrdinalIgnoreCase))
            {
                if (extractIdx != null || replaceIdx != null)
                    return CliRuntime.Fail(opts, "Specify only one table action (--extract or --replace-oprom).", 2);
                if (i + 3 >= rest.Length || !int.TryParse(rest[i + 1], out int ri) || CliRuntime.IsOptionToken(rest[i + 2]) || CliRuntime.IsOptionToken(rest[i + 3]))
                    return CliRuntime.Fail(opts, "--replace-oprom requires <idx> <file> <out> for 'tables oprom'.", 2);
                replaceIdx = ri; replaceFile = rest[i + 2]; replaceOut = rest[i + 3]; i += 3;
            }
            else if (CliRuntime.IsOptionToken(tok))
            {
                return CliRuntime.Fail(opts, $"Unknown option '{tok}' for 'tables oprom'. Usage: tables <rom> oprom [--extract <idx> <out>] [--replace-oprom <idx> <file> <out>] [--json]", 2);
            }
            else
            {
                return CliRuntime.Fail(opts, $"Unexpected argument '{tok}' for 'tables oprom'. Usage: tables <rom> oprom [--extract <idx> <out>] [--replace-oprom <idx> <file> <out>] [--json]", 2);
            }
        }

        var buffers = CollectScannableBuffers(fw, payload);
        var roms = new List<(string Source, byte[] Buffer, bool IsRaw, OptionRomEntry Entry)>();

        foreach (var (src, buf, isRaw) in buffers)
        {
            foreach (var r in OptionRomParser.Scan(buf))
                roms.Add((src, buf, isRaw, r));
        }

        if (extractIdx is int eIdx)
        {
            if (eIdx < 0 || eIdx >= roms.Count)
                return CliRuntime.Fail(opts, "Invalid Option ROM index.", 1);
            var (src, buf, _, entry) = roms[eIdx];
            byte[] data = OptionRomParser.Extract(buf, entry);
            if (CliRuntime.CheckSafeOutputPath(fw.Path, extractOut!, opts) is string pathErr)
                return CliRuntime.Fail(opts, pathErr, 2);
            File.WriteAllBytes(extractOut!, data);
            if (opts.Json)
                CliRuntime.WriteJson(new { Success = true, Index = eIdx, OutputPath = extractOut, Bytes = data.Length, entry.DisplayId, Source = src });
            else
                Console.WriteLine($"Extracted Option ROM [{eIdx}] {entry.DisplayId} from {src} -> {extractOut}");
            return 0;
        }

        if (replaceIdx is int rIdx)
        {
            if (rIdx < 0 || rIdx >= roms.Count)
                return CliRuntime.Fail(opts, "Invalid Option ROM index.", 1);
            var (src, _, isRaw, entry) = roms[rIdx];
            if (!isRaw)
            {
                return CliRuntime.Fail(opts,
                    $"Option ROM {rIdx} {entry.DisplayId} is stored inside a compressed/decompressed buffer ({src}); in-place --replace-oprom is not supported for compressed Option ROMs. " +
                    "Extract the owning section ('extract <rom> <node-id>'), edit it, and rebuild with 'replace'.", 2);
            }
            if (!File.Exists(replaceFile))
                return CliRuntime.Fail(opts, $"Replacement Option ROM file not found: {replaceFile}", 1);
            byte[] rep = File.ReadAllBytes(replaceFile!);
            byte[] updated = OptionRomParser.ReplaceInCopy(payload, entry, rep, fixChecksum: true);
            string opromSummary = $"Replaced Option ROM [{rIdx}] {entry.DisplayId}";
            // QC2-006: raw payload edit → guarded write path.
            if (GuardedRawWrite(fw, payload, updated, replaceOut!, opts, $"Option ROM [{rIdx}] replace", opromSummary) is int opRc)
                return opRc;
            return FallbackRawWrite(fw, updated, replaceOut!, opts, opromSummary);
        }

        if (opts.Json)
        {
            CliRuntime.WriteJson(roms.Select((x, i) => new { Index = i, x.Source, x.Entry }));
            return 0;
        }

        Console.WriteLine($"PCI Option ROMs ({roms.Count}):");
        for (int i = 0; i < roms.Count; i++)
        {
            var (src, _, _, r) = roms[i];
            Console.WriteLine($"  [{i,2}] {r.VendorId:X4}:{r.DeviceId:X4} @ 0x{r.Offset:X8} Size={r.TotalSize,7:N0} B Type={r.CodeTypeName,-18} Last={r.IsLastImage} Csum={(r.ChecksumValid ? "OK" : "BAD")} ({src})");
        }
        return 0;
    }

    private static int UnknownTableKind(string kind, CliGlobalOptions opts) =>
        CliRuntime.Fail(opts, $"Unknown table kind '{kind}'. Use: acpi, dmi, or oprom.", 1);

    /// <summary>
    /// QC2-006: routes a raw payload edit (`tables --patch-oem/--edit-dmi/--replace-oprom`) through the guarded write
    /// path (protected-region guard → --yes policy → rebuild-equivalent verify → WriteBuildResult with backup) when the
    /// engine image wraps the same buffer. Returns null when the caller must fall back to a plain write.
    /// </summary>
    private static int? GuardedRawWrite(LoadedFirmware fw, byte[] payload, byte[] updated, string outPath, CliGlobalOptions opts, string label, string summary)
    {
        if (fw.Image == null || !ReferenceEquals(fw.Image.RawBytes, payload)) return null;
        var plan = GuardedApply.PlanFromDiff(payload, updated, label);
        return GuardedApply.ApplyDirect(fw, plan, updated, outPath, opts, summary: summary,
            afterBuild: _ => { if (!opts.Json) Console.WriteLine($"{summary} -> {outPath}"); });
    }

    /// <summary>Shared guarded raw-file write for images with no engine (in-place refusal + parent-dir creation).</summary>
    private static int FallbackRawWrite(LoadedFirmware fw, byte[] updated, string outPath, CliGlobalOptions opts, string summary)
    {
        if (CliRuntime.CheckSafeOutputPath(fw.Path, outPath, opts) is string pathErr)
            return CliRuntime.Fail(opts, pathErr, 2);
        File.WriteAllBytes(outPath, updated);
        if (opts.Json)
            CliRuntime.WriteJson(new { Success = true, OutputPath = outPath, Bytes = updated.Length, Summary = summary });
        else
            Console.WriteLine($"{summary} -> {outPath}");
        return 0;
    }
}
