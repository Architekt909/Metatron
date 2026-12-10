using Metatron.Sqlite;

namespace MetatronGameKit.Tests;

// A unique temp directory that cleans itself up. Keeps the real-store integration tests from colliding and
// leaves nothing behind. (Best-effort delete: a genuinely leaked file handle would surface elsewhere as a
// test failure — the whole point of the handle-hygiene tests.)
internal sealed class TempDir : IDisposable
{
    internal string Root { get; }

    internal TempDir() => Root = Directory.CreateTempSubdirectory("mgk-test-").FullName;

    internal string PathTo(string name) => System.IO.Path.Combine(Root, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class TestKeyProviders
{
    // A REVOCABLE, in-memory key store for tests: the kit's HeadlessKeystore. Share ONE instance across a test's
    // store lifetimes to mimic a process holding its keystore.
    internal static DelegateKeyProvider Revocable() => MetatronGameKit.Composition.HeadlessKeystore.Revocable();
}
