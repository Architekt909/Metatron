using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Cross-platform determinism witnesses. The kernel's canonical artifacts —
/// the tamper-evident chain encoding and the project-isolation key names — are deterministic by construction
/// (injected clock + id; big-endian + UTF-8 + length-prefixed framing). These goldens pin that, so running them
/// UNCHANGED on macOS and Linux proves byte-identical canonical output, not merely that the suite
/// passes. The NDJSON trace gets the same proof from the replay oracle, which compares freshly produced lines
/// with the committed goldens byte for byte on every OS (ReplayOracleTests, EnvelopeMetadataOracleTests). Encryption is excluded on purpose: AES-GCM's random nonce makes ciphertext
/// (and any chain hash computed over it) non-reproducible — the encrypted path is asserted behaviorally.
/// </summary>
public sealed class CrossPlatformDeterminismTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s" + (i % 2),
        Kind = "det.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = 1,
        CorrelationId = i % 2 == 0 ? "run-" + i : null,   // exercise the optional present/null framing path too
    };

    [Fact]
    public void Chain_hashes_over_a_canonical_unencrypted_run_are_byte_stable()
    {
        // Unkeyed SHA-256 chain over plaintext payloads — reproducible on every OS/arch by construction.
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 1; i <= 8; i++)
            temp.Store.Append(Data(i));

        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = temp.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        var hashes = SqliteRaw.ReadChainHashesHex(factory);

        GoldenFile.VerifyText("chain-hash-canonical.txt", string.Join('\n', hashes));
    }

    [Fact]
    public void KeyName_scope_mapping_is_byte_stable()
    {
        // The project-isolation key-name mapping (ADR-0076, scope constrained to ASCII by ADR-0081) is
        // deterministic by construction (ASCII scope + big-endian length-framed UTF-8 + SHA-256 + lowercase
        // hex), so running this UNCHANGED on macOS and Linux proves the SAME project resolves to
        // byte-identical keystore names on every OS. The table includes the ':'-bearing scope-KEK name and a
        // name-side NFC/NFD pair, which must stay DISTINCT (the name is byte-exact, never normalized). The pair is
        // written as escapes: as literal text the two render identically, and an editor or formatter that
        // normalizes Unicode would silently collapse them into one.
        (string Label, string Scope, string Name)[] rows =
        [
            ("alpha/chain", "alpha", "metatron-chain"),
            ("alpha/payload-master", "alpha", "metatron-payload-master"),
            ("alpha/scope-kek:pii", "alpha", "metatron-scope-kek:pii"),
            ("beta/chain", "beta", "metatron-chain"),
            ("s/cafe-nfc", "s", "caf\u00E9"),
            ("s/cafe-nfd", "s", "cafe\u0301"),
        ];

        var manifest = string.Join('\n', rows.Select(r => $"{r.Label}  {KeyNameScope.Resolve(r.Scope, r.Name)}"));
        GoldenFile.VerifyText("keyname-scope-mapping.txt", manifest);
    }
}
