# ADR-0024 - Metatron: ship production IClock/IIdGenerator in the adapter

**Status:** Accepted
**Date:** 2026-06-15
**Supersedes:** ADR-0006 §"Not in scope / deliberately rejected" - the rejection of centralizing production
`IClock`/`IIdGenerator` (that point only; ADR-0006's `SynchronizedEventWriter` decision stands).

## Context
ADR-0006 deliberately did NOT ship production `IClock`/`IIdGenerator`, on two premises: (1) they "can't live
in core (banned APIs)", and (2) shipping them "would force a 4th package for no real gain" - the four
internal consumers could hand-roll/copy ~3 lines each.

Both premises change for the **public open-source release** (surfaced by the pre-release audit's
new-developer and OSS-curmudgeon lenses): a stranger who installs the packages cannot append a single event
until they have hand-written a clock AND an id generator - "first, reinvent the clock." That is a real
first-impression onboarding tax the internal-consumers-copy assumption never weighed.

Premise (1) is about the **core**, which is correct and unchanged. But `Metatron.Sqlite` is the **adapter** -
it already depends on `System.*` (real time, real GUIDs) - so the production implementations belong there,
with **no new package** (premise (2) dissolves).

## Decision
Ship two ~3-line concrete implementations in **`Metatron.Sqlite`** (the adapter, where the core's banned APIs
are allowed):
- **`SystemClock : IClock`** - `DateTimeOffset.UtcNow`.
- **`GuidIdGenerator : IIdGenerator`** - `Guid.CreateVersion7()` (UUIDv7: globally unique + time-ordered).

The pure-core ban on wall-clock / `Guid.NewGuid` is **unchanged** (ADR-0001); these live only in the adapter
and are injected through the existing ports. Determinism for replay/tests still comes from
`Metatron.Testing`'s `ManualClock` / `MonotonicIdGenerator`.

This is **NOT** a DI-integration package (an explicit NOT in `roadmap.md`): two concrete classes implementing
existing ports - no `Microsoft.Extensions.DependencyInjection` dependency, no `AddMetatron()` magic.

**Versioning:** additive API in an existing package; no new package, ADR-0004's `packageSourceMapping` is
unchanged. Existing consumers are unaffected (they keep their own clock/id). The package `<Version>` is
bumped in lockstep at publish.

## Consequences
- (+) A new consumer appends an event with zero hand-written infrastructure:
  `new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator())`.
- (+) The decision is recorded as an honest revision on new (open-source) evidence - not silent drift.
- (−) Two more public types in the adapter (kept minimal, single-purpose, `sealed`).
- The core stays pure; replay determinism is unchanged (inject the deterministic doubles).
