# MetatronGameKit

The shared plumbing behind the game samples: opening an encrypted save, choosing where its keys live, checking
the save before trusting it, seeded randomness, terminal rendering, and the command line. A game keeps
everything about itself (its events, engine, projections, fiction and screens); the kit holds only the parts a
game built on Metatron needs no matter what it is about.

It is a class library with no entry point. Read it from a game: **Ink & Echo** (`samples/InkAndEcho`) is the
game that uses it, and its [TOUR](../InkAndEcho/TOUR.md) is the place to start. Most of the kit started as code in
**DragonSlime** (`samples/DragonSlime`), which deliberately keeps its own copies so that it stays a
copy-one-folder sample ([ADR-0080](../../docs/adr/0080-ink-and-echo-sample.md)). DragonSlime does not
reference the kit.

## What each folder holds

| Folder | File | What it shows | Library concept |
|---|---|---|---|
| `Composition/` | `EncryptedStoreBuilder.cs` | Opens a game's save: an encrypted SQLite store with a keyed hash chain, per-stream payload encryption, a notifier and an optional replication sink (the vault) | `SqliteEventStore`, `SqliteDatabaseOptions.Password`, chain and payload key providers, `IEventNotifier`, `IDurableReplicationSink` |
| | `KeystoreSelector.cs` | Picks the operating system's key store for this machine, and falls back loudly to an unprotected file when there is none; reports whether keys can be revoked | `KeyProviderSelector`, `IRevocableKeyProvider`, `UnprotectedFileKeyProvider` |
| | `BootOath.cs` | Checks a save before the game trusts it: the whole chain, then the head anchor | `VerifyIntegrity`, `VerifyHead` |
| | `HeadlessKeystore.cs` | A revocable key store that lives only in memory, for the selfcheck and the tests | `DelegateKeyProvider`, `IRevocableKeyProvider` |
| `Verification/` | `SeedCampaign.cs` | The `selfcheck` loop: run a game's replay check over a range of seeds | deterministic replay |
| | `ReplayDebugger.cs` | Steps through a recorded run frame by frame; the game rebuilds each frame from the log | `Replayer.RebuildEphemeral` (called by the game) |
| `Rng/` | `SplitMix64Rng.cs` | A fixed-algorithm random generator, so a seed replays identically on every machine | determinism |
| `Cli/` | `CommandLine.cs`, `UsageException.cs`, `ExitCodes.cs`, `InputSource.cs` | Argument parsing, exit codes, and keyboard or scripted input | none: presentation |
| `Terminal/` | `Ansi.cs`, `TerminalProfile.cs`, `ConsoleOutput.cs`, `SidePanel.cs`, `FrameAnimator.cs`, `CoverCard.cs` | Color with a plain-text fallback, UTF-8 output, safe display of untrusted text, panels and short animations | none: presentation |

## Which game uses what

Ink & Echo uses every folder. The places to see each piece in use:

- `Composition/`: `samples/InkAndEcho/Composition/StoreComposition.cs` opens the save; the `play`, `replay` and
  `inspect` verbs in `samples/InkAndEcho/Cli/` choose the key store and run the boot check.
- `Verification/`: `SelfCheckCommand.cs` runs the seed campaign over a `HeadlessKeystore`; `ReplayCommand.cs`
  drives the replay debugger.
- `Terminal/`: `Program.cs` pins UTF-8 output with `ConsoleOutput` before the first write.

The kit's own tests are in `tests/MetatronGameKit.Tests`.
