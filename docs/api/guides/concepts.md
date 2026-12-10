# Concepts

This page explains the ideas behind Metatron and why it works the way it does. It has no steps to follow: for
those, see the [Scenarios](scenarios/index.md). Each section links the architecture decision record (ADR) that holds
the full reasoning, for when you want more depth.

## Store what happened, not where things stand

Most apps store the current state: a balance of 120, a hero at level 7. When the state changes, the old value is
overwritten and lost.

Event sourcing stores what happened instead: "100 deposited", "50 deposited", "30 withdrawn". Each of these records
is an **event**. The events are kept in order in a **log**, and the current state is computed from them. You keep
the whole history, so you can see how any state came about, rebuild the state as it was at any earlier moment, and
check that nobody changed the record.

Metatron is an event-sourcing library that runs inside your process. The log is one SQLite file on the same machine.
There is no server, no daemon and no network.

## Events and streams

An **event** is a record that something happened. You never change an event once it is written.

A **stream** is the events of one thing: one account, one game, one agent session. You name it with a stream id.
Reading one stream gives you that thing's history alone.

Every event also has a **sequence**: its place in the whole log, across all streams, starting at 1. The store
assigns it when it appends the event, and it only increases. A sequence is how you say "the log as it was after event
N".

## The log is the source of truth

The log is the only thing Metatron stores as truth. Everything else, such as a balance, a leaderboard or a game
board, is derived from it and can be rebuilt from it.

That is why the everyday API can only append and read. There is no update and no delete. A history you can quietly
rewrite is not a history you can trust, and a rebuild from a rewritten log would give a different answer than it
gave yesterday.

Logs still need housekeeping over years. Rewriting a payload and removing old events are possible, but only through a
separate, guarded maintenance API. Its safe truncation refuses to remove events that no stored snapshot covers. See
[Keep the database small over years](scenarios/keep-the-database-small.md).
[ADR-0001](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0001-metatron-scope.md) sets out these rules.

## Kinds and payloads

Each event has a **kind** and a **payload**. The kind is the name of what happened, such as `demo.deposited.v1`.
The payload is the event's data, as JSON text.

Metatron never reads the payload. It stores the JSON as you gave it and returns it unchanged. Your code decides what
each kind means. This is what keeps Metatron free of your domain: it knows nothing about accounts, heroes or agents.

A kind is a promise. Once events with a kind are in a log, that kind must keep its meaning forever, because those
events will be read again by every later version of your code. So you never rename a kind. When a payload's shape
must change, you add a new kind with a new suffix (`.v2`) and register a converter, an **upcaster**, that turns old
payloads into the new shape as they are read. See [Change an event's shape later](scenarios/change-an-event-shape.md).

A kind your code does not know is not an error. It reads as a `RawUnknownEvent` that keeps the JSON intact, so an
older build of your app can still read a log that a newer build wrote.

## The envelope

You append an <xref:Metatron.EventData>: the stream id, the kind, the payload and a schema version. The store adds
what only it can know and hands back an <xref:Metatron.EventEnvelope>:

| Field | Set by | Meaning |
| --- | --- | --- |
| `Sequence` | the store | The event's place in the whole log. |
| `Id` | the store, from your `IIdGenerator` | A unique id for this event. |
| `OccurredAt` | the store, from your `IClock` | When the event was **appended**. Put the time something happened in your domain in the payload. |
| `StreamId`, `Kind`, `Payload`, `SchemaVersion` | you | What you appended. |
| `CorrelationId`, `CausationId`, `Metadata` | you, optional | Which request or run the event belongs to, which earlier event caused it, and your own annotations. |

The store takes the clock and the id generator as ports (interfaces you pass in) instead of reading the system
clock itself. A test can then pass a fixed clock and fixed ids, and get byte-identical events on every run.

## Folding and projections

A **projection** is the class you write that turns events into state. It implements
<xref:Metatron.Projections.IProjection>: `Reset` empties it, and `Apply` folds one event into it. To **fold** is to
apply events one at a time, in order.

One log can feed many projections, each computing a different view of the same history: a balance, a monthly
report, an audit list. Adding a new view later needs no migration. You write the projection and fold the existing
log through it.

A <xref:Metatron.Projections.Replayer> rebuilds a projection from the log. A
<xref:Metatron.Projections.CatchUpPump> keeps one current: it folds only the events after the projection's
**checkpoint**, the sequence it has already folded, and saves the checkpoint as it goes. An
<xref:Metatron.EventNotifier> tells your code the moment the log advances, so nothing has to poll. See
[React to new events](scenarios/react-to-new-events.md).

A **snapshot** saves a projection's state at one sequence. A rebuild can then start from the snapshot and fold only
the events after it. A snapshot is a shortcut, never a second source of truth: the result equals a full fold.

## Replay is exact, if your fold is pure

Replaying the same events through the same projection gives the same state every time, but only when `Apply` is
deterministic: no clock, no random numbers, no network and no AI model call inside it. Metatron guarantees its own
side of replay. It cannot check what your `Apply` does.

When replay is exact, three things follow. Loading a save is a fold. A recorded run is a regression test: fold it
again after a code change, and any difference is a change in behaviour. And a bug report can be a log: replay it in
a debugger and stop at the event where things went wrong.
[ADR-0002](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0002-flight-recorder.md) describes this
"flight recorder" use.

## Replay to a sequence

Because the log keeps every event in order, you can fold only the events up to sequence N. The result is the exact
state as it was right after event N, not an estimate. This is time travel. It powers undo, kill cams, "the board at
turn 30" and "what did the agent know at step 3". See [Look at the past](scenarios/time-travel.md) and
[ADR-0009](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0009-replay-to-sequence-time-travel.md).

## Concurrent writers

The store is thread-safe. Appends are serialized by one writer, and in the default WAL (write-ahead log) mode,
readers use their own connections and do not block it.

When two writers decide something from the same state at once, such as two purchases with the same gold, an
append can carry the **expected version** of its stream. The append succeeds only if the stream has not moved since
the writer read it. Otherwise it throws a `ConcurrencyException`, and the writer reloads and tries again.
[ADR-0013](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0013-expected-version-append.md) explains it.

## Encryption at rest and keys

A file-backed store is encrypted by default. There are two layers:

- **The whole file.** Give the store a `Password` (a passphrase) or a `RawKey` (32 random bytes). SQLite3MultipleCiphers
  encrypts every page of the file with ChaCha20-Poly1305. A store with neither refuses to open, unless you set
  `AllowUnencryptedAtRest = true` on purpose.
- **Each stream's payloads, optionally.** With a payload key provider, each payload is also encrypted with AES-256-GCM
  under a key of its own stream. Destroying that one key makes that stream unreadable while the log stays intact.
  This is crypto-shredding: see [Forget a user's data](scenarios/forget-a-users-data.md).

Keys come from a **key provider**. The first request for a name creates a random key, and every later request
returns the same one. The shipped providers keep keys in the operating system's key store: DPAPI on Windows, the
Keychain on macOS, the Secret Service on Linux. Where there is none, you can supply keys from your own source (see
[Use your own key source](scenarios/your-own-key-source.md)), or accept a plain-file provider whose name,
`UnprotectedFileKeyProvider`, is the warning. Keys never enter the log.

Every guarantee depends on where the key is kept. Nobody outside the project has audited the cryptography. Read the
README section *What the cryptography does and does not give you* before you rely on it.

## The hash chain

Each event carries a hash computed over its own stored bytes and the hash of the event before it. Changing
or removing an event breaks the chain from that point on, and a separate head anchor catches events cut
off the end. `VerifyIntegrity` walks the chain and names the first sequence where it stops matching.

Without a chain key, the chain uses SHA-256: it catches corruption and careless edits, but anyone who can edit the
file can recompute it. With a chain key, it uses HMAC-SHA256, and only a key holder can produce a chain that
verifies. Because the chain covers the stored bytes, someone with the chain key but no payload key can verify a log
without reading it. See [An audit log someone can trust](scenarios/audit-log.md) and
[ADR-0017](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0017-tamper-evident-hash-chain.md).

## Ports: the core does no I/O

The `Metatron` package is the core: events, folding, replay, serialization and the ports. It does no I/O of its own.
Everything from outside comes through a **port**, an interface you pass in: the clock, the id generator, the key
provider, the log sink, the event store itself. `Metatron.Sqlite` supplies the real implementations, and
`Metatron.Testing` supplies in-memory doubles. That split is why your logic can be tested with no database and the
same events give the same result on every run.

## What Metatron deliberately does not do

Metatron is the bottom layer: events, log, replay, encryption, keys, serialization and ports. It stops there on
purpose.

- **It holds no domain types.** It has no notion of an account, a hero, an order or an agent. Your app owns its kinds
  and its payload schema. This keeps the library usable by any app, and keeps your schema under your control.
- **It is not a server.** No daemon, no hosting, no network protocol. If many machines must write to one shared log
  over a network, a server-based event store suits that better.
- **It has no cross-process subscriptions.** The notifier works inside one process. Delivery to other processes or
  machines is something you build on top.
- **It has no aggregate framework, sagas, process managers or command bus.** Expected-version appends are as close
  to aggregates as it gets.
- **It has no query language.** It reads by sequence, stream, correlation id and event id. A richer view is a
  projection you fold.
- **It has no other database adapters.** SQLite is the only store.

The roadmap in the repository lists what Metatron will never do, and the ADRs linked above give the reasons.
