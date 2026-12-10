namespace Metatron.Scripts;

/// <summary>
/// A fresh, private folder under the system temp folder that is removed when the script is done with it, whatever
/// the outcome: use it with <c>using</c>, together with <see cref="Interruption.SurviveFirstCtrlC"/> so a Ctrl+C
/// also reaches the cleanup. It is created by <see cref="Directory.CreateTempSubdirectory(string)"/>, which picks an
/// unused name and, on Unix, gives only the current user access, so nothing another user or process left in the
/// shared temp folder can end up inside it.
/// </summary>
public sealed class TemporaryFolder : IDisposable
{
    // A program that has just exited, or is still dying after a Ctrl+C, can hold a file open for a moment on Windows,
    // so removal is retried briefly before it is reported.
    private const int RemovalAttempts = 5;
    private static readonly TimeSpan RemovalRetryDelay = TimeSpan.FromMilliseconds(200);

    private TemporaryFolder(string path) => Path = path;

    /// <summary>The folder's full path.</summary>
    public string Path { get; }

    /// <summary>Creates a new folder whose name starts with <paramref name="prefix"/>.</summary>
    public static TemporaryFolder Create(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        return new TemporaryFolder(Directory.CreateTempSubdirectory(prefix).FullName);
    }

    /// <summary>
    /// Removes the folder and everything in it. A failure is reported as a warning and never thrown: the script's
    /// own result matters more than its leftovers, and the warning names the folder so it can be removed by hand.
    /// </summary>
    public void Dispose()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }

                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt >= RemovalAttempts)
                {
                    Job.Warn($"could not remove the temporary folder {Path}: {exception.Message} Remove it by hand.");
                    return;
                }

                if (exception is UnauthorizedAccessException)
                {
                    TryClearReadOnly(Path);
                }

                Thread.Sleep(RemovalRetryDelay);
            }
        }
    }

    // Directory.Delete refuses a read-only file on Windows; git, for one, writes its object files read-only. Links
    // are not followed, so nothing outside the folder is touched.
    private static void TryClearReadOnly(string folder)
    {
        var walk = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", walk))
            {
                var attributes = File.GetAttributes(file);
                if (attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The next removal attempt reports whatever is still in the way.
        }
    }
}
