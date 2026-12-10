# Test code that uses Metatron

You want fast unit tests for your projections and your game or agent logic, with no database file. And you want a
test that fails the moment a change makes a recorded run replay differently. The `Metatron.Testing` package has
in-memory doubles for the ports, and the replay oracle for recorded runs.

```sh
dotnet add package Metatron.Testing
```

The code comes from the sample game Slime & Sequence and from
[sample 11](https://github.com/Architekt909/Metatron/tree/main/samples/11-replay-oracle).

## Steps

### 1. Pin the clock and the ids

The store stamps every event with a time from an `IClock` and an id from an `IIdGenerator`. Real ones differ on
every run. In a test, pass fixed ones: a <xref:Metatron.Testing.ManualClock> that only moves when you call
`Advance`, and a <xref:Metatron.Testing.MonotonicIdGenerator> that counts `evt-1`, `evt-2` and so on.

[!code-csharp[](../../../../samples/DragonSlime/Composition/DeterministicProfile.cs#scenario-deterministic-ports)]

Then the same inputs give the same events, byte for byte.

### 2. Run your code on an in-memory log

<xref:Metatron.Testing.InMemoryEventLog> implements the same write and read ports as the SQLite store, so code that
takes an `IEventWriter` or an `IEventLog` runs on it unchanged. The game's engine takes an `IEventWriter`, so the
test hands it an in-memory log:

[!code-csharp[](../../../../samples/DragonSlime/Verification/ReplayParity.cs#scenario-in-memory-session)]

`InMemoryEventLog` also takes an optional notifier, so you can test code that reacts to appends.

### 3. Check that a fold reproduces the live state

Two checks catch most event-sourcing bugs. First, fold the stored events into a fresh projection with
`ReplayOracle.Fold`: the result must equal the state your code built live. Second, run the same input again: the
events must be byte-identical, which `ReplayOracle.ToTrace` lets you compare as text:

[!code-csharp[](../../../../samples/DragonSlime/Verification/ReplayParity.cs#scenario-fold-parity)]

Slime & Sequence runs these checks over a range of seeds with its `selfcheck` command. A failure becomes a seed, a
trace and a diff.

### 4. Compare runs with the replay oracle

A trace is the events as newline-delimited JSON (NDJSON), one event per line, in a format that does not change from
run to run. `ToTrace` writes it and `FromTrace` reads it back:

[!code-csharp[](../../../../samples/11-replay-oracle/Program.cs#scenario-trace-roundtrip)]

`ReplayOracle.AssertEquivalent(expected, actual)` compares two runs. On a difference it throws an
`InvalidOperationException` whose message names the first event that differs and each field that differs, ready to
read in the test output.

Some fields differ on every honest run, such as the reply of an AI model. Declare them with a
<xref:Metatron.Testing.TraceMask> instead of weakening the whole check:

[!code-csharp[](../../../../samples/11-replay-oracle/Program.cs#scenario-mask)]

The mask names exactly what it ignores: ids (`MaskIds`), append times (`MaskOccurredAt`), or the payloads of the
kinds you list (`MaskedPayloadKinds`). Everything else is still compared in full.

### 5. Commit a golden trace

To pin a recorded run in your repository, call `ReplayOracle.VerifyTrace(name, events, mask)` in a test. It compares
the events with a committed file of that name in a `Golden/_Fixtures/` folder beside the test file, and returns the
committed events, ready to fold. To pin the state you fold from them, `GoldenFile.VerifyText` compares a string you
produce with a committed text file the same way.

To create or update the files, run the tests with the environment variable `METATRON_REBASELINE=1`. That is the only
way they are rewritten. Review the diff before you commit it.

## The other doubles

| Double | Stands in for |
| --- | --- |
| <xref:Metatron.Testing.InMemoryCheckpointStore> | the checkpoint store of a catch-up pump |
| <xref:Metatron.Testing.InMemorySnapshotStore> | the snapshot store |
| <xref:Metatron.Testing.InMemoryKeyProvider> | a key provider. Its keys are derived from the name, so they are the same on every run. Never use it outside tests. |
| <xref:Metatron.Testing.InMemoryConfigStore> | the config store port |
| <xref:Metatron.Testing.InMemoryLogSink> | the diagnostic log sink, so a test can assert on warnings |
| <xref:Metatron.Testing.UpcastingFixture> | not a double: it checks committed old payloads against their current shape. See [Change an event's shape later](change-an-event-shape.md). |

## Pitfalls

- **The in-memory log is not the SQLite store.** It proves your logic, not your storage. Slime & Sequence also runs
  one session on a real encrypted store and folds it back, to prove the persistence path.
- **A fold that reads the clock.** Fixed ports do not help if `Apply` calls `DateTime.UtcNow` or a random number
  generator. Put such values in the event when it is created.
- **Masking too much.** Mask the fields that truly vary, by kind. A mask on every payload proves almost nothing.
- **Rebaselining to make a test pass.** A changed golden is a changed behaviour. Read the diff and decide whether
  the change is intended.

## Read next

- [Record an AI agent's run](record-an-agent-run.md): golden traces for an agent.
- [Save a game](save-a-game.md): the engine these tests drive.
- The design: [ADR-0019](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0019-public-replay-oracle-api.md),
  and the [replay oracle spec](https://github.com/Architekt909/Metatron/blob/main/docs/specs/metatron-replay-oracle.md).
