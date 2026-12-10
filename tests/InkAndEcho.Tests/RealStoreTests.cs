using InkAndEcho.Composition;
using InkAndEcho.Verification;
using Metatron.Testing;

namespace InkAndEcho.Tests;

/*
  The only tier that touches disk: a real ENCRYPTED SQLite store. The load-bearing check is that a run driven
  on the encrypted store, disposed, reopened, and folded back is byte-identical to the canonical in-memory run
  (with the tombstone transform applied). That proves the whole consumer seat — encrypted at rest, the chain,
  per-stream payload keys — round-trips a campaign losslessly. Plus a handle-hygiene check: dispose then delete.
*/
public sealed class RealStoreTests
{
    [Fact]
    [Trait("Category", "Release")] // 121 s on the Mac, suite of 2026-11-09
    public void A_run_on_the_encrypted_store_matches_the_in_memory_run()
    {
        using var temp = new TempDir();
        var keys = TestKeys.Revocable();

        foreach (var seed in new ulong[] { 1, 7, 42 })
        {
            var db = temp.PathTo("seed-" + seed + ".db");
            var failure = ReplayParity.CheckAgainstStore(seed, "Auto", keys, db);
            failure.Should().BeNull(failure ?? "matched");
        }
    }

    // Windows-tagged: only there does deleting a file that is still open fail, so only there can this catch a leaked
    // handle. `scripts/test-full.cs --windows-only` runs it on Windows, where that claim has teeth.
    [Fact]
    [Trait("Platform", "Windows")]
    [Trait("Category", "Release")] // 33 s on the Mac, suite of 2026-11-09
    public void The_save_can_be_deleted_after_dispose()
    {
        using var temp = new TempDir();
        var keys = TestKeys.Revocable();
        var db = temp.PathTo("book.db");

        // A run leaves an encrypted file; after the store is disposed the whole save must delete cleanly
        // (no leaked handle) — the invariant the "delete the save" tour beat depends on.
        ReplayParity.CheckAgainstStore(1, "Auto", keys, db);

        var delete = () => StoreComposition.DeleteDatabaseFiles(db);
        delete.Should().NotThrow();
        File.Exists(db).Should().BeFalse();
    }
}
