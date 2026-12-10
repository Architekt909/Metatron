# Inspect a database from the command line

A number on screen looks wrong, a save will not load, or you want to know how big a log has grown. The `metatron`
inspector opens a Metatron database read-only and shows you what is in it, with no code to write.

## Install it

The inspector ships as the `Metatron.Tool` package, a .NET tool:

```sh
dotnet tool install --global Metatron.Tool
```

Then run `metatron --help` for every verb, option and exit code. If your shell cannot find `metatron`, add the .NET
global tools folder (`~/.dotnet/tools`) to your `PATH`.

## Pass the key without leaking it

An encrypted database needs its key. Put it in an environment variable and pass the variable's name with
`--password-env`. A key typed on the command line lands in your shell history.

For a database opened with a `RawKey`, the value is the text `raw:` followed by the key's 64 hex digits. For a
`Password`, it is the same text your code passes.

## The four verbs

List the events of one stream, in order:

```sh
metatron inspect save.db --password-env SAVE_KEY --stream acct-1
```

`inspect` also takes `--last N` for the newest N events, `--from SEQ` for events after a sequence, and `--limit N`.
Timestamps print in your local time zone.

Show the size, the event count, the sequence range and the stored bytes of each stream:

```sh
metatron stats save.db --password-env SAVE_KEY
```

Check the hash chain and the head anchor:

```sh
metatron verify save.db --password-env SAVE_KEY --chain-key-env CHAIN_KEY
```

`--chain-key-env` names a variable that holds the hex-encoded chain key. Leave it out for a log with an unkeyed
chain. `--head` runs only the quick check of the head anchor.

Write the whole log as newline-delimited JSON (NDJSON), one event per line:

```sh
metatron export save.db --password-env SAVE_KEY --allow-plaintext-export --output run.ndjson
```

An export of an encrypted database writes decrypted text, so it needs `--allow-plaintext-export`. Writing that text
to the terminal instead of a file also needs `--force`.

## What it can and cannot show

- It never writes to the database. It opens it in SQLite's read-only mode. In WAL mode, SQLite may still create the
  `-wal` and `-shm` files beside it.
- It holds no payload keys. A payload encrypted per stream (for crypto-shredding) shows as
  `{"metatron.encrypted":true}`, while the event's other fields and the chain check still work.
- It refuses a database with an unfinished write (a write-ahead log or a journal to recover), because recovering
  means writing. It tells you how to recover it.

## Exit codes

| Code | Meaning |
| --- | --- |
| 0 | OK. |
| 1 | Usage error. |
| 2 | Failure: a locked or unreadable file, a refused plaintext export, or an unexpected error. |
| 3 | `verify` found an integrity problem. |
| 4 | The database file was not found. |
| 5 | The file looks encrypted, and the key is missing or wrong. |
| 6 | Not a Metatron database. |
| 7 | `verify` cannot run: the log has no hash chain. |
| 8 | The database is corrupt. |
| 9 | `verify` cannot run: the chain is keyed and no chain key was given. |

`metatron --help` gives the full meaning of each code. A script can branch on them.

## Run it from a clone

From a clone of the repository, you can run the inspector with nothing to install:

```sh
dotnet run --project src/Metatron.Tool -- inspect save.db --password-env SAVE_KEY
```

## Read next

- [An audit log someone can trust](audit-log.md): what `verify` checks.
- [Look at the past](time-travel.md): rebuild the state at any sequence in code.
- The repository's README, section *The `metatron` inspector*, covers every option and exit code.
