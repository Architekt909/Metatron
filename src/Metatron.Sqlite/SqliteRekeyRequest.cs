using Metatron;

namespace Metatron.Sqlite;

/// <summary>
/// The inputs to a faithful, identity-preserving ledger re-key (Metatron ADR-0075): the current key material needed
/// to open and verify the source, and the new key material to seal the target under. A re-key rotates all three of
/// Metatron's independent key layers at once — the whole-DB at-rest password, the crypto-shredding payload master
/// that wraps per-stream data keys, and the tamper-evident chain HMAC key — while preserving event identity exactly
/// (id, sequence, timestamp, stream, correlation/causation, schema version and payload plaintext are unchanged).
/// </summary>
/// <remarks>
/// Supply the providers that match how the source store was opened: a keyed chain (<see cref="CurrentChainKeyProvider"/>)
/// and/or encrypted payloads (<see cref="CurrentPayloadKeyProvider"/>) must be given again here, or the source will not
/// verify/decode. Omit a provider only if the source never used that layer. <see cref="Target"/>'s <c>DataSource</c> may
/// equal <see cref="Source"/>'s for an in-place re-key (atomic swap); a different path writes a new file and leaves the
/// source in place. <see cref="PriorKeyVersion"/>/<see cref="NewKeyVersion"/> are opaque consumer labels echoed back in
/// the result (Metatron persists no key-version history — a consumer's own seal is the record).
/// </remarks>
public sealed record SqliteRekeyRequest
{
    /// <summary>How to open the current (source) ledger: its data source path and current at-rest password.</summary>
    public required SqliteDatabaseOptions Source { get; init; }

    /// <summary>The current chain HMAC key provider (the one the source was written with). Null if the source used the unkeyed chain.</summary>
    public IKeyProvider? CurrentChainKeyProvider { get; init; }

    /// <summary>The current crypto-shredding payload key provider. Null if the source stored payloads unencrypted.</summary>
    public IKeyProvider? CurrentPayloadKeyProvider { get; init; }

    /// <summary>The target ledger options: its data source path (may equal <see cref="Source"/>'s for in-place) and the new at-rest password.</summary>
    public required SqliteDatabaseOptions Target { get; init; }

    /// <summary>The new chain HMAC key provider to re-chain the log under. Null re-chains under the unkeyed chain.</summary>
    public IKeyProvider? NewChainKeyProvider { get; init; }

    /// <summary>The new crypto-shredding payload key provider to re-wrap per-stream data keys under. Null leaves payloads unencrypted.</summary>
    public IKeyProvider? NewPayloadKeyProvider { get; init; }

    /// <summary>
    /// The payload compression codec the source was written with (e.g. <c>ZstdPayloadCodec</c>), or null if payloads
    /// were stored uncompressed. Required to decode compressed-then-encrypted payloads during the fail-closed
    /// re-verification (the decode gate). It is not key material and is unchanged by the re-key — the same codec is
    /// used to read the source and the rebuilt target.
    /// </summary>
    public IPayloadCodec? PayloadCodec { get; init; }

    /// <summary>
    /// Explicit opt-in to downgrade a keyed (HMAC) tamper-evident chain to the unkeyed SHA-256 chain during re-key.
    /// A re-key of a leaked secret is a breach response, so silently weakening tamper-evidence
    /// — the opposite of the operation's intent — must be a deliberate choice, never the result of simply forgetting
    /// to pass <see cref="NewChainKeyProvider"/>. When <see cref="CurrentChainKeyProvider"/> is supplied (a keyed
    /// source) but <see cref="NewChainKeyProvider"/> is null, re-key refuses unless this is true. Mirrors
    /// <c>SqliteDatabaseOptions.AllowUnencryptedAtRest</c> for the at-rest layer. Default false.
    /// </summary>
    public bool AllowUnkeyedChain { get; init; }

    /// <summary>Optional opaque label for the key version being rotated from — echoed in <see cref="SqliteRekeyResult"/>, never persisted by Metatron.</summary>
    public string? PriorKeyVersion { get; init; }

    /// <summary>Optional opaque label for the key version being rotated to — echoed in <see cref="SqliteRekeyResult"/>, never persisted by Metatron.</summary>
    public string? NewKeyVersion { get; init; }
}
