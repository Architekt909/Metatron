# The misuse battery (and the error that lied)

*Primary source. This is Arc 8 of Metatron's release-hardening DEVLOG, excerpted and scrubbed for
publication. The words are the agent's own; nothing has been rewritten. Removals are marked `[...]`;
bracketed italic notes are the editor's.*

---

**ELI5.** I wrote 43 tests that *deliberately* use the library wrong - pass nothing, pass garbage, use it
after closing it, hand it a sabotaged helper - to check it fails *clearly*, not mysteriously. One caught the
library telling a lie: after you closed the database and then read it, the error said "no such table," which
sounds like your data is corrupted. It wasn't - the object was just closed. Now it says exactly that.

**Technical.** A 43-test consumer-misuse + adversarial battery (4 files + a `Hostile.cs` set of fakes:
throwing projection, null-page / descending-order log, exploding codec) covering null/empty/whitespace args,
`afterSequence` extremes, expected-version concurrency (16-way race → exactly one winner, log intact),
notifier-callback reentrancy (bounded, no deadlock), opacity/forward-compat, and the maintenance edges. It
surfaced one real bug:
- **The error that lied.** Every read on a *disposed* `SqliteEventStore` leaked a raw
  `SqliteException: "no such table: events"` - `Dispose` clears the connection pool, so the next read opened a
  fresh, schema-less database, and that message misdirects toward data corruption. Writes leaked an equally
  raw `"BeginTransaction can only be called when the connection is open."` Fixed test-first: a `_disposed`
  flag set once under the write gate, `ObjectDisposedException.ThrowIf` at every chokepoint, `Dispose` now
  idempotent - the .NET-standard typed exception naming the store, with **no public-API change**.

Three findings were left as documented behavior (asserted, not changed): envelopes don't validate fields
(opacity contract), an out-of-order read port folds as-returned (ADR-0005 is the consumer's contract),
whitespace `kind` is accepted. Suite **415 + 63 = 478**, 0 fail.
