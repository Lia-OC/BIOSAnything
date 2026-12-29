using BiosStudio.Cli;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.App.Theme;
using BiosStudio.Engines.Legacy;
using BiosStudio.Engines.Uefi;

namespace BiosStudio.App;

internal static class Program
{
    private static readonly HashSet<string> CliSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "help", "-h", "--help",
        "inspect", "security", "unwrap", "verify", "diff",
        "tree", "extract", "replace", "insert", "delete",
        "setup", "recipe", "recipes", "patch", "scan-tables",
        "me", "package", "legacy",
        "ucode", "microcode", "images", "imglist", "imgswap",
        "tables", "oprom", "acpi", "smbios", "dmi",
        "logo", "search", "version", "--version", "gpu-pcie2",
    };

    [STAThread]
    private static void Main(string[] args)
    {
        // Register all compression codecs & firmware engines (UEFI + Legacy) before either CLI or GUI dispatch
        CodecsBootstrap.RegisterAll(CodecRegistry.Default);
        UefiEngineBootstrap.Register(FirmwareEngineRegistry.Default);
        LegacyEngineBootstrap.Register(FirmwareEngineRegistry.Default);

        // Headless CLI delegation when invoked with --flags or known CLI subcommands
        if (args.Length > 0 && IsCliInvocation(args[0]))
        {
            Environment.Exit(CliDispatcher.Run(args));
            return;
        }

        // Standard WinForms startup order: Initialize() BEFORE SetColorMode. Load the persisted theme
        // preference first (Ui.* / ThemeManager have not been touched yet) so a dark start gets dark OS controls.
        ThemeManager.EnsureLoaded();
        ApplicationConfiguration.Initialize();
        Application.SetColorMode(ThemeManager.IsDark ? SystemColorMode.Dark : SystemColorMode.Classic);

        string? initialRom = args.Length > 0 && File.Exists(args[0]) ? args[0] : null;
        Application.Run(new MainShellForm(initialRom));
    }

    private static bool IsCliInvocation(string firstArg)
    {
        if (string.IsNullOrWhiteSpace(firstArg)) return false;
        if (firstArg.StartsWith("--", StringComparison.Ordinal)) return true;
        if (CliSubcommands.Contains(firstArg) && !File.Exists(firstArg)) return true;
        return false;
    }
}
