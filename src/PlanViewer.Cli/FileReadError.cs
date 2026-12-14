namespace PlanViewer.Cli;

/// <summary>
/// The one line the CLI prints when a file it was given exists but cannot be read: the user has no
/// permission, or another process has it open. Without it the exception reaches the top of the
/// process and the user gets a stack trace.
/// </summary>
internal static class FileReadError
{
    /// <summary>
    /// True for the failures a read of an existing file can give: no permission, a lock, or any other
    /// I/O error. A missing file is also an I/O error, and the callers have already reported it.
    /// </summary>
    internal static bool Is(Exception ex) => ex is IOException or UnauthorizedAccessException;

    /// <summary>
    /// "Could not read {path}: {reason}", safe to print. The reason is plain words for the two
    /// common causes, and the system's own message for any other I/O error.
    /// </summary>
    internal static string Describe(string path, Exception ex)
    {
        var reason = ex switch
        {
            UnauthorizedAccessException => "access is denied",
            IOException when IsSharingViolation(ex) => "the file is in use by another process",
            _ => ex.Message
        };

        return TerminalText.Safe($"Could not read {path}: {reason}");
    }

    /// <summary>Windows error 32 (sharing violation) and 33 (lock violation), in the low 16 bits of the HRESULT.</summary>
    private static bool IsSharingViolation(Exception ex) =>
        OperatingSystem.IsWindows() && (ex.HResult & 0xFFFF) is 32 or 33;
}
