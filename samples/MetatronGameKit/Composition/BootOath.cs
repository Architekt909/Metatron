using Metatron.Security;
using Metatron.Sqlite;

namespace MetatronGameKit.Composition;

/*
  BootOath — the boot-time integrity check every game runs before it trusts a single byte of a loaded save.

  Why a game dev should care (the teaching point): an event log is only a trustworthy save if you can prove
  it wasn't edited behind your back — by a cheater with a hex editor, or by disk corruption. Metatron's keyed
  hash chain makes that provable:

    * VerifyIntegrity() re-hashes the entire keyed HMAC chain and reports the first sequence whose stored bytes
      don't match — i.e. exactly where the log was altered. O(n), which is nothing at game scale (a few
      thousand events), so there is no need for incremental machinery.
    * VerifyHead() checks the tamper-evident head anchor in O(1): it catches the sneakier attack of lopping
      events off the end (which a full re-hash of the remaining prefix would happily accept).

  Together they answer "is this the book I wrote?" The rule the game enforces on top is fail-closed: if the
  Oath is not intact, refuse to trust the tail and exit non-zero (ExitCodes.Divergence, the same code
  `metatron verify` returns) — never quietly play on a tampered save.

  This kit type does the verifying and hands back a small OathResult; each game renders its own fiction from it
  (Ink & Echo speaks it as the book: "The binding is intact. N stitches hold.").
*/
internal static class BootOath
{
    // The digest of the two boot checks, in game-neutral terms. CheckedCount is how many events were verified
    // ("stitches"); DivergenceSequence names where tampering was found (null when intact); HeadStatus
    // distinguishes a payload edit from a lopped-off tail; Failure is the underlying reason, if any.
    internal readonly record struct OathResult(
        bool Intact,
        long CheckedCount,
        long? DivergenceSequence,
        HeadIntegrityStatus HeadStatus,
        string? Failure);

    // Run both checks against an open store and fold them into one result. Intact requires both the full-chain
    // verify and the head anchor to pass.
    internal static OathResult Verify(SqliteEventStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        #region scenario-check-save
        IntegrityReport integrity = store.VerifyIntegrity();
        HeadVerification head = store.VerifyHead();
        #endregion

        // Prefer the integrity check's precise divergence sequence; if only the head check failed (a truncated
        // tail), the head sequence is the meaningful "where" to name.
        var divergence = integrity.FirstDivergenceSequence ?? (head.IsIntact ? (long?)null : head.HeadSequence);

        return new OathResult(
            Intact: integrity.IsValid && head.IsIntact,
            CheckedCount: integrity.CheckedCount,
            DivergenceSequence: divergence,
            HeadStatus: head.Status,
            Failure: integrity.Failure ?? head.Failure);
    }
}
