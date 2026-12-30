namespace BiosStudio.App.Theme;

/// <summary>
/// Safe wrapper for file / clipboard operations invoked from WinForms click handlers (QC F5): an exception
/// (locked file, read-only target, missing file, busy clipboard, …) is reported through the status bar and an
/// error dialog instead of escaping the event handler into WinForms' generic unhandled-exception dialog, and
/// the caller's success status/refresh is skipped.
/// </summary>
internal static class UiSafe
{
    /// <summary>Test seam: when set, replaces the message box (unit tests).</summary>
    internal static Action<Control, string, string>? ErrorSink { get; set; }

    public static bool TryRun(Control owner, Action<string>? status, string statusPrefix, string dialogTitle, string dialogLead, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            action();
            return true;
        }
        catch (Exception ex)
        {
            Report(owner, status, statusPrefix, dialogTitle, dialogLead, ex);
            return false;
        }
    }

    public static bool TryRun<T>(Control owner, Action<string>? status, string statusPrefix, string dialogTitle, string dialogLead, Func<T> func, out T result)
    {
        ArgumentNullException.ThrowIfNull(func);
        try
        {
            result = func();
            return true;
        }
        catch (Exception ex)
        {
            result = default!;
            Report(owner, status, statusPrefix, dialogTitle, dialogLead, ex);
            return false;
        }
    }

    private static void Report(Control owner, Action<string>? status, string statusPrefix, string dialogTitle, string dialogLead, Exception ex)
    {
        try { status?.Invoke(statusPrefix + ex.Message); } catch { /* status sink torn down */ }
        try
        {
            string body = $"{dialogLead}{Environment.NewLine}{Environment.NewLine}{ex.Message}";
            if (ErrorSink != null)
            {
                ErrorSink(owner, dialogTitle, body);
                return;
            }
            MessageBox.Show(owner, body, dialogTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch { /* no message loop yet / owner torn down */ }
    }
}
