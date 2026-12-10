# Spec - Metatron test battery

> What the library's test suite checks, and how. The *why* of each guarantee it tests lives in the ADR it cites.
> It uses standard techniques only; none is invented here. Automation generates far more cases than a person would
> write by hand. **The local gate is the only gate**: there is no cloud CI, and the suite is deterministic and runs
> offline.

## Stance

- **No skipped or flaky tests.** A failing or intermittent test is a real defect. It is never skipped, retried until
  it passes, or set aside. A platform that truly cannot run a test is reported as a finding, never skipped silently.
- **Public seams only.** Tests go in through the public ports a consumer holds (`IEventWriter`, `IEventLog`,
  `IProjection`, `Replayer`, `Maintenance`, `VerifyIntegrity`, `ReplayOracle`), never through a private internal
  class.
- **Every commit is checked.** The commit hook runs the format check, the build, and the tests the change can reach.
  A push runs the full suite once.

## The objective measure: mutation testing

Mutation testing *tests the tests*: it injects small bugs ("mutants") into the code and counts how many the suite
catches. It is the main quality metric; line coverage only shows which lines ran.

- **Tool.** Stryker.NET, pinned as `dotnet-stryker` 4.14.2 in `.config/dotnet-tools.json`. There are two
  configurations in `tests/Metatron.Tests`. `stryker-config.json` mutates the pure core, `src/Metatron`.
  `stryker-config-sqlite.json` mutates the SQLite adapter's core guarantees: the append path, the integrity walk, the
  rolling re-chain, payload keys and encoding, payload encryption, and key material. `scripts/mutation.*` runs both,
  the core first, writing each report under `tests/Metatron.Tests/StrykerOutput/<core|sqlite>/`. It runs **on demand
  and is slow; it is never part of the commit or push gate.**
- **Score** (measured with Stryker.NET 4.14.2): the core **92.40%**; the adapter's core guarantees **96.46%**. Each
  mutant killed by the most recent set of new tests was checked by hand: the mutant applied, the test failing, the
  source restored. Run the script for the current figure.
- **What survives, and why.**
  - **Equivalent mutants (22 in the core, 7 in the adapter).** No input can tell the mutant from the original, so no
    test can kill it and the code is correct; chasing them would be wasted work. Examples: `ConfigureAwait(false)`
    turned to `true`; the `SingleReader` performance hint; a null check on an HMAC key whose framework call was
    measured to throw the same exception; a null-callback guard whose removal only raises an exception the
    surrounding `catch` already absorbs; zeroing a local variable that is about to go out of scope. A "redundant
    guard" counts as equivalent only once the framework call is **measured** to throw the same exception. One such
    guard, `DurableChannelWriter`'s capacity check, turned out to be the only thing refusing a capacity of 0, and a
    test now pins it.
  - **Real mutants that no behavior test kills (7 in the core, 1 in the adapter).** A compare-and-swap retry with
    `!=` flipped, which only a thread race can reveal; a removed `await` that would only burn CPU; five mutants in the
    fallback of `MetatronVersion`, which no test can reach without a hook in production code; and one exact 1 ms
    boundary in the rolling re-chain's commit-cost ratio.
- **Floor.** **85% is enforced for the core** (`break: 85` in `stryker-config.json`: a run below 85% returns a
  non-zero exit code). The gap below the current 92.40% absorbs the jitter from equivalent mutants and timeouts, so it
  cannot fail by accident. The adapter run only measures (`break: 0`) until the maintainer sets its floor from the
  first baseline. Line coverage is a secondary figure, for information.

## What multiplies the coverage

- **Contract tests across implementations.** The append and read, snapshot, and checkpoint invariants are written
  **once** and run against **both** the SQLite store and the in-memory doubles, so a consumer's fast test double can
  never drift from production without a test failing (`tests/Metatron.Tests/Contracts/`).
- **Property-based and metamorphic tests** (CsCheck), at high case counts, with shrinking. For example: replay to N
  by four routes must agree; tampering at position *k* diverges at exactly *k*; flipping any encrypted byte fails
  loudly.
- **An adversarial fuzz harness** (`tests/Metatron.Tests/Fakes/Corruption.cs`) flips, truncates and splices the
  SQLite file, AES-GCM blobs, zstd frames, chain hashes and NDJSON lines. The outcome is always a typed exception,
  never silent garbage.
- **Soak and stress tests**, marked `[Trait("Category", "Stress")]`, run on demand with `scripts/soak.*` and are left
  out of the fast and full runs. For example: thousands of concurrent appends through the full encrypted, compressed
  and keyed stack.
- **Public-API approval.** The shipped public surface is recorded in golden files (with PublicApiGenerator), so any
  unintended addition, removal or signature change fails until it is deliberately re-recorded.
- **Cross-platform determinism witnesses.** Committed golden NDJSON traces, a chain-hash golden and a SHA-256 digest
  manifest run **unchanged** on every OS, to prove the canonical output is byte-identical, not just that the tests
  pass.
- **Consumer scenarios.** The public API is driven the way a production consumer drives it, over an invented domain
  (never a real consumer's types; ADR-0001): the optimistic-concurrency loop of a command handler, a catch-up
  subscription, startup from a snapshot, time-travel, schema evolution, forward compatibility, durability across a
  restart, the right to be forgotten, and full-stack wiring (`tests/Metatron.Tests/Scenarios/`). The samples,
  `samples/Quickstart` included, run with `scripts/run-samples.*`.

## Tiers and commands

| Tier | What runs | When | Command |
| --- | --- | --- | --- |
| Fast, affected | the fast tests (not `Property`, `Stress`, `FailClosed` or `CrossProcess`) of the test projects a change can reach | every commit (the commit hook) | `scripts/test-affected.*` |
| Fast, whole solution | the same fast set, across every test project | on demand | `scripts/test.*` |
| Full | everything except `Stress`, `FailClosed` and `Release`: property, architecture, cross-process and golden tests included | every push | `scripts/test-full.*` (the suite alone); `scripts/check.*` runs the format check and the build first |
| Soak | `Category=Stress` | on demand | `scripts/soak.*` |
| Slow | `Category=Release`: the tests measured too slow for the suite | at a release | `dotnet test Metatron.slnx -c Release --filter Category=Release` |
| Fail-closed key store | `Category=FailClosed`, in a process of its own | on demand, on Linux | see `CONTRIBUTING.md` |
| Mutation | Stryker.NET | on demand | `scripts/mutation.*` |
| Trim and AOT | a trimmed single-file publish and a NativeAOT publish of `tests/Metatron.TrimConsumer`, then a run of each | on demand | `scripts/verify-trim.*`, `scripts/verify-aot.*` |
| Cross-platform | the full suite, with the real OS key providers | on each OS | `scripts/test-full.*` on Windows, macOS and Linux |

## Static analysis at build time (not tests)

- **Banned APIs** (`src/Metatron/BannedSymbols.txt`, through BannedApiAnalyzers) make the determinism and purity rules
  build errors: no `Guid.NewGuid`, `Random`, wall clock, `Stopwatch`, `System.IO`, `Console`, `Environment` or
  `HttpClient` in the core. **Architecture tests** (NetArchTest) enforce the dependency boundaries.
- **Trim and AOT analyzers.** The four packable projects set `IsAotCompatible` (the two libraries also set
  `IsTrimmable` explicitly), so IL2xxx and IL3xxx warnings are build errors, because warnings are errors. The one open
  reflective seam, `EventSerializer`'s payload path over consumer types, is marked `[RequiresUnreferencedCode]` and
  `[RequiresDynamicCode]`. The libraries leave `PublishAot` off, because a class library is never AOT-published; the
  consumer's application is. `scripts/verify-aot.*` proves a NativeAOT consumer works.

## Cross-platform runs

Run `scripts/test-full.*`, `scripts/verify-trim.*` and the determinism goldens on Windows, macOS and Linux, and record
each OS's result and the digest manifest. The OS key-provider success paths (DPAPI, Keychain, libsecret) run only on
their own OS; together they complete the key-provider checks. On a headless machine with no Secret Service or keyring
daemon, the Secret Service tests skip and say why; such a machine uses `UnprotectedFileKeyProvider`, the documented
headless option.
