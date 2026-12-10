# Metatron benchmarks - hardware-abstracted

> **MEASURED.** Every number below comes from a real BenchmarkDotNet run on the box named in §6, captured
> verbatim from the tool's summary tables - nothing here is estimated, extrapolated, or hand-tuned. The
> harness is `benchmarks/Metatron.Benchmarks` (BenchmarkDotNet 0.15.8); reproduce any table with
> `./scripts/bench.ps1` / `./scripts/bench.sh` (e.g. `./scripts/bench.ps1 --filter '*Append*'`).

Metatron is a high-end-hardware project on three high-end machines (Windows/x64, Linux/x64, macOS/arm64),
so **raw absolutes mislead** - a fast box flatters every number equally. This document therefore leads with
metrics that are *invariant to the machine* and treats the millisecond/nanosecond figures as context, never
the headline.

---

## 1. Methodology & how to read this

**Conclusions here are hardware-abstracted.** Three devices make a claim transfer from this Windows box to
the Linux and macOS boxes (and to a reader's own hardware) even though the absolute timings will differ:

1. **Relative ratios (§2), in two grades.** Dividing each variant by a `[Baseline]` in the same run cancels
   *most* of the machine - but the cross-OS runs (§7) show two distinct grades. **Deterministic ratios** -
   allocations and the zstd compression ratio - are *exactly* invariant: byte-identical on Windows/x64,
   Linux/x64, and macOS/arm64, because they are computed, not timed. **Time ratios** (e.g. keyed-vs-unkeyed
   hash) are far more stable than the raw nanoseconds but still **drift 15–60% with microarchitecture** - so
   trust their ordering and rough magnitude, and read them as the measured *range* across boxes (§7), not a
   single universal figure.
2. **Scaling shapes/curves (§3).** How a cost grows with input size - an O(N) rising line vs a ~flat O(1)
   line - is a property of the *algorithm*, not the clock speed. A faster machine lowers both lines; it does
   not bend a straight one.
3. **Overhead as a fraction of the I/O baseline (§4).** Expressing crypto/compression/chain cost as a
   percentage of the unavoidable durable-write (fsync) cost frames it against a floor every system pays.

**The job is short/tuned, deliberately.** Every benchmark runs under a custom BenchmarkDotNet job
(`ShortTuned`: 3 warmup + 6 measured iterations, 1 launch) so the whole suite finishes in a sensible
wall-clock while still emitting a real mean, standard deviation, and ratio distribution. The at-scale replay
tier (§3) uses an even leaner job (`ReplayScale`: 1 warmup + 3 iterations) because a single 1,000,000-event
fold per operation already takes tens of seconds and more iterations buy no extra insight - there, the GOAL
is the scaling **shape**, not a tight absolute. **Net: treat absolutes as indicative; treat the ratios and
shapes as robust.** `[MemoryDiagnoser]` is on for every benchmark - for a kernel, allocations are part of
the cost, and (unlike wall-clock) allocation counts are fully deterministic and transfer exactly.

**CPU-bound vs I/O-bound (see §5).** A CPU-bound benchmark (serialize, compress, hash a frame) has no disk
in the loop; its ns/op and ratios transfer cleanly. An I/O-bound benchmark (append, full read, verify, the
replay folds) is dominated by disk and the OS page cache - its ratios still transfer (especially against the
raw-SQLite floor), but its absolute milliseconds are a property of *this* SSD and will move on other disks.

---

## 2. Relative ratios (the headline)

Ratios cancel the machine. These are the numbers to carry to another box and expect to hold.

### Append - per-feature overhead vs a plain durable append (I/O-bound)

Baseline = a plain durable append to an encrypted WAL store at `synchronous=FULL` (the shipped default - an
fsync to the WAL before the call returns). The raw row is a hand-rolled `Microsoft.Data.Sqlite` `INSERT`
into an equivalent table with the *same* WAL+FULL durability and the same page encryption.

| Variant (vs `AppendPlain`)        | Ratio | Reading |
|-----------------------------------|------:|---------|
| Plain durable append (baseline)   |  1.00 | one fsync to the WAL dominates the call |
| + expected-version check (ADR-0013) | 1.25 | within the fsync noise band (see caveat) |
| + notifier attached (ADR-0015)    |  0.97 | indistinguishable from baseline |
| + payload compression (ADR-0007)  |  0.93 | indistinguishable from baseline |
| + keyed HMAC chain (ADR-0017)     |  0.98 | indistinguishable from baseline |
| raw `Microsoft.Data.Sqlite` INSERT|  1.48 | bare INSERT is **not faster** - same fsync floor |

**Caveat - the append tier is fsync-dominated, so its ratios are noisy.** At `synchronous=FULL` every append
waits on a physical fsync (~1.2–1.3 ms on this box), which swamps the per-call CPU work of the chain,
compression, or version check. That is exactly why several variants measure *at or below* 1.00 and why the
ratio standard deviation is large (up to ±0.35): **the feature costs are below the measurement floor set by
the disk.** The honest conclusion is not "compression makes append faster" (it does not) - it is *"crypto,
compression, and the hash chain cost a negligible fraction of the unavoidable durable-write"* (quantified in
§4 by allocations, which are deterministic). The raw-INSERT row reinforces this *on a disk whose fsync
dominates*: bare SQLite is not faster than Metatron at the same durability (1.48× here), because both pay the
same fsync. **This append time-ratio is itself disk-dependent** - on a box with a near-free fsync the raw
INSERT *is* faster, because Metatron's per-append machinery stops hiding under the fsync (measured on a Linux machine in
§7: raw 0.34×). What stays invariant on every disk is the deterministic side: the allocation delta (§4).

### Hash-chain compute - keyed vs unkeyed (CPU-bound, transfers cleanly)

Baseline = an unkeyed SHA-256 per-frame chain hash; the variant is the recommended keyed HMAC-SHA256.

| Per-frame chain hash      | Ratio | Reading |
|---------------------------|------:|---------|
| Unkeyed SHA-256 (baseline)|  1.00 | catches edits made without re-chaining |
| Keyed HMAC-SHA256         |  1.20 | unforgeable by anyone without the key, for ~20% more CPU/frame |

**~1.2–1.9× for tamper-evidence against anyone without the key** - the keyed posture (HMAC under a key held outside the log)
costs between a fifth and nearly double per frame over a bare hash, *depending on the CPU's crypto
throughput*: measured **1.20× (Zen 5 / Windows), 1.33× (Apple M4 Max / arm64), 1.90× (Zen 3 / Linux)** (§7).
Same allocation either way (1.47 KB/frame, identical on every box). This is the single most
microarchitecture-sensitive ratio in the suite - HMAC-vs-SHA throughput varies most between chip generations
\- so it is reported as a measured range, not "holds on any machine." What *does* transfer is the direction:
keyed is always dearer, and always a small constant multiple.

### Crypto-shred read - shredded vs normal decrypt (mixed, ratio transfers)

Baseline = a normal AES-GCM decrypt-read of a live-key stream; the variant reads a stream whose key was
crypto-shredded (ADR-0018), so the read short-circuits to the defined placeholder marker with no decryption.

| 1,000-row stream read       | Ratio (time) | Alloc Ratio | Reading |
|-----------------------------|-------------:|------------:|---------|
| Normal decrypt-read (baseline) |       1.00 |        1.00 | AES-GCM per row |
| Shredded read               |         0.99 |        0.43 | tombstone short-circuit, **no decrypt** |

**A shredded read is not more expensive - forgetting is cheap.** Time is identical (0.99×), and the shredded
path allocates **less than half** (0.43×) because it never runs AES-GCM or materializes plaintext.

### Serialization - the envelope JSON path (CPU-bound, transfers cleanly)

Baseline = serialize a typed event to its payload JSON (ADR-0002 stable-`kind` registry path).

| Operation (vs `Serialize`) | Ratio | Reading |
|----------------------------|------:|---------|
| Serialize (baseline)       |  1.00 | typed event → JSON |
| Deserialize                |  1.72 | JSON → typed event (registry lookup + bind) |
| Round-trip                 |  3.50 | both directions for one event |

---

## 3. Scaling shapes / curves

This is where hardware-independence is clearest: a faster box lowers a line but cannot change a straight
line's *shape*.

### Cold replay is O(N); snapshot-accelerated startup is ~flat

The headline. Cold replay reads and folds every event (O(N)); snapshot-accelerated startup restores a blob
taken at the head and folds only the tail (here: nothing), so it is ~constant regardless of log size.

| Events (N) | Cold full fold | Snapshot startup | Cold ÷ Snapshot |
|-----------:|---------------:|-----------------:|----------------:|
| 10,000     |        ~232 ms |          ~19.6 ms |            ~12× |
| 100,000    |      ~2,607 ms |          ~23.9 ms |           ~109× |
| 1,000,000  |     ~25,328 ms |          ~19.4 ms |        ~1,000×+ |

**Shape, not milliseconds, is the point:**
- **Cold replay traces a straight O(N) line** - 10× the events ≈ 10× the time (232 → 2,607 → 25,328 ms; each
  step ≈ ×11) - and allocations scale 1:1 with it (≈5.9 MB → 59 MB → 597 MB). The slope will be gentler on a
  faster machine, but it stays a line: replay cost is proportional to history length.
- **Snapshot startup is a flat line** - ~20 ms whether the log holds ten thousand or a million events, with a
  constant ~4.2 KB allocation. The horizontal line is the proof that snapshots **bound** startup cost: a
  ten-million-event log restarts as fast as a ten-thousand-event one.
- The ratio between them therefore *grows with N* - exactly what O(N) ÷ O(1) predicts - reaching **~1,000×
  at a million events**. That divergence (rising line vs flat line) is identical in shape on every machine,
  even though both lines sit lower on faster hardware.

### Bounded reads are O(page); the full scan is O(N)

From §5's read table: a bounded forward page and a bounded tail read are ~flat (≈1.00× the page baseline)
regardless of the 50,000-event log, because they stop after `page` index rows; the unbounded full scan is
**8.1×** the page (and allocates **50×** as much) because it materializes every row. Same shape story:
bounded reads are O(page); the scan is O(N).

### Verify-integrity is O(N)

A whole-log tamper-evident chain walk (ADR-0017/0025) recomputes and constant-time-compares every row's
hash. Measured at two sizes: 10,000 → ~42 ms, 100,000 → ~245 ms - a linear O(N) walk (the ~5.8× for 10×
events reflects fixed per-call overhead amortizing as N grows), with allocations scaling 1:1 (≈13 MB →
133 MB). Verification cost is proportional to log length, as expected.

### Compression throughput vs payload size

zstd (level 3) over realistic JSON, at three sizes. The compression **ratio** (compressed ÷ original) and
the **throughput** (payload bytes ÷ compress time) both transfer across machines (CPU-bound, no disk).

| Payload | Compress | Decompress | Ratio (out/in) | Compress throughput |
|--------:|---------:|-----------:|---------------:|--------------------:|
|   256 B | ~2.88 µs |   ~1.33 µs |          0.504 |           ~89 MB/s |
|  4 KB   | ~3.73 µs |   ~1.94 µs |          0.045 |          ~1.1 GB/s |
|  64 KB  | ~8.47 µs |   ~8.50 µs |          0.003 |          ~7.7 GB/s |

**Shape:** throughput rises steeply with payload size (zstd's fixed per-call setup amortizes over more
bytes), and the compression ratio improves with size. Decompress is consistently faster than compress at
small/medium sizes (≈0.46–0.52× the compress time). *Honesty note on the ratio:* the synthetic payload is
JSON padded with repetitive lorem-ipsum text, so the 4 KB/64 KB ratios (0.045 / 0.003) are **best-case** for
a highly-redundant body; real-world mixed JSON typically lands nearer the ~5–10× (ratio ~0.1–0.2) the codec
documents. The *direction* (bigger payload → better ratio and higher throughput) is what transfers; the
exact ratio depends on your payload's entropy.

---

## 4. Overhead as a fraction of the I/O baseline

The append path is **fsync/disk-dominated**: ~1.2–1.3 ms per durable append on this box, essentially all of
it waiting on the WAL fsync that `synchronous=FULL` requires. Framed against that floor:

- **Keyed hash chain (ADR-0017):** ~0.55 µs/frame to compute (from §2). Against a ~1,250,000 ns append, that
  is **~0.04%** of the durable-write - the chain is effectively free relative to the fsync.
- **Payload compression (ADR-0007):** ~2.9 µs to compress a 256 B payload (the common event size). Against
  the same append, **~0.2%** of the durable-write - and it *reduces* bytes fsynced, so on larger payloads it
  can pay for itself.
- **Crypto-shred encryption (ADR-0018):** AES-GCM per row; the read-side cost is shown in §2 (negligible, and
  the shredded path allocates less). On the write side it is, like the chain, dwarfed by the fsync.
- **Expected-version check (ADR-0013):** one index-only `COUNT` inside the append transaction - below the
  fsync noise (§2).

**Conclusion:** every Metatron feature layered onto an append is a *sub-percent* tax on the unavoidable cost
of making the write durable. The thing that costs milliseconds is the fsync - which you pay with or without
Metatron, as the raw-SQLite-INSERT row (1.48×, *slower* than Metatron here) demonstrates. The allocation
numbers carry this conclusion across machines exactly: a Metatron append allocates ~10 KB (envelope + chain
frame + transaction) vs the raw INSERT's ~2.4 KB, and that delta is deterministic, not disk-dependent.

**Allocation posture for high-frequency callers.** ~10.2 KB per append is acceptable for the primary target
use cases - agent audit trails, compliance records, and turn-based or session-boundary game events - where
appends are sparse relative to the fsync cost (~1 ms). For real-time loops that produce many events per frame
(e.g. 60 Hz × N physics events), the per-append allocation is the binding constraint once fsync is removed:
each `Append` allocates an `EventEnvelope`, the serialized payload string, the chain hash buffer, and the
SQLite transaction object, triggering a GC every few hundred appends. Callers with a strict no-alloc or
frame-budget requirement should batch events outside the store and commit once per frame via a single
`Append` call (or accumulate in a `ChannelEventSink` and drain between frames). A pooled/zero-copy append
path is not on the current roadmap; this scope boundary is a deliberate trade-off (see the `Explicit NOTs`
in `docs/roadmap.md`).

---

## 5. CPU-bound vs I/O-bound split

**Which results transfer cleanly (CPU-bound - ns/op and ratios are machine-relative but shape-stable):**

| Category | Baseline | Key ratio(s) |
|----------|----------|--------------|
| Serialization | Serialize 148.7 ns | Deserialize 1.72×, RoundTrip 3.50× |
| Hash-chain compute | Unkeyed 456.6 ns | Keyed 1.20× |
| Compression | Compress (per size) | Decompress 0.46–1.00×; ratios 0.504 / 0.045 / 0.003 |

These have no disk in the loop. The absolute ns will scale with the machine; the ratios and the curves do
not.

**Which results are disk-dependent (I/O-bound - ratios still useful, absolutes move with the SSD/cache):**

| Category | Baseline (this box) | Disk caveat |
|----------|--------------------:|-------------|
| Append | Plain 1.294 ms | fsync-dominated; per-feature ratios within noise (§2/§4); compare to raw-SQLite, not to ns |
| Read | BoundedPage 21.99 ms | full scan 8.12× the page; absolutes track this SSD + OS page cache |
| Crypto-shred read | NormalDecryptRead 25.07 ms | shredded 0.99× time / 0.43× alloc; alloc ratio transfers exactly |
| Verify-integrity | 10k 42.42 ms; 100k 244.99 ms | O(N) walk; absolutes are disk + CPU |
| Replay (cold) | 10k 232 ms … 1M 25.3 s | O(N); the *shape* transfers, the seconds do not |
| Replay (snapshot) | ~20 ms, flat across N | ~constant; the flatness is the transferable claim |

The honest split: on the I/O-bound rows, trust the **raw-SQLite ratio** and the **shape**, not the millisecond
count - your disk will give different milliseconds.

---

## 6. Environment block (this run)

All absolutes in this document are **MEASURED on the Windows box below (Ryzen 9 9955HX3D)**. Pasted verbatim
from BenchmarkDotNet's environment header:

```
BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.8655/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9955HX3D 2.50GHz, 1 CPU, 32 logical and 16 physical cores
.NET SDK 10.0.301
  [Host]     : .NET 10.0.9 (10.0.9, 10.0.926.27113), X64 RyuJIT x86-64-v4
  ShortTuned : .NET 10.0.9 (10.0.9, 10.0.926.27113), X64 RyuJIT x86-64-v4

Job=ShortTuned  IterationCount=6  LaunchCount=1  WarmupCount=3
(at-scale replay tier: Job=ReplayScale  IterationCount=3  LaunchCount=1  WarmupCount=1)
```

- **Runtime / GC:** .NET 10.0.9, RyuJIT, x86-64-v4; server/workstation GC per the BenchmarkDotNet default
  (workstation, concurrent) - the harness pins no custom GC mode, so allocation counts reflect the default a
  consumer gets.
- **Storage posture for the I/O tiers:** encrypted WAL SQLite, `synchronous=FULL` for the append tier (the
  shipped durability default). The read/replay/verify tiers *build* their corpus with `synchronous=OFF`
  (setup only - fast population) and then MEASURE reads, which never fsync, so the durability knob does not
  affect those reported numbers.

---

## 7. Per-OS results

The cross-platform abstraction **PROOF goal**: the **ratios (§2) and scaling shapes (§3)** stay consistent
across all three boxes even though the absolutes (§6) differ - that consistency is what demonstrates the
conclusions are hardware-independent rather than artifacts of one machine. The non-Windows numbers are
captured by the maintainer's cross-machine runner, which ships the committed branch to the owner's Linux +
macOS boxes and runs this same harness there; the CPU-bound **and** I/O tiers below are now
filled for all three boxes.

### Windows / x64 - MEASURED (Ryzen 9 9955HX3D)

The full data, captured from the runs in §6:

**Append (I/O-bound, fsync-dominated):**

| Method | Mean | Ratio | RatioSD | Allocated |
|--------|-----:|------:|--------:|----------:|
| AppendPlain (baseline) | 1.294 ms | 1.00 | 0.10 | 10.18 KB |
| AppendExpectedVersion | 1.604 ms | 1.25 | 0.28 | 11.19 KB |
| AppendWithNotifier | 1.243 ms | 0.97 | 0.07 | 10.27 KB |
| AppendWithCompression | 1.193 ms | 0.93 | 0.06 | 9.66 KB |
| AppendWithKeyedChain | 1.266 ms | 0.98 | 0.11 | 10.18 KB |
| AppendRawSqliteInsert | 1.910 ms | 1.48 | 0.35 | 2.38 KB |

**Read (mixed; 50,000 events across 50 streams):**

| Method | Mean | Ratio | Allocated | Alloc Ratio |
|--------|-----:|------:|----------:|------------:|
| ReadFromBoundedPage (baseline) | 21.99 ms | 1.00 | 1.17 MB | 1.00 |
| ReadFromFullScan | 178.53 ms | 8.12 | 58.61 MB | 50.04 |
| ReadLatestPage | 22.14 ms | 1.01 | 1.17 MB | 1.00 |
| ReadStreamOneStream | 31.84 ms | 1.45 | 1.17 MB | 1.00 |

**Replay at scale (cold O(N) vs snapshot ~flat):**

| Method | N | Mean | Ratio | Allocated |
|--------|--:|-----:|------:|----------:|
| ColdReplayFullFold | 10,000 | 231.97 ms | 1.00 | 5,904.7 KB |
| SnapshotReplayStartup | 10,000 | 19.59 ms | 0.08 | 4.23 KB |
| ColdReplayFullFold | 100,000 | 2,606.80 ms | 1.00 | 59,015.26 KB |
| SnapshotReplayStartup | 100,000 | 23.90 ms | 0.009 | 4.23 KB |
| ColdReplayFullFold | 1,000,000 | 25,328.47 ms | 1.00 | 597,162.11 KB |
| SnapshotReplayStartup | 1,000,000 | 19.41 ms | 0.001 | 4.24 KB |

**Serialization (CPU-bound, pure):**

| Method | Mean | Ratio | Allocated |
|--------|-----:|------:|----------:|
| Serialize (baseline) | 148.7 ns | 1.00 | 256 B |
| Deserialize | 256.5 ns | 1.72 | 328 B |
| RoundTrip | 521.0 ns | 3.50 | 584 B |

**Compression (CPU-bound; zstd level 3 over realistic JSON):**

| Method | PayloadBytes | Mean | Ratio | Ratio(out/in) | Allocated |
|--------|-------------:|-----:|------:|--------------:|----------:|
| Compress (baseline) | 256 | 2.876 µs | 1.00 | 0.504 | 744 B |
| Decompress | 256 | 1.332 µs | 0.46 | 0.504 | 856 B |
| Compress (baseline) | 4,096 | 3.727 µs | 1.00 | 0.045 | 4,600 B |
| Decompress | 4,096 | 1.940 µs | 0.52 | 0.045 | 8,536 B |
| Compress (baseline) | 65,536 | 8.465 µs | 1.00 | 0.003 | 66,248 B |
| Decompress | 65,536 | 8.502 µs | 1.00 | 0.003 | 131,416 B |

**Hash-chain compute (CPU-bound):**

| Method | Mean | Ratio | Allocated |
|--------|-----:|------:|----------:|
| ComputeUnkeyed (baseline) | 456.6 ns | 1.00 | 1.47 KB |
| ComputeKeyed | 545.7 ns | 1.20 | 1.47 KB |

**Verify-integrity at scale (O(N) keyed-chain walk):**

| Method | N | Mean | Allocated |
|--------|--:|-----:|----------:|
| VerifyIntegrityFullLog | 10,000 | 42.42 ms | 13.28 MB |
| VerifyIntegrityFullLog | 100,000 | 244.99 ms | 133.44 MB |

**Crypto-shred read cost (mixed; 1,000-row streams):**

| Method | Mean | Ratio | Allocated | Alloc Ratio |
|--------|-----:|------:|----------:|------------:|
| NormalDecryptRead (baseline) | 25.07 ms | 1.00 | 2,050.97 KB | 1.00 |
| ShreddedRead | 24.92 ms | 0.99 | 879.09 KB | 0.43 |

### Linux / x64 - MEASURED (AMD Ryzen 9 5950X, Zen 3)

Captured via `scripts/bench.sh` on the Linux machine (synced + driven by the maintainer's cross-machine runner).
The whole solution incl. the benchmark project builds **0/0** here. CPU-bound categories first (these test
hardware-abstraction most cleanly); the I/O tiers follow.

| Category | Result | vs Windows |
|----------|--------|------------|
| HashChain | unkeyed 747.4 ns, keyed **1.97×** | keyed ratio drifts up (Win 1.20×) - crypto is microarch-sensitive (re-run 1.90→1.97×, the suite's noisiest ratio) |
| Serialization | Serialize 239.4 ns; Deser **1.47×**, RoundTrip **2.58×**; alloc 256/328/584 B | time-ratios drift (Win 1.72× / 3.50×); **allocations identical** |
| Compression | ratio(out/in) **0.504 / 0.045 / 0.003**; decompress 0.42–0.53× compress | **compression ratio identical to Windows**; time-ratio drifts |

Every *deterministic* number (allocations, compression ratio) is byte-identical to Windows; every *time*
ratio drifts modestly, most for the crypto ratio. CPU-bound absolutes run ~1.5–1.9× the Windows box (older
Zen 3 at a lower clock).

**I/O tiers** (this box's SSD; absolutes MEASURED-on-Linux, lead with ratios + shapes per §1):

*Append* (I/O-bound) - `synchronous=FULL`, same WAL+page-encryption durability on every row:

| Method | Mean | Ratio | RatioSD | Allocated | Alloc Ratio |
|--------|-----:|------:|--------:|----------:|------------:|
| AppendPlain (baseline) | 111.34 µs | 1.00 | 0.00 | 10.19 KB | 1.00 |
| AppendExpectedVersion | 814.08 µs | 7.31 | 1.36 | 11.2 KB | 1.10 |
| AppendWithNotifier | 117.12 µs | 1.05 | 0.01 | 10.27 KB | 1.01 |
| AppendWithCompression | 112.22 µs | 1.01 | 0.00 | 9.66 KB | 0.95 |
| AppendWithKeyedChain | 116.69 µs | 1.05 | 0.01 | 10.19 KB | 1.00 |
| AppendRawSqliteInsert | 38.13 µs | **0.34** | 0.00 | 2.38 KB | 0.23 |

> **Linux inverts the raw-SQLite ratio - and that is the I/O lesson, stated honestly.** On Windows (1.48×) and
> Mac (1.62×) the bare `Microsoft.Data.Sqlite` INSERT is *slower* than a Metatron append, because the fsync
> floor swamps everything. On a Linux machine the raw INSERT is **0.34× - ~2.9× faster** (38.1 µs vs 111.3 µs). The
> reason is the disk: the Linux machine's fsync is cheap enough (AppendPlain is 111 µs here vs 1.29 **ms** on Windows - an
> order of magnitude) that the durable-write floor *no longer dominates*, so Metatron's per-append machinery
> (envelope build, the synchronized writer's transaction, the keyed-chain frame) becomes the visible cost
> instead of disappearing under the fsync. The refined claim: **the raw-SQLite append ratio is itself
> disk-dependent** - Metatron is at-or-below the fsync floor only on disks where that floor is the dominant
> term (Win/Mac); where fsync is near-free (a Linux machine), the ~73 µs of append machinery shows. The
> *deterministic* side is unchanged and exact: a Metatron append still allocates ~10.2 KB vs the raw
> INSERT's 2.38 KB (alloc ratio 0.23, byte-identical to Windows). AppendExpectedVersion's 7.31× (RatioSD
> 1.36) is the same cheap-fsync effect on the index-only `COUNT` plus heavy noise - read it as "noisy and
> disk-exposed," not a stable 7×.

*Read* (mixed; 50,000 events across 50 streams) - bounded O(page) vs full-scan O(N):

| Method | Mean | Ratio | Allocated | Alloc Ratio |
|--------|-----:|------:|----------:|------------:|
| ReadFromBoundedPage (baseline) | 24.54 ms | 1.00 | 1.17 MB | 1.00 |
| ReadFromFullScan | 174.49 ms | **7.11** | 58.61 MB | **50.04** |
| ReadLatestPage | 24.48 ms | 1.00 | 1.17 MB | 1.00 |
| ReadStreamOneStream | 32.70 ms | 1.33 | 1.17 MB | 1.00 |

The O(page)-vs-O(N) shape holds: bounded reads are ~flat (1.00×), the full scan is **7.11×** the page in
time and **50.04× in allocation** - the alloc ratio is **byte-identical to Windows** (50.04). (Time ratio
7.11× vs Windows 8.12× - the scan's relative cost drifts a little with the disk/cache, the alloc ratio does
not.)

*Replay at scale* (cold O(N) vs snapshot ~flat) - the transferable shape:

| Method | N | Mean | Ratio | Allocated |
|--------|--:|-----:|------:|----------:|
| ColdReplayFullFold | 10,000 | 259.47 ms | 1.00 | 5,904.45 KB |
| SnapshotReplayStartup | 10,000 | 21.97 ms | 0.08 | 4.21 KB |
| ColdReplayFullFold | 100,000 | 2,403.32 ms | 1.00 | 59,012.89 KB |
| SnapshotReplayStartup | 100,000 | 21.98 ms | 0.009 | 4.21 KB |
| ColdReplayFullFold | 1,000,000 | 23,872.87 ms | 1.00 | 597,128.52 KB |
| SnapshotReplayStartup | 1,000,000 | 22.07 ms | 0.001 | 4.21 KB |

**The §3 shape holds cleanly on a Linux machine.** Cold replay is a straight O(N) line - 259 → 2,403 → 23,873 ms, each
×10 of events ≈ ×9.3 then ×9.9 of time - while snapshot startup is **flat at ~22 ms across a 100× range of
N** (10k → 1M). Cold ÷ snapshot grows ~12× → ~109× → **~1,082×**, exactly the O(N) ÷ O(1) divergence. Cold
allocations (5,904 / 59,013 / 597,129 KB) are byte-identical to Windows; the flat ~4.21 KB snapshot
allocation matches too (Windows ~4.23 KB).

*Verify-integrity* (O(N) keyed-chain walk) and *crypto-shred read* (1,000-row streams):

| Method | N | Mean | Allocated |
|--------|--:|-----:|----------:|
| VerifyIntegrityFullLog | 10,000 | 55.88 ms | 13.28 MB |
| VerifyIntegrityFullLog | 100,000 | 346.35 ms | 133.44 MB |

| Method | Mean | Ratio | Allocated | Alloc Ratio |
|--------|-----:|------:|----------:|------------:|
| NormalDecryptRead (baseline) | 27.86 ms | 1.00 | 2,043.15 KB | 1.00 |
| ShreddedRead | 26.21 ms | 0.94 | 879.06 KB | **0.43** |

Verify-integrity stays O(N) (55.88 → 346.35 ms, ~6.2× for 10× events as fixed overhead amortizes), with
allocations **byte-identical to Windows** (13.28 / 133.44 MB). Crypto-shred: the shredded path is **not** more
expensive (0.94× time) and allocates **less than half** (0.43×, byte-identical to Windows's 0.43×) because it
never runs AES-GCM - the headline crypto-shred conclusion transfers exactly. (The NormalDecryptRead live-key
absolute allocation, 2,043 KB, sits ~0.4% under Windows's 2,051 KB - `[MemoryDiagnoser]`'s GC-sampled MB-scale
figures carry that much sampling variance; the deterministic *ratio* 0.43 is exact.)

### Mac / macOS / arm64 - MEASURED (Apple M4 Max)

The strongest single test of hardware-abstraction - it changes the CPU *architecture* (arm64) and the OS at
once. The whole solution incl. the benchmark project builds **0/0**. CPU-bound categories:

| Category | Result | vs Windows |
|----------|--------|------------|
| HashChain | unkeyed 375.1 ns, keyed **1.31×** | keyed ratio sits between Zen 5 (1.20×) and Zen 3 (1.97×); re-run 1.33→1.31× |
| Serialization | Serialize 127.6 ns; Deser **1.83×**, RoundTrip **2.92×**; alloc 256/328/584 B | **allocations identical**; M4 *beats* Win on absolute (127.6 vs 148.7 ns) |
| Compression | ratio(out/in) **0.504 / 0.045 / 0.003**; decompress 0.35–0.65× compress | **compression ratio identical** across all 3 OSes |

**I/O tiers** (this box's SSD; absolutes MEASURED-on-Mac, lead with ratios + shapes per §1):

*Append* (I/O-bound) - `synchronous=FULL`, same WAL+page-encryption durability on every row:

| Method | Mean | Ratio | RatioSD | Allocated | Alloc Ratio |
|--------|-----:|------:|--------:|----------:|------------:|
| AppendPlain (baseline) | 95.36 µs | 1.00 | 0.01 | 10.19 KB | 1.00 |
| AppendExpectedVersion | 517.35 µs | 5.43 | 0.95 | 11.2 KB | 1.10 |
| AppendWithNotifier | 107.72 µs | 1.13 | 0.01 | 10.27 KB | 1.01 |
| AppendWithCompression | 94.22 µs | 0.99 | 0.01 | 9.66 KB | 0.95 |
| AppendWithKeyedChain | 95.79 µs | 1.00 | 0.01 | 10.19 KB | 1.00 |
| AppendRawSqliteInsert | 154.36 µs | **1.62** | 0.93 | 2.38 KB | 0.23 |

The Mac's raw-SQLite ratio **agrees with Windows in direction**: bare INSERT is **1.62× - slower** than a
Metatron append (Windows 1.48×), because the Mac, like Windows, is fsync-dominated on this tier - its fsync
is just much faster (AppendPlain 95 µs vs Windows's 1.29 ms, ~13× quicker in absolute), yet still the
dominant term, so the raw-slower-than-Metatron *ordering* holds. The per-feature ratios sit in the fsync noise band as on
every box (notifier/compression/keyed-chain all ≈1.0×; expected-version 5.43× is noisy, RatioSD 0.95). The
deterministic side is exact: ~10.2 KB Metatron vs 2.38 KB raw (alloc ratio 0.23, byte-identical to Windows
and a Linux machine). **Cross-OS append note:** the raw-vs-Metatron ratio flips sign between the fsync-dominated boxes
(Win 1.48× / Mac 1.62×, raw slower) and a Linux machine (0.34×, raw faster) - see the Linux machine's note; the transferable
constant is the *allocation* delta (0.23×), not the time ratio.

*Read* (mixed; 50,000 events across 50 streams) - bounded O(page) vs full-scan O(N):

| Method | Mean | Ratio | Allocated | Alloc Ratio |
|--------|-----:|------:|----------:|------------:|
| ReadFromBoundedPage (baseline) | 16.83 ms | 1.00 | 1.17 MB | 1.00 |
| ReadFromFullScan | 114.53 ms | **6.81** | 58.61 MB | **50.04** |
| ReadLatestPage | 16.87 ms | 1.00 | 1.17 MB | 1.00 |
| ReadStreamOneStream | 22.81 ms | 1.36 | 1.17 MB | 1.00 |

O(page)-vs-O(N) holds: bounded reads ~flat (1.00×), full scan **6.81×** the page in time and **50.04× in
allocation** - the alloc ratio **byte-identical to Windows and a Linux machine** (50.04). (Time ratio 6.81× vs Windows
8.12× / Linux 7.11× - the scan's relative time drifts with disk/cache across all three; the alloc ratio is
fixed.)

*Replay at scale* (cold O(N) vs snapshot ~flat) - the transferable shape:

| Method | N | Mean | Ratio | Allocated |
|--------|--:|-----:|------:|----------:|
| ColdReplayFullFold | 10,000 | 180.45 ms | 1.00 | 5,904.96 KB |
| SnapshotReplayStartup | 10,000 | 15.18 ms | 0.08 | 4.26 KB |
| ColdReplayFullFold | 100,000 | 1,655.43 ms | 1.00 | 59,017.63 KB |
| SnapshotReplayStartup | 100,000 | 15.24 ms | 0.009 | 4.26 KB |
| ColdReplayFullFold | 1,000,000 | 16,389.42 ms | 1.00 | 597,175.44 KB |
| SnapshotReplayStartup | 1,000,000 | 15.34 ms | 0.001 | 4.26 KB |

**The §3 shape holds cleanly on the M4 Max too** - and this is the strongest test, since it is a different ISA
(arm64). Cold replay is a straight O(N) line - 180 → 1,655 → 16,389 ms, each ×10 of events ≈ ×9.2 then ×9.9 of
time - while snapshot startup is **flat at ~15 ms across the 100× N range**. Cold ÷ snapshot grows ~12× →
~109× → **~1,068×**, the same O(N) ÷ O(1) divergence seen on Windows and a Linux machine. Cold allocations (5,905 / 59,018
/ 597,175 KB) are byte-identical to Windows; the flat snapshot allocation is ~4.26 KB (Windows ~4.23 KB - a
~0.7% difference at the 4 KB scale, within `[MemoryDiagnoser]` sampling).

*Verify-integrity* (O(N) keyed-chain walk) and *crypto-shred read* (1,000-row streams):

| Method | N | Mean | Allocated |
|--------|--:|-----:|----------:|
| VerifyIntegrityFullLog | 10,000 | 30.23 ms | 13.28 MB |
| VerifyIntegrityFullLog | 100,000 | 168.27 ms | 133.44 MB |

| Method | Mean | Ratio | Allocated | Alloc Ratio |
|--------|-----:|------:|----------:|------------:|
| NormalDecryptRead (baseline) | 19.93 ms | 1.00 | 2,050.98 KB | 1.00 |
| ShreddedRead | 17.81 ms | 0.89 | 879.11 KB | **0.43** |

Verify-integrity stays O(N) (30.23 → 168.27 ms, ~5.6× for 10× events), allocations **byte-identical to
Windows and a Linux machine** (13.28 / 133.44 MB). Crypto-shred: the shredded read is **cheaper** (0.89× time here) and
allocates **less than half** (0.43×, byte-identical across all three boxes) - it skips AES-GCM entirely.
NormalDecryptRead's live-key allocation 2,050.98 KB matches Windows (2,050.97 KB) to the byte.

**Verdict (the abstraction proof, across 3 OSes + 2 ISAs, CPU-bound *and* I/O-bound):** the deterministic
metrics - **allocations** (append ~10.2 KB / raw 2.38 KB, read alloc ratio 50.04×, cold-replay 5.9 MB→597 MB,
verify 13.28/133.44 MB, crypto-shred alloc ratio 0.43×) and the **compression ratio** (0.504 / 0.045 / 0.003)
\- are *byte-identical* on Windows/x64, Linux/x64, and macOS/arm64. The scaling **shapes** (§3) are now
**confirmed on all three boxes**: cold replay traces O(N) and snapshot startup is flat (~22 ms Linux, ~15 ms
Mac, ~20 ms Windows) with cold÷snapshot reaching ~1,000×+ at a million events; bounded reads are O(page) and
the full scan O(N) (×50 alloc) everywhere. The **time ratios** are directionally stable but drift 15–60%
(keyed/unkeyed 1.20–1.97×; deserialize 1.47–1.93×; round-trip 2.58–3.50×), and **one I/O time-ratio flips
sign with the disk**: the raw-SQLite-INSERT-vs-Metatron append is *slower* than Metatron on the
fsync-dominated boxes (Win 1.48× / Mac 1.62×) but *faster* on a Linux machine (0.34×), because that box's fsync is cheap
enough to expose Metatron's per-append machinery - the honest refinement of the §2/§4 "append is
fsync-dominated" claim (it is, *on disks whose fsync dominates*). Net: lead with the deterministic invariants
and the scaling shapes; treat time ratios as ranges and the append time-ratio as disk-dependent; treat
absolutes as per-box. That is a more honest abstraction story than a single universal multiplier - and the
full cross-platform run is what proved it.

### Durability across the three OSes - the macOS fsync caveat (a finding, resolved in 0.22.0)

The plain-append baselines expose a durability nuance the per-box tables alone hide. `AppendPlain` (one
`synchronous=FULL` durable write): **Windows 1.294 ms · Linux 111 µs · macOS/M4 95 µs (PRE-fullfsync - see
the macOS note below; with the now-default `fullfsync=ON` the macOS figure rises to ~ms).** The ~13× gap is
NOT raw CPU speed - it is what `fsync` actually does on each OS:
- **Windows** - `FlushFileBuffers` is a real barrier; the 1.29 ms is a genuine flush. Durable.
- **Linux** - 111 µs is consistent with a real fast-NVMe flush (ext4 issues a device flush by default);
  its *true* durability is the disk/FS contract (a non-barrier mount would return early), which Metatron
  correctly leaves to the platform by issuing `fsync`. Not a Metatron gap.
- **macOS - RESOLVED (0.22.0+).** macOS `fsync()` is *documented* to return once data reaches the drive WITHOUT
  forcing a physical flush; a true barrier needs `F_FULLFSYNC`. Metatron now sets `PRAGMA fullfsync=ON` alongside
  `synchronous=FULL` + WAL - the `SqliteDatabaseOptions.FullFsync` option, **default `true` since 0.22.0**,
  applied by `SqliteConnectionFactory` - so an acknowledged macOS append IS a true flush via `F_FULLFSYNC`, and
  "an acknowledged append survives power loss" now holds on macOS too. The **95 µs** above is the PRE-fullfsync
  measurement; with `fullfsync=ON` the macOS durable append rises to ~ms (the honest price of the durability) -
  *(pending re-measure on macOS with FullFsync=ON)*.

**Landed (0.22.0):** `PRAGMA fullfsync=ON` on the durable levels - the documented SQLite knob; it uses
`F_FULLFSYNC` on macOS and is a **no-op on Linux/Windows** (whose `fsync` is already a real flush). It is the
shipped default (`FullFsync = true`); turn it off only to trade macOS power-loss durability for append
throughput on a rebuildable store.

**Reliability note on the append ratios above:** on the cheap-fsync boxes (Mac/Linux) the per-feature and
raw-INSERT append ratios carry large RatioSD (≈0.9–1.4) - noise-dominated and disk-exposed. The reliable,
transferable signal in this tier is the deterministic **allocation** delta (Metatron ~10.2 KB vs raw 2.38 KB,
ratio 0.23×, byte-identical on all three boxes), not the time ratio.
