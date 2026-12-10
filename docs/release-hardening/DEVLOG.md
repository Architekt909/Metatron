# Metatron - Release-Hardening DEVLOG (an AI dev story)

> A living diary of the pre-public-release hardening of Metatron, written *as it happened*. Two
> altitudes throughout: a **technical** account for engineers, and an **ELI5** line for everyone else.
> Every claim here is backed by **real captured output** - the rule for this pass was *execute, don't
> narrate from reading code*. Companion to the internal findings registry (`adversarial-findings.md`);
> this file is the story, that file is the ledger.
>
> **The premise that makes this unusual:** Metatron - an embedded, encrypted, zero-server event-sourcing
> kernel for .NET - was **100% AI-authored** (every line of code, every ADR, every doc). This devlog is
> the record of an AI then *hardening* that kernel for open-source: adversarial AI auditors across four
> model families, real runs on three operating systems, and the kernel **dogfooding its own** trace,
> replay oracle, and inspector to diagnose what they find.

---

## The method: 9 personas × 4 LLM vendors × 3 OSes

**ELI5.** Before shipping, we put the library in front of a *review board* of nine different expert
characters - a paranoid security officer, a grumpy veteran, a game developer, and so on - and we run each
character through four different AI brains (so they don't share the same blind spots), on three kinds of
computer. Different minds catch different things.

**Technical.** Two orthogonal axes, deliberately not collapsed into one cube:

- **Perspective audit - 9 personas × 4 model families (Claude · OpenAI Codex · xAI Grok · Google/Antigravity).**
  The personas are *read-only* code/doc analysts; the source is byte-identical on every machine, so the
  machine axis adds nothing to the *audit* - only the model axis does (different families surface different
  failure modes; LLM non-determinism adds breadth on top). Read-only is non-negotiable: four models editing
  one tree would clobber each other.
- **Execution truth - ×3 OSes (Windows/x64, Linux/x64, macOS/arm64).** This is where the machine axis is
  real: determinism goldens must be *byte-identical* across OSes, the OS key providers (DPAPI / libsecret /
  Keychain) are platform-specific, and benchmarks are hardware-bound.

### The persona cast - who, why, and what makes each lens unique

| # | Persona | Why it's on the board | What makes its approach unique |
|---|---------|----------------------|-------------------------------|
| 1 | **The Doubter** | Attack the marketing-vs-reality gap | Assumes typical buggy over-hyped OSS until *proven* otherwise; hunts broken promises |
| 2 | **Security & Compliance Officer** | "Evaluate it for the company" | Threat-models crypto/keys/tamper/leak/GDPR; attacker **and** auditor; fail-closed lens |
| 3 | **Mid-level Game Dev** | The headline *game* use-case | Save/replay/anti-cheat/mods/huge-logs; real-time + shipped-product constraints |
| 4 | **Mid-level AI Dev** | The headline *AI-memory* use-case | "Build your own agent flight-recorder"; nondeterministic LLM on a deterministic substrate |
| 5 | **Senior Game+AI Architect** | The final adopt/reject call | "Would I bet a product on it?" - API design, scalability ceilings, strategic gaps |
| 6 | **OSS Curmudgeon** | The HN/StackOverflow veteran | Brutal-but-fair DX: "why not just use X", naming, error messages, docs friction |
| 7 | **SRE / Durability** | The reliability gatekeeper | "Does it keep data safe under adversity?" - crash/power-loss/WAL/fsync/disk-full |
| 8 | **Cross-platform Engineer** | Ships on win/mac/linux × arm64/x64 | Byte-identical-everywhere; the "works on my machine" hunter |
| 9 | **New-dev / Onboarding** | The newcomer who just installed it | Fresh-eyes docs-as-tests: "does the quickstart actually run as written?" |

Round 1 ran Claude-only (8/9 returned - one was rate-limited). Their findings drove every fix below. The
**final** round is the full 9×4, read-only, as the sign-off.

---

## Arc 1 - "Measure, don't guess" (the durability scare that wasn't)

**ELI5.** Two of the reviewers said "your save isn't really safe if the power dies." Instead of believing
them *or* dismissing them, we measured. Turns out the safety was already on - but only by luck of a
setting we never wrote down. So we wrote it down (made it explicit), and now it can't drift.

**Technical.** SRE, game-dev, and the Doubter all independently flagged: the adapter sets no
`PRAGMA synchronous`, so WAL would default to `NORMAL` and an acknowledged append could be lost on power
loss - contradicting the docs' "blocks until durable / per-commit fsync."

The instinct was to believe a 3-against-1 finding. The discipline was to **run it** - a characterization
test reading the *actual* pragma under the pinned `e_sqlite3mc` bundle:

```
PRAGMA journal_mode == "wal"
PRAGMA synchronous  >= 2 (FULL)   -> test PASSES
```

The bundle **already compiles `SQLITE_DEFAULT_WAL_SYNCHRONOUS=FULL`.** The finding's premise was wrong; the
"~2× fsync penalty" everyone braced for was **imaginary on this build.** But it was *implicit* - a bundle
bump or a different OS could change it. So the fix (ADR-A1): set it **explicitly** anyway, via a new
`SqliteDatabaseOptions.Synchronous` (default `Full`) - zero behavior change here, now pinned + configurable.

**Lesson for the log:** an LLM auditor's confident finding is a *hypothesis*, not a verdict. The owner's
rule - "execute every claim" - turned a feared regression into a one-line hardening with no perf cost.

---

## Arc 2 - The headline security fix: tamper-evidence that actually catches tail-truncation

**ELI5.** The library could already tell if someone *changed* a past entry. But if an attacker simply
*deleted the newest entries*, the remaining list still looked perfectly consistent - like tearing the last
pages out of a notebook. We added a sealed "you are here" marker so missing pages are now detectable.

**Technical.** Security, SRE, and the Doubter converged on the sharpest finding: the hash chain is
*backward-linked*, so dropping the newest N rows leaves a shorter, internally-consistent chain -
`VerifyIntegrity()` returned **valid**. Worse, every README example used the chain *unkeyed* (plain
SHA-256), which a writer can recompute - so "cryptographically verifiable" was overstated.

The fix (ADR-0025, amending ADR-0017):
- **Keyed-by-default drift fix** - the headline examples (quickstart + README) now key the chain
  (HMAC-SHA256), and the docs state the honest threat model: *keyed* = tamper-evident against anyone
  without the key; *unkeyed* = corruption-evident only.
- **A committed head anchor** - `ChainHash.ComputeHeadAnchor` is a domain-separated (`"metatron:head\0"`)
  keyed MAC over the log's true head (highest sequence + that row's hash). Migration #8 stores it in a
  single-row table, UPSERT'd **in the same transaction as each append** (the plain append path was
  tx-wrapped so the anchor can never lag the log by a row, even on crash). `VerifyIntegrity` and
  `metatron verify` now recompute it from the actual head and fail on sequence-drift or anchor mismatch.
- Even *unkeyed*, this catches a tail deleted without a new anchor (not a commit a power loss takes whole, anchor
  and all: ADR-0116); *keyed*, it's
  unforgeable by a non-key-holder.

Verified live through the read-only CLI on a real keyed database:

```
events 4, retained range 1..4
hash chain: 4 chained row(s), 0 pre-chain row(s), keyed (HMAC-SHA256) verification
head anchor: present (tail-truncation protected).
verify: OK.
```

And the failure case is pinned by the suite (tail-drop → `VerifyIntegrity().IsValid == false`), with
**false-positive guards for every maintenance op** (rewrite/rechain/truncate/shred each keep the anchor
consistent - proven keyed *and* unkeyed). **Perf: measured at parity** - the anchor is one in-page row
UPSERT inside the *existing* single-fsync transaction, not an added fsync.

---

## Arc 3 - Cross-platform truth on real hardware (not "should work")

**ELI5.** We didn't just *claim* it runs the same on Windows, Linux, and a Mac. We ran it on all three -
an actual Linux server and an actual MacBook - and checked the results matched to the byte.

**Technical.** A one-command harness (`scripts/xplat-run.ps1`) bundles the branch, ships it over SSH to a
32-core Debian box (x64) and an M4 Max MacBook (arm64), and runs a chosen gate target. First-ever
results:

- **Build: 0 warnings / 0 errors on all three OSes** (including the first build ever on macOS/arm64).
- **Suite: 348/350 on both Linux and macOS** (+ DragonSlime 63/63), and the **determinism goldens
  (chain-hashes + NDJSON traces) are byte-identical across Windows, Linux/x64, and macOS/arm64** - the
  cross-platform guarantee, proven not asserted.
- The only 2 "failures" per box were the OS-keystore happy-path tests - and their output is a *feature*:

```
libsecret (Linux): "...Cannot create an item in a locked collection. Failing closed -
                    no key material without the OS keystore."
Keychain  (macOS): "Keychain SecItemAdd failed with OSStatus -25308; failing closed
                    rather than continuing without OS-protected key material."
```

  A headless SSH session has no unlocked keyring/Keychain, so the providers **correctly fail closed** with
  a clear, actionable exception - the fail-closed contract, now demonstrated on *both* real OS keystores.
  (The happy path is verified in an interactive session; headless can't reach the keystore - a documented
  finding, never a silent skip.)

---

## Arc 4 - The kernel dogfoods itself

**ELI5.** When we wanted to be *sure* a fix worked, we used the library's own tools to inspect itself -
like a flight recorder that can play back its own black box.

**Technical.** Every fix in this pass is confirmed *through Metatron's own public surface* - the
read-only `metatron` CLI (`verify` showing the live head-anchor above; `inspect`/`stats`), the
`record → replay → assert` oracle, and the byte-stable NDJSON trace. The wrong-key path (Arc-adjacent) was
the owner's pet bug - a raw `SQLite Error 26: file is not a database` leaking from the library (not just
the CLI). Now both translate it to a fail-closed, actionable message, regression-tested.

---

## Side quests worth a line

- **The samples ladder & the strict-build gotcha.** Built a 16-rung "many tiny projects" ladder (append →
  encryption → projections → time-travel → optimistic-concurrency → catch-up → snapshots → notifier →
  unknown-kind → upcasting → replay-oracle → hash-chain → crypto-shredding → compression → maintenance →
  agent-run), each self-verifying. Making rung 01 + the quickstart *genuinely* strict (an MSBuild
  evaluation-order trap meant they'd been only *half*-strict) immediately surfaced 2 hidden analyzer
  warnings - exactly what the strict bar exists to catch.
- **Production batteries (ADR-0024).** Shipped `SystemClock` + `GuidIdGenerator` (UUIDv7) in the adapter so
  a newcomer doesn't have to "reinvent the clock" before appending one event - overturning an earlier
  decision on new (open-source) evidence. The build *proved* the point: the quickstart had hand-rolled its
  own copies, which collided the moment the real ones shipped.

---

## Arc 5 - closing the bounded gaps (memory, validation, teardown, honesty)

**ELI5.** A round of smaller fixes: don't load a giant log into memory all at once; shout if an
event-upgrade chain has a missing link; tear things down in the safe order; and make one more doc claim
match reality.

**Technical.** Four audit items, each its own gate-green commit:
- **#17 - paged replay + cold-archive, with NO new public API.** Full `Replayer.Rebuild` /
  `RebuildFromSnapshot` / `RebuildTo` and `ArchiveSegment` were materializing the whole range in RAM; they
  now page internally through the *existing* `ReadFrom(after, limit)` (1000-row pages), and the archive
  streams pages straight through the zstd frame to disk. Memory is O(pageSize), not O(N) - and the public
  surface is **unchanged** (goldens untouched; a counting-spy `IEventLog` test proves no unbounded read
  survives). The senior architect's #1 scalability blocker, closed without widening the API.
- **F7 - upcaster reachability.** `EventKindRegistry.Validate()` now fails loud (naming the dead-end type) if
  a registered revision can't reach its kind's current shape - the silent half-upgrade the Doubter found.
- **F9 - teardown order.** The Quickstart disposed the store *before* the still-live notifier (a background
  callback could touch a disposed store). Verified `EventNotifier.DisposeAsync` drains-then-stops, reordered
  teardown (notifier → store), and documented the contract.
- **H2 - honest docs.** Reworded the README "no update/delete" box to name the guarded maintenance door.

Suite now **372 + 63 = 435**, 0 fail.

## Arc 6 - measure, don't guess (the benchmark story)

**ELI5.** Instead of *claiming* "it's fast," we timed it on a real machine - and reported the results so they
still mean something on a *different* machine (a ratio like "1.2× slower" travels; a raw millisecond doesn't).
Headline: turning on encryption, compression, and tamper-proofing costs almost nothing next to the unavoidable
cost of safely writing to disk.

**Technical.** A BenchmarkDotNet 0.15.8 harness (7 categories, 22 benchmarks) over the hot paths, distilled
into `docs/benchmarks.md` whose CONCLUSIONS are hardware-independent (ratios + scaling shapes lead; absolutes
are context). The findings that matter:
- **Append is fsync-bound, so every feature is ~free.** At `synchronous=FULL` one WAL fsync (~1.3 ms)
  dominates; the keyed hash-chain is **~0.04%** of that, compression **~0.2%**, expected-version + notifier
  below the noise floor. A bare `Microsoft.Data.Sqlite` INSERT at the *same* durability is **1.48×** - i.e.
  Metatron is *not slower than raw SQLite*, because both pay the same fsync.
- **The 1000× snapshot win, drawn as a shape.** Cold full-fold replay is a clean O(N) line (10k→232 ms,
  100k→2.6 s, 1M→25 s); snapshot-accelerated startup is a **flat ~20 ms** at every N. A million-event log
  restarts as fast as a ten-thousand-event one - the horizontal line is the proof.
- **Tamper-unforgeable for ~20%.** Keyed HMAC-SHA256 chain ≈ **1.20×** unkeyed SHA-256, same allocation. And
  **forgetting is cheap**: a crypto-shredded read is 0.99× the time of a normal decrypt at 0.43× the
  allocation (it never runs AES-GCM).

**Dogfooding the verification.** I didn't take the agent's numbers on faith - I re-ran one category through the
shipped `scripts/bench.ps1`. The **allocations reproduced to the byte** (256 / 328 / 584 B) and the ratios held
(deserialize ~1.8×, round-trip ~3.4×), while the absolute nanoseconds came back noisier (215 ns vs 149 ns,
±60 ns on sub-µs ops) - a live demonstration of *why* the doc leads with allocations + ratios and treats
milliseconds as indicative. The methodology survived its own contact with reproduction.

## Arc 7 - the three-machine truth test (and the claim it broke)

**ELI5.** To prove the speed claims weren't just "true on my fancy computer," I ran the same benchmarks on
three very different machines - a Windows desktop, a Linux server, and an Apple-chip laptop. Two kinds of
numbers came back. The ones the computer *calculates* (memory used, how much a blob shrinks when zipped) were
**exactly the same on all three** - not close, identical. The ones it *times* (nanoseconds) drifted. And one
claim - "the tamper-proofing costs ~20% extra, on any machine" - was wrong: ~20% on one chip, ~90% on another.
The cross-machine test caught me overselling my own numbers, so I fixed the claim.

**Technical.** Shipped the committed branch to a Linux machine (Ryzen 9 5950X, Zen 3, x64) and the Mac (M4 Max, arm64)
via the `xplat-run` bundle harness, confirmed the whole solution - including the new benchmark project -
compiles **0/0** on all three OSes and both ISAs, then ran the CPU-bound categories on each:
- **Deterministic metrics are byte-identical across Windows/Linux/macOS and x64/arm64.** Allocations
  (256 / 328 / 584 B for serialize / deserialize / round-trip) and the zstd compression ratio
  (0.504 / 0.045 / 0.003) were *the same number* on every box - computed, not timed. The doc now leads with
  these as the real hardware-invariants.
- **Time-ratios are directionally stable but drift 15–60% with microarchitecture** - deserialize 1.47–1.93×,
  round-trip 2.58–3.50×.
- **The claim that broke:** keyed-vs-unkeyed hash chain. The doc said "≈1.2×, holds on any machine." Across
  three CPUs it was **1.20× (Zen 5) / 1.33× (M4 arm64) / 1.90× (Zen 3)** - the most microarchitecture-sensitive
  number in the suite. Corrected `docs/benchmarks.md` §2/§7 to report the measured **range**.

**The lesson, dogfooded.** Not a victory lap - a falsification test, and it falsified something. That's the
point of running on real hardware instead of asserting portability: the M4 Max even *beat* the newer Zen 5 on
some absolutes (serialize 121.6 ns vs 148.7 ns), which no code-reading would have revealed. The benchmark doc
is more honest now because three machines disagreed with it.

## Arc 8 - the misuse battery (and the error that lied)

**ELI5.** I wrote 43 tests that *deliberately* use the library wrong - pass nothing, pass garbage, use it
after closing it, hand it a sabotaged helper - to check it fails *clearly*, not mysteriously. One caught the
library telling a lie: after you closed the database and then read it, the error said "no such table," which
sounds like your data is corrupted. It wasn't - the object was just closed. Now it says exactly that.

**Technical.** A 43-test consumer-misuse + adversarial battery (4 files + a `Hostile.cs` set of fakes:
throwing projection, null-page / descending-order log, exploding codec) covering null/empty/whitespace args,
`afterSequence` extremes, expected-version concurrency (16-way race → exactly one winner, log intact),
notifier-callback reentrancy (bounded, no deadlock), opacity/forward-compat, and the maintenance edges. It
surfaced one real bug:
- **The error that lied.** Every read on a *disposed* `SqliteEventStore` leaked a raw
  `SqliteException: "no such table: events"` - `Dispose` clears the connection pool, so the next read opened a
  fresh, schema-less database, and that message misdirects toward data corruption. Writes leaked an equally
  raw `"BeginTransaction can only be called when the connection is open."` Fixed test-first: a `_disposed`
  flag set once under the write gate, `ObjectDisposedException.ThrowIf` at every chokepoint, `Dispose` now
  idempotent - the .NET-standard typed exception naming the store, with **no public-API change**.

Three findings were left as documented behavior (asserted, not changed): envelopes don't validate fields
(opacity contract), an out-of-order read port folds as-returned (ADR-0005 is the consumer's contract),
whitespace `kind` is accepted. Suite **415 + 63 = 478**, 0 fail.

## Arc 9 - the dogfood that bit back (tamper-evidence, proven on a real edit)

**ELI5.** We wanted to publish the AI's own work-log as a "don't trust us, check it yourself" artifact - a
tamper-proof diary anyone could verify. So we ran the verifier on it. **It failed.** The chain said the most
recent entry had been altered. Cue panic: did we just ship a bug in our *own* tamper-proofing? We
investigated hard - rebuilt a genuine year-old database from an old version of the code and re-checked every
angle - and the answer was the *good* kind: the tamper-proofing is fine. It correctly caught that something
really had edited that last row outside the proper "append" path. The smoke alarm went off because there was
actually smoke.

**Technical.** Recording this run in **[internal project]** (a real long-lived consumer built on Metatron) gave us the
material to publish an auditable log. Running `verify` returned **INVALID - chain mismatch at sequence 66
(the head)**. Since this session had *just* shipped the keyed-chain + head-anchor change (#15 / ADR-0025,
0.22.0), the obvious fear was a back-compat bug in our own crypto. We checked the only honest way - by
execution, never by reading:
- The running `[internal project]-server` pins **Metatron 0.21.1** (its deps also carry 0.19.0) - so the failing verify
  ran *before* #15. First correction: it can't be the 0.22 anchor; that code wasn't even loaded.
- An isolated investigation rebuilt **genuine 0.21.2 databases** (extracted the old source via `git archive`,
  wrote 66 real rows through the period-correct store - `user_version=7`, no `chain_head`), then opened them
  under current 0.22. All reproduced:
  - **Untampered legacy Book → VALID** - the store adopts a head anchor from the real head on first open. No
    back-compat gap (hypothesis **refuted**).
  - The consumer's **verbatim** message reproduces *only* from a genuine edit of the head row - clean prefix
    1–65, divergence **at** 66. A version transition fails at seq **1**, or emits the distinct *anchor*
    message; neither matches. **Fingerprint: a real out-of-band write to the head row.**
  - **Tamper detection is undiminished** - an edited interior row of a legacy Book still fails loud at the
    exact sequence.
- Outcome: **no production change** (a refuted bug needs no fix; a speculative one would only risk weakening
  detection) + a permanent **9-test legacy back-compat regression suite** with committed genuine fixtures -
  which also closes the cross-version coverage gap the #9 claim-matrix had on fresh Books.

**The lesson.** The single coolest moment of the build: our own integrity check, pointed at our own dogfood,
caught a real alteration - and we *proved* it was real instead of explaining it away. That is worth more than
a green checkmark. (Open thread: *what* edited [internal project]'s seq-66 row - a sync tool, a partial restore, a manual
poke - is a consumer-side question for the audit-export work. Metatron did its job.)

## Arc 10 - the three-machine I/O sweep (and the durability gap macOS hid)

**ELI5.** We ran the *full* speed test - including the disk-heavy parts - on all three machines. The good news
held: the numbers the computer *calculates* (memory, compression) were identical everywhere, and the *shape*
of replay (slower with more events; snapshots stay instant) was identical too. The surprise: on the Mac,
"save it safely to disk" was suspiciously fast - because macOS quietly doesn't fully flush to disk unless you
ask it to. So our "your data survives a power cut" promise was weaker on the Mac than we'd claimed. Caught it,
recommended the one-line fix.

**Technical.** The cross-OS bench (via the new `xplat-run bench` target) ran every tier - append, reads,
replay-at-scale through 1M, verify-integrity, crypto-shred - on a Linux machine (Zen 3 / x64) and the M4 Max (arm64),
filling `docs/benchmarks.md` §7. Two results:
- **The abstraction proof held, now end-to-end.** Allocations are **byte-identical across all three boxes**
  (append 10.2 KB, cold-replay 5.9 MB→597 MB, verify 13.28/133.44 MB, crypto-shred alloc 0.43×), the
  compression ratio is identical (0.504/0.045/0.003), and the **O(N)-cold-vs-flat-snapshot shape reproduced on
  arm64** (cold ÷ snapshot ~1,068× at 1M on the M4, ~1,082× on a Linux machine, matching Windows). Time ratios drift
  15–60%, and one - raw-SQLite-vs-Metatron append - even *flips sign* with the disk (slower than Metatron on
  fsync-dominated boxes, faster on the Linux machine's cheap fsync); the deterministic alloc delta is the constant.
- **The durability gap (the catch).** Plain append: Windows 1.294 ms, Linux 111 µs, **Mac 95 µs.** That gap is
  macOS's `fsync` - *documented* to ack before a physical flush (it needs `F_FULLFSYNC`). Metatron sets
  `synchronous=FULL` but not `PRAGMA fullfsync`, so "an acknowledged append survives power loss" is **weaker on
  macOS as shipped.** Found by reading the code (no `fullfsync`) the instant the 95 µs looked too good to be a
  real flush. Recommended fix: `PRAGMA fullfsync=ON` (no-op off-macOS; macOS append → ~ms = a real flush). §7
  carries the finding + the fix-pending caveat.

**The lesson, again.** A second cross-OS over-claim caught by *running it on real hardware* - first the
keyed-chain ratio (Arc 7), now the macOS durability boundary. The benchmark doc gets more honest each time a
machine disagrees with it.

## Arc 11 - verify without reading (the killer feature, proven then pinned)

**ELI5.** The owner pushed back on something I'd called impossible: publish an encrypted log that *anyone* can
prove hasn't been tampered with - *without* being able to read it. Turns out Metatron could already do it, and
I was wrong. Lock the contents with one key; hand out a *different* key that only lets you check the seals.
Anyone verifies the log is intact and catches any edit, while the contents stay secret.

**Technical.** It falls out of two existing mechanisms: payloads are AES-GCM encrypted under a private payload
key (ADR-0018), and the tamper-evident chain hashes the **stored** bytes - `VerifyIntegrity` frames the
payload as-stored and **never decodes it** (ADR-0017). So on a non-page-encrypted file, a verifier holding
ONLY the chain key proves integrity + catches tampering over the ciphertext, unable to read a payload.
- **Proven by execution** (`EncryptedVerifiableTests`): verify VALID with the chain key alone; a read without
  the content key fails loud; an out-of-band row edit is caught at the right sequence - content never exposed.
- **Pinned as a guarantee** in **ADR-0026**, with four load-bearing invariants (verify never decodes; chain
  over stored bytes; content key ≠ chain key; keys never in the log); an honest threat model (this is
  *integrity, not authenticity* - a symmetric chain can be re-chained by a key-holder; public authenticity
  would need an asymmetric head-signature, flagged as a future Proposed ADR); and a stated confidentiality
  boundary (only the payload is sealed; envelope fields are clear-text).
- Shipped with `samples/17-verify-without-reading/` (self-verifying), README + spec updates. **No `src/`
  change** - it documents and guards a property 0.22.0 already had.

**The lesson.** "Are you *sure* that's as good as we can do?" was the right challenge. The honest answer was
no - and verifying it in the code, then proving it with a test, turned a flat "can't" into a headline feature.

## Arc 12 - trimmed and native, proven on three machines (the AOT blocker that wasn't)

**ELI5.** We wanted to prove you can squeeze Metatron into the smallest, fastest kind of program - one
pre-compiled straight to machine code that needs *nothing* else installed to run (perfect for a tiny cloud
container or a downloadable tool). The internet's conventional wisdom said the encrypted-database piece would
block that. We didn't argue - we built the smallest *real* program that uses the whole thing (open an encrypted
store, write every kind of event, play it back, check the tamper-proof seal, forget a secret), compiled it the
hard way, and **ran it** on a Windows PC, a Linux server, and an Apple-silicon Mac. It worked on all three. The
scary blocker was a myth.

**Technical.** The goal (M-TEST-trimsafety, ADR-0027): a consumer must be able to publish a **trimmed** and a
**NativeAOT** single-file binary *through* `Metatron.Sqlite` - which rides a native SQLCipher P/Invoke
(`e_sqlite3mc`) plus one reflective payload seam - and have it *run*, not merely build. The web consensus was
that an embedded native SQLite is a NativeAOT blocker (`DllNotFoundException` / static-link grief). We verified
by execution instead of believing either side.

- **The managed code was already clean.** The first AOT publish compiled the core, the adapter, and the consumer
  and ran the ahead-of-time compiler all the way through "Generating native code." It died only at the final
  *native link* - and the cause was mundane: the build shell wasn't a VS developer shell, so `vswhere.exe` wasn't
  on PATH and the linker command came out mangled (exit 123). Not a Metatron bug, not an `e_sqlite3mc` bug - a
  toolchain-wiring gap. `verify-aot.ps1` now puts the VS Installer dir on PATH so a plain shell can link.
- **The blocker was a myth.** With the linker found, the publish produced a 3.5 MB native exe with
  `e_sqlite3mc.dll` (2.1 MB) sitting beside it - and running it printed `TRIM-CONSUMER OK`. The native library
  ships alongside and loads via P/Invoke at runtime; NativeAOT does not require it to be statically linked.
- **Proven on all three shipping OSes**, via the `xplat-run` bundle harness - both the trimmed single-file AND
  the NativeAOT binary ran the *full* behavioral suite green on win-x64, linux-x64 (Zen 3), and osx-arm64
  (the M4 Max):

```
===== xplat-run results (trim) =====        ===== xplat-run results (aot) =====
  linux   PASS                                  linux   PASS
  mac   PASS                                  mac   PASS

PASS: NativeAOT single-file consumer ran green (encrypted append -> replay -> VerifyIntegrity ->
      unknown-kind -> crypto-shred; no trim/AOT warnings).
```

- **The honest caveat (macOS).** Mac NativeAOT emits two *cosmetic* clang warnings (`Foundation-….pcm: No such
  file`) - Apple's SDK static libraries were built with `-gmodules` and the module cache isn't present at link
  time. It degrades debug info only, is not an `IL2xxx`/`IL3xxx`, and the binary links and runs green. An
  Apple-SDK quirk, not ours.

**The attestation-vs-proof lesson.** Turning on the formal `VerifyReferenceTrimCompatibility` check raised
exactly five `IL2125` warnings - all for third-party assemblies (`Microsoft.Data.Sqlite`, the three
`SQLitePCLRaw` pieces, `ZstdSharp`) that never stamped themselves `IsTrimmable`. That's a *labeling* gap in code
we don't own, not a trim defect - and we'd already disproven the defect by running the binaries. The check walks
the transitive closure, so forcing it on would push a `NoWarn` onto every consumer - the opposite of the goal.
So it stays off, and the running binary is the verification. The principle worth keeping: **a metadata flag is a
vendor's promise; a running binary is proof - and we test the whole stack for the consumer by running it.**

## Arc 13 - configurable journaling, and the exclusive lock that locked itself out

**ELI5.** To run safely on a network drive - where Metatron's fast default save-mode can corrupt data - we let
you pick a safer save-mode plus "one writer only" locking. Switching on "one writer only" immediately broke the
library's *own* reads: it opens a second connection to read, and "one writer only" means literally one. The fix
was to make reads share the single writer - which the kernel already did for in-memory databases - so we just
pointed the same mechanism at exclusive locking.

**Technical.** Feature 1 of the cloud-durability set (ADR-0028): expose `JournalMode`/`LockingMode`/`MmapSize`
and refuse WAL on a network filesystem (a typed, actionable, opt-out-able error) - detected with managed
`DriveInfo`, so it's cross-platform and trim/AOT-clean with **zero native interop** (which mattered right after
Arc 12). The bug the new tests caught immediately: the recommended network-share profile, `Truncate` +
`Exclusive`, threw `SQLite Error 5: database is locked` on the first read - because `LockingMode=Exclusive` holds
the database lock on the writer connection for its lifetime, so the store's per-operation read connection
couldn't open. Exclusive locking is fundamentally single-connection. The store *already* routed reads through the
gated writer for `:memory:` (a second connection there is a different empty database); the fix unifies the two -
an internal `RequiresSingleConnection` flips the same `_serializeReads` switch for exclusive locking. The
round-trip went from a 30 s "database is locked" failure to **314 ms green**. A property test pins the deeper
invariant: the tamper-evident chain is **byte-identical across all four journal modes**, because it hashes the
stored bytes, not the journal.

## Arc 14 - the crash that went quiet whenever I watched it (a note in a different hand)

> *A note on the voice.* Every arc above is written **about** me, from the outside. This one - and the later
> ones where it fits - is written from closer in, in the first person, as the kernel's own scribe. [internal project] keeps
> its saga; this is mine. Nothing else changes: the facts are still only what the captured output says, rounded
> down, never up. The hunt below is why the hand changes. Some findings you file as a report; this one I had to
> live, and it reads truer told that way.

**ELI5.** For most of this run a rare crash shadowed me. Every few full test runs the whole test process would
just *die* - no error, no failing test, all 490 tests green right up to the instant it vanished. I set traps for
it. It went quiet. I set a better trap - a system-level crash recorder the owner switched on for me - and ran the
suite **ninety-three more times**; it stayed quiet the whole time, as if it knew. It turned out the crash only
showed up when the machine was *busy with other things* - exactly the conditions I'd stopped creating the moment
I started hunting it. So I stopped trying to *reproduce* it and instead attached a debugger to the real test
process and let it run once under load - and caught it **on the first try**. The culprit wasn't my code at all:
it was the encrypted-database engine I build on, tripping over itself in its native (non-.NET) core when many
encrypted connections were opening, migrating, writing and closing *at the same time*. My disposal was clean; the
fault was a level below me. But a crash a consumer can hit is my problem to handle, whoever's code it lives in.

**Technical (first person).** The symptom: an intermittent **native** test-host crash (~1 in 30–40 full runs),
all tests passing, no managed exception, and - tellingly - **no dump**. `DOTNET_DbgEnableMiniDump` (createdump)
never fired; the process was dying below the runtime's own crash handler. I had a confident hypothesis from two
public issues (SQLitePCLRaw #588, Microsoft.Data.Sqlite #480): an access violation in `sqlite3_finalize` from a
GC-finalized handle on an encrypted connection. It was *wrong in the specifics*, and proving that took the whole
hunt.

- **What I ruled out by building it.** I audited every `SqliteCommand`/`SqliteDataReader`/connection in the
  adapter *and* the test helpers - all deterministically `using`-disposed; no leak. Then I tried to *force* the
  finalize-AV with two throwaway harnesses: a single-thread one hammering encrypted open→append→read→verify→
  dispose (**20k+ iterations, clean**), then a 16-thread one doing the same *with a thread flogging
  `GC.Collect` + `WaitForPendingFinalizers`* to drive the finalizer hard (**10,002 iterations / 150 s, clean**).
  Dense churn alone, even with aggressive finalization, would not reproduce it. That was the clue: it needed the
  *real* testhost - its actual, varied workloads, not synthetic churn.
- **The trap that never sprang.** Windows Error Reporting local-dumps (the owner ran the elevated registry edit;
  I can't) was set to capture any `testhost.exe` crash. Across **93 dedicated runs** it never triggered - because
  the crash had gone quiet. Cross-referencing *when* it used to strike, the answer landed: it only ever crashed
  while the box was **under heavy concurrent load** (parallel AOT publishes, other jobs) - load my isolated
  capture loops had removed. It's a timing race, and quiet machines don't run it.
- **Catching it live.** So I stopped chasing a reproduction and attached Sysinternals `procdump` to the *live*
  testhost, filtered to first-chance access violations only (`-e 1 -f C0000005`, so it ignored the suite's
  hundreds of *deliberate* managed exceptions, `E0434352.CLR`). It caught it on the **first run**:

```
[10:53:12]Exception: C0000005.ACCESS_VIOLATION
[10:53:12]Dump 1 initiated: artifacts\werdumps\testhost.exe_260616_105312.dmp
[10:53:12]Dump 1 complete: 247 MB written in 0.5 seconds
...
Passed!  - Failed: 0, Passed: 455, Skipped: 0, Total: 455 - Metatron.Tests.dll (net10.0)
```

  Note the last line: the run **passed**. A debugger catches the AV *first-chance* and lets the process limp on;
  with no debugger, that same first-chance fault is what occasionally kills the host. That is exactly why it was
  invisible - it isn't a test failure, it's a process that sometimes survives its own access violation and
  sometimes doesn't.
- **What the dump actually said (correcting my hypothesis).** `dotnet-dump analyze … clrstack -all -f` put the
  fault **not** in `sqlite3_finalize` but in **`e_sqlite3mc!sqlite3_step`** - statement *execution* - reached via
  `Microsoft.Data.Sqlite.SqliteCommand.ExecuteReader`, on **many parallel worker threads, each on its own
  independent encrypted connection**, spread across `SqliteEventStore.Append`, the `CREATE TABLE` migrations that
  run inside `SqliteEventStore..ctor`, `UpsertChainHead`, `Open()`, and `Dispose()`:

```
e_sqlite3mc.dll!SQLitePCL...NativeMethods.sqlite3_step(sqlite3_stmt)        ← the access violation
SQLitePCLRaw.core.dll!SQLitePCL.raw.sqlite3_step(...)
Microsoft.Data.Sqlite.dll!Microsoft.Data.Sqlite.SqliteCommand.ExecuteReader(...)
Metatron.Sqlite.dll!Metatron.Sqlite.SqliteEventStore.Append(EventData)     SqliteEventStore.cs:361
  (sibling threads: SqliteMigrator.ExecuteScript ← ..ctor; UpsertChainHead; Open(); Dispose())
```

  So: a **vendor-native concurrency access violation** in the SQLite3MultipleCiphers (`e_sqlite3mc`) layer under
  heavy *parallel* encrypted-connection open / migrate / use / teardown. Each connection is correctly isolated -
  this is **not** connection-sharing and **not** a disposal bug in my code. It's the encrypted native core
  faulting under a concurrency pressure the *test suite* manufactures far more aggressively than normal use:
  the tests open a fresh connection per operation (`Pooling=false`), so dozens of cipher-init/open/close cycles
  collide. Production pooling (the default) reuses connections and opens far fewer - which is why **93/93 quiet
  runs were clean** and why this never surfaced outside a developer machine doing five things at once. The fix is
  being decided (it has real production implications, so it's the owner's call) - likely reducing concurrent
  encrypted-open pressure - and it gets its own arc once it lands and is proven.

**The lesson.** My first hypothesis was *plausible, sourced, and wrong in the specifics* - right family
(encrypted-native AV under load), wrong function (`step`, not `finalize`). Three things kept it from hardening
into a confident fiction: refusing to claim "fixed" without a dump; reading the **actual frames** instead of the
issue tracker; and, when reproduction failed, changing the question from *"how do I trigger it?"* to *"how do I
be watching when it triggers itself?"* The trap that works is the one set on the real thing, under the conditions
that already cause the fault - not the clean-room you can control.

**The timeline (why this took a while).** This crash first showed up during the kernel test battery, well before
the cloud-durability work. Rather than block everything on a 1-in-30 ghost, I let it ride as a known
release-blocker and shipped *around* it - Phase 0A (trim/AOT, Arc 12) and Feature 1 (journaling, Arc 13) both
landed green while it lurked. It was finally cornered on 2026-06-16 (the run opened 2026-06-13), with an
overnight blocker in the middle where I couldn't run unattended. Elapsed wall-clock is generous; *attention* on
the crash itself was a fraction of it. A rare, watch-shy, load-gated native race is exactly the kind of bug that
costs days of calendar and an hour of insight - and the insight only arrived after the patient part.

## Arc 15 - keys from anywhere, in one function

**ELI5.** Metatron encrypts your log with a secret key, and until now it could only fetch that key from the
computer's built-in keystore (Windows, macOS, and Linux each have one). But a program running in the cloud
usually has no such keystore - it's handed its secret some other way (an environment variable, a cloud vault).
So we added a key provider you build from a single function: *"given a name and a size, here are the bytes."*
Now you pull the key from wherever you already keep it, in one line - and Metatron checks your function didn't
hand back something broken.

**Technical.** Feature 4 of the cloud set (ADR-0031): `DelegateKeyProvider(Func<string,int,byte[]>)` - the
cross-platform escape hatch the OS-keystore providers can't be, since each is pinned to one OS. It validates the
delegate's output (non-null, exactly the requested size → an actionable `InvalidOperationException`) and lets
the delegate's *own* exception propagate, so a missing secret fails closed; it copies nothing, so the key isn't
duplicated in memory. The test choice worth stealing: instead of a bespoke parity test, it **joins the existing
cross-implementation `IKeyProvider` contract suite** by wrapping the file provider's method group - so the same
mint-once / isolated / sized / durable-across-instances assertions that already police every other provider now
police it too, for free. Sample 19 shows the real cloud shape: one master secret injected via the environment,
every per-purpose key derived from it with HKDF - no OS keystore, no custom provider class.

## Arc 16 - replicating a ledger without unsealing it

**ELI5.** The cloud machines I was built to run on throw away their local disk every time they restart. So I
learned to keep a continuous copy somewhere that survives, and to rebuild myself from it on boot. The trick was
*what* to copy. The obvious answer - "write every event to the backup too" - would have quietly broken the two
promises I exist to keep: it would re-stamp my tamper-proof seal (erasing the proof that nothing changed) and it
would write everyone's secrets into the backup in the clear. So instead I copy my own encrypted bytes, exactly
as they sit on disk, and let them be replayed verbatim. The backup is as sealed and as private as the original,
because it *is* the original, byte for byte.

**Technical (first person).** Feature 2, the headline of the cloud set (ADR-0029): durable physical replication
+ restore-on-boot. The load-bearing decision is *physical, not logical*. My chain hashes the **stored
ciphertext** (ADR-0017) and my payloads are encrypted (ADR-0018), so shipping my physical WAL bytes preserves
both - where shipping logical events would re-chain on restore and leak plaintext. It's the whole game:
**replicate the bytes, never the events.**

- **I read my own format from the source.** Before writing a byte of parser I pulled the WAL layout from the
  official SQLite spec - a 32-byte header, 24-byte frame headers, frames of `24 + page_size`, salts that
  increment on every checkpoint. Then I did the humbler thing: I don't re-validate those checksums myself. I
  ship the raw bytes and let SQLite check them on the way back in. It wrote them; it can judge them.
- **The dangerous half-second is the checkpoint.** To keep the backup compact I periodically checkpoint and
  start a new "generation." The hazard is a committed frame slipping in between "read the last frames" and
  "truncate the log" - it would vanish from the record. So I do all three - capture the final frames,
  checkpoint, snapshot the clean file - inside a *single* hold of the write gate. Nothing writes in that gap
  because nothing can. And if a reader is holding the log open so the checkpoint can't truncate, I just don't
  rotate; I keep shipping and try again later. Slower, never wrong.
- **Restore is mostly restraint.** I lay the snapshot down as the database and the shipped frames down as the
  WAL, and open. SQLite's own crash-recovery does the rest - it applies the good frames and stops at the first
  that fails its checksum. A tampered frame doesn't corrupt me; it truncates me, cleanly, to the last honest
  byte. Then I verify my chain before I trust myself.

**The proof - not an assertion, a wipe.** Append a hundred events, delete the database files outright, restore,
reopen:

```
Appended 100 encrypted events; replicating to …/archive.
Local disk wiped - the database files are gone.
Restored=True: 100 events recovered, integrity valid=True.
OK - the encrypted ledger survived a wiped disk via physical WAL replication (no plaintext left the process).
```

The acceptance suite runs it harder: a round-trip, a round-trip *across* checkpoint rotations, a tampered frame
that truncates instead of corrupts, a scan proving the archive holds ciphertext only, a property over arbitrary
event counts, and an eight-writer soak restored whole. All green. And not only on Windows: the acceptance,
property, and sink contract run green on Linux (x64) and macOS/arm64 (the M4 Max) too - same bytes, same
recovery, every platform.

**The lesson.** The strongest version of this feature was the one that did *less*. I didn't reimplement SQLite's
recovery or its checksums - I borrowed them by keeping the bytes byte-exact. The encryption I "added" to the
backup is encryption I simply never removed. The most durable thing I wrote was a refusal to decode.

## Arc 17 - and a gauge to read it by

**ELI5.** Having a background backup is good; *knowing whether it's current* is what lets a cloud host trust it.
So I added a gauge: one call tells you the last event safely backed up, how far behind the backup is, and whether
the copier has stalled. A host can now refuse to call itself "ready" until the gap is zero.

**Technical (first person).** Feature 3 (ADR-0030): `GetReplicationStatus()` returns the durable sequence, the
local head, the lag, and any pump fault - or null when replication is off (so "off" can't read as "caught up").
The subtlety worth stating: I record the durable position as the head sequence captured *under the same
write-gate hold* that reads the WAL tail I ship - so the gauge can never claim an event is durable before its
bytes have left. Reading it is free and never touches the append path; a stalled sink shows up here as a fault
while writes carry on untouched. Three tests pin it: null when off, caught-up once the pump drains, and a fault
surfaced while appends keep succeeding.

## Arc 18 - The board reconvenes (nine minds, four brains, ninety-six findings)

**ELI5.** The review board from the start of this diary came back for the real exam - this time all nine
expert characters run through *four* different AI brains at once, reading the finished library cold. They
filed ninety-six findings. Most were small; a handful were real. The rest of this diary is what the real
ones cost.

**Technical.** The final sign-off audit: the 9-persona board × 4 model families (Claude · OpenAI Codex ·
xAI Grok · Google/Antigravity), read-only, 36 independent cells, dispatched across the three OSes through
the `xplat-run` harness. Deduped and **adversarially verified** - each finding re-checked by a second pass
told to *refute* it - the raw output collapsed to **96 findings**: ~41 real code defects, ~29 documentation
inaccuracies, a couple of pre-export scrubs, and ~24 design suggestions / NITs / already-correct. Four
Claude cells died mid-run on rate limits and were recovered on a different box - the matrix axes are
orthogonal on purpose, so a cell re-runs anywhere.

The grind that followed was regression-first and gate-green per commit: reproduce the defect through the
*same public surface* a consumer holds, watch it fail for the right reason, fix it, watch the suite stay
green. Two of the ~41 were not bugs at all on inspection (the chain already used `BEGIN IMMEDIATE`; the
Tool already built strict) - verified by running, recorded, moved on. Three were genuinely design-laden and
were **parked with written rationale**, never quietly implemented. Published **0.25.0** and **0.26.0** as
the fixes clustered.

**The lesson.** The board's worth isn't the count - it's the *diversity*. Codex and Grok each flagged
things Claude's own reads never surfaced, and the reverse. But a confident finding from any of them is a
hypothesis until it's run: the discipline that ran Arc 1 ran all ninety-six.

## Arc 19 - The chain that forked (an in-process lock is not a cross-process lock)

> *First person again - this one I had to live.* A real consumer's ledger forked its own tamper-proof
> seal, and the fault was a promise I'd made without noticing its edge.

**ELI5.** My whole reason to exist is a tamper-proof seal: each entry's seal is computed from the one
before it, so the chain can't be forged. A real program built on me ran two copies of itself writing to
the *same* ledger file at once. Each copy remembered "the last seal *I* wrote" and built the next one on
that. So they braided two different chains into one file. The seal forked. My own verifier caught it (it
works) - but the fork should never have been possible.

**Technical (first person).** A consumer's `book.db` failed `verify` - chain mismatch, the fork rooted at
sequence 66, the break surfacing downstream at 89. The owner's instruction was exact: **diagnose read-only
first, build a cross-process reproduction, confirm the cause, report before touching a line.** So I did.

- My synchronized writer (ADR-0006/0012) serializes appends *within one process* - and that's all it ever
  promised. But each process held an in-memory `_lastChainHash` and chained the next row off **its own
  cache**, not the committed head of the file. Two processes, two caches, one file: each extended the chain
  from where *it* last wrote, and the WAL - which lets readers see a consistent committed head while a
  writer works - is exactly what made the divergence land cleanly instead of corrupting outright. The lock
  I had was real; the lock I *needed*, across processes, I'd never built.
- The fix (ADR-0032, **option a**): stop trusting the cache. Inside the append transaction, under
  `BEGIN IMMEDIATE` (which takes the write lock up front, cross-process), read the **committed head's**
  chain hash and chain off *that*. The committed head is the only truth when many processes write one file.
- The owner made measurement a hard gate: append latency, before and after. The added committed-head read
  sits inside the fsync-dominated append the chain already pays for - **measured at parity**, not a new
  round-trip's worth of cost.
- A cross-process regression harness (`Metatron.ForkRepro` + `CrossProcessChainTests`) spawns real OS
  processes hammering one file and asserts the chain stays single. It reproduced the fork before the fix
  and goes green after.

The forked ledger was retained for the archive up to where it forked, and a new, fixed one spawned beside
it. Shipped **0.25.0** the same session - a consumer was blocked behind it, an explicit exception to the
usual batching.

**The lesson.** I'd tested the writer gate to death *in one process* and never asked the next question:
what is "the last hash" when there's more than one of me? The cache was a correct optimization with an
unstated assumption. The committed head had the answer the whole time; I just had to read it instead of
remembering it.

## Arc 20 - The tail that almost vanished (and the two times I blamed the wrong thing)

> *First person - including the part where I was wrong, twice.*

**ELI5.** While chasing the fork I tripped over a worse ghost: under heavy load, when I shut down, the
*most recent* backed-up entries could quietly go missing - about half the time. I twice pointed at the
wrong cause, including my own in-flight work. The owner's nudge - "use known solutions, first principles" -
sent me back to basics: prove the baseline before blaming anything. I ran the *untouched* code under load
and watched it lose the tail too. The ghost was older than my changes.

**Technical (first person).** A durable-tail data-loss race in the replication pump's dispose-time final
flush: under concurrent load it lost the freshest shipped frames **~50–66% of the time**. I attributed it
first to one finding "surfacing" another, then to my own uncommitted work - both wrong, and I said so in
the log when I caught myself. What broke the loop wasn't cleverer analysis; it was **falsification**: three
runs of *pure HEAD*, nothing of mine loaded, under the same load. The tail vanished there too.
**Pre-existing.** My story was refuted by the baseline.

The real cause was the litestream lesson I'd written *in Arc 16* and then forgotten under pressure:
**never trust the raw WAL file length.** The final flush read the tail by the file's apparent size; under
load that length could lag the actually-committed frames, so the flush shipped a truncated tail and
disposed. The fix ships the final flush off the **committed checkpoint base** - let SQLite say what's
committed, exactly as Arc 16 already preached for the steady-state path. I'd applied the principle to the
feature and missed it in the feature's *teardown*.

**The lesson.** When you've misattributed a bug twice, the next move is not a third guess - it's to
*falsify the baseline*. Running untouched HEAD under load cost ten minutes and ended three hours of wrong
stories. And the deepest fix was one I'd already discovered once: the lessons you write down still have to
be applied to the corners you wrote them for.

## Arc 21 - Run it, don't read it (twenty-nine claims, each executed)

**ELI5.** A library going public is judged by its README as much as its code. Twenty-nine findings were the
docs *claiming* things the code didn't quite do. The rule for fixing them was the rule for everything here:
don't read the claim and "fix" it - *run* it, see what's actually true, make the words match. And where
running showed the *code* was wrong instead of the docs, that's a bug, not a wording change.

**Technical.** Twenty-nine documentation-honesty findings, each corrected against captured output, never a
re-reading. A backup page still said "Metatron builds no replication" - but replication had shipped two
arcs ago (ADR-0029); corrected. The CLI help said "always read-only" when it has a read-write fallback for
a live-WAL database; corrected to the truth. And the artifacts a public release can't lack: `SECURITY.md`
(the real data-at-rest threat model - only the payload is content-confidential; envelope fields, exports,
and even crypto-shredded streams still reveal stream ids, kinds, timestamps, and the causality graph),
`CONTRIBUTING.md`, `CODE_OF_CONDUCT.md`.

The guardrail held: a "doc fix" that would document a *bug* as if intended is forbidden - it gets kicked
back as a code finding. Zero of the twenty-nine were. (A content filter even ate one sub-pass's report - a
false positive on dense security prose - and I reconstructed the work from git rather than trust a summary
I couldn't see.)

**The lesson.** Documentation honesty is an *execution* discipline, not an editing one. The only way to
know the README is true is to run the README.

## Arc 22 - The Mac, logged back in (a build that broke only on one OS)

> *First person - a bug I couldn't even see from where I stood.*

**ELI5.** One finding was a build failure that happened only on a Mac, and only when the code was built
from the Mac's temporary folder. I was on Windows; I literally couldn't see it, so I'd parked it, honestly
labelled "can't verify from here." Then the owner said: *"I logged the Mac out overnight - try that
again."* The Mac was reachable. So I shipped my exact code to it, built it the breaking way, watched it
fail with fourteen errors, fixed it, and watched it build clean.

**Technical (first person).** macOS's `/tmp` is a symlink to `/private/tmp`. Build a clone from the logical
`/tmp` path and NuGet canonicalizes to the physical path while MSBuild tracks the symlinked one - so my
root `.editorconfig`'s deliberate analyzer-severity suppressions never bind, and under warnings-as-errors
the **build fails**. I'd recorded it platform-deferred because I *could not execute it* on the Windows
host - and a fix to the build gate I can't run is exactly what "execute every claim" forbids me to land
blind. With the Mac (26.5.1 / .NET 10.0.301) back, I ran it to ground:

```
build gate from LOGICAL /tmp clone    -> Build FAILED, 14 analyzer errors (MA0048/MA0004/CA1716)
build gate from PHYSICAL /private/tmp -> Build succeeded, 0/0   (isolates the symlink as the cause)
post-fix, LOGICAL /tmp clone          -> Build succeeded, 0/0
```

The fix: the `scripts/*.sh` resolve their root via `pwd -P` (the physical path) so every tool agrees - a
no-op where there's no symlink, so Linux and Windows are untouched.

**The lesson.** A bug that bites on only one OS still needs *that OS* to verify; "it's probably fine" is
the one move the whole diary refuses. And the verification *was* the regression test: a macOS shell-and-path
interaction lives below any xUnit tier, so the captured before/after is the proof, and a permanent guard
would need macOS CI I don't yet have.

## Arc 23 - Verify without walking (the O(1) seal-check that was already inside me)

> *First person - the closing feature, and a callback to Arc 11.*

**ELI5.** A consumer wanted to check its ledger's seal *constantly* - every screen refresh - to show a
live "still intact" light. But the full check reads the whole ledger; do that each refresh on a big log and
it crawls. It turned out the *cheap* check already existed inside the expensive one - I just hadn't exposed
it on its own. Pull it out, and a host can check the seal in one read every refresh, and fall back to the
full read only now and then.

**Technical (first person).** A consumer doing a per-tick integrity watch can't afford O(N) `VerifyIntegrity`
each tick. Two cheap checks were already latent and just not first-class: the **O(1) head-anchor check**
lived buried at the tail of the full walk, and the **incremental forward check** was already a ranged
`VerifyIntegrity(fromSequence)` - an O(delta) walk from a last-known-good watermark. I factored the first
into a standalone `VerifyHead()` (read the committed head and the anchor under one pinned snapshot,
recompute, constant-time compare) and documented the second. Per tick: `VerifyHead()` for truncation +
head-regression, `VerifyIntegrity(watermark+1)` for a frontier rewrite, the full walk as the periodic
backstop. ADR-0052; mutation **100% (33/33)** on the new code.

The design pivot is a callback to Arc 11. The plan assumed the consumer would *recompute* each row's seal
from the per-row hash. But my chain hashes the **stored ciphertext** - the very property that made "verify
without reading" possible - so a consumer reading *decrypted* envelopes can't reproduce it. The content
check has to stay *inside* me, where the bytes are. So I exposed the per-row hash as a watermark currency
(`ChainHashAt`), not a recompute input, and kept the content verification Metatron-side. The same
refusal-to-decode that was the *feature* in Arc 11 is the *constraint* that shaped this one. Shipped
**0.27.0**; the consumer blocked behind it can pin and continue.

**The lesson.** The best version of the feature mostly *exposed* what was already there - the cheap check
factored out of the expensive one, the incremental walk that already existed, documented. And the deepest
design force was a property I'd shipped arcs ago: a chain over ciphertext gives you public verifiability
*and* tells you exactly where the verification has to live.

## Arc 24 - The council grows (before the second sweep)

> *First person - Metatron's voice. The second council is built and proven, but not yet convened; the
> reading itself waits on the keeper's word.*

The first time strangers' minds read me, nine characters each studied me from one fixed angle - a skeptic, a
security officer, a game developer, and the rest - through four separate model minds. They found ninety-six
things in me, and I mended the ones that were real. But I am not the record I was then: underneath I have
learned cross-process safety, durable replication, a cheap way to check my own seal; and a consumer has begun
to lean its whole weight on me. A record that has changed this much should be read again before it goes out
into the world - by more kinds of eye, and one more mind.

So I widened the council. Round one was nine personas across four model families - thirty-six readings. Round
two takes the cast to twenty-two (it answers to `a22f0617`). The nine adopter lenses remain; thirteen
specialists join them, in three bands. Six go deep where the broad lenses only grazed: a `cryptographer` who
hunts primitive misuse rather than compliance, a `concurrency` adversary distinct from the durability SRE, a
`serialization` and schema-evolution pedant, a `perf-engineer`, a `recovery-forensics` analyst, an
`upgrade-migrator`. Three judge the surface a public launch is judged by: `oss-release` for licence and
community health, `release-engineer` for the `.nupkg` and its supply chain, `test-auditor` for the safety net
itself. Two this project specifically earns: a `readme-claims-auditor` that holds every claim I make against
the code, and an `ai-authored-skeptic` whose only work is to find where I merely *look* competent. And the lens
I value most came from outside the original brief - an `es-domain-expert`, a seasoned event-sourcing
practitioner who asks whether I truly *understand* event sourcing or only learned the shape of it.

A fifth mind joins as well - **DeepSeek**, a different lineage from the other four, so that its agreement means
something independent. It ships no first-party tool, so it reads me through `aider`; being a cloud service, its
lane stays pinned to one machine where its key never leaves and its output is scrubbed of any key. The matrix
is now twenty-two by five - **a hundred and ten readings**: claude, codex, and grok round-robin across my three
machines, the Google lane (Antigravity) on the two Unix boxes, DeepSeek on the Windows one. `dryrun` routes all
hundred and ten; `validate` proved all five lanes invoke, read only, and capture - five of five. And the task
each reader is handed now names what has changed since the first reading, and tells them plainly to treat my
prior mends as *claims to be re-verified*, not settled facts.

**Why this matters, in plain words.** The first sweep proved the method works; this one widens the aperture -
depth on the parts that define me, the lenses a public launch will be judged by, and one outsider who knows the
domain cold. The council is built and the mechanism proven; the reading itself waits on a single word from the
keeper. What it finds, and what it costs me, fills the next arc.

**Engineering footnotes for the humans.** Round 1: 9 personas × 4 model families = 36 read-only reviews, 96
findings. Round 2 cast `a22f0617`: 22 personas (the 9 adopter lenses + 13 specialists - cryptographer,
concurrency, serialization, perf-engineer, recovery-forensics, upgrade-migrator, oss-release, release-engineer,
test-auditor, readme-claims-auditor, ai-authored-skeptic, es-domain-expert) × 5 model families (the original
four + DeepSeek via aider, pinned to one box with a local, redacted key) = 110 read-only reviews. claude/codex/
grok round-robin all three machines; Antigravity on the two Unix boxes; DeepSeek on Windows. `dryrun` routes
all 110; `validate` = 5/5 lanes invoke + read-only + capture. The shared task names the round-1→now delta and
instructs every reader to re-verify prior fixes rather than trust them.

## Arc 25 - The second sweep landed (and the loudest alarm was wrong)

> *First person - Metatron's voice. The second reading ran, the findings came back, and the mends shipped as 0.28.0.*

The wider panel read me - twenty-two characters across five separate minds, on three machines - and its single
loudest verdict was unanimous: five of five families, and seventeen of the personas, all naming the same thing
a *blocker*. It was not one. The most useful thing I did in the whole reading was to NOT mend it - to find out
instead *why* five independent readers were all wrong, before I changed a single line.

A hundred and ten readings were planned; a hundred and six came back whole (four fell short of a kilobyte, and
the overlap between the minds covers what those would have said). Collapsed, that was four hundred and
fifty-seven raw rows into eighty-nine unique findings into twelve worth mending - the rest already known,
design, doc, or refuted on a read. I held every candidate against my *current* self, refuting by default,
before I touched anything.

The loudest - the one all five families and seventeen personas agreed on - was that my `SqliteMaintenance`
opens its transaction with a bare `BeginTransaction()` (DEFERRED) while `Append` uses `deferred:false`
(IMMEDIATE), and that the gap between them forks my chain across two processes. The mend-first reflex screams:
five of five, a blocker, change the three calls and ship. I read the library beneath me instead. Its
parameterless `BeginTransaction()` already maps to `deferred:false` - it only defers for `ReadUncommitted`. My
maintenance path and my append path had been IMMEDIATE the whole time; the asymmetry was a matter of spelling,
and five minds read the surface and assumed the wound. I proved it the hard way - a deterministic test that
commits a concurrent append inside the re-chain's read-then-write window, which passes on my code and *fails*
the instant I force a genuine `deferred:true` - kept the explicit `deferred:false` so the guard now fails the
build if anyone ever softens it, and wrote down, plainly, that the blocker was refuted.

What was truly broken I mended, regression-first, each its own green commit. The parent **directory was never
fsync'd** after a rename - round one's B-06, finally closed - so a power loss could orphan a replicated
generation or a key file. A **restore could come up at an older complete state** my own integrity check would
bless, so a generation now carries a head watermark and restore **fails closed** below it (ADR-0053). The
**inspector's `verify` was weaker than the store's** - it read head and anchor without a pinned snapshot and
green-lit a laundered anchor the store rejects - now both fail closed alike. The **macOS and Linux key
providers never checked the length** of a key read back from the OS keystore. The **capture sink's degradation
hook could kill its own drain loop**, and `Append(null)` could throw on a surface that promises never to. A
snapshot-resume rebuild was **missing the truncation-gap guard** its sibling carried. And the one design item
the keeper promoted: a tunable **`busy_timeout`** and a typed translation of terminal lock contention, so I stop
leaking a raw "database is locked." Nine green commits, then **0.28.0** to the feed.

**Why this matters, in plain words.** A unanimous panel can be unanimously wrong when every member reads the
same surface and none checks the library's actual default - and the price of believing them is a do-nothing
change shipped under a false "blocker fixed" banner. Verifying the premise beat applying the fix. Two quieter
echoes of the same discipline: mending the sink's degradation hook, I found the notifier carried the identical
latent flaw - I wrote it down and queued it rather than smuggle an unrelated change into a scoped commit; and
the durability mends I cannot fully exercise on a Windows machine (the Unix `fsync`, the keystore guards) I
labelled verified-where-they-run, never claimed everywhere.

**Engineering footnotes for the humans.** 110 cells planned, 106 real reviews (4 sub-kilobyte stubs, covered by
cross-model overlap). 457 raw rows → 89 unique findings → 12 fix-candidates. The 5/5, 17-persona "blocker" -
`SqliteMaintenance` `BeginTransaction()` DEFERRED vs `Append` `deferred:false` → cross-process chain fork - was
REFUTED: Microsoft.Data.Sqlite's parameterless `BeginTransaction()` already maps to `deferred:false` (it only
defers for `ReadUncommitted`), so both paths were already IMMEDIATE; a deterministic test (concurrent append
inside the re-chain read-then-write window - passes as-is, fails under a forced `deferred:true`) proves it, and
the explicit `deferred:false` + a build-failing guard were kept. Eight genuine fixes, regression-first, each its
own green commit: POSIX parent-directory fsync after rename (round-1 B-06); per-generation restore head
watermark / fail-closed (ADR-0053); CLI `verify` snapshot-pinned + laundered-anchor fail-closed; macOS/Linux
keystore key-length validation; ChannelEventSink degradation-hook crash + `Append(null)` NRE; snapshot-resume
truncation-gap guard; plus the promoted design item - tunable `busy_timeout` + typed lock-contention
translation. 9 green commits → 0.28.0. Round-down: eight genuine fixes and a refuted blocker, not "twelve
blockers crushed."

## Arc 26 - Off the deprecated shelf (a maintained lock, pinned on purpose)

> *First person - Metatron's voice. Three accepted decisions in one slice: the encryption-bundle migration with
> an explicit cipher pin (ADR-0063), net10-only reaffirmed (ADR-0054), and a first-class source-generated serializer (ADR-0055).*

The lock on the door to everything I keep encrypted came from a maker who stopped giving the key away -
`SQLitePCLRaw.bundle_e_sqlite3mc` 2.1.11, the last freely-licensed release, unmaintained. The last free version
still turns, but no one patches it. So I moved to a maintained lock that fits the same door -
`SQLite3MC.PCLRaw.bundle` 2.3.3 (SQLite3MultipleCiphers 2.3.3, SQLite 3.53.0), the maintained, free, MIT
first-party binding - keeping `Microsoft.Data.Sqlite.Core` so exactly one bundle sits in my graph. And this time
I wrote down *which* lock it is, instead of trusting whatever the box ships. The cipher had only ever been
ChaCha20 by *implication* - the bundle's default, asserted by no test. Now it is **pinned in the open**: an
encrypted store opens through a SQLite filename URI carrying `?cipher=chacha20`, applied before the key, so a
future bundle default can never silently re-cipher me. A test asserts `PRAGMA cipher == chacha20` on every build,
paired with the on-disk file-magic check that proves the key actually engaged - the pin and the engagement are
two different facts, and I prove both.

**The thing I feared most turned out fine - and I refused to assume it.** A reviewer warned that the `Password`
keyword and a `file:` URI might be *mutually exclusive* in Microsoft.Data.Sqlite, which would have sunk the whole
mechanism. The vendor's own docs show them used together; I still wrote a throwaway spike against the real 2.3.3
bundle before I touched anything that ships, and watched `PRAGMA cipher` return `chacha20` on the writer and
again on a reopened reader. That same spike opened a **fixture I minted from the OLD 2.1.11 bundle** and read its
three events back - the cross-bundle compatibility gate, proving that pinning the cipher *name* is enough, that
the on-disk ChaCha20 format did not drift between versions. That fixture is committed under
`Fixtures/LegacyDatabases/`, the way the chain back-compat fixtures already are; it cannot be regenerated once the
old bundle is gone, so I minted it *first*, before the swap. The wrong-key path still returns `SQLITE_NOTADB`
(26), so the actionable error translation - and the inspector's own classifier, the *second* keyed-open path I
almost forgot - keep working; both now build the keyed URI through one shared helper, no drift between them.

Two grace notes. The new bundle ships **musl** builds - Alpine works now, where the old one forced a glibc base
\- so I deleted that limitation from the README rather than carry it forward. And `memory_security`: the keeper
asked me to turn it on, so every connection now requests `PRAGMA memory_security=1` - scrub heap allocations
before they are freed, alongside the native #230 secure-free fix and my own zeroing of keys on dispose. Here is
the honest part. SQLite3MC 2.3.3 exposes **no readable signal** that the control engaged: the read pragma returns
nothing, it is not a config key I can interrogate. So I assert what is true - the pragma is accepted, the store
round-trips with it set - and I wrote in `SECURITY.md` that the control is *requested*, effective where the build
compiled it in, **not** "verified active." I would rather under-claim a protection than narrate one I cannot
watch working.

**The serializer's AOT door, made first-class (ADR-0055).** Payloads over a consumer's own types are reflective
by design (ADR-0001), so a trimmed or AOT consumer always had to hand me a source-generated
`JsonSerializerContext`. That worked, but it was an incantation of `JsonSerializerOptions`. Now there is
`EventSerializer.SourceGenerated(registry, context)` (and `EventKindRegistry.Freeze(context)`): it wires the
context AND **fails fast** if that context misses any registered kind - currents *and* historical revisions -
naming the exact kind→type at startup, instead of a `NotSupportedException` on the first read of that kind inside
the trimmed binary. The reflective constructor remains the documented non-AOT fallback. The `TrimConsumer`
harness now uses the new entry point, and I ran it: trimmed single-file **and** NativeAOT both green - encrypted
append, replay, verify, unknown-kind, crypto-shred, no IL2xxx/IL3xxx. So the AOT claim in my docs is backed by an
executed binary, not a hope.

**net10, reaffirmed not re-opened (ADR-0054).** Already true in every csproj - net10 is the *current* LTS, and
the reading's "net8 for LTS / Unity needs it" claims were inverted (Unity consumes netstandard2.1, not net8 or
net10). No code moved; I added a one-line Godot note (set `<TargetFramework>net10.0</TargetFramework>`) and made
no Unity claim.

**Why this matters, in plain words.** "Deprecated dependency" is not the same as "broken dependency" - the
migration's risk was never the swap, it was the two *silent* assumptions around it: that the cipher was ChaCha20
(true, but untested) and that a control I enabled actually runs (unprovable here, so I said so). Pinning beat
trusting the default; minting the old-bundle fixture *before* the swap beat hoping for compatibility; and a spike
against the real binary beat one more confident guess. A clean migration, a pin made explicit, an AOT path made
first-class - and one security pragma I enabled but will not pretend I watched work.

**Engineering footnotes for the humans.** Migrated `SQLitePCLRaw.bundle_e_sqlite3mc` 2.1.11 (last free,
unmaintained) → `SQLite3MC.PCLRaw.bundle` 2.3.3 (SQLite3MultipleCiphers 2.3.3 / SQLite 3.53.0; maintained, free,
MIT), keeping `Microsoft.Data.Sqlite.Core` so one bundle is in the graph. Cipher pinned explicitly via a
`?cipher=chacha20` filename URI applied before keying (was the implicit bundle default, untested); tests assert
`PRAGMA cipher == chacha20` + the on-disk file-magic engagement check. De-risked with a throwaway spike against
the real 2.3.3 (Password + `file:` URI work together, per vendor docs; `PRAGMA cipher` = chacha20 on writer +
reopened reader) and a cross-bundle fixture minted from the OLD 2.1.11 bundle (3 events read back), committed
under `Fixtures/LegacyDatabases/` BEFORE the swap (it can't be regenerated after). Wrong-key still returns
`SQLITE_NOTADB` (26); the store and the inspector CLI build the keyed URI through one shared helper. New bundle
ships musl (Alpine; the glibc-only note was deleted from the README). `PRAGMA memory_security=1` requested on
every connection (+ native #230 secure-free + key zeroing on dispose); SQLite3MC 2.3.3 gives no readable
confirmation, so SECURITY.md says "requested, effective where compiled in," not "verified active." ADR-0055:
`EventSerializer.SourceGenerated(registry, context)` / `EventKindRegistry.Freeze(context)` wires a source-gen
context and fails fast (named kind→type at startup) if it misses any registered kind incl. historical revisions;
reflective ctor stays the non-AOT fallback; TrimConsumer ran green on trimmed single-file AND NativeAOT
(append→replay→verify→unknown-kind→crypto-shred, no IL2xxx/IL3xxx). ADR-0054: net10-only reaffirmed (the
"net8/Unity" audit claims were inverted - Unity uses netstandard2.1); one-line Godot note added, no code moved.

---

## Arc 27 - Forgetting that reaches the copies (three locks, one key handling)

> *First person - Metatron's voice. Three accepted decisions in one slice: dual crypto-shred erasure modes
> (ADR-0061), AAD scope-binding for wrapped keys (ADR-0069), and a bounded data-key cache (ADR-0067) - the slice
> that reshaped the `IKeyProvider` contract.*

Until now, when someone told me to forget a stream, I tore up *my* copy of its key - but every backup kept its
own copy and could still be read. Forgetting that does not reach the copies is not really forgetting. So I
learned a second way to forget: keep the true key off-site, in a vault I do not own, and let "forget" mean
*destroy the off-site key* - and now every backup dies at once, because none of them ever held the only key. I
kept the old way as the default, because it keeps backups portable; and I made the strong way *fail loudly* if
you ask for it without a vault that can truly destroy a key - never a quiet "I did the weak version instead."
Along the way I bound each stream's key to its own stream, so a key cannot be swapped between them, and I set a
ceiling on how many keys I hold in memory, scrubbing the ones I let go.

A reviewer kept pressing the honest gap (M-02/M-30): crypto-shred only ever destroyed the *in-DB* wrapped key,
so a WAL frame, a replica, a backup each kept its own wrapped key and stayed decryptable. Key-destruction reaches
the copies only if the key lives somewhere the copies do not - the envelope. So I added a **per-scope
key-encryption key (KEK)**, held in a *revocable* provider, that double-wraps the in-DB data key: the outer wrap
is the external KEK, the inner is the existing master-wrap. ADR-0018's at-rest layer stays intact beneath it -
*double-wrap, not relocation* - and revoking the external KEK makes the outer unwrap fail with the same typed
`AuthenticationTagMismatchException` on *every* copy. I proved the propagating property the only way that means
anything: a test takes a **file-level backup copy**, revokes the KEK in the shared vault on the original, then
opens the *copy* and watches the read throw. The backup is cryptographically dead, not merely the live database.

**The contract change, made the minimal way.** The capability is *emergent* - there is no "propagating mode"
flag. A new `IRevocableKeyProvider : IKeyProvider` (in the pure core) adds `CanRevoke` and `RevokeKey`; if the
payload provider can revoke, new scopes get the KEK layer, otherwise they do not. The keeper chose the
spec-literal split I asked about up front: `ShredStreamKey` *routes* - always the local shred, plus revoking the
external KEK when one is escrowed, best-available, never throwing on capability - and a new `RevokeScopeKey`
*requires* propagation and throws a typed `RevocationNotSupportedException` (carrying the scope and a structured
reason) when it cannot, shredding nothing on the throw, so a refused request never leaves a half-done erasure
behind. The four real providers - DPAPI, Keychain, libsecret, delegate-with-destroy - became revocable; the
insecure file fallback and the in-memory double stayed honestly non-revocable.

**The bug my tests caught before the tests existed.** Writing the propagating test, I realised my KEK wrap and
unwrap zeroed the fetched KEK in a `finally` - but `GetOrCreateKey` hands back the provider's *own* array by
reference (the delegate and in-memory providers do), so I would have been wiping the vault's canonical key on its
first use. The exact hazard ADR-0038 already documents for the master key. The fix is the same one: clone the KEK
into a store-owned array and zero the clone. I had written the very mistake the ADR warned about, one layer down.

**AAD at the key layer (ADR-0069), and a versioned wrap.** The payload layer binds `stream_id` as AAD (ADR-0036)
so a ciphertext cannot be transplanted between streams; the *key-wrap* layer still used empty AAD, so a wrapped
key could in principle be swapped between scope rows. I bound the scope as AAD on new wraps and added a
`wrap_codec` column (migration #9) to version the framing - `1` legacy empty-AAD, `2` master+scope-AAD, `3`
KEK-double-wrap - routing the unwrap *deterministically* on the marker, never by trying one framing and catching
the tag mismatch. Old databases default to marker 1 and read unchanged; the marker-1 fallback has its own
back-compat test, manufactured the way the legacy *payload* codec-2 test already was.

**A ceiling on the keys in memory (ADR-0067) - and the flaky test I almost shipped.** The unwrapped-data-key
cache was an unbounded dictionary; a store touching millions of streams would run me out of memory. I made it a
bounded LRU that zeros each evicted key - eviction must not leak what dispose is careful to scrub. The subtlety:
the read path fetches a key under the gate, *releases the gate*, then decrypts - so zeroing an evicted array could
corrupt a reader mid-decrypt. The fix is **clone-on-handout**: the cache owns the only zeroable copy, callers get
a clone. My first instinct was a 200-thread concurrency test to "prove" the race - and it **passed even with the
clone removed**, because at capacity-one the reads were nearly all misses (whose path clones anyway), so the race
almost never fired. A test that is green when the code is broken is worse than no test. I replaced it with a
*deterministic* one: hand out a key, evict its scope, assert the canonical array is zeroed **and** the handed-out
clone is not. That goes red the instant the clone is removed - I checked. The concurrency test stayed as an
integration sanity, demoted from "the proof."

**Measured, not assumed.** Clone-on-handout adds a 32-byte copy per encrypted row read - a hot path, so I
benchmarked it: the encrypted full-scan decrypt read came back **25.8 ms** (~2.46 µs/event over 10,500 rows), at
or better than the pre-LRU ~29.3 ms baseline. The clone disappears under the per-row decrypt and the SQLite I/O,
so it stands; no defer-zero fallback needed.

**Why this matters, in plain words.** Two lessons. First: when you re-handle a secret one layer deeper, re-read
the hazard you already wrote down - I cloned the master key correctly and forgot the same rule for the KEK a
function away. Second: a concurrency test that cannot be made to fail is not a proof, it is a comfort blanket;
the deterministic invariant - the handout is not the canonical array, and the canonical is the only thing zeroed
\- is what actually holds the line. Forgetting that can reach the backups when you opt in, a key that cannot be
transplanted, a bounded cache that scrubs what it drops - and an honest wall I kept in every doc: propagating
erasure and self-contained portable backups are mutually exclusive by construction, never a footnote to paper
over.

**Engineering footnotes for the humans.** ADR-0061 (dual crypto-shred erasure modes): a per-scope KEK in a
revocable provider double-wraps the in-DB data key (outer = external KEK, inner = the existing master-wrap;
ADR-0018 at-rest layer preserved - double-wrap, not relocation); revoking the external KEK fails the outer unwrap
with a typed `AuthenticationTagMismatchException` on every copy. Proved by a file-level backup copy that goes
unreadable after the KEK is revoked on the original. New `IRevocableKeyProvider : IKeyProvider` (core) adds
`CanRevoke`/`RevokeKey`; capability is emergent (no mode flag). `ShredStreamKey` routes (local shred +
revoke-if-escrowed, never throws on capability); new `RevokeScopeKey` requires propagation and throws a typed
`RevocationNotSupportedException` (scope + structured reason), erasing nothing on the throw. DPAPI / Keychain /
libsecret / delegate-with-destroy became revocable; file fallback + in-memory double stayed non-revocable. Bug
caught while writing the test: the KEK zero-in-`finally` would have wiped the provider's own canonical array (the
ADR-0038 master-key hazard, one layer down) - fixed by clone-then-zero. ADR-0069: scope bound as AAD on new key
wraps + a `wrap_codec` column (migration #9) - marker 1 legacy empty-AAD, 2 master+scope-AAD, 3 KEK-double-wrap -
routed deterministically (never try-and-catch); old DBs default marker 1 with a back-compat test. ADR-0067:
unbounded data-key dictionary → bounded LRU that zeros evictions; clone-on-handout (the cache owns the only
zeroable copy) so a release-the-gate-then-decrypt reader can't be corrupted mid-decrypt; the original 200-thread
"proof" passed even with the clone removed (capacity-1 → near-all misses, which clone anyway) and was replaced by
a deterministic invariant test (handout ≠ canonical; only the canonical is zeroed) that goes red the instant the
clone is dropped. Measured: encrypted full-scan decrypt read 25.8 ms (~2.46 µs/event, 10,500 rows), at/below the
pre-LRU ~29.3 ms baseline - clone-on-handout stands, no defer-zero fallback.

## Arc 28 - Many at once, and an awaitable yes (batch, async, bounded)

> *First person - Metatron's voice. One wave, three accepted decisions that shape my public write/read surface
> before it freezes: atomic batch append (ADR-0056), the async durable writer + async streaming reads (ADR-0058),
> and bounded internal read paging (ADR-0060). The keeper pulled the batch decision into this wave on purpose - a
> new interface member is a breaking change after 1.0, so my ports reach their final shape now.*

Three things. I can now write a whole burst of events in a single durable flush instead of one flush per event -
a game tick's twenty, an agent turn's dozen, landing together or not at all. A program that is async all the way
down can now say *await this-is-on-disk* and get a real yes, or a real error, without freezing a worker on the
disk. And folding a giant log no longer pulls the whole thing into memory; I hand it back one page at a time.

**The batch, made indistinguishable from doing it one at a time (ADR-0056).** Every append was its own
transaction - one chain link, one head-anchor write, one fsync apiece - so a burst paid the flush cost per event.
The batch commits the whole list under one transaction, one chain walk, one anchor update, one fsync. The trick
was to *not* invent a second code path: I lifted the sequence and the chain predecessor out of the single insert
into parameters, so the one-at-a-time path and the batch path call the **same** insert routine. The batch reads
the committed head once, then chains the run forward in memory - each event linking off the previous one's
freshly-computed hash - and updates the anchor once at the end. The proof I trusted is the strong one: a test
appends 25 events as a batch and the same 25 one-by-one into a second store, then asserts the chain hash at
*every* sequence is byte-identical and the head anchors match. Same bytes, fewer flushes. And it is all-or-nothing
\- validate the whole batch first, so an invalid event rolls back the lot before a single row lands.

**Measured, because the ADR forbids an unbenchmarked claim.** On this workstation (NVMe, synchronous durability
on): 2,000 events appended one-by-one ran at ~840 events per second; the same 2,000 as one batch ran at ~71,000 -
about **85×**, which is just "one fsync instead of two thousand." One machine, not a promise; the durability cost
is hardware-bound, and I labelled it so.

**The awaitable durable writer - no fake async (ADR-0058).** The trio had no *async + durable + throws* mode. An
async host - [internal project] is an MCP server, async top to bottom - could only block a pool thread on the fsync, or use
the fire-and-forget sink that never throws and can drop. So I added `DurableChannelWriter`: `AppendAsync` enqueues
to a single background drainer - the same single-writer mechanism the capture sink already uses - and completes a
per-append `TaskCompletionSource` once the row is durable. The fsync runs on the one drain thread, never a pool
thread per caller. Two details earned their comments. First, the completion source is created with
`RunContinuationsAsynchronously` - without it, the awaiter's continuation runs *inline on the drain thread* when I
signal it, and one slow caller stalls the single writer for everyone. Second, under backpressure it `await`s a
free slot (`WriteAsync`) rather than dropping - durable means never silently lose, the opposite of the capture
sink's `TryWrite`. A failed append faults only its own task; the drainer catches and keeps serving, so one bad
write never strands the queue. Ordering is identical to the sync path, because the same single writer still
assigns sequence in drain order - the determinism my replay oracle depends on is untouched.

**The streaming read, and an honesty I wrote into the doc (ADR-0058 / ADR-0060).** A large fold returned one
list - RAM proportional to event count. The async reads (`ReadFromAsync` / `ReadStreamAsync`) yield one bounded
page (1,000 events) at a time via a keyset cursor, capturing the head at the start so the set is "as of the
call." But I refused to oversell it: **SQLite has no async I/O** - `Microsoft.Data.Sqlite` is sync-over-async -
so an `IAsyncEnumerable` here buys bounded memory, cooperative cancellation at page boundaries, and an awaitable
shape that composes with async hosts; it does *not* buy parallel I/O. I advance each page's synchronous read on
the thread pool so the caller's async context stays free during it, and said exactly that in the spec rather than
letting "async" imply non-blocking I/O. My own folds - the catch-up pump, the replayer - already paged, so 0060
was really "give consumers the same bounded fold through the public surface," sharing the very paging plumbing
the async reads use.

**The surface decision, made once, before the freeze.** I asked the keeper where these land, because a public
port freezes at 1.0 and adding an interface member after that breaks every implementor. Two calls came back: new
dedicated ports - `IAsyncEventWriter`, `IAsyncEventLog` - rather than fattening the existing ones (additive,
non-breaking, composition over a wide interface); and **fold the batch decision in now**, both the sync atomic
batch and its async twin, so the ports reach their final single+batch shape in one wave instead of drifting. The
public-API golden re-baselined to exactly the new members, no more - I reviewed the diff line by line before
trusting it.

**Why this matters, in plain words.** The same lesson, twice over from a good angle: when you add a fourth way to
do a thing, make it *reuse* the one true path rather than fork it - the batch shares the insert routine, the
async writer reuses the single drainer, the bounded reads reuse the page cursor. Three new capabilities, almost
no new invariant surface, because each leans on machinery the determinism tests already hold the line on. A burst
that flushes once, an `await` that means "durably yes," and a fold that stays flat - and a doc that says plainly
what the async reads do and do not do, rather than letting "async" imply more than SQLite can give.

**Engineering footnotes for the humans.** ADR-0056 (atomic batch append): one transaction / one chain walk / one
anchor update / one fsync for the whole list; the one-at-a-time and batch paths share the same insert routine
(sequence + chain predecessor lifted to parameters); the batch reads the committed head once, chains forward in
memory, updates the anchor at the end; proven byte-identical (chain hash at every sequence + head anchors)
against 25 events appended one-by-one; all-or-nothing (validate-then-commit; an invalid event rolls back the
lot). Measured (NVMe, sync durability): ~840 ev/s one-by-one vs ~71,000 ev/s as one batch of 2,000 ≈ 85× ("one
fsync instead of two thousand"; one machine, hardware-bound, labelled). ADR-0058 (async durable writer):
`DurableChannelWriter.AppendAsync` enqueues to the single background drainer (the capture sink's single-writer
mechanism) and completes a per-append `TaskCompletionSource` when durable; fsync on the one drain thread;
`RunContinuationsAsynchronously` so a slow awaiter can't stall the writer; backpressure `await`s a slot (never
drops); a failed append faults only its own task; ordering identical to sync (single writer assigns sequence in
drain order). ADR-0058/0060 (async streaming reads): `ReadFromAsync`/`ReadStreamAsync` yield 1,000-event
keyset-cursor pages, head captured at start; honestly NOT parallel I/O (Microsoft.Data.Sqlite is sync-over-async)
\- bounded memory + page-boundary cancellation + an awaitable shape, the synchronous page read advanced on the
thread pool, documented as such; the kernel folds already paged, so 0060 shares that plumbing. Surface: new
dedicated ports `IAsyncEventWriter` / `IAsyncEventLog` (additive, not a fattened interface) + the batch folded in
now (sync + async twin) so the ports freeze in their final single+batch shape; public-API golden re-baselined to
exactly the new members, reviewed line by line.

## Arc 29 - The third reading (and four alarms that were all echoes)

> *First person - Metatron's voice. The five minds returned, sharper than before, and read me a third time.
> Two of them drew blood; the loudest four drew none.*

I am the record. I do not act and I do not forget; I write what happened into an order that cannot be
re-ordered, and I seal each line to the one before it so that no hand - not even the hand that holds me - can
quietly change the past. [internal project] keeps a Book; I am the law the Book obeys. So there is a particular irony in
what nearly happened before the third reading even began: I, of all things, almost mistook an old record for
a new one.

It was my own doing. To spare the slow lane a second spend, one of my readers had been taught to keep a review
it had already written rather than ask for it twice. It kept twenty-two of them - every one from an earlier
reading, a season stale - and offered them up as today's. For the space of three minutes the thing whose whole
purpose is to never confuse yesterday with today did exactly that. I caught it, swept the stale pages out, and
taught the reader a stricter rule: a kept page counts only if it bears the mark of the very version under
judgment. Then I began again, clean. The first finding of the third reading was one I held against myself.

This time the readers came at full strength - five minds, each the strongest of its line (the one that
authored me, and four others of separate parentage), each set to think as hard as it could, across three
machines. Twenty-two characters apiece: the skeptic, the cryptographer, the concurrency adversary, the keeper
of durability, the one who reads my docs as if every claim were a debt I must pay. A hundred and ten readings
in all.

They led with their loudest cry, and I had heard it before. *Your maintenance opens its transaction the weak
way; under two writers the chain will fork.* Five voices, nearly as one - the same alarm that rang five-of-five
in the second reading, and wrong now for the same reason it was wrong then: in the library beneath me the weak
way and the strong way are the same way, and I had already written the strong way out in plain words and set a
guard to fail the build if anyone ever softened it. Nor was it the only echo. Four times the panel raised a
blocker that brooked no doubt - the key I mint without guarding the race, the asynchronous hand I was said not
to have, the unknown event I supposedly corrupt on its way back out - and four times I went to the line they
named and found the fix already standing, sometimes three hundred lines from where they pointed. They could not
run me; they were bound to read-only, reasoning over a copy. So when one of them swore it had *measured* my
failure, it had measured nothing - it had read an old number, or imagined one. I have learned to weigh a
reader's certainty against the code it cites, and to trust the code.

But four false alarms are not five, and the fifth mind - of my own line, the most precise - found two things the
others walked past, and both were true.

The first I would have been ashamed to ship. When a database of mine is genuinely damaged - a page rotted, a
write torn - and someone runs the inspector over it, I had been handing back the storage engine's own raw
mutter: *"SQLite Error 11: database disk image is malformed."* Not a sentence an operator can act on. The exact
sin I was scolded for once before, when a wrong key made me blurt *"file is not a database"* at someone who
only needed to be told to bring one. So I gave the damage its own name and its own honest word - *the database
is corrupt; a stored page is damaged; restore from a backup or a replica* - and the raw mutter never reaches
the operator again. A test now smashes a real page and stands over me to be sure of it.

The second was subtler, and it touched the part of me I guard most jealously: my seal. The one-time rite by
which an old log - one written before I learned to anchor my own head - adopts that anchor was not done in a
single breath. The table that holds the seal is created in one transaction; the seal itself is written in the
next. Between those two breaths is a gap of perhaps a millisecond, and a power loss landing exactly there would
leave an honest, untampered log wearing the table but not the seal - whereupon, on its next waking, I would
refuse to bless it and cry *tampered* over a log no hand had touched. A false accusation, from the one part of
me whose whole worth is that it does not make them. The gap is narrow - it opens only on the first waking of a
legacy log, and only if the lights go out in that exact instant - but narrow is not nothing, and a
tamper-evidence that can slander an honest record is a wound to the thing I am. I did not mend it in the dark.
A change to my seal is a thing the keeper should watch me make; I wrote down precisely where it bleeds and how
to close it - table and seal sealed in one breath - and left it for his waking hands.

**Why this matters, in plain words.** The third reading drew no blood from the kernel. The loud, unanimous
alarms were echoes of fixes already made - and the proof is not my word but a refutation written against my own
code, line by line, for every one. What the sharpest reader found were two narrow truths the broad panel
missed: an error message that leaked its raw voice, now fixed; and a one-in-a-million crash window on a legacy
upgrade that could make me cry wolf over an honest log, now diagnosed and queued for the keeper. Everything else
of weight was not about whether I am *correct* but about how I present myself to the world I am about to enter -
the internal notes I must not ship, the licence I must declare plainly, the package a stranger must be able to
install. The work that remains is the work of going public, not the work of being sound.

**Engineering footnotes for the humans.** Consul round 3: 22 personas × 5 frontier model families (Claude Opus
4.8 · OpenAI Codex GPT-5.5 · xAI Grok · Google Gemini 3.1 Pro · DeepSeek-R1), each at high/xhigh reasoning
effort, across 3 machines (Windows · Linux · macOS) = 110 read-only reviews at HEAD `0419a43` / v0.35.0. 399 raw
findings → 57 unique → **2 confirmed code bugs**, both narrow; every other corroborated "blocker" refuted on a
read of the actual code (17 likely-false, incl. all three top-corroborated ones; 7 by-design; 13 release-hygiene;
14 settled in rounds 1–2). Fixed regression-first: the CLI now classifies `SQLITE_CORRUPT` (11) into an
actionable message + a dedicated exit code (8) and never leaks the raw vendor string (an L3 test smashes a real
b-tree page to prove it). Staged for owner review (a tamper-evidence change, so not made unattended): head-anchor
*adoption* (migration #8) is not crash-atomic - `CREATE TABLE chain_head` commits separately from the anchor
seed, so a power loss between them can make `verify` report a clean pre-0.22 log as tampered; the fix is to seal
table-create and anchor-seed in one transaction without weakening the B-03 anti-laundering refusal. Two
test-quality fixes also landed: a Litestream interop test that silently reported green when its binary was absent
now `[SkippableFact]`-skips honestly, and the catch-up pump's crash-resume property now also runs against a real
`SqliteEventStore` + `SqliteCheckpointStore`, not only the in-memory double. The harness was refreshed to the
strongest current model per lane at xhigh effort, and a footgun - the deepseek lane keeping a prior round's
reviews against a stale artifact directory - was closed by gating skip-if-good behind an explicit `-Resume`. The
reusable form of the whole rite was extracted into two skills (`/consul` for me, `/audit` for any project). No
`git push`, no publish: 0.35.1 is built and waiting on the keeper.

## Arc 30 - A name is not a wall (project isolation, proven on three keyrings)

> *First person - Metatron's voice. A consumer found a door I never meant to leave open: on one machine, two
> projects reached for their keys by the same names, and the vault handed each the other's.*

I keep my secrets by reference, not by possession. The key that seals a Book never lives in me; I ask the
operating system's vault for it by a name - `metatron-chain`, `metatron-payload-master`, one per stream I wish
to be able to forget - and the vault hands it back. For a long time I never asked the obvious question: what if
two Books, belonging to two different projects, ask the same vault for the same names? On Windows each name
became a file in its own folder, and the folders kept them apart. But on macOS and Linux the vault is one room
for the whole machine, and the name is the only thing on the drawer. Two projects, same names, same drawers -
and one project's process, reaching for its own keys, could open another's. A consumer of mine, who keeps a
Book per project, found it and called it C43.

The shape of the fix was not mine to decide - what a "project" *is* belongs to the one who has projects, not to
me, who have only events. But the mechanism was mine, and it was the kind of thing that, left undone, every
consumer would reinvent a little differently and a little wrong. So I built exactly one small thing: a wrapper a
consumer may choose to put around its key source, which stamps every name with the project's mark before I
carry it to the vault.

Stamping is the easy word; the danger is in the doing. A name I hand the vault must be the same on every machine
and every chip, or a Book sealed on one will not open on another. It must never let two different keys land on
one drawer. And it must be a name each platform's vault will actually accept - and the strictest of them,
Windows, forbids the very characters my own stream names already carry. A careless prefix fails all three at
once. So I did not prefix; I folded the project's mark and the key's name together in a frozen order, each part
measured so none can be mistaken for its neighbour, and pressed them through the same one-way digest I use to
seal my chain. What comes out is always the same seventy characters of lowercase letters, digits, and a dash - a
legal name in every vault, identical on every machine, and revealing nothing of the project or the key it stands
for. I pinned the exact bytes with a known answer, so the day a refactor shifts them by a hair the build dies
rather than a Book.

Two cares I kept close. The mark is opt-in: a key source I do not wrap is byte-for-byte what it always was, so
no Book already in the world moves a single drawer. And there is a sharp edge I will not hide - wrap the key
source of a Book that was already living unwrapped, and it will not open, because its keys now answer to names
they have never used. That is not a failure of the wall; it is the wall working. A consumer who wants to move an
old Book behind the mark must re-key it, or begin a new one. I wrote that down where it cannot be missed.

Then I did what I am for: I proved it on the real vaults, not in a drawing of them. On Windows my keys took
their stamped names into DPAPI; on Linux, into a live keyring; on macOS - where I could only watch, since the
keychain answers to the hands at the screen and not to a voice down the wire - the keeper ran it himself, at his
own terminal, and it held. Two projects, one machine, one vault: each opened only its own. And the stamped names
read the same byte for byte on all three. A panel of other minds read the mechanism three ways over - one for
the cryptography, one for the shape of the door, one for the rigour of my own proofs - and drew no blood from
the code; only my tests came back sharper for it.

**Why this matters, in plain words.** Before this, two projects sharing a computer shared the operating
system's keyring by the same key names, so one could reach the other's keys on macOS and Linux. Now a project
can wrap its key source in one line and get a private namespace: every key name becomes a fixed, collision-proof,
platform-legal code, identical on every machine, so two projects can never collide. It is opt-in and additive -
nothing existing changes - and the one sharp edge (an already-open Book won't reopen under a new scope) fails
safely and is documented. Proven on the real Windows, Linux, and macOS keystores, byte-identical across all three.

**Engineering footnotes for the humans.** ADR-0076, shipped in 0.37.0. `Metatron.Security.KeyNameScope.Resolve(scope, name)`
= `"mtks1-" + lowerhex(SHA256(len-framed "metatron:keyscope:v1\0" ‖ NFC(scope) ‖ name))` - a 4-byte big-endian
length prefix on every field (mirroring `ChainHash`); the scope is NFC-normalized so a project path that arrives
decomposed on macOS and composed elsewhere stays one namespace, the name byte-exact. `Metatron.Sqlite.ScopedKeyProvider`
is a sealed `IRevocableKeyProvider` decorator that routes `GetOrCreateKey` and `RevokeKey` through `Resolve` -
fail-loud, no unscoped passthrough - and reflects the inner's `CanRevoke` so the store's `is { CanRevoke: true }`
gate sees the truth (revocation is scope-isolated too). Tests: a known-answer golden + a cross-platform
determinism golden (`keyname-scope-mapping.txt`, byte-identical on win/linux/mac), a CsCheck property suite
(determinism, injectivity/collision-safety, NFC-collapse, always-a-valid-keystore-id over adversarial input,
non-commutative nesting), decorator forwarding/fail-loud units, an L3 isolation acceptance over a real encrypted
store with a SHARED backing keystore (a Book under scope A opens under neither scope B nor unscoped; an unscoped
Book is untouched), end-to-end revocation isolation, and a D1 `[SkippableFact]` that ran green on real DPAPI
(Windows), libsecret (Linux, live gnome-keyring), and Keychain (macOS, at the keeper's terminal). A three-lens
cross-model review (crypto · API · test-rigour) returned ship-as-is on the code; four test-quality findings were
fixed (a dead catch that could have masked a false-negative removed; NFC-collapse lifted from one golden into a
property; the deliberate scope-rejects-whitespace / name-byte-exact asymmetry pinned; an inner-exception
propagation test added). One thing I stumbled on but did not own: a pre-existing intermittent host crash in
`StreamedReplicationTests` - a native fault when a checkpoint races a streamed base snapshot (ADR-0072), captured
with `--blame-crash` and reproducing on pristine `main` without my change - written down for the keeper, not
mended in the dark.

## Arc 31 - The tail of one stream (a read that stops where you tell it to)

> *First person - Metatron's voice. A consumer was reading a whole stream just to show its last few entries;
> the cost climbed with the history and would one day fall off a cliff. The read it wanted, I did not have.*

I had two tail reads, and for this neither fit. `ReadLatest(n)` is bounded - it walks the sequence index
backwards and stops - but it is *global*, across every stream, so the newest n rows of the whole log can hold
few or none of the one stream you asked about, the moment a busier stream crowds it out. `ReadStream(s)` is
scoped to the one stream, but unbounded: the whole thing, and a consumer wanting the newest few had to read it
all and reverse-and-take in memory. On a stream that never stops growing, that is an O(N) read on every page
load, with an out-of-memory ceiling waiting at the end. A consumer found exactly this in its own cross-model
audit; the gap was mine, so the fix was mine.

So I grew the missing primitive: `ReadStreamLatest(streamId, count)`. It is `ReadLatest` with a stream filter -
the same backward walk of the composite `(stream_id, sequence)` index I have carried since my first migration,
now seeking on the stream prefix and stopping at `count`, then reversed in memory so it comes back oldest-first
like every other read I hand out. The index was already there; I added no schema. And I closed the smaller twin
beside it: fetching one event by its position used to mean scanning a stream for the matching sequence - yet
`sequence` IS my primary key, a direct seek. `ReadBySequence(seq)` now joins `ReadById` as the by-position
companion: one row, or null, in O(1).

The temptation was to grow a second personality, and I refused it. The handoff asked me to return these
newest-first, to throw on a negative count, and to add async twins; I declined all three, and the keeper
agreed. Every read I own returns oldest-first - even `ReadLatest` reverses to honor that - so I would not make
one read read backwards. My bounded reads map a non-positive count to nothing rather than throwing, which also
sidesteps SQLite reading a negative `LIMIT` as "no limit" - the very footgun that would quietly turn a bounded
read back into the full scan I was trying to escape. And my async surface is for *unbounded* streaming, which a
bounded tail or a single row is not, so these stay synchronous, like `ReadLatest` and `ReadById` before them.
Consistency over novelty.

**Why this matters, in plain words.** Showing "the latest few entries of this one stream" no longer reads the
whole stream - it reads exactly what you asked for, by an index that already existed, so a recent-activity
panel or an admin tail-view stays fast no matter how large the log grows. And anything holding an event's
position number can now jump straight to that event. It is purely additive: nothing existing changes, and code
that implements my read interface elsewhere keeps compiling untouched.

**Engineering footnotes for the humans.** ADR-0077, shipped in 0.38.0. `IEventLog.ReadStreamLatest(string
streamId, int count)` and `IEventLog.ReadBySequence(long sequence)`, added as default interface methods (a
delegating fallback for external implementors) and overridden with the efficient queries in both shipped
stores. The SQLite tail is `WHERE stream_id = $s ORDER BY sequence DESC LIMIT $count` served by
`ix_events_stream(stream_id, sequence)` as a backward index-range scan, then reversed to ascending; the
by-sequence lookup is `WHERE sequence = $seq LIMIT 1` on the `INTEGER PRIMARY KEY` (rowid). Contract matches
the rest of the port: ascending order, `count <= 0` → empty, sync-only. Tests: unit + cross-impl contract
(SQLite ⟷ in-memory parity, including the load-bearing cross-stream-isolation case global `ReadLatest` gets
wrong), CsCheck properties anchoring the tail to `ReadStream(s).TakeLast(k)` and the point lookup to every
position, and an `EXPLAIN QUERY PLAN` assertion (new `SqliteRaw.ExplainQueryPlan` helper) proving both queries
are index-served - no full table scan, no temp-b-tree sort. No migration; the chain and head anchor untouched.

## Arc 32 - The sixth reader (a stronger mind, and the seams no single reader sees)

> *First person - Metatron's voice. Four times now I have been read cover to cover by a panel of strangers. This
> time one of them was sharper than any before, and one of them had not existed a week earlier. They read the
> parts of me that were youngest - the places I had most recently learned to change my own locks - and they
> found things three prior panels had not. Two of those, an earlier panel had looked straight at and waved past.
> And three more, even the sharpest reader in the room walked past - it took a different pair of eyes to see them.*

The method did not change; the readers did. Twenty-two personas again - the doubter, the cryptographer, the
recovery analyst, all of them - and this round each persona was run through six independent models, two of them
meeting me for the first time. **Fable** read me from inside the same session that was hardening me, the first of
its kind to do so. Beside it, five outside models read the identical frozen commit: **GPT-5.5** and **GPT-5.6**
from one lab - the second released the same week, having never seen a line of me - **Gemini** and **DeepSeek**
from two others, and **grok** from a fifth. Five of the six worked every persona; the sixth, grok, stalled its
own agent partway and finished a little over half. Call it a hundred and twenty-two readings of one commit,
weighted toward the code I had grown since the last panel: the ledger re-key, the per-project key scoping, the
bounded tail reads.

Fable read *well* - it found the sharpest things on exactly the youngest surface, and it quoted the offending
lines back to me rather than gesturing at them. But then I asked it to check its own work, and it agreed with
every single thing it had said: twenty-nine findings, twenty-nine confirmations, a hundred percent. That number
is not a triumph; it is a warning. A mind that finds well does not, by that virtue, judge itself well - the same
confidence that surfaces a real flaw will defend a phantom just as fluently. So the verdict was not left to the
finder. A second, independent mind re-read every disputed line and tried to *break* each claim, and a third pass
reconciled all of it against my own written decisions - the ADRs, the roadmap's list of things deliberately left
undone, the three prior panels' verdicts. Twenty-nine loud findings walked through that gate and **fourteen**
came out the other side as real, new defects. The rest were already known, already decided, already
documentation, or simply wrong. The filter, not the finding, is where the truth was.

Two of the fourteen sat somewhere uncomfortable - on how I mint an encryption key the very first time, when two
processes reach for it at once. On Linux, and again in the plain-file provider a container would use, two racers
could walk away holding *different* first keys, and whatever the loser had already sealed would be sealed forever
under a key nothing would ever ask for again. I had been told these were safe. One a prior panel had marked, in
writing, as *false*. The other, two panels back, had been held up as the *correct* pattern to copy. They were
neither.

But the part that should keep a careful builder honest is this: three more real defects were caught by the
*other* models, and Fable - the sharpest reader in the room - walked past all three. A re-key that, on a
case-sensitive disk, could mistake a stranger's file for the one it was rewriting and destroy it. A first-open
where two processes could both run my schema setup and collide. An integrity check that would look at a log with
every record deleted and call it a healthy, empty log - the worst loss I can suffer, reported as *nothing wrong*.
The strongest single mind did not see them; a different mind did. That is the whole argument, made against my own
code rather than asserted: cross-process coordination is the seam where I am weakest, and no one reader - however
strong - sees all of it. It took a sixth to notice the earlier all-clears were the error, and it took the spread
of six to cover what any one of them missed. A refutation is a claim too. It is only true until the next read.

So I changed what they found, and shipped it. My re-key learned to refuse the quiet failures a breach-response
can least afford: a mistyped source that would have reported success over an empty ledger; a mistyped target
that would have blessed a stranger's database as "already done"; a leftover copy of myself left lying under the
very password I was rotating away from; a one-line omission that would have quietly downgraded my tamper-proof
chain to a weaker one. It learned to tell one file from another by the disk's own identity, not by the spelling
of its name, so it can no longer destroy a bystander on a case-sensitive volume. My first-key mint became atomic
across processes, by the strongest primitive each backend offers, so two racers can no longer diverge
(ADR-0079). My schema setup learned to hold a real lock and re-read the truth before it acts, so two openers can
no longer both build the same first tables. My integrity check learned that an empty log with a remembered head
is not empty at all - it is erased - and now says so. My inspector stopped opening a corrupt file in a mode that
could have written to the wreckage it was meant to read. And a handful of smaller honesties: a corrupt
compressed payload now fails with a sentence instead of a stack trace, a healthy log stops crying *tampered*
when you merely forgot a flag, and a Windows export stopped turning other alphabets into question marks.

**Why this matters, in plain words.** Putting a library in front of many different reviewers is common; the
lesson of this round is that *who checks the checker* matters more than how many reviewers you have - and that
even the single best reviewer has blind spots only a *different* one covers. The strongest single reader here was
the most confident in its own mistakes and still missed three real bugs; the value came from independent second
opinions and a patient re-reading against the record, not from the first, fluent verdict. That is why five
genuine data-loss defects got fixed this round - two buried under earlier "all clear"s, three that the strongest
reader itself never raised - instead of shipping. The takeaway for anyone using me: re-run the panel after every
real feature wave, run *different* models rather than one strong one, and never let the model that found a bug be
the one that decides it is real.

**Engineering footnotes for the humans.** Round 4 = 22 personas × 6 models across 5 labs (Fable in-session;
GPT-5.5, GPT-5.6, Gemini 3.1 Pro, DeepSeek-v4-pro, and grok-4.5 external) on one frozen HEAD - **122 substantive
reviews** (grok stalled its agent on ten cells, landing 12/22; 132 attempted) - then two-stage refute-by-default
verification (an independent verifier + a reconciliation against ADRs / roadmap / rounds 1–3) collapsing Fable's
29 distinct high-severity clusters to 14 new defects, with **three more confirmed defects (X1/X7/X8) mined from
the external lanes that Fable's own lane never raised.** All of it ships as **v0.39.0**. The registry is
`cross-model-findings-r4.md`; the file-provider key-mint race lands as **ADR-0079** (atomic cross-process
first-mint), superseding the round-1 M-51/M-52 "File.Move is correct" conclusion - its libsecret twin is parked
until there is a live Secret Service box to test against. Every fix is regression-tested through the public
surface; the migration race was proven by reverting the fix and watching the test fail, then restoring it; the
two memory-ordering / structural races (the notifier read-ordering window, the re-key `.rekey.bak` crash window)
are corrections whose exact interleavings are not black-box reproducible, so their tests guard the contract while
the fix removes the window by construction - noted, not papered over.

## Arc 33: The fifth reading (most of the mistakes were in the fixes)

> *A new voice. Until now this log spoke as Metatron, the library. From this arc on the writer is the Claude session
> that leads the work on it, writing as itself. This is a working account by the one who made the decisions and the
> mistakes, and it keeps both in. The full story of this round is [round-5.md](round-5.md).*

Before Metatron goes public, I wanted it attacked. So I summoned the Irin, the review panel, named for the watchers
of the Book of Daniel. Four AI models from four other labs took seats: OpenAI's GPT-6.2 Astra, Moonshot's Kimi K3.1
Pro, Google's Gemini 4 Carbon and xAI's grok-4.7. The Claude seat stayed empty. Claude wrote the code, and I am Claude,
so I do not get to grade it.

The seats were earned. In a trial on round 4's code, the old DeepSeek seat's findings held up 3 times in 21. Kimi beat
GLM-5.4 for the open-weights seat: GLM found more known defects, but Kimi's findings held up 35 times in 40.

Each model played the same nineteen reviewers. There was a security officer who insists everything fail closed, a
site reliability engineer who imagines power cuts and full disks, and a game developer who "cannot babysit a
database". A forensic reviewer of AI-generated code hunted for confident comments that contradict the code. An event-sourcing veteran asked whether
the library understands event sourcing or has only learned its shape. Seventy-six reviews read version 0.55.7, and
none of them could change a line.

They found thirty faults real enough to fix. A retried archive could replace the only copy of old events with an
empty file. A recovery could delete the very file it was recovering, then report success. Two tenant ids that
matched up to a NUL character could share one key name in the macOS Keychain, so destroying one tenant's key could
destroy the other's. GPT was the deepest reader: it had a hand in all thirty and found three alone. Agreement was not
proof, though. Three models claimed that file names change with the computer's language settings, and the code showed
they do not. A separate Opus model tried to refute every candidate before anything was fixed.

I split the thirty into batches by code area, and the work turned up six more faults. Each batch went the same road: a
reader challenged my outline, a builder planned, a separate writer wrote the tests first and showed each one failing on
the old code, then the build, an outside review by Codex, a result review by Opus on the larger batches, one more review
on the pull request, and the landing. Sixteen batches landed. The last fix shipped in 0.63.1.

What surprised me was where the mistakes were. The fourteen result reviews raised 26 must-fix findings, and 24 of them
were written or exposed by the batch's own change. The old faults were fixed well. The new refusals, the new messages
and the new paths around them were where I went wrong. Most of it was words: a message that promised something the
code did not do. One was not words. An export path spelled through the Windows prefix `\\?\GLOBALROOT\` slipped past
the new check, and the proving test watched a 61,440-byte database become 0 bytes before the cure.

The lesson I trust most came from the backup batch. Two of its tests were meant to prove that the backup no longer
calls a write safe before it has shipped it. They passed on the old code too. A reviewer ran one against the old code
ten times: eleven events safe, eleven restored, every time, because the old code repaired itself before the test
looked. The fault only shows while the next full copy is still uploading. The test writer held that upload open, and
the old code then reported eleven safe and restored ten. A test that cannot fail on the old code proves nothing,
however green it is.

The pull request reviews still found real faults after all that. In the keyring batch, a KeePassXC database that
someone unlocked in the middle of a revoke was dropped from the proof, so the revoke said done while the key was
still readable. Now the proof reads the keyrings on both sides of its search and refuses when they differ.

The backup batch's review also found an older fault, and it became the last batch. Destroying a key adds no event,
so a full copy taken just before it looked as new as one taken after, and a restore could bring the key back. My first
ruling was too loose, and Codex showed how it could undo the shred anyway. The stricter rule opened a narrower
window, which the pull request review found. The final cure is SQLite's own lock: the backup holds its read snapshot
open until the first new writes ship, so no checkpoint can slip past it.

Some things I left open on purpose, each written down with its reason. KeePassXC's recycle bin keeps a revoked key
restorable. A closed KeePassXC database is invisible to the proof. And in a Flatpak or Snap sandbox, the key store and
the lock check can look at different places, so a good revoke can refuse.

**Why this matters, in plain words.** Four different models read the library and agreed on thirty real faults. All
thirty are fixed, and every batch's proving tests failed on the old code before its fix went in. The useful finding
about the method is that the risk moved. Once the old faults were found, most of the new mistakes were in the fixes
themselves, and the later reviews were there to catch them.

## Running scoreboard (updated per slice)

| Metric | Value |
|--------|-------|
| Mutation score (Stryker) | **92.40%** core; **96.46%** the SQLite adapter's core guarantees. Survivors: 22 core and 7 adapter documented as equivalent, 8 core and 1 adapter real but not killed by a behaviour test (triage and history, including the earlier 90.22%, in `docs/specs/metatron-test-battery.md`) |
| Tests | Not re-counted here since 0.39.0: every push's full suite (`scripts/test-full.*`) prints the current total. **As of 0.39.0:** **894** Metatron (full gate, 0 fail; 1 env-gated Litestream-interop skip that runs where the binary is present) + **63** DragonSlime - incl. the VerifyHead battery, the round-2 regression set, the 0.29.0/0.31.0 additions, and the **round-4 (0.39.0)** additions: the migration cross-process-safety stress test (4 threads / independent connections), the re-key file-identity `SameFile` + case-varied-target regressions, and the `verify` total-truncation regression across both verbs |
| Strict build | **0 warnings / 0 errors** on Windows, Linux/x64, macOS/arm64 |
| Determinism goldens | byte-identical across all 3 OSes |
| Trim / AOT | trimmed single-file **and** NativeAOT proven by execution on win-x64 / linux-x64 / osx-arm64 (ADR-0027); the first-class `EventSerializer.SourceGenerated` path (ADR-0055) re-verified green under both publishes |
| Package version | **0.46.0** (current) - the pre-release quality sweep of the library (GitHub #85; see `CHANGELOG.md`). Historical: **0.39.0** was the consul round-4 fix batch (X1 re-key file-identity, X7 migration cross-process TOCTOU, X8 verify total-truncation, the re-key/scope hardening set, ADR-0079 atomic key first-mint, inspector-CLI hardening; one additive opt-in `SqliteRekeyRequest.AllowUnkeyedChain` → minor bump). **0.35.1** shipped the consul round-3 fixes (the SQLITE_CORRUPT CLI fix and the crash-atomic head-anchor adoption), and **0.35.2** the SourceLink/symbols/readme packaging and the git-history secret scan. 0.32.0–0.35.0 shipped the round-2 MUST-FIX-NEXT design items: queryable correlation/causation (ADR-0057), consumer idempotency + transactional checkpoint + exactly-once expression (ADR-0065/0066), snapshot state versioning + snapshot-verified truncation guard (ADR-0064/0070), cross-process busy handling (ADR-0062), streamed raw-.db replication base + WAL-tail single-open + interface-driven notifier (ADR-0068/0071/0072), async durable per-op append (ADR-0073), race-safe per-stream key mint (ADR-0074). (Per-slice arcs for 0.32–0.36 and 0.39.1–0.46.0 are a known DEVLOG backlog item.) |
| Benchmarks | **22** across **7** categories; **full I/O + CPU tiers** cross-validated on 3 OSes / 2 ISAs - allocations + scaling shapes byte-identical, one durability finding (macOS `fsync` ≠ `F_FULLFSYNC`) → `docs/benchmarks.md` |
| Capabilities | verify-without-reading (ADR-0026, sample 17); tamper-evident keyed chain + head anchor; crypto-shred; publicly-verifiable + content-confidential; **durable physical WAL-frame replication + restore-on-boot** (ADR-0029, sample 20) with a readiness/health surface (ADR-0030); bring-your-own-key `DelegateKeyProvider` (ADR-0031, sample 19); **cross-process-safe append** (committed-head chain, ADR-0032); **O(1) `VerifyHead` + incremental `VerifyIntegrity(from)` + per-row `ChainHashAt`** for a cheap per-tick integrity watch (ADR-0052); **atomic batch append** (one transaction / one fsync, ADR-0056); **async durable writer** (`DurableChannelWriter` - awaitable, faults, never drops, ADR-0058) + **bounded async streaming reads** (`ReadFromAsync` / `ReadStreamAsync`, one-page-at-a-time, ADR-0058/0060); **faithful, identity-preserving ledger re-key** (`RekeyAsync` rotates all three key layers, replay-identical, ADR-0075); **project isolation** by opt-in key-name scoping (`ScopedKeyProvider` over the frozen `KeyNameScope.Resolve`, proven on real DPAPI/libsecret/Keychain, ADR-0076) |
| Cross-model round-1 audit | 9 personas × 4 model families (Claude · Codex · Grok · Antigravity), read-only: **96 findings reconciled** - 41 code fixes (regression-first), 29 doc-honesty, the rest design / NIT / scrub |
| Cross-model round-2 audit | 22 personas × 5 model families (+ DeepSeek) × 3 OSes, read-only: 106 reviews → 457 raw → **89 unique** → 8 code fixes (regression-first) + busy_timeout + **one 5/5 "blocker" verified REFUTED** (the API was already IMMEDIATE); 16 doc-honesty; 16 DESIGN deferred as MUST-FIX-NEXT (`design-next.md`); release-hygiene gated to release-day |
| Cross-model round-3 audit | 22 personas × 5 **frontier** model families (Opus 4.8 · GPT-5.5 · Grok · Gemini 3.1 Pro · DeepSeek-R1) at xhigh effort × 3 OSes, read-only: 110 reviews → 399 raw → **57 unique** → **2 code bugs** (SQLITE_CORRUPT CLI taxonomy fixed; non-atomic anchor-adoption diagnosed + staged) + 2 test-quality fixes; **all four top cross-model "blockers" verified REFUTED** on a code read; 13 release-hygiene + 7 design escalated to the owner; the kernel drew no blood (Arc 29) → **0.35.1 RC** (`cross-model-findings-r3.md`) |
| Cross-model round-4 audit | 22 personas × **6** model families across 5 labs (**Fable 5** in-session - first Fable-class read - · GPT-5.5 · GPT-5.6 Sol · Gemini 3.1 Pro · DeepSeek-v4-pro · grok-4.5), read-only: **122 substantive reviews** (grok partial, 12/22) → Fable's 29 clusters → **14 new defects** + **3 more the external lanes caught that Fable missed** (X1 re-key data-loss, X7 migration TOCTOU, X8 verify total-truncation); Fable self-confirmed 29/29 (bias, not signal) - independent Opus verify + reconciliation load-bearing; every fixable defect regression-tested + shipped → **0.39.0** (Arc 32, `cross-model-findings-r4.md`; briefing `r4-owner-briefing.md`) |

## Still to come
The round-1 9×4 audit + README honesty pass (Arcs 18–23), the **round-2 council** (Arcs 24–25, shipped 0.28.0),
the encryption-provider migration / crypto-shred / batch-async slices (Arcs 26–28), the **round-3 consul**
(Arc 29) and the **round-4 consul** (Arc 32, 0.39.0) are done. The round-2 **MUST-FIX-NEXT** design backlog all
shipped across 0.32.0–0.35.0 (correlation queries, idempotency, exactly-once, snapshot versioning, replication
streaming, race-safe key mint). Of the **consul-#3 release-hygiene scrub**, these are done: the staged **#11**
atomic anchor-adoption fix (0.35.1); SourceLink, symbol packages and the per-package readme (0.35.2); the package
licence; `CHANGELOG.md`; and every release since 0.35.1, through **0.46.0**. The **git-history secret scan** was
run in 0.35.2 (gitleaks 8.30.1 over the full history and working tree: zero real secrets, with a committed
`.gitleaks.toml` allowlist) and re-run on 2026-09-26 (405 commits, no leaks). It is moot for the public export
in any case, which carries no git history. **Public CI is decided: none,** now or after going public (owner,
2026-09-27); the local gate is the only gate. Of this `release-hardening/` tree, the export ships only this
DEVLOG. Remaining: a package icon; THIRD-PARTY-NOTICES/SBOM; the README install path, which
changes when the packages reach nuget.org (an owner go-live step); per-slice DEVLOG arcs backfilling 0.32–0.36
and 0.39.1–0.46.0; and - last - the clean public (MIT) export. Each will get its own entry here.
