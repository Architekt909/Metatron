# Metatron.Testing

**Test helpers for Metatron: run an event store in a unit test with no database and no I/O.**

- In-memory fakes for the event log, the clock, the id generator, the key store, snapshots and checkpoints.
- A fake clock and fixed ids, so a test produces the same events on every run.
- A replay check: commit a recorded run, and a test fails the moment replay stops matching it.
- A checker for code that upgrades an old event shape to a new one.

Goes with the **Metatron** core package. The four packages share one version.

- Source, guides and runnable samples: https://github.com/Architekt909/Metatron
- MIT License.

_Pre-1.0 (`0.x`): the public API may still change between versions._
