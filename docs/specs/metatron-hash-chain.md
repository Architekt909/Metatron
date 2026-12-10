# Spec - Metatron tamper-evident log (hash chain)

> The ADR-0017 chain. The *why* lives in [ADR-0017](../adr/0017-tamper-evident-hash-chain.md); this is the
> *what* and *how*. The maintenance operations it re-anchors around are in
> [metatron-substrate-lifecycle.md](./metatron-substrate-lifecycle.md); the CLI is in
> [metatron-adoption-surface.md](./metatron-adoption-surface.md).

## Model

Every appended row also stores a **chain hash**: a digest over the previous row's chain hash and the canonical
encoding of this row. A genesis value of 32 zero bytes anchors the chain. Changing any stored field of any chained
row (payload bytes, metadata, timestamps), or deleting an *interior* row, breaks every hash recomputed from that
point on.

The chain links backwards, so on its own it cannot see **tail truncation**: dropping the newest rows leaves a shorter
chain that is still consistent. A committed **head anchor** ([ADR-0025](../adr/0025-tamper-evident-head-anchor.md))
closes that gap. It is a one-row record of the true head, rewritten on every append, so a whole-log verification
detects a missing tail. See [Head anchor](#head-anchor-adr-0025) below.

## Design decisions (within ADR-0017)

- **Always on, in one of two modes.** **Keyed** HMAC-SHA256 when the store is given an `IKeyProvider` (the
  `chainKeyProvider` constructor argument; key name `metatron-chain`), which is the recommended setup; otherwise
  **unkeyed** SHA-256. With `SqliteDatabaseOptions.NeverMintKeys` the chain key is read if it exists and never created
  (ADR-0100). The threat model: nobody without the chain key can forge a keyed chain. An unkeyed chain
  reveals corruption and any change that does not recompute the chain, but an attacker who can write rows can
  re-chain it. In either mode, an attacker who holds the chain key can re-chain; stronger properties, such as
  external anchoring or signatures, belong to the consumer (ADR-0017). Verification needs the writer's mode and key.
- **The chain hashes the stored payload bytes** (after the codec), not the logical string. This was decided with
  ADR-0018 in mind: crypto-shredding destroys plaintext forever, and hashing the stored ciphertext keeps shredded
  streams verifiable end to end.
- **The envelope and the NDJSON trace do not change.** The chain is storage-level integrity metadata (a `chain_hash`
  BLOB column, migration #6), not event data. Committed goldens and the trace format stay as they are, and
  `EventEnvelope` carries only event data.
- **Each row's predecessor is the committed head, read under `BEGIN IMMEDIATE`.** The append paths take the write
  lock up front, so reading the head and inserting the row are atomic against every other writer, in this process
  and in others. SQLite serializes write transactions, so the next writer reads this commit's head and links from
  it. So several processes, or several store instances, can append to one encrypted file and keep a single global
  chain; concurrent multi-writer append is **supported**, not refused
  ([ADR-0032](../adr/0032-cross-process-safe-append.md)). The next sequence is read under the lock beforehand (the
  `sqlite_sequence` high-water mark plus one), so the row can be framed before the insert. `RETURNING` confirms it,
  and a mismatch fails loudly as a broken invariant. Because every append reads the head from the table, the chain
  continues across restarts.

## Canonical framing (frozen; `Metatron.Security.ChainHash`)

All integers are big-endian. Every variable-length field has a 4-byte length prefix, so adjacent fields can never be
re-split into a colliding encoding. Nullable fields carry a presence byte, so null differs from empty. Field order:

1. previous hash (32 raw bytes)
2. `id`
3. `sequence` (8 bytes)
4. `occurred_at`, as the exact text stored
5. `stream_id`
6. `kind`
7. `payload_codec` (8 bytes)
8. the stored payload bytes
9. `schema_version` (4 bytes)
10. `correlation_id` (nullable)
11. `causation_id` (nullable)
12. `metadata` (nullable)

Known-answer constants in `ChainHashTests` pin these bytes forever; a change to the framing fails the build.

## Head anchor (ADR-0025)

The head anchor detects tail truncation. The one-row table
`chain_head (id INTEGER PRIMARY KEY CHECK (id = 1), head_sequence, head_anchor)` (migration #8) records the log's
true head. `head_anchor = ChainHash.ComputeHeadAnchor(key, head_sequence, head_chain_hash)`: a MAC, under the **same
mode and key as the chain**, over a small frozen encoding:

- the domain-separation tag `"metatron:head\0"` (length-prefixed UTF-8);
- `head_sequence` (8 bytes, big-endian);
- `head_chain_hash` (length-prefixed, 32 raw bytes).

The tag keeps a head anchor from ever colliding with a per-row chain hash under the same key. Known-answer constants
in `ChainHashTests` pin these bytes forever; a change fails the build.

- **Written on every committed append**, on every path. The store upserts `chain_head` to
  `(1, newSequence, ComputeHeadAnchor(key, newSequence, newChainHash))` **in the same transaction** as the row
  insert, so the anchor can never lag the log. A rolled-back expected-version conflict leaves both the row and the
  anchor untouched.
- **A write never re-anchors over a head the anchor does not name.** Before an append, a payload rewrite or a
  truncation that removes events commits, the store compares the anchor with the committed head inside the write's own
  `BEGIN IMMEDIATE` transaction, by the same rule and with the same sentence as `VerifyHead`. When they differ (the
  newest events were deleted outside the store, or the anchor was rolled back, overwritten, damaged or deleted), the
  write throws `StoreChainMismatchException` with that sentence ("recorded head sequence N, found M …", or "Head
  anchor missing on a non-empty log …"). The refused transaction writes nothing and leaves the anchor as it was, so
  `VerifyIntegrity`, `VerifyHead` and `metatron verify` still report the fault; a bounded `RewritePayloads` keeps the
  windows it committed before the refusal, and the exception reports them. The remembered verified head skips only
  the link recompute, never this comparison. Another writer's append moves the head and the anchor in one transaction,
  so it never trips the comparison. An empty log passes with no anchor row or with the sequence-0 anchor a full
  truncation records, and its first write anchors it; an empty log whose anchor records a higher sequence lost every
  event and is refused. An unkeyed legacy log is anchored when the store is constructed (adoption, below), before any
  write; a keyed one gets no anchor there, so its writes are refused until `RechainLog` anchors it.
  The message says to copy the file aside and, if events may be missing, to compare it with a backup restored to a new
  path, never over the file, because a backup older than the log's head lacks events the file still holds. `RechainLog` is not refused; it
  re-anchors on the head that remains, so it is the deliberate way to accept such a log. Cost per write: one point
  query on `chain_head`, and the anchor's MAC recomputed when the row exists.
- **Maintenance re-anchors it** in the same transaction as the change, through the shared re-chain routine:
  `RewritePayload` (the head hash changes), `RechainLog` (the whole chain is recomputed) and `TruncateBelow` (the
  prefix goes, so the head hash changes; truncating everything records sequence 0 and genesis). `ShredStreamKey` and
  `ShredKeyScope` do **not** touch `events`, so the head does not change and no anchor work is needed; `VerifyIntegrity` still
  passes after a shred. A key-scope label travels inside the stored payload (ADR-0103), so the chain's stored-bytes hash covers
  it with no change to the frame. `ArchiveSegment` only writes a separate file, so it needs no anchor work.
- **Adoption fails closed.** A store adopts an anchor **only during a real upgrade to migration #8**, that is, when
  the database's `user_version` was below 8 *before* this open, and **only when it opens the log without a chain
  key**. Such an unkeyed log, written before the feature, gets an anchor seeded from its actual head when the store is
  constructed. A store with a chain key seeds nothing: it signs every row it writes, and a seed at open would vouch
  for rows it never checked, such as a log whose newest rows and anchor table were dropped and whose `user_version`
  was rewound below 8. So a keyed log with no anchor reports `NoAnchor`, fails a whole-log `VerifyIntegrity`, and has
  its writes refused, until `RechainLog` anchors it as it stands. An unkeyed anchor protects nothing a writer cannot
  recompute, so an unkeyed log rewound the same way is anchored again at its shorter head. On a log that is **already
  migrated** (`user_version >= 8`), a **missing** `chain_head` row is **not** re-created, keyed or unkeyed: dropping
  the newest rows and then the anchor would otherwise let the next open re-anchor at the shorter head. So
  `VerifyIntegrity` **fails closed** on a non-empty log with no anchor row (see [Verification](#verification)).
- **Threat model.** Even **unkeyed**, the anchor detects tail deletion by a third party, because the actual highest sequence falls below the recorded
  `head_sequence` and nothing updated `chain_head`. **Keyed**, someone without the key also cannot forge a matching
  anchor for the shorter tail. Someone **with the key can still re-anchor** (rewrite, re-chain and recompute the
  anchor). That is the chain's built-in limit, unchanged; anchoring outside the database, or signatures, stays with
  the consumer (ADR-0017, ADR-0025). A commit lost whole, as a power loss or a torn WAL write loses it, takes its anchor
  update with it, so the anchor cannot see it ([ADR-0116](../adr/0116-a-write-refuses-a-log-whose-head-anchor-does-not-name-its-head.md));
  the durability level keeps an acknowledged append ([event log spec](metatron-event-log.md)).

## Incremental verification ([ADR-0052](../adr/0052-cheap-incremental-integrity-verification.md))

Three calls give the same protection at different costs:

- **`SqliteEventStore.VerifyHead()` returns `HeadVerification`; O(1), read-only.** It is ADR-0025's head-anchor
  check on its own, outside `VerifyIntegrity`. It reads the committed head row and the `chain_head` anchor in **one**
  pinned WAL read snapshot ([ADR-0046](../adr/0046-verify-integrity-reads-one-snapshot.md)), recomputes the anchor
  from the actual head, and compares both the sequence and the MAC in constant time. `HeadVerification`
  (`Metatron.Security`) has:
  - `IsIntact`: true when the anchor matches the actual head, or the log is empty; false otherwise.
  - `Status` (`HeadIntegrityStatus`): `Intact`, `Empty`, `TailTruncated`, `AnchorMismatch` or `NoAnchor`. `NoAnchor`
    (a non-empty, already-migrated log with no anchor row) is never a pass.
  - `HeadSequence`: the actual head sequence (0 for an empty log).
  - `HeadChainHash`: the head row's stored 32-byte chain hash, which is the watermark value; null for an empty log.
    It returns a copy, never the store's buffer.
  - `Failure`: a readable description when `IsIntact` is false; null otherwise.
- **`SqliteEventStore.ChainHashAt(long sequence)` returns `byte[]?`; O(1), read-only.** A point lookup of one row's
  stored chain hash (null when the row is absent or predates the chain). It returns a copy. Use it as the watermark
  value for cheap head-change checks, and as the anchor for an incremental forward walk.
- **`SqliteEventStore.VerifyIntegrity(fromSequence, toSequence)`; O(delta) incremental or O(N) full.** When
  `fromSequence > 1`, it walks forward incrementally: it anchors on the stored hash of the row at `fromSequence - 1`,
  then recomputes every row from `fromSequence` through `toSequence`. It does **not** revisit the prefix below
  `fromSequence`; it trusts it. A full walk (`fromSequence <= 1`) remains the whole-history backstop: it walks from
  genesis, re-checks the whole log, and checks the head anchor.

**How a consumer combines them, on each tick:**

1. `VerifyHead()`, O(1): catches tail truncation and a head that moved backwards, at once.
2. `VerifyIntegrity(watermark + 1)`, O(delta): catches a rewrite of any row at or after the last watermark. Then
   record `HeadSequence` and `HeadChainHash` from a clean `VerifyHead()` as the new watermark.
3. A full `VerifyIntegrity()` now and then, O(N): the whole-history backstop. Run it on a schedule, not every tick.

**The limit, stated plainly** (it is also in `metatron --help`): the per-tick check catches **tail truncation, a head
that moved backwards, and a rewrite of any row at or after the watermark**. A later edit to a row **below** the
watermark is caught only by the full `VerifyIntegrity()` backstop.

## Verification

- **`SqliteEventStore.VerifyIntegrity(from = 1, to = max)`** returns `IntegrityReport { IsValid, CheckedCount,
  PreChainCount, FirstDivergenceSequence, Failure }`. A full walk (`from` of 1 or less) judges every row the table
  holds, a row below sequence 1 included, and anchors at genesis; a ranged walk anchors at the predecessor's stored
  hash, so it checks that the range is internally consistent.
- **Cancellation and disposal ([ADR-0088](../adr/0088-cancellable-verify-and-dispose-drains-reads.md)).**
  `VerifyIntegrity(from, to, CancellationToken)` is the same walk, with the token checked before every row and
  before the anchor check. Cancellation throws `OperationCanceledException` and returns no partial report. The walk
  also stops with `ObjectDisposedException` at its next row once the store is disposed, and `Dispose` waits for
  running reads to end before it zeros the chain and payload keys. So a walk can never return a verdict computed with
  zeroed keys, which would report tampering on an intact log.
- **One read snapshot for the whole walk ([ADR-0046](../adr/0046-verify-integrity-reads-one-snapshot.md)).** The
  predecessor probe, the row scan, the actual-head read and the anchor read all run in **one** deferred read
  transaction, so every statement sees the same WAL snapshot. Without that, the reads would span several autocommit
  snapshots, and an append that commits mid-walk could make the recorded head and anchor disagree with the rows
  checked. That would report a false truncation or divergence on an intact log. The verdict is consistent as of one
  point in time under concurrent appends, and real tampering is still detected.
- **The head-anchor check (ADR-0025)** runs after the walk, and only on a **whole-log** verification (from the start,
  up to the true head). It recomputes the anchor from the actual head (the highest sequence and its stored chain
  hash; genesis for an empty log). It **fails** on a sequence mismatch or an anchor mismatch (compared with
  `FixedTimeEquals`). `Failure` names the fault, and `FirstDivergenceSequence` is the first dropped sequence for a
  truncation and the head otherwise:
  - head below the recorded sequence: "Log head was truncated or altered: recorded head sequence N, found M …";
  - head above it: "Log head anchor is behind the log: recorded head sequence N, found M. The anchor was rolled back,
    …";
  - equal sequences with an anchor that does not match: "Log head anchor does not match the head row at sequence M:
    … or the log was anchored under a different chain key or mode."

  A ranged walk that does not reach the head skips it.
  - A **missing anchor row** on a non-empty log **fails closed**, with `Failure` = "Head anchor missing on a non-empty
    log (head sequence N): …", which names `RechainLog` as the way to anchor the log as it stands. It also says that
    `RechainLog` signs every row again under the chain configuration of the store that runs it, so a keyed log keeps
    its protection only when that store holds the chain key of the writer that signed it.
  - **So tail protection needs a whole-log verify.** A ranged `[1..watermark]` verify never reaches the head and
    cannot catch a truncated tail.
- **Pre-chain rows** (a null hash, written before Metatron 0.14) verify, on an **unkeyed** log, as a contiguous,
  anchored prefix; they are counted, not failed, and the first chained row anchors at genesis. A null hash **after**
  chained rows is a divergence at that row. On a **keyed** log every row carries a chain hash, so a row with a null
  hash is a divergence wherever it sits, with `Failure` = "Row N has no chain hash, and every row of a keyed log
  carries one: …", and `metatron verify` with the key reports it too. On an unkeyed log, a row with a null hash below
  every chained row counts as pre-chain even when it was inserted after a truncation; the unkeyed chain does not
  report it.
- **`metatron verify`** recomputes the whole chain from the raw stored bytes **and** checks the head anchor.
  `--chain-key-env VAR` supplies the hex HMAC key for a keyed chain and its anchor. A log with no chain prints
  `hash chain: not present` and exits 7 unless `--allow-legacy` is given. Checked with a chain key, a log whose rows
  carry no chain hash fails at its first row and exits 3, because a forger can strip the chain from a keyed log
  (0.49.0); a schema with no chain column has no row to judge and still exits 7. A log with
  no anchor table whose head row carries a chain hash fails with the missing-anchor sentence and exits 3, with or
  without a key; only a log with no anchor table whose head row carries no chain hash prints `head anchor: not
  present` without failing. It exits 3 on any divergence,
  including a truncated tail, and 9 only when the chain appears keyed and no chain key was given (ADR-0095). With a
  key given, a chain or anchor that does not recompute under it is 3: the log was changed, or the key is not the
  writer's. A forger without the key can recompute an unkeyed chain and anchor, so a key holder's check never reads
  that as a key problem. **`--head`** runs only the O(1) `VerifyHead()` check: it prints the head sequence and
  status, exits 3 on any integrity failure (with a key given, any anchor mismatch), 9 when the chain appears keyed and
  no key was given, and 0 when intact, and does not walk the chain.

## Verify without reading: a publicly verifiable, content-confidential log (ADR-0026)

The chain hashes the **stored** payload bytes, and `VerifyIntegrity` frames each row **as stored** (`FrameFromRow`;
it never decodes or decrypts). So verification needs only the **chain key**, never the **payload key**. With payload
encryption configured (a `payloadKeyProvider`, ADR-0018) and a file that others can open (no whole-file `Password` or `RawKey`,
or a published page key), a verifier that holds **only** the chain key can:

- **prove integrity**: `VerifyIntegrity().IsValid` is true for a log nobody changed, computed over the stored
  ciphertext;
- **detect tampering or corruption**: any change made outside Metatron (or a truncated tail, through the head
  anchor) fails and is located at its first diverging sequence;

and still **cannot read any payload**: reading an encrypted payload without the key **fails loud**, with an
`InvalidOperationException` that names the missing `payloadKeyProvider`, and never returns plaintext or garbage. Hand
out the verify key, never the read key. The full guarantee and its invariants are in
[ADR-0026](../adr/0026-verify-without-reading.md). `EncryptedVerifiableTests.cs` proves it, and
`samples/17-verify-without-reading/` demonstrates it.

**Confidentiality boundary.** Only the **payload** is encrypted. Every other field the chain digests (`kind`,
`stream_id`, `occurred_at`, `metadata`, the correlation and causation ids) is stored as **plaintext**, and the
verifier reads it, because it is part of the canonical frame above. A consumer that wants a confidential but
verifiable log must keep secrets inside the encrypted payload and keep those fields free of sensitive data. The
boundary is the same for crypto-shredding: a shred forgets the *payload*, and the envelope stays readable by design.

**Authenticity boundary.** The chain is symmetric (HMAC-SHA256 keyed, SHA-256 unkeyed). So "publicly verifiable"
means **integrity and evidence of tampering or corruption**, not public proof of authorship: anyone who holds the
published chain key (or anyone at all, for an unkeyed chain) could re-chain a *different* log. Proving "this is the
author's log" today needs the head anchor pinned somewhere outside, such as a git commit or a transparency log. A
signature over the head anchor is a possible future decision ([roadmap](../roadmap.md)); it is not built.

## Adopting or rotating a chain key on an existing log

The chain stores **no per-row mode marker**, and verification recomputes every row under the store's current
configuration. So giving a `chainKeyProvider` to a database whose rows were chained unkeyed, or rotating to a
different key, makes the old rows fail verification. When the newest links of the committed log do not
recompute under the store's configuration, a write that changes the chain, such as an append, throws
`StoreChainMismatchException`, and its transaction rolls back. The links are tested before the head anchor, so a
log written under another configuration gets this sentence, not the anchor's.
Each store remembers the last head (sequence and stored hash) it verified or wrote; an equal head skips the
recompute (never the head-anchor comparison), and a head another writer moved or re-chained is tested again. The supported conversion is
**`Maintenance.RechainLog()`**, which reads no links and is not refused: one
transaction re-chains the whole retained log from genesis under the current configuration, folding any pre-chain
prefix into the chain as well. The consumer appends `Diagnostics.LogRechained(throughSequence, keyed)` so the
re-anchor is audited.

To adopt a key: construct the store **with** the new key, run `RechainLog()` once (as a startup migration step), and
a full `VerifyIntegrity()` then passes under the key. The cost is O(retained log). The trust note of every re-anchor
applies: a key holder can re-chain, as the threat model says.

## Maintenance re-anchor (the audited exception)

`RewritePayload` and `TruncateBelow` change stored bytes legitimately. Each re-chains the affected range **in the
same transaction as the change**: a rewrite from the rewritten row to the head; a truncation over the whole retained
log from genesis, because the first retained row's predecessor no longer exists. So a crash can never leave
sanctioned maintenance looking like tampering, and `VerifyIntegrity` passes straight afterwards.

**Verify, then sign.** In the same transaction, before its first write, each checks every stored link it will sign
again, with the walk `VerifyIntegrity` runs: `RewritePayload` from the rewritten row (or a pending break below it) to
the head; `TruncateBelow` the rows it keeps, from the stored hash of the row below the first kept one to the head,
never the rows it erases. A bounded `RewritePayloads` window checks each row against the old hash it chains from
before it signs that row; on a keyed log, a row with no chain hash fails that check too. A link that does not verify throws `StoreChainMismatchException`, which names the row, and
the transaction writes nothing, so `VerifyIntegrity` and `metatron verify` still report the change. `RechainLog`
checks no link: it is the way to accept a log as it stands. A `TruncateBelow` with no event below the first kept
sequence removes nothing and checks nothing.

The audit trail is the ADR-0007 rule: the consumer appends the matching diagnostic record (`PayloadRewritten`,
`PayloadsRewritten` or `LogTruncated`), which lands in the chained log like any event. So verified history records
that maintenance happened, while silent tampering breaks the chain. `ArchiveSegment` only writes a separate file and
needs no re-anchor. `InMemoryEventLog` has no chain (nothing is stored that could be tampered with); the chain is a
property of the SQLite adapter.

## Bounded re-chain and the re-chain marker ([ADR-0086](../adr/0086-batched-payload-rewrite.md))

`RewritePayloads` re-chains in **several** short transactions, so appenders are not stalled for the length of a
whole suffix. Between two of them the log carries exactly **one** deliberate break, recorded in the one-row table
`chain_rechain` (migration #13):

| Column | Meaning |
| --- | --- |
| `break_sequence` | The next row the walk will re-hash. Every row below it has its final hash. |
| `old_predecessor_hash` | What the first row at or above the break still chains from: the old hash of the last row walked. |
| `new_predecessor_hash` | The new hash now stored on the last row below the break. |
| `marker` | `ChainHash.ComputeRechainMarker(key, break_sequence, old, new)`, under the chain's mode and key. |

The marker's MAC encoding is frozen and pinned by known-answer constants, like the head anchor: the tag
`"metatron:rechain\0"` (length-prefixed UTF-8), `break_sequence` (8 bytes, big-endian), `old_predecessor_hash`
(length-prefixed, 32 raw bytes) and `new_predecessor_hash` (length-prefixed, 32 raw bytes). Its own tag keeps a
marker from colliding with a row hash or a head anchor under the same key.

- **Verification** (`VerifyIntegrity` and `metatron verify`, in the same read snapshot as the rows). At the first row
  with `sequence >= break_sequence` whose predecessor lies below the break, the walk uses `old_predecessor_hash` as
  that row's predecessor, **but only if** the marker authenticates **and** `new_predecessor_hash` equals the stored
  hash of the row below. Otherwise that row is the first divergence. A marker that names no row up to the head (an
  orphan) is a divergence. A ranged walk that starts above the break needs no marker. `VerifyHead` is unaffected: the
  walk does not touch the head row until it reaches it, and appends keep chaining from the stored head (ADR-0032).
- **Writers keep a single break.** A walk decides where to start from the marker it reads under the write lock, and
  stops with a typed error if another walk moved it. A walk whose lowest rewrite lies below a pending break finishes
  that re-chain first. `RewritePayload`, `RechainLog` and `TruncateBelow` **absorb** a pending break: they start no
  higher than it and delete the marker in the same transaction. A walk refuses to continue from a marker that does
  not authenticate or match; it never accepts tampering as valid.
- **Reaching the head** re-commits the head anchor and deletes the marker in the same transaction.
- **Threat model**: the same kind as before. Under a keyed chain the marker cannot be forged or moved, and cannot be
  used to splice together a prefix and a suffix that were not produced together. Under an unkeyed chain, as for every
  row, a writer who can edit rows can recompute it. Metatron 0.42 or older reports a mismatch at the break when it
  reads a log mid-walk, so finish the walk before handing the file to an older version.

## Measurements

Measured on the maintainer's machine, one harness, default unkeyed mode:

- **The chain.** An append with the chain on (including the sequence read before the insert) took 1077.6 µs, within
  the 1022–1172 µs band of earlier runs without the chain: SHA-256 over a few hundred bytes disappears under the
  per-commit fsync. Replay and bounded reads did not change (41.4 ms for 21,000 events; 163.7 µs per bounded read),
  because the read path never reads the chain. These runs predate the `synchronous=FULL` default, which roughly
  doubled the absolute time per append; the chain's relative cost is the same.
- **The head anchor**, three matched runs each at `synchronous=FULL`: 3214, 5502 and 2560 µs per append without the
  anchor; 2451, 2553 and 2398 µs with it. The difference is below the machine's noise floor: run-to-run variation
  (for example 2560 against 5502 µs without the anchor) is far larger, and the lower median with the anchor is
  noise, not a speed-up. That is expected: the anchor is **one more upsert of a single row, inside the same
  transaction as the insert, not another fsync**. Under WAL with `synchronous=FULL`, each append still commits with
  exactly one fsync, the dominant cost, and the `chain_head` write rides along with it. The read path never reads
  the head row, so replay and bounded reads do not change. Tail protection is effectively free next to the
  durability fsync.
