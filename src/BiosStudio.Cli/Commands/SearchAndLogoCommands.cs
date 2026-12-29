using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;

namespace BiosStudio.Cli.Commands;

internal static class SearchAndLogoCommands
{
    public static int RunSearch(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 2)
            return CliRuntime.Fail(opts, "Usage: search <rom> <query> [--ascii|--utf16|--hex] [--max N] [--json]", 1);

        string romPath = args[0];
        RomSearchMode mode = RomSearchMode.Auto;
        int maxHits = 200;
        var queryParts = new List<string>();

        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--ascii", StringComparison.OrdinalIgnoreCase))
            {
                mode = RomSearchMode.Ascii;
            }
            else if (a.Equals("--utf16", StringComparison.OrdinalIgnoreCase) || a.Equals("--utf16le", StringComparison.OrdinalIgnoreCase))
            {
                mode = RomSearchMode.Utf16Le;
            }
            else if (a.Equals("--hex", StringComparison.OrdinalIgnoreCase))
            {
                mode = RomSearchMode.Hex;
            }
            else if (a.Equals("--auto", StringComparison.OrdinalIgnoreCase))
            {
                mode = RomSearchMode.Auto;
            }
            else if (a.Equals("--max", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out int m) || m <= 0)
                    return CliRuntime.Fail(opts, $"--max requires a positive integer (got '{(i + 1 < args.Length ? args[i + 1] : "<missing>")}').", 2);
                maxHits = m;
                i++;
            }
            else if (CliRuntime.IsOptionToken(a))
            {
                return CliRuntime.Fail(opts, $"Unknown option '{a}' for 'search'. Usage: search <rom> <query> [--ascii|--utf16|--hex] [--max N] [--json]", 2);
            }
            else
            {
                queryParts.Add(a);
            }
        }

        string query = string.Join(" ", queryParts).Trim();
        if (string.IsNullOrEmpty(query))
            return CliRuntime.Fail(opts, "Usage: search <rom> <query> [--ascii|--utf16|--hex] [--max N] [--json]", 1);

        var fw = CliRuntime.LoadFirmware(romPath);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{romPath}'.", 1);

        var hits = GlobalRomSearcher.Search(fw.Image, query, mode, maxHits);

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                Query = query,
                Mode = mode.ToString(),
                Count = hits.Count,
                Hits = hits,
            });
            return 0;
        }

        Console.WriteLine($"Global ROM Search: \"{query}\" (Mode={mode}, {hits.Count} hit(s)):");
        for (int i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            Console.WriteLine($"  [{i,3}] {h.MatchKind,-8} {h.NodeName} (+0x{h.PayloadOffset:X}, Node={h.NodeId})");
            Console.WriteLine($"        Container: {h.ContainerLabel} (Section @ 0x{h.SectionRomOffset:X})");
            Console.WriteLine($"        Preview:   {h.Preview}");
        }
        return 0;
    }

    public static int RunLogo(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 1)
            return CliRuntime.Fail(opts, "Usage: logo <rom> [list | extract <out> | swap <new-img> <out>] [--force] [--json]", 1);
        if (CliRuntime.IsOptionToken(args[0]))
            return CliRuntime.Fail(opts, $"Unknown option '{args[0]}' for 'logo'. Usage: logo <rom> [list | extract <out> | swap <new-img> <out>] [--force] [--json]", 2);

        string romPath = args[0];
        string action = args.Length >= 2 ? args[1].ToLowerInvariant() : "list";

        var fw = CliRuntime.LoadFirmware(romPath);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{romPath}'.", 1);

        var imgEngine = CliRuntime.ResolveImageSlotEngine(fw.Image);
        var allSlots = new List<ImageSlot>();
        if (imgEngine != null)
        {
            try
            {
                allSlots.AddRange(imgEngine.Scan(fw.Image));
            }
            catch
            {
                // non-applicable engine
            }
        }

        var bootLogos = allSlots
            .Select((slot, idx) => (Index: idx, Slot: slot, IsTaggedBootLogo: IsBootLogoSlot(slot)))
            .Where(x => x.IsTaggedBootLogo)
            .ToList();

        // Fallback to top slot if no slot carries an explicit Boot Logo / Splash tag
        var target = bootLogos.Count > 0
            ? bootLogos[0]
            : (allSlots.Count > 0 ? (Index: 0, Slot: allSlots[0], IsTaggedBootLogo: false) : default);

        if (action == "list")
        {
            if (args.Length > 2)
                return CliRuntime.Fail(opts,
                    CliRuntime.IsOptionToken(args[2])
                        ? $"Unknown option '{args[2]}' for 'logo list'."
                        : $"Unexpected argument '{args[2]}' for 'logo list'.", 2);
            var displayList = bootLogos.Count > 0
                ? bootLogos
                : allSlots.Take(5).Select((slot, idx) => (Index: idx, Slot: slot, IsTaggedBootLogo: false)).ToList();

            if (opts.Json)
            {
                CliRuntime.WriteJson(new
                {
                    TotalImageSlots = allSlots.Count,
                    BootLogoCount = bootLogos.Count,
                    DefaultTargetSlotIndex = allSlots.Count > 0 ? target.Index : -1,
                    Logos = displayList.Select(x => new
                    {
                        SlotIndex = x.Index,
                        x.IsTaggedBootLogo,
                        x.Slot.Model,
                        x.Slot.Format,
                        x.Slot.Width,
                        x.Slot.Height,
                        x.Slot.Offset,
                        x.Slot.ByteBudget,
                        x.Slot.Description,
                    }),
                });
                return 0;
            }

            Console.WriteLine($"Boot Logo Slots ({bootLogos.Count} tagged boot logo(s) / {allSlots.Count} total image slot(s)):");
            if (displayList.Count == 0)
            {
                Console.WriteLine("  (No embedded boot logo or image slots detected.)");
                return 0;
            }

            foreach (var x in displayList)
            {
                string star = x.Index == target.Index ? "*" : " ";
                var s = x.Slot;
                Console.WriteLine($" {star}[{x.Index,2}] {s.Format,-10} {s.Width,4}x{s.Height,-4} Budget={s.ByteBudget,8:N0} B @ 0x{s.Offset:X} ({s.Model}) {s.Description}");
            }
            return 0;
        }

        if (imgEngine == null || allSlots.Count == 0)
            return CliRuntime.Fail(opts, $"No boot logo / image slots found in '{romPath}'.", 1);

        if (action == "extract")
        {
            if (args.Length < 3)
                return CliRuntime.Fail(opts, "Usage: logo <rom> extract <out>", 1);
            if (args.Length > 3)
                return CliRuntime.Fail(opts, $"Unexpected argument '{args[3]}' for 'logo extract'.", 2);

            string outPath = args[2];
            var slot = target.Slot;
            if (CliRuntime.CheckSafeOutputPath(romPath, outPath, opts) is string pathErr)
                return CliRuntime.Fail(opts, pathErr, 2);
            File.WriteAllBytes(outPath, slot.OriginalImageBytes);
            if (opts.Json)
            {
                CliRuntime.WriteJson(new
                {
                    Success = true,
                    SlotIndex = target.Index,
                    slot.Format,
                    slot.Width,
                    slot.Height,
                    BytesWritten = slot.OriginalImageBytes.Length,
                    OutputPath = outPath,
                    slot.Description,
                });
            }
            else
            {
                Console.WriteLine($"Extracted boot logo slot [{target.Index}] ({slot.Format}, {slot.Width}x{slot.Height}, {slot.OriginalImageBytes.Length:N0} B) -> {outPath}");
            }
            return 0;
        }

        if (action == "swap")
        {
            if (args.Length < 4)
                return CliRuntime.Fail(opts, "Usage: logo <rom> swap <new-img> <out> [--force]", 1);
            if (args.Length > 4)
                return CliRuntime.Fail(opts, $"Unexpected argument '{args[4]}' for 'logo swap'.", 2);

            byte[] replacement = File.ReadAllBytes(args[2]);
            var swapRes = imgEngine.PrepareSwap(target.Slot, replacement, rasterizer: null, progress: msg => { if (!opts.Json) Console.WriteLine($"  {msg}"); });
            if (!swapRes.Success)
                return CliRuntime.Fail(opts, $"Boot logo swap preparation failed: {swapRes.Error}", 1);

            var plan = new FirmwarePatchPlan();
            plan.Operations.AddRange(swapRes.Operations);
            plan.Notes.Add($"Boot logo swap [{target.Index}]: {swapRes.Summary}");
            return GuardedApply.Apply(fw, plan, args[3], opts);
        }

        return CliRuntime.Fail(opts, $"Unknown 'logo' subcommand: {action}. Expected list, extract, or swap.", 1);
    }

    private static bool IsBootLogoSlot(ImageSlot slot)
    {
        if (string.IsNullOrEmpty(slot.Description))
            return false;

        return slot.Description.Contains("[Boot Logo]", StringComparison.OrdinalIgnoreCase)
            || slot.Description.Contains("Boot Logo", StringComparison.OrdinalIgnoreCase)
            || slot.Description.Contains("Splash", StringComparison.OrdinalIgnoreCase)
            || slot.Description.Contains("OemLogo", StringComparison.OrdinalIgnoreCase)
            || slot.Description.Contains("EPA", StringComparison.OrdinalIgnoreCase);
    }
}
