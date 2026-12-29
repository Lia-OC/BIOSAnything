namespace BiosStudio.Tests;

/// <summary>
/// Optional local stock-ROM corpus for the real-ROM integration tests. The fixtures are not shipped
/// with the repository: set <c>BIOSANYTHING_FIXTURES</c> to the folder that holds the scratch corpus
/// (sub-paths such as <c>cml-fsp-z390\...</c>, <c>mem-oc-intel\dl\...</c>, <c>qc\out_z890_preset.cap</c>)
/// and <c>BIOSANYTHING_LEGACY_FIXTURES</c> to the folder that holds the legacy AMIBIOS8 samples. When
/// the variables are unset the fixture-dependent tests resolve to a missing path and no-op.
/// </summary>
internal static class RealFixtures
{
    private static readonly string Missing = Path.Combine(Path.GetTempPath(), "biosanything-no-fixtures");

    public static string Root { get; } = Resolve("BIOSANYTHING_FIXTURES");

    public static string LegacyRoot { get; } = Resolve("BIOSANYTHING_LEGACY_FIXTURES");

    public static string P(string relativePath) => Path.Combine(Root, relativePath);

    private static string Resolve(string variable)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        return string.IsNullOrWhiteSpace(value) ? Missing : value;
    }
}
