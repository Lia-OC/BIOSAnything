namespace BiosStudio.App.Theme;

/// <summary>
/// Shared InitialDirectory helper for all WinForms file dialogs to avoid Windows Shell search-MRU traps.
/// </summary>
public static class DialogDir
{
    public static string RomDir { get; set; } = "";
    public static string RomPath { get; set; } = "";

    public static string Pick(string? dir = null)
    {
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
        if (!string.IsNullOrEmpty(RomDir) && Directory.Exists(RomDir)) return RomDir;
        string baseDir = AppContext.BaseDirectory;
        return Directory.Exists(baseDir) ? baseDir : "";
    }

    public static string DefaultOutputName(string? sourcePath, string suffix = ".edited.rom")
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return "bios" + suffix;
        return Path.GetFileName(sourcePath) + suffix;
    }
}
