# The Chronicles of Metatron

> A rolling, plain-language record of what gets built here and why it matters - oldest entry
> first, newest at the bottom. One entry per implemented ADR (architecture decision record - the
> numbered documents under `docs/adr/` that capture each decision and its reasoning). Written for a
> technical reader who doesn't live in event-sourcing jargon: acronyms expanded, stakes explained. The
> deep WHY stays in each ADR; the precise WHAT/HOW stays in each spec. This file is the story.

---

## The foundation, drawn with a hard boundary - ADR-0001 (pre-release foundation)

**WHAT we did.** Defined Metatron as a *domain-agnostic* event-sourcing foundation: an append-only log
with fold/replay, an encrypted SQLite substrate, key handling, and a small set of common ports
(`IEventLog`/`IEventSink`, `IProjection` with replay-to-sequence, `IKeyProvider`, `IClock`,
`IIdGenerator`) - and **nothing about any consumer's domain**. Every event is an opaque `kind` string plus
opaque JSON `payload`; the meaning lives in the consumer, never in the kernel.

**WHY.** One product needed this plumbing and a second would need the identical thing. Rather than tangle it
into one product's logic or copy-paste it across two, it was isolated once as a clean, reusable layer with
a load-bearing governance boundary - the boundary that makes every later extraction cheap.

**WHAT IT ACHIEVES.** One event-sourcing engine written once, with replay-to-sequence exact by
construction - so consumers' versioning and drift handling ride on it for free. The permanent domain rules
trace here: a published `kind` is forever, an unknown `kind` reads back as `RawUnknownEvent` (never
throws), and the log has no update/delete path.

**NOW POSSIBLE.** Other in-house products adopt the foundation without reimplementing event
infrastructure; reuse is structural, not bolted on.

**GAME DEV.** The engine never needs to know what a "monster" is - a game stores `slime.spawned` as an
opaque kind, and the same kernel that backs an AI memory system backs the save file. One foundation, every genre.

**AI TOOLING.** A coding agent's action log ("file.edited", "command.ran") rides the same opaque
kind+payload as everything else; Metatron never learns what a "tool call" is, so the agent owns its schema
while inheriting append-only history and exact replay.

## The flight recorder is born: trace, serialization, and the replay oracle - ADR-0002 (pre-release foundation)

**WHAT we built.** Three of Metatron's signature assets, decided together. A human-greppable NDJSON
diagnostic trace (one event per line, post-redaction) runs alongside the canonical encrypted SQLite log.
Event polymorphism uses a stable `kind` string registry with a custom `System.Text.Json` converter rather
than framework type-discriminators - and any unknown `kind` reads back as a `RawUnknownEvent` that
preserves the original JSON, so the log is forward-compatible with events it has never seen. The async
sink is non-blocking and never throws. And the *replay oracle* asserts that a captured log folds to
identical deterministic state every time, with non-deterministic content (LLM output, wall-clock) explicitly excluded.

**WHY.** A solo-built project with no separate QA needs bugs to be traceable long after they happen.
The deterministic control/projection layer is analyzable in a way LLM content never is; tracing plus
replay turn that layer into an inspectable, testable foundation with no silent failures - degradations and
validations are themselves recorded as first-class events.

**WHAT IT ACHIEVES.** Every bug becomes an artifact you can grep and diff; projections are replay-asserted
rather than trusted; and forward-compatible serialization means Metatron never has to learn a consumer's
event types. Stability becomes verifiable instead of folklore.

**NOW POSSIBLE.** Consumers inherit tracing and a regression oracle for their control layer at no extra
cost - the seed that ADR-0019 would later grow into a public testing API.

**GAME DEV.** A tester reports a battle that ended wrong; you `grep` the NDJSON trace for that session,
diff it against a known-good run, and the replay oracle pins the exact event where state diverged - the
end of "can't reproduce."

**AI TOOLING.** When an agent run goes sideways, the NDJSON trace is the flight-recorder transcript you
grep and diff, and the replay oracle turns "the agent behaved differently after a refactor" into a failing
test instead of a mystery.

## Out of its host, into its own repo - ADR-0003, shipped in 0.1.0

**WHAT we built.** Metatron extracted from inside its original host solution into its own private git repository
and published as three versioned NuGet packages on a private feed: `Metatron` (ports, serialization,
projections), `Metatron.Sqlite` (the encrypted WAL adapter, key provider, migrations), and
`Metatron.Testing` (in-memory doubles). Versioning starts at `0.1.0` on the 0.x line, and a one-command
publish script (the maintainer's) does a bump-aware `dotnet pack -c Release` and push.

**WHY.** ADR-0001 had bet Metatron would only ever serve its original host, deferring extraction. That
premise died as several consumers became real or imminent, and every consumer that coupled to Metatron
while it was still fused inside the host made extraction more expensive. The cheapest moment to cut the
clean boundary was now.

**WHAT IT ACHIEVES.** The clean-boundary promise of ADR-0001 is cashed in: multiple consumers pin and
upgrade independently, on their own schedules, with no monorepo complexity, no submodule dance, and no
copy-paste drift. Metatron gets its own tests and its own platform matrix.

**NOW POSSIBLE.** Each downstream consumer adopts a versioned, pinned package and rips out its bespoke
event-sourcing on its own timeline.

**GAME DEV.** A game pins `Metatron 0.4.0` and upgrades when it chooses - a kernel bug fix is an ordinary
version bump, not a mid-development engine rewrite forced on the whole project.

**AI TOOLING.** A fleet of agent tools - a memory server, an orchestrator, an audit viewer - each pin and
upgrade their own Metatron version independently, with no monorepo lockstep and no copy-pasted event
plumbing drifting apart between them.

## Keeping the name, hardening the supply chain - ADR-0004, shipped from 0.1.0

**WHAT we built.** A defense against *dependency confusion* - when a package name resolves to the wrong
source. Every consumer's `nuget.config` uses `packageSourceMapping` to pin the internal package IDs to
the private feed by *exact* pattern (not a `Metatron*` prefix), routing everything else to nuget.org. The
authentication token lives only in user-level config or an environment variable, never in a committed
file. (ADR-0021 later superseded the *name* half of this decision for the public launch, but the
supply-chain defense still stands, now guarding the `Metatron*` IDs.)

**WHY.** During the extraction, a naive restore resolved the wrong package: an unrelated public
`Chronicle` on nuget.org shadowed the private one. That is dependency confusion - whether by accidental
name clash or deliberate attack - and exact-id mappings shut both doors, while keeping the clean,
company-agnostic name chosen back in ADR-0001.

**WHAT IT ACHIEVES.** Restores become deterministic and supply-chain-hardened: neither an accidental
public clash nor a malicious public upload can shadow an internal package, and the mapping is a template
copied into every consumer repo.

**NOW POSSIBLE.** Consumers pin internal packages with confidence, with a documented cache-eviction step
for the rare case a wrong version was cached before re-restoring.

**GAME DEV.** Your build can't be hijacked by a same-named public package - exact-id source mapping
guarantees the `Metatron` you restore is the one you vetted, so a CI machine never bakes a stranger's code
into your game.

**AI TOOLING.** For an agent that executes code and touches secrets, a poisoned dependency is a worst
case - exact-id package pinning is the supply-chain guard that keeps the very library recording the audit
trail trustworthy.

## Reading one stream, and just the tail - ADR-0005, shipped in 0.2.0

**WHAT we built.** Two reads added to `IEventLog`: `ReadStream(streamId, afterSequence = 0)` returns one
stream's events in order (backed by the existing `ix_events_stream(stream_id, sequence)` index), and
`ReadLatest(count)` returns the last N events by sequence. Both land identically in the SQLite store and
the in-memory test double, so the two stay swappable.

**WHY.** The first external consumer needed stream-scoped reads (one entity's history per stream) and a
bounded tail read (an activity log) - and a naive full scan would regress the tail read.
Both are domain-agnostic: by the foundation litmus, any event-sourced consumer wants them, so they belong
in the kernel. This was the first consumer-driven Metatron change, validating the
ADR→spec→impl→publish loop end to end.

**WHAT IT ACHIEVES.** Stream reads and bounded tail reads become first-class and indexed for every future
consumer, and Metatron's read surface grows only where all consumers genuinely need it.

**NOW POSSIBLE.** Any consumer can pull a single stream's history or a bounded tail without a full-log
scan, and that first consumer adopts without shimming reads on its own side.

**GAME DEV.** "Show this one hero's whole history" is `ReadStream(sessionId)`; "show the last twenty
things that happened" is `ReadLatest(20)` - per-character timelines and a scrolling combat log without
ever scanning the entire save.

**AI TOOLING.** An agent dashboard reads exactly one run's stream, or tails the latest N actions for a
live activity feed - indexed, bounded reads instead of re-scanning the whole log on every refresh.

## Safe concurrent writes, named at last - ADR-0006, shipped in 0.3.0

**WHAT we built.** `SynchronizedEventWriter`, a pure-core decorator that wraps any `IEventWriter` and
serializes `Append` calls under a single lock, preserving the synchronous, may-throw contract (failures
propagate; it does not swallow them like the async sink does). It completes the writer trio and names each
mode's job: the raw single-writer store (fast, not thread-safe), the synchronized writer (concurrent-safe,
throws on failure), and the async fire-and-forget channel sink (non-blocking).

**WHY.** When a consumer adopted Metatron it had several concurrent writers - a tick thread, background
tasks, UI circuits, seeders - over a single not-thread-safe connection, so it hand-rolled a process-wide
lock in its adapter. That lock is describable with only event/log nouns, so by the foundation litmus it
belongs in Metatron; otherwise the next consumer would reinvent it.

**WHAT IT ACHIEVES.** Any consumer with concurrent writers gets safe serialized append for free, and the
"a single not-thread-safe connection needs serialization" invariant becomes a named, documented, testable
type rather than tribal knowledge re-derived per project.

**NOW POSSIBLE.** New consumers stop hand-rolling locks, and the writer topology - three modes, each with
a documented "when to use" - is explicit.

**GAME DEV.** A real-time game with a physics thread, an input thread, and an autosave task can all append
events safely through one wrapped writer - no hand-rolled lock, no torn writes to the save file.

**AI TOOLING.** A multi-tool agent firing parallel actions - several tool calls in flight at once -
records them through one synchronized writer, so concurrent steps never interleave or corrupt the audit log.

## Bounding a log that never deletes: storage lifecycle - ADR-0007, shipped in 0.4.0

**WHAT we built.** Six storage-lifecycle primitives behind clean ports, so an append-only log can be kept
small without breaking replay. Payloads compress through an `IPayloadCodec` (the shipped
`ZstdPayloadCodec` gives ~5–10× on JSON text), each row stamped with the codec that wrote it so old and
new rows stay readable and codecs stay swappable. Projection snapshots (`ISnapshotStore` + `ISnapshotable`)
let a rebuild resume from the newest covering snapshot instead of folding from zero. And a guarded
maintenance door (`ICompactionMaintenance`) adds `RewritePayload`, `TruncateBelow`, `ArchiveSegment` (a
contiguous range written to a zstd-compressed NDJSON sidecar), `GetStorageStats`/`GetStreamSizes`, and
`Reclaim` (VACUUM + WAL truncate). The everyday append/read ports are untouched; maintenance is reached
only via `SqliteEventStore.Maintenance`.

**WHY.** An unbounded append-only log grows forever - large on disk, slow to start because every
projection refolds from sequence 0. A consumer needed to bound that growth without reaching into storage
internals, and the patterns are domain-agnostic (Kafka log compaction, EventStoreDB scavenge). By the
foundation litmus, the *mechanism and its guards* belong in Metatron; the *policy* (when and what to
compact, snapshot, expire) belongs to the consumer.

**WHAT IT ACHIEVES.** Growth is bounded without violating replay correctness, and slow startup on huge
logs is fixed by replay-from-snapshot. The one immutability relaxation is cordoned and observable - every
maintenance action emits a first-class event (`PayloadRewritten`, `LogTruncated`, `SnapshotTaken`,
`SegmentArchived`) - and kept honest by a committed snapshot+truncate replay golden. `TruncateBelow`
refuses unless the covered watermark proves a snapshot stands behind the deleted range.

**NOW POSSIBLE.** A consumer can implement any retention policy - compression triggers, snapshot cadence,
archival windows - entirely through domain-agnostic ports, and grow from a small test log to a massive
production one without architectural rework.

**GAME DEV.** A long campaign's save stays small: old turns compress ~5–10×, a snapshot makes a 50-hour
playthrough load instantly instead of replaying from turn one, and finished chapters archive to a cold
sidecar file while the live save stays lean.

**AI TOOLING.** A long-running agent's event log never grows unbounded - snapshot the projection,
truncate below the watermark, archive cold history to NDJSON+zstd, and reclaim the disk, all without
breaking exact replay of everything that remains.

## Catch-up pump + checkpoint store - ADR-0008, shipped in 0.5.0

**WHAT we built.** Two small pieces that work together. A *checkpoint store* is a saved bookmark:
for each read model (a "projection" - a view computed by folding the event log, like a running
total computed from a list of transactions), it remembers the position of the last event that view
has already absorbed. The *catch-up pump* is the loop that uses the bookmark: read a bounded page
of events past it, fold them into the view, move the bookmark, repeat until caught up. The bookmark
lives in the same encrypted SQLite database as the log itself (a new `checkpoints` table), with an
in-memory version for tests.

**WHY.** Every program built on Metatron needs exactly this loop, and until now each one wrote its
own: one consumer had a clean version, another refolded its entire history on every startup, a third
had yet another variant. Re-reading an ever-growing log from the beginning at every launch is the
classic event-sourcing pain - startup time grows forever with the log.

**WHAT IT ACHIEVES.** Startup cost stops growing with history: a view resumes from its bookmark and
only reads what's new. The loop is crash-safe by construction - the bookmark only advances after a
page is fully applied, so pulling the plug at any moment never corrupts a view; it just re-reads at
most one page. Memory stays bounded no matter how big the log is, because events are read in fixed-
size pages. A property-based test hammers this with random logs, page sizes, and simulated crashes
at random points, proving every event is folded exactly once.

**NOW POSSIBLE.** Consumers can delete their hand-rolled catch-up loops and checkpoint tables and
get resume-after-restart from the library. Paired with snapshots (shipped earlier, ADR-0007), a
projection can now restore a saved state, then pump just the tail - full fast-start. And the pump is
the ready-made attachment point for the upcoming change notifier (ADR-0015): "something new was
appended" will be able to trigger "pump to head", giving always-current views with no polling.

**GAME DEV.** On-screen views - score, inventory, a threat meter - resume from a saved bookmark instead
of refolding the whole match every frame; pull the plug mid-battle and the view re-reads at most one page
on restart, never a torn HUD.

**AI TOOLING.** An MCP server's read views catch up from a checkpoint after a restart - reading only
what's new instead of refolding the entire history on every launch, so startup time stops growing with the log.

## Time-travel: rebuild any view as of any past moment - ADR-0009, shipped in 0.6.0

**WHAT we built.** One call - `RebuildTo(view, sequence)` - that reconstructs a read model's exact
state as of any past point in the log, plus an "ephemeral" variant that spins up a throwaway copy
of a view at sequence N, hands it back, and lets it be discarded after reading. The call picks the
fastest correct route on its own: start from a saved snapshot if a suitable one exists, otherwise
refold from the beginning. And it has a safety catch: if old events were deliberately pruned away
(to reclaim space) and no snapshot covers the gap, it refuses with a clear error instead of quietly
returning a state with history missing.

**WHY.** "Show me what things looked like at point X" is a flagship feature of two consumers -
point-in-time history queries in one, as-of snapshots in another - and each had re-implemented
the same fold-to-a-sequence routine, including its own version of the pruning safety check. The
engine always guaranteed the math (replaying to a sequence is exact, by design since day one); it
just made every consumer wire the convenience themselves.

**WHAT IT ACHIEVES.** The library's deepest guarantee becomes a usable one-liner. The dangerous
edge case - time-traveling across deliberately deleted history - is now caught in one audited place
rather than depending on each consumer remembering it. A randomized property test proves the state
at N always equals folding events 1 through N, whichever route was taken, and a committed golden
fixture pins the behavior against drift.

**NOW POSSIBLE.** Consumers can delete their hand-rolled point-in-time fold logic and as-of snapshot
scaffolding - both become thin wrappers. For the eventual public audience,
this is the three-line demo: append events, ask for the state as of yesterday, get it exactly.

**GAME DEV.** A built-in replay and rewind: reconstruct the exact board state at turn 47 to power an
instant-replay camera, an "undo," or a spectator scrubber - one call, guaranteed identical to having
played it forward.

**AI TOOLING.** "Show me what the agent's memory looked like right before it made that decision" is
`RebuildTo(view, sequence)` - point-in-time debugging of an agent's state at any past step.

## Old events stay readable forever: upcasting - ADR-0010, shipped in 0.7.0

**WHAT we built.** A paved road for evolving the *shape* of events without ever breaking old data.
Metatron's serializer maps each stored event to a code type via a stable "kind" string (think of
it as the event's permanent species name). Now the registry can also hold *revisions* - the
historical shapes a kind used to have - and *upcasters*: small pure functions that upgrade an old
shape to the next one ("version 1 had no Author field; fill in 'unknown'"). When an old event is
read, it's automatically passed through the chain of upcasters, oldest shape to newest, so the
application only ever sees the current shape. Plus a test helper: commit a corpus of real old
payloads next to your tests, and it verifies every one still reads correctly - reporting every
breakage at once, not just the first.

**WHY.** Software changes; recorded history must not. When an event needs a new field, the events
already written stay exactly as they were - that's the whole point of an append-only log. The
industry's #1 event-sourcing complaint is exactly this tension. Our consumers were already living
it: one consumer had built an entire private upcasting system, and another was improvising with version
suffixes and manual handling.

**WHAT IT ACHIEVES.** Evolution becomes routine instead of risky. Old payloads written years ago
keep deserializing - now arriving in today's shape, automatically. The mechanism refuses broken
configurations up front (two converters from the same shape, conversion cycles) rather than looping
or guessing at read time. Events of kinds that never evolved pay nothing. And unknown kinds still
fall back to a lossless raw form, so the log remains forward-compatible with events it has never
seen.

**NOW POSSIBLE.** A consumer can delete its entire hand-built registry system - the method names
were kept identical (`RegisterCurrent`, `RegisterRevision`, `RegisterUpcaster`) so the migration is
mechanical. Another can formalize its versioned `kind` suffixes whenever convenient. And every future shape change
across all consumers is a few lines: register the old shape, write one converter, commit a fixture.

**GAME DEV.** Ship a patch that adds a "stamina" field to the `hero.acted` event and v1.0 saves still
load - automatically upgraded to the v1.1 shape on read - so a year-old save never breaks on a new build.

**AI TOOLING.** When an agent's event schema evolves (a tool gains a parameter), historical runs recorded
under the old shape still replay - upcasters upgrade them on read, so the audit trail survives every refactor.

## Every event can say what caused it - ADR-0011, shipped in 0.8.0

**WHAT we built.** Three optional fields on every event's envelope (the bookkeeping wrapper around
each recorded event): a *correlation id* ("which request, run, or session does this belong to"), a
*causation id* ("which earlier event directly triggered this one"), and an opaque *metadata* slot -
a free-form JSON note the library stores verbatim and never reads. All three are nullable: events
that don't use them cost nothing extra, old database rows simply read back as empty, and old trace
files parse unchanged because absent fields mean "not stamped".

**WHY.** Until now the envelope couldn't answer "what caused this event?" - and the workaround was
painful to watch. A consumer had built an entire sidecar table next to Metatron's log just to store
these two ids, which forced it into a dual-connection writer wrapped in locks and a hand-maintained
count of Metatron's database migrations that had to be bumped by hand on every Metatron upgrade -
the most fragile code in any consumer, existing only because the envelope lacked two nullable
strings. Every mainstream event-sourcing library carries these fields; for agent tooling they ARE
the product: "trace everything this agent run caused."

**WHAT IT ACHIEVES.** Causality becomes first-class data that travels with the event - through the
encrypted database, the in-memory test double, and the diagnostic trace format, all verified to
round-trip byte-for-byte. Backward compatibility is total and tested: a trace line written before
this change re-serializes byte-identically, and database rows from older versions read back with
empty metadata rather than errors.

**NOW POSSIBLE.** That consumer can delete its sidecar table, its dual-connection lock-wrapped
writer, and its hand-tracked migration count - its most error-prone scaffolding, gone. Any consumer
can now ask "show me everything correlated to run X" by folding a projection over the envelope
fields. And the upcoming tamper-evident hash chain (ADR-0017) will seal these fields into its
canonical encoding from day one.

**GAME DEV.** Every event can name what triggered it - this `slime.died` was caused by that
`hero.acted` - so you can render a full causal chain ("how did that combo happen?") or attribute a score
swing to a single input.

**AI TOOLING.** "Trace everything this agent run caused" becomes one fold over correlation and causation
ids - the exact agent-observability selling point: which request spawned which tool call spawned which
file edit.

## The store became safe to use from anywhere - ADR-0012, shipped in 0.9.0

**WHAT we built.** The SQLite-backed event store is now thread-safe, intrinsically. Writes go
through one internal queue (a lock around the single writer connection - SQLite only allows one
writer at a time anyway), and every read opens its own lightweight connection, so readers run *at
the same time* as the writer without blocking it, courtesy of SQLite's write-ahead-log mode. The
append also got cleaner: the database now hands back the new event's position directly from the
insert statement (`RETURNING`), removing the fragile "ask the connection what it last inserted"
step that was the original reason the store demanded a single caller.

**WHY.** The store used to carry a warning label: "not thread-safe - you guarantee one caller at a
time." Two consumers independently built the same workaround - one wrapped the entire store in
a single big lock, the other lock-wrapped store-plus-sidecar -
which meant readers needlessly waited for writers and every new consumer rediscovered the trap.
Two identical reinventions are the API's way of saying something is missing.

**WHAT IT ACHIEVES.** Per the house measurement-first rule, the change landed only after before/
after numbers proved no slowdown - and it came out *faster* on every path measured: appends ~1153 →
~1026 microseconds, a full 11,000-event replay 23.9 → 16.9 milliseconds, small bounded reads 210 →
167 microseconds per read. Correctness is locked in by a deterministic concurrency test suite:
parallel unlocked appends never lose or tear an event, and a reader running mid-write always sees
a clean, gapless prefix of the log - never a half-written state.

**NOW POSSIBLE.** One consumer deletes its whole-store lock wrapper; another's wrapper shrinks to
its genuinely own concerns. A program can serve reads (say, an MCP server answering queries) while
events stream in, with zero coordination code. One honest caveat is documented: purely in-memory
databases (`:memory:`) still serialize reads with writes, because each new connection to an
in-memory database would see a separate empty database.

**GAME DEV.** The render thread reads game state while the simulation thread writes the next turn - no
blocking, no coordination code - so the game can draw the last frame while computing the next.

**AI TOOLING.** An MCP server answers queries (reads) while events stream in (writes) at the same time,
with zero locking glue - serve the dashboard while the agent keeps acting.

## "Append only if nothing changed since I looked" - ADR-0013, shipped in 0.10.0

**WHAT we built.** Optimistic concurrency control for writes. Every stream (a named sub-sequence of
the log, like one conversation or one document's history) now has a *version* - simply the count of
its events. A new append variant says: "add this event only if stream X is still at version N." If
another writer slipped in first, the call fails with a precise `ConcurrencyException` (carrying the
stream, the version you expected, and the version found) and changes nothing at all - the check and
the insert happen as one atomic database transaction. Expecting version 0 means "this stream must
not exist yet," which makes first-write-wins claims trivial. A cheap version-lookup read rounds out
the pattern.

**WHY.** Two writers updating one stream based on stale reads silently interleave - the classic
lost-update problem. Until now Metatron's only answer was "serialize everything" (one writer at a
time), which is correct but coarse: it punishes all streams for contention on one. Every credible
event-sourcing library treats per-stream optimistic concurrency as foundational, and it was already
on the deferred list from an earlier slice.

**WHAT IT ACHIEVES.** Conflicts become precise, local, and recoverable: the caller reloads fresh
state and retries just the affected stream, while unrelated streams flow freely. A randomized test
proves the core guarantee: no matter how many writers collide at the same expected version, exactly
one wins. Plain appends are untouched - measured at parity - and the guarded variant's extra cost
(~0.6 ms for the check-and-insert round trip) is paid only by calls that ask for the guarantee.

**NOW POSSIBLE.** Multi-writer consumers can drop "one big lock" architectures for per-stream
conflict handling. Deliberately NOT included (by design, per the roadmap's exclusion list): no
aggregate framework, no automatic retries, no command pipeline - consumers own their retry policy.
This is as close to domain territory as the kernel will ever go.

**GAME DEV.** In a turn-arbitrated or multiplayer game, "apply this move only if the match is still at
turn N" rejects a stale or double-submitted move with a precise conflict instead of silently corrupting
the board.

**AI TOOLING.** Two agents - or two retries of one agent - racing to append to the same run stream:
expected-version append guarantees exactly one wins, with a precise `ConcurrencyException` the caller can
reload and retry on.

## Encryption keys on every desktop platform - ADR-0014, shipped in 0.11.0

**WHAT we built.** Metatron encrypts its database, and the encryption key has to live somewhere
safer than a plain file. Until now the only safe home was Windows-specific (DPAPI, the Windows
data-protection service). This slice adds three more key providers: one backed by the macOS
*Keychain*, one backed by the Linux *Secret Service* (the keyring used by GNOME/KDE, via
libsecret), and - for containers and CI machines that have no OS keystore at all - a fallback
whose name shouts its trade-off: `UnprotectedFileKeyProvider`, raw bytes on disk, impossible to
pick by accident. All four share one contract: first request invents a fresh random key, every
later request returns exactly that key, and if the OS keystore is locked or missing the provider
*fails closed* - it throws rather than quietly storing your key somewhere weaker.

**WHY.** "Encrypted, embedded event store" was only true on Windows - flagged in the roadmap as
the single biggest open-source blocker in the code. A macOS or Linux developer simply could not
use Metatron's encryption.

**WHAT IT ACHIEVES.** The encryption headline becomes true on every desktop platform. Honesty
matters here, so the spec labels exactly what was verified and how: the contract and the fallback
provider are fully test-verified on this machine; the Apple and GNOME API signatures were verified
against their official documentation; but the Keychain/Secret Service code paths cannot *execute*
on a Windows development box - so the spec carries an explicit, owner-approved checklist of manual
verification steps to run once on a real Mac and a real Linux box, and until then those two
providers were labeled "runtime unverified on their target OS". No fabricated test claims.
**Update (2026-06-14):** that checklist has since been executed on real macOS and Linux hardware -
both providers and their fail-closed paths are now runtime-verified (see
`docs/specs/metatron-key-providers.md`; closed #14).

**NOW POSSIBLE.** A future macOS or Linux consumer - or an open-source evaluator - gets encrypted-
at-rest Metatron with OS-protected keys out of the box. Containers get an explicit, eyes-open
fallback instead of an improvised one.

**GAME DEV.** A game ships on Windows, Mac, and Linux and gets OS-protected save encryption on each -
DPAPI, Keychain, Secret Service - or an explicit file fallback where there's no keystore, so encrypted
saves aren't a Windows-only luxury.

**AI TOOLING.** An agent's encrypted audit log gets its key from the OS keystore on whatever box it
runs - a developer's Mac, a Linux CI runner, or a container with the eyes-open file fallback - so
"encrypted at rest" holds everywhere the agent runs.

## Views that update themselves: the change signal - ADR-0015, shipped in 0.12.0

**WHAT we built.** A tiny in-process doorbell. Every write path can now be handed a *notifier*;
after each event is safely on disk, the notifier announces one number - "the log now reaches
position N". Subscribers (typically the catch-up pump from ADR-0008) react by reading whatever
they haven't seen. The shipped implementation is deliberately hostile-proof: announcing costs the
writer almost nothing (an atomic max plus a wake-up - no locks), bursts collapse into a single
"latest position" delivery, and a subscriber that throws or hangs can degrade *notification
delivery* but can never block, slow, or fail an append. That last claim isn't just design talk -
it was measured: appends with a deliberately slow subscriber attached ran at the same speed as
appends with no notifier at all.

**WHY.** Code that wanted to react to new events had two bad options: poll in a loop ("anything
new yet?") or rebuild only at startup. Our consumers are MCP (Model Context Protocol) servers that
capture events while serving reads - their views went stale between polls. Every mainstream
event-sourcing tool has a subscription story; Metatron's answer is deliberately the smallest one
that removes polling, because the full version (networked, durable, cross-process subscriptions)
is server-product territory the roadmap explicitly excludes.

**WHAT IT ACHIEVES.** Combined with the catch-up pump, this completes the "projections that keep
themselves up to date" story: append → doorbell → pump reads the new tail → view current. One
line of wiring, no poll loops, no stale reads. The signal carries only a position - never event
data - so there's no second delivery channel that could drift from the log.

**NOW POSSIBLE.** An MCP server's read views update the moment an event lands. And when someone
asks "why not full subscriptions?", the ADR is the recorded answer: this is an embedded kernel;
notifier + pump compose into catch-up, and anything bigger belongs above the library.

**GAME DEV.** When an event lands, a doorbell wakes the HUD to redraw - no polling loop burning frames
asking "anything new yet?" - and a slow UI handler can never stall, slow, or fail the game's writes.

**AI TOOLING.** An MCP server's read views update the instant an event is appended - append → doorbell →
pump → view current - so an agent dashboard stays live without a poll loop.

## A front door: README, runnable tour, and the `metatron` CLI - ADR-0016, shipped in 0.13.0

**WHAT we built.** Three things a newcomer touches in their first five minutes. A public-facing
README that says what Metatron is in one sentence and shows working code in twenty lines. A
runnable quickstart sample (`samples/Metatron.Quickstart`) that tours the whole library - append,
fold, time-travel, snapshots, self-updating views, the trace format - against a real encrypted
database, and *compiles clean in every build* so it can never silently rot. And a fourth package:
`Metatron.Tool`, a command-line inspector installed as `metatron`, with four read-only verbs -
`inspect` (list events), `stats` (sizes and counts), `export` (dump the NDJSON trace), and
`verify` (structural integrity checks: no holes in the log, no duplicate ids, every payload
decodes - with cryptographic verification arriving when the hash chain lands in ADR-0017).

**WHY.** Metatron's documentation was excellent for its maintainers and nonexistent for a
stranger - and because the log lives in an *encrypted* file, a curious developer couldn't even
peek inside one without writing code. Adoption is decided in the first five minutes.

**WHAT IT ACHIEVES.** The CLI is read-only *by construction*, not by promise: it never even
constructs the store class (whose startup applies schema migrations - a write), opens databases in
SQLite's read-only mode, and treats a missing file as an error rather than creating one. It opens
any schema age, decodes compressed payloads exactly like a real reader, and is covered by an
integration test that drives every verb against a real encrypted database - including punching a
hole mid-log with raw SQL and confirming `verify` catches it.

**NOW POSSIBLE.** Anyone can crack open an encrypted Metatron database from the terminal -
including us, today, against any consumer's database when something looks odd. The quickstart
doubles as living documentation. And the repo now publishes four packages in lockstep; the publish
scripts, solution, and house contract were all updated to match.

**GAME DEV.** A game developer evaluating the engine can `metatron inspect` a save file from the terminal
to see exactly what events it holds - the encrypted log is openable and auditable, not a black box.

**AI TOOLING.** When an agent's behavior looks wrong, `metatron inspect`/`verify` cracks open its audit
database from the command line - read-only by construction - to see and integrity-check exactly what it
recorded.

## The log can now prove it wasn't touched - ADR-0017, shipped in 0.14.0

**WHAT we built.** Every event row now also stores a *chain hash*: a cryptographic digest of that
row's contents combined with the previous row's hash - the same linking idea that makes a
blockchain tamper-evident, with none of the distributed-consensus baggage. Change any stored byte
of any event - payload, timestamp, metadata - or delete a row, and every hash from that point
forward stops matching. `VerifyIntegrity()` walks the chain and names the exact first divergent
sequence; the `metatron verify` command does the same from the terminal, fulfilling the promise
made when the CLI shipped. The chain is always on: keyed with a secret (HMAC, via the key
providers from ADR-0014) when you supply one - the recommended posture - or unkeyed otherwise,
with the difference documented honestly: without a key, someone who can write rows can also
recompute hashes; with one, they can't.

**WHY.** Metatron's append-only rule was enforced by API discipline; nothing *proved* after the
fact that a file wasn't altered out-of-band - a different tool, a hex editor, an actor with disk
access. For the audience this library is aimed at - AI-agent audit trails - a log whose integrity
can be checked after the fact is worth more than one that is only trusted. (It is a mechanism, not
a compliance guarantee; see `SECURITY.md`.)

**WHAT IT ACHIEVES.** The hard design problem was legitimate maintenance: compaction rewrites
payloads and scavenging deletes old events - both *sanctioned* mutations. Each now re-computes the
affected hashes inside the same database transaction as the mutation, so sanctioned maintenance
verifies clean while unsanctioned edits - even ones made *after* maintenance - are still caught.
A subtle future-proofing choice: the chain hashes payloads *as stored* (compressed/encrypted
bytes), so when crypto-shredding (ADR-0018) destroys a payload's plaintext forever, the chain over
the remaining ciphertext still verifies. The exact byte layout is frozen by committed known-answer
constants - any accidental drift in the encoding fails the build. And it's free: appends with the
chain on measured indistinguishable from before (~1.1 ms, dominated by disk flush).

**NOW POSSIBLE.** An auditor - or a test - gets a one-command answer to "was this history
altered?". Old databases adopt seamlessly: rows from before the chain verify as an anchored
prefix. This is the open-source launch headline the roadmap planned.

**GAME DEV.** A save (or a posted speedrun log) edited with a hex editor fails `VerifyIntegrity()` -
alter one byte and the chain breaks at the exact event. That catches a careless edit, not a cheat: a
player can re-chain an edited save so it verifies, because an unkeyed chain needs no key and a keyed one
keeps its key on the player's machine.

**AI TOOLING.** An audit trail of everything your agent did whose integrity can be checked: with a keyed
chain, an edit made after the fact by anyone without the chain key is detected. It shows integrity, not
authorship, and it is not a compliance guarantee.

## Forgetting, without breaking the record - ADR-0018, shipped in 0.15.0

**WHAT we built.** Crypto-shredding: a way to permanently forget one stream's contents while the
append-only log - and its tamper-evident chain - stay perfectly intact. Switch it on by handing
the store a key provider, and every event's payload is encrypted with a key specific to its stream
(AES-GCM); those per-stream keys are themselves encrypted under a master key and stored in a small
table beside the log - never in the log itself. To forget a stream, call `ShredStreamKey`: the
stream's key is destroyed (a tombstone remains, so "deliberately destroyed" is distinguishable
from "never existed"). The encrypted bytes stay where they are - but their meaning is gone
forever. Reading them afterward returns one documented marker value, never garbage; the envelope
around them (what stream, what kind, when) stays readable, so the log's structure survives.

**WHY.** The append-only paradox: the log never deletes, but the real world demands forgetting -
the right to erasure, and our own products' erasure features. The previous options were
all-or-nothing whole-database encryption or event-by-event payload rewriting. The industry answer
is exactly this: encrypt per scope, destroy the key to forget the scope.

**WHAT IT ACHIEVES.** Forgetting becomes precise, auditable, and safe: appends to a forgotten
stream are refused (a forgotten stream must not quietly collect new secrets), a wrong master key
fails with an authentication error rather than producing garbage, and - because last slice's hash
chain deliberately covers payloads *as stored* - shredding provably never breaks integrity
verification (tested). Replay over a shredded stream stays deterministic for projections that
tolerate the marker, proven by the new oracle case. Measured cost: encryption is invisible on
appends (~1.08 ms, same as plain) and adds about a microsecond per event on reads, with keys
unwrapped once per stream, not once per row.

**NOW POSSIBLE.** A consumer's erasure feature gets a principled substrate. The agent-audit use now has
three mechanisms: encrypt payloads, forget selectively, detect tampering. They are mechanisms, not a
finished security story; `SECURITY.md` states their limits. One
caveat carried verbatim from the decision record: European data-protection guidance (EDPB 2025)
says encrypted personal data is still personal data - so this ships as defense-in-depth with
payload rewriting as the hard-delete companion, and Metatron never claims it as a compliance
button.

**GAME DEV.** A player invokes "delete my data" - shred that player's stream key and their personal data
is permanently unreadable, while the leaderboard's structural history and its integrity chain stay intact.

**AI TOOLING.** An agent recorded something it must forget - a secret, personal data - and
`ShredStreamKey` permanently erases that stream's contents without breaking the append-only log or its
tamper-evidence: encrypt everything, forget selectively, still prove integrity.

## The flight recorder becomes a product feature - ADR-0019, shipped in 0.16.0

**WHAT we built.** Metatron's most novel internal asset - the golden replay oracle - is now a
public, supported API in the `Metatron.Testing` package. The idea: record a session's events once,
commit the resulting trace file (one event per line) next to your tests, and from then on your
test suite *replays* that trace through your projections and fails the moment any code change
makes the replay produce different results. Three pieces ship: `ReplayOracle` (pin a trace, fold
it, compare with a first-divergence diff that names the exact event index and every differing
field - written to be read straight from CI output), `TraceMask` (declare fields that are
*legitimately* nondeterministic - like an AI model's text output - so they're captured but not
asserted, instead of anyone weakening whole assertions), and `GoldenFile` (the committed-fixture
mechanics, including state snapshots and the strictly-gated re-baseline switch).

**WHY.** This harness existed but was private plumbing inside Metatron's own test suite -
consumers couldn't guard *their* fold logic with it without rebuilding everything. No .NET
event-sourcing library ships deterministic-replay regression testing as a feature; golden-master
testing is standard practice in machine learning, and agent debugging is converging on
record-and-replay. This is the capability most likely to make an outside developer write a blog
post.

**WHAT IT ACHIEVES.** Metatron became its own first consumer: all three of its committed golden
suites were rewritten on the public API, and the old internal helper was deleted - with proof of
equivalence: regenerating every committed fixture through the new API produced zero byte
differences. The trace format's evolution rule is now a frozen public contract (fields are only
ever added, always optional, absent means null), continuously enforced by a byte-stability check.
And the docs are honest about scope: the oracle asserts deterministic fold state - never consumer
I/O or LLM output content.

**NOW POSSIBLE.** Any consumer - ours today, the public's later - gets "commit a golden trace; CI
fails if behavior drifts" for the cost of a fixture file. For agent tooling, that's a flight
recorder with a regression alarm attached.

**GAME DEV.** Commit a golden trace of a known-good playthrough and CI fails the moment a balance tweak
or refactor changes how that session resolves - regression-proofing game logic the way machine learning
pins model outputs.

**AI TOOLING.** "Commit a golden trace of your agent; CI fails if replay drifts" - deterministic-replay
regression testing for agent and projection logic, a feature no other .NET event-sourcing library ships.

## Backup: the answer is a recipe, not a feature - ADR-0020 (docs + verification; no release needed)

**WHAT we built.** Deliberately: no code. "What about backup?" gets a documented, testable answer
instead of a new subsystem. Metatron's database is a standard WAL-mode SQLite file, which means
[Litestream](https://litestream.io) - the SQLite ecosystem's streaming-backup tool - replicates it
continuously to local disk or cloud storage and restores it to any point, encryption included
(pages are encrypted at rest, so replicas are too). We shipped the recipe page
(`docs/backup-litestream.md`), the one genuine subtlety investigated and written down (Litestream
deliberately takes over SQLite's checkpointing - so run Metatron's space-reclaim maintenance with
Litestream stopped), the boundary table (continuous backup = Litestream; cold export = Metatron's
own `ArchiveSegment`; multi-machine sync = explicitly nobody's job here), and a one-command
verification script that proves the whole loop: append under load → replicate → restore → the
restored file passes cryptographic integrity verification and replays to the exact same state.

**WHY.** Backup is a first-hour question for any embedded database. Building replication into
Metatron would duplicate a proven tool and violate the project's own scope rules (no server, no
sync). The lesson from SQLite itself: stay lean because the ops tooling lives *beside* you.

**WHAT IT ACHIEVES.** A credible disaster-recovery story for the cost of a docs page and a test.
Honesty, recorded: this development machine is Windows-only and Windows is not an officially
supported Litestream platform - so per the pre-approved fallback, the verification ships as a
ready-to-run script (everything local, no cloud account needed) with an empty results table
waiting for its first run on a supported box. What was and wasn't verified is stated in plain
words on the recipe page.

**NOW POSSIBLE.** Anyone can set up continuous, encrypted, point-in-time-restorable backup of a
Metatron database tonight, with one command to prove their copy is intact - and the kernel
gained zero new code to maintain.

**GAME DEV.** A game's cloud-save story is Litestream streaming the encrypted SQLite save to local disk
or object storage with point-in-time restore - no custom sync server, and a save can be rolled back to
any past minute.

**AI TOOLING.** An agent's audit database gets continuous, encrypted, point-in-time-restorable backup
just by pointing Litestream at the file - disaster recovery for the agent's memory with zero new kernel code.

## The rename: Chronicle becomes Metatron - ADR-0021 (Metatron 0.19.0)

**WHAT we did.** Renamed the entire foundation from `Chronicle*` to `Metatron*` - the four NuGet package
IDs (`Metatron`, `Metatron.Sqlite`, `Metatron.Testing`, `Metatron.Tool`), every namespace and assembly,
the read-only inspector CLI (now `metatron inspect`), the project directories and solution, the `METATRON_*`
environment variables, and even the encryption key-scope names (`metatron-chain`,
`metatron-payload-master`, the macOS Keychain service, the libsecret schema). One thing did **not** change:
event `kind` strings and the on-disk/trace formats - they were never branded, so existing logs still read
back losslessly. Shipped at version 0.19.0.

**WHY.** "Chronicle" is a dead end on NuGet. As of June 2026 the registry returns 74 packages for the name
\- including an exact-ID match we can never own and a *direct* event-sourcing collision (`Cratis.Chronicle`).
Since we're going open source, the name has to be one we can both own and be found under. "Metatron"
returns zero packages: all four IDs, and the exact match, are free.

**WHAT IT ACHIEVES.** A clean, uncontested, exact-match identity for the public debut. ADR-0021 formally
supersedes the "keep the name" half of ADR-0004 (the dependency-confusion ADR), while keeping its
supply-chain defense - the exact-id `packageSourceMapping` now guards the still-unclaimed `Metatron*` IDs.

**NOW POSSIBLE.** An open-source release with no registry ambiguity. Consumers migrate by bumping the
package pins to `Metatron* 0.19.0`, swapping `using` directives, and **rebuilding their encrypted databases**
(the key-scope names moved, so old keys can't be located). Still open before going public: the publish
target (private feed vs nuget.org). The open-source license is now settled - **MIT** (copyright Jeff Weinstein).

**GAME DEV.** A studio adopting the engine gets a package name with zero NuGet collisions - `Metatron`
returns nothing else - so "add the event-sourcing library" is an unambiguous one-line dependency, not a
name-clash hazard.

**AI TOOLING.** A findable exact-match identity is table stakes for an open-source agent-tooling
foundation: developers can search, find, and pin `Metatron` without ever resolving the wrong package.

## Plaintext archiving of an encrypted store is now loud, not silent - M-rail (Metatron 0.21.0)

**WHAT we did.** `ArchiveSegment` - the cold-archive export that boxes up an old range of events into a
portable NDJSON+zstd file - now **refuses to run on an encrypted store** unless the caller passes
`allowPlaintextExport: true`. Archives are plaintext by design (the keys live in the machine's OS keystore
and never travel with the file - the D3 decision behind ADR-0018), but until now an encrypted store would
*silently* export its decrypted events to a readable sidecar. Now that only happens with an explicit
acknowledgement. Shipped at 0.21.0.

**WHY.** The kernel shouts on tamper, fails closed on shredded appends, and errors loudly on bad config -
it should not quietly turn "encrypted at rest" into a clear-text file on disk. Silence next to encrypted
data is the footgun; the fix makes the operator say "yes, I know this archive is plaintext, and I will
protect it myself" (age, gpg, an encrypted volume).

**WHAT IT ACHIEVES.** The confidentiality of live data can no longer leak through the archive path by
accident. Output is byte-for-byte the same as before when acknowledged - only the silence is removed.
Already-shredded scopes still export as the redaction marker, never the secret.

**NOW POSSIBLE.** Safe-by-default cold archiving on encrypted stores. **Consumer impact (breaking on the 0.x
line):** any consumer that calls `ArchiveSegment` on an encrypted store must add `allowPlaintextExport: true`;
unencrypted stores are unaffected.

**GAME DEV.** Exporting an encrypted save to a portable archive now requires an explicit "yes, this is
plaintext" acknowledgement - a game can't accidentally spill players' decrypted data into a readable
sidecar file.

**AI TOOLING.** An agent's encrypted audit store can't silently leak decrypted events through the
cold-archive path - the operator must opt into plaintext export, closing a confidentiality footgun.

## A flight recorder for agents: [internal project] - ADR-0022 (consumer product, not yet released)

**WHAT we decided.** [internal project] is a new product - an MCP (Model Context Protocol) server that records an
agent's runs as an append-only event log it calls "the Book" (`book.db`, one per project). It captures
two layers: deterministic mechanical facts (file edits, commands, exit codes) recorded by PostToolUse
hooks, and semantic gold (decisions, learnings, milestones) the agent appends by convention. Resume works
by *replay*: a SessionStart hook folds the log into a briefing and injects it before the first prompt, so
a fresh session starts with full context. Its MCP surface is exactly six read/append tools - `append`,
`list_runs`, `read_run`, `read_from`, `replay_summary`, `verify` - with nothing destructive; selective
forgetting is CLI-only (`[internal project] shred`).

**WHY.** Long-running agents die mid-work - crashes, reboots, context compaction - and the common
workaround, a mutable "state notes" file overwritten every step, is stale by construction. Event sourcing
solves this exactly, but no MCP agent could reach Metatron directly because the kernel has no MCP surface.
The cloud observability tools (Langfuse, Laminar, AgentOps, LangGraph checkpointing) are cloud-shaped and
lack local encryption, tamper-evidence, and provable forgetting all at once.

**WHAT IT ACHIEVES.** Resume becomes replay with no staleness. The hook floor records facts even when the
agent's own discipline lapses; PreCompact archives the full transcript at the instant before squashing,
and SessionStart re-injects the briefing immediately after, so state survives compaction. The Book is
encrypted at rest (ADR-0014/0018), cryptographically tamper-evident (ADR-0017), and supports provable
selective forgetting (ADR-0018) - three properties no cloud observability product offers together. Every
kernel feature it needed shipped across 0.5.0–0.19.0; nothing in Metatron blocks it.

**NOW POSSIBLE.** The flagship demo of Metatron's whole positioning: kill an agent mid-run, reboot the
machine, open a fresh session, and one injected briefing restores full-fidelity context. Recorded runs
become replayable regression tests via the golden oracle (ADR-0019). The core stays agent-agnostic MCP -
any MCP client can use it - with Claude Code integration quarantined to its own adapter directory so
kernel coupling stays zero.

**GAME DEV.** The record-then-replay-to-resume loop [internal project] uses for agents is precisely how a game
resumes from its log - [internal project] proves the "the log is the save file, resume = replay" story at product
scale, the same story Dragon Slime shows in miniature.

**AI TOOLING.** *[internal project] is the answer:* an MCP server that records every agent run as an append-only Book,
so killing an agent mid-task and opening a fresh session restores full context from one replayed
briefing - encrypted, tamper-evident, and selectively forgettable, which no cloud observability product
can claim together.

## The log becomes a save file: Dragon Slime - ADR-0023 (sample, no release)

**WHAT we built.** An endless ASCII battler in `samples/DragonSlime` ("Slime & Sequence") that
demonstrates event sourcing end-to-end with nothing but Metatron's public ports. Current game state is a
*fold* over events, the event log *is* the save file, and deterministic replay *is* the debugger. Two
modes share one project: `play` appends events to a real encrypted `SqliteEventStore` and folds state as
an `IProjection` (quit and relaunch resumes straight from the log), while `replay <session.db>` opens a
saved session read-only, walks its events in order, and re-renders from the logged actions and outcomes.
It lives in `samples/` (`IsPackable=false`) - adoption surface, never a shipped package.

**WHY.** ADR-0016's quickstart is correct but dry, and game developers are high-leverage early adopters:
a turn-based game is the cleanest illustration of event sourcing there is. A sample that's actually fun
to play and share is worth more than any README claim - and if it also *proves* the determinism
guarantee while it entertains, the demo doubles as a dogfood test.

**WHAT IT ACHIEVES.** The sample proves the kernel's determinism claim under fuzzing. Two properties hold
over thousands of generated sessions: fold-parity (live end-state equals folding the logged events) and
seed-determinism (replaying from the seed alone regenerates a byte-identical event stream). A failing
session is a self-describing repro - a seed, an NDJSON trace, and a first-divergence diff naming the
exact event index and differing fields - and committed golden traces plus end-state snapshots run
unchanged on Windows, macOS, and Linux. Flavor text is chosen at render time and never written to the
log, so payloads stay clean and goldens stay stable.

**NOW POSSIBLE.** A concrete, fun, end-to-end demo that visibly saves and resumes game state, makes event
sourcing tangible to a brand-new audience, and validates Metatron's deepest guarantee through large-N
property testing - all without a single domain type leaking into the kernel.

**GAME DEV.** *Dragon Slime is the game-dev answer:* the event log is the save file, the fold is the live
game state, and replay is the debugger - quit and relaunch resumes exactly where you left off, and fuzzed
sessions prove live-state equals replayed-state byte-for-byte.

**AI TOOLING.** The very property test that proves "replay from the seed regenerates the identical event
stream" is the determinism guarantee agent tooling rides on - the game is a dogfood proof that the
kernel's replay is exact, the same property a recorded agent run depends on to be a faithful regression test.

## Batteries included: a production clock and id generator - ADR-0024 (release hardening)

**WHAT we did.** Shipped two tiny production implementations of the foundation's time and identity ports -
`SystemClock` (real UTC) and `GuidIdGenerator` (a time-ordered UUIDv7) - in the `Metatron.Sqlite` adapter,
where real-world APIs are allowed. The pure core still bans wall-clock and `Guid.NewGuid` so replay stays
deterministic; these live one layer out and plug into the existing `IClock`/`IIdGenerator` ports.

**WHY.** ADR-0006 deliberately *didn't* ship these, reasoning the four in-house consumers could copy three
lines each. The public-release audit's new-developer lens overturned that: a stranger who installs the
packages couldn't append a single event without first hand-writing a clock and an id generator - "first,
reinvent the clock." That onboarding tax wasn't worth paying to avoid two trivial classes with an obvious
correct form. ADR-0024 supersedes that one point of ADR-0006 on the new (open-source) evidence.

**WHAT IT ACHIEVES.** A consumer wires a working, durable, encrypted store in one line -
`new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator())` - with no boilerplate. Replay
determinism is untouched: tests and the replay oracle still inject the deterministic `ManualClock` /
`MonotonicIdGenerator` doubles from `Metatron.Testing`. It is explicitly *not* a dependency-injection
package - just two concrete classes behind existing ports.

**NOW POSSIBLE.** "Install, new up a store, append" works out of the box, while the determinism boundary
(no wall-clock or random in the core) stays exactly as strict as before.

**GAME DEV.** The save-file store opens with a real clock and unique, time-sortable event ids for free; swap
in the deterministic doubles to fuzz and replay a seeded session byte-for-byte.

**AI TOOLING.** An agent recorder gets time-ordered UUIDv7 event ids out of the box (ids sort by creation)
and still drops to a scripted clock + monotonic ids to replay a recorded run deterministically.

## Closing the tail-truncation gap: the head anchor - ADR-0025 (release hardening)

**WHAT we did.** Added a committed *head anchor* to the tamper-evident log and made keyed chains the
default posture in the examples. The hash chain (ADR-0017) proves no retained event was altered and no
interior event was deleted - but it is backward-linked, so it could not see *tail truncation*: lop off the
newest events and what remains is a shorter, perfectly self-consistent chain that still verified clean. The
anchor closes that: a single committed record of the log's true head (its highest sequence and that row's
chain hash, MAC'd under the same mode and key as the chain), re-written inside the same transaction as every
append and every sanctioned maintenance op. `VerifyIntegrity()` and `metatron verify` now recompute the
anchor from the *actual* head and fail if the recorded head no longer matches - so a dropped tail is caught.
We also keyed the README and quickstart chain examples (HMAC-SHA256), correcting drift where the headline
"cryptographically verifiable" claim sat over an unkeyed chain a writer could re-compute.

**WHY.** The pre-release security audit found this independently from three angles (durability, security,
and a skeptic's read): the integrity check returned "valid" on a log whose newest acknowledged events had
been deleted - whether by an attacker trimming the end or by a power-loss truncation of the write-ahead log.
For an audit-trail foundation that sells "prove nothing was tampered with," a silently-droppable tail is the
one gap that most undercuts the claim. ADR-0017 had explicitly scoped *external anchoring* out; ADR-0025
amends that with an in-database head commitment - the cheap 90% of the protection without the
distributed-ledger baggage.

**WHAT IT ACHIEVES.** Tail loss is no longer silent. Even an *unkeyed* chain now detects a tail deleted
without a new anchor (the actual head falls below the recorded one → verification fails). A commit lost whole to a
power loss takes its anchor with it, so the anchor cannot see it (corrected by ADR-0116). A *keyed* chain additionally makes the anchor unforgeable by anyone without the key, so a third party
who truncates and tries to re-stamp the head is still caught. The honest limit is unchanged and stated
plainly: a key-holder can still rewrite and re-anchor - stronger properties (signatures, third-party
witnesses) remain a consumer-layer choice. The cost is one tiny upsert per append, lost in the noise of the
durability fsync; the head row is never touched on the read path. Old databases keep verifying and quietly
adopt an anchor the first time they are opened under the new version, so nothing breaks and protection
arrives without a migration ceremony.

**NOW POSSIBLE.** `metatron verify` is a true tail-aware audit: a one-command check that catches an altered
row, a deleted middle row, *and* a chopped-off end. A keyed store gives an auditor a log where dropping the
newest entries - the most tempting way to make an inconvenient event "never happened" - no longer passes.

**GAME DEV.** A save file or match log can't be silently rewound by deleting its most recent turns to undo a
loss or a penalty - the head anchor flags a truncated tail, so "the log is the save file" gains a guarantee
that the *end* of the save is intact, not just its interior.

**AI TOOLING.** *The head anchor is the answer to "did the agent's last actions really happen?"* - an agent
run recorded as an append-only book can't have its final, often most consequential, steps quietly trimmed
away without `verify` catching it; combined with keyed chaining, the most recent tool calls are as
tamper-evident as the rest of the run.

## Verify without reading: prove integrity, keep the contents secret - ADR-0026 (release hardening; no release)

**WHAT we did.** Named and committed to a capability that *already existed* once two features were combined,
and pinned the invariants that keep it alive - no new code, just a decision, a sample, and an executable
proof. Encrypt your payloads under a private *content* key (ADR-0018) and leave the database file itself
openable (no whole-file password), and a verifier holding only the *chain* key - the one you can publish -
can prove the log is intact and catch any tampering, while being cryptographically unable to read a single
payload. It works because the tamper-evident chain (ADR-0017) hashes each event's *stored* bytes, and
`VerifyIntegrity()` re-hashes those bytes *without ever decoding them* - so it authenticates the ciphertext
and needs no content key. The invariants are now load-bearing and guarded: verify must never decrypt, the
chain must stay over stored bytes, and the content key must stay distinct from the chain key. Break any one
and the proof test goes red.

**WHY.** For the open-source launch's audience - AI-agent audit trails - the
sharpest question is "can a third party *audit* my log without *reading* it?" The honest answer turned out to
be yes, but only as an emergent property no one had written down. An undocumented accident is one refactor
away from quietly disappearing (the day someone "helpfully" makes verify decrypt the payload, the guarantee
is gone and nothing flags it). Writing it as ADR-0026, with named invariants and a test that fails if they
erode, turns a lucky alignment into a promise we keep.

**WHAT IT ACHIEVES.** A *publicly-verifiable, content-confidential* log: integrity and tamper/corruption
evidence that anyone with the chain key can check, while the payloads stay sealed. Two caveats are stated as
plainly as the capability. First, the *confidentiality boundary*: only the payload is encrypted - `kind`,
`stream_id`, timestamps, `metadata`, and correlation ids are stored in the clear and ARE read by the
verifier, so a consumer must keep secrets in the payload and keep those frame fields non-sensitive. Second,
the *authenticity boundary*: the chain is symmetric (HMAC/SHA-256), so "publicly verifiable" means integrity,
NOT authorship - a holder of the published chain key (or anyone, if unkeyed) could re-chain a *different* log.
Proving "this is THE author's log" still needs external pinning, like committing the head to git.

**NOW POSSIBLE.** Give an auditor, or the public, the power to check a log end to end for edits, within the
two boundaries above - without handing over read access to its contents. It is an integrity check, not a
compliance attestation. The gold-standard next step, true *public
authenticity* via an asymmetric signature over the head anchor (sign private, publish public, none forge), is
flagged as a candidate future (Proposed) ADR in the roadmap - deliberately not built today.

**GAME DEV.** Publish a competitive match log a tournament can independently verify was never edited, while
the players' private inputs stay encrypted and unreadable to opponents or spectators - provable fairness
without leaking strategy.

**AI TOOLING.** *This is the answer to "let me audit your agent, but I'm not allowed to read its data."* - an
agent's action log can be proven intact and untampered by a third party who never sees the sensitive prompts,
tool inputs, or outputs inside it; the verify key travels, the read key never does.

## Ship it trimmed or as a native binary - proven on three OSes - ADR-0027 (pre-release hardening)

**WHAT we did.** Established, *by execution*, that a consumer can ship Metatron inside a **trimmed** or
**NativeAOT** (ahead-of-time-compiled) single-file binary - and proved it the only honest way: a real consumer
harness publishes both shapes and RUNS the full job (open an encrypted store, append every event kind, replay,
verify the tamper-evident chain, decrypt after a restart, round-trip an unknown event kind, crypto-shred a
stream) on Windows, Linux, and an Apple-silicon Mac. The native encrypted-SQLite library (`e_sqlite3mc`) ships
beside the native binary and loads fine - contrary to the common warning that an embedded native SQLite blocks
ahead-of-time compilation.

**WHY.** "Trimming" (deleting unused code to shrink a binary) and "NativeAOT" (compiling to a native executable
that needs no .NET runtime on the machine) are exactly what cloud and command-line consumers want - tiny
images, instant cold start, nothing to install. Trimming already worked, but it had never been *formally*
verified and AOT was untested; a consumer had been switching off the formal check to avoid noise. The release
needed this nailed down and proven, not assumed.

**WHAT IT ACHIEVES.** A documented, executed guarantee that Metatron survives aggressive trimming and native
compilation on all three shipping platforms - a claim only worth making if you actually ran the binary, which
we did. It also draws a sharp, honest line: the opt-in "is every dependency stamped trim-safe?" flag stays
off, because the only complaints it raises are about third-party SQLite/compression packages that never added
the self-certification stamp - not real defects (the running binaries prove that), and not something Metatron
can fix in someone else's compiled code. The principle: a metadata flag is a vendor's *promise*; a running
binary is *proof*, and we test the whole stack for the consumer by running it.

**NOW POSSIBLE.** A consumer publishes a single self-contained native executable - no .NET install, fast cold
start - that opens an encrypted, tamper-evident Metatron store and just works, on Windows / Linux / macOS.
Ideal for a serverless cloud deploy or a distributable CLI.

**GAME DEV.** Ship the save-game / replay engine inside a tiny native binary that starts instantly and needs
no runtime install on a player's machine.

**AI TOOLING.** Distribute an agent's encrypted flight-recorder as one small native executable - drop it on a
cloud worker that has no .NET runtime, and it records, replays, and verifies out of the box.

## Run it on a network share without corrupting it - ADR-0028 (cloud durability)

**WHAT we did.** Made SQLite's journaling configurable (the journal mode, the locking mode, and a memory-map
size knob) and added a guard: trying to open the fast default journal (WAL - write-ahead logging) on a NETWORK
drive (a Windows/SMB share, NFS, etc.) is now refused with a clear, actionable error instead of silently risking
corruption. The recommended profile for a network share - one long-lived writer, a "truncate" rollback journal,
and exclusive locking - works end to end.

**WHY.** WAL is the right, fast default on a local disk, but it is documented as UNSAFE over a network
filesystem: it coordinates readers and the writer through a shared-memory file the network layer can't provide,
so it can quietly corrupt the database. The trigger is running Metatron on cheap ephemeral cloud compute whose
only durable storage is a network share (for example Azure Files over SMB). A consumer there needs a safe
journal AND protection from the footgun - discovering corruption in production is not acceptable for a system of
record.

**WHAT IT ACHIEVES.** Metatron now runs correctly on a network-share substrate, and the WAL hazard is a loud
refusal (with the exact fix named in the message) rather than silent data loss. Detection is best-effort and
FAILS OPEN - it never blocks a legitimate local database - and the tamper-evident chain is proven byte-identical
no matter which journal mode you choose, because the chain hashes the stored bytes, not the journal. WAL stays
the default, so nothing changes for existing local users.

**NOW POSSIBLE.** Deploy Metatron on a serverless/ephemeral host backed only by a network share, using the
documented single-writer profile, without risking the silent corruption an unguarded WAL would invite.

**GAME DEV.** Put a shared match-history or leaderboard log on a network volume with a safe journal, and let the
kernel refuse the unsafe combination up front instead of trusting every operator to know the rule.

**AI TOOLING.** Run an agent's event log on a cloud file share (the cheap always-on storage on a serverless
host) with the network-safe journal profile, instead of losing it when the container's local disk is wiped.

## Bring your own keys: a one-function key provider - ADR-0031 (shipping in 0.24.0)

**WHAT we did.** Added `DelegateKeyProvider` - a key provider you build from a single function,
`(name, size) => bytes`. The existing providers each speak to one operating-system keystore (Windows DPAPI,
the macOS Keychain, the Linux Secret Service) or fall back to honestly-insecure plain files. This new one
speaks to *whatever you already have*: a cloud secret manager (Azure Key Vault, AWS Secrets Manager), an
injected environment variable, a hardware token. You hand Metatron a function that returns the bytes; it does
the rest.

**WHY.** A program running in a cloud container or a serverless host usually has **no** OS keystore to talk to,
but it almost always **already holds** its secret - the platform injects it as configuration. Until now,
adapting "here are the bytes" to Metatron meant writing a whole provider class for what is really one line. That
is friction for exactly the cloud deployments the rest of this feature set (network-safe journaling, durable
replication) is meant to enable.

**WHAT IT ACHIEVES.** Sourcing keys from anywhere becomes a lambda, with guardrails: the provider validates
your function's output and turns a mistake (a null or wrong-sized key) into a loud, actionable error instead of
a silently broken store, while letting your own "secret unavailable" failure propagate so the system fails
closed. It runs on every operating system - the cross-platform escape hatch the keystore-bound providers cannot
be - and the key still never enters the log. It is the last of the four cloud/ephemeral-durability features.

**NOW POSSIBLE.** Deploy on Azure/AWS/headless Linux with keys from the platform's own secret manager, with no
OS keystore and no custom provider code - the sample derives every per-purpose key from one injected master
secret via HKDF.

**GAME DEV.** Key a player's encrypted save or a server's match log from your existing backend secret store,
without shipping a platform-specific keystore integration in the game client.

**AI TOOLING.** Run an agent whose memory log is encrypted with a key pulled straight from the orchestrator's
vault or environment - the common shape for a containerized agent that has secrets injected but no desktop
keychain.

## The ledger that survives a wiped disk: durable physical replication - ADR-0029 (shipping in 0.24.0)

**WHAT we did.** Metatron can now continuously copy its encrypted database to durable storage and rebuild it on
startup - so the log survives a machine whose local disk is erased on every restart. It ships the database's
raw, encrypted write-ahead-log bytes (the physical page changes SQLite makes), not the events themselves, to a
pluggable "sink"; on boot, a restore call reassembles the file from the latest snapshot plus those bytes, and
the tamper-evident chain is checked before the store is trusted.

**WHY.** Cheap cloud compute (serverless / app-service containers) gives you a fast local disk that is WIPED on
every restart, and a persistent network share where SQLite's fast journal is unsafe (the previous feature). A
system of record can live on neither alone. And the copy has to preserve the two things that make Metatron worth
using - encryption at rest and tamper-evidence - which a naive "re-save every event somewhere else" would
destroy: replaying the events elsewhere would re-compute the hash chain (erasing the proof that nothing was
altered) and would write the decrypted contents into the backup.

**WHAT IT ACHIEVES.** Because it copies the encrypted BYTES, not the decrypted events, the backup stays
encrypted and the chain still verifies byte-for-byte - the durable copy is exactly the original, ciphertext and
all. The local write path stays as fast and as durable as before (the copying happens in the background); a
backup that falls behind only loses the most recent un-copied tail, never silently corrupts. A tampered backup
cannot sneak bad data in: SQLite's own per-frame checksums reject an altered frame on restore (recovery stops
there rather than trusting it), and a corrupted encrypted snapshot simply will not decrypt. Proven by running
it - append, delete the whole database, restore - and the chain verifies with every event present, including
across the internal "generation" rotations that keep the backup compact, and under a concurrent-writer soak.

**NOW POSSIBLE.** Run Metatron as a true system of record on ephemeral / serverless cloud compute: the ledger is
continuously backed up to a share or object store and restored on boot, with no loss of encryption or
tamper-evidence. The backup target is pluggable - a local directory and the filesystem sink ship; a cloud object
store (Azure Blob, S3) follows the same tiny put-base / append-frames contract.

**GAME DEV.** Host an authoritative match or economy ledger on a scale-to-zero server and never lose it when the
instance recycles - it restores itself, verified, on the next boot.

**AI TOOLING.** Give a containerized agent a memory / flight-recorder that survives the container being torn
down: its encrypted, replayable log is shipped to durable storage and rebuilt on restart, tamper-evidence intact.

## Knowing the backup is current: replication health - ADR-0030 (shipping in 0.24.0)

**WHAT we did.** Added a small read-only status - `GetReplicationStatus()` - that tells you how far the durable
backup has caught up: the last event safely replicated, the local head, the gap between them, whether the backup
has fallen behind, and whether the background copier has hit an error.

**WHY.** Backing up in the background (the previous feature) means the durable copy can trail the live store. A
cloud host needs to *see* that gap - to decide if an instance is "ready," or safe to shut down - and to notice
if replication has quietly failed (a failure there never interrupts writing, so nothing else would reveal it).

**WHAT IT ACHIEVES.** A one-call readiness signal: "is everything durable right now?" (the gap is zero) and "is
the backup healthy?" (no fault). It never overstates safety - an event counts as durable only once its bytes
have actually been shipped (the position is recorded under the same lock that reads them) - and reading it never
slows or disturbs writing. When replication is off, the call returns nothing, so "off" can't be mistaken for
"caught up."

**NOW POSSIBLE.** Wire a real readiness/liveness probe on a cloud host: gate "healthy" on the replication gap
being within tolerance and no fault, so an instance only declares itself ready when its ledger is durably backed.

**GAME DEV.** Before draining a match server, confirm the match ledger is fully replicated - hold the shutdown
until the gap reaches zero.

**AI TOOLING.** An agent supervisor can check that the agent's memory log is durably backed before reclaiming the
container, and alarm if replication has stalled.

## One log, many writers: the cross-process chain-fork fix - ADR-0032 (shipping in 0.25.0)

**WHAT we did.** Fixed a kernel-correctness bug in the tamper-evident chain. Metatron stamps every event with a
hash that links to the one before it, forming a single unbroken chain that proves nothing was altered. When two
*separate operating-system processes* opened the same database file and both appended - for example a tool's
short-lived helper processes and a long-running server process all writing one shared log - each process was
linking new events to *its own private memory of the last event* rather than to what was actually committed on
disk. So the two processes built off the same stale predecessor and the one global chain **forked**, after which
the integrity check failed at the first split. The fix: an appending event now reads the *committed* last event
back from the database, inside a write transaction that takes the database's write lock up front, so each writer
links to whatever the previous writer actually wrote - across processes, not just across threads. (A related
self-check that wrongly tripped under the same staleness was fixed by the same change.)

**WHY.** It was a real, owner-reported incident: a shared log forked at event 66 and verification failed at 89.
The database hands out sequence numbers itself, so the two processes never collided outright - they silently
referenced the same prior event and diverged. The database's write-ahead log already serialized the physical
writes between processes, but nothing re-read the committed head before computing the next link, so even
serialized writes produced a forked logical chain. A chain that can silently fork is exactly the failure the
chain exists to prevent, so this had to be correct for every writer of a file, not only for multiple threads in
one process.

**WHAT IT ACHIEVES.** Multiple processes can now append to one database file and still produce a single valid
chain that verifies cleanly - and it is completely transparent: no new API, no consumer code, and no
"someone-else-wrote-first" error to handle, because a contending writer simply waits for the lock and then links
off the now-current head. It was chosen deliberately over the alternative of surfacing a conflict-and-retry to
callers, because keeping the one global chain intact is the kernel's job, not a burden to push onto every
consumer - "the log is the source of truth." Single-writer behavior is byte-for-byte unchanged: the chain bytes,
the diagnostic trace, and the committed replay goldens are identical, and append speed stays at parity (one
extra indexed read, lost in the write-to-disk noise). Proven by a new regression test that runs three real
processes appending to one file at once - failing on the old code, passing on the new - with the full suite
green.

**NOW POSSIBLE.** Run a fleet of processes against one shared Metatron log - a server plus its worker or hook
processes - and keep a single, provably-intact audit chain across all of them, with nothing to wire up and no
concurrency error to catch.

**GAME DEV.** Let several game processes - a match server and its side jobs, or a launcher and the game - write
one authoritative event log on the same machine and still get one verifiable history, instead of a chain that
silently splits the moment a second process appends.

**AI TOOLING.** An agent whose per-tool hook processes and long-running MCP server all record into one shared
flight-recorder now keeps a single tamper-evident chain across every process - the exact case that surfaced this
bug - with no change to how the agent writes.

## Hardening the durability edges: tail-loss race + crash-atomic key files - 0.25.0 hardening

**WHAT we did.** Alongside the chain-fork fix, 0.25.0 closed several durability gaps found by adversarial review.
The background replication copier (the feature that ships the encrypted log to durable storage) had a race that,
under heavy load, could drop the *last* committed event or two when the store shut down - it measured "what's
durable" from the raw write-ahead-log file's length, which can lag the just-committed final frame; the final
flush on shutdown now performs a checkpoint so the database's own frame accounting folds in every committed
event, and the durability position can never get ahead of the bytes actually shipped (M-19/M-20 also hardened
the pump's fault handling and archive bookkeeping). Separately, encrypted-key files are now written
crash-atomically - each key is staged to a flushed temporary file and atomically renamed into place, so a power
loss mid-write leaves a discardable temp rather than a half-written key; the atomic rename also closes a
key-creation race where two processes racing to create a key for the first time could overwrite each other and
orphan everything already encrypted under the loser's key - and a stored key is now length-validated on read, so
a truncated or tampered key file fails loudly instead of silently weakening encryption (M-52/M-53).

**WHY.** These are the unglamorous edges that decide whether a *system of record* is actually trustworthy under
the conditions it will really meet: machines crash mid-write, containers recycle, and two processes start at the
same moment. The tail-loss race was confirmed present in the shipped 0.24.0 under load, and an earlier durability
fix had widened it from rare to frequent - exactly the kind of latent data loss that must be caught before it
reaches anyone's production ledger.

**WHAT IT ACHIEVES.** The durability story holds up end to end under stress: the background copy no longer loses
the freshest events on shutdown and never overstates how much is safely stored, and key handling survives a
crash or a first-creation race without corrupting a key or silently downgrading protection. All proven by running
the full suite repeatedly under the parallel-load contention that triggered the race, green every time.

**NOW POSSIBLE.** Trust Metatron as a system of record on hostile infrastructure - scale-to-zero hosts that
recycle, machines that can lose power mid-write, and multiple processes contending for the same store and key -
with the durability and key-integrity edges that adversarial review surfaced now closed.

**GAME DEV.** Ship a save or ledger that survives a hard crash mid-write and a launcher-versus-game race to
create the encryption key on first run, without a corrupted key file or a lost final write.

**AI TOOLING.** An agent's durably-backed memory log keeps its most recent entries through a container shutdown
under load, and the key protecting it can't be clobbered or silently weakened when several agent processes start
at once.

## A stream's version stops shrinking when you reclaim old space - ADR-0033 (release hardening)

**WHAT we did.** Changed how Metatron reports a stream's *version* - the number optimistic concurrency
compares against when a consumer says "append this only if the stream is still at version N." It used to be
the count of events in the stream; it is now the position (the global sequence) of the stream's most recent
event. For a stream that never loses rows these are the same number, but they part ways the moment retention
reclaims old space: physically dropping a stream's oldest events (the sanctioned scavenge that keeps a
long-lived log from growing forever) made the *count* fall, so a stream that had reached version 6 would
suddenly report version 2 after four old events were pruned. The new definition is read straight off the
existing per-stream index with no schema change, behaves identically in the real store and the in-memory
double, and still reports 0 for a stream that doesn't exist yet (so "create only if absent" is unchanged).

**WHY.** A version that goes *backwards* quietly corrupts the one job it has. After a prune, a perfectly
valid retry ("I read version 6, now save") would fail with a bogus conflict, and - more dangerously - a
genuinely stale write whose old version happened to match the shrunken count would be *accepted* when it
should have been rejected. The earlier definition even carried a footnote pushing this bookkeeping onto the
consumer; that was papering over a kernel bug. The position of the last event never moves when older rows are
removed, so keying concurrency on it is correct by construction (cross-model finding M-39).

**WHAT IT ACHIEVES.** Optimistic concurrency stays correct across retention: pruning a stream's history can
no longer manufacture a false conflict or wave through a stale write. Proven by a regression test that
appends six events, prunes the first four, and asserts the version stays at 6 (it returned 2 before the fix)
while a stale expectation of 2 is correctly rejected. No migration, no API change, and the chain bytes,
trace, and replay goldens are byte-for-byte identical - the version is a read, never part of an event's
stored identity.

**NOW POSSIBLE.** Run aggressive retention - snapshot and scavenge old history to keep a system-of-record
log compact - while still using per-stream optimistic concurrency, with no risk that reclaiming space
silently breaks the conflict check. The one adjustment for consumers: the version is now a position, not a
dense 1,2,3 counter, so read the next expected value back from the append result rather than assuming it
ticks up by one when several streams interleave.

**GAME DEV.** Compact a long-running save by pruning old, already-snapshotted history, and the "only save if
the world is still at the version I loaded" guard keeps working - the prune can't make a stale save look
current or reject a legitimate one.

**AI TOOLING.** An agent that trims old, summarized history from a per-conversation stream keeps its
optimistic-write guard intact, so two agent workers racing to extend the same conversation still resolve to
exactly one winner even after the stream's prefix has been reclaimed.

## One call that validates the upcaster wiring and hands back a serializer safe to share - ADR-0034 (release hardening)

**WHAT we did.** Added a single build step, `EventKindRegistry.Freeze()`, that does two jobs at once: it
runs the upcaster-chain reachability check (the one that catches a "missing middle" - where an old event
shape can't actually reach the current shape because a conversion step was forgotten) and then hands back a
*frozen* serializer - an immutable, thread-safe snapshot of the wiring. The reachability check already
existed as an opt-in `Validate()` method since the upcasting work; this makes running it the price of
admission for getting a production serializer, so it can't be skipped. The frozen serializer is copied from
the registry at freeze time, so registering more event types on the original registry afterward can't change
how it reads, and many threads can decode events through it at once with no locking.

**WHY.** Two latent foot-guns. First, a forgotten conversion step used to fail silently - an old event would
deserialize and then quietly stop partway, yielding the wrong shape with no error, surfacing only as subtly
incorrect data in production. The check that prevents this was easy to forget to call. Second, the existing
serializer reads its registry live, so if one thread registered a new type while another was decoding, the
shared lookup table could tear or throw. A system of record's read path shouldn't depend on "did you
remember to validate?" or "did you avoid touching the registry from two threads?" - the type system should
guarantee both (cross-model finding M-27).

**WHAT IT ACHIEVES.** A forgotten conversion link now fails loudly at startup, naming the exact missing edge,
instead of corrupting reads later - proven by a test that freezes a deliberately-incomplete chain and asserts
it's rejected. The frozen serializer is provably isolated from later changes to the source registry and reads
correctly under heavy concurrent access (a 16-thread soak). Everything else is unchanged: the existing
serializer stays for simple and test cases, the conversion behavior is identical, and the goldens, trace, and
replay oracle are untouched. The only new public surface is the one `Freeze()` method.

**NOW POSSIBLE.** Wire up event-shape evolution once, freeze the registry at startup, and share the result
across every worker thread with confidence - a forgotten upgrade step can't reach production, and concurrent
decoding is safe by construction rather than by discipline.

**GAME DEV.** Evolve a save format across versions, freeze the converter wiring at launch, and read saves
from many threads (background autosave, load screen, replay viewer) without a forgotten migration step
silently loading a half-upgraded entity.

**AI TOOLING.** An agent framework that has revised its event shapes over time validates the whole upgrade
chain at boot and shares one immutable decoder across concurrent agent workers, so no worker ever reads a
silently half-migrated record.

## Encryption fails closed: no accidental plaintext ledger - ADR-0035 (release hardening)

**WHAT we did.** Made a file-backed store refuse to open UNENCRYPTED by default. Metatron is described as
"encrypted at rest," but a consumer who pointed it at a real file and simply left the password unset used to
get a plaintext database - every event written in the clear - with no warning. Now that exact combination
(a file path, no password, no explicit opt-in) throws at construction with a clear message that names the
file, explains the risk, and tells you the two ways forward: supply a password (or key provider) to encrypt,
or set the new `AllowUnencryptedAtRest = true` flag to say "yes, I really want a plaintext file." The guard
runs before anything touches the disk, so a refusal never leaves a file behind. An in-memory store is exempt
\- it never persists, so there is nothing at rest to expose (cross-model finding B-07, owner-directed design).

**WHY.** This was a fail-OPEN security defect: the dangerous outcome (plaintext) was the *default* outcome,
and it was silent. Branding promised encryption; the default delivered the opposite to anyone who didn't read
the fine print. Fixing it the safe way means the unsafe path has to be chosen on purpose, out loud - exactly
the inversion this change makes.

**WHAT IT ACHIEVES.** "Encrypted at rest" is now true by default - you cannot ship a plaintext file by
accident. The legitimate unencrypted cases (a local cache, a sample, a throwaway fixture) still work, but only
behind one self-documenting flag. The attack/regression suite proves the hole is closed: a file opened with no
password and no opt-in throws, names both remedies, and leaves no file on disk; the opt-in opens and round-
trips; a password opens without the flag; and `:memory:` stays exempt in every form (a real path merely
*named* "memory" is still guarded). This is a deliberate break on the pre-1.0 line - a previously-silent open
now fails - accepted because the old behavior was the bug; every test and sample in this repo that
intentionally exercised the unencrypted path was updated in the same change.

**NOW POSSIBLE.** Trust the encrypted-at-rest claim without auditing every call site: a missing key is a loud,
actionable refusal, not a quiet plaintext file discovered later by someone with read access to the disk.

**GAME DEV.** A save file can't silently ship unencrypted because someone forgot the passphrase - you either
encrypt the save or explicitly mark it a throwaway, so a shipped build never writes player data in the clear
by oversight.

**AI TOOLING.** An agent's action/memory log on disk is encrypted unless you consciously opt out, so a
forgotten key never turns a sensitive run history into a plaintext file an attacker can read straight off the
volume.

## Proving the key actually engaged - ADR-0035 / M-05 (release hardening)

**WHAT we did.** Made an encrypted store prove, on open, that encryption really happened - not just that a
password was supplied. The encryption lives in a specific native SQLite build (e_sqlite3mc). If the wrong
build of the underlying native library wins at load time, it silently ignores the encryption key and writes
a plaintext file while everything looks fine. Now, right after the store sets up its tables, it reads the
first 16 bytes of the database file: a plaintext SQLite file starts with a known signature ("SQLite format
3"), and an encrypted one does not. If a password was configured but the signature is present, encryption did
not engage, and the store refuses to continue with a message that names the file and the cause. The check
costs one 16-byte read, does nothing when no password is set or for an in-memory store, and never refuses on
a file it merely couldn't read (cross-model finding M-05).

**WHY.** "I set a password, so it's encrypted" is an assumption, not a proof. The one way that assumption
silently fails - the wrong native provider being loaded - produces exactly the outcome the product promises
against: a plaintext file the operator believes is encrypted. The signature check turns that silent failure
into a loud, immediate refusal. (We confirmed by experiment that the obvious approaches - asking SQLite which
cipher is active - don't work here: it reports a cipher name even for an unencrypted connection. The file's
own first bytes are the honest signal.)

**WHAT IT ACHIEVES.** The store now checks, when it opens, that a configured password really did encrypt
the file. The attack test feeds the guard
the precise situation the wrong provider would create - a real plaintext file opened as if it were encrypted
\- and proves it fails closed; a genuinely encrypted file passes untouched. As a bonus, the store now disposes
its open file handle cleanly if anything during open fails, instead of leaking it.

**NOW POSSIBLE.** Deploy with confidence that a misconfigured or mis-resolved native dependency can't quietly
downgrade an encrypted ledger to plaintext - the store catches it at the door.

**GAME DEV.** A shipped build that somehow bundles the wrong SQLite binary can't silently turn encrypted
saves into readable ones; the game fails to open the save loudly instead of writing player data in the clear.

**AI TOOLING.** An agent host whose deployment pulls an unexpected native SQLite provider is stopped at
startup rather than persisting a "secure" run log that is actually plaintext on disk.

## Encrypted payloads are bound to their stream - ADR-0036 / M-62 (release hardening)

**WHAT we did.** Tied every encrypted payload to the stream it belongs to, cryptographically. Payloads are
encrypted with AES-GCM, which already detects any tampering with the bytes - but it was binding the encrypted
blob to nothing about its location. That meant a valid encrypted blob could be lifted out of one row and
dropped into another and still decrypt cleanly to the wrong-but-valid content; only a full chain verification
would notice. Now the stream id is folded into the encryption's authentication step (as "associated data"),
so a blob encrypted for stream A fails to decrypt the moment it is presented as stream B - it is rejected
loudly instead of yielding misattributed plaintext. The encrypted bytes on disk are exactly the same size and
shape as before (the binding is authenticated, not stored), and old data written before this change still
reads back correctly, with no migration (cross-model finding M-62).

**WHY.** Authenticated encryption that doesn't bind position is a known footgun: it proves "these bytes
weren't altered" but not "these bytes belong here." For an event log that is a system of record, a blob
silently moving between rows and decrypting to plausible-but-wrong data is exactly the kind of integrity
failure the encryption is supposed to prevent. Binding the stream id closes the cross-stream version of that
move directly on the read path, instead of relying on someone running a full verification pass to catch it.

**WHAT IT ACHIEVES.** A payload ciphertext can no longer be transplanted to another stream and read as if it
belonged there. The attack test proves it the hard way: it even copies one stream's key onto another so the
key is no longer what rejects the transplant, and the binding alone still catches it. Normal reads are
untouched, a manufactured old-format row still decrypts, and the determinism goldens don't move (they exclude
encryption by design). New encrypted rows carry a new published format marker so the two encryption framings
\- old (no binding) and new (stream-bound) - coexist forever and old data stays readable.

**NOW POSSIBLE.** Rely on the encrypted log to reject a moved ciphertext at read time, not just during a full
integrity sweep - one more way a tampered or mis-stitched database fails loud instead of returning convincing
wrong data. (A follow-up can additionally bind the event's position within its stream; the existing hash
chain already covers that case.)

**GAME DEV.** A save's encrypted record for one entity or save-slot can't be swapped into another and read as
that entity's data, so a tampered save file is caught when it's read, not only when the whole file is verified.

**AI TOOLING.** An agent's encrypted memory or action record for one conversation/run can't be transplanted
into another and silently decrypt as if it originated there - cross-context blob reuse is rejected at decode.

## Freed pages are scrubbed, and erasure has a recipe - ADR-0037 / M-34 (release hardening)

**WHAT we did.** Turned on SQLite's "zero out freed pages" mode explicitly on every connection, and documented
how to make a crypto-erasure forensically complete. When you forget a stream by destroying its key, SQLite
frees the bytes that held the old key - but by default those bytes can linger in unused ("freelist") pages
where a raw read of the database file might recover them. We now pin `secure_delete=ON` on every connection so
freed content is overwritten with zeros, set explicitly rather than trusting the native library's build-time
default (the same discipline already applied to the durability settings). Because the normal append-only log
never frees pages, this costs nothing on the write path - it only does work on the operations that actually
free space (forgetting a key, trimming old history, rewriting a payload, compacting). For a hard guarantee, we
document the recipe: forget the key, then run the compaction step (which rewrites the file and discards the
freelist), after which the forgotten key's bytes are gone from the file (cross-model finding M-34).

**WHY.** Crypto-erasure is only as good as the absence of the destroyed key. If the deleted key ciphertext is
still sitting in a freed page, the erasure is incomplete - a forensic tool could recover it. Pinning the
zero-on-free behavior closes the easy version of that gap, and pinning it explicitly means a future library
build that flips the default can't silently weaken the posture.

**WHAT IT ACHIEVES.** An honest, tested security end-state: after forgetting a stream and compacting, its
wrapped key is no longer recoverable from the database file - proven by writing the key, confirming it's on
disk, then erasing and compacting and confirming it's gone. We were careful to be honest about the limits:
the robust scrub is the compaction pass; the zero-on-free setting is pinned defense-in-depth, and the
documentation says exactly that rather than overclaiming.

**NOW POSSIBLE.** Operators who need erasure to be forensically complete have a concrete, documented recipe -
forget the key, then compact - backed by a test that proves the key is unrecoverable from the file afterward.

**GAME DEV.** Deleting a save (or a player's data on request) can be made genuinely unrecoverable from the
save file, not just logically removed, by forgetting its key and compacting.

**AI TOOLING.** An agent honoring a data-deletion request can crypto-erase a conversation's records and then
compact, so the destroyed key - and with it the ability to read those records - is gone from the file, not
lurking in a freed page.

## Keys are wiped from memory when the store closes - ADR-0038 / M-33 (release hardening)

**WHAT we did.** Made the store overwrite its cryptographic keys with zeros when it shuts down, instead of
leaving them in memory for the life of the process. The chain key, the payload master key, and the cached
per-stream keys are random secrets; previously they sat in the managed heap indefinitely, where a process
memory dump or a page-file swap could recover them long after they were needed. Now, when the store is
disposed, it zeros those key bytes. Crucially, it first makes its own private copy of each key it gets from a
key provider and zeros only the copy - so wiping one store's keys never disturbs the provider or another store
that legitimately shares it. The persisted, encrypted keys on disk are untouched, so reopening the database
still works (cross-model finding M-33).

**WHY.** A component that handles secrets shouldn't leave them lying around in memory after it's done with
them. Zeroing key material on disposal is standard practice for exactly this reason: it shrinks the window in
which a crash dump or swapped-out page can leak a key. The care is in not over-doing it - a key that another
part of the system still owns or is actively using must not be wiped out from under it, which is why the store
zeros a private copy rather than the provider's array.

**WHAT IT ACHIEVES.** After a store is disposed, its keys are gone from the heap - proven by a test that
checks the store's own key bytes are all zeros afterward, while confirming the provider's key is left intact
so it can still serve other stores. The data-key cache is cleared too, and reopening the database proves only
the in-memory copies were wiped, not the stored keys. We were honest about the limits: the keys are zeroed at
disposal (their natural end of life), not the instant of last use; and one remaining secret - the database
password held as an immutable string - can't be wiped in place and is noted as a follow-up.

**NOW POSSIBLE.** Hold a system of record open for a long-running process and trust that closing it actually
clears its keys from memory, rather than leaving them recoverable for as long as the process lives.

**GAME DEV.** Closing a save-file session wipes its encryption keys from memory, so a later crash dump of the
running game is far less likely to leak the key that protects the player's saves.

**AI TOOLING.** An agent that opens and closes encrypted memory stores over a long session clears each store's
keys on close, so the keys protecting past contexts aren't sitting in the process heap for the whole run.

## The inspector tells you exactly what went wrong - ADR-0039 / M-37, M-40, N-11, M-35 (release hardening)

**WHAT we did.** Sharpened the `metatron` command-line inspector's error behavior so it is honest and precise
under failure - every gap below was found by *running* the tool against real broken databases, not by reading
code. Four things changed. (1) Every kind of open failure now has its own exit code and a plain message: a
missing file (4), an encrypted database opened with a missing or wrong key (5), a foreign or corrupt file
(6) - so a script can tell "wrong path" from "needs a key" from "not a database" instead of every failure
looking identical (they all used to be exit 2). A short non-database file used to be misreported as "it looks
encrypted, pass the key", sending you hunting for a key that doesn't exist; it now correctly says it isn't a
database. The raw driver text ("file is not a database") never reaches the user. (2) `verify` no longer cries
corruption over a harmless gap in the sequence numbers: a rolled-back transaction legitimately skips a number
(…2, 4 with no 3), and because the cryptographic chain already proves no row was actually lost, that gap is no
longer treated as damage - while a genuinely deleted middle row is still caught, by the chain. (3) `verify` no
longer reports a clean bill of health on a database that has *no* tamper-evident chain at all: a totally
unprotected (pre-0.14) log now fails with a distinct "cannot verify - no hash chain" result (exit 7), unless
you pass `--allow-legacy` to inspect it knowingly. (4) `export` will not silently turn an encrypted database
into plaintext: dumping decoded events from an encrypted store now requires an explicit
`--allow-plaintext-export` acknowledgement (and refuses to spray plaintext into the terminal unless you also
pass `--force`), mirroring the same guard the library's cold-archive export already enforces; and the
read-only open no longer falls back to read-write on a wrong-key failure, so a mistaken open can't create WAL
sidecars on a real database.

**WHY.** The inspector is the one piece a human runs by hand, so its failure messages *are* the product under
stress. A tool that returns the same opaque code for four different problems, or guides you toward a key that
can't exist, or calls a totally unprotected log "OK", or quietly leaks decrypted data into a log file, teaches
the wrong thing and erodes trust in a system of record. Distinct exit codes, advice that matches reality, and
an explicit "yes, write it in the clear" gate are the elegant-errors floor for a security-sensitive tool.

**WHAT IT ACHIEVES.** Each failure class now exits with a documented, scriptable code and an actionable
message; `verify` neither false-alarms on benign rollback gaps nor blesses a log with no protection; and an
encrypted store can't be turned into plaintext output by one unguarded command. All of it is proven by tests
that drive the tool the way an operator would, asserting the exact message and exit code per case.

**NOW POSSIBLE.** Wire `metatron verify`/`inspect` into CI or an operations runbook and branch on *why* it
failed; trust a green `verify` to mean the chain is actually present and intact; and hand the inspector to an
operator without fear that a stray `export` leaks a decrypted ledger into an archived log.

**GAME DEV.** A build pipeline that inspects a player's save can distinguish "save file missing" from "wrong
key" from "this isn't a save at all", and `verify` won't pass a save that has no anti-tamper chain or flag a
normal save as corrupt just because a transaction rolled back.

**AI TOOLING.** An agent's operational tooling can verify a memory store's integrity and get a precise reason
on failure, and exporting an encrypted memory log for analysis now requires explicitly acknowledging that the
dump will be plaintext - no accidental clear-text leak into a CI log.

## The "DANGER"-named insecure key store now actually beeps - ADR-0040 / N-06 (release hardening)

**WHAT we did.** Gave the loudly-named insecure key provider a real runtime warning. `UnprotectedFileKeyProvider`
stores encryption keys as plain, unprotected files - fine for a container or CI box with no OS keystore, but
dangerous if it slips into production. Until now its only safeguard was its scary *name*, which a developer can
copy past without noticing. It now accepts an optional diagnostic sink, and the first time it is actually used
to fetch a key it logs a single clear warning naming the risk and pointing at the secure providers (Windows
DPAPI, macOS Keychain, Linux libsecret). The warning fires once - not per key - and only when a sink is wired,
so consumers who don't ask for diagnostics, and all existing code, are completely unaffected.

**WHY.** A "DANGER" label that never beeps is easy to ignore. The class name is a compile-time hint; an
accidental production wiring needs a runtime signal in the logs, where an operator or a log scan can actually
catch it. This rides Metatron's existing diagnostic port (the same one the network-filesystem WAL warning
uses), so it fits the foundation's observability contract rather than inventing a new channel - and it stays
best-effort, never blocking or breaking key access.

**WHAT IT ACHIEVES.** An accidental use of the insecure provider now leaves a one-time, explicit warning in the
logs, proven by a test that captures the sink and asserts exactly one warning on first use (naming the provider
and the secure alternatives) and none thereafter - while confirming the no-sink path is silent and unchanged.

**NOW POSSIBLE.** Wire a log sink and trust that if the insecure key store ever ends up in a real deployment,
it announces itself instead of silently leaving every key readable on disk.

**GAME DEV.** If a shipped build accidentally protects saves with the plain-file key store instead of the OS
keystore, the log says so on first save, instead of the insecurity passing unnoticed.

**AI TOOLING.** An agent host that wires a log sink gets a clear warning if an encrypted memory store is ever
opened with the insecure key provider, catching a misconfiguration before it becomes a quiet key-exposure.

## The fire-and-forget sink is bounded and honest now - ADR-0041 / M-01 (release hardening)

**WHAT we did.** Fixed the one "fire and forget" event sink so it can't quietly eat all your memory, and made
its documentation tell the truth. `ChannelEventSink` is the non-blocking sink: you hand it an event and it
returns instantly, never blocking your hot path, while a background worker writes the events durably. Two
things were wrong (cross-model finding M-01). First, the queue behind it was *unbounded* - if the durable
writer fell behind (a slow disk, an fsync-heavy store), the backlog grew without limit until the process ran
out of memory. Second, its docs promised "lossless" delivery, which was never true: it already dropped events
on a write failure. Now the queue is *bounded* (a generous default, configurable), and when it fills under
sustained overload a further append is *dropped and reported* through the existing degradation callback -
never silently, never by blocking the producer, never by growing memory. The "never throws, never blocks"
promise is unchanged; only the false "lossless" claim is gone. The docs now say plainly: this sink is
best-effort capture, and for a guaranteed-durable write you use the synchronous writer.

**WHY.** For a system-of-record sidecar, an unbounded in-memory queue is a crash waiting to happen, and a
"lossless" label on a sink that can drop events is exactly the kind of overclaim that gets a consumer to build
on a guarantee that isn't there. A bounded queue with a visible drop signal is both safer (memory can't run
away) and honest (you can see when you're shedding load and react). We deliberately did NOT add a durability
acknowledgement to the fire-and-forget path - that would change its non-blocking contract and is a product
decision, so it's recorded as a future option rather than bolted on.

**WHAT IT ACHIEVES.** The sink can no longer exhaust memory under producer overload, drops are observable
instead of silent, and the contract is documented truthfully - proven by a test that stalls the writer, floods
the bounded queue, and asserts every append returns without throwing or blocking while the drops are surfaced
through the callback.

**NOW POSSIBLE.** Point a high-rate producer (a game loop, a busy agent) at the capture sink without fear that
a slow disk turns the backlog into an out-of-memory crash; size the bound to your latency-vs-retention
trade-off; and trust the docs about what the sink does and does not guarantee.

**GAME DEV.** A 60-Hz loop firing telemetry into the sink stays non-blocking, and if the disk stalls the sink
sheds events with a reported drop instead of ballooning memory until the game crashes.

**AI TOOLING.** An agent capturing a high-volume action stream gets a bounded, non-blocking sink that reports
when it has to drop under load, so an overloaded writer degrades visibly instead of taking the host down with
an out-of-memory failure.

## The replica realigns when something else truncates the WAL - ADR-0042 (release-hardening)

**WHAT we did.** Closed a silent data-loss hole in durable replication (cross-model finding M-22). The
replication pump ships the database's write-ahead log (WAL) to an off-machine copy, remembering how far it has
shipped with a simple byte position. That position is only valid as long as the pump is the only thing that
ever shrinks the WAL - which is the intended setup. But if *anything else* compacts the WAL (an out-of-band
operator command, a second connection wired in by mistake), the file gets truncated back toward empty, and the
new events written afterward land at a lower position than the pump's bookmark. The pump would then read "from
my bookmark to the end", find nothing past the end of the now-shorter file, and quietly conclude there was
nothing new - skipping every event written after the truncation while still reporting them as safely shipped.
Now the pump notices the WAL got shorter than its bookmark and *realigns*: it takes a fresh full snapshot and
re-ships from the start, so no event is ever skipped.

**WHY.** A replica that silently drops events is worse than no replica - it reports "durable" for data that
isn't there, so you only discover the loss when you try to restore and come up short. The byte bookmark simply
cannot be carried across a truncation (the bytes it pointed at are gone), so the honest response to a detected
shrink is to start the generation over from a clean snapshot rather than guess. We already had the
"restart the generation" machinery from the earlier fault-recovery work, so the fix reuses it - detect the
shrink, restart, done.

**WHAT IT ACHIEVES.** An external WAL checkpoint can no longer truncate the off-machine copy without the pump
noticing; the durable-position report stops overstating what was shipped. Proven by a test that ships one batch,
forces an external truncating checkpoint on a separate connection, ships a second batch, then freezes the
durable image at that moment (before the clean shutdown flush could paper over the loss) and restores from it:
before the fix exactly the post-truncation batch is missing; after it, every event restores with a valid chain.

**NOW POSSIBLE.** Run the replicated store without fear that a stray maintenance command or a mis-configured
second handle silently eats the tail of your replica - the worst case is a re-snapshot, never lost data.

**SRE / DURABILITY.** The "durably shipped" watermark is now trustworthy even when the WAL is checkpointed
out-of-band: the pump self-heals to a complete generation instead of advancing past frames it never shipped.

## No event slips past the door as it closes - ADR-0043 (release-hardening)

**WHAT we did.** Closed a shutdown-time race that could leave one last event in the local store but missing
from the off-machine replica (cross-model finding M-55). When you close a replicating store, it first runs a
final flush - a clean snapshot that ships everything the replica hasn't seen yet - and only then shuts the
database connection. The trouble was the connection stayed open during that flush, so an event arriving on
another thread at exactly the wrong moment could slip in *after* the final flush had already shipped, get
written locally, and never make it to the replica. Now the store raises a "closing" flag the instant shutdown
begins, before the flush, and every append re-checks that flag once it has the write lock: an event that
arrives during shutdown is cleanly rejected (the store is closing) instead of sneaking in behind the flush.

**WHY.** A replica that's missing the very last event you wrote is a silent durability hole - you'd only find
out when you restored and came up one short. The flush already shipped the true tail; the only correct thing to
do with a write that arrives after it is to refuse it, because the store is on its way out. Rejecting a
write-during-shutdown is also just the honest lifecycle contract: once you've started disposing, the store no
longer accepts writes. The same flag doubles as the guard that makes a second close a clean no-op.

**WHAT IT ACHIEVES.** The final flush is now provably the last word - nothing the local store accepted is left
unreplicated at close. Proven by a test that wedges the pump mid-shutdown (its flush blocked on a stalled sink,
connection still open) and fires an append into that exact window: before the fix the append silently committed
locally; after it, the append is rejected, and restoring the replica shows precisely the events written before
shutdown, not one more.

**NOW POSSIBLE.** Close a replicating store without a last-moment write quietly escaping the replica - the
worst case is a rejected append (the store told you it was closing), never a divergence between what your local
store kept and what the replica holds.

**SRE / DURABILITY.** "Durable up to close" is now literally true even when an append races the shutdown: the
closing fence makes the final flush the complete, authoritative tail.

## Forgetting a stream now takes effect instantly, even mid-read - ADR-0044 (release-hardening)

**WHAT we did.** Closed a narrow timing race in crypto-shredding - the feature that "forgets" a stream forever
by destroying its encryption key (cross-model finding M-32). To keep reads fast, the store caches each stream's
unwrapped key in memory so it only has to unwrap once. When you shred a stream, two things must happen: the
stored key is nulled out in the database, and the cached copy is thrown away. The trouble was these happened as
two separate steps, so for a brief moment the database said "forgotten" while the in-memory cache still held -
or could still load - the live key, letting a concurrent read decrypt a stream that was supposed to be gone.
Now both steps happen as one indivisible action under a single lock: the moment the database tombstone is
written, the cached key is already being discarded in the same breath, so no read can slip a stale key into the
gap.

**WHY.** "Forget this data" has to mean it - a stream that's still readable for a few microseconds after you
shredded it is a real (if brief) erasure failure, the kind that matters for a right-to-be-forgotten request. A
read that was already underway before the shred is fine (it's correctly ordered before the deletion), but no
*new* read may pick up the key once the shred has landed. Doing the database tombstone and the cache eviction
together, under the same lock, makes those the only two possible outcomes - never a stale-key leak in between.
We kept the lock ordering identical to the existing read path, so there's no risk of deadlock.

**WHAT IT ACHIEVES.** A shred is now atomic with respect to readers: concurrent reads see either the live data
(if they started first) or the forgotten marker (if they started after), and never a stale live key after the
shred. Proven by a stress test that primes the key into the cache, then hammers the stream with several reader
threads while shredding it: before the fix the readers caught the cache handing back the live secret after the
shred had visibly taken effect; after the fix, never - and the forgotten stream always ends as the marker with
the rest of the log intact.

**NOW POSSIBLE.** Shred a stream in a live, concurrently-read store and trust that "forgotten" is effective the
instant the shred returns - no window where a racing reader can still decrypt what you just erased.

**SECURITY.** The erasure boundary is now race-free in-process: a shred can run against a busy store without a
concurrent read briefly resurrecting the destroyed payload. A shred is a cryptographic mechanism, not a
compliance guarantee (see `SECURITY.md`).

## The network-share guard can now fail closed when it's unsure - ADR-0045 (release-hardening)

**WHAT we did.** Strengthened the safety check that refuses to use SQLite's write-ahead log (WAL) on a network
share, where WAL can silently corrupt data (cross-model finding M-41). The check probes the filesystem with
managed .NET APIs, but those can't always classify exotic mounts - a container volume, an unusual FUSE mount, a
path the probe simply can't place. Before, any such "I don't know" answer was quietly treated as "local, go
ahead", so a WAL on a hidden network mount could slip through undetected. Now the probe gives a three-way
answer - definitely network, definitely local, or *uncertain* - and a new opt-in setting,
`FailClosedOnNetworkProbeError`, lets you say "if you're not sure it's local, refuse." The default is unchanged
(uncertain still proceeds, so a probe hiccup never blocks a normal local store), but even then the uncertainty
is now surfaced as a warning instead of swallowed, so an operator on tricky infrastructure can notice and turn
on the strict mode.

**WHY.** "Fail open" is the right default - you never want a flaky filesystem probe to stop a perfectly good
local database from opening. But for someone running on infrastructure where a path could genuinely be a hidden
network mount, silently proceeding is the dangerous choice, and they had no way to ask for the cautious one. The
fix keeps the safe default for everyone while giving the people who need it an explicit, documented way to fail
closed on uncertainty - and a confirmed network share is still refused regardless. Making the detector's
"I don't know" a distinct, visible state (rather than a silent "local") is what makes both behaviors possible.

**WHAT IT ACHIEVES.** The network-WAL guard now distinguishes "proven local" from "couldn't tell", proceeds by
default but warns on the latter, and refuses it outright when the consumer opts in. Proven by deterministic
tests covering every branch - confirmed-network refused, uncertain-proceeds-with-warning by default,
uncertain-refused under the opt-in (with an actionable error), the explicit override still winning, a non-WAL
mode never refused, and the real probe correctly reporting an in-memory and a local temp path as local.

**NOW POSSIBLE.** Run on containers or exotic mounts and choose your risk posture: stay fail-open (the default,
with a heads-up warning when detection is uncertain) or opt into fail-closed so an unclassifiable path can never
silently get a corrupting WAL.

**CROSS-PLATFORM / SRE.** The WAL-on-network safety net is now tunable for environments where the managed
filesystem probe can't see through the mount - refuse-on-uncertain is one flag away, without sacrificing the
never-block-a-local-store default everywhere else.

## Integrity verification now reads from a single instant - ADR-0046 (release-hardening)

**WHAT we did.** Fixed a false alarm in the integrity check (cross-model finding M-38). `VerifyIntegrity`
recomputes the whole tamper-evident chain and then cross-checks the committed "head anchor" that proves the
newest events weren't quietly dropped. That check is several database reads in a row - scan the rows, read the
real head, read the recorded anchor - and on a busy store those reads were each taking their own momentary
view of the database. So if another thread appended an event in the split-second between "scan the rows" and
"read the head", the check could see the rows as they were a moment ago but the anchor as it is now, conclude
the two disagreed, and wrongly report that the log's tail had been truncated - on a log that was completely
intact. The fix wraps the entire verification in one read transaction, so every read sees the exact same
point-in-time snapshot. The verdict is now consistent; a genuine edit, a real truncated tail, or a rewritten
head is still caught and still pinpointed to the exact sequence where it diverges.

**WHY.** An integrity oracle that cries wolf is worse than useless - if a clean log can randomly fail
verification just because something was being written at the same moment, operators learn to ignore the alarm,
and then they ignore it when it's real. The chain and the anchor are always consistent with each other at any
commit boundary (every append re-stamps the anchor in the same transaction as the row it adds), so any
disagreement the checker saw was an artifact of reading the two halves at different instants, never a real
defect. Reading everything from one snapshot makes the check report what's actually true.

**WHAT IT ACHIEVES.** `VerifyIntegrity` now returns a point-in-time-consistent verdict even while appends are
landing concurrently: no false truncation or divergence reports on an intact log, and no loss of detection for
real tampering. Proven by a regression that hammers verification on a keyed, anchored file store while a writer
appends hundreds of events - every verdict must come back valid - paired with a test confirming a genuine
out-of-band edit is still caught at its exact sequence. The existing chain, corruption, cross-process, and
encrypted-verify suites stay green.

**NOW POSSIBLE.** Run integrity verification on a live, actively-written store - a scheduled audit sweep, a
health probe, a "verify before backup" step - and trust the result without first quiescing writes.

**SRE / DURABILITY.** Continuous integrity monitoring is now safe to run against a hot log: the checker no
longer races its own reads into a phantom truncation report, so an alert from it means a real problem worth
waking up for.

## Resuming from a snapshot now reads one snapshot, not all of them - ADR-0047 (release-hardening)

**WHAT we did.** Made snapshot-accelerated replay fetch only the single snapshot it actually resumes from
(cross-model finding M-25). A projection that has been running a while accumulates many snapshots - periodic
checkpoints of its state so replay can skip ahead instead of folding from the beginning. To resume "as of"
some point, the replayer needs the newest snapshot that doesn't overshoot that point. It used to get this by
asking the store for the FULL list of snapshots and then picking the best one - which meant the database
loaded and decoded every snapshot's state blob (each of which can be large) just to throw all but one away.
We added a targeted lookup, `TryLoadLatestBefore`, that asks the store directly for "the newest snapshot at or
below this sequence." On the SQLite store that's a single indexed row read, so exactly one blob comes off
disk. The replayer now uses it on the resume path.

**WHY.** This waste lands on the worst possible path: cold startup and time-travel, the moments a snapshot
exists precisely to make fast. Loading N big blobs to use one turns an O(1) lookup into an O(N) allocation
that grows every time another snapshot is taken - the opposite of what snapshots are for. A database can find
the one row we want with an index seek; there was no reason to hand the whole set up to the application and
sort it there. The selection rule is unchanged - same snapshot chosen, same resulting state - only the cost of
finding it dropped.

**WHAT IT ACHIEVES.** Resume-from-snapshot reads exactly one snapshot blob regardless of how many are stored.
Measured against the real store with forty 4-KiB snapshots, the resume read dropped from ~160 KB (load them
all) to 4 KB (load the one) - a 40× reduction that scales with both the snapshot count and the blob size.
Proven by a counting store that confirms exactly one blob is materialized with fifty snapshots present (and
the old full-list call is never made), by correctness tests showing the resumed state equals a full fold to
the target, and by cross-implementation parity tests so the in-memory test double can't drift from the real
store. The change is purely additive - one new lookup method; the existing snapshot API and on-disk format are
untouched.

**NOW POSSIBLE.** Keep snapshots frequent and fat without taxing every cold replay: the resume cost no longer
scales with how many snapshots have piled up, so a long-lived projection's startup stays quick.

**GAME DEV.** A save file that has been checkpointing for a hundred hours can load to any past moment without
the engine slurping in every old checkpoint first - it pulls the one save it needs and replays forward from
there.

## The everyday rebuild now refuses to lie about a truncated log - ADR-0048 (release-hardening)

**WHAT we did.** Closed a silent-wrong-answer footgun in `Rebuild`, the most-copied way to fold an event log
back into a projection (cross-model finding N-01). Metatron lets you scavenge old events you no longer need -
`TruncateBelow` physically drops the prefix once a snapshot covers it. The sibling method `RebuildTo` already
noticed when the events it needed had been truncated away and refused loudly. But plain `Rebuild` - the one in
every README snippet and sample - just folded from whatever was left, so after a truncation it quietly handed
back a projection missing its oldest history, with no error to tell you the number was wrong. We gave `Rebuild`
the same retention check `RebuildTo` has, sharing one guard so the two can't drift: a from-scratch rebuild over
a truncated prefix now throws the same `TruncatedHistoryException`, naming the lowest surviving sequence,
instead of silently returning partial state. The fix reaches `RebuildAll` and the snapshot-resume fallback for
free.

**WHY.** A foundation that sells "reconstruct any past state exactly" must not let its most-reached-for method
return a confidently-wrong state. The leniency was never a feature - it was the absence of a check the guarded
sibling already proved was needed; a partial fold after truncation is a bug, not a best-effort. Refusing loudly
(with a typed exception a consumer can catch precisely) turns a silent data error into an obvious, handleable
one, and it points the caller straight at the fix: resume from the covering snapshot the truncation already
required to exist.

**WHAT IT ACHIEVES.** `Rebuild`, `RebuildAll`, and `RebuildFromSnapshot`'s no-snapshot fallback all fail loud
when the prefix they need was scavenged, and only then - an intact log, the empty-state rebuild, and a snapshot
resume that legitimately carries the dropped prefix are all unaffected. Proven by tests that truncate a log and
assert the from-scratch rebuild now throws where it used to return a short sum, alongside tests that confirm the
guard stays silent on intact and empty logs. No public surface changed; the guarded sibling's duplicated check
was deleted in favor of the one shared helper.

**NOW POSSIBLE.** Trust a bare `Rebuild` after running maintenance: if the events are gone, you get a clear
exception telling you to resume from a snapshot, never a plausible-looking projection that quietly dropped its
own history.

**GAME DEV.** Compact an old save by scavenging ancient events, then load it the easy way - if the snapshot
that was supposed to cover the dropped turns is missing, the game gets a loud "this save can't be fully
rebuilt" instead of silently booting a character who lost their early progress.

## Closing the store no longer kills the live view - ADR-0049 (release-hardening)

**WHAT we did.** Removed a hidden teardown-ordering trap around the in-process notifier (cross-model finding
M-58). The notifier delivers "the log advanced" signals on a background thread, and the textbook use is a
subscriber that, on each signal, folds the store up to date - so the subscriber READS the store. If you closed
the store before the notifier, a signal already in flight could read the just-closed store and throw, which the
notifier quietly catches as a degradation: the auto-updating view simply stops, with no obvious error. Avoiding
that meant disposing the notifier before the store - a rule documented in the quickstart but easy to get wrong,
and one sample modeled the opposite order. We made the order not matter: the store now DRAINS the notifier as
part of its own shutdown (a new `Quiesce` call that waits for any in-flight callback to finish) before it closes
its connection, while it has already stopped accepting new writes. A late callback can no longer touch a closed
store. The samples were fixed and the contract documented both ways.

**WHY.** A lifecycle rule you can only discover by reading a comment - and that fails silently when you break it
\- is a footgun, not a contract. The safe behavior should be the default, achieved by the component that knows
when it is closing. The store already knows how to quiesce its other background machinery (the replication pump)
on dispose; teaching it to also drain the notifier it was handed is the same discipline, and it turns a
silent-failure ordering dependency into a safety net that holds regardless of dispose order.

**WHAT IT ACHIEVES.** Disposing the store before or after the notifier is now equally safe: an in-flight
notifier callback always runs against an open store, so the live view never dies quietly at shutdown. A new
`Quiesce` on the notifier drains pending deliveries without disposing it - a reusable primitive any host can
call before closing a resource its subscribers read. Proven by a test that holds a store-reading callback in
flight while disposing the store and asserts no degradation occurs (it fails without the fix), plus tests that
`Quiesce` drains-without-disposing, returns immediately when idle, and that a custom notifier with no drain hook
still closes cleanly. The append and delivery hot paths are unchanged.

**NOW POSSIBLE.** Wire the notifier-plus-pump "self-updating view" without memorizing a dispose-order rule:
tear the pieces down in any order and the view stays consistent to the last event, never silently stalling
because a shutdown raced a delivery.

**AI TOOLING.** An agent host that keeps a projection live off the notifier can shut a session's store down on
its own schedule without a stray background callback faulting on a closed store - the store waits for the
in-flight update before it closes.

## The key providers behave the same on every OS - ADR-0050 (release-hardening)

**WHAT we did.** Tidied two cross-platform rough edges in the OS-keystore key providers (cross-model findings
N-18 and N-19). The macOS and Linux providers already refused to construct on the wrong operating system with a
clear "this needs macOS / Linux" error; the Windows DPAPI provider did not - it would build fine on a Mac or a
Linux box and then fail confusingly deep inside Windows-only crypto at the first key request. Now it fails the
same way the others do, immediately and clearly, the moment you construct it off Windows. Separately, the Linux
provider hard-coded the exact filename of the system secret-storage library; on a distribution that ships a
newer version of that library, or only the developer symlink, it would report the library missing even though it
was installed. It now tries an ordered list of the known names and uses the first that loads.

**WHY.** A foundation that advertises "works on Windows, macOS, and Linux" should fail the same understandable
way everywhere when it is misused, and should load the platform's libraries however that platform happens to
name them. An error that surfaces at construction, naming the required OS, is far easier to diagnose than one
that erupts later from inside a native call; and pinning a single library filename is brittle precisely because
distributions version those files differently. Both fixes make the providers behave the way a portable library
is expected to.

**WHAT IT ACHIEVES.** All three OS-keystore providers now fail loud and early with the same kind of error when
constructed on the wrong platform, and the Linux provider loads its native dependencies across more
distributions without any configuration. Proven by extending the existing off-platform guard test to cover the
Windows provider too (it runs the real assertion on whichever OS the suite is on); the Linux happy-path and
fail-closed suites stay green because the new library-name fallback is transparent wherever the previously-pinned
name was already present. No public API changed.

**NOW POSSIBLE.** Reach for any OS-keystore provider on any platform and get a clear, immediate error if it is
the wrong one - and run the Linux provider on a wider range of distributions without hitting a "library not
found" wall when the library is actually there.

**CROSS-PLATFORM.** The provider that stores keys in the Linux Secret Service is no longer tied to one exact
library filename, so a distro on a newer ABI or shipping only the unversioned symlink works out of the box.

## A footnote, applied: the quickstart's live view now proves it caught up (M-57)

The guided quickstart's self-updating view step printed the view's position immediately, but the underlying
notification is delivered on a background thread - so the printed number could lag the true state, quietly
teaching the wrong mental model. Using the same drain primitive added in ADR-0049, the quickstart now waits for
the background delivery to finish (while the subscription is still live) and asserts the view has reached the
log head before printing - so the "it caught up on its own" claim is now self-verifying, never a stale snapshot.

## Compressed reads no longer queue behind one lock - ADR-0051 (release-hardening)

**WHAT we did.** Removed a process-wide lock that was quietly serializing all payload compression and
decompression (cross-model finding M-13). When compression is enabled, every event's payload is squeezed with
zstd on write and expanded on read. The codec protected the compression library with a single global lock
around both directions, on the belief that the library had shared internal state that would corrupt if two
threads ran at once. We tested that belief directly - thousands of concurrent compress/decompress round-trips
on separate instances - and it does not hold: the library is fine across distinct instances; only sharing one
instance between threads is unsafe. So we dropped the global lock and instead give each thread its own
compressor and decompressor. Now reads on different threads decompress genuinely in parallel.

**WHY.** The store's headline concurrency promise is that readers never block each other or the writer - but a
single lock around every decompression broke exactly that whenever compression was on: concurrent readers all
queued through one lock and decompressed one at a time. The lock was guarding against a race that, on
measurement, does not exist. Confining an instance to one thread removes the only real hazard (sharing) without
any lock, so the promise holds again. Verifying the library's behavior by running it - rather than trusting the
cautious comment - is what made the safe simplification possible.

**WHAT IT ACHIEVES.** Concurrent decompression scales across threads again: a decode-heavy concurrency benchmark
ran about five times faster after the change (around 226 ms down to 46 ms for the same work), with
single-threaded speed unchanged or slightly better because each thread now reuses its instances instead of
allocating per call. Proven correct by a test that hammers encode-then-decode across sixteen threads and
requires every round-trip to come back byte-identical, plus a test that interleaves two compression levels on
one thread to exercise the per-thread rebuild. No compressed bytes, codec marker, or on-disk format changed, so
every previously-written compressed row still reads back exactly.

**NOW POSSIBLE.** Turn on payload compression in a read-heavy, multi-threaded service without the decompression
step becoming a single-threaded bottleneck - compressed-at-rest and concurrent-readers are no longer at odds.

**AI TOOLING.** An agent host replaying many compressed projection streams in parallel - or serving several
concurrent reads of a compressed log - gets real parallelism on the decompress step instead of a hidden
one-at-a-time queue.

## A deleted anchor can no longer launder a truncated tail - B-03 (release-hardening)

**WHAT we did.** Closed a bypass in the tail-truncation guard (cross-model finding B-03, flagged
independently by three of the audit models). The head anchor (ADR-0025) is a committed record of the log's
true head that catches the newest events being dropped. The hole: an old log that predates the anchor adopts
one automatically the first time it is opened under the new version - but the original code adopted the
anchor whenever it was *missing*, not only during a genuine first-time upgrade. So an attacker could delete
the newest rows **and** delete the anchor row, reopen, and watch the store re-bless the shorter log as
legitimate - `verify` then passed and the loss was invisible. Now adoption is gated on the schema version
read *before* migrating: only a true pre-anchor upgrade (the log had never reached migration #8) seeds an
anchor. On an already-migrated log a missing anchor is treated as what it can only be - out-of-band tampering
\- and `VerifyIntegrity` fails closed on a non-empty log carrying no anchor row.

**WHY.** For a foundation whose headline is "prove nothing was tampered with," a path that turns a deleted
tail into a clean bill of health is the worst kind of bug: it doesn't break, it *lies*. The fix keeps the
zero-ceremony upgrade for honest legacy databases (they still adopt an anchor and gain protection on first
open) while removing the only move that abused it.

**WHAT IT ACHIEVES.** Tail-truncation laundering by deleting the anchor no longer works. A genuine
pre-feature log still verifies and quietly gains tail-protection on first open; an already-protected log
whose anchor vanished now fails loudly instead of silently re-anchoring at the truncated head. Locked down by
a regression that performs the exact attack (drop the newest rows + the anchor on a migrated store, reopen,
require `VerifyIntegrity` to fail) alongside a real legacy-fixture test proving the honest-upgrade path still
passes. The behavioral contract is recorded in `docs/specs/metatron-hash-chain.md` (Adoption + Verification);
no public API or on-disk format changed.

**GAME DEV.** The "the end of my save is intact" guarantee from the head anchor now holds even against
someone who knows to delete the anchor too - a tampered save with its newest turns lopped off can't pass
`verify` by also stripping the tail-protection marker.

**AI TOOLING.** An agent's audit book can't be quietly shortened - trimming the final, often most
consequential, steps and then deleting the anchor to cover it is exactly the laundering this closes; the
missing anchor on a migrated book is now a hard failure, not a shrug.


## Cheap incremental integrity verification: O(1) head check + watermark-driven walk - ADR-0052, shipped in 0.27.0

**WHAT we did.** Exposed two new O(1) read-only accessors on `SqliteEventStore`: `VerifyHead()`, which factors
the ADR-0025 head-anchor check out of `VerifyIntegrity` into a standalone single-call surface, and
`ChainHashAt(sequence)`, a per-row chain-hash point lookup. Documented `VerifyIntegrity(fromSequence)`'s
watermark-driven incremental semantics as a supported consumer pattern. Added `--head` to the `metatron verify`
CLI to run the O(1) check directly from the terminal. Nothing about `EventEnvelope`, the NDJSON trace, the
replay goldens, or the `VerifyIntegrity` signature changed - this is purely additive.

**WHY.** The full `VerifyIntegrity()` walk is O(N) - it reads every row to recompute every chain hash. That is
the right backstop, but it is too expensive to run on every live-watch tick of a large log. Both cheaper checks
were already latent in the design: the head-anchor check (ADR-0025) is inherently O(1) and was already embedded
inside the full walk, and `VerifyIntegrity(fromSequence)` already walked only a range - but neither was a
first-class callable surface a consumer could reach without running the entire walk first. Factoring them out
makes the cheap path reachable independently. The key design constraint: the per-row chain hash digests STORED
payload bytes (post-encryption, post-compression - ADR-0018), so a consumer reading decrypted logical envelopes
cannot recompute it; the incremental content check must stay inside the adapter where the stored bytes live.

**WHAT IT ACHIEVES.** A live integrity watch can now run per-tick at O(1) + O(delta) instead of O(N): call
`VerifyHead()` to catch tail-truncation and head-regression in one read, then `VerifyIntegrity(watermark + 1)`
to check any new rows since the last clean verify. Advance the watermark (`HeadSequence` + `HeadChainHash` from
a clean `VerifyHead()`) after each clean tick, and keep a periodic full `VerifyIntegrity()` as the deep
backstop. The honest boundary is stated everywhere it matters: the per-tick check catches truncation, regression,
and any content rewrite at or after the watermark; a retroactive edit below the watermark waits for the full
walk. No new detection capability versus ADR-0017/0025 - the same threats, reachable through cheaper APIs.

**NOW POSSIBLE.** A [internal project] watcher (or any consumer) can re-verify the tail of the log on every agent step
without walking the whole history - O(1) for the head + O(new rows) for the frontier - and reach for the full
walk only on a schedule. The `metatron verify --head` CLI option lets an operator sanity-check the tail in one
O(1) read, without a full chain walk, from the terminal.

**AI TOOLING.** An agent host that re-checks its action log's integrity on every step can now afford to do it:
the O(1) head check catches a truncated tail in microseconds regardless of how long the log is, and the
incremental walk covers only the new entries since the last verified point - not the entire history every time.

## A restored replica can't silently come up short - ADR-0053, shipped in 0.28.0

**WHAT we built.** A completeness check on restore. Durable replication (ADR-0029) ships the database as
*generations* - a base snapshot plus the write-ahead-log frames after it - and restore rebuilds from the
newest one. We added a small per-generation **watermark**: the highest event position a complete restore of
that generation must reach. The replication pump records it once a generation's frames are durable; on
restore, the store opens the rebuilt database and, if its head falls *below* that watermark, refuses with a
clear `IncompleteRestoreException` instead of starting up. A generation written by an older sink that records
no watermark restores exactly as before.

**WHY.** A restore that applied a base but lost its frames - a partial transfer, a base-only generation -
comes up at an *older but internally-consistent* state. The hash chain over it verifies, the head anchor
matches that (shorter) head, so the integrity check *blesses it*: the operator believes they restored to
"now" and silently got "a while ago." Integrity verification proves the bytes are self-consistent, not that
they are *complete* - nothing recorded how far the generation was supposed to reach. The cross-model
pre-release audit flagged this as the one durability gap ADR-0029 had explicitly left for later.

**WHAT IT ACHIEVES.** An incomplete or stale restore now fails loudly and closed rather than starting at a
silently shorter state. The same guard tightens tamper handling: a tampered frame that SQLite truncates away
now also falls below the watermark, so a tampered generation is refused rather than admitted as a valid-but-
shorter prefix - both guarantees hold at once. The change is additive and non-breaking: the sink port grew
two default-implemented methods, so existing custom sinks compile and run untouched (they simply restore
unguarded, as today). Scope was kept deliberately tight - the watermark is a head *position*; binding the
head's hash as well is noted as a later hardening.

**NOW POSSIBLE.** An operator restoring from a backup after a wiped disk gets a hard, actionable failure if
the archive was incomplete - "this generation expected head 5,000 but reconstructed to 3,200; fetch a
complete one" - instead of a quietly truncated ledger that looks healthy. Backup verification stops trusting
"it opened and verified" as proof of completeness.

**GAME DEV.** Restoring a cloud save whose upload was interrupted no longer silently loads a stale checkpoint
that passes every integrity check - the load fails closed and tells the player the save was incomplete,
rather than rolling their progress back without warning.

**AI TOOLING.** When an agent's replicated action log is restored from a partial archive, the restore refuses
rather than coming up missing its most recent steps - so an agent never resumes from a silently truncated
memory that looks intact.

## Write a whole burst in one durable commit - ADR-0056, shipped in 0.31.0

**WHAT we built.** A batch append: `Append(IReadOnlyList<EventData>)`. Until now every event was its own
transaction - one chain link, one head-anchor update, one fsync apiece - so a producer that emitted many
events at once paid the disk's flush cost per event. The batch commits the whole list under **one** transaction,
**one** chain walk, **one** head-anchor update, and **one** fsync. Sequencing within the batch is contiguous
and assigned by the same single writer, so the result is byte-for-byte what appending those events one by one
would have produced - the same sequences, the same tamper-evident chain, the same head anchor. It is
**all-or-nothing**: if any event in the batch is invalid, the whole batch rolls back and the log is untouched.

**WHY.** High-rate producers - a 60 Hz game loop, an agent turn that emits a dozen events - were capped at the
disk's fsync rate, because durability ("blocks until durable") means a real flush per commit and a flush is
milliseconds. Paying that per event throttles a burst to the flush rate no matter how fast the producer is.

**WHAT IT ACHIEVES.** The throughput ceiling rises with batch size: the fixed flush cost is amortised across
the whole batch instead of charged to each event. Measured on the developer workstation (NVMe, synchronous
durability on), appending 2,000 events one by one ran at roughly **840 events/second**; the same 2,000 as a
single batch ran at roughly **71,000 events/second** - about an **85× speedup**, the difference between 2,000
fsyncs and one. (A figure for one machine, not a guarantee - durability cost is hardware-bound.) Durability
and ordering are unchanged: the batch still blocks until the one commit is fsynced, and a failure still throws.

**NOW POSSIBLE.** A producer can hand Metatron a frame's worth - or a turn's worth - of events and have them
land together, durably, at memory speed rather than flush speed, without giving up the single-event guarantees.

**GAME DEV.** A physics tick that produces twenty events (positions, collisions, score) writes them in one
durable commit instead of twenty - the simulation loop is no longer gated by the save disk's flush latency.

**AI TOOLING.** An agent turn that records several steps - tool call, observation, decision - commits them as
one atomic, durable unit, so a crash mid-turn leaves either the whole turn or none of it, never half.

## An awaitable, durable append and a streaming read for async hosts - ADR-0058 / ADR-0060, shipped in 0.31.0

**WHAT we built.** Two things for hosts that are async top to bottom (an MCP server, a web handler, an agent
runtime). First, an **async durable writer** (`IAsyncEventWriter` / `DurableChannelWriter`): `AppendAsync`
returns a task that completes only once the event is **durably written** and **faults** - with the real
exception - on failure. It is genuine async, not a thread-pool thread parked on the fsync: the append is
enqueued to the existing single background writer and a per-append completion is signalled when the row is
durable. Under load it waits for a free slot rather than dropping (unlike the fire-and-forget capture sink),
and a cancellation token cancels only the wait to enqueue, never an append already in flight. Second, **async
streaming reads** (`ReadFromAsync` / `ReadStreamAsync`) that yield events one bounded page at a time, so a
cold fold over a huge log never materialises the whole tail in memory.

**WHY.** The writer trio had no *async + durable + throws* mode. An async host needing an awaitable append that
surfaces failure had only bad options: call the synchronous `Append` and block a thread-pool thread through the
fsync (sync-over-async starvation under load), or use the fire-and-forget sink, which never throws and can
silently drop. Neither is acceptable for a flight recorder. And on the read side, a large fold returned the
whole result as one list - RAM proportional to event count.

**WHAT IT ACHIEVES.** An async host gets an `await`-able durable append that propagates `ConcurrencyException`
and every other failure, with no fake async and no thread-pool starvation - ordering and the globally monotonic
sequence are identical to the synchronous path, because the same single writer still assigns sequence in drain
order, so the replay oracle is unaffected. The streaming reads keep a fold's peak memory at one page (1,000
events) regardless of log size; SQLite has no async I/O, so the honest benefit is bounded memory, cooperative
cancellation, and an awaitable shape - each page's synchronous read is advanced on the thread pool so the
caller's async context stays free. The synchronous reads and writers are untouched; everything here is additive.

**NOW POSSIBLE.** A server can `await store.AppendAsync(evt)` and know the event is on disk when the task
completes, and `await foreach` a million-event replay without the read spiking memory - both from inside an
async request handler, without blocking a thread or loading the whole log.

**GAME DEV.** A networked game server's async request loop can persist a player action and await its durability
before acknowledging the move, without tying up a worker thread on the disk flush.

**AI TOOLING.** An MCP server ([internal project] is exactly this) can record an agent's action and await durable
confirmation before reporting success, and can replay a long action history as a bounded async stream - folding
state without loading the entire run into memory at once.

## Replication hardened for real-sized, encrypted databases - ADR-0072 / ADR-0068 / ADR-0071, shipped in 0.32.0

**WHAT we built.** Three fixes to durable replication (the feature that ships the database's own encrypted bytes
to a backup target so the ledger survives a wiped disk), found by a multi-model audit. (1) **A streamed base
snapshot** (ADR-0072): the periodic full-database "base" is now read in bounded chunks, *off* the write lock,
under a database read-transaction that pins a consistent point-in-time view - instead of slurping the whole file
into one array while every writer was frozen. (2) **An interface-driven notifier** (ADR-0068): the background
copier is now woken through the `IEventNotifier` *port*, so a consumer's own notifier works - it was wired to the
one shipped class and threw at runtime otherwise. (3) **A single-open WAL read** (ADR-0071): the write-ahead-log
tail is measured and read through one file handle, closing a check-then-read timing window.

**WHY.** ADR-0072 supersedes ADR-0059, which had prescribed SQLite's Online Backup API for the base. On
implementation that was found to be the wrong tool here, two ways, both verified: the shipped driver's
`BackupDatabase` blocks all writers for the whole copy (so it does *not* deliver the promised no-freeze), and -
the load-bearing reason - the pinned ChaCha20 cipher derives its key from a **random per-database salt** stored
in the file. The Online Backup API writes a *new* database with a *fresh* salt, after which the source's own
encrypted write-ahead-log frames no longer decrypt against that base. A throwaway spike proved it: the restore
came up `SQLITE_NOTADB`. So the base must be the **raw bytes**, which preserve the salt - written down now as an
invariant so no future "cleaner copy API" silently re-breaks it. The old approach also capped a single array near
2 GB (and thrashed the Large Object Heap), and froze appends for the entire copy.

**WHAT IT ACHIEVES.** A multi-gigabyte encrypted database now replicates without a memory ceiling and without
freezing writes for the copy: appends keep flowing to the write-ahead-log while the base streams, and the
read-transaction keeps that base internally consistent even if a checkpoint runs at the same moment. The one
honest cost - recorded plainly - is that the log can't fully checkpoint until the snapshot read closes, so a huge
database under a heavy write rate sees temporary log growth during the snapshot, which clears afterward. The
"replicate the physical bytes" guarantee (encryption and the tamper-evident chain preserved byte-for-byte) now
holds for real-sized databases, and replication is driven through an honest interface rather than a concrete type.

**NOW POSSIBLE.** A production-sized encrypted ledger can be continuously replicated to a backup target and fully
restored after a disk loss, with writers never stalling for the snapshot; and a host can supply its own
notification mechanism without breaking the copier.

**GAME DEV.** A live game's save database can be mirrored to a backup while players keep playing - the save isn't
locked for the duration of the copy, and the mirror is a faithful encrypted twin that restores intact after a
disk failure.

**AI TOOLING.** An agent's long-running, encrypted action log can be streamed to durable backup without pausing
the agent or blowing up memory on the copy, and the host's own event-notification plumbing drives the backup
instead of being forced to use the bundled one.

## Tracing cause and effect becomes a lookup, not a scan - ADR-0057, shipped in 0.33.0

**WHAT we built.** Two read ports on the log: `ReadByCorrelation` returns every event of one originating
request, run, or session (all the events that share a correlation id, across streams, in order); `ReadById`
fetches the single event by its id - the primitive for following one event's *causation* pointer back to the
event that caused it. A partial database index backs the correlation read so it is a direct indexed lookup rather
than a walk of the whole log, and there is an async, internally-paged twin so a large correlation streams with
bounded memory.

**WHY.** Correlation and causation ids had been recorded since ADR-0011 and folded into the tamper-evident chain
since ADR-0017 - trustworthy, but *unreachable*: tracing a chain of cause and effect meant scanning the entire
log with no index and no read method. The README's "trace cause and effect" headline had no query path behind it.

**WHAT IT ACHIEVES.** The recorded causality becomes queryable: pull a whole request's events with one indexed
read, or hop from an event to its cause by id. Deliberately just *read ports* in the same family as the existing
stream reads - not a query language, not an HTTP or GraphQL layer; the scope boundary holds.

**NOW POSSIBLE.** A consumer can reconstruct exactly what one user action set in motion across many streams, and
walk a causation chain link by link, without building its own secondary index.

**GAME DEV.** "What did that one player command actually trigger?" - tag every event of a turn with the turn's
correlation id, then read them all back in order to replay or debug the turn, no full-save scan.

**AI TOOLING.** An agent run tags every tool call, observation, and edit with the run's correlation id; the trace
UI loads a whole run with one lookup, and "what caused this file edit?" follows the causation id straight to the
decision that produced it.

## Busy and corrupt stop looking alike - ADR-0062, shipped in 0.33.0

**WHAT we built.** Brief write contention - another writer (often another process) holding the database's write
lock - now surfaces as a dedicated, **retryable** `StoreBusyException` instead of a generic timeout that was
indistinguishable from a corrupt file. (The wait itself, `PRAGMA busy_timeout`, shipped in 0.28.0; this is the
typed-error half the decision also called for.) The error message is actionable, and it derives from the timeout
type it replaced, so existing catch sites keep working.

**WHY.** A consumer catching the old generic timeout could not tell "someone else was mid-write, just retry" from
"the file is damaged" - two situations with opposite responses looked identical. The honest contention case
deserved its own catchable type.

**WHAT IT ACHIEVES.** "Busy" and "corrupt" are now different types: busy is caught and retried, corruption is not
mistaken for it. It costs nothing on the uncontended path and changes no behavior beyond the exception's type.

**NOW POSSIBLE.** A consumer can write a precise `catch (StoreBusyException) { retry(); }` without also swallowing
unrelated failures, and surface a real corruption error to an operator instead of silently retrying it forever.

**GAME DEV.** Two processes briefly racing on one save file (the game and a companion tool) now get a clean
"retry me" signal on contention, not a scary timeout that reads like a corrupted save.

**AI TOOLING.** An agent whose hook process and main loop both append to one ledger can retry the rare lock clash
deliberately, while a genuinely damaged ledger still fails loudly instead of being papered over by the retry.

## Snapshots that refuse to be misread - ADR-0064, shipped in 0.33.0

**WHAT we built.** A snapshot - the periodic saved state that lets replay resume without folding from the
beginning - now carries an optional, consumer-declared **state version**. On restore, Metatron compares the
version stored with the snapshot to the projection's current version and, on a mismatch, refuses loudly (a typed
exception) and forces a full rebuild from events, rather than loading a stale-format blob into changed code.

**WHY.** A snapshot is opaque bytes Metatron never inspects. After a projection's state shape or fold logic
drifts, an old snapshot would restore into the new code and keep folding *wrong-but-plausible* state - silently,
and worse after a truncation where the original events are gone. Events already had upcasting to handle format
drift; snapshots had no equivalent safety.

**WHAT IT ACHIEVES.** A stale-format save is caught instead of silently misread - the same fail-closed stance as
the rebuild guard (ADR-0048). The default version `0` is the legacy/unversioned policy, so every existing snapshot
and every consumer that never opts in keeps restoring exactly as before; the protection turns on the moment a
consumer bumps its version.

**NOW POSSIBLE.** A consumer can evolve a projection's internal state format and trust that old snapshots are
rejected, not quietly loaded - turning a class of silent corruption into a loud, recoverable rebuild.

**GAME DEV.** Change how the leaderboard's cached state is laid out, bump its version, and any pre-change snapshot
is refused and rebuilt from the match history instead of restoring a subtly wrong board.

**AI TOOLING.** An agent's memory-index projection changes shape between releases; a snapshot from the old release
is refused on load, so the index is rebuilt from the event log rather than coming up plausibly-but-wrongly.

## Write-once retries and exactly-once read models - ADR-0066 / ADR-0065, shipped in 0.33.0

**WHAT we built.** Two paired guarantees. (1) **A consumer idempotency key** (ADR-0066): an optional caller-chosen
id on an event, reused across retries. A second append carrying the same key on the same stream is a defined
no-op that returns the *existing* event - never a duplicate row, never a generic error. (2) **A transactional
checkpoint** (ADR-0065): for a read model co-located in Metatron's own database, a new pump commits the read
model's writes *and* the "processed up to here" checkpoint in **one** transaction, so a crash mid-page rolls back
both.

**WHY.** An append can commit on disk but die before the caller gets the acknowledgement; from the caller's side
it looks failed, so a retry writes the same logical event twice. And a durable projection's "apply" and
"checkpoint" were two separate writes - a crash between them reprocessed the last event (at-least-once), which
corrupts a read model that isn't idempotent. Exactly-once *delivery* is impossible in general; exactly-once
*processing* is achievable only when the work and the checkpoint share one transaction.

**WHAT IT ACHIEVES.** Retries into an ambiguous failure become write-once. A co-located read model gets genuine
exactly-once processing, crash-safe. The other shapes are mapped honestly to existing mechanisms rather than
papered over: an external-store projection is made *effectively*-once by an idempotent apply keyed on the
idempotency key; a side-effecting projection (it sends mail, calls an API) can't be exactly-once at all and dedups
at the sink. A worked, crash-tested sample ships alongside.

**NOW POSSIBLE.** A consumer can safely retry an append after a timeout without bookkeeping, and build a durable
projection that never double-counts across a crash - the two ingredients most event-sourced systems hand-roll.

**GAME DEV.** A flaky network retries an "item purchased" append; the idempotency key makes the second attempt a
no-op, so the player is charged once - and the running balance read model survives a crash without double-spending.

**AI TOOLING.** An agent retries a "memory recorded" write after an ambiguous failure and gets the original event
back, not a duplicate; a co-located summary projection advances its checkpoint and its rows together, so a crash
never replays the last memory into a doubled summary.

## The irreversible delete stops being honor-system - ADR-0070, shipped in 0.33.0

**WHAT we built.** A snapshot-**verified** truncation: a new overload of the log-scavenge operation that reads the
snapshot rows and confirms every projection named must-survive is actually covered through the cut point *before*
deleting anything - refusing, and naming the offending projection, if any is short. The old numeric overload
stays, now explicitly labeled *consumer-asserted* in its documentation.

**WHY.** Truncation permanently deletes events up to a point the caller merely *asserts* is covered by snapshots -
it never checked. A single retention-policy bug (an inflated coverage number) deleted history that nothing could
reconstruct, surfacing much later as an unrecoverable "beyond retained history" error. The *read* side got this
rigor in ADR-0048; the destructive *write* side still trusted the caller on the most irreversible operation in the
system.

**WHAT IT ACHIEVES.** The highest-stakes maintenance op proves the dropped prefix is reconstructable before it
destroys it - turning a class of silent, irreversible data loss into a loud refusal. The cost is reading a little
snapshot metadata on a rare maintenance path; the numeric overload remains for callers who have already proven
coverage themselves.

**NOW POSSIBLE.** A consumer can wire a retention policy that physically reclaims disk and *know* a coverage bug
will be refused rather than silently deleting unrecoverable history.

**GAME DEV.** A long-running world trims old event history to save disk; if a projection wasn't snapshotted far
enough, the trim is refused by name instead of quietly dropping events the world can never rebuild.

**AI TOOLING.** An agent's ledger compaction names the projections that must survive; the compaction proves each
is covered before it deletes, so an over-eager retention setting can't erase memory the agent can't reconstruct.

## The async append finally reaches the multi-process host it was built for - ADR-0073, shipped in 0.34.0

**WHAT we built.** The per-operation event store can now be *awaited*. `SqliteEventStore` - and the in-memory
double `InMemoryEventLog` - gained `AppendAsync` (single, expected-version, and batch) alongside the synchronous
`Append` they already had. The SQLite store runs the exact same durable write on a dedicated background thread and
hands back a `Task` that completes only once the event is on disk and readable, faulting with the real exception (a
version conflict, a busy store) on failure.

**WHY.** The async durable append shipped in ADR-0058 lived only on `DurableChannelWriter` - a long-lived,
single-process writer that caches the chain head in memory. But the one consumer it was built for is multi-process:
a hook process, an MCP server, and a CLI all append to one log, coordinating through a cross-process lock and a
fresh store opened per write so every append reads the real head from disk. A cached-head writer is exactly the
shape that re-forks the chain across processes. So the async append built for that host was unusable by it - it had
a synchronous per-op store and an async channel writer, and needed the *combination* that didn't exist.

**WHAT IT ACHIEVES.** The safe multi-process pattern is now awaitable end to end: open a fresh store under the
consumer's cross-process lock, `await store.AppendAsync(...)`, dispose. Each call reads the committed chain head
fresh under `BEGIN IMMEDIATE`, so it inherits the cross-process no-fork guarantee of the synchronous per-op append
(the seq-66 fix, ADR-0032) unchanged - proven by a three-process race doing nothing but `await AppendAsync`. SQLite
has no real async I/O, so rather than fake it, the blocking commit runs on a dedicated (non-pool) thread: the
caller's thread is freed without starving the thread pool, and because it is the *identical* write path, the
sequence and bytes match `Append` exactly and the replay oracle is untouched.

**NOW POSSIBLE.** An async, multi-process host can record to one shared log with an awaitable, fault-surfacing
durable append - no blocking a request thread through the fsync, no silent drops, no forked chain - and unit-test
that code against the in-memory double, which now carries the same `AppendAsync` surface.

**GAME DEV.** A dedicated-server cluster and a separate match-recorder process both append to one match log; each
awaits its write on its own request thread without forking the shared chain, and the server's async loop never
blocks a frame waiting on disk.

**AI TOOLING.** An agent's hook process, its MCP server, and its CLI all append to one flight-recorder book; each
`await`s a durable write that surfaces failure, coordinated by a cross-process lock, and the integrity chain stays
intact across every process - the exact shape this kernel exists to make safe.

## The first encrypted write to a shared stream stops racing itself - ADR-0074, shipped in 0.35.0

**WHAT we built.** A race-safe per-stream key mint. The first time anyone writes to a new *encrypted* stream,
Metatron mints that stream's private data key and stores it. That store used a plain INSERT that ran outside the
lock serializing the log, so two processes first-touching the same new stream at the same instant both tried to
create the key row - and the loser got a raw database error (`UNIQUE constraint failed: stream_keys.scope`). The
mint is now idempotent: it inserts *on conflict do nothing*, then reads the row back and uses whichever key is
already there. The loser simply adopts the winner's key.

**WHY.** The flaw was found while hardening the new async append (ADR-0073) but it was older than that - present
in the synchronous path too, and reachable by exactly the multi-process hosts this kernel serves. It never
corrupted anything (no forked chain, no torn write, no wrong key) - but it leaked a raw vendor error on a
perfectly legal concurrent first-write, which is both a robustness gap and an ugly error surface.

**WHAT IT ACHIEVES.** Concurrent first-use of a new encrypted stream across processes now just works: both writers
converge on the same key, no spurious failure, no raw SQLite exception escaping. The minted key is byte-identical
either way, so nothing about encryption, the chain, or the append transaction changes - only the failure that
should never have been a failure goes away.

**NOW POSSIBLE.** Several processes can start writing to the same brand-new encrypted stream simultaneously - a
fan-out of workers all opening one new scope at once - without one of them losing a coin-flip and erroring out.

**GAME DEV.** Two server processes both record the opening event of a freshly-created encrypted match stream at
the same moment; neither errors, and both encrypt under the one shared match key.

**AI TOOLING.** An agent's hook and its MCP server both write the first encrypted event of a new run scope at once;
instead of one failing with a database constraint error, they agree on the run's key and both append cleanly.

## Rotating a leaked ledger's secret without losing a single entry - ADR-0075, shipped in 0.36.0

**WHAT we built.** A faithful, identity-preserving ledger re-key. A Metatron ledger is locked under three separate
secrets at once: the password that encrypts the whole file, the master key that wraps each stream's private data
key, and the key that signs the tamper-evident chain. If any of those leaks, you need to rotate it - but until now
rotating a secret orphaned the ledger, because there was no way to change a secret in place and keep the history.
`SqliteEventStore.RekeyAsync` rotates all three at once and produces a ledger that opens under the new secrets,
still passes its full integrity check, and replays *byte-for-byte identically* - the same events, ids, timestamps,
and contents, in the same order. Only the encryption and the chain signatures change.

**WHY.** It rests on one insight: a stream's events are encrypted under that stream's own data key, never directly
under the master. The master only wraps the little data-key blob. So changing the master is just re-wrapping those
small blobs while keeping each data-key value - every encrypted event stays exactly as it was on disk, which means
the chain over it stays valid too. Only changing the *chain* key forces the chain to be recomputed (which the
kernel already knew how to do), and the whole-file password is re-encrypted by the storage engine without touching
any logical content. Three independent changes over separate parts of the file.

**WHAT IT ACHIEVES.** A leaked secret can be rotated in place with the entire audit history intact. The operation
is *fail-closed* and *build-then-swap*: it verifies the original first (a tampered or broken ledger refuses to
re-key, so a bad ledger can never be laundered into a clean-looking one), builds the whole re-keyed result in a
scratch file, re-checks it - including actually DECODING every event under the new keys, because the integrity
check alone only proves the ciphertext is intact, not that it can still be read - and only then swaps it into place
atomically. A crash or any failure leaves the original untouched. A wrong old password gives a clear error, never a
raw database leak; re-running a finished re-key is a clean no-op; a forgotten (crypto-shredded) stream stays
forgotten; and the re-keyed file still backs up and restores normally under its new password.

**NOW POSSIBLE.** An operator who suspects a ledger's key was exposed can rotate to a fresh secret and keep every
record, verifiably unchanged - the foundation [internal project]'s admin-gated operator re-key is built on.

**GAME DEV.** A studio that suspects its match-archive key was exposed re-keys the whole archive to a new secret
overnight; every recorded match replays identically the next morning, and the old key no longer opens the file.

**AI TOOLING.** An agent platform rotates the encryption secret on its flight-recorder ledger after a credential
scare without losing a single recorded action - the re-keyed book opens under the new key, still verifies end to
end, and replays exactly as before.

## Project isolation by key-name scoping - ADR-0076 (shipped in 0.37.0)

**WHAT we built.** A small, opt-in wrapper that gives each *project* its own private set of encryption keys,
even when several projects share one computer. Every key Metatron uses is looked up by a NAME; the operating
system's key vault (Windows DPAPI, macOS Keychain, Linux libsecret) stores it under that name. Until now two
different projects on the same machine used the *same* names, so on macOS/Linux they pointed at the *same*
vault entries - one project could reach another's keys. The new `ScopedKeyProvider` wraps your existing key
source and quietly rewrites every key name to a project-specific one, so two projects can never collide.

**WHY.** The names were the only thing separating one project's keys from another's, and they weren't unique
per project. A real consumer found this exact gap. The fix - "stick a project label in front of every key
name" - is pure plumbing with nothing to do with any product, so it belongs in the foundation once, not
hand-rolled (differently, and probably wrongly) in every consumer. Getting the relabelling right is subtle:
it has to produce the *same* name on every operating system and computer chip (or a project's book won't
reopen elsewhere), it must never let two different keys collide on one name, and the result has to be a legal
key name on every platform - Windows filenames, in particular, forbid characters that real key names already
contain.

**WHAT IT ACHIEVES.** The relabelling is a fixed recipe: take the project label and the key name, and produce
a 70-character code (`mtks1-` followed by a hash) that is identical everywhere for the same inputs, can never
collide, and is a valid key name on Windows, macOS, and Linux alike. It is purely additive: a project that
does *not* opt in is completely unchanged, so nothing existing breaks. Revocation is scoped too - erasing one
project's keys can never touch another's. The one sharp edge is honest and documented: if you wrap an
*existing* unscoped book in a scope, it won't open (its keys are now looked up under different names) - that's
the safe failure, and you either re-key the book or start a fresh scoped one.

**NOW POSSIBLE.** A tool that keeps a separate encrypted book per project can give each project its own key
names on a shared machine, so project A's store never opens project B's keys by mistake - by wrapping its key
source in one line. This separates names; it is not access control: a process running as the same user can
still compute another scope's names and ask the key store for them. The consumer decides what a "project" is.

**GAME DEV.** A studio running several titles' match-archives on one build server gives each title its own key
scope, so a tool for one game never opens another's encrypted archives by mistake - even though they share the
same machine's keychain.

**AI TOOLING.** An agent platform that keeps a separate encrypted flight-recorder per project scopes each
recorder to its project id; one project's agent can never reach another project's keys on the shared host,
closing a cross-project leak without changing a single recorded event.

## Newest-of-one-stream and one-event-by-position, without reading the rest - ADR-0077 (shipped in 0.38.0)

**WHAT we built.** Two new ways to read the log cheaply. `ReadStreamLatest(stream, n)` hands back just the
newest *n* events of a SINGLE stream, oldest-first. `ReadBySequence(seq)` fetches one event by its position
number in the log. Both are "point and shoot" reads: the cost is the size of what you asked for, not the size
of what you have.

**WHY.** A real consumer kept showing "the latest few entries" of one ever-growing stream by reading the
*entire* stream into memory and then throwing almost all of it away. That works fine at a hundred rows and
falls over at a hundred thousand - a slow page load that gets slower forever, with an out-of-memory cliff at
the end. The log already had a "newest N" read, but only across *all* streams at once (useless when a busier
stream crowds yours out), and a "this exact stream" read, but only the *whole* stream. Neither could say
"the newest N of THIS stream" without loading everything. Fetching one event by its position had the same
problem - it meant scanning a stream to find the one row you wanted.

**WHAT IT ACHIEVES.** "Newest N of one stream" now reads exactly N rows by walking an index that already
existed, backwards, and stopping - no scanning the stream, no sorting in memory. "One event by position" is a
direct hit on the log's primary key. We proved it isn't accidentally scanning by asking the database engine
to explain its own plan and asserting there's no full scan and no temporary sort. The change is purely
additive and breaks nothing: it slots in beside the existing reads with the same rules they follow (results
come back oldest-first; asking for zero or fewer returns nothing), and code that implements the read
interface elsewhere keeps compiling untouched.

**NOW POSSIBLE.** An admin screen, a "recent activity" panel, or a tail-of-the-log view over one stream stays
fast no matter how large the log grows - it reads a page, not a history. And anything that holds an event's
position number can jump straight to that event.

**GAME DEV.** A match's live event ticker shows the last dozen plays of one match instantly, even in a season
archive of millions of events across thousands of matches - it never loads a match's full timeline to show
its tail.

**AI TOOLING.** An agent console lists the most recent actions of one session cheaply, page after page, and
jumps straight to a specific recorded step by its position - without ever paging the whole flight recorder
into memory.

## The Litestream backup claim, corrected by a real run - ADR-0078 (docs + tests, no version bump)

**WHAT we did.** Ran Metatron's external-backup recipe against the real Litestream tool for the first time -
on Linux and macOS - and found a documented claim was wrong. Litestream is a popular tool that continuously
copies a SQLite database to off-machine storage (cloud or a file share) for backup. Metatron's docs claimed it
works on Metatron databases with "encryption no obstacle." It does not: Litestream opens the database as
ordinary SQLite to follow its changes, and a Metatron database that is encrypted at rest is unreadable to it -
it reports "file is not a database." We corrected the docs and the test to the truth and recorded the dated,
verified runs.

**WHY.** The claim had never actually been run (the dev machine is Windows, which Litestream doesn't support),
so it shipped as an untested assertion. A backup story you can't trust is worse than none; the first real run
on supported hardware was the whole point of finally testing it.

**WHAT IT ACHIEVES.** The backup page now states plainly, up front, which tool to use: an *encrypted* database
(Metatron's default) is backed up off-box by Metatron's OWN built-in replication - the feature that holds the
key and ships the encrypted bytes itself - not by Litestream; an *unencrypted* database can use either.
Litestream's recipe and test are now scoped to unencrypted databases and proven green on Linux and macOS with a
pinned version. A separate latent flaw in the test - it never drained the backup tool's log output, so the
tool eventually blocked - was fixed in the same pass; the real run is what surfaced it.

**NOW POSSIBLE.** A reader deciding how to back up their data gets a correct, end-user-clear answer in the
first paragraph of the backup page, with the encrypted-vs-unencrypted choice spelled out - and the one claim
that was previously taken on faith is now a recorded, reproducible result.

## Two processes can't lose a key by racing to create it - ADR-0079, shipped in 0.39.0

**WHAT we did.** Made the *first* creation of an encryption key safe when two processes reach for it at the same
instant. A Metatron key provider mints a key, writes it to disk, and hands it back; if two processes do this at
once for a key that doesn't exist yet, they must both end up with the *same* key - otherwise whatever the loser
already encrypted is sealed forever under a key nobody will ever ask for again. The file-based provider published
its new key with a plain rename, and on Linux a rename *silently replaces* whatever is already there, so the
second writer could quietly clobber the first writer's key after that first key had already been used. We
replaced the rename with an atomic "create only if absent" publish - `link(2)` on Unix (which fails loudly if
the name already exists) and the fail-if-exists form of the OS move on Windows - so the loser of the race finds
the winner's key already there and adopts it instead of overwriting it.

**WHY.** This was one of two cross-process key-mint races a stronger cross-model audit round surfaced - and the
uncomfortable part is that an *earlier* audit round had held this exact rename up as the correct pattern to
copy. The underlying non-atomicity of a two-argument file move on Unix had simply never been examined. Real
consumers fan many processes onto a single store, so first-creation concurrency is not a corner case; a
kernel that promises "no babysitting" has to be correct here itself rather than pushing a "create your keys
single-threaded" caveat onto every consumer.

**WHAT IT ACHIEVES.** First-key creation is now atomic across processes on every backend the file provider
touches: exactly one writer's key wins, and every racer converges on it - no divergent keys, no orphaned
ciphertext. The decision supersedes the earlier round's "the plain move is correct" conclusion and is recorded
so it can't quietly regress. The Windows path is unit-tested; the Unix `link(2)` path is exercised on the
cross-platform run.

**NOW POSSIBLE.** A consumer can point several processes at the same brand-new store and let them race to open
it, and Metatron guarantees they all end up encrypting under the same first key - the correctness a
multi-process deployment (an agent hook-floor, a CI fan-out) silently depended on. The file-provider half shipped
in 0.39.0; the sibling OS-keystore (Linux libsecret) half shipped in **0.39.1** once a real Secret Service was
available to verify against - it serializes the first mint with an advisory file lock (an `flock(2)` on a per-key
lock file), since the Secret Service store is replace-only and offers no atomic create-if-absent of its own. That
verification run was the libsecret provider's first-ever exercise against a real keyring, which also surfaced and
fixed a handful of latent test-harness bugs (parallel keystore tests colliding on one Secret Service; a
fail-closed test whose environment override never reached the native library). The guarantee now holds on both
the file and Linux-keystore backends; the macOS Keychain and Windows DPAPI providers were never subject to this
replace-only race.

## A project's key scope must be ASCII - ADR-0081, shipped in 0.39.2

**WHAT we did.** Required that a project's *scope* - the label a consumer picks to give one project its own set of
encryption keys, separate from every other project - be plain ASCII, and made Metatron reject a non-ASCII scope
with a clear error. Previously the scope was run through Unicode "normalization" so that the same accented name
typed two different ways (the same "café" can be one "é" character or an "e" plus a separate accent mark) would
still land on one key. We removed that normalization; ASCII scopes never needed it.

**WHY.** The normalization step relied on a large Unicode library called ICU that ships inside .NET - but the
small, self-contained *trimmed* and *Native-AOT* builds routinely drop ICU to save space, and without it the
normalization silently does nothing. We verified this on a real run: a non-ASCII scope resolved to a *different*
key on a trimmed build than on a normal one, which would silently lock a consumer out of their own data. Making
the normalization work without ICU would have needed a big new dependency for a rare need; requiring ASCII is
simpler and universally safe, since an ASCII scope is already canonical and byte-identical on every OS and build.

**WHAT IT ACHIEVES.** A scoped store now opens identically on every platform and build profile - full-ICU,
trimmed, or Native-AOT - with no ICU dependency for the frozen key-name contract at all. The change breaks
nothing that worked: normalizing an ASCII scope was always a no-op, so every existing ASCII scope resolves to the
exact same key as before (the known-answer golden is unchanged). Only a non-ASCII scope - which could never have
opened reliably across builds anyway - now fails loudly instead of silently. The logical key *name* is untouched:
it stays byte-exact and may be non-ASCII. Supersedes the scope-normalization decision of ADR-0076.

**NOW POSSIBLE.** A consumer can ship Metatron inside a trimmed or Native-AOT binary and trust that a scoped
store keys identically to a full framework build. A project that genuinely needs a non-ASCII identity encodes it
to ASCII itself (punycode, hex, base32url) before scoping - a deliberate, documented boundary the error message
spells out, so anyone who hits it knows exactly why and what to do.

## Ink & Echo - the library as the antagonist - ADR-0080 (samples, no version bump)

**WHAT we did.** Built **Ink & Echo**, the second flagship sample game, and **MetatronGameKit**, a small shared
kit that it and the next game both use. Ink & Echo is a turn-based terminal chase-puzzle with a single conceit:
*the library is the monster*. Every move you make is appended to an encrypted event log, and the thing hunting
you - the **Echo** - is not an AI. It is your own event stream, replayed twelve turns behind you: it turns where
you turned, holds the plate you held, and catches you when your own trail crosses itself. Each hard promise of
the kernel becomes something you *do*: shredding a finished chapter is real crypto-erasure that blinds the Echo;
tripping your past self is an optimistic-concurrency conflict rendered as a "paradox"; a save doctored behind the
game's back is caught by the hash chain and refused at the door; the mid-game "Rebinding" evolves the move
event's shape while old chapters keep folding; deleting the save and relaunching resurrects it from a replicated
vault; and `inspect` / `replay` reconstruct exactly what the player saw at any past turn.

**WHY.** Game developers are the audience least likely to adopt a cryptography-heavy event-sourcing library, and
exactly the audience these features read as superpowers to - *when they are mechanics instead of a bullet list*.
The first sample (DragonSlime) froze around v0.13 and predates the kernel's most demonstrable features:
crypto-shredding, the tamper-evident chain, durable replication with restore-on-boot, mature replay-to-sequence,
upcasting, and expected-version appends. A second sample lets each of those be *felt*. The kit exists because the
next game (Tide & Tender) needs the same terminal / composition / selfcheck plumbing, so it was extracted once,
cleanly, rather than copied twice - and DragonSlime, whose whole lesson is self-containedness, was left untouched
(the kit copied what it needed, with attribution).

**WHAT IT ACHIEVES.** A second green, deterministic, offline sample tier under the same strict gates as the
kernel - warnings-as-errors, the full analyzer stack, and a five-tier test battery (unit, property, integration
against a real encrypted store, the record→replay oracle, and an overnight soak). A whole campaign is a pure
function of one integer seed, verified two ways: fold parity (the log replays to the live state) and
byte-identical seed determinism (a second run matches, cross-checked against a real encrypted SQLite read-back
with the shred tombstone-transform applied). Three cross-platform golden traces plus a held-cursor paradox golden
pin the behaviour byte-for-byte. Along the way a design-vs-implementation gap was caught and closed: the snare's
"held paradox cursor" was specced but only half-built (the stall was a cosmetic label), so the Echo's replay
cursor is now a real folded quantity that freezes and re-reads the blotted line after the stall - the mechanic
finally matches its own design, at zero cost to every existing run (no auto-played seed ever springs a snare).

**NOW POSSIBLE.** A game developer can read one authored codebase and learn *how* to reach for each Metatron
capability - not from documentation, but from a working game where the capability is the fun. Every place the
code shreds a stream, takes an expected version, verifies the chain, registers an upcaster, or replays to a
sequence carries a two-level comment: what the game algorithm is doing, AND what the library capability is, why
it earns its place in a *game*, and when a reader would reach for it. The record→replay debugger - record a real
session, replay it, and watch exactly what the player saw - is shipped as a game-agnostic capability in the kit,
so the next game inherits it for free.

**FOR A GAME DEV.** The takeaway is that "an overly fancy state recorder" quietly hands you things you would
otherwise build by hand and get wrong: a save system that *is* the log (quit and relaunch resumes the exact turn
\- proven by killing the process mid-run and watching it come back byte-identical); a save that cannot be silently
edited (the boot Oath names the tampered line and refuses); a backup that restores itself; schema migration that
never rewrites old saves; and a time-travel debugger where a bug is a seed plus a trace you replay to see it
happen. Feature and test are the same mechanism.

**FOR AI TOOLING.** The sample was built end-to-end by Claude under the project's own dogfooded harness - a
durable plan file, the [internal project] flight recorder for decisions and learnings, and [internal project] / [internal project] for memory -
across a dozen gated, individually-green commits. When the paradox mechanic was found to diverge from its
owner-approved design, that was surfaced as a decision for the owner rather than papered over or silently
"fixed"; the owner chose to implement it, and the reasoning is on the record. The whole build stands as evidence
that an AI-built library tier can meet the bar a skeptical human reviewer would hold it to - which is exactly the
point the library is being prepared to make in public.

## Ink & Echo v2 - the approachability pass (samples, no version bump)

**WHAT we did.** Played the shipped game cold and fixed everything a brand-new person hits before they understand
it. The scribe `@` is now a vibrant green (it was dim white, lost in the maze); every symbol has a distinct
colour and the whole map got a legible palette. A right-of-map HUD panel now answers the three cold-open
questions from the fold alone - a live OBJECTIVE that tracks the puzzle, the ECHO's state in plain words (a
countdown before it wakes, then its distance and mood), and a LEGEND whose symbols are drawn in their real map
colours. A faint `,` **trail** shows the tiles you just walked, so you literally watch the Echo retrace your own
path - the clearest, wordless teaching of the whole mechanic. Small effects add game-feel (the `@` pulses at
launch; each big beat - the Echo waking, a shred, a paradox, a descent - pauses with one line so it registers).
And double-clicking the executable now opens a **HOW-TO-PLAY card and waits** instead of flashing a usage message
and vanishing; from it you can play, watch a self-running `demo`, or quit, and `?` reopens the card any time.

**WHY.** The mechanics were all plumbed and green, but the *presentation* surfaced none of it - a cold-open
player couldn't find themselves, know the objective, or tell what was chasing them, and the window vanished
before they read a word. This is a showcase piece; the polish has to read as hand-crafted care. The bar is the
**PopCap** one: intuitive in ten seconds, no manual, no code.

**A REAL BUG, caught the honest way.** You could walk the scribe through interior walls and off the map edge.
The v1 test suite never caught it because every test drove the AI auto-player (which only makes legal moves) or
the engine directly - *nothing drove the human input path*. v2 adds a "monkey play" fuzz tier that mashes random
keys through the real input map and asserts the player is always on a walkable, in-bounds tile; it failed on the
old code (that is how we know it works) and passes on the fix, which lives in the input layer so the engine stays
a permissive log-kernel and every pinned golden is byte-identical.

**FOR AI TOOLING / the next game.** The reusable parts - a bordered side-panel renderer, a frame animator, and a
launch cover-card with GUI-launch detection - live in the shared kit, so the next sample (Tide & Tender) inherits
"double-clicking the exe just works" and a legible HUD for free. The standing rule, recorded for that build: a
GUI-launched terminal game must never flash-and-vanish, and a cold-open player must be able to launch *and*
understand it with zero prior reading. All of v2 is render-and-input polish: the event log, the determinism
proofs, and the goldens are untouched.

## Ink & Echo v3 - "just walk" (samples, no version bump)

**WHAT we did.** Played v2 cold and killed every extra keypress. There are no more take / unlock / press /
descend keys: **a step DOES whatever it lands on** - walk onto the key to take it, onto the door (with the key)
to open and pass through it, onto a plate to raise its gate, onto the stairs to descend. The game is now
move-only (plus `s` shred and the one moral choice at the last page). The floor's `.` tiles are gone (blank now,
so the map reads as walls + actors + objects), and `.` is repurposed as the fading **trail** - which means a `.`
is now *only* ever your own footsteps, the clearest possible teaching that the Echo walks where you walked. Ink
became a real reward: it is a collectible score AND crossing a threshold auto-lights a **lens** that draws the
Echo's coming path (`:`) - no buy key, and the HUD shows "habit lens at 10" so a cold player learns what ink is
*for*. Bumping the same obstacle twice now prints a one-line hint ("A locked door - find its key"), and the
cover card states the catch rule plainly: the Echo only catches you if it ends its move **on your tile**, so you
can slip past it in a corridor.

**WHY.** A first-time player (the owner, playing cold) tried to "take" ink and a plate and nothing happened,
got stopped by a locked door and thought it was a bug, and couldn't tell why a gate wouldn't open. Every one of
those is a verb the player shouldn't have to know - the PopCap bar is *just play*. Removing the verbs and letting
the world react on contact makes the whole game legible without a manual, and turns the plate/gate and the ink
lens from hidden systems into things you discover by walking.

**A REAL CONSEQUENCE, handled honestly.** Fusing the old pause-turns (take/press/descend) into moves shifted the
chase timing so the naive shortest-path auto-solver walked straight into the Echo on every seed - it never
escaped, which broke the tests that need a winnable run. Rather than paper over it, the bot was made a *competent
survivor*: it treats the Echo's next tile as a temporary wall and routes around it, and is only caught when the
Echo blocks the sole corridor - a genuine loss, exactly the pressure a human feels. The result is a realistic
mixed outcome (most seeds caught, some escape), and the change is a pure fold-read, so determinism and every
proof still hold. Two new regressions pin the model: a step onto the key takes it in one turn, and a blocked step
reports *why* (the bump-hint foundation). The seed goldens were re-baselined; the paradox golden - a synthetic
scenario no auto seed reaches - is byte-identical, because raw `Move` stays a pure primitive the snare test drives
by hand.

**PLAYTEST ROUNDS (still v3, still no version bump).** Watching the owner keep playing surfaced three more things.
(1) *Death you could not see.* You'd die and not know why - the loop exited on the fatal turn without ever drawing
the frame where the Echo lands on you, so the last thing on screen was the Echo two tiles away. Now the ending
renders the final board with the Echo's `E` drawn *on your tile* (the Glyph draws the Echo before you, which only
matters at the one overlap - the catch), and **every message waits for a keypress** (`(press any key)`) instead of
a timer, so a beat can't flash past unread. (2) *Legibility.* Pressing `s` on the first floor now explains itself,
each new floor re-pulses the `@` (a fresh map is as disorienting as launch), and the lens forecast is the Echo's
own red `:` - distinct from your gray `.` trail - with the HUD spelling out what it marks. (3) *Shred finally does
something you can feel.* Verified from the owner's actual save via `inspect`: shredding cost him all his ink while
its only effect happened off-screen and snapped back. So shred was made real - the one place this whole redesign
touched the **event schema**: a new `echo.lost`. Tearing out the chapter the Echo is still replaying erases the
pages it needs to read its own next step, so it **stumbles onto your current floor and wanders it, blind**, for a
bounded spell (its cursor frozen, so it re-locks far behind on the far side of the torn-out pages). It is the
crypto-shred capability made into a mechanic you *watch*: the erased data really is unreadable, and the antagonist
loses you for it - at the price of that chapter's ink. A dedicated test springs it from the bot's own play (the
one fold path that reaches `echo.lost` without a hand-built poke); `echo.drifted` is retired but kept readable so
saves written before the change still open.

## Closing a replicated store without blocking a thread - ADR-0082, shipped in 0.40.0

**WHAT we did.** Gave the event store an asynchronous close (`await using` / `DisposeAsync`) alongside the
existing synchronous one. When a store is mirroring its ledger to a backup, closing it runs a final flush that
ships the last bytes so the backup is current the moment you close. The old close did that flush by *blocking* the
thread that called it; the new close *awaits* it instead - same final flush, same "the backup is complete when
close returns" guarantee, but the calling thread is freed while the flush is in flight. The synchronous close is
unchanged for code that wants it, and calling both - or either one twice - is a safe no-op.

**WHY.** Blocking a thread while waiting on asynchronous work is the "sync-over-async" pattern, and against a
remote backup (where the final flush is a real network round-trip) it can tie up a thread from the shared pool. In
an app with a lot of async work in flight, enough of those blocked closes can starve the pool - the exact failure
mode behind the flaky test we'd just fixed, except this time it lurked in shipped library code rather than the test
suite. We deliberately did NOT "just add a timeout" to the old close: that would let close return before the backup
was complete, quietly dropping the tail - trading away the durability guarantee this foundation exists to keep.

**WHAT IT ACHIEVES.** An async host can close a replicated store with `await using` and never park a pool thread on
the final flush, while getting the identical durability guarantee. Nothing about the log, the stored bytes, or any
golden changes - this is purely how the close is scheduled.

**NOW POSSIBLE.** A high-throughput async service (or a consumer like [internal project]'s server) can open and close many
replicated stores under load without the close path becoming a thread-pool bottleneck - the store is now a
first-class `IAsyncDisposable`.

## One place to pick the right key store for the operating system - ADR-0083, shipped in 0.41.0

**WHAT we did.** Metatron already shipped an encryption-key provider for each desktop OS - Windows (DPAPI),
macOS (Keychain), Linux (Secret Service) - plus a deliberately-insecure plain-file provider for containers and CI.
What it did NOT ship was the small piece of code that *chooses* the right one for the machine you're on. So every
product that uses Metatron ([internal project], [internal project], and one of Metatron's own sample games) had written that same chooser by
hand: pick by operating system, fail loudly on an unknown one, and let an operator explicitly opt into the insecure
file store for a headless box. We promoted that chooser into Metatron itself - `KeyProviderSelector.Select(...)` -
so there is now one shared, tested version instead of three hand-rolled copies.

**WHY.** Three independent copies of the same *security* decision is a latent bug farm: a fix to one (a posture
string matched too loosely, a missing platform guard, an accidental change that renames a key and orphans a live
encrypted store) never reaches the other two. [internal project]'s copy even carried a note in its own source saying it was
interim and waiting for exactly this. The chooser is fail-closed on purpose - on a platform with no OS keystore it
refuses to silently downgrade to unprotected storage; only an explicit "unprotected" posture opts in - and that
safety rule is precisely the kind you want written and tested once.

**WHAT IT ACHIEVES.** The operating-system dispatch has a single home in `Metatron.Sqlite`, covered by Metatron's
own tests - including the invariant that on Windows the chooser derives the byte-identical key a direct DPAPI
provider would, so an existing encrypted store stays decryptable. The foundation stays domain-agnostic: it never
learns a consumer's environment-variable name - the consumer reads its own and passes the value in.

**NOW POSSIBLE.** [internal project], [internal project], and any future consumer delete their hand-rolled selectors and call one shared
API; a new operating system (or a fix to the selection rule) lands once, for everyone, instead of being re-derived
in each product.

## Metatron can tell you its own version - ADR-0084, shipped in 0.42.0

**WHAT we did.** Added a tiny public read-only value, `MetatronVersion.Current`, that reports the running
Metatron library's version as a clean version string (for example, `"0.42.0"`) - the same number as the published
package. Until now the foundation recorded its own version *nowhere* a consumer could recover it later.

**WHY.** A consumer ([internal project], the agent flight recorder, which stores its log in a Metatron database) needs to know
*which version of Metatron wrote a given event*. When several products each hit an old, since-fixed log-corruption
scar, nobody could tell an ancient straggler apart from a brand-new bug, because the writing version only ever
lived in a throwaway diagnostic line. We deliberately did NOT stamp the version onto every event - that would
bloat the permanent record for a number that barely changes within a run. Instead Metatron simply *exposes* its
version, and the consumer writes it down once, in its own record, wherever it makes sense.

**WHAT IT ACHIEVES.** Version provenance becomes possible without touching the event format at all: the log's wire
shape is untouched, the tamper-evident chain does not grow, and the value is single-sourced to each release so it
tracks every version bump automatically.

**NOW POSSIBLE.** A consumer stamps the exact kernel version into its own "run started" record, so a future
investigation into a log-integrity question can always answer "which version wrote this" from the durable record
instead of guessing.

**AI TOOLING.** An agent flight recorder can now tag each session with the precise engine version that wrote it -
so when a rare corruption is spotted months later, the forensic trail says exactly which build to blame, and which
fix already closed it.

## Unlock the key store once, not on every open - ADR-0085, shipped in 0.42.0

**WHAT we did.** Added `CachingKeyProvider`, a wrapper you put around Metatron's operating-system key provider so
the encryption key for a given name is fetched from the OS key store (Windows DPAPI, macOS Keychain, Linux Secret
Service) ONCE and reused, instead of re-unlocking the store every time a database is opened.

**WHY.** This was the last hand-rolled copy left over from the previous round. Metatron had just given everyone one
shared way to PICK the right OS key store (ADR-0083), but each product still wrote its own little cache in front of
it, because reaching into the OS key store on every single open is slow - and on some machines pops a prompt. One
product's source even carried a note saying its cache was a stopgap waiting for this. Rather than leave three
copies of a security-sensitive cache drifting apart, we shipped one.

**WHAT IT ACHIEVES.** The cache is held to the same careful standard as the rest of Metatron's key handling: it
hands out a private copy of each key (so if you wipe your copy, the cache is unharmed), it wipes its own copies
from memory when disposed, it never remembers a FAILED unlock (so a temporarily-locked key store is retried, not
permanently broken), and it faithfully passes through key destruction - revoke a key and the cache forgets it too,
so a destroyed key can never be handed back out.

**NOW POSSIBLE.** [internal project] and [internal project] delete their private caches and share this one; opening many databases that use
the same key, or reopening one repeatedly, costs a single key-store unlock instead of one per open - with the
safety rules (wipe-on-dispose, fail-closed, honor revocation) written and tested in exactly one place.

## Rewrite a quarter-million events without freezing the log - ADR-0086, shipped in 0.43.0

**WHAT we did.** Added `RewritePayloads`, a way to rewrite the stored content of many events at once while the log
keeps accepting new events. It walks the log upward in short bites - by default aiming at 200 milliseconds holding the
write lock, commit included - and between bites it leaves one small, signed note saying exactly where the updated part ends. The
verifier reads that note and checks the log across the join as strictly as everywhere else.

**WHY.** Every event carries a fingerprint of everything before it, so changing one old event changes every newer
fingerprint. The existing single-event rewrite recomputed all of them for every event it touched, in one long
transaction. [internal project] needed to shrink about 200,000 stored tool results in a 364,570-event log. Done one at a time
that is effectively never; done in one big transaction it freezes [internal project]'s own capture for seconds, longer than its
hooks will wait.

**WHAT IT ACHIEVES.** The whole job recomputes the fingerprints once, not once per event, and never holds the lock for
more than a short, configurable slice. After every slice the log verifies - through the store, a freshly opened copy,
and the command-line inspector. A crash or a cancel keeps the finished slices; calling again picks up where it
stopped. The note is signed with the chain key and tied to the fingerprints on both sides of the join, so it cannot be
forged, moved, or used to stitch together two different histories. Building it also turned up an older bug: a failed
rewrite could leave a stream's newest events unreadable after a restart. That is fixed for both rewrite paths.

**NOW POSSIBLE.** A product can compact or redact a large live log - trim old tool output, reshape history - in the
background, while its users keep writing to it, with a progress bar, a cancel button, and a resume after a crash.

## See how many snapshots you have, and how big, without loading them - ADR-0087, shipped in 0.44.0

**WHAT we did.** Added `ListInfo`, which lists a projection's snapshots (saved copies of its computed state, kept so
replay can start from them instead of from the first event) as metadata only: each snapshot's watermark, when it was
taken, its state version, and how many bytes its state takes. The existing `List` hands back every snapshot's full
state, so asking "which snapshots do I have?" used to mean loading all of them into memory at once. `ListInfo` answers
from the database without reading the state bytes at all. We also made all four packages ship their API documentation;
until now only the core package did, so the SQLite adapter's documented behaviour (for example, how snapshot writes
share the log's write lock) was invisible from a consumer's editor.

**WHY.** [internal project] asked for both. It keeps several snapshots per projection and wants to delete old ones and report their
size, and doing that through `List` meant holding every captured state in memory just to read a few numbers. It also
could not read how the snapshot store behaves, because the adapter package carried no docs.

**WHAT IT ACHIEVES.** Retention and size reporting now cost one small row per snapshot instead of one full state per
snapshot. Any snapshot store written by someone else keeps working unchanged, because `ListInfo` has a built-in
fallback. And a public member of any Metatron package that lacks a doc comment now fails the build (or warns, for the
command-line tool) instead of shipping undocumented.

**NOW POSSIBLE.** A product can prune old snapshots and chart their size on a schedule, cheaply, while its log keeps
taking writes, and every Metatron package explains itself in the consumer's IDE.

## Stop an integrity check on shutdown, and never mistake a shutdown for tampering - ADR-0088, shipped in 0.45.0

**WHAT we did.** Made the integrity check (`VerifyIntegrity`, the walk that recomputes the tamper-evident chain over the
whole log) cancellable, and fixed a shutdown race it exposed. Disposing the store used to wipe the secret chain key
from memory without waiting for reads still in progress, so a check running on another thread kept going with a
wiped key and reported that the log had been tampered with, when nothing had changed. Now disposal waits for reads
to finish before wiping keys, and a check that sees the store closing stops at its next row with a clear
"disposed" error instead of a verdict.

**WHY.** [internal project] runs a full integrity check at startup and must be able to abandon it when the host shuts down. Tracing
what happens at shutdown turned up the false alarm, which is the most damaging kind of error a tamper-evidence check
can make.

**WHAT IT ACHIEVES.** A long check can be cancelled cleanly, with no half-finished report to misread. Closing a store
while any read is running is safe: the read finishes or stops with a typed error, and only then are keys wiped.

**NOW POSSIBLE.** A product can verify its whole log in the background at startup and shut down at any moment without
risking a false "your data was tampered with" alarm.

---

## Four things the sample already did, and nobody could see - issue #77 (S1, the visibility slice)

**WHAT.** Ink & Echo's side panel now names how far behind the Echo is replaying, not only how far away it is
standing. `replay` reports how many frames it rebuilt, from how many events, and how long the folds took;
`inspect` reports what the log costs on disk and per event. Under `--debug`, a paradox prints the stream and the
two colliding versions behind it. A flag a verb does not read is now a usage error instead of a silent no-op, and
the crash hint stopped blaming the save and the key for faults that are about neither.

**WHY.** Four personas played a published build (issues #71, #72). Three of their findings were not missing
features at all: the game already held the number, the projection and the conflict, and told the player about
none of them. The fourth was a hint that was false more often than true - and `docs/chronicles.md` already
records an earlier sighting of that same shape, which made this the second.

**WHAT IT ACHIEVES.** The one compounding cost in the game - shredding a chapter permanently tightens the Echo's
head start - is legible while you decide, instead of only through the forensic CLI after it kills you. An
evaluator asking "is this fast?" gets a number instead of an argument, and the README's optimistic-concurrency
claim becomes something a developer can watch fire rather than take on trust.

**NOW POSSIBLE.** A reader can audit the sample's claims from the sample itself: the lag it advertises, the cost
of its log, and the conflict its fiction is built on are all printed by the program rather than asserted by its
documentation. Two code comments that contradicted the code they described are gone, so the screen and the source
now tell the same story about what a shred does.

---

## A lens the player paid for and never received - issue #77 (S2, the Cartographer's Lens)

**WHAT.** Ink & Echo's second lens now exists at runtime. When it unlocks at 15 ink the game builds the projection,
replays it over the log already written, and `?` opens an atlas: one chapter at a time at full size, the tiles you
walked drawn over that chapter's real maze, `n` and `p` to page, and a chapter you tore out named as torn out
rather than drawn as a floor nobody crossed. The lens also speaks its own line when it lights, and the side panel
names the key that opens it.

**WHY.** The projection had been complete for months - it re-mines every movement event into a per-chapter atlas
and honours the tombstone law before any typed read - and the shipped game never constructed one. Its only
construction site was a test. Meanwhile the ink ladder unlocked it and appended `lens.purchased`, so the log held
a receipt for something the player never got. A persona playtest found it (#72); no test could, because every test
built the projection itself.

**WHAT IT ACHIEVES.** The sample now demonstrates the thing an event-sourced store is actually for: a question
asked late, answered from history that was recorded before anyone thought to ask. Nothing about the log changes -
one `Replayer.Rebuild` over events already on disk produces a view that did not exist a turn earlier. A shredded
chapter comes back as an absence, which is the crypto-shredding guarantee made visible rather than asserted.

**NOW POSSIBLE.** A reader can watch a projection be bought, built and answered in one keystroke, and can check
the answer against their own play: every marked tile is one they walked. Two stale claims went with it - the
Cartographer no longer speaks the Habit lens's words about a forecast it does not draw, and the design doc no
longer claims that resume re-registers lenses from the fold, which was code that did not exist until this slice
wrote it.


---

## The frame you actually saw, and a path to the ending nobody could reach - issue #77 slice S3 (ADR-0080 sample)

**WHAT we did.** Two things in the Ink & Echo sample. First, `replay` now rebuilds each frame at the END of its
turn instead of at the player's move, so what comes back is the screen the player was looking at. Second, `demo
--rite` shows the Rite of Revocation - the ending that destroys every chapter's key and leaves every copy dark -
without anyone playing a whole book to reach it.

**WHY.** The sample's headline is that the screen is a function of the log. It was not quite: frames were folded at
each player action, which is *before* the antagonist replies to that turn, so every replayed frame showed the world
one move behind the world the player had seen. Rather than fix it, the sample had grown a paragraph in four separate
files explaining the discrepancy - which is how a known defect becomes documentation. And the Rite, the most
convincing thing the whole package demonstrates, was only offered at the final page, which the deterministic bot
never chose and a human reaches after hundreds of turns.

**WHAT IT ACHIEVES.** The correction is a number, not a claim: one golden frame went from "9 away, 13 behind" to
"8 away, 12 behind", and 12 is what the live game prints. The first frame is now the board as it stood before turn
one, the same frame live play draws first. Measured on the pinned seed, the live game drew 41 frames and the
transcript holds 42 - the one extra being the state after the final turn, which live never draws because the run
ended on it. That remaining difference is now stated honestly everywhere the old "offset by one" excuse used to
sit, and the frame rule itself lives in exactly one file, where it used to be hand-copied into three.

The Rite arrives in about five seconds. There is no short road to it - across two hundred seeds, the shortest that
reaches the final page is 720 turns - so the attract run writes the whole 720-turn book to a real encrypted store
at full speed and lands on the ending. On a machine with no real keystore, where the keys cannot be destroyed, it
now says so instead of quietly showing a different ending.

**NOW POSSIBLE.** A reader can diff a committed screen transcript against what a player saw and expect them to
agree; and a reader who has never played can watch a campaign end in irreversible erasure in one command, then
inspect the log afterwards and find every page of it gone.

---

## A second pursuer, and the cheapest possible way to have one - ADR-0089 (issue #77 slice S4)

**WHAT we did.** Ink & Echo now has two pursuers. The Echo is unchanged - your own event stream replayed twelve
turns behind, exactly. The new one is a *shadow* of you from much further back, and its distance closes as you go
deeper: 24 turns on the first page, two fewer on every descent, never below 14. It kills exactly the way the Echo
does, by the same ending, and a torn-out chapter is invisible to it for the same reason it is invisible to the Echo.

**WHY.** The sample's difficulty ramp was purely spatial - bigger, mazier chapters - and a persona playtest measured
the consequence: once a player has understood the twelve-turn rule, the later chapters are larger but not tenser,
because the threat never changes shape. A second pursuer whose offset tightens gives the descent a cost that is felt
rather than described.

**WHAT IT ACHIEVES, and this is the engineering point.** The obvious way to build it is a second recorder: its own
event stream, its own replay cursor, its own close event every turn. An investigation of that shape found five real
costs - crash recovery has one scalar and cannot express "one pursuer's turn landed and the other's did not", two
pursuers acting on one object in the same turn collide twice over, an old save would park the new pursuer on the
first page forever, its state would have to enter the compared snapshot, and it could read into a crypto-shredded
chapter. The shadow pays none of them, because it is **derived rather than recorded**: where it stands at turn N is
simply where the player stood at turn N minus the offset, which the fold already knows. No event kind, no stream, no
cursor, no stored state, nothing to recover.

One of those five is worth spelling out, because it would have been a genuine defect rather than an inconvenience. A
live fold keeps the position history it has already folded; a cold replay of a shredded log never folds those events
at all. So anything reading a torn-out chapter's history would answer differently on the two paths - and fold
parity, the property this entire sample exists to demonstrate, would break. The shadow only ever reads turns on the
page you are standing on, and only a finished chapter can be torn out, so it cannot reach one. A test keeps it that
way.

**NOW POSSIBLE.** A reader can see two pursuers on one screen, in two shades of the same letter, and find that only
one of them is written down anywhere in the log. The other is a question asked of history - *where was I, long ago?*
\- answered on every frame from events that were recorded for another purpose entirely.

---

## A cache of the past, and the erasure that outranks it - ADR-0090 (issue #77 slice S5)

**WHAT we did.** Ink & Echo now writes a snapshot of the whole campaign each time the player descends, so relaunching
a long book folds one chapter's tail instead of the entire log. And a shred - the move that destroys a chapter's key
and leaves its events unreadable forever - now destroys every snapshot and the snapshots' own key with it.

**WHY the second half is not an afterthought.** A snapshot of this game is a cache of erase-able history. The shred
mechanic *requires* the fold to remember which chapter granted what, so that tearing out a chapter can subtract
exactly those gains - which means the snapshot blob necessarily carries the turn-by-turn record of the very floor the
player is about to erase. Metatron's own crypto-shredding specification says so plainly: a snapshot that embeds a
shredded scope's payload must be rebuilt or rewritten by the consumer, because the library stores that blob verbatim
and outside the key envelope. And this is the ordinary path, not a corner: the demonstration bot tears out chapter 1
on entering chapter 3, by which time two snapshots already exist. Without the purge, the sample's own on-stage line -
*the vault undoes deletion; nothing undoes a shred* - would have become false.

**WHAT IT ACHIEVES.** The number came first, because the whole case for the feature is a number and a bad one would
have argued against the library rather than for it: five cold folds of the longest pinned campaign, on a real
encrypted database, took 67 to 79 milliseconds. Folding a single chapter's tail instead is about twelve. Had it been
four milliseconds against nine, the right answer would have been to delete the idea.

Three problems turned out to have one answer. The purge scrubs the local database - the substrate zeroes freed pages
\- but it cannot reach a backup copy that has already been shipped elsewhere. The library checks a snapshot's VERSION
but not its BYTES, so a single flipped bit would have surfaced as a crash from the middle of a reader during startup.
And the snapshot table sits outside the tamper-evident chain, so the integrity check at boot cannot speak for a
snapshot at all. Sealing the blob with authenticated encryption under its own destroyable key answers all three: a
shred makes every stale copy unreadable anywhere, and a blob that has been altered simply fails to open - which this
game treats as "there is no snapshot", falling back to reading the log, which is always correct.

**NOW POSSIBLE.** A reader can watch a startup resume from a cache and then watch a single game action make that cache
unreadable everywhere it exists - and check afterwards that the log still tells the same story it did before. The
sample's third line in its own register: erasure outranks time travel, erasure outranks the map, and now erasure
outranks the cache.

---

## Four answers to "can I use this?", and now one - ADR-0091

**WHAT we did.** Settled the three decisions a public release cannot be made without: the licence is **MIT**, a
public release publishes to **nuget.org**, and no commercial framing ships on a public surface. The words *paid
product*, *proprietary*, *commercial layer* and *open-core* come off the shipped documents. Six earlier decision
records that said otherwise each gained a dated pointer to this one - not an edit, because a decision is never
rewritten here.

**WHY.** A reader trying to answer *can I actually use this freely?* found four different answers: an MIT licence
file, a README silent about money, a roadmap saying revenue lives in products built on top, and two decision records
calling the project a paid product with an open-core strategy. The licence file had been MIT since June; the
documents around it had not caught up. The asymmetry was the cost, not any single sentence - and the one thing worse
than saying nothing about a business model is documenting one that does not exist.

**WHAT IT ACHIEVES.** The export that produces the public tree now applies the curation instead of remembering it. A
June export had fixed the same problems by hand *inside the export directory*, so every rebuild silently threw the
fixes away and re-shipped the originals; the replacement text for the private publish instructions now lives in the
script, which fails the build if it cannot apply it. The export also stopped rewriting the repository URL to a
"-public" name nobody will create, de-links only the files it deliberately deletes - a link that is merely wrong is
reported for a human to fix at source, never quietly rewritten into a false claim - and both twins of the script
(Windows and POSIX) now produce the same tree, byte for byte.

**NOW POSSIBLE.** An outside reader can be handed this repository and find one consistent answer about what it is
and what it costs. The remaining steps are outward and irreversible - renaming the private line, repointing every
private clone, and only then creating the public repository, in that order, because a rename redirect does not
survive its old name being reused.

---

## "In memory" meant more than SQLite meant - ADR-0092, shipped in 0.46.0

**WHAT we did.** Narrowed what counts as an in-memory database to exactly what SQLite itself opens as memory: the bare
`:memory:`, or `file::memory:` with an optional `?query` such as `?cache=shared`. Every other spelling is treated as
the file it is, and goes through the encryption-at-rest guard. The store and its connection factory now share one
definition instead of two.

**WHY.** The guard that refuses to write an unencrypted database exempts an in-memory one, because nothing persists.
The list of exempt spellings was written from a belief rather than a measurement, and the matcher behind it was
wider still. Measured on Windows during the pre-release sweep: SQLite opens `:memory:?cache=shared`, `:MEMORY:`,
`FILE::memory:`, `file::MEMORY:` and `file::memory:extra` as files on disk, and all five skipped the guard. A
consumer who spelled a shared in-memory cache the bare way got a plaintext database file while the library believed
nothing was at rest. Separately, the store checked for the exact string `":memory:"` while the factory used its own
rule, so a `file::memory:` store opened cleanly and then failed every read.

**WHAT IT ACHIEVES.** The one exemption from encryption at rest is now exactly as wide as the thing it exempts. A
spelling that reaches the disk fails closed with the refusal that names the remedy, instead of failing open in
silence.

**NOW POSSIBLE.** A shared in-memory cache works as documented (`file::memory:?cache=shared`), and a test pins both
halves: every spelling SQLite writes to disk is refused unencrypted, and an in-memory store reads back what it
appended. Code that relied on the bare spelling now gets a clear error on its first run, which is the point.

---

## The inspector stops repairing what it inspects - ADR-0093 (Metatron 0.47.0)

**WHAT we did.** The `metatron` inspector now opens a database read-only and only read-only, and every input it can
be handed ends in a documented exit code with a plain message. An empty file, a file with no event table or someone
else's event table is "not a Metatron database" (exit 6); a damaged row is named by its sequence (3 from `verify`, 8
from the reading verbs); a locked file says it is locked; an option a verb does not read is a usage error. A small
compressed row that claims to hold a gigabyte costs only what it really holds, and the library never produces more than
its stated maximum.

**WHY.** A pre-release audit ran the inspector against damaged copies of real databases. Some inputs crashed it with a
stack trace, some leaked raw database-engine text, and one was worse: when a read-only open failed, the old inspector
retried read-write, and a read-write open replays a crashed writer's journal. The tool whose only job is to look at a
damaged file without touching it was repairing the file first and then reporting on the repaired copy.

**WHAT IT ACHIEVES.** An operator can point the inspector at any file, including a damaged or hostile one, and get an
answer that is true of the file as it was, with an exit code a script can act on. The inspector's own tamper check is
held to agree with the library's by a test over the same tampered databases.

**NOW POSSIBLE.** Using the inspector as the first step of an incident: it cannot make the evidence worse.

---

## One script, one implementation - ADR-0094 (no package release; tooling only)

**WHAT we did.** Every script in `scripts/` is now one C# file, `scripts/<job>.cs`, run as a .NET 10 file-based app.
The familiar `scripts/<job>.sh` and `scripts/<job>.ps1` are still there, but each is a two-line launcher that hands
its arguments to the C# file, and a test holds every launcher to that exact text. The code the jobs share, and each
job's decisions (which tests a change reaches, whether a push only deletes branches, whether a test run was a false
green), live in a small library with its own tests. The public export builder was rewritten the same way, as named
steps instead of one long script.

**WHY.** The scripts used to come in pairs, one for macOS and Linux and one for Windows, each a full copy "meant to
behave the same". A pre-release audit checked: all 23 pairs behaved differently somewhere, and 13 real bugs sat in
them, among them a formatting check that rewrote your files if you mistyped its option, and a test selector that ran
nothing when you deleted a file.

**WHAT IT ACHIEVES.** A job cannot behave differently on Windows and Linux any more, because there is only one of it.
The 13 bugs are fixed, most with a test that fails on the old behaviour. Nothing new has to be installed: the .NET SDK
that builds the library runs the scripts.

**NOW POSSIBLE.** Changing how a script behaves is an ordinary, tested C# change, reviewed like the library.

---

## The inspector stops calling a missing key tampering - ADR-0095 (Metatron 0.48.0)

**WHAT we did.** `metatron verify` now tells a missing chain key apart from a damaged log. A keyed chain checked
without its key exits 9 and says the key is needed. With a key given, every chain or anchor mismatch still exits 3,
even when nothing recomputes under that key; the message then says the log was changed or the key is not the
writer's. A text file and a folder are
reported as "not a Metatron database" instead of "looks encrypted" and "not found". The tool also gained
`--version`, accepts the database path anywhere among the options, and names an unknown verb.

**WHY.** Two newcomers evaluated a fresh copy of the repository from its README, one on Windows and one on Linux.
Both verified the Quickstart's own database without its chain key and were told "FAIL - chain hash mismatch", the
answer for tampering. The database was intact; a monitoring script would have raised a false alarm.

**WHAT IT ACHIEVES.** An exit code a script can trust: 9 means supply the chain key; 3 means the check failed, and a
check with the writer's key that fails means the log was changed. The tool can tell a missing key from damage because
every link of a keyed chain is a message authentication code that recomputes only under the writer's key. It does
not call a failed check with a key "a wrong key": the public chain hash lets someone without the key make a changed
log look exactly like one, and a tool that then said "try without the key" would pass the forgery. So a wrong key
also reads as a failed check, the accepted cost.

**NOW POSSIBLE.** Wiring `metatron verify` into monitoring without a false alarm the first time someone forgets a key.

## A refused read stops passing for data - ADR-0096 (Metatron 0.49.0)

**WHAT we did.** An unencrypted store now opens through SQLite's own file layer (`win32` on Windows, `unix`
elsewhere) instead of the encryption library's layer wrapped around it. When the operating system refuses to read or
write the file, a read or an append throws an `IOException` that names the file and the cause, and opening the store
throws `StoreOpenException` with `CannotOpen`; on Windows the store reads the file itself before it lets a "corrupt"
verdict stand. On Linux and macOS the store no longer reads its database file through a handle of its own when it
checks errors or encryption, because closing one releases every lock the process holds on the file; the check that
encryption engaged now reads page 1 through SQLite instead. (The replication base snapshot still reads through its
own handle; its fix is the next release.) An encrypted store at a network (UNC) path or a Windows device path opens, a local device path
runs the write-ahead log by default, and a Windows verbatim path that SQLite would open as another file is refused.
The exception changes are breaking, so this is a minor release.

**WHY.** The encryption library, SQLite3MultipleCiphers, reports a failed read as a success. SQLite then uses a page
it never read: zeros, or whatever an earlier page left in that memory. On Windows another program, such as a backup or
antivirus tool, can lock part of a file and so refuse a read. Through the library a consumer then got a raw "database
disk image is malformed", could get rows the file does not hold, and at open was told the password was wrong. And on
Linux and macOS the check that encryption engaged released the store's own lock, which let another process delete a
write-ahead log the store was still writing.

**WHAT IT ACHIEVES.** For an unencrypted store, a read that did not happen is an error, never data, on every system.
An encrypted store fails safely in a different way: every page carries an authentication tag, and a page the read
never filled fails it, so it is reported as corrupt rather than returned. On Windows the store then names the lock
while it is still held; a lock released a moment earlier still reads as corrupt, so retry before restoring. On Linux
and macOS a disk error on an encrypted store reads as corrupt until the bundle carries the upstream fix. The two file
layers share the same locks and the same write-ahead log, so a store on the new layer works beside a process on an
older Metatron.

**NOW POSSIBLE.** Running a backup or sync tool over a live store's folder without a false "corrupt" from an
unencrypted store, and a clear "locked" from an encrypted one on Windows while the lock lasts.

## The replication base keeps the store's locks - ADR-0097 (Metatron 0.49.1)

**WHAT we did.** The replication pump still ships each generation's base as the raw bytes of the database file, but it
now reads them through SQLite's own file layer instead of a file handle of its own. It opens a second, read-only
connection that never runs a statement, asks SQLite for that connection's file object, and reads the file through it.

**WHY.** On Linux and macOS, closing any handle to a file releases every lock the process holds on that file. The pump
closed its handle after each base, and with it went the store's own locks. Another process could then believe the store
was gone, checkpoint the write-ahead log and delete it while the store was still writing to it. SQLite's own file layer
knows about this and keeps a handle open until the last lock on the file clears; a handle the store opened itself gets
no such care.

**WHAT IT ACHIEVES.** Shipping a base no longer leaves the store unprotected against other processes, so an
acknowledged append cannot land in a write-ahead log someone else deleted. The base is still the file as it lies on
disk, salt included, so an encrypted replica still restores. Windows was never affected, and runs the same code.

**NOW POSSIBLE.** Running durable replication on Linux or macOS beside another process that opens the same database,
such as the inspector or a backup job, without that process being able to delete the live write-ahead log.

## A refused file access says why in a value, not only in words - ADR-0098 (Metatron 0.50.0)

**WHAT we did.** The error for a refused file access now carries its cause as a value. After the store opens, a
refused read or append is a `StoreFileAccessException` (still an `IOException`) with a `Cause`; at open, the
`StoreOpenException` gains a `FileAccessCause`. The cause is `Locked`, `PermissionDenied` or `NotDetermined`. On
Windows the store also checks a file it could not open at all, so a file another program holds, or one this process
may not read, is named at open too.

**WHY.** 0.49 already found the cause on Windows, but put it only in the message. A consumer that wanted to retry on a
lock had to match the message text, and when the text changed, a lock quietly read as a corrupt database. Message text
is for people; code needs a value.

**WHAT IT ACHIEVES.** A consumer can retry on `Locked` and only on `Locked`, and report a missing permission as such,
without reading a message. The store claims a cause only when the operating system gave it one: on Linux and macOS,
where locks never refuse a read and the store cannot look at the file without losing its own locks, the cause is always
`NotDetermined`. Nothing existing changes meaning: `Failure` is still `CannotOpen`, and every `catch (IOException)`
still catches.

**NOW POSSIBLE.** A retry policy for "a backup tool has the file right now" that cannot mistake a lock for damage, and
an operator message for "this account may not read the store" that does not depend on the wording of either library.

## The gate machinery comes out - ADR-0099 (no package change)

**WHAT we did.** Removed what this repository had adopted from the old shared harness: the maintainer's pre-push hook,
the review required before a publish, the release anchor, the checks that refused a green test run, and the tests of
those gates. `CLAUDE.md` now points at the one testing policy.

**WHY.** The owner reset the machine-wide harness on 2026-10-30. The scripts these pieces called no longer exist, and
sessions were spending their effort on the machinery rather than on the product.

**WHAT IT ACHIEVES.** A commit runs a secret scan, a push runs a private-remote check, and a publish needs only a
documented version. Nothing here waits on a tool that is gone.

**NOW POSSIBLE.** The test suite and its landing can be set up once, the same way as every other repository, when the
owner asks for it.

## A reader can ask whether a key exists without creating it - ADR-0100 (Metatron 0.51.0)

**WHAT we did.** A key provider can now answer "do you hold this key?" without creating it (`IKeyLookup`, in every shipped
provider, and optionally in a `DelegateKeyProvider`). A store opened with `SqliteDatabaseOptions.NeverMintKeys` reads every
key it needs that way, at the open and at each later read or write, and a key that does not exist is a
`StoreKeyMissingException` naming the key and the store. A database password has its own existing-only path,
`SqliteDatabaseKey.GetExistingPassword`, because the password is derived before the store exists.

**WHY.** The only way to get a key was to get-or-create it. A background sweep that opened another project's encrypted log
on a machine without its keys created fresh junk keys under that log's name, then reported the mismatch as tampering. That
left keys behind and broke the rule that one name is one key for the life of a log.

**WHAT IT ACHIEVES.** Opening a log can no longer change the keystore when the option is set. A missing key is reported
as exactly that, by name, and a keystore that could not be asked is an error, never "absent". A provider that cannot answer
is refused when the store opens, not at the first read that happens to need a key.

**NOW POSSIBLE.** A sweep that reads other projects' logs and tells "this machine does not hold the key" from "the log is
damaged", without leaving anything behind on the machines it visits.

## A store can read a log and change nothing - ADR-0101 (Metatron 0.52.0)

**WHAT we did.** `SqliteDatabaseOptions.ReadOnly` opens a store that only reads. Every connection is read-only, the schema
migrations and the head-anchor adoption do not run, a checkpoint never happens, a missing key is never created, and a
log whose schema is not the one this release reads is refused with a `StoreSchemaVersionException` naming the store and both
versions. Every write, from an append to a maintenance call to a restore, throws `StoreReadOnlyException` first.

**WHY.** A background sweep opens other projects' logs just to read them, and a normal open applies migrations. A reader of
an older log quietly upgraded and rewrote it, which could break that project's own older build. A reader has no business
changing a log it does not own.

**WHAT IT ACHIEVES.** Opening another project's log leaves its database file and any `-wal` with content byte-for-byte as
they were. A log that cannot be read as it stands is reported, not repaired: a schema mismatch, a missing key, a crash
that needs a writable open, or a directory that will not take the files a write-ahead-log reader needs. SQLite still updates
the `-shm` index a reader uses, and it creates an empty `-wal` and a `-shm` when neither exists.

**NOW POSSIBLE.** A sweep can read every project's encrypted log on a machine and report what it finds, knowing that looking
at a log cannot change it.

## A store can take its key as raw bytes - ADR-0102 (Metatron 0.53.0)

**WHAT we did.** `SqliteDatabaseOptions.RawKey` keys a log with 32 bytes as they are, skipping the password stretching SQLite
does on every open. The key goes to SQLite through its own keying call, so it is never in a connection string, a trace or an
error message, and Metatron zeroes its copy when the last store closes. `SqliteEventStore.MigrateToRawKeyAsync` moves an existing
log across: it locks the file, rewrites every page under the new key, and then reopens the file to prove nothing moved. A new
log also creates its schema in one transaction now, in place of thirteen.

**WHY.** A consumer that runs one short process per event paid about 18 of every 23 milliseconds to stretch a key that was already
random. Stretching protects a human passphrase. It does nothing for 32 random bytes.

**WHAT IT ACHIEVES.** On the development PC an open, one append and a close of an existing log fell from 23 ms to 5.5 ms, and a new
log from 40.5 ms to 12 ms, with the same durability as before. A migration killed at any moment leaves a complete log under one
of the two keys. A writer still holding the log makes the migration refuse, so an acknowledged append can never be lost to it.
Lowering the commit flush and skipping the last checkpoint were measured too and gained nothing worth their risk, so they were not
built.

**NOW POSSIBLE.** A hook-style consumer can write an encrypted event in about a quarter of the store time it took before, and can
move its existing logs across once, knowing the events, the chain and the replay come out identical.

## One class of records can be forgotten inside a stream - ADR-0103 (Metatron 0.54.0)

**WHAT we did.** An event can now carry a key-scope label, `EventData.KeyScope`. Events under a label are encrypted under a key
for the pair (stream, label). `Maintenance.ShredKeyScope` destroys that one key, and `RevokeKeyScope` also revokes it in an
external key service. The label travels inside the stored value, the key rows use a form no stream name can ever imitate, and a
label's key sits under its stream's key.

**WHY.** A consumer that keeps one erasable class of records beside others in the same stream could only hide those records. The
only thing it could destroy was the whole stream's key, and that forgot everything else.

**WHAT IT ACHIEVES.** A shred of one label makes exactly those events unreadable, and they report the same marker as any shredded
event. The rest of the stream still reads, the chain still verifies and replay-to-sequence stays exact. No schema changed, so every
existing log still reads and still opens read-only. Shredding a whole stream now also forgets every label of it, with no way for
one to survive, because the label keys are held under the stream's key.

**NOW POSSIBLE.** A consumer can append sensitive records under their own label and destroy that label later, keeping everything
else in the same stream, and can make the erasure reach every backup by using a provider that can revoke.

## A raw-key migration survives a kill at its very end - ADR-0104 (Metatron 0.54.2)

**WHAT we did.** The migration to a raw key now keeps the file's key-derivation salt when it re-encrypts the file. Running the
migration again also repairs a store that an earlier version left under neither key.

**WHY.** [internal project] found that a process killed at the very end of the re-key left a store no key could open: 17 of 24 aimed kills
on a 108 MB store. The re-key wrote a new salt, so the old password derived a wrong key, and the new key could not read the
journal of old pages. Our own kill test had used delays that never reached that moment.

**WHAT IT ACHIEVES.** A kill at any moment now leaves the log complete under exactly one key: 24 aimed kills on 108 MB all did.
A store that is already damaged comes back with every event, and only after every page is proven under the new key.

**NOW POSSIBLE.** A consumer can migrate without its own crash repair, and the kill test aims by what the files show, so it
reaches the end of the re-key on any disk.

## The public copy names no internal project - ADR-0105 (no package change)

**WHAT we did.** The export that builds the public tree now leaves out the maintainer's agent instructions, the ideas
folder and the design of one internal project. Every name on one list of the maintainer's internal projects becomes
`[internal project]`, and the export stops before staging while any exported file or path still holds a listed name.
The table and the code that used to edit the instructions file for the public are gone.

**WHY.** The instructions file only works beside the maintainer's own tooling, and the contracts it points at live in
`docs/`. The old name rules gave each project its own wording and skipped a list of files, and one project name was
missing from them; a single list with one replacement is simpler to keep right.

**WHAT IT ACHIEVES.** A name the replacement misses, such as one joined to another word or written in UTF-16, stops the
export instead of shipping. The rules for the maintainer's machine names and paths are unchanged.

**NOW POSSIBLE.** The public tree can be built without a person first reading it for project names.

## The public feed gets the same packages as the private one - ADR-0106 (Metatron 0.54.4)

**WHAT we did.** A new release job puts Metatron's four packages on nuget.org. It works only on a committed copy of the
public tree. It builds the packages there, and compares every file inside them with the copies the private feed
already holds for that version. When all four match, it pushes the private feed's own files. The packages also stopped
recording anything about the clone they were built in: no commit, no branch, no link to a private repository. Every
source file now travels inside the debug symbols.

**WHY.** One version must mean one package, whichever feed it came from. Before this change, the same commit built
in two clones gave two different packages, because each recorded its own commit and its own source links.

**WHAT IT ACHIEVES.** A version on nuget.org is provably the version the private line shipped. The job refuses before
any push when a key is missing, when the tree is not a clean public copy, or when the private feed cannot be read. It
never mistakes "cannot read the feed" for "not there".

**NOW POSSIBLE.** Metatron can be published on nuget.org with one command. The first run is the owner's call.

## The critical strike pays off as the hero grows: ADR-0107 (the Slime & Sequence sample; no package change)

**WHAT we did.** In the Slime & Sequence sample, the chance of a critical strike now grows with the hero's level: 30% at
level 1, one point more per level, up to 50%. A successful crit hits for 1.8 to 2.2 times the rolled damage instead of
exactly double. A failed crit still glances for half.

**WHY.** At a flat 35% a crit was worth slightly more than an attack on average, so pressing crit every turn was always
right and the choice meant nothing.

**WHAT IT ACHIEVES.** Early on an attack is the steady choice and a crit is a gamble; as the hero levels, the crit
becomes the reward. Saved games replay exactly as before, because each turn records the damage it dealt.

**NOW POSSIBLE.** The game's two attack buttons are a real decision.

## A store refuses to write under the wrong chain key: ADR-0108 (Metatron 0.55.0)

**WHAT we did.** Before a store writes to its hash chain, it now checks that the newest events were chained under its
own chain key (or under no key, for an unkeyed store). If the newest links do not fit, the write is refused, no event is
written, and the message says what may have happened and what to run. `RechainLog` moves a log to a new key on purpose.
A store remembers the head it last checked, so a store kept open pays nothing for this while no other writer moves
the head.

**WHY.** A store opened with the wrong chain key used to append happily. The mistake only showed up later, as
"tampering" in verification, and by then the log held two chains that no single key could verify.

**WHAT IT ACHIEVES.** A wrong key is caught at the first write, while nothing is broken yet. `VerifyHead` also stopped
saying that events were dropped when none were.

**NOW POSSIBLE.** A consumer can switch chain keys safely: the store refuses an accidental switch and `RechainLog` does
a deliberate one.

## Slime & Sequence saves a whole turn or none of it: ADR-0109 (the Slime & Sequence sample; no package change)

**WHAT we did.** The game now writes the opening and each turn with one batch append. The engine decides a turn on a
working copy of the state, then the store keeps all of the turn's events or none of them. Each event of a turn names, as
its cause, the last event the game wrote before that turn.

**WHY.** A turn used to be several appends. A process killed between two of them left a save no turn produces: a dead
hero who could still act, a slime scored twice, or a free action.

**WHAT IT ACHIEVES.** A crash at any point leaves the save at the start or the end of a turn. Saves written before the
change open and replay exactly as before.

**NOW POSSIBLE.** The sample shows the batch append doing the job it exists for: one decision, one atomic write.

## A racing first key creation on Windows returns the key: ADR-0110 (Metatron 0.55.1)

**WHAT we did.** Every read of a key file in `Metatron.Sqlite` now goes through one member that shares read and delete,
never write. It reads the whole file into one array, with no stream buffer, or throws.

**WHY.** When several processes created the same key at once on Windows, one of them could fail with "The process
cannot access the file". Its read shared read only, so it failed while another handle held the file with delete access.

**WHAT IT ACHIEVES.** Racing first creations of one key on the file and DPAPI providers all return the key on disk: 0
failed rounds of 9,000 in the load program, against 14 to 17 before. A revoke no longer fails beside one of these reads.

**NOW POSSIBLE.** Several processes on Windows can create the same key for the first time together.

## The slime matches the hero, comes in three kinds, and pulls faces: ADR-0111 (the Slime & Sequence sample; no package change)

**WHAT we did.** A new slime is now the hero's level. Each one is a Dribble (easy, green), a Slime (normal, blue) or a
Brute (hard, red, with a crown), drawn at 30/50/20 and written in the log. The kind sets its HP, its attack and the
reward for beating it. Its face shows what just happened: dizzy after a crit, sweating when low, angry when it hits
you, surprised when hit, flat after a weak hit.

**WHY.** The Nth slime was level N, so the hero fell behind: a level-4 hero met a level-7 slime, and most games ended
after 7 kills. The slime's old look was a random draw that changed nothing.

**WHAT IT ACHIEVES.** Games last longer (median 16 kills, was 7), and each fight reads at a glance. Old
saves replay to the same numbers; their slimes show as normal Slimes.

**NOW POSSIBLE.** The sample shows a changed event shape done the Metatron way: a new kind, `slime.spawned.v2`, and an
upcaster that reads the old one on the fly, without touching the bytes on disk.

## A kill gets its own screen, and a death offers a new game: ADR-0112 (the Slime & Sequence sample; no package change)

**WHAT.** After a kill, Slime & Sequence shows the beaten slime with X eyes, a line with the score and XP it gave, and a
joke, and waits for a key before the next slime. Replay shows the same screen. A death draws its last turn once, then a
GAME OVER recap with [N]ew game and [Q]uit; N starts a fresh game in a new save beside the old one.

**WHY.** The next slime appeared at once, so a kill went by unseen. A death drew its last turn twice and dropped the
player to the shell with advice to delete the save to play again.

**WHAT IT ACHIEVES.** Each fight ends with a beat the player sees, and a death is a choice instead of an exit. Old saves
play and replay as before, and no event changes: both screens are drawn from the log.

**NOW POSSIBLE.** Tests press N and Q through a scripted key source, the same one play reads at a terminal, so the whole
game loop can be proved without a console.

## The essays and the DEVLOG go public, without em dashes: ADR-0113 (the public export; no package change)

**WHAT.** The public copy of this repository now carries twelve essays and the release-hardening DEVLOG, each named one by
one. Every em dash in its Markdown becomes a hyphen. The documents here keep their own text.

**WHY.** Those documents tell how the library was built, audited and repaired, and they sat in two folders that never
left the house, because their neighbours hold private machine details. The owner also wants no em dash in public text.

**WHAT IT ACHIEVES.** A new file in either folder stays private until someone names it. A named file that goes missing, or
an em dash that slips through, stops the export instead of shipping a surprise. The pages render as they did before.

**NOW POSSIBLE.** A document from a private folder can go public by name, while its neighbours stay home.

## nuget.org gets a fresh pack of the export, proven equal but for the repository link: ADR-0114 (0.55.4)

**WHAT.** The release to nuget.org now pushes the packages it packs from the public export, not the private feed's
files. Before any push it proves each package equal to the private feed's copy, entry by entry, but for the
packaging parts ADR-0106 skips and the repository link in the nuspec and the readme; it searches every file it pushes
for the private repository's name. The assemblies no longer carry a repository address.

**WHY.** The owner ruled that the private packages name the private repository, so GitHub never connects a private
version to the public one. The old release pushed the private file itself, which would have refused every release or put a dead
link on nuget.org.

**WHAT IT ACHIEVES.** The code a consumer installs, every assembly and documentation file of the `.nupkg`, is byte for
byte the same on both feeds, and each feed's packages link to the repository a reader of that feed can open.

**NOW POSSIBLE.** A version whose private packages name the private repository can go to nuget.org with the public link.

## A write refuses a log whose head anchor does not name its head: ADR-0116 (0.55.7)

**WHAT.** Before an append, a payload rewrite or a truncation replaces the head anchor, it now checks that the anchor
names the head it is about to replace, by `VerifyHead`'s own rule. When it does not, or when a log with events has no
anchor row, the write throws `StoreChainMismatchException` and writes nothing. The documents no longer say the anchor
catches a commit that a power loss takes whole.

**WHY.** A write used to re-anchor whatever head it found. After the newest events were deleted outside the store, the
next append re-anchored the shorter log, and every check passed from then on; deleting the anchor row with the tail
did the same. The power-loss sentence was never true: a commit stores its events and its anchor together, so a lost
commit takes its anchor with it.

**WHAT IT ACHIEVES.** A tail deleted outside the store stays visible: the next write refuses instead of hiding the cut.
The anchor still does not prove a log is the newest: a whole older copy of the file verifies.

**NOW POSSIBLE.** An operator who finds a refused write knows the log lost its tail, and chooses between comparing
it with a backup and `RechainLog`.

## Key providers hand back only a durable key, lock the first mint in the user's home, and revoke only what they can prove: ADR-0118 (0.55.8)

**WHAT.** On Linux and macOS a file key is handed back only after its folder entry is synced: the create opens the key
folder before it writes, syncs it after the publish whatever the publish found, and removes its file again when that
sync fails. A key folder the provider creates is synced into its parent, and removed again when that sync fails. The libsecret first-mint lock lives in one of 256
lock files under the home directory the user database gives the process's user, not under a folder the environment
chooses, and a lock that cannot be made refuses the mint. A DPAPI or libsecret revoke returns only after the delete,
or after proof that the key was never stored.

**WHY.** Each fault was reachable through normal use. A key folder this user may write but not read let a create hand
back a key a power loss could take away. Two processes of one user with different environments locked different
files and could each mint a first key under one name. A revoke returned while a locked keyring item or an unmounted drive
still held the key.

**WHAT IT ACHIEVES.** On Linux and macOS a file key a store writes under survives a power loss once it is handed back, one name has one first
key across the processes of one user that share a home directory, and a revoke that returns has removed the key or
proved it was never there. One rare race stays: a caller that read a new key just before its creator's folder sync
failed keeps a key whose file is then removed (ADR-0118, accepted residual).

**NOW POSSIBLE.** A service and a desktop session of one user can share a libsecret key name safely, and an operator
can trust a DPAPI revoke's return as evidence for an erasure request. A libsecret revoke on a Secret Service that
hides a locked collection from search can still return over a live key (ADR-0118, accepted residual).

## Replication reads the files SQLite names, and a re-key replaces the file a link leads to: ADR-0117 (0.55.9)

**WHAT.** A store now takes the name of its database file from SQLite's open writer connection, and replication reads
the base and the `-wal` by that name. Code that reaches the files with no connection open asks one new home,
`DatabaseFileLocation`, which uses realpath(3) on Linux and macOS and the final link target on Windows. A re-key
builds beside the real file, swaps that file, syncs its folder, and only then reports success. A path that leads to no
file, a working file that is a link, a link changed during the build, and a non-empty `-wal` or `-journal` named after
the real file or the target's spelling that the source open does not read are refused with nothing changed. The
`file:` URI refusal no longer shows the URI's query.

**WHY.** Metatron built the file names from the caller's text, while SQLite on Linux and macOS used the file the link
leads to. Through a link, replication shipped no write-ahead log while it reported every event durable, and an
in-place re-key replaced the link and left the real file under the old password. On Windows the same re-key aborted.
The swap was never synced, so a power loss could bring back the old-key file. A key inside a URI could reach an
exception text.

**WHAT IT ACHIEVES.** A ledger reached through a symbolic link replicates and re-keys the file SQLite uses, and the link
stays a link. A re-key's success means the new file is in place and, on Linux and macOS, its folder entry is synced.
Restore through a link and the inspector's `-wal` check still use the spelling; a later fix takes them.

**NOW POSSIBLE.** A deployment can give `DataSource` as a symbolic link to the database file, and replicate and rotate
keys through it.

## An append or a payload rewrite reads its key row, and a shred reads and tombstones in one transaction: ADR-0123 (0.55.10)

**WHAT.** An append or a payload rewrite now reads its scope's key row inside its write transaction before it
uses a cached data key. A store therefore refuses to append to a stream or a label that another store on the same
file shredded. `ShredStreamKey` and `ShredKeyScope` now read the key row, write the tombstone and commit in one
`BEGIN IMMEDIATE` transaction, and decide whether to revoke the external key from that read.

**WHY.** Two stores open on one file are normal use. The second store trusted its own cache: after the first store's
shred, it kept appending under the destroyed key, and events it acknowledged read back as shredded. A shred that
raced another store's first key mint could tombstone a row it never read, revoke nothing, and leave that row's
key-encryption key at the provider.

**WHAT IT ACHIEVES.** A shred binds every store on the file that encrypts payloads: each one refuses its next new
append to the shredded stream or label. A store opened with no payload key provider writes plaintext and reads no key
row, and a retry of an idempotency key that already committed still returns that event. A shred never tombstones a key row it did not read, so when its provider can revoke, it revokes the
key-encryption key of the escrowed row it destroys. The cache still saves the unwrap, so an append to a live stream
fetches no external key. Reads through another store's cached key stay as ADR-0044 left them.

**NOW POSSIBLE.** A consumer can open one log from two processes that both encrypt payloads, shred a stream in one,
and rely on the other to accept no new secrets for it.

## A stream id holds no NUL and no unpaired surrogate: ADR-0121 (0.56.0)

**WHAT.** A new public rule, `EventData.ValidateStreamId`, refuses a stream id that is empty, holds U+0000 (NUL), or
holds a UTF-16 surrogate that is not half of a well-formed pair. Every append on `SqliteEventStore` and
`InMemoryEventLog` applies it through `EventData.ValidateForAppend`, before any key is minted or any row is written.
`ShredStreamKey`, `RevokeScopeKey`, `ShredKeyScope` and `RevokeKeyScope` apply it before they write a tombstone or
revoke a key. The refusal is an `ArgumentException` that names the offending code unit and its index, not the id.
Reads, the payload rewrite and the offline re-key do not check, so a log an older build wrote reads as before.

**WHY.** UTF-8 turns every unpaired surrogate into the bytes of U+FFFD, and the Linux and macOS key stores read a key
name only up to its first NUL. So two different stream ids could share one data key or one external key, and a shred
or revoke of one could destroy the other's. Ordinary code can make such ids: a name cut inside an emoji, or a `"\u0000"`
from JSON.

**WHAT IT ACHIEVES.** Two different stream ids the library accepts now get different keys everywhere a stream's key
is named. A stream an older build wrote under a lone surrogate reads back with U+FFFD in its place, and that spelling
still takes appends. A stream an older build wrote under a NUL id stays readable and rewritable by sequence, but no
erasure call can name it. A retry, after the upgrade, of a keyed append an older build committed under such an id is
refused; the event stays stored. Stored NUL ids still reach the Linux and macOS key stores cut at the NUL; this
change does not cure that.

**NOW POSSIBLE.** A consumer can check a stream id for the characters the store refuses, before it builds an event.
The store's separate rule for a blank or whitespace-only id still applies at append.

## A keyed store vouches only for what its chain key signed, maintenance checks a link before it signs it again, and a writable open refuses a newer schema: ADR-0119 (0.57.0)

**WHAT.** A store with a chain key no longer anchors a log at open: a keyed log with events and no anchor reports
`NoAnchor`, and its writes are refused until `Maintenance.RechainLog` anchors it as it stands. An unkeyed log is still
anchored at open. On a keyed log, a row with no chain hash now fails `VerifyIntegrity` and `metatron verify` with the
key, wherever it sits. `metatron verify` fails a log whose newest row carries a chain hash and that has no anchor
table. `RewritePayload`, `TruncateBelow` and each `RewritePayloads` window check the stored links they are about to
sign again, and refuse with `StoreChainMismatchException` before they write. The event store's writable open refuses
a schema newer than this release's with `StoreSchemaVersionException`, as the read-only open already did.

**WHY.** Someone without the chain key could make a changed log verify, because the store did the signing for them. A
keyed open anchored a log whose tail was cut and whose schema version was rewound. A rewrite or a truncation signed a
row edited outside the store. A row inserted with no chain hash below the chained rows counted as history. And a
writable open of a newer file changed its journal mode and accepted writes under a schema it did not know.

**WHAT IT ACHIEVES.** A keyed log that verifies has a chain hash on every row that recomputes under the key, and an
anchor that names its head. A rewrite or a truncation no longer signs a change made outside the store: the change
stays for the checks to report, or goes with the rows a truncation erases. A newer file is refused before any
migration runs or any event is written. A keyed log that no release anchored, or that holds rows written before the
chain, needs one `RechainLog` after the upgrade. The anchor still does not prove that a log is the newest copy.

**NOW POSSIBLE.** An operator whose rewrite or truncation is refused for a stored link learns the row that does not
verify, and chooses between restoring a backup and accepting the log with `RechainLog`. A writable open of this release
refuses a file whose schema version is newer than the one it supports.

## A frozen source-generated context uses default options: ADR-0124 (0.58.0)

**WHAT.** `EventKindRegistry.Freeze(JsonSerializerContext)` now refuses a context whose options differ from
`Freeze()`'s in any setting that changes the bytes, its naming policy included, and names the setting. It still
refuses string enums, converters and serialization-only types. `Freeze(JsonSerializerOptions)` and the
`EventSerializer` constructor find a serialization-only context at any depth of the resolver chain and keep a copy of
the options they checked. `RegisterUpcaster` refuses a second upcaster from one source type. Both samples name each
payload property with `[JsonPropertyName]` instead of a naming policy.

**WHY.** The promise that a context's naming policy was ignored held only for the root type. A nested type generated
in metadata mode took the context's options, so the bytes differed from `Freeze()`'s and replay could return default
values with no error.

**WHAT IT ACHIEVES.** A context that `Freeze` accepts writes the bytes `Freeze()` writes, for every type it reaches. A
test stops the build when a .NET release adds a serializer setting that nobody has judged. The samples' golden traces
and old saves still read back byte for byte.

**NOW POSSIBLE.** A consumer with a camelCase context learns at startup which setting to remove, and keeps its
camelCase bytes by naming each property, as the README shows.

## A rebuild checks each page against the head it read first: ADR-0122 (0.58.1)

**WHAT.** Every rebuild to a target of 1 or more now reads the log's last sequence before its guards, and, over a log
that holds no event with a snapshot store passed, the watermark of the projection's newest snapshot through `ListInfo`.
The fold checks each page against that head and the target before it applies the page's events. A page that skips owed
events, or an empty page while events are still owed, gets one read of the lowest retained sequence, and the rebuild
throws `TruncatedHistoryException` when that read shows the owed events were truncated. The fold applies events only up
to the target or that head, and a short page ends it only there, so a rebuild that returns stops at a head the log had;
`RebuildAll` folds every projection against one head. The time-travel spec describes the page check, and the README says
a rebuild refuses events that left the log before it began or while it read.

**WHY.** Each page of a fold is its own read, and the guards checked retention only before the first page. A
truncation that committed between two pages removed events the fold had not read, and the rebuild returned a state
without them. After a truncation that removed every event, a rebuild with the snapshot store returned an older
snapshot's state as the state at a later target. A log that served pages shorter than the fold asked for made the
rebuild stop at the end of its first page. And a batch append that overtook a rebuild could leave it at a sequence
inside the batch, never the log's head.

**WHAT IT ACHIEVES.** A rebuild that loses owed events to a truncation, before it begins or while it reads, refuses
with the dedicated type instead of returning a state without them. On the normal road a rebuild pays one more read, of
the log's last sequence, and a snapshot rebuild still loads one snapshot blob. A plain `Rebuild` over a log that
truncation emptied still returns the empty state, as the README says.

**NOW POSSIBLE.** A retention job can truncate the log while time-travel reads run, and a read that loses events to it
learns the range it did not receive and the snapshot or backup that serves it. A third-party `IEventLog` that caps its
pages rebuilds to the full target.

## A truncation that empties a stream keeps the stream's version: ADR-0120 (0.59.0)

**WHAT.** `Maintenance.TruncateBelow` now writes, for each stream it empties, the sequence of that stream's last event
as the stream's floor. It writes the floors in its own transaction, before the delete, and never lowers one.
`StreamVersion` and the expected-version check of `Append` read the same value through one member: the larger of the
stream's last event and its floor. Migration #14 adds the `stream_floors` table, so the schema version is 14.

**WHY.** A stream's version was the sequence of its last surviving event. A truncation that removed all of a stream's
events dropped its version to 0. A "create if absent" append then succeeded a second time, and a writer that held the
true version was refused.

**WHAT IT ACHIEVES.** A truncation by this release never lowers a stream's version. On an emptied stream, an append
expecting 0 is refused and an append expecting the floor succeeds. A stream an older build emptied has no floor and
still reads 0. 0.57.0 and 0.58.0 refuse the migrated file, and older builds open it writable but never read or write a
floor, so every consumer on one store upgrades together.

**NOW POSSIBLE.** A consumer can snapshot and truncate past streams it no longer writes, and still guard their next
append with an expected version. `StreamVersion` gives the next expected value for an emptied stream too.

## A re-key refuses its own working files by identity, and a completed target matches the source's kept facts: ADR-0125 (0.59.2)

**WHAT.** `RekeyAsync` keeps one list of the names it deletes or creates beside the target: the partial and its
sidecars, a stale `.rekey.bak`, the target's own `-wal`, `-shm` and `-journal`, and the lock. Before its first write it
compares each name that exists with the source's real file and the target's real file by file identity, and refuses
when one is the same file or when it cannot tell. An existing distinct target now counts as a completed re-key only
when it matches the source on six kept facts: the same replayed events, stream versions with their floors, schema version,
sequence high-water, head sequence and event count. The build's own re-verify reads the same list of facts, and both
refusals name the facts that differ. The check for writes the source open does not read, shared with
`MigrateToRawKeyAsync`, refuses a `-wal` or `-journal` whose file entry it cannot read.

**WHY.** A ledger named `<target>.rekey.bak` was swept at the start, made again empty, and reported as a successful
re-key of 0 events. A case variant of the lock's name was truncated, and a ledger at the target's `-wal` was deleted
after the swap. An empty store at the target beside a fully truncated source matched its digest of zero events, so
the call reported the re-key done while the source still held its snapshots and its high-water. A target without the
source's stream floors passed the same way. And a sidecar whose metadata could not be read was taken for an absent
one.

**WHAT IT ACHIEVES.** A source that sits at one of the re-key's names keeps its events, and the call says which name it
clashes with. `Performed = false` for a distinct target now means the target matches the source in the six facts the
build's own re-verify compares, not only in the events the log still holds. ADR-0125 lists what the facts leave out,
each below the bar for a fix. Every new refusal is an `InvalidOperationException`; the working-name and sidecar-entry checks refuse
before the re-key writes anything, and no public member or stored byte changes.

**NOW POSSIBLE.** An operator can take `Performed = false` for a distinct target as proof that the target holds the
source's events, stream versions and high-water, after a truncation too. It proves no more: snapshots, checkpoints,
the tombstones of shredded streams and idempotency keys are not compared. A ledger that an older build's crashed
run left at `<target>.rekey.bak` is refused with the name to move it from, and keeps its events.

## A restore publishes one checked file by one rename: ADR-0126 (0.60.0)

**WHAT.** `RestoreFromArchiveAsync` now stages the generation beside the target under a fresh name, opens the staged
copy, checks it against the manifest, folds its frames into that one file, flushes it, and renames it onto the
`DataSource`. When the target's own `-wal` or `-journal` holds writes, the restore folds them into the target's file
first, or refuses. `FileSystemReplicationSink` writes `base.db` to a temp name and renames it after a flush. The
restore refuses an empty base and a base shorter than one database page. `ReplicationManifest` gains
`CommittedWalBytes`, the bytes the pump shipped into the generation's frames file, and the restore refuses frames
shorter than that, or frames SQLite could not apply up to their last commit.

**WHY.** A crash during a base put left a torn `base.db`, and the restore published it. A restore that the head check
refused had already written its files at the target, so the next open ran on a shortened database. And the head check
could not see lost frames that held no event: after a truncation that emptied the log, a copy without the stream
floors restored, and the store accepted a second create of an emptied stream.

**WHAT IT ACHIEVES.** A refused or interrupted restore leaves the target's database file as it was, or absent. A
generation that lost or damaged frames is refused when its manifest records the bytes shipped, whatever those frames
held. A refused open of an existing target leaves its `-wal` in place. A manifest an earlier version wrote still gets
the head check. Versions before 0.60.0 read the new manifest as absent. Two gaps stay open and named in the ADR:
damage to the salt bytes of the final commit frame alone loses that commit, and an `OnConnectionOpened` hook that
writes or checkpoints can make the frame check wrong.

**NOW POSSIBLE.** A service can run "restore if absent, then open" at startup and trust that a restore that throws left
no short database behind. A retention job can truncate a replicated store, and a lost frames file refuses the restore
when this version's pump wrote the manifest, instead of letting an emptied stream be created again.

## A close fences writes and keeps its status, and the pump ships only committed frames: ADR-0127 (0.61.0)

**WHAT.** A store that has begun to close now refuses maintenance, key and snapshot-delete writes with
`ObjectDisposedException`, before they touch the file. Three projection writes still commit while the close drains the
notifier. `GetReplicationStatus` keeps answering after the close, from the head the store read as the close began and
the head of the pump's last capture. The replication pump now reads the `-wal` header's salts and ships only whole
frames of one log run, up to the last commit frame. When the salts change, or the `-wal` shrinks below what it shipped,
it starts a new generation. Restore passes over a generation with no manifest whose staged copy's `AUTOINCREMENT`
high-water mark is below the head the nearest older manifest records. The pump numbers its first generation only from
a sink listing that succeeded.

**WHY.** Six faults could lose data or hide that it was lost. A host could not learn after `Dispose` that the final
flush failed, because the status threw. A shred or a truncation that raced the close could commit after the final
flush, so a restore undid it. After a reader blocked a rotation, SQLite could rewrite the `-wal` from its start at the
same length, and the pump called the new events durable without shipping them. A rolled-back transaction's frames
pushed the pump's offset past later commits, which never shipped. A restarted generation's base could reach the sink
without the frames that complete it, and restore chose it. A failed first listing made the pump overwrite
generation 1.

**WHAT IT ACHIEVES.** A failed final flush shows after the close as `IsFaulted` with a durable position below the last
event. An erasure that loses the race with `Dispose` throws instead of being undone by a restore. A restore of the sink
reaches the durable position the status reported, on the reset and spill roads the proof covers. A stale restarted base
is passed over, or the restore refuses; it no longer comes up short without a word. Open items stay named in the ADR:
a truncation of all events lowers the floor, a restart base taken before a shred ties it, a sink with no manifests has
no floor, and after a truncation of all events the status can show a durable position above the head.

**NOW POSSIBLE.** A host can check `GetReplicationStatus()` after `await using` ends, and refuse to discard the local
disk while it reports a fault or lag. A service can run shreds and retention beside its shutdown path without a race
that brings erased data back from the replica.

## A `file:` URI's query stays out of messages, and export refuses a taken staging name: ADR-0128 (0.62.0)

**WHAT.** Metatron.Sqlite now shows a `file:` URI data source only up to its first `?` or `#`, followed by `?...`,
in the factory's refusals, the schema check, the network-filesystem guard's refusals and log-sink lines, the
file-access refusals, and the `StorePath` of four exception types. The factory refuses a `file://` data source whose
authority SQLite would refuse, before SQLite reads it. `ArchiveSegment` refuses a `file:` URI data source, other than
an in-memory one, before it names any file. `metatron export --output FILE` creates `FILE.partial` only when nothing
is at that name; otherwise it exits 1, names the file, and leaves it as it is.

**WHY.** A `file:` URI's query can carry a key, and ADR-0117 had cut it only in the URI refusal. The other refusals,
the network guard's warnings and `StorePath` printed it whole, and SQLite's own error for a `file://` typo repeated
it. `ArchiveSegment` built the archive's file name from the URI, query included. And the export deleted whatever sat
at `FILE.partial` before it staged there: a user's saved file, a link, or the staging file of another export to the
same output.

**WHAT IT ACHIEVES.** A failed open of a URI store with a key in its query no longer puts that key in the exception,
its `StorePath`, or the consumer's log sink through the texts Metatron builds. A file at `FILE.partial` is the same
after the export as before it, and the refusal tells its owner to keep it first. ADR-0128 names what stays open: a
data source over 32,767 characters can still reach a log line on Windows through the network probe's detail, an
in-memory URI still names its archive, and the staging file is cleaned up and published by name.

**NOW POSSIBLE.** A consumer can give a keyed `file:` URI and log the refusals of a failed open, with their
`StorePath`, without first stripping the query, outside the open roads ADR-0128 names. A user can keep a file named `report.ndjson.partial` beside `report.ndjson` and export
to `report.ndjson` without losing it.

## Key providers read collection locks live and refuse key-file links: ADR-0129 (0.63.0)

**WHAT.** When a libsecret search finds no item, `LibsecretKeyProvider` now reads each listed collection's `Locked`
property live, through D-Bus, just before and just after that search. If any reads as locked, or cannot be read, or
the two reads disagree, the revoke says "cannot prove the key is gone", and the lookup and the first mint say "cannot
prove the key is absent".
The file providers' lookups treat a not-found through a key-file link as unreadable, and name the link and its target.
A DPAPI revoke refuses a key file that is a link, before any delete.

**WHY.** A Secret Service may leave a locked collection's items out of a search, and KeePassXC does so for a locked
database. The revoke then reported a crypto-shred that did not happen, and the lookup reported a key absent that
existed. A key file that was a link to a missing target read as absent, and the advice that followed sent the
operator to make a new key while the real one sat on the target. A DPAPI revoke deleted the link and left the protected key at the target.

**WHAT IT ACHIEVES.** A libsecret answer of "gone" or "absent" now needs an empty search and two reads that agree and
find no listed collection locked or unreadable. A file lookup answers absent only when the entry at the key path is not a
link. A DPAPI revoke of a link refuses and leaves the link and its target. Each refusal says "Failing closed" and what
to do: unlock, mount, or remove the link, then retry. ADR-0129 names what stays open: a database KeePassXC has closed
is not listed, so it is not seen; a collection that locks and unlocks again between the two reads is not seen; KeePassXC's recycle bin keeps
a revoked key restorable; the collection reads ask the D-Bus Secret Service even where libsecret keeps its items in a
file backend, as in a Flatpak or Snap; a DPAPI revoke of a link to an offline share waits before it refuses; one rare link shape
gets the wrong cause in its words; and the collection reads have no overall deadline.

**NOW POSSIBLE.** A GNOME Keyring user can shred a scope and trust that a revoke that returns found no listed collection
locked. A KeePassXC user, after a revoke, permanently deletes that one recycled entry (or turns the recycle bin off
for the database that holds Metatron keys). An operator whose key folder holds links to another volume gets a refusal that names the link when that volume
is not mounted, instead of advice to make a new key.

## Every replication base follows a checkpoint that emptied the -wal: ADR-0130 (0.63.1)

**WHAT.** The replication pump now puts a base only after a `TRUNCATE` checkpoint that reports busy 0, taken under the
write gate. This covers the first generation, a fault restart, a broken restart, the retry of a final flush and a
rotation. The restart's checkpoint does not wait for readers. A busy restart puts no base and is not counted as a
failure unless the store is closing. The failed-attempt count runs across passes, up to six.

**WHY.** A write that adds no event, such as a shred or a payload rewrite, leaves the head unchanged. A restart base
copied before it tied the restore's floor and was chosen, so the restore returned the old data and, after a shred, the
old key. ADR-0127 had named this as open (#69957).

**WHAT IT ACHIEVES.** After a base, the `-wal` is empty, so every frame shipped later is newer than the base. A restore
of a 0.63.1 archive keeps a shipped shred and a shipped rewrite. ADR-0130 names what stays: an archive from 0.63.0 or
older can still end in a stale base-only generation until one open with 0.63.1 puts a fresh one, and a close with a
local reader still holding the checkpoint can fault, bounded by the close.

**NOW POSSIBLE.** A host can trust that a restored copy is not below a shred the pump has shipped. A shred adds no
event, so the status's durable position does not show it: it ships with the next append, close or base. A long local
reader slows replication with the lag visible instead of faulting it, and the pump catches up when the reader ends.

## The API reference site is built by DocFX from the XML docs: ADR-0131 (maintainer tooling, no package change)

**WHAT.** `scripts/build-docs.sh` (or `scripts/build-docs.ps1`) builds a website of the public API of the four
packages from their XML documentation. It uses DocFX 2.82.0, pinned as a local dotnet tool, and the tracked
configuration in `docs/api/`. The site goes to `artifacts/api-docs/site/`, which is never committed. Any DocFX warning
fails the job, so a broken cross-reference stops it, and the job names the broken reference.

**WHY.** The XML docs were complete, because the build fails on a public member without one, but a reader saw them
only in an IDE after adding a package. DocFX is the standard .NET tool for this job and reads the docs the build
already writes.

**WHAT IT ACHIEVES.** One command turns the source into a searchable API site, with one page per public type, and
refuses to build one with a link that goes nowhere.

**NOW POSSIBLE.** At release time the maintainer builds the site in a clone of the public repository at the release
tag and pushes it to that repository's `gh-pages` branch, where GitHub Pages serves it. A reader can browse the whole
API before adopting Metatron.

## The private repository's files name it, and the public export names the public one: ADR-0115 (0.63.2)

**WHAT.** This repository's publish scripts, package links and package readmes name the private repository. The
public export writes the public repository's name in its place, and refuses to stage if the private name survives
anywhere. The CHANGELOG's old link block is gone.

**WHY.** The repository is renamed so the public one can take the old name, and whatever names the old name reaches
the public repository: a private package's link, or a landing's release.

**WHAT IT ACHIEVES.** The private side and the public side each name their own repository, and the export cannot ship
the private name.

**NOW POSSIBLE.** Once every clone's remote names the private repository, the public repository can be created under the old name.

## A docs-only change may refresh the docs site between releases: ADR-0132 (no version)

**WHAT.** Between releases, the docs site may be rebuilt from the public repository's `main` when `main` differs from
the latest release tag only in Markdown files and the docs build. Anything else still waits for the next release.

**WHY.** The site was built only at the release tag, so a fix to a guide's words waited for the next version even
when nothing else had changed.

**WHAT IT ACHIEVES.** Readers get corrected guides at once, while the API pages and sample snippets still match the
packages they can install.

**NOW POSSIBLE.** A wording fix reaches the docs site the day it lands publicly.

## Several processes can create one password store together: ADR-0136 (0.63.4)

**WHAT.** When several processes open the same new password-encrypted store at the same moment, each of them gets a
working store. A password open that fails as a wrong key now closes and opens once more.

**WHY.** The key comes from the password and a random salt kept in the file. On an empty file every process made up
its own salt, the first one's was written, and the rest were told that their correct password was wrong.

**WHAT IT ACHIEVES.** The first moments of a store are as safe to share as the rest of its life. A wrong password is
still refused, about 18 ms later than before on the PC that measured it.

**NOW POSSIBLE.** Short-lived processes, such as an agent's hooks running side by side, can record into a store none
of them created beforehand.
