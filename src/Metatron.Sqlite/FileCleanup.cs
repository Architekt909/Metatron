namespace Metatron.Sqlite;

// Best-effort removal, by name, of a file the caller created for its own bookkeeping: a staging temp, a half-built
// partial, a stale sidecar. Every caller runs it where the work already succeeded or has already failed for another reason,
// so a file that cannot be removed must neither mask that outcome nor replace the caller's own exception.
internal static class FileCleanup
{
    // Deletes the file when it exists; a missing file is already the wanted state. Returns false when a file that is
    // locked, in use, or not ours to delete (IOException, UnauthorizedAccessException) stays behind, so a caller whose
    // leftover the user must hear about can say so; a caller for which a leftover is harmless ignores the result. Any
    // other exception is a programming error and propagates.
    internal static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
