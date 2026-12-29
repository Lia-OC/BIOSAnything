namespace BiosStudio.Core.Abstractions;

/// <summary>
/// Severity level for anti-brick security and integrity findings.
/// </summary>
public enum SecuritySeverity
{
    Info = 0,
    Warning = 1,
    Danger = 2,
    CriticalBrickRisk = 3,
}

/// <summary>
/// Intel Boot Guard (BtG / CBnT) enforcement profile classification.
/// </summary>
public enum BootGuardProfile
{
    NotPresent = 0,
    Disabled = 1,
    MeasuredOnly = 2,
    Verified = 3,
    VerifiedAndMeasured = 4,
    ForceVerified = 5,
    ForceVerifiedAndMeasured = 6,
    UnknownConfigured = 7,
    /// <summary>
    /// Real __KEYM__/__ACBP__ manifests with hashed __IBBS__ segments are present. Verified vs Measured
    /// (and Force) is a CPU FPF fuse policy and cannot be derived from the ROM — the IBBS Flags dword
    /// bits 0/1/2 are ENABLE_VTD / INITIAL_MEASURE_LOC3 / AUTHORITY_MEASURE, not measured/verified/forced.
    /// </summary>
    Provisioned = 8,
}

/// <summary>
/// Detailed Intel Boot Guard status derived from FIT (Type 0x0B KM / 0x0C BPM / __IBBS__) and optional ME region.
/// </summary>
public sealed class BootGuardStatus
{
    public bool FitPresent { get; init; }
    public int FitOffset { get; init; } = -1;
    public bool HasStartupAcm { get; init; }
    public bool HasKeyManifest { get; init; }
    public bool HasBootPolicyManifest { get; init; }
    /// <summary>FIT 0x0B / 0x0C entries exist but point at erased/zero data (no __KEYM__/__ACBP__ magic) — not provisioned.</summary>
    public bool KeyManifestPlaceholder { get; init; }
    public bool BootPolicyManifestPlaceholder { get; init; }
    public byte BpmStructVersion { get; init; }
    public byte BpmRevision { get; init; }
    public byte BpmRevocation { get; init; }
    public byte AcmRevocation { get; init; }
    /// <summary>Raw __IBBS__ Flags dword (0x1 ENABLE_VTD, 0x2 INITIAL_MEASURE_LOC3, 0x4 AUTHORITY_MEASURE).</summary>
    public uint IbbsFlags { get; init; }
    public string? IbbsFlagsDecoded { get; init; }
    public BootGuardProfile Profile { get; init; } = BootGuardProfile.NotPresent;
    public List<ProtectedRange> HashedIbbSegments { get; } = new();
    public string Summary { get; init; } = "Boot Guard not detected";
}

/// <summary>
/// A byte range within the firmware image protected by hardware root-of-trust,
/// immutable BootBlock rules, or fixed ROM hole constraints.
/// </summary>
public sealed class ProtectedRange
{
    public string Name { get; init; } = "";
    public int Offset { get; init; }
    public int Length { get; init; }
    public SecuritySeverity Severity { get; init; } = SecuritySeverity.Danger;
    public string Reason { get; init; } = "";

    public int EndOffset => Offset + Length;
    public bool Intersects(int offset, int length) => offset < EndOffset && (offset + length) > Offset;
}

/// <summary>
/// An individual security, signing, lock, or structural integrity finding.
/// </summary>
public sealed class SecurityFinding
{
    public string Code { get; init; } = "";
    public SecuritySeverity Severity { get; init; }
    public string Title { get; init; } = "";
    public string Details { get; init; } = "";
    public string? Recommendation { get; init; }
    public int? Offset { get; init; }
    public int? Length { get; init; }
}

/// <summary>
/// Aggregated anti-brick security and signing report for a firmware image.
/// </summary>
public sealed class SecurityReport
{
    public BootGuardStatus BootGuard { get; init; } = new();
    public bool IntelBiosGuardPresent { get; init; }
    public bool AmdPsbSigned { get; init; }
    public bool HasCapsuleSignature { get; init; }
    public string? CapsuleSignatureKind { get; init; }
    public List<ProtectedRange> ProtectedRanges { get; } = new();
    public List<SecurityFinding> Findings { get; } = new();

    public SecuritySeverity HighestSeverity =>
        Findings.Count == 0 ? SecuritySeverity.Info : Findings.Max(f => f.Severity);

    public bool HasBrickRisk => HighestSeverity >= SecuritySeverity.CriticalBrickRisk;

    /// <summary>
    /// Returns all protected ranges intersecting any of the supplied modified byte ranges.
    /// </summary>
    public IReadOnlyList<ProtectedRange> CheckModifiedRanges(IEnumerable<(int Offset, int Length)> modifiedRanges)
    {
        var hits = new List<ProtectedRange>();
        foreach (var (off, len) in modifiedRanges)
        {
            foreach (var pr in ProtectedRanges)
            {
                if (pr.Intersects(off, len) && !hits.Contains(pr))
                    hits.Add(pr);
            }
        }
        return hits;
    }
}

/// <summary>
/// Pluggable security &amp; anti-brick analyzer (Intel FIT/BootGuard/BIOS Guard, AMD PSB, vendor signatures, legacy BootBlock).
/// </summary>
public interface ISecurityAnalyzer
{
    string AnalyzerName { get; }
    void Analyze(ReadOnlySpan<byte> imageBytes, ContainerInfo container, SecurityReport report);
}
