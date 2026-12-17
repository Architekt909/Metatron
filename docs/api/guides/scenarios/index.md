# Scenarios

Each page here starts from a task you came with, shows the steps and the code, and lists the pitfalls. Every code
block on these pages is taken from a sample in the repository's `samples/` folder. Every build of the repository
compiles the samples, and each sample checks its own result when it runs, so the code you read is code that works.

New to event sourcing? Read [Concepts](../concepts.md) first. It explains the words these pages use.

## Build features

- [React to new events as they are appended](react-to-new-events.md): update a view, a panel or a cache when an
  event lands, safely, including from a game loop or a UI thread.
- [Save a game (or any app state)](save-a-game.md): the log is the save file, and loading is a fold.
- [Look at the past: time travel](time-travel.md): the exact state at any earlier point.
- [Record an AI agent's run](record-an-agent-run.md): resume, inspect and regression-test an agent, and record a
  real Claude Code or Codex session from its hooks.
- [Change an event's shape later](change-an-event-shape.md): new fields without rewriting history.

## Trust and privacy

- [An audit log someone can trust](audit-log.md): the keyed hash chain, and verifying without reading.
- [Forget a user's data](forget-a-users-data.md): crypto-shredding one stream.

## Run it in production

- [Keep the database small over years](keep-the-database-small.md): compression, then snapshot, archive and
  truncate.
- [Replicate to durable storage and restore](replicate-and-restore.md): survive a lost disk.
- [Put the database on a network share](network-share.md): the settings that are safe there.
- [Use your own key source](your-own-key-source.md): keys from a vault or an environment variable.

## Tools and tests

- [Test code that uses Metatron](test-your-code.md): in-memory doubles and the replay oracle.
- [Inspect a database from the command line](inspect-a-database.md): the `metatron` tool.
