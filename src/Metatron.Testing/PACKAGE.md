# Metatron.Testing

**Deterministic in-memory test doubles for the Metatron event-sourcing foundation (.NET 10).**

Stand up an event-sourced store in a unit test with no SQLite and no I/O: an in-memory event log,
deterministic `ManualClock` and `MonotonicIdGenerator` ports, in-memory snapshot/checkpoint
stores, and the upcasting fixture verifier: everything needed to test folds, projections, and
replay against faked ports.

Companion to the **Metatron** core package. One of four packages versioned in lockstep.

- Repository, design docs, and a runnable quickstart: https://github.com/Architekt909/Metatron
- MIT License.

_Pre-1.0 (`0.x`): the public API may shift between versions as it settles. See the repository for how to reference it._
