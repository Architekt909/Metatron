# Samples

Every project in this folder is a runnable program that uses Metatron the way a real application does, through the
public packages. Every solution build compiles them with warnings as errors
([`Directory.Build.props`](Directory.Build.props)), so none of them can quietly stop compiling.

- New to Metatron? Start with sample **00**, which the [Getting started](../docs/api/guides/getting-started.md) guide
  builds step by step, or with the **Quickstart** below. Then work through the tour in order.
- Looking for one feature? Find it in the tour table and read that sample's `Program.cs`.
- Want to see everything working together in something bigger? Play one of the two games.

## The Quickstart

[`Quickstart`](Quickstart/Program.cs) is one program that tours six core ideas against a real encrypted SQLite
database: appending events, computing state from them, time travel, snapshots, a self-updating view, and the trace
format. It leaves the database on disk so that you can open it afterwards with the `metatron` inspector; the root
[README](../README.md) shows how.

```sh
dotnet run --project samples/Quickstart
```

## The tour: one feature per sample

Sample 00 is the first program, the one the Getting started guide builds: keys from the operating system's key
store, an encrypted store, append, fold, close and read back. Samples 01 to 16 are the core ladder. Each builds on the ones before it, and sample 16, an AI agent's run recorded
as a replayable log, is the capstone that puts them together. Samples 17 to 22 are focused extras: each shows one
more advanced feature on its own, and you can read them in any order once the ladder makes sense.

Each sample is small and starts with a comment that says what it teaches. Each one **checks itself**: it verifies
its own result and exits non-zero if the library did not behave as described. A sample that needs a database keeps
it in a temporary directory and deletes it before it exits. The last column links the architecture decision record
(ADR) that explains the feature.

| # | Sample | What it teaches | What it uses | Design record |
|---|---|---|---|---|
| 00 | [`00-getting-started`](00-getting-started/Program.cs) | The first program: keys, an encrypted store, append, fold, close and read back | `KeyProviderSelector`, `SqliteDatabaseOptions.RawKey`, `Replayer`, `ReadStream` | [ADR-0083](../docs/adr/0083-public-key-provider-selector.md) |
| 01 | [`01-append-read`](01-append-read/Program.cs) | Append immutable events and read them back in order | `SqliteEventStore`, `Append`, `ReadFrom`, `SystemClock`, `GuidIdGenerator` | [ADR-0024](../docs/adr/0024-adapter-clock-id-generators.md) |
| 02 | [`02-encrypted-at-rest`](02-encrypted-at-rest/Program.cs) | Encrypt the whole database file; the wrong key fails closed with a clear error | `SqliteDatabaseOptions.Password` | |
| 03 | [`03-projection-fold`](03-projection-fold/Program.cs) | State is a fold over the log: a read model rebuilt from events | `IProjection`, `Replayer.Rebuild` | [ADR-0001](../docs/adr/0001-metatron-scope.md) |
| 04 | [`04-time-travel`](04-time-travel/Program.cs) | Rebuild the exact state as of any past sequence | `Replayer.RebuildTo`, `RebuildEphemeral` | [ADR-0009](../docs/adr/0009-replay-to-sequence-time-travel.md) |
| 05 | [`05-optimistic-concurrency`](05-optimistic-concurrency/Program.cs) | Append only if the stream has not moved; reload and retry when it has | `Append` with an expected version, `ConcurrencyException` | [ADR-0013](../docs/adr/0013-expected-version-append.md), [ADR-0033](../docs/adr/0033-stream-version-is-the-head-sequence.md) |
| 06 | [`06-catch-up-pump`](06-catch-up-pump/Program.cs) | Keep a read model current across restarts from a stored checkpoint | `CatchUpPump`, `SqliteCheckpointStore` | [ADR-0008](../docs/adr/0008-catch-up-pump-and-checkpoints.md) |
| 07 | [`07-snapshots`](07-snapshots/Program.cs) | Restore a snapshot and fold only the events after it | `ISnapshotable`, `SqliteSnapshotStore`, `RebuildFromSnapshot` | [ADR-0007](../docs/adr/0007-substrate-lifecycle.md) |
| 08 | [`08-notifier`](08-notifier/Program.cs) | A view that updates itself on every append, with no polling, and the right teardown order | `EventNotifier`, `Subscribe` | [ADR-0015](../docs/adr/0015-in-process-event-notification.md) |
| 09 | [`09-unknown-kind`](09-unknown-kind/Program.cs) | An event kind the reader does not know is kept intact, never an error | `EventKindRegistry`, `EventSerializer`, `RawUnknownEvent` | [ADR-0002](../docs/adr/0002-flight-recorder.md) |
| 10 | [`10-upcasting`](10-upcasting/Program.cs) | Change an event's shape without rewriting history | `RegisterCurrent`, `RegisterRevision`, `RegisterUpcaster`, `UpcastingFixture` | [ADR-0010](../docs/adr/0010-upcasting-event-revisions.md) |
| 11 | [`11-replay-oracle`](11-replay-oracle/Program.cs) | Record, replay and compare a run as a regression test, masking the fields that legitimately vary | `ReplayOracle`, `TraceMask` | [ADR-0019](../docs/adr/0019-public-replay-oracle-api.md) |
| 12 | [`12-hash-chain-verify`](12-hash-chain-verify/Program.cs) | A keyed hash chain catches an edit made behind the store's back | `chainKeyProvider`, `VerifyIntegrity` | [ADR-0017](../docs/adr/0017-tamper-evident-hash-chain.md) |
| 13 | [`13-crypto-shredding`](13-crypto-shredding/Program.cs) | Forget one stream's payloads by destroying its key, with the log and chain intact | `payloadKeyProvider`, `Maintenance.ShredStreamKey` | [ADR-0018](../docs/adr/0018-crypto-shredding-per-stream-keys.md) |
| 14 | [`14-compression`](14-compression/Program.cs) | Compress large payloads on disk, invisibly to the code that reads them | `ZstdPayloadCodec`, `GetStreamSizes`, `GetStorageStats` | [ADR-0007](../docs/adr/0007-substrate-lifecycle.md) |
| 15 | [`15-maintenance`](15-maintenance/Program.cs) | Keep the log bounded: snapshot, archive, truncate, reclaim, and still replay exactly | `ArchiveSegment`, `TruncateBelow`, `Reclaim`, `SegmentArchive.Read` | [ADR-0007](../docs/adr/0007-substrate-lifecycle.md) |
| 16 | [`16-agent-run`](16-agent-run/Program.cs) | **Capstone:** an AI agent's run as one stream: resume after a crash, time-travel, golden trace | `CorrelationId`, `CausationId`, `ReadStream`, `RebuildEphemeral`, `ReplayOracle` | [ADR-0011](../docs/adr/0011-envelope-correlation-causation-metadata.md) |
| 17 | [`17-verify-without-reading`](17-verify-without-reading/Program.cs) | Let someone verify the log's integrity without being able to read its payloads | `payloadKeyProvider`, `chainKeyProvider`, `VerifyIntegrity` | [ADR-0026](../docs/adr/0026-verify-without-reading.md) |
| 18 | [`18-network-filesystem`](18-network-filesystem/Program.cs) | The journal settings for a network share, and the guard that refuses WAL on one | `JournalMode`, `LockingMode` | [ADR-0028](../docs/adr/0028-configurable-journaling-network-fs-guard.md) |
| 19 | [`19-delegate-key-provider`](19-delegate-key-provider/Program.cs) | Supply keys from your own secret source instead of the OS key store | `DelegateKeyProvider` | [ADR-0031](../docs/adr/0031-delegate-key-provider.md) |
| 20 | [`20-durable-replication`](20-durable-replication/Program.cs) | Copy the encrypted database to durable storage as it grows, and restore it on boot | `FileSystemReplicationSink`, `RestoreFromArchiveAsync` | [ADR-0029](../docs/adr/0029-durable-physical-replication.md) |
| 21 | [`21-transactional-checkpoint`](21-transactional-checkpoint/Program.cs) | Exactly-once processing: the read-model write and the checkpoint commit together | `SqliteTransactionalProjectionPump` | [ADR-0065](../docs/adr/0065-transactional-checkpoint.md) |
| 22 | [`22-main-thread-updates`](22-main-thread-updates/Program.cs) | React to new events on a game loop or UI thread: the notifier's callback only records the head, and the main thread folds | `EventNotifier`, `Subscribe`, `DegradationOccurred`, `QuiesceAsync`, `ReadFrom` | [ADR-0015](../docs/adr/0015-in-process-event-notification.md), [ADR-0049](../docs/adr/0049-store-drains-notifier-on-dispose.md) |

Run one sample, or run every numbered sample and then the Quickstart with the script. The script builds each one in
Release, reports each result, and fails if any sample fails:

```sh
dotnet run --project samples/04-time-travel
pwsh -File scripts/run-samples.ps1        # or: bash scripts/run-samples.sh
```

## The agent flight recorder

[`AgentFlightRecorder`](AgentFlightRecorder/Program.cs) is the companion to sample 16: a hook program that Claude Code
or Codex starts once per event. It records each event's names, ids and timing, never its content, in an encrypted log
that it keeps in its home folder. The script above runs only the numbered samples and the Quickstart, not the
recorder. The [guide](../docs/api/guides/scenarios/record-an-agent-run.md#record-a-real-claude-code-or-codex-session)
shows how to publish it, add the hooks and read a session back.

## The games

Two larger samples show the same features working together in a program with real state:

- [**DragonSlime**](DragonSlime/README.md) ("Slime & Sequence"): an endless terminal battler in which the log is the
  state machine, the save file and a replay debugger. It is self-contained on purpose: one folder you can copy and
  read from top to bottom.
- [**Ink & Echo**](InkAndEcho/README.md): a six-chapter chase in which the pursuer is your own event stream,
  replayed twelve turns behind you. It turns concurrency, crypto-shredding, the hash chain and replication into
  things you play. Its [TOUR](InkAndEcho/TOUR.md) maps each library concept to the file that shows it.

Ink & Echo is built on [**MetatronGameKit**](MetatronGameKit/README.md), a small library of the plumbing any game
sample needs: opening an encrypted save, choosing a key store, checking a save before trusting it, seeded
randomness, and terminal rendering. DragonSlime does not use the kit.
