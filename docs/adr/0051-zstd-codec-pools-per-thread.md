# ADR-0051 - Metatron: the zstd codec pools per thread, not a process-wide lock (refines ADR-0007)

**Status:** Accepted
**Date:** 2026-06-17
**Refines:** ADR-0007 (substrate lifecycle - payload compression). Internal concurrency change to
`ZstdPayloadCodec`; no public API or on-disk format change. Release-hardening cross-model audit finding
**M-13**.

## Context
`ZstdPayloadCodec` compresses payloads at rest with ZstdSharp.Port. A `Compressor`/`Decompressor` instance is
not safe to use from two threads at once (per-operation state). The codec guarded against that with a single
`static Lock ZstdGate` wrapping BOTH `Encode` AND `Decode`, with a fresh instance created per call inside the
lock.

That lock was process-wide: every encode and decode across EVERY store serialized through it. Decompression is
the read path, and the thread-safe-store design (ADR-0012) promises "readers never block" - but with
compression on, concurrent readers all funnelled through `ZstdGate` and decompressed single-threaded. The
codec's comment justified the lock by claiming ZstdSharp's "ported tables and internal buffers race" even
across distinct instances - i.e. that the algorithm itself had shared mutable static state.

That claim was wrong. **Verified by execution:** 16 threads × 500 and 32 threads × 1000 concurrent round-trips
on DISTINCT (and per-thread-reused) `Compressor`/`Decompressor` instances produced **0** byte mismatches.
ZstdSharp.Port has no shared mutable static state; only sharing ONE instance across threads is unsafe.

## Decision
Drop the global lock and pool **one instance per thread**:

- A `[ThreadStatic] Decompressor` reused across all decode calls on a thread (decompression is
  level-independent, so one per thread serves every codec).
- A `[ThreadStatic] Compressor` plus the level it was built for; compression IS level-specific, so the instance
  is rebuilt only if a codec at a different level runs on the same thread.

Each thread compresses/decompresses on its own confined instances with no lock, so concurrent readers on
different threads decompress genuinely in parallel. The instances live for the thread's lifetime - a small,
bounded per-thread cost, the standard pattern for thread-confined codec state.

## Honest scope
- The unsafe unit is a *shared* instance; thread-confinement removes the sharing, so no lock is needed and the
  algorithm's own thread-independence (verified) carries the rest.
- `[ThreadStatic]` instances are not explicitly disposed (the codec is not `IDisposable` - keeping the public
  surface unchanged). They are reclaimed when the thread ends; for pool threads that is process lifetime, which
  is the same residency the per-call instances had under load, only now reused rather than re-allocated.
- No change to compressed bytes, the codec marker, or decode-of-old-rows: a published codec id stays a forever
  compatibility contract.

## Measured
A decode-heavy concurrent benchmark (8 threads × 20,000 decodes, min-of-runs): **226 ms** under the old global
lock → **46 ms** with per-thread pooling - **~4.9× faster**, exactly the "readers never block" contention the
finding called out. Single-threaded throughput is parity-or-better (per-thread reuse avoids a per-call
allocation).

## Executable proof
`tests/Metatron.Tests/PayloadCompressionTests.cs`:
- `Concurrent_encode_and_decode_round_trip_byte_exact_without_a_global_lock` - 16 threads each encode then
  decode their own payloads on shared codec instances; every round-trip must be byte-exact. A single shared
  instance used cross-thread would corrupt output; per-thread pooling does not.
- `Codecs_at_different_levels_on_one_thread_each_compress_correctly` - interleaving a level-1 and a level-19
  codec on one thread forces the per-thread `Compressor` to rebuild each alternation and both stay correct.
- The existing round-trip / shrink / threshold / truncated-frame-fails-loud / replay-invisible /
  encryption-coexist / property suites stay green.

## Consequences
- (+) Concurrent decompression is parallel again (~5× faster under contention) - the "readers never block"
  guarantee now holds with compression on.
- (+) Per-call allocation of `Compressor`/`Decompressor` is replaced by per-thread reuse.
- (+) No public API, on-disk format, or codec-id change; public-API goldens unchanged.
- (−) Thread-confined instances persist for the thread's lifetime (small, bounded). A multi-level workload on
  one thread rebuilds the compressor on each level switch - negligible (level switches are rare; one codec at
  one level is the norm).

**Versioning:** internal-only change (no public surface). Ships in the next release-hardening patch bump.
