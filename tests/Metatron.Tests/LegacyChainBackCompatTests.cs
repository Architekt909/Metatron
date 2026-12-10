using System.Globalization;
using System.Runtime.CompilerServices;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Back-compatibility regression for the tamper-evident chain + head anchor (Metatron ADR-0017 / ADR-0025)
/// against a GENUINE pre-feature database. The fixtures under <c>Fixtures/LegacyDatabases/</c> were written
/// by the <b>0.21.2</b> <see cref="SqliteEventStore"/> public surface (before migration #8 and the head anchor
/// existed), then committed verbatim; they sit at <c>PRAGMA user_version = 7</c> with NO <c>chain_head</c> table —
/// exactly what a long-lived consumer of that release carries. Each test opens such a file under the current store
/// through the same seam a consumer hits.
/// <para>This suite pins BOTH directions ADR-0025 promises for an upgraded log: an UNTAMPERED legacy log keeps
/// every link and gains a head anchor (tail-protection from then on), which an unkeyed store seeds on first open and a
/// keyed store only through RechainLog, while a TAMPERED legacy log (an edited row, a deleted interior row, or a
/// dropped tail after adoption) still fails loud. It also documents the one real upgrade sharp-edge (an unkeyed→keyed
/// mode change) and tells it apart from a genuine edit of the head row: neither is a back-compat defect.</para>
/// </summary>
public sealed class LegacyChainBackCompatTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // Copy a committed read-only fixture DB to a fresh temp file, so the store opens it read/write without
    // mutating the committed artifact and the WAL/SHM sidecars land in temp. Returns a factory + a disposer.
    private static (SqliteConnectionFactory Factory, TempDbPath Path) OpenCopyOf(string fixtureName, string? password = null, [CallerFilePath] string callerFile = "")
    {
        var fixture = Path.Combine(Path.GetDirectoryName(callerFile)!, "Fixtures", "LegacyDatabases", fixtureName);
        File.Exists(fixture).Should().BeTrue($"the genuine legacy fixture {fixtureName} must be committed");

        var temp = new TempDbPath();
        File.Copy(fixture, temp.DbFile, overwrite: true);
        // These fixtures model genuine pre-ADR-0025 logs; the unkeyed cases carry no page-encryption password,
        // so opt in to the plaintext-at-rest guard (ADR-0035) exactly when no password is supplied.
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = temp.DbFile, Password = password, Pooling = false, AllowUnencryptedAtRest = password is null });
        return (factory, temp);
    }

    // A keyed store derives the SAME "metatron-chain" key from InMemoryKeyProvider every time (it is
    // deterministic from the name), modeling a DPAPI/Keychain key that survives the version upgrade — so a
    // keyed open under the current store recomputes the legacy keyed chain exactly.
    private static SqliteEventStore OpenStore(SqliteConnectionFactory factory, bool keyed) =>
        new(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: keyed ? new InMemoryKeyProvider() : null);

    [Fact]
    public void Fixtures_are_genuine_pre_ADR0025_databases()
    {
        // Prove the premise: both fixtures are at user_version 7 with NO chain_head table and 66 rows — i.e.
        // a database a real consumer of that release carries, never opened under the head-anchor feature.
        foreach (var name in new[] { "legacy-unkeyed-66.db", "legacy-keyed-66.db" })
        {
            var (factory, path) = OpenCopyOf(name);
            using var _ = path;
            using var conn = factory.Open();

            using var uv = conn.CreateCommand();
            uv.CommandText = "PRAGMA user_version;";
            Convert.ToInt64(uv.ExecuteScalar(), CultureInfo.InvariantCulture)
                .Should().Be(7, "the chain_head table (migration #8) did not exist in the release that wrote it");

            using var th = conn.CreateCommand();
            th.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='chain_head';";
            th.ExecuteScalar().Should().BeNull($"{name} predates migration #8");

            using var cnt = conn.CreateCommand();
            cnt.CommandText = "SELECT COUNT(*) FROM events;";
            Convert.ToInt64(cnt.ExecuteScalar(), CultureInfo.InvariantCulture).Should().Be(66);
        }
    }

    [Theory]
    [InlineData("legacy-unkeyed-66.db", false)] // consumer stayed on the README's unkeyed default
    [InlineData("legacy-keyed-66.db", true)]    // consumer was keyed on 0.21.x and kept the same key
    public void An_untampered_legacy_log_keeps_every_link_and_a_keyed_one_is_anchored_only_by_RechainLog(
        string fixture, bool keyed)
    {
        // DIRECTION (a): an untampered pre-feature DB, opened under the current store in the SAME chain mode, keeps
        // every link: the per-row chain recomputes because ChainHash.Encode/Compute is byte-identical across the
        // versions. Migration #8 runs on open. An unkeyed store seeds the anchor from the actual head, so the log
        // verifies valid at once. A keyed store seeds none, because an anchor seeded at open would vouch for rows it
        // never checked: the walk verifies every link and fails only at the missing anchor, until RechainLog anchors
        // the log as it stands.
        var (factory, path) = OpenCopyOf(fixture);
        using var _ = path;
        using var store = OpenStore(factory, keyed);

        if (keyed)
        {
            var unanchored = store.VerifyIntegrity();
            unanchored.IsValid.Should().BeFalse("a keyed store adopts no anchor at open");
            unanchored.CheckedCount.Should()
                .Be(66, "every legacy link recomputed under the key before the anchor check");
            unanchored.FirstDivergenceSequence.Should().Be(66, "only the head's anchor is missing");
            unanchored.Failure.Should().Contain("Head anchor missing on a non-empty log (head sequence 66)")
                .And.Contain("RechainLog");
            store.Maintenance.RechainLog();
        }

        var report = store.VerifyIntegrity();

        report.IsValid.Should().BeTrue(
            "an untampered legacy log anchored in its original chain mode must stay valid across the upgrade "
            + $"(failure: {report.Failure})");
        report.CheckedCount.Should().Be(66);
        report.PreChainCount.Should().Be(0, "every legacy row was chained when written (the chain predates the head anchor)");
    }

    [Theory]
    [InlineData("legacy-unkeyed-66.db", false)]
    [InlineData("legacy-keyed-66.db", true)]
    public void A_genuine_legacy_log_once_anchored_catches_a_later_tail_drop(string fixture, bool keyed)
    {
        // DIRECTION (a), continued: the adoption is not cosmetic. Once an anchor sits over the clean head, the
        // previously-invisible TAIL-TRUNCATION gap closes for the old DB too. An unkeyed store seeds that anchor at
        // its first open; a keyed store seeds none at open, and RechainLog anchors the log as it stands. Proven
        // end-to-end on a real legacy file (not the synthetic DELETE FROM chain_head model).
        var (factory, path) = OpenCopyOf(fixture);
        using var _ = path;

        using (var adopt = OpenStore(factory, keyed))
        {
            if (keyed)
            {
                adopt.VerifyHead().Status.Should()
                    .Be(HeadIntegrityStatus.NoAnchor, "a keyed store adopts no anchor at open");
                adopt.Maintenance.RechainLog();
            }

            adopt.VerifyIntegrity().IsValid.Should().BeTrue("the log is anchored over its clean legacy head");
        }

        // The anchor is now committed. A different tool drops the newest two rows — the surviving 1..64 chain
        // is internally consistent, so ONLY the head anchor can expose the loss.
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 64;");

        using var reopened = OpenStore(factory, keyed);
        var report = reopened.VerifyIntegrity();

        report.IsValid.Should().BeFalse("the adopted anchor (seq 66) catches the truncation to seq 64");
        report.Failure.Should().Contain("head").And.Contain("truncated or altered");
    }

    [Theory]
    [InlineData("legacy-unkeyed-66.db", false)]
    [InlineData("legacy-keyed-66.db", true)]
    public void A_tampered_legacy_log_still_fails_loud(string fixture, bool keyed)
    {
        // DIRECTION (b): graceful back-compat must NOT blunt tamper detection. An out-of-band edit to an
        // INTERIOR row of a genuine legacy DB is still localized to the exact sequence under the current store — the
        // security property survives the upgrade unchanged.
        var (factory, path) = OpenCopyOf(fixture);
        using var _ = path;
        using var store = OpenStore(factory, keyed);

        SqliteRaw.Exec(factory, "UPDATE events SET payload = '{\"n\":424242}' WHERE sequence = 30;");

        var report = store.VerifyIntegrity();

        report.IsValid.Should().BeFalse("an altered legacy row must still be caught");
        report.FirstDivergenceSequence.Should().Be(30, "the tamper is localized to the exact edited sequence");
    }

    [Fact]
    public void A_head_row_edit_is_reported_at_the_head_by_the_per_row_check()
    {
        // A report of "Chain hash mismatch at sequence 66 (the head); 66 events checked" means rows 1..65 recomputed
        // cleanly under the same mode — so the chain mode/key is consistent and ONLY the head diverges. That is the
        // fingerprint of a genuine out-of-band edit of the head row, NOT a back-compat transition (an unkeyed→keyed
        // change fails at seq 1; a missing anchor emits the distinct head-ANCHOR message).
        var (factory, path) = OpenCopyOf("legacy-unkeyed-66.db");
        using var _ = path;
        using var store = OpenStore(factory, keyed: false);

        SqliteRaw.Exec(factory, "UPDATE events SET payload = '{\"n\":99999}' WHERE sequence = 66;");

        var report = store.VerifyIntegrity();

        report.IsValid.Should().BeFalse();
        report.CheckedCount.Should().Be(66, "the walk reaches the head before diverging");
        report.FirstDivergenceSequence.Should().Be(66, "the edited head row is the first divergence");
        report.Failure.Should()
            .Contain("Chain hash mismatch at sequence 66")
            .And.Contain("the row (or its predecessor link) was altered outside a sanctioned append",
                "it is the per-row chain failure, not the head-anchor message");
    }

    [Fact]
    public void Switching_an_unkeyed_legacy_log_to_keyed_fails_at_the_first_row_until_RechainLog()
    {
        // The one real upgrade sharp-edge: a consumer who starts supplying a chain key on an unkeyed legacy log.
        // The chain stores no per-row mode marker, so unkeyed rows CANNOT recompute under HMAC — VerifyIntegrity
        // fails at sequence 1 (NOT at the head), the documented trap RechainLog closes. This distinguishes the
        // mode-change case from a head-row edit.
        var (factory, path) = OpenCopyOf("legacy-unkeyed-66.db");
        using var _ = path;
        using var store = OpenStore(factory, keyed: true);

        var before = store.VerifyIntegrity();
        before.IsValid.Should().BeFalse("unkeyed rows cannot recompute under HMAC");
        before.FirstDivergenceSequence.Should().Be(1, "the mode mismatch shows at the FIRST chained row, never only at the head");

        // The sanctioned door re-anchors the whole log under the key — the documented adoption path.
        store.Maintenance.RechainLog();
        var after = store.VerifyIntegrity();
        after.IsValid.Should().BeTrue("RechainLog re-anchored the whole log under the new key");
        after.CheckedCount.Should().Be(66);
    }
}
