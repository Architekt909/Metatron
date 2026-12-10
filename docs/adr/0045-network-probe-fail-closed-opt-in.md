# ADR-0045 - Metatron: opt-in fail-closed on an uncertain network-filesystem probe (amends ADR-0028)

**Status:** Accepted
**Date:** 2026-06-17
**Amends:** ADR-0028 (configurable journaling + the network-filesystem WAL guard). Refines its "detection fails
open" rule; does not reverse the default. Release-hardening cross-model audit finding **M-41**.

## Context
ADR-0028's WAL guard refuses WAL journal mode on a path detected to be on a network filesystem (where SQLite's
WAL is unsafe). Detection is a best-effort managed `DriveInfo` probe and was **fully fail-open**: ANY error -
an exotic/locked mount whose `DriveType`/`DriveFormat` throws, a path under no recognizable mount, a Docker
volume / WSL path where the probe can't place the filesystem - returned `false` (treated as local), so WAL
proceeded undetected. On such infrastructure a WAL on a hidden network share can silently corrupt acknowledged
data (M-41).

The conservative format list never misclassifies a local filesystem as network, so a false *positive* refusal
is not the concern; the concern is the false *negative* - an unprobeable network mount slipping through as
"local".

## Decision
Make the probe **tri-state** and add an **opt-in fail-closed mode** for the uncertain case.

1. `NetworkFilesystem.IsLikelyNetwork` now returns `NetworkProbeResult` ∈ { `Local`, `Network`, `Indeterminate` }:
   - `Network` - confirmed (UNC / `DriveType.Network` / a network format name).
   - `Local` - probed cleanly, not network (`:memory:`, an empty path, and a placeable non-network mount).
   - `Indeterminate` - the probe ERRORED: a matched mount's type/format could not be read, no mount matched the
     path, or the probe threw. We learned nothing - neither proven local nor proven network.
2. New `SqliteDatabaseOptions.FailClosedOnNetworkProbeError` (default `false`):
   - `false` (default) - `Indeterminate` is treated as local and WAL proceeds (**fail-open preserved**, so a
     detection hiccup never blocks a legitimate local store), but the uncertainty is surfaced as a `LogSink`
     warning so an operator on exotic infra can notice and opt in.
   - `true` - WAL on an `Indeterminate` path is **REFUSED** with a typed, actionable error, unless
     `AllowWalOnNetworkFilesystem` also opts out. Use it where a path could plausibly be an unclassifiable
     network mount and a silently-corrupting WAL is unacceptable.
3. A `Network` result is refused regardless of this flag (unchanged). `AllowWalOnNetworkFilesystem = true` still
   overrides both the confirmed-network refusal and the new uncertain-case refusal. Non-WAL journal modes
   (Truncate/Delete/Memory) are never guarded - they are safe on a network share.

## Honest scope
- The default behavior is unchanged: existing local stores see no new refusal. This is purely an **opt-in**
  strengthening for consumers who would rather refuse than risk a hidden network WAL.
- It does not improve the *detection* itself (still managed `DriveInfo`, no native interop - ADR-0027). It lets
  a consumer choose the safe interpretation of the detector's "I don't know", and makes that "I don't know"
  visible (a warning) even in the default mode.

## Executable proof
`tests/Metatron.Tests/JournalModeAndGuardTests.cs` (deterministic via the tri-state `NetworkProbeForTests` seam):
- `An_indeterminate_probe_proceeds_by_default_so_a_detection_hiccup_never_blocks_a_local_store` - default mode
  opens on an `Indeterminate` probe and emits the uncertainty warning.
- `An_indeterminate_probe_is_refused_when_fail_closed_on_probe_error_is_opted_in` - strict mode refuses with the
  actionable message (`could not determine`, `FailClosedOnNetworkProbeError`, `Truncate`, `AllowWalOnNetworkFilesystem`).
- `An_indeterminate_probe_in_strict_mode_can_still_be_opted_through_with_allow_wal` - the explicit override wins.
- `An_indeterminate_probe_does_not_fire_for_a_non_wal_journal_mode` - Truncate is never refused.
- `A_memory_database_classifies_as_local_never_indeterminate` / `A_local_temp_path_classifies_as_local_under_the_real_probe`
  \- the REAL probe (no seam) returns `Local` on the detectable cases, so a normal local store is never refused.
- The existing confirmed-network refuse / opt-out-warn / local / non-WAL tests stay green (the `bool` seam
  values became `NetworkProbeResult.Network` / `.Local`).

## Consequences
- (+) A consumer on exotic infrastructure can fail closed on an unclassifiable path instead of risking a silent
  network-WAL corruption; even the default mode now SURFACES the uncertainty.
- (+) Backward-compatible default - no new refusal for existing local stores.
- (−) Additive public API: one new `bool` option. The `Metatron.Sqlite` public-API golden was deliberately
  re-baselined (one added line: `FailClosedOnNetworkProbeError`).

**Versioning:** additive public API (one optional `init` property). Ships in the next release-hardening minor
bump.
