# ADR-0068 - Metatron: interface-driven replication notifier

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0015 (in-process event notification), ADR-0029 (durable replication). Round 2 finding **M-31**.

## Context
Durable replication is wired to the **concrete** `EventNotifier`, not `IEventNotifier`, so a consumer's own `IEventNotifier` implementation breaks replication at runtime - the port abstraction is a lie at that seam.

## Decision
Drive the durable-replication pump from **`IEventNotifier`** plus a documented subscription contract. If a concrete-only capability genuinely blocks interface-driving (CC determines against the live code), the honest alternative is to **document the notifier as deliberately non-extensible** - but interface-driven is the default and matches the port discipline.

## Consequences
- (+) The notifier port becomes truly substitutable, or is honestly documented as not.
- (−) May require lifting a capability from the concrete type onto the interface; scoped at spec time.
- (=) Replication semantics unchanged.

**Versioning:** behavioral/interface → minor bump on landing.
