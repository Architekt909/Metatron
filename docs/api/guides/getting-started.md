# Getting started

This tutorial builds a small program that keeps the balance of one bank account in an encrypted database file. You
need the .NET 10 SDK and a few minutes. At the end you have a working program, and you know the four parts that
every Metatron program wires together: a key provider, a connection factory, a store and a projection.

## What you will build

The program does five things:

1. It gets its encryption keys from your operating system's key store.
2. It opens an encrypted database file and appends three events: two deposits and a withdrawal.
3. It computes the balance from those events, and then the balance as it was after the first event.
4. It closes the file.
5. It opens the file again and reads the events back.

The finished program is
[sample 00](https://github.com/Architekt909/Metatron/tree/main/samples/00-getting-started) in the repository. Every
piece of code on this page comes from that sample, and every build of the repository compiles it. The sample also
creates a temporary folder for its files, deletes it at the end, and checks its own result; your program needs none
of that.

## The words this page uses

Event sourcing has its own words. You need these seven:

- **Event:** a record that something happened, such as "100 deposited". Once it is written, it does not change.
- **Stream:** the events of one thing, such as one account. A stream id names it, here `acct-1`.
- **Log:** every event of every stream, in the order they were written. Metatron keeps the log in one SQLite file.
- **Store:** the object that reads and writes the log, `SqliteEventStore`.
- **Sequence:** the place of an event in the whole log: 1, 2, 3 and so on. The store assigns it.
- **Kind:** the name of what happened, such as `ledger.deposited.v1`. You choose it, and you keep it forever.
- **Projection:** a class you write that turns events into state, such as a balance. Feeding events through it one
  at a time, in sequence order, is called a **fold**.

## Before you start

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). The command `dotnet --version` must
show `10.0` or later. Metatron targets .NET 10 only, so an older SDK fails to build the program.

## Step 1: Create the project

Create a console project and add the two packages:

```sh
dotnet new console -n Ledger
cd Ledger
dotnet add package Metatron
dotnet add package Metatron.Sqlite
```

`Metatron` is the core: events, projections and replay. `Metatron.Sqlite` is the encrypted SQLite store and the
key providers. `Metatron.Sqlite` depends on `Metatron`, so NuGet installs the core either way, but naming both makes
the dependency plain in your project file. The packages always share one version number, so keep them at the same
version.

At the top of `Program.cs`, import three namespaces with `using` lines: `Metatron`, `Metatron.Projections` and
`Metatron.Sqlite`. The steps below add code to `Program.cs` in the order shown, and two more files beside it.

## Step 2: Name your event kinds

A kind is stored with every event, so write each one once, as a constant. Add a file `LedgerKinds.cs`:

[!code-csharp[](../../../samples/00-getting-started/LedgerKinds.cs#kinds)]

The `.v1` suffix is a convention, not a rule. It leaves room for a `.v2` if the shape of the payload must change
later. [Event kinds are forever](essentials/event-kinds.md) explains why.

## Step 3: Get the keys

A **key provider** creates a random key the first time you ask for a name, stores it, and returns the same key
every time after. `KeyProviderSelector` picks the key store of the operating system you run on:

[!code-csharp[](../../../samples/00-getting-started/Program.cs#keys)]

- On Windows, the keys are files in `KeyDirectory`, protected with DPAPI (the Windows Data Protection API) for
  your Windows user account.
- On macOS, the keys are items in your Keychain, under the service name you give.
- On Linux, the keys are secrets in the Secret Service (for example GNOME Keyring), under the schema you give.

In your program, set `keyDirectory` to a folder such as `"keys"`, and set `posture` to `null`. A null posture
selects the operating system's key store. The sample sets it to `"unprotected"` so that it runs on any machine and
leaves nothing in your key store: its keys are plain files in a temporary folder.

On a machine with no key store, such as a Linux container or a server with no desktop keyring, the first key
request fails with an error. It never falls back to a weaker store by itself.
[Keys and where they live](essentials/keys.md) shows what to do there.

## Step 4: Open the store

A **connection factory** describes the database file and its key. The **store** opens the file through it:

[!code-csharp[](../../../samples/00-getting-started/Program.cs#open)]

Set `databasePath` to a file name such as `"ledger.db"`. The folder must exist; the store creates the file.

- `RawKey` is the key of the whole file: 32 random bytes from the key provider, under the name `ledger-db`. The
  first run creates that key, and every later run gets the same key back.
- `SystemClock` and `GuidIdGenerator` give the store the current time and a unique id for each event. A test can
  pass fixed ones instead, so that every run writes the same events.
- `chainKeyProvider` keys the tamper-evident hash chain, which lets you detect an edit made behind the store's back.

`OpenStore` builds a new factory each time on purpose. A factory with a `RawKey` erases its copy of the key when
its store closes, so it cannot open the file a second time.

## Step 5: Append events

Open a store in a block, `using (var store = OpenStore()) { ... }`, so that it closes when the block ends. Inside
the block, append three events:

[!code-csharp[](../../../samples/00-getting-started/Program.cs#append)]

You fill in four fields of `EventData`: the stream, the kind, the payload as JSON text, and the version of the
payload's shape. Metatron stores the payload and never reads it. `Append` returns the stored event, which carries
the sequence the store gave it.

## Step 6: Write the projection

Nothing above stored a balance. The balance is state, and a projection computes it from the events. Add a file
`BalanceProjection.cs` that starts with `using System.Text.Json;`, `using Metatron;` and
`using Metatron.Projections;`, followed by this class:

[!code-csharp[](../../../samples/00-getting-started/BalanceProjection.cs#projection)]

A projection has four members. `Name` identifies it. `Position` is the sequence of the last event it folded.
`Reset` empties it. `Apply` folds one event into it. `Apply` must give the same result for the same events, so it
uses no clock, no random numbers and no network. The log can also hold events of kinds this projection does not know,
so `Apply` checks the kind before it reads the payload. It still sets `Position` for such an event, so the fold
moves past it.

## Step 7: Fold the events into a balance

Inside the same `using` block, fold the log through the projection:

[!code-csharp[](../../../samples/00-getting-started/Program.cs#fold)]

`Rebuild` empties the projection, then folds every event in the log into it. `RebuildEphemeral` makes a new
projection, folds only the events up to the sequence you give, and returns it. That is time travel: the state as it
was at any earlier point. Neither call changes the log.

## Step 8: Close, open again and read back

When the `using` block ends, the store closes. Open the file again with a new store and read the stream back:

[!code-csharp[](../../../samples/00-getting-started/Program.cs#read)]

`ReadStream` returns one stream's events in sequence order. The second store opens the same encrypted file because
the key provider returns the same keys.

## Step 9: Run it

Run the program with `dotnet run`. It prints this (your times differ):

```text
acct-1 now: 120
acct-1 after event 1: 100
#1 2026-12-10 12:41:07Z ledger.deposited.v1 {"amount":100}
#2 2026-12-10 12:41:07Z ledger.deposited.v1 {"amount":50}
#3 2026-12-10 12:41:07Z ledger.withdrawn.v1 {"amount":30}
```

Run it again and it prints `acct-1 now: 240` and `acct-1 after event 4: 220`, then six events: the log keeps the
first run's events, and the second run appends three more. The keys stay in your key store under the names `ledger-db` and `metatron-chain`. If you delete
`ledger.db` and its `-wal` and `-shm` files, the next run starts a new log with the same keys. If you delete the
keys but keep `ledger.db`, the next run creates new keys, and the old file no longer opens.

## Where next

- **The essentials.** Seven short pages on what every program must get right:
  [keys](essentials/keys.md), [opening and closing](essentials/open-and-close.md),
  [event kinds](essentials/event-kinds.md), [projections](essentials/projections.md),
  [concurrent writers](essentials/concurrency.md), [errors](essentials/errors.md) and
  [backups](essentials/backups.md).
- **The samples.** Twenty-three small programs, each showing one feature, and two games.
  [A guide to the samples](samples.md) says what each one teaches.
- **The API reference.** Every public type, from its XML documentation: start at
  <xref:Metatron.Sqlite.SqliteEventStore>.
