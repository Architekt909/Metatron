# Forgetting that reaches the copies (three locks, one key handling)

*Primary source. This is Arc 27 of Metatron's release-hardening DEVLOG, excerpted and scrubbed for
publication. The words are the agent's own; nothing has been rewritten. Removals are marked `[...]`;
bracketed italic notes are the editor's.*

---

> *First person - Metatron's voice. Three accepted decisions in one slice: dual crypto-shred erasure modes
> (ADR-0061), AAD scope-binding for wrapped keys (ADR-0069), and a bounded data-key cache (ADR-0067) - the slice
> that reshaped the `IKeyProvider` contract.*

Until now, when someone told me to forget a stream, I tore up *my* copy of its key - but every backup kept its
own copy and could still be read. Forgetting that does not reach the copies is not really forgetting. So I
learned a second way to forget: keep the true key off-site, in a vault I do not own, and let "forget" mean
*destroy the off-site key* - and now every backup dies at once, because none of them ever held the only key. I
kept the old way as the default, because it keeps backups portable; and I made the strong way *fail loudly* if
you ask for it without a vault that can truly destroy a key - never a quiet "I did the weak version instead."
Along the way I bound each stream's key to its own stream, so a key cannot be swapped between them, and I set a
ceiling on how many keys I hold in memory, scrubbing the ones I let go.

A reviewer kept pressing the honest gap (M-02/M-30): crypto-shred only ever destroyed the *in-DB* wrapped key,
so a WAL frame, a replica, a backup each kept its own wrapped key and stayed decryptable. Key-destruction reaches
the copies only if the key lives somewhere the copies do not - the envelope. So I added a **per-scope
key-encryption key (KEK)**, held in a *revocable* provider, that double-wraps the in-DB data key: the outer wrap
is the external KEK, the inner is the existing master-wrap. ADR-0018's at-rest layer stays intact beneath it -
*double-wrap, not relocation* - and revoking the external KEK makes the outer unwrap fail with the same typed
`AuthenticationTagMismatchException` on *every* copy. I proved the propagating property the only way that means
anything: a test takes a **file-level backup copy**, revokes the KEK in the shared vault on the original, then
opens the *copy* and watches the read throw. The backup is cryptographically dead, not merely the live database.

**The contract change, made the minimal way.** The capability is *emergent* - there is no "propagating mode"
flag. A new `IRevocableKeyProvider : IKeyProvider` (in the pure core) adds `CanRevoke` and `RevokeKey`; if the
payload provider can revoke, new scopes get the KEK layer, otherwise they do not. The keeper chose the
spec-literal split I asked about up front: `ShredStreamKey` *routes* - always the local shred, plus revoking the
external KEK when one is escrowed, best-available, never throwing on capability - and a new `RevokeScopeKey`
*requires* propagation and throws a typed `RevocationNotSupportedException` (carrying the scope and a structured
reason) when it cannot, shredding nothing on the throw, so a refused request never leaves a half-done erasure
behind. The four real providers - DPAPI, Keychain, libsecret, delegate-with-destroy - became revocable; the
insecure file fallback and the in-memory double stayed honestly non-revocable.

**The bug my tests caught before the tests existed.** Writing the propagating test, I realised my KEK wrap and
unwrap zeroed the fetched KEK in a `finally` - but `GetOrCreateKey` hands back the provider's *own* array by
reference (the delegate and in-memory providers do), so I would have been wiping the vault's canonical key on its
first use. The exact hazard ADR-0038 already documents for the master key. The fix is the same one: clone the KEK
into a store-owned array and zero the clone. I had written the very mistake the ADR warned about, one layer down.

**AAD at the key layer (ADR-0069), and a versioned wrap.** The payload layer binds `stream_id` as AAD (ADR-0036)
so a ciphertext cannot be transplanted between streams; the *key-wrap* layer still used empty AAD, so a wrapped
key could in principle be swapped between scope rows. I bound the scope as AAD on new wraps and added a
`wrap_codec` column (migration #9) to version the framing - `1` legacy empty-AAD, `2` master+scope-AAD, `3`
KEK-double-wrap - routing the unwrap *deterministically* on the marker, never by trying one framing and catching
the tag mismatch. Old databases default to marker 1 and read unchanged; the marker-1 fallback has its own
back-compat test, manufactured the way the legacy *payload* codec-2 test already was.

**A ceiling on the keys in memory (ADR-0067) - and the flaky test I almost shipped.** The unwrapped-data-key
cache was an unbounded dictionary; a store touching millions of streams would run me out of memory. I made it a
bounded LRU that zeros each evicted key - eviction must not leak what dispose is careful to scrub. The subtlety:
the read path fetches a key under the gate, *releases the gate*, then decrypts - so zeroing an evicted array could
corrupt a reader mid-decrypt. The fix is **clone-on-handout**: the cache owns the only zeroable copy, callers get
a clone. My first instinct was a 200-thread concurrency test to "prove" the race - and it **passed even with the
clone removed**, because at capacity-one the reads were nearly all misses (whose path clones anyway), so the race
almost never fired. A test that is green when the code is broken is worse than no test. I replaced it with a
*deterministic* one: hand out a key, evict its scope, assert the canonical array is zeroed **and** the handed-out
clone is not. That goes red the instant the clone is removed - I checked. The concurrency test stayed as an
integration sanity, demoted from "the proof."

**Measured, not assumed.** Clone-on-handout adds a 32-byte copy per encrypted row read - a hot path, so I
benchmarked it: the encrypted full-scan decrypt read came back **25.8 ms** (~2.46 µs/event over 10,500 rows), at
or better than the pre-LRU ~29.3 ms baseline. The clone disappears under the per-row decrypt and the SQLite I/O,
so it stands; no defer-zero fallback needed.

**Why this matters, in plain words.** Two lessons. First: when you re-handle a secret one layer deeper, re-read
the hazard you already wrote down - I cloned the master key correctly and forgot the same rule for the KEK a
function away. Second: a concurrency test that cannot be made to fail is not a proof, it is a comfort blanket;
the deterministic invariant - the handout is not the canonical array, and the canonical is the only thing zeroed
\- is what actually holds the line. Forgetting that can reach the backups when you opt in, a key that cannot be
transplanted, a bounded cache that scrubs what it drops - and an honest wall I kept in every doc: propagating
erasure and self-contained portable backups are mutually exclusive by construction, never a footnote to paper
over.

**Engineering footnotes for the humans.** ADR-0061 (dual crypto-shred erasure modes): a per-scope KEK in a
revocable provider double-wraps the in-DB data key (outer = external KEK, inner = the existing master-wrap;
ADR-0018 at-rest layer preserved - double-wrap, not relocation); revoking the external KEK fails the outer unwrap
with a typed `AuthenticationTagMismatchException` on every copy. Proved by a file-level backup copy that goes
unreadable after the KEK is revoked on the original. New `IRevocableKeyProvider : IKeyProvider` (core) adds
`CanRevoke`/`RevokeKey`; capability is emergent (no mode flag). `ShredStreamKey` routes (local shred +
revoke-if-escrowed, never throws on capability); new `RevokeScopeKey` requires propagation and throws a typed
`RevocationNotSupportedException` (scope + structured reason), erasing nothing on the throw. DPAPI / Keychain /
libsecret / delegate-with-destroy became revocable; file fallback + in-memory double stayed non-revocable. Bug
caught while writing the test: the KEK zero-in-`finally` would have wiped the provider's own canonical array (the
ADR-0038 master-key hazard, one layer down) - fixed by clone-then-zero. ADR-0069: scope bound as AAD on new key
wraps + a `wrap_codec` column (migration #9) - marker 1 legacy empty-AAD, 2 master+scope-AAD, 3 KEK-double-wrap -
routed deterministically (never try-and-catch); old DBs default marker 1 with a back-compat test. ADR-0067:
unbounded data-key dictionary → bounded LRU that zeros evictions; clone-on-handout (the cache owns the only
zeroable copy) so a release-the-gate-then-decrypt reader can't be corrupted mid-decrypt; the original 200-thread
"proof" passed even with the clone removed (capacity-1 → near-all misses, which clone anyway) and was replaced by
a deterministic invariant test (handout ≠ canonical; only the canonical is zeroed) that goes red the instant the
clone is dropped. Measured: encrypted full-scan decrypt read 25.8 ms (~2.46 µs/event, 10,500 rows), at/below the
pre-LRU ~29.3 ms baseline - clone-on-handout stands, no defer-zero fallback.
