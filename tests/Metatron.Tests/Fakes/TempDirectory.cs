namespace Metatron.Tests.Fakes;

/// <summary>
/// A throwaway directory under the system temp folder, deleted with everything in it on dispose. The prefix names
/// the test family, so a directory left behind by a crashed run says where it came from. The directory is created
/// only when asked: most callers hand the path to code that creates it, and some tests depend on it being absent.
/// </summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory(string prefix, bool create = false)
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        if (create)
            Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a file a test left open (or a scanner holding one) must not fail the test that owns it.
        }
    }
}
