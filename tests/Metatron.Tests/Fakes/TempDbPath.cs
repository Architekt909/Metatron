namespace Metatron.Tests.Fakes;

/// <summary>A throwaway temp-file database path that best-effort deletes the db + WAL/SHM sidecars on dispose.</summary>
internal sealed class TempDbPath : IDisposable
{
    public string DbFile { get; } = Path.Combine(Path.GetTempPath(), $"metatron-test-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        foreach (var file in new[] { DbFile, DbFile + "-wal", DbFile + "-shm", DbFile + "-journal" })
        {
            try
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
            catch (IOException)
            {
                // Best-effort cleanup; a leftover temp file is gitignored and harmless.
            }
        }

        // Cold-archive segments (ADR-0007) are written beside the DB as "<db>.seg-<lo>-<hi>.ndjson.zst";
        // sweep any a test produced so the temp dir stays clean.
        try
        {
            var dir = Path.GetDirectoryName(DbFile);
            if (dir is not null)
            {
                foreach (var seg in Directory.EnumerateFiles(dir, Path.GetFileName(DbFile) + ".seg-*"))
                {
                    try
                    {
                        File.Delete(seg);
                    }
                    catch (IOException)
                    {
                        // Best-effort; gitignored temp artifact.
                    }
                }
            }
        }
        catch (IOException)
        {
            // Best-effort directory enumeration.
        }
    }
}
