namespace BiosStudio.Core.Safety;

/// <summary>
/// Outcome of a pre-write backup attempt (<see cref="BiosWriteBackup.CreateBeforeWriteDetailed"/>).
/// A requested backup that could not be created carries a non-null <see cref="Error"/> so callers can surface it
/// loudly instead of silently continuing without a rollback copy (QC2-012).
/// </summary>
public sealed class BackupAttempt
{
    /// <summary>True when a backup was requested (--backup, the default).</summary>
    public bool Requested { get; init; }
    /// <summary>Full path of the backup that was written; null when disabled, nothing to copy, or the copy failed.</summary>
    public string? Path { get; init; }
    /// <summary>Failure reason; null when the attempt succeeded (or was not requested).</summary>
    public string? Error { get; init; }
    /// <summary>How the backup was produced: "output", "input", "memory", "none".</summary>
    public string Source { get; init; } = "none";

    public bool Succeeded => string.IsNullOrEmpty(Error);
    public bool Failed => Requested && !string.IsNullOrEmpty(Error);
}

/// <summary>
/// Creates a backup copy of the pre-write image before a modified ROM is written (--backup, default ON).
/// </summary>
public static class BiosWriteBackup
{
    /// <summary>
    /// Creates a backup next to <paramref name="outputPath"/> and returns its full path.
    /// <list type="bullet">
    /// <item>Writing in place (output == input) or overwriting an existing output: the existing destination is copied to <c>&lt;output&gt;.bak</c>.</item>
    /// <item>Writing a new output file from an input ROM: the pristine input ROM is copied to <c>&lt;output&gt;.orig.bak</c>.</item>
    /// <item>If the input file is gone (deleted after load) but <paramref name="fallbackContent"/> holds the loaded
    /// bytes, those bytes are written to <c>&lt;output&gt;.orig.bak</c> so the rollback copy still exists.</item>
    /// </list>
    /// Returns null when disabled, when nothing could be backed up, or when the copy failed; use
    /// <see cref="CreateBeforeWriteDetailed"/> to get the failure reason.
    /// </summary>
    public static string? CreateBeforeWrite(string? inputPath, string outputPath, bool enabled = true, byte[]? fallbackContent = null) =>
        CreateBeforeWriteDetailed(inputPath, outputPath, enabled, fallbackContent).Path;

    /// <summary>
    /// Creates a backup next to <paramref name="outputPath"/> and reports the outcome. Never throws: an I/O failure
    /// is returned in <see cref="BackupAttempt.Error"/> so the caller can warn and refuse the write.
    /// </summary>
    public static BackupAttempt CreateBeforeWriteDetailed(string? inputPath, string outputPath, bool enabled = true, byte[]? fallbackContent = null)
    {
        if (!enabled) return new BackupAttempt { Requested = false };
        if (string.IsNullOrWhiteSpace(outputPath))
            return new BackupAttempt { Requested = true, Error = "no output path supplied" };

        string outFull;
        try { outFull = System.IO.Path.GetFullPath(outputPath); }
        catch (Exception ex) { return new BackupAttempt { Requested = true, Error = $"invalid output path '{outputPath}': {ex.Message}" }; }

        string? inFull = null;
        if (!string.IsNullOrWhiteSpace(inputPath))
        {
            try { inFull = System.IO.Path.GetFullPath(inputPath); } catch { inFull = null; }
        }

        try
        {
            // Overwriting an existing file (including an in-place overwrite of the input ROM): keep the
            // bytes that are about to be replaced so the user can always roll back the write.
            if (File.Exists(outFull))
            {
                string dest = outFull + ".bak";
                File.Copy(outFull, dest, overwrite: true);
                return new BackupAttempt { Requested = true, Path = dest, Source = "output" };
            }

            // New output path: keep a pristine copy of the input ROM next to it.
            if (inFull != null && !string.Equals(inFull, outFull, StringComparison.OrdinalIgnoreCase) && File.Exists(inFull))
            {
                string dest = outFull + ".orig.bak";
                File.Copy(inFull, dest, overwrite: true);
                return new BackupAttempt { Requested = true, Path = dest, Source = "input" };
            }

            // Input file vanished after it was loaded: fall back to the bytes the caller already holds in memory.
            if (fallbackContent != null && fallbackContent.Length > 0)
            {
                string dest = outFull + ".orig.bak";
                File.WriteAllBytes(dest, fallbackContent);
                return new BackupAttempt { Requested = true, Path = dest, Source = "memory" };
            }

            return new BackupAttempt
            {
                Requested = true,
                Error = $"nothing to back up: output '{outFull}' does not exist and input '{(inFull ?? "<none>")}' was not found",
            };
        }
        catch (Exception ex)
        {
            return new BackupAttempt { Requested = true, Error = ex.Message };
        }
    }
}
