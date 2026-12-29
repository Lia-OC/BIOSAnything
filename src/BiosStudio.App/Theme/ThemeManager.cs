using System.Text.Json;

namespace BiosStudio.App.Theme;

/// <summary>
/// Holds the active <see cref="UiPalette"/> (Light default, Dark optional), persists the choice to
/// <c>%LOCALAPPDATA%\BIOSAnything\ui.json</c> and raises <see cref="Changed"/> on every switch.
/// Corrupt/missing settings fall back to Light; IO failures never throw.
/// Set the environment variable <c>BIOSANYTHING_UI_JSON</c> to redirect the settings file (used by the
/// GuiSmoke harness so it does not clobber the user's saved preference).
/// </summary>
public static class ThemeManager
{
    private static readonly object Gate = new();
    private static bool _loaded;

    private static UiPalette _current = UiPalette.Light;

    /// <summary>Active palette; triggers the one-time persisted-preference load on first read.</summary>
    public static UiPalette Current
    {
        get
        {
            EnsureLoaded();
            return _current;
        }
        private set => _current = value;
    }

    public static bool IsDark => Current.IsDark;
    public static string ModeName => Current.IsDark ? "dark" : "light";

    /// <summary>Raised after <see cref="Set"/> switched the active palette (not raised while loading at startup).</summary>
    public static event EventHandler? Changed;

    /// <summary>Path of the persisted preference file (overridable via <c>BIOSANYTHING_UI_JSON</c>).</summary>
    public static string SettingsPath
    {
        get
        {
            string? over = Environment.GetEnvironmentVariable("BIOSANYTHING_UI_JSON");
            if (!string.IsNullOrWhiteSpace(over)) return over;
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BIOSAnything", "ui.json");
        }
    }

    /// <summary>Loads the persisted mode if not yet loaded. Safe to call from any thread.</summary>
    public static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (Gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                string path = SettingsPath;
                if (File.Exists(path))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    if (doc.RootElement.TryGetProperty("theme", out var el) &&
                        el.ValueKind == JsonValueKind.String &&
                        string.Equals(el.GetString(), "dark", StringComparison.OrdinalIgnoreCase))
                    {
                        Current = UiPalette.Dark;
                    }
                }
            }
            catch
            {
                Current = UiPalette.Light;
            }
        }
    }

    /// <summary>Switches to light (dark=false) or dark (dark=true), persists it and raises <see cref="Changed"/>.</summary>
    public static void Set(bool dark)
    {
        EnsureLoaded();
        var next = dark ? UiPalette.Dark : UiPalette.Light;
        bool changed = !ReferenceEquals(Current, next);
        Current = next;
        Save();
        if (changed) Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void Toggle() => Set(!IsDark);

    private static void Save()
    {
        try
        {
            string path = SettingsPath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, "{\"theme\":\"" + ModeName + "\"}");
        }
        catch
        {
            // Preference persistence must never break the UI.
        }
    }
}
