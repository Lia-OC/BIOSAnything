using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BiosStudio.Codecs;
using BiosStudio.Codecs.Lzma;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Safety;
using BiosStudio.Core.Security;
using BiosStudio.Engines.Legacy;
using BiosStudio.Engines.Legacy.AmiLegacy;
using BiosStudio.Engines.Legacy.Award;
using BiosStudio.Engines.Legacy.PhoenixLegacy;
using BiosStudio.Engines.Uefi;

namespace BiosStudio.Cli;

/// <summary>
/// Global CLI options stripped before subcommand dispatch.
/// </summary>
public sealed class CliGlobalOptions
{
    public bool Json { get; set; }
    public bool Force { get; set; }
    /// <summary>--allow-protected-regions: explicit override for the protected-region write guard (FD/ME/GbE, $PSP/$BHD, BootBlock FV, Boot Guard IBB, NVRAM/FTW).</summary>
    public bool AllowProtectedRegions { get; set; }
    /// <summary>--yes: confirms a high-risk apply (Danger/CriticalBrickRisk packs, default-rewrite, BootGuard/PSB boards, structural FV edits).</summary>
    public bool Yes { get; set; }
    /// <summary>--verify-output (default ON): run the post-write self-check and print the write report; --no-verify-output disables it.</summary>
    public bool VerifyOutput { get; set; } = true;
    /// <summary>--backup (default ON): create a backup of the pre-write image next to the output; --no-backup disables it.</summary>
    public bool Backup { get; set; } = true;
    public int? MtThreads { get; set; }
    public string? LzmaEngine { get; set; }
    /// <summary>--version was requested.</summary>
    public bool Version { get; set; }
    /// <summary>Invalid global option values found while parsing (reported as usage errors, never silently ignored).</summary>
    public List<string> OptionErrors { get; } = new();
}

/// <summary>
/// Loaded firmware bundle combining container detection, security analysis, and optional parsed <see cref="IFirmwareImage"/>.
/// </summary>
public sealed class LoadedFirmware
{
    public string Path { get; init; } = "";
    public byte[] OriginalBytes { get; init; } = Array.Empty<byte>();
    public FirmwareDetectionResult Detection { get; init; } = new();
    public SecurityReport Security { get; init; } = new();
    public IFirmwareEngine? Engine { get; init; }
    public IFirmwareImage? Image { get; init; }
    public int EngineConfidence { get; init; }
}

/// <summary>
/// Shared runtime services, engine/recipe discovery, JSON output, and firmware loading helpers for `BiosStudio.Cli`.
/// </summary>
public static class CliRuntime
{
    private static readonly object InitLock = new();
    private static bool _initialized;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public static CodecRegistry Codecs { get; private set; } = CodecRegistry.Default;
    public static FirmwareEngineRegistry Engines { get; private set; } = FirmwareEngineRegistry.Default;
    public static UniversalSecurityAnalyzer SecurityAnalyzer { get; } = new();

    public static void EnsureInitialized()
    {
        lock (InitLock)
        {
            if (_initialized) return;
            CodecsBootstrap.RegisterAll(CodecRegistry.Default);
            UefiEngineBootstrap.Register(FirmwareEngineRegistry.Default);
            LegacyEngineBootstrap.Register(FirmwareEngineRegistry.Default);
            Codecs = CodecRegistry.Default;
            Engines = FirmwareEngineRegistry.Default;
            _initialized = true;
        }
    }

    public static (CliGlobalOptions Options, string[] PositionalArgs) ParseGlobalOptions(string[] args)
    {
        var opts = new CliGlobalOptions();
        var rest = new List<string>(args.Length);

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--json", StringComparison.OrdinalIgnoreCase))
            {
                opts.Json = true;
            }
            else if (a.Equals("--force", StringComparison.OrdinalIgnoreCase))
            {
                opts.Force = true;
            }
            else if (a.Equals("--allow-protected-regions", StringComparison.OrdinalIgnoreCase))
            {
                opts.AllowProtectedRegions = true;
            }
            else if (a.Equals("--yes", StringComparison.OrdinalIgnoreCase) || a.Equals("-y", StringComparison.OrdinalIgnoreCase))
            {
                opts.Yes = true;
            }
            else if (a.Equals("--verify-output", StringComparison.OrdinalIgnoreCase))
            {
                opts.VerifyOutput = true;
            }
            else if (a.Equals("--no-verify-output", StringComparison.OrdinalIgnoreCase))
            {
                opts.VerifyOutput = false;
            }
            else if (a.Equals("--backup", StringComparison.OrdinalIgnoreCase))
            {
                opts.Backup = true;
            }
            else if (a.Equals("--no-backup", StringComparison.OrdinalIgnoreCase))
            {
                opts.Backup = false;
            }
            else if (a.Equals("--mt", StringComparison.OrdinalIgnoreCase) || a.StartsWith("--mt=", StringComparison.OrdinalIgnoreCase))
            {
                // Accept both `--mt 4` and `--mt=4`; always consume the value token so a bad value
                // ("--mt 0", "--mt abc") reports a clear usage error instead of silently being ignored.
                string? raw;
                bool inline = a.StartsWith("--mt=", StringComparison.OrdinalIgnoreCase);
                if (inline) raw = a[5..];
                else if (i + 1 < args.Length) { raw = args[i + 1]; i++; }
                else raw = null;
                if (raw != null && int.TryParse(raw, out int mt) && mt >= 1 && mt <= 64)
                {
                    opts.MtThreads = mt;
                    Lzma7zEnc.MtThreads = mt;
                }
                else
                {
                    opts.OptionErrors.Add($"--mt requires an integer thread count 1..64 (got '{(raw ?? "<missing>")}').");
                }
            }
            else if (a.Equals("--engine", StringComparison.OrdinalIgnoreCase) || a.StartsWith("--engine=", StringComparison.OrdinalIgnoreCase))
            {
                // Accept both `--engine=cs` and `--engine cs`.
                string? eng;
                if (a.StartsWith("--engine=", StringComparison.OrdinalIgnoreCase)) eng = a[9..];
                else if (i + 1 < args.Length) { eng = args[i + 1]; i++; }
                else eng = null;
                opts.LzmaEngine = eng;
                if (eng == null) opts.OptionErrors.Add("--engine requires a value ('cs' or 'native').");
                else if (eng.Equals("cs", StringComparison.OrdinalIgnoreCase)) Lzma7zEnc.UseNativeEngine = false;
                else if (eng.Equals("native", StringComparison.OrdinalIgnoreCase)) Lzma7zEnc.UseNativeEngine = true;
                else opts.OptionErrors.Add($"--engine must be 'cs' or 'native' (got '{eng}').");
            }
            else if (a.Equals("--version", StringComparison.OrdinalIgnoreCase))
            {
                opts.Version = true;
            }
            else
            {
                rest.Add(a);
            }
        }

        return (opts, rest.ToArray());
    }

    public static LoadedFirmware LoadFirmware(string filePath)
    {
        EnsureInitialized();
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Firmware file not found: {filePath}", filePath);

        LastLoadedPath = filePath;
        byte[] raw = File.ReadAllBytes(filePath);
        LastLoadedBytes = raw;
        string sourceName = Path.GetFileName(filePath);
        var detection = FirmwareDetector.Detect(raw, sourceName);
        byte[] payload = detection.Unwrap.Payload;

        // Build a payload-aligned ContainerInfo (0-based offsets, zero trailer) because engines operate on
        // the already-unwrapped payload bytes rather than the outer capsule/.WPH wrapper.
        var payloadContainer = new ContainerInfo
        {
            WrapperKind = detection.Container.WrapperKind,
            Description = detection.Container.Description,
            PayloadOffset = 0,
            PayloadLength = payload.Length,
            TrailerOffset = payload.Length,
            TrailerLength = 0,
            IsSigned = detection.Container.IsSigned,
            IsPartialUpdate = detection.Container.IsPartialUpdate,
            VendorHint = detection.Container.VendorHint,
            VersionHint = detection.Container.VersionHint,
            BoardIdHint = detection.Container.BoardIdHint,
            CapsuleGuid = detection.Container.CapsuleGuid,
        };
        payloadContainer.Regions.AddRange(detection.Container.Regions);
        payloadContainer.Warnings.AddRange(detection.Container.Warnings);

        var security = SecurityAnalyzer.AnalyzeFull(payload, payloadContainer);

        var (engine, _, confidence) = Engines.DetectBest(payload, payloadContainer);
        IFirmwareImage? image = null;
        if (engine != null && confidence > 0)
        {
            image = engine.Load(payload, sourceName, payloadContainer, Codecs);
        }

        return new LoadedFirmware
        {
            Path = filePath,
            OriginalBytes = raw,
            Detection = detection,
            Security = security,
            Engine = engine,
            Image = image,
            EngineConfidence = confidence,
        };
    }

    public static IReadOnlyList<IModRecipe> DiscoverRecipes(FirmwareFamily? family = null)
    {
        EnsureInitialized();
        var recipes = new Dictionary<string, IModRecipe>(StringComparer.OrdinalIgnoreCase);

        void AddRecipe(IModRecipe r)
        {
            if (family.HasValue && r.SupportedFamilies.Count > 0 && !r.SupportedFamilies.Contains(family.Value))
                return;
            recipes.TryAdd(r.Id, r);
        }

        // 1. Direct UEFI & Legacy bootstrap recipes
        foreach (var r in UefiEngineBootstrap.CreateRecipes())
            AddRecipe(r);
        foreach (var r in LegacyEngineBootstrap.CreateDefaultRecipes())
            AddRecipe(r);

        // 2. Discover any additional parameterless IModRecipe types in UEFI & Legacy engine assemblies
        foreach (var asm in GetEngineAssemblies())
        {
            foreach (var t in SafeGetTypes(asm))
            {
                if (!t.IsClass) continue;
                var factory = t.GetMethod("CreateDefaultRecipes", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
                if (factory != null && typeof(IEnumerable<IModRecipe>).IsAssignableFrom(factory.ReturnType))
                {
                    if (factory.Invoke(null, null) is IEnumerable<IModRecipe> list)
                    {
                        foreach (var r in list) AddRecipe(r);
                    }
                }
                else if (!t.IsAbstract && typeof(IModRecipe).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) != null)
                {
                    if (Activator.CreateInstance(t) is IModRecipe r)
                        AddRecipe(r);
                }
            }
        }

        return recipes.Values.OrderBy(r => r.Category).ThenBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IMicrocodeEngine? ResolveMicrocodeEngine(IFirmwareImage image)
    {
        EnsureInitialized();
        if (image is UefiFirmwareImage uefi) return uefi.MicrocodeEngine;
        if (image is AmiLegacyImage) return new AmiLegacyMicrocodeEngine();
        if (image is AwardImage) return new AwardMicrocodeEngine();
        if (image is PhoenixLegacyImage) return new PhoenixLegacyMicrocodeEngine();
        if (image.Family is FirmwareFamily.UefiAmiAptio or FirmwareFamily.UefiInsydeH2O
            or FirmwareFamily.UefiPhoenixSct or FirmwareFamily.UefiGeneric)
            return UefiEngineBootstrap.CreateMicrocodeEngine(Codecs);
        return null;
    }

    public static IImageSlotEngine? ResolveImageSlotEngine(IFirmwareImage image)
    {
        EnsureInitialized();
        if (image is UefiFirmwareImage uefi) return uefi.ImageEngine;
        if (image is AmiLegacyImage) return new AmiLegacyImageSlotEngine();
        if (image is AwardImage) return new AwardImageSlotEngine();
        if (image.Family is FirmwareFamily.UefiAmiAptio or FirmwareFamily.UefiInsydeH2O
            or FirmwareFamily.UefiPhoenixSct or FirmwareFamily.UefiGeneric)
            return UefiEngineBootstrap.CreateImageSlotEngine(Codecs);
        return null;
    }

    public static IReadOnlyList<IMicrocodeEngine> DiscoverMicrocodeEngines()
    {
        EnsureInitialized();
        return new IMicrocodeEngine[]
        {
            UefiEngineBootstrap.CreateMicrocodeEngine(Codecs),
            new AmiLegacyMicrocodeEngine(),
            new AwardMicrocodeEngine(),
            new PhoenixLegacyMicrocodeEngine(),
        };
    }

    public static IReadOnlyList<IImageSlotEngine> DiscoverImageSlotEngines()
    {
        EnsureInitialized();
        return new IImageSlotEngine[]
        {
            UefiEngineBootstrap.CreateImageSlotEngine(Codecs),
            new AmiLegacyImageSlotEngine(),
            new AwardImageSlotEngine(),
        };
    }

    private static Assembly[] GetEngineAssemblies() => new[]
    {
        typeof(UefiEngineBootstrap).Assembly,
        typeof(LegacyEngineBootstrap).Assembly,
    };

    private static IEnumerable<Type> SafeGetTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null).Cast<Type>(); }
    }

    public static void WriteJson(object payload) =>
        Console.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));

    /// <summary>
    /// Emits one JSON document for <paramref name="payload"/>, appending the properties of <paramref name="extra"/>
    /// (e.g. recipe runtime commands / warnings from the apply result) at the end. Keeps --json output a single
    /// document when a command must add fields to the shared write-result shape.
    /// </summary>
    public static void WriteJsonMerged(object payload, object? extra)
    {
        if (extra == null)
        {
            WriteJson(payload);
            return;
        }
        var node = JsonSerializer.SerializeToNode(payload, JsonOptions)!.AsObject();
        if (JsonSerializer.SerializeToNode(extra, JsonOptions) is JsonObject extraObj)
        {
            foreach (var kv in extraObj)
                node[kv.Key] = kv.Value?.DeepClone();
        }
        Console.WriteLine(node.ToJsonString(JsonOptions));
    }

    /// <summary>
    /// Emits a single failure document in --json mode ({"success":false,"error":...,"exitCode":N}) or a single
    /// `error: ...` line on stderr in text mode, and returns <paramref name="code"/>. Every refusal / early-return
    /// path must go through this helper so --json mode never produces empty stdout or two concatenated documents.
    /// </summary>
    public static int Fail(CliGlobalOptions opts, string message, int code = 1, object? extra = null)
    {
        if (opts.Json)
        {
            if (extra == null)
            {
                WriteJson(new { Success = false, Error = message, ExitCode = code });
            }
            else
            {
                var node = JsonSerializer.SerializeToNode(new { Success = false, Error = message, ExitCode = code }, JsonOptions)!.AsObject();
                if (JsonSerializer.SerializeToNode(extra, JsonOptions) is JsonObject extraObj)
                {
                    foreach (var kv in extraObj)
                        node[kv.Key] = kv.Value?.DeepClone();
                }
                Console.WriteLine(node.ToJsonString(JsonOptions));
            }
        }
        else
        {
            Console.Error.WriteLine($"error: {message}");
        }
        return code;
    }

    /// <summary>
    /// Shared output-path guard for every raw-file write (extract/unwrap/package/mirror4m/tables --extract/ME extract ...):
    /// refuses to overwrite the input file in place unless --force is given, and creates the parent directory.
    /// Returns null when the write is safe; otherwise returns the refusal message (caller returns <see cref="Fail"/>).
    /// </summary>
    public static string? CheckSafeOutputPath(string? inputPath, string outPath, CliGlobalOptions opts)
    {
        string fullOut;
        try { fullOut = Path.GetFullPath(outPath); }
        catch (Exception ex) { return $"invalid output path '{outPath}': {ex.Message}"; }

        if (!opts.Force && !string.IsNullOrEmpty(inputPath))
        {
            try
            {
                string fullIn = Path.GetFullPath(inputPath);
                if (string.Equals(fullIn, fullOut, StringComparison.OrdinalIgnoreCase))
                    return $"refusing to overwrite the input file in place: '{outPath}'. Write to a new file, or pass --force.";
            }
            catch { }
        }

        string? dir = Path.GetDirectoryName(fullOut);
        try
        {
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            return $"cannot create output directory '{dir}': {ex.Message}";
        }
        return null;
    }

    /// <summary>True when the token looks like a command-line option switch (starts with '-').</summary>
    public static bool IsOptionToken(string token) =>
        token.Length > 1 && token[0] == '-';

    public static FirmwareNode? FindNode(FirmwareNode root, string selector)
    {
        if (string.IsNullOrWhiteSpace(selector)) return null;

        // Exact ID match first
        FirmwareNode? byId = FindNodeRecursive(root, n => n.Id.Equals(selector, StringComparison.OrdinalIgnoreCase));
        if (byId != null) return byId;

        // GUID match
        if (Guid.TryParse(selector, out var g))
        {
            var byGuid = FindNodeRecursive(root, n => n.FileGuid == g);
            if (byGuid != null) return byGuid;
        }

        // ModuleId or Name exact/prefix match
        return FindNodeRecursive(root, n =>
                   (!string.IsNullOrEmpty(n.ModuleId) && n.ModuleId.Equals(selector, StringComparison.OrdinalIgnoreCase)) ||
                   n.Name.Equals(selector, StringComparison.OrdinalIgnoreCase))
               ?? FindNodeRecursive(root, n => n.Name.Contains(selector, StringComparison.OrdinalIgnoreCase));
    }

    private static FirmwareNode? FindNodeRecursive(FirmwareNode node, Func<FirmwareNode, bool> predicate)
    {
        if (predicate(node)) return node;
        foreach (var child in node.Children)
        {
            var found = FindNodeRecursive(child, predicate);
            if (found != null) return found;
        }
        return null;
    }

    public static int CountNodes(FirmwareNode node)
    {
        int count = 1;
        foreach (var child in node.Children)
            count += CountNodes(child);
        return count;
    }

    /// <summary>Last ROM path loaded through <see cref="LoadFirmware"/> — used to refuse accidental in-place overwrites.</summary>
    public static string? LastLoadedPath { get; set; }

    /// <summary>
    /// Raw bytes of the last ROM loaded through <see cref="LoadFirmware"/>. Used as the rollback-copy source when the
    /// input file was deleted/moved after it was loaded, so a requested backup can still be created (QC2-012).
    /// </summary>
    public static byte[]? LastLoadedBytes { get; private set; }

    public static int WriteBuildResult(BuildResult result, string outPath, CliGlobalOptions opts, string? sourcePath = null, WriteReport? writeReport = null, byte[]? sourceBytes = null, object? extraJson = null)
    {
        if (!result.Success)
        {
            if (opts.Json)
            {
                // QC fix 2026-12-30 (F22): every non-zero --json document carries exitCode.
                WriteJson(new
                {
                    result.Success,
                    result.Error,
                    ExitCode = 2,
                    result.Summary,
                    result.Warnings,
                    TouchedProtectedRanges = result.TouchedProtectedRanges.Select(r => new { r.Name, r.Offset, r.Length, r.Severity, r.Reason }),
                });
            }
            else
            {
                Console.Error.WriteLine($"Build FAILED: {result.Error}");
                foreach (var pr in result.TouchedProtectedRanges)
                    Console.Error.WriteLine($"  [PROTECTED] {pr.Name} @ 0x{pr.Offset:X}..0x{pr.EndOffset:X} ({pr.Severity}): {pr.Reason}");
                foreach (var w in result.Warnings)
                    Console.Error.WriteLine($"  [WARN] {w}");
            }
            return 2;
        }

        string fullOut = Path.GetFullPath(outPath);
        string? srcFull = null;
        try
        {
            string? src = sourcePath ?? LastLoadedPath;
            if (!string.IsNullOrEmpty(src)) srcFull = Path.GetFullPath(src);
        }
        catch { }

        if (srcFull != null && string.Equals(fullOut, srcFull, StringComparison.OrdinalIgnoreCase) && !opts.Force)
        {
            string msg = $"refusing to overwrite the input ROM in place: '{outPath}'. Write to a new file, or pass --force (and keep a backup of the original).";
            return Fail(opts, msg, 2);
        }

        string? dir = Path.GetDirectoryName(fullOut);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // --backup (default ON): keep a rollback copy of the pre-write image next to the output and print its path.
        // QC2-012: a backup that was asked for and could NOT be created must never be silent — warn loudly and
        // refuse the write unless --force is given (--no-backup skips the backup entirely, no warning).
        string? backupPath = null;
        string? backupError = null;
        if (opts.Backup)
        {
            BackupAttempt attempt;
            try
            {
                attempt = BiosWriteBackup.CreateBeforeWriteDetailed(sourcePath ?? LastLoadedPath, fullOut, enabled: true,
                    fallbackContent: sourceBytes ?? LastLoadedBytes);
            }
            catch (Exception ex)
            {
                attempt = new BackupAttempt { Requested = true, Error = ex.Message };
            }
            backupPath = attempt.Path;
            backupError = attempt.Error;
            if (attempt.Failed)
            {
                // A failed backup must abort the write (one error document, exit 2) unless --force was given.
                // In --json mode the failure used to be announced and then fell through to the write + success
                // document (rc 0, two concatenated JSON documents) — never again.
                if (!opts.Force)
                {
                    if (opts.Json)
                        WriteJson(new { Success = false, Error = $"backup NOT created: {attempt.Error}", OutputPath = outPath, ExitCode = 2 });
                    else
                    {
                        Console.Error.WriteLine($"warning: backup NOT created: {attempt.Error}");
                        Console.Error.WriteLine("error: refusing to write without the rollback copy the risk checklist promises " +
                                                "(pass --no-backup to skip the backup explicitly, or --force to write anyway). Exit code 2.");
                    }
                    return 2;
                }
                Console.Error.WriteLine($"warning: backup NOT created: {attempt.Error}");
                Console.Error.WriteLine("[WARN] --force: writing without a backup copy.");
            }
        }

        // Atomic write: temp file in the same directory, then move over the destination.
        string tmp = fullOut + ".tmp";
        File.WriteAllBytes(tmp, result.OutputBytes);
        File.Move(tmp, fullOut, overwrite: true);

        if (opts.Json)
        {
            int jsonExit = !result.Verification.Passed && !opts.Force ? 3 : 0;
            WriteJsonMerged(new
            {
                result.Success,
                OutputPath = outPath,
                OutputSize = result.OutputBytes.Length,
                result.SizePreserved,
                result.ZeroShiftGapMode,
                result.Summary,
                VerificationPassed = result.Verification.Passed,
                Checks = result.Verification.Checks,
                result.Warnings,
                BackupPath = backupPath,
                BackupError = backupError,
                WriteReport = writeReport,
                ExitCode = jsonExit,
            }, extraJson);
        }
        else
        {
            Console.WriteLine($"Wrote {result.OutputBytes.Length:N0} bytes -> {outPath}");
            if (!string.IsNullOrEmpty(backupPath))
                Console.WriteLine($"  Backup: {backupPath}");
            if (!string.IsNullOrEmpty(result.Summary))
                Console.WriteLine($"  Summary: {result.Summary}");
            Console.WriteLine($"  SizePreserved={result.SizePreserved}, ZeroShiftGapMode={result.ZeroShiftGapMode}, Verification={(result.Verification.Passed ? "PASS" : "WARN")}");
            foreach (var chk in result.Verification.Checks)
                Console.WriteLine($"    [{(chk.Passed ? "OK" : "FAIL")}] {chk.Name}: {chk.Detail}");
            if (writeReport != null)
                Console.WriteLine(writeReport.RenderText());
            foreach (var w in result.Warnings)
                Console.WriteLine($"  [WARN] {w}");
        }

        // A rebuild that succeeded structurally but FAILED pre-flash verification must not exit 0:
        // scripts would treat a bad image as good. --force accepts the result (exit 0).
        if (!result.Verification.Passed && !opts.Force)
        {
            if (!opts.Json)
                Console.Error.WriteLine("  [VERIFY FAILED] pre-flash verification did not pass (pass --force to accept this output). Exit code 3.");
            return 3;
        }

        return 0;
    }
}
