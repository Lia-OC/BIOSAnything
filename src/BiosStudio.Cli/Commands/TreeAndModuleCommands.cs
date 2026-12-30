using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Cli.Commands;

internal static class TreeAndModuleCommands
{
    public static int RunTree(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 1)
            return CliRuntime.Fail(opts, "Usage: tree <rom> [--depth N] [--filter TEXT] [--json] | tree free-space <rom>", 1);

        if (args[0].Equals("free-space", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length != 2) return CliRuntime.Fail(opts, "Usage: tree free-space <rom> [--json]", 1);
            return RunFreeSpace(args[1], opts);
        }
        if (CliRuntime.IsOptionToken(args[0]))
            return CliRuntime.Fail(opts, $"Unknown option '{args[0]}' for 'tree'. Usage: tree <rom> [--depth N] [--filter TEXT] [--json] | tree free-space <rom>", 2);
        if (args.Length >= 2 && args[1].Equals("free-space", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length != 2) return CliRuntime.Fail(opts, "Usage: tree <rom> free-space [--json]", 1);
            return RunFreeSpace(args[0], opts);
        }

        int maxDepth = int.MaxValue;
        string? filter = null;
        for (int i = 1; i < args.Length; i++)
        {
            string tok = args[i];
            if (tok.Equals("--depth", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out int d) || d < 0)
                    return CliRuntime.Fail(opts, $"--depth requires a non-negative integer (got '{(i + 1 < args.Length ? args[i + 1] : "<missing>")}').", 2);
                maxDepth = d;
                i++;
            }
            else if (tok.Equals("--filter", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || CliRuntime.IsOptionToken(args[i + 1]))
                    return CliRuntime.Fail(opts, "--filter requires a value.", 2);
                filter = args[++i];
            }
            else if (CliRuntime.IsOptionToken(tok))
            {
                return CliRuntime.Fail(opts, $"Unknown option '{tok}' for 'tree'. Usage: tree <rom> [--depth N] [--filter TEXT] [--json] | tree free-space <rom>", 2);
            }
            else
            {
                return CliRuntime.Fail(opts, $"Unexpected argument '{tok}' for 'tree'. Usage: tree <rom> [--depth N] [--filter TEXT] [--json] | tree free-space <rom>", 2);
            }
        }

        var fw = CliRuntime.LoadFirmware(args[0]);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{args[0]}' (detected family: {fw.Detection.Family}).", 1);

        if (opts.Json)
        {
            var projected = ProjectNode(fw.Image.RootNode, 0, maxDepth, filter);
            CliRuntime.WriteJson(projected ?? new { Empty = true });
            return 0;
        }

        Console.WriteLine($"Firmware Tree: {fw.Image.SourceName} ({fw.Image.Family})");
        PrintNode(fw.Image.RootNode, 0, maxDepth, filter);
        return 0;
    }

    public static int RunExtract(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 3)
            return CliRuntime.Fail(opts, "Usage: extract <rom> <node-id> <out> [--raw]", 1);

        bool raw = false;
        var pos = new List<string>();
        foreach (string tok in args)
        {
            if (tok.Equals("--raw", StringComparison.OrdinalIgnoreCase)) raw = true;
            else if (CliRuntime.IsOptionToken(tok))
                return CliRuntime.Fail(opts, $"Unknown option '{tok}' for 'extract'. Usage: extract <rom> <node-id> <out> [--raw]", 2);
            else pos.Add(tok);
        }
        if (pos.Count != 3)
            return CliRuntime.Fail(opts, "Usage: extract <rom> <node-id> <out> [--raw]", 2);

        string romPath = pos[0], selector = pos[1], outPath = pos[2];
        var fw = CliRuntime.LoadFirmware(romPath);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{romPath}'.", 1);

        var node = CliRuntime.FindNode(fw.Image.RootNode, selector);
        if (node == null)
            return CliRuntime.Fail(opts, $"Node '{selector}' not found in firmware tree.", 1);

        byte[]? data = fw.Image.ReadNodePayload(node, decompressed: !raw);
        if (data == null)
            return CliRuntime.Fail(opts, $"Node '{node.Id}' ({node.Name}) has no readable payload.", 1);

        if (CliRuntime.CheckSafeOutputPath(romPath, outPath, opts) is string pathErr)
            return CliRuntime.Fail(opts, pathErr, 2);
        File.WriteAllBytes(outPath, data);

        if (opts.Json)
            CliRuntime.WriteJson(new { NodeId = node.Id, node.Name, node.Kind, Raw = raw, BytesWritten = data.Length, OutputPath = outPath });
        else
            Console.WriteLine($"Extracted '{node.Name}' ({node.Id}, {data.Length:N0} B, {(raw ? "raw" : "decompressed")}) -> {outPath}");
        return 0;
    }

    public static int RunReplace(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 4)
            return CliRuntime.Fail(opts, "Usage: replace <rom> <node-id> <payload> <out> [--force] [--yes] [--allow-protected-regions]", 1);

        var pos = new List<string>();
        foreach (string tok in args)
        {
            if (CliRuntime.IsOptionToken(tok))
                return CliRuntime.Fail(opts, $"Unknown option '{tok}' for 'replace'. Usage: replace <rom> <node-id> <payload> <out> [--force] [--yes] [--allow-protected-regions]", 2);
            pos.Add(tok);
        }
        if (pos.Count != 4)
            return CliRuntime.Fail(opts, "Usage: replace <rom> <node-id> <payload> <out> [--force] [--yes] [--allow-protected-regions]", 2);

        var fw = CliRuntime.LoadFirmware(pos[0]);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{pos[0]}'.", 1);

        var node = CliRuntime.FindNode(fw.Image.RootNode, pos[1]);
        if (node == null)
            return CliRuntime.Fail(opts, $"Node '{pos[1]}' not found.", 1);

        byte[] newPayload = File.ReadAllBytes(pos[2]);
        var plan = new FirmwarePatchPlan();

        // Section nodes: compressed sections are re-encoded in place via the section rebuild engine;
        // uncompressed (RAW/PE32/etc.) sections are spliced into their parent FFS file and the file is
        // re-wrapped + replaced (the section rebuild engine only decodes compressed sections).
        if (node.Kind == FirmwareNodeKind.FfsSection && node.Codec != CodecId.None)
        {
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.ReplaceSectionContent,
                Description = $"Replace section '{node.Name}' ({node.Id}) with {Path.GetFileName(pos[2])} ({newPayload.Length:N0} B)",
                TargetNodeId = node.Id,
                TargetSectionOffset = node.Offset,
                Offset = 0,
                NewBytes = newPayload,
                EnginePayload = node,
            });
        }
        else if (node.Kind == FirmwareNodeKind.FfsSection && node.EngineTag is FfSection sec && node.Parent?.EngineTag is FfFile sectionParent)
        {
            byte[]? splicedFile = TrySpliceRawSectionIntoFile(fw.Image.RawBytes, sectionParent, sec, newPayload, out string? spliceErr);
            if (splicedFile == null)
            {
                return CliRuntime.Fail(opts, $"replace: {spliceErr}", 1);
            }
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.ReplaceNode,
                Description = $"Replace uncompressed section '{node.Name}' ({node.Id}) inside FFS file {sectionParent.Guid}",
                TargetNodeId = node.Parent!.Id,
                TargetSectionOffset = -1,
                Offset = sectionParent.Off,
                NewBytes = splicedFile,
                EnginePayload = node.Parent!,
            });
        }
        else if (node.EngineTag is FfFile ff)
        {
            // File nodes: accept either a complete FFS file or the file BODY (what `extract` prints,
            // i.e. the section stream). In the latter case rebuild the FFS header around it — passing a
            // raw body straight to ReplaceFfsFile used to corrupt the FV (files counted 155 -> 137).
            if (!TryReadCompleteFfsFile(newPayload, out _))
            {
                byte[]? wrapped = TryWrapBodyAsFfs(ff, newPayload, out string? wrapErr);
                if (wrapped == null)
                {
                    return CliRuntime.Fail(opts, $"replace: payload is not a complete FFS file and cannot be wrapped: {wrapErr}", 1);
                }
                newPayload = wrapped;
            }
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.ReplaceNode,
                Description = $"Replace FFS file '{node.Name}' ({node.Id}) with {Path.GetFileName(pos[2])} ({newPayload.Length:N0} B)",
                TargetNodeId = node.Id,
                TargetSectionOffset = -1,
                Offset = node.Offset,
                NewBytes = newPayload,
                EnginePayload = node,
            });
        }
        else
        {
            return CliRuntime.Fail(opts, $"replace: node '{node.Id}' ({node.Kind}) is not a replaceable FFS file or section.", 1);
        }

        return GuardedApply.Apply(fw, plan, pos[3], opts);
    }

    /// <summary>
    /// Splices new content into an uncompressed section inside its parent FFS file body, updates the
    /// section size field, and re-wraps the parent file with a fresh FFS header (same GUID/type/attrs).
    /// </summary>
    private static byte[]? TrySpliceRawSectionIntoFile(byte[] rom, FfFile parent, FfSection sec, byte[] newContent, out string? error)
    {
        error = null;
        int fileBodyStart = parent.Off + parent.HdrSize;
        int fileBodyEnd = parent.Off + (int)parent.Size;
        int secOff = sec.Off;
        int secEnd = sec.Off + (int)sec.Size;
        if (sec.HdrSize < 4 || secOff < fileBodyStart || secEnd > fileBodyEnd || secEnd > rom.Length)
        {
            error = $"section 0x{sec.Off:X8} is not inside parent file 0x{parent.Off:X8} body.";
            return null;
        }
        int newSecSize = sec.HdrSize + newContent.Length;
        if (sec.HdrSize == 4 && newSecSize >= 0xFFFFFF)
        {
            error = "replacement section exceeds the 24-bit section header size limit.";
            return null;
        }

        long newBodyLen = (long)(fileBodyEnd - fileBodyStart) + newContent.Length - ((int)sec.Size - sec.HdrSize);
        if (newBodyLen <= 0 || newBodyLen > 0xFFFF00)
        {
            error = $"resulting FFS file body size {newBodyLen} is out of range.";
            return null;
        }

        byte[] newBody = new byte[newBodyLen];
        int spanBefore = secOff - fileBodyStart;
        int p = 0;
        Buffer.BlockCopy(rom, fileBodyStart, newBody, 0, spanBefore); p += spanBefore;

        byte[] shdr = new byte[sec.HdrSize];
        Buffer.BlockCopy(rom, secOff, shdr, 0, sec.HdrSize);
        if (sec.HdrSize == 4)
        {
            shdr[0] = (byte)newSecSize; shdr[1] = (byte)(newSecSize >> 8); shdr[2] = (byte)(newSecSize >> 16);
        }
        else
        {
            shdr[4] = (byte)newSecSize; shdr[5] = (byte)(newSecSize >> 8);
            shdr[6] = (byte)(newSecSize >> 16); shdr[7] = (byte)(newSecSize >> 24);
        }
        Buffer.BlockCopy(shdr, 0, newBody, p, sec.HdrSize); p += sec.HdrSize;
        Buffer.BlockCopy(newContent, 0, newBody, p, newContent.Length); p += newContent.Length;
        int tail = fileBodyEnd - secEnd;
        Buffer.BlockCopy(rom, secEnd, newBody, p, tail);

        return TryWrapBodyAsFfs(parent, newBody, out error);
    }

    /// <summary>
    /// True when <paramref name="data"/> is a complete FFS file: FFSv2 24-byte header, size field
    /// matching the buffer length, and a header checksum that satisfies rule 1 or 2.
    /// </summary>
    private static bool TryReadCompleteFfsFile(byte[] data, out string? error)
    {
        error = null;
        if (data.Length < 24) { error = "shorter than an FFS header (24 B)"; return false; }
        int size = data[20] | (data[21] << 8) | (data[22] << 16);
        if (size != data.Length) { error = $"FFS size field ({size}) != payload length ({data.Length})"; return false; }
        if (FfRebuilder.FileIcRule(data, 24) < 0) { error = "FFS header checksum matches neither rule 1 nor rule 2"; return false; }
        return true;
    }

    /// <summary>
    /// Rebuilds a 24-byte FFSv2 header (same GUID/type/attributes) around a file body (section stream),
    /// fixing the size field, header integrity checksum and (when flagged) the data checksum.
    /// </summary>
    private static byte[]? TryWrapBodyAsFfs(FfFile ff, byte[] body, out string? error)
    {
        error = null;
        if (ff.HdrSize != 24) { error = $"FFS v3 header ({ff.HdrSize} B) cannot be re-wrapped; supply a complete .ffs file"; return null; }
        if (body.Length < 4 && ff.FileType != 0x01) { error = "file body too short to contain a section"; return null; }
        if (ff.FileType != 0x01)
        {
            // Basic section sanity: first section header size must fit inside the body.
            int secSize = body[0] | (body[1] << 8) | (body[2] << 16);
            if (secSize == 0xFFFFFF)
            {
                if (body.Length < 8) { error = "extended section header truncated"; return null; }
                long ext = (uint)(body[4] | (body[5] << 8) | (body[6] << 16)) | ((long)body[7] << 24);
                if (ext < 8 || ext > body.Length) { error = $"first section size {ext} exceeds body length {body.Length}"; return null; }
            }
            else if (secSize < 4 || secSize > body.Length)
            {
                error = $"first section size {secSize} is not within the body length {body.Length}";
                return null;
            }
        }

        byte[] ffs = new byte[24 + body.Length];
        Guid g = ff.ParsedGuid;
        if (g == Guid.Empty) Guid.TryParse(ff.Guid, out g);
        g.TryWriteBytes(ffs.AsSpan(0, 16));
        ffs[18] = ff.FileType;
        ffs[19] = ff.Attr;
        ffs[20] = (byte)(ffs.Length & 0xFF);
        ffs[21] = (byte)((ffs.Length >> 8) & 0xFF);
        ffs[22] = (byte)((ffs.Length >> 16) & 0xFF);
        ffs[23] = ff.State;
        Buffer.BlockCopy(body, 0, ffs, 24, body.Length);
        FfRebuilder.FileIcFix(ffs, 24, 2);
        ffs[17] = (ff.Attr & 0x40) != 0 ? FfRebuilder.Cksum8(ffs, 24, body.Length) : (byte)0xAA;
        return ffs;
    }

    public static int RunInsert(string[] args, CliGlobalOptions opts)
    {
        Guid? explicitGuid = null;
        string? explicitType = null;
        var pos = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string tok = args[i];
            if (tok.Equals("--guid", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !Guid.TryParse(args[i + 1], out var g))
                {
                    return CliRuntime.Fail(opts,
                        $"--guid requires a valid GUID (got '{(i + 1 < args.Length ? args[i + 1] : "<missing>")}'); refusing to insert with a random GUID.", 2);
                }
                explicitGuid = g;
                i++;
            }
            else if (tok.Equals("--type", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                    return CliRuntime.Fail(opts, "--type requires RAW, PE32 or DXE.", 2);
                string t = args[++i].ToUpperInvariant();
                if (t is not ("RAW" or "PE32" or "DXE"))
                    return CliRuntime.Fail(opts, $"Invalid --type '{t}'. Valid: RAW, PE32, DXE.", 2);
                explicitType = t;
            }
            else if (CliRuntime.IsOptionToken(tok))
            {
                return CliRuntime.Fail(opts, $"Unknown option '{tok}' for 'insert'. Usage: insert <rom> <parent-id> <payload> <out> [--guid <g>] [--type RAW|PE32|DXE] [--force] [--yes]", 2);
            }
            else
            {
                pos.Add(tok);
            }
        }

        if (pos.Count != 4)
            return CliRuntime.Fail(opts, "Usage: insert <rom> <parent-id> <payload> <out> [--guid <g>] [--type RAW|PE32|DXE] [--force] [--yes]", pos.Count < 4 ? 1 : 2);

        var fw = CliRuntime.LoadFirmware(pos[0]);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{pos[0]}'.", 1);

        var parent = CliRuntime.FindNode(fw.Image.RootNode, pos[1]);
        if (parent == null)
            return CliRuntime.Fail(opts, $"Parent node '{pos[1]}' not found.", 1);

        byte[] payload = File.ReadAllBytes(pos[2]);

        // If inserting into a UEFI FirmwareVolume with --type RAW|PE32|DXE (or --guid), package into a polarity-matched FFS file!
        if (parent.Kind == FirmwareNodeKind.FirmwareVolume && (explicitType != null || explicitGuid.HasValue))
        {
            bool eraseOne = !parent.Metadata.TryGetValue("EmptyByte", out var eb) || eb.Equals("0xFF", StringComparison.OrdinalIgnoreCase);
            Guid fileGuid = explicitGuid ?? Guid.NewGuid();
            string uiName = Path.GetFileNameWithoutExtension(pos[2]);
            payload = PackageUefiFfs(payload, fileGuid, explicitType ?? "RAW", uiName, eraseOne);
        }

        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.InsertNode,
            Description = $"Insert {Path.GetFileName(pos[2])} ({payload.Length:N0} B) into '{parent.Name}' ({parent.Id})",
            TargetNodeId = parent.Id,
            Offset = parent.Offset,
            NewBytes = payload,
            EnginePayload = parent,
        });

        // QC fix 2026-12-30 (F21): the rebuild anchors InsertNode on the FV base offset, but FfRebuilder.InsertFfsFile
        // writes the new file into the volume's trailing free space. The guard/policy must see the destination slot
        // (free-space range), not [FV base, FV base + payload.Length) — the latter falsely overlapped a FIT table
        // sitting just after the FV header and blocked every normal ->0x100 B insert into the main BIOS volume.
        FirmwarePatchPlan? guardPlan = null;
        if (parent.Kind == FirmwareNodeKind.FirmwareVolume)
        {
            var free = parent.Children.FirstOrDefault(c => c.Kind == FirmwareNodeKind.FreeSpace);
            if (free != null && free.Offset >= 0 && free.Length > 0)
            {
                guardPlan = new FirmwarePatchPlan();
                guardPlan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.InsertNode,
                    Description = plan.Operations[0].Description,
                    TargetNodeId = parent.Id,
                    Offset = free.Offset,
                    NewBytes = payload,
                    EnginePayload = parent,
                });
            }
        }

        return GuardedApply.Apply(fw, plan, pos[3], opts, guardPlan: guardPlan);
    }

    private static int RunFreeSpace(string romPath, CliGlobalOptions opts)
    {
        var fw = CliRuntime.LoadFirmware(romPath);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{romPath}'.", 1);

        var nodes = new List<FirmwareNode>();
        Wave6Commands.CollectAllNodes(fw.Image.RootNode, nodes);
        var freeNodes = nodes.Where(n => n.Kind == FirmwareNodeKind.FreeSpace).ToList();

        if (opts.Json)
        {
            CliRuntime.WriteJson(freeNodes.Select(n => new
            {
                n.Id,
                ParentId = n.Parent?.Id,
                ParentName = n.Parent?.Name,
                n.Offset,
                n.Length,
                EraseByte = n.Subtype,
            }));
            return 0;
        }

        Console.WriteLine($"Free Space Summary ({freeNodes.Count} region(s)):");
        foreach (var n in freeNodes)
            Console.WriteLine($"  Parent={n.Parent?.Id ?? "-"} ({n.Parent?.Name ?? "-"}) | Free @ 0x{n.Offset:X} ({n.Length:N0} B, erase={n.Subtype ?? "0xFF"})");
        return 0;
    }

    private static byte[] PackageUefiFfs(byte[] rawInput, Guid fileGuid, string typeName, string uiName, bool erasePolarityOne)
    {
        byte ffsType;
        byte[] body;

        if (typeName is "DXE" or "PE32")
        {
            ffsType = 0x07; // EFI_FV_FILETYPE_DRIVER
            byte[] pe = (byte[])rawInput.Clone();
            // Ensure PE DllCharacteristics NX_COMPAT (0x0100) bit is set on valid PE32/PE32+ images
            if (pe.Length >= 0x40 && pe[0] == (byte)'M' && pe[1] == (byte)'Z')
            {
                int peOff = (int)BinaryCursor.ReadU32LE(pe, 0x3C);
                if (peOff >= 0 && peOff + 0x60 <= pe.Length && pe[peOff] == (byte)'P' && pe[peOff + 1] == (byte)'E')
                {
                    int dllCharOff = peOff + 24 + 70;
                    if (dllCharOff + 2 <= pe.Length)
                    {
                        ushort cur = BinaryCursor.ReadU16LE(pe, dllCharOff);
                        BinaryCursor.WriteU16LE(pe, dllCharOff, (ushort)(cur | 0x0100));
                    }
                }
            }

            // Build PE32 section (0x10) + 4-byte aligned USER_INTERFACE section (0x15)
            int sec1Len = 4 + pe.Length;
            int sec1Padded = BinaryCursor.AlignUp(sec1Len, 4);
            byte[] uiBytes = Encoding.Unicode.GetBytes(uiName + "\0");
            int sec2Len = 4 + uiBytes.Length;

            body = new byte[sec1Padded + sec2Len];
            BinaryCursor.WriteU24LE(body, 0, sec1Len);
            body[3] = 0x10; // EFI_SECTION_PE32
            Buffer.BlockCopy(pe, 0, body, 4, pe.Length);

            BinaryCursor.WriteU24LE(body, sec1Padded, sec2Len);
            body[sec1Padded + 3] = 0x15; // EFI_SECTION_USER_INTERFACE
            Buffer.BlockCopy(uiBytes, 0, body, sec1Padded + 4, uiBytes.Length);
        }
        else
        {
            ffsType = 0x01; // EFI_FV_FILETYPE_RAW
            body = rawInput;
        }

        int totalSize = 24 + body.Length;
        byte[] ffs = new byte[totalSize];
        fileGuid.ToByteArray().CopyTo(ffs, 0);
        ffs[0x11] = 0xAA; // FFS_FIXED_CHECKSUM
        ffs[0x12] = ffsType;
        ffs[0x13] = 0x00;
        BinaryCursor.WriteU24LE(ffs, 0x14, totalSize);
        ffs[0x17] = erasePolarityOne ? (byte)0xF8 : (byte)0x07;

        byte sum = 0;
        for (int i = 0; i < 24; i++)
            if (i != 0x10 && i != 0x11 && i != 0x17) sum += ffs[i];
        ffs[0x10] = (byte)(0x100 - sum);
        Buffer.BlockCopy(body, 0, ffs, 24, body.Length);
        return ffs;
    }

    public static int RunDelete(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 3)
            return CliRuntime.Fail(opts, "Usage: delete <rom> <node-id> <out> [--force] [--yes]", 1);

        var pos = new List<string>();
        foreach (string tok in args)
        {
            if (CliRuntime.IsOptionToken(tok))
                return CliRuntime.Fail(opts, $"Unknown option '{tok}' for 'delete'. Usage: delete <rom> <node-id> <out> [--force] [--yes]", 2);
            pos.Add(tok);
        }
        if (pos.Count != 3)
            return CliRuntime.Fail(opts, "Usage: delete <rom> <node-id> <out> [--force] [--yes]", 2);

        var fw = CliRuntime.LoadFirmware(pos[0]);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{pos[0]}'.", 1);

        var node = CliRuntime.FindNode(fw.Image.RootNode, pos[1]);
        if (node == null)
            return CliRuntime.Fail(opts, $"Node '{pos[1]}' not found.", 1);

        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.DeleteNode,
            Description = $"Delete node '{node.Name}' ({node.Id})",
            TargetNodeId = node.Id,
            Offset = node.Offset,
            EnginePayload = node,
        });

        return GuardedApply.Apply(fw, plan, pos[2], opts);
    }

    private static void PrintNode(FirmwareNode node, int depth, int maxDepth, string? filter)
    {
        if (depth > maxDepth) return;
        bool matches = MatchesFilter(node, filter);
        bool anyChildMatches = node.Children.Any(c => SubtreeMatches(c, filter));
        if (!matches && !anyChildMatches) return;

        string indent = new(' ', depth * 2);
        string tag = node.FileGuid.HasValue ? $" {{{node.FileGuid.Value}}}"
            : (!string.IsNullOrEmpty(node.ModuleId) ? $" [Mod={node.ModuleId}]" : "");
        string codec = node.Codec != CodecId.None ? $" [{node.Codec}]" : "";
        string flags = (node.IsProtected ? " [PROTECTED]" : "") + (node.IsFixedAddress ? " [FIXED]" : "");
        string idPart = string.IsNullOrEmpty(node.Id) ? "" : $" ({node.Id})";
        Console.WriteLine($"{indent}- [{node.Kind}] {node.Name}{idPart} @ 0x{node.Offset:X} ({node.Length:N0} B){codec}{tag}{flags}");

        foreach (var child in node.Children)
            PrintNode(child, depth + 1, maxDepth, filter);
    }

    private static object? ProjectNode(FirmwareNode node, int depth, int maxDepth, string? filter)
    {
        if (depth > maxDepth) return null;
        var children = node.Children
            .Select(c => ProjectNode(c, depth + 1, maxDepth, filter))
            .Where(x => x != null)
            .ToList();

        if (!MatchesFilter(node, filter) && children.Count == 0)
            return null;

        return new
        {
            node.Id,
            node.Kind,
            node.Name,
            node.Subtype,
            node.Offset,
            node.Length,
            node.UncompressedLength,
            node.Codec,
            node.FileGuid,
            node.ModuleId,
            node.IsFixedAddress,
            node.IsProtected,
            Children = children,
        };
    }

    private static bool MatchesFilter(FirmwareNode node, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        return node.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               node.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               (node.Subtype?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (node.ModuleId?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (node.FileGuid?.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private static bool SubtreeMatches(FirmwareNode node, string? filter) =>
        MatchesFilter(node, filter) || node.Children.Any(c => SubtreeMatches(c, filter));
}
