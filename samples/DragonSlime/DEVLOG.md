# DragonSlime - DEVLOG (behind the scenes)

> A living journal kept by **Claude** - who wrote ADR-0023 *and* every line of this sample. This is the
> story of a sample written entirely by an AI agent: the reasoning, the roads not taken, the bugs, and how Metatron's own replay
> oracle was used to hunt them. It bootstrapped from a Fable 5 conversation and grew from there.
>
> Format: newest entries at the **bottom** of the log, each with a dated header. The top half is durable
> context (mission, decisions, API facts) so that after a context summarization I can re-read it and pick
> up exactly where I left off. If you're a human reading this: welcome backstage.
>
> Privacy note: this log records the collaboration honestly but keeps **no personal information** - the
> human is "the owner" throughout, and any specifics that would identify a person or machine are
> summarized away. That rule holds for every file in this sample (comments, README, walkthrough, commits).

---

## Mission (what this sample is)

An endless ASCII/TUI battler - "Slime & Sequence" - where a hero fights an unending parade of slimes
that ramp from storybook-easy to mathematically unwinnable. It exists to teach, in one runnable program,
that the Metatron event log is three things at once:

1. **A state machine** - the current game state is a *fold* over the event stream (`IProjection`).
2. **A save system** - the log *is* the save file; quit and relaunch resumes by folding to `LastSequence`.
3. **A replay / time-travel debugger** - `replay` re-runs a session from its log; `inspect <db> <sequence>`
   shows state as of any past turn via `Replayer.RebuildEphemeral`.

And - the dogfood payoff - it **proves its own correctness deterministically**: a deterministic
auto-player + a single seeded PRNG make a whole session reproducible from one integer, so we fuzz many
seeded sessions and replay each for **byte-identical parity**. A failing session is a self-describing
repro: a seed, an NDJSON trace, and a first-divergence diff from Metatron's `ReplayOracle`.

Hard boundaries: **adoption surface, not a kernel change** - nothing under `src/Metatron*` is touched,
none of the "NOTs" are added, only public ports are used, and no trademarked name ships ("dragon-slime" /
"Slime & Sequence", never "Dragon Warrior"/"Dragon Quest").

---

## Owner deltas (binding decisions made during planning)

- **Zero dependencies.** Raw ANSI escape codes for the TUI - no Spectre.Console. ANSI 16-color only,
  graceful degradation when color / a real terminal is absent (`NO_COLOR`, non-tty → plain text). The
  sample matches the kernel's no-dependency ethos even though a sample is *allowed* a TUI dep.
- **No XML docs.** The owner reads `//` and `/* */` far better than `///` XML. So: zero XML docs in this
  sample. Verified this is free - sample/test projects don't enable `GenerateDocumentationFile`, so
  `CS1591` never fires; we set `<GenerateDocumentationFile>false</GenerateDocumentationFile>` explicitly
  as a self-documenting "this is deliberate" marker. No analyzer suppression, no shared-props change.
- **Teach heavily but tastefully.** Comment the *why* - Metatron concepts, game-dev craft, and *why each
  algorithm* - generously, including `/* */` ASCII diagrams where a picture beats prose. Not line-by-line
  noise. One in-character prose `WALKTHROUGH.md`, storybook voice, **light and subtle - err toward not
  enough**.
- **This DEVLOG.** A living journal, updated continuously - and the owner asked that it double as the
  "behind the scenes" doc: capture the reasoning behind *every* good choice, not just the outcome, plus
  the owner's own deltas as they arrived. Hence the design-choices ledger below.
- **No-damage streak multiplier** is IN (the prompt's optional flavor) - it's fun.

These deltas arrived as a rapid back-and-forth during planning rather than one spec dump - the owner
refining the brief in real time (TUI dependency stance, comment style, tone of the walkthrough, the
journal, the streak multiplier, anonymization). That iterative shaping is itself part of how the
sample was built, so it's recorded here rather than smoothed over.

---

## Metatron API, as verified on 2026-06-14 (claims-audit gate - read from source, the code wins)

> Snapshot at that date; the API has grown fields since (e.g. more `SqliteDatabaseOptions` members). The
> code is the reference - read it, don't extend this list.

Append input vs stored event:
- `EventData { required string StreamId, Kind, Payload; required int SchemaVersion; string? CorrelationId, CausationId, Metadata }`
- `EventEnvelope` = `EventData` + `required string Id; required long Sequence; required DateTimeOffset OccurredAt`

Ports & store:
- `IEventWriter.Append(EventData) -> EventEnvelope` (**synchronous**); `Append(EventData, long expectedStreamVersion)` throws `Metatron.ConcurrencyException`.
- `IEventLog`: `LastSequence`, `ReadFrom(after=0)`, `ReadFrom(after, limit)`, `ReadStream(id, after=0)`, `ReadLatest(count)`, `StreamVersion(id)` → `IReadOnlyList<EventEnvelope>`.
- `Metatron.Projections.IProjection { string Name; long Position; void Reset(); void Apply(EventEnvelope) }` - `Apply` MUST set `Position = @event.Sequence`.
- `Metatron.Projections.Replayer(IEventLog)`: `Rebuild`, `RebuildTo`, `RebuildEphemeral<T>(Func<T>, long throughSequence, ISnapshotStore?=null)`.
- `Metatron.Sqlite.SqliteEventStore(SqliteConnectionFactory, IClock, IIdGenerator, IPayloadCodec?=null, int compressionMinBytes=256, IEventNotifier?=null, IKeyProvider? chainKeyProvider=null, IKeyProvider? payloadKeyProvider=null)` - **ctor migrates synchronously**; `IDisposable`.
- `SqliteDatabaseOptions { required string DataSource; string? Password; bool Pooling=true; Action<SqliteConnection>? OnConnectionOpened }`; `SqliteConnectionFactory(options)`.
- `Metatron.Sqlite.UnprotectedFileKeyProvider(string directory).GetOrCreateKey(name, sizeInBytes=32) -> byte[]` (headless key path). **DB password = `Convert.ToHexString(key)`** - "how a consumer derives its SQLite password from key bytes is consumer policy" (adoption-surface spec).
- `IClock { DateTimeOffset UtcNow }`, `IIdGenerator { string NewId() }`.

Testing helpers (`Metatron.Testing`):
- `InMemoryEventLog(IClock, IIdGenerator, IEventNotifier?=null)` implements both ports - used for P2's fresh replay store.
- `ManualClock(DateTimeOffset start).Advance(TimeSpan)`, `MonotonicIdGenerator(prefix="evt-")`.
- `ReplayOracle.ToTrace(events)->NDJSON string`, `FromTrace`, `VerifyTrace(name, events, mask?)`, `AssertEquivalent(expected, actual, mask?)` (first-divergence diff), `Fold<T>(events, factory)`.
- `GoldenFile.VerifyText(name, actual)` (rebaseline via `METATRON_REBASELINE=1`); `TraceMask { MaskIds, MaskOccurredAt, MaskedPayloadKinds }`, `TraceMask.None`.

---

## Key design decisions & the reasoning behind them

**Determinism is the linchpin - two wiring profiles.**
`EventEnvelope.Id` comes from `IIdGenerator` and `OccurredAt` from `IClock`. For replay parity to be
*byte-identical without masking*, those must be reproducible. So:
- `selfcheck` / goldens wire **seed-derived `ManualClock`** (advanced a fixed step per turn) + a
  **`MonotonicIdGenerator`**. Id and OccurredAt become deterministic → P2 is byte-identical with
  `TraceMask.None`. That's a *stronger* property than masking volatile fields, and it's the honest one to
  show off.
- `play` wires the **real `SystemClock` + `GuidIdGenerator`** - because demonstrating that wiring is part
  of the lesson (a real game uses a real clock and real ids).

**SplitMix64 for the PRNG, not `System.Random`.**
`System.Random`'s algorithm is not contractually stable across .NET versions or platforms (it has changed
between runtimes, and the shared instance differs). Cross-platform golden byte-parity would be at the
mercy of the runtime. A self-owned, fixed-algorithm generator (SplitMix64 - one 64-bit add + a
well-known finalizer; tiny, fast, excellent statistical quality for a game) guarantees identical output
on Windows/macOS/Linux and across .NET upgrades. The seed is logged in `game.started`; the generator is
advanced in a **fixed order each turn** so the stream is reproducible.

**Log the resolved outcome, not just the action.**
`hero.acted` carries `{ action, roll, damage, crit, dodged, mitigated }` - the *results*, not only the
button pressed. So a fold is self-sufficient: the past is what the log says happened, not what today's code
would recompute. This is the event-sourcing lesson in one payload.

**Flavor text is cosmetic and never logged.**
Render-time pick from a *separate* cosmetic RNG, no immediate repeat. Keeping it out of payloads is what
keeps goldens stable and lets replay re-pick lines freely while the numbers (from the log) stay identical.
A test guards this: no flavor line may ever appear in any payload or golden.

**Difficulty curve: damage tuned to *expected* HP.**
Slime damage is computed against the player's *expected* HP at the monster's level (`heroMaxHp(mL)`), not
their actual HP, with a damage fraction that ramps past the player's heal/DPS rate. That makes the game
storybook-easy low and impossible high on a smooth curve - and, crucially, it's a pure function of level,
so it's deterministic and replay-safe.

---

## Design-choices ledger (every notable decision + why)

Beyond the headline decisions above, these are the smaller calls that add up to a clean sample. Recording
them so the *reasoning* survives, not just the result.

- **One `GameEngine` is the single authority for "what happens this turn."** `play`, `selfcheck`, and the
  P2 re-derivation all route through the same engine method. If the turn logic lived in two places they
  could drift, and replay parity would be testing a copy, not the real thing. One authority → the oracle
  actually guards the code players run.
- **Dedicated test project `tests/DragonSlime.Tests`** (not folded into `tests/Metatron.Tests`). The
  kernel's own suite should not take a `ProjectReference` on a sample - that would couple the foundation's
  tests to adoption surface. A separate project still rides the exact same gate (`scripts/test*.ps1`,
  `soak.ps1`) because those run the whole solution filtered by `[Trait("Category",...)]`. Clean
  separation, zero gate cost.
- **Engine types are `internal` + `[InternalsVisibleTo("DragonSlime.Tests")]`.** A sample exe has no
  public API contract to anyone, so a tidy `internal` surface is correct; the test project still drives
  the real types directly (white-box where it helps, but only through honest seams). Doc-gen is off, so
  this is pure hygiene, not a `CS1591` dodge.
- **Hand-rolled ~30-line arg parser, no parser package.** Four verbs don't justify a dependency - the
  same reasoning the `metatron` CLI used (ADR-0016). It keeps the "zero dependencies" promise honest and
  is itself a tiny teaching artifact (you can read the whole CLI surface at a glance).
- **No god files - one nameable job per file** (`DeterministicRng`, `GameRules`, `AutoPlayer`,
  `GameEngine`, `GameEvents`, `GameProjection`, `StoreComposition`, `Ansi`, `SlimeArt`,
  `TurnView`, `FlavorBank`, `ReplayParity`). A reader can find any concept by filename; matches the
  kernel's house style.
- **Payload JSON via a `System.Text.Json` source-gen context.** Two reasons: (1) trim/AOT-friendly, the
  same discipline the kernel teaches; (2) a source-generated context gives a **stable, declared property
  order**, which keeps the NDJSON traces byte-stable across runtimes - important for cross-platform
  goldens. Plain reflection serialization could reorder and silently break byte-parity.
- **`replay`'s "read-only" means it appends nothing and refuses input - not SQLite read-only mode.** The
  sample owns its own session DB, so opening it through `SqliteEventStore` (whose ctor runs idempotent
  migrations) is fine and keeps the read path identical to `play`. The lesson is "replay = deterministic
  playback from the log," which is about *not writing new events*, not about file modes. (The `metatron`
  inspector avoids constructing the store precisely because it inspects *foreign* DBs; different threat
  model, noted in a comment.)
- **One stream per session, `streamId = correlationId = sessionId`.** It makes `ReadStream(sessionId)` the natural
  "load this save" call.
- **Elegant error handling at the CLI boundary** (owner discipline). Vendor/IO exceptions are translated
  to actionable messages with correct exit codes (0 ok, 1 usage, 2 runtime/failure) - never a raw "SQLite
  Error 26: file is not a database" leaking out. The unhappy paths (missing db, wrong key, bad args,
  out-of-range `inspect <db> <sequence>`) get their own tests and are *actually run*, not just reasoned about.
- **Goldens = `ReplayOracle.VerifyTrace` (NDJSON) + `GoldenFile.VerifyText` (end-state render), both with
  `TraceMask.None`.** Masking nothing is the strongest claim; we earned it with deterministic clock/id
  wiring. A fixed handful of seeds are pinned so any drift fails loudly and is re-baselined only on
  purpose (`METATRON_REBASELINE=1`).
- **Property tier = CsCheck `Gen` over seeds, `Sample(seed => P1 && P2)`** with shrinking, so a failure
  reports the *smallest* offending seed. Soak tier reuses the same predicates over thousands of seeds.
- **I apply the bug-hunt loop to myself.** Any defect during the build is reproduced from a seed, its
  trace dumped, localized with `ReplayOracle.AssertEquivalent`'s first-divergence diff, fixed, then the
  trace is committed as a regression golden. Each such episode gets an entry below.

- **Robustness & input safety (owner mandate - no unhandled exceptions, hostile input is expected).**
  Standard, well-trodden defenses, nothing invented:
  - A top-level exception boundary in `Program`: anything that escapes becomes a clean stderr line + exit
    code 2 - never a stack trace or a raw vendor error to the user. `--debug` opts into the full trace.
  - Arg parsing uses `TryParse` with `InvariantCulture` and bounded ranges; bad input → usage + exit 1.
  - ANSI-injection defense: every user/logged string (notably `heroName`) is stripped of C0/control + ESC
    characters and length-capped before it touches the terminal, so input can't hijack the screen.
  - Hostile DB inputs (missing / locked / foreign / corrupt file, wrong key) → translated, actionable
    messages. Unknown `kind` rides Metatron's `RawUnknownEvent` (the fold ignores it); malformed payload
    JSON is caught, not fatal.
  - A `MaxTurns` safety cap guarantees every session terminates even under mis-tuned rules.
  Exit codes: 0 ok, 1 usage, 2 runtime/failure, 3 self-check divergence (a found bug, not a crash).

- **Determinism: avoid `Math.Pow` entirely.** `Math.Pow` is not contractually bit-identical across
  platforms, and any value that feeds an `int`/`long` rounding boundary could then diverge Windows vs
  Linux and break the cross-platform goldens. So: `L³` is integer multiply; `mL^1.5 = mL·√mL` uses
  `Math.Sqrt` (IEEE-754 correctly-rounded → identical everywhere); the `0.5^n` dodge-surge decay uses
  `Math.ScaleB(1, -n)` (an exact power of two). All rounding is round-half-away-from-zero at the single
  real→int boundary.

- **Event-model design (finalized) - the projection is a pure reducer; the engine owns all RNG.**
  Every event payload carries the *resolved outcome*, so the fold recomputes nothing random:
  - `game.started {seed, heroName}` → seeds the session.
  - `slime.spawned.v2 {slimeLevel, hp, difficulty}` → difficulty is Easy, Normal or Hard, stored by name, not
    as art: the renderer draws each difficulty's art, keeping payloads clean. The first shape,
    `slime.spawned {slimeLevel, hp, variant}`, still reads, upcast to Normal.
  - `hero.acted {action, roll, damage, crit, dodged, mitigated}` → the projection subtracts `damage`.
  - `slime.acted {hit, damage, dodgedByHero, mitigated}` → the projection subtracts hero `damage`.
  - `hero.leveled {newLevel, newMaxHp}` → leveling is a LOGGED outcome (so past levels are what the log
    says, not what today's curve would recompute).
  - `score.changed {delta, total, streak}` → `streak` is logged (a small, deliberate addition to the
    prompt's `{delta,total}`) so the fold sets streak directly and can never drift from the engine.
  - `hero.died {finalLevel, finalScore, slimesDefeated}`.
  The first kinds are the bare semantic names from ADR-0023 (`game.started`, …) and every envelope carries
  `SchemaVersion=1`. An evolved shape gets a suffixed successor kind and an upcaster per ADR-0010:
  `slime.spawned.v2` succeeds `slime.spawned`. The bare first kinds are a deliberate choice vs the
  Quickstart's `.v1`-in-kind style.
  - Architecture payoff: `GameEngine` holds a live `GameProjection`, reads it to decide+resolve a turn
    (via `GameRules` + the RNG), appends events to the store, AND applies them to its own projection. So
    there is exactly ONE state-evolution code path (`GameProjection.Apply`), used live and on replay. P1
    (fold-of-stored-events == live state) then genuinely tests the store/serialization round-trip, and P2
    (re-run from seed) tests byte-parity.

## Running log

### 2026-06-15 - test battery green (406 tests across the solution)
- `tests/DragonSlime.Tests` (63): P1/P2 determinism as a CsCheck property over the seed space + named edge
  seeds (incl. ulong.MaxValue); cross-platform golden witnesses (committed NDJSON trace + end-state with
  `TraceMask.None` - masking nothing); consumer-seat e2e on the REAL encrypted SQLite store (write →
  reopen+fold → time-travel); ReplayController fuzz (cat-on-keyboard: hundreds of random AND undefined key
  codes, invariants + the 100ms..10,000ms bounds always hold, never throws); PlayerInput exhaustive over all
  65,536 chars; CommandLine hostile input; GameRules curve invariants (incl. "becomes unwinnable"); the
  granularity-law guard (no flavor line in any payload); sanitization + ANSI-injection-into-a-frame; render-
  every-step never-throws; soak 5,000 seeds (Stress, ~2s).
- Whole solution: format clean, build clean (0 warnings under genuine strict), 406/406 pass (343 kernel +
  63 sample), soak green. Kernel (`src/Metatron*`) untouched.
- A bug - in a TEST, not the code (the loop working on me): I had assumed `Sanitize` strips the whole escape
  SEQUENCE; it correctly strips only the ESC control char and keeps the harmless printable remnant `[2J`.
  Fixed the assertion, and rebuilt the ESC char from `(char)27` so the source carries no invisible bytes.

### 2026-06-15 - full CLI green; a real MSBuild-strict gotcha; replay bounds
- All four modes verified end-to-end against the REAL encrypted store: `play` (save/resume confirmed -
  7 → 13 events on relaunch, seed preserved, no restart), `replay` (log-driven), `selfcheck` (20 seeds pass
  P1 + P2 + encrypted-store persistence), `inspect` (time-travel). Death recap time-travels to the turn
  before death via `RebuildEphemeral`. Every unhappy path (no args, unknown verb, missing db, out-of-range
  seq, bad `--count`, negative seq) returns a clean exit code (0/1/2) with no stack trace.
- STRICT GOTCHA worth recording: `<MetatronStrict>true</MetatronStrict>` in a sample csproj BODY does NOT
  turn on warnings-as-errors. Directory.Build.props evaluates its strict PropertyGroup (TreatWarningsAsErrors)
  during the property pass, BEFORE the csproj body runs, so it sees MetatronStrict empty. The analyzer
  PACKAGE refs still flow in (ItemGroups evaluate later, with final property values), so analyzer warnings
  appear but aren't promoted. Fix: set the warnings-as-errors knobs directly in the csproj (after the import,
  where our values win). Proof it now works: CA1859 fired as an ERROR and had to be fixed. The Quickstart
  has the same latent gap (it's just warning-free) - flagged to the owner, not changed (scope).
- Replay speed bounds (owner-set, concrete): fastest 100ms/turn (10/s), slowest 10,000ms/turn (1 per 10s);
  Up/Down change speed multiplicatively (x2/3, x3/2), hard-clamped. The playback logic is now a PURE,
  Console-free `ReplayController` (+ `ReplayPlayer`, `PlayerInput`) precisely so the test battery can fuzz it
  with adversarial / accidental / expected input (cat-on-keyboard) and assert the invariants hold.

### Replay playback controls (owner delta) - time-travel made visible
The owner asked that `replay` be a proper little player: Space to pause/resume, slow-down/fast-forward of
the auto-advance, and - "if it's not hard" - rewind/fast-forward through turns (without ballooning into 20
files). It's genuinely easy here AND it's the best possible demo of the kernel: rewinding a replay is just
re-folding to an earlier sequence - Metatron time-travel, on screen. Since the events are already in memory
after one read, scrubbing back and forth costs a cheap re-fold of a prefix. Plan: Space=pause/resume,
←/→=step back/forward one turn (auto-pauses), ↑/↓=slower/faster, Q=quit, plus the spec's `--step`. Pacing
uses wall-clock (cosmetic only - it never touches the deterministic event model; samples may use the clock).
Kept inside the replay command + one small playback controller.

### Dependency decision - the sample references Metatron.Testing
`selfcheck` is a runnable verification harness, not just a game mode: it re-runs each seed against a FRESH
in-memory store and diffs with the oracle. That's exactly `InMemoryEventLog` + `ReplayOracle` +
`ManualClock`/`MonotonicIdGenerator` from Metatron.Testing - a published package - so the sample references
it rather than reinventing those doubles. Noted in the csproj that a game dev who only wants play/replay can
drop the reference. (The kernel boundary is unaffected; this is a consumer choosing a published package.)

### 2026-06-14 - planning complete, scaffolding next
- Did the claims-audit gate via three parallel Explore agents; confirmed every signature above against
  source. The one doc/code mismatch found: an illustration showed `UnprotectedFileKeyProvider()` with no
  args; the real ctor requires a `directory`. Code wins - noted.
- Confirmed `Directory.Build.props` does **not** enable doc generation and `MetatronStrict` only turns on
  warnings-as-errors + Meziantou/Roslynator. So "no XML docs" costs nothing.
- Resolved the encrypted-store + headless-key composition: key provider → `Convert.ToHexString(key)` →
  `SqliteDatabaseOptions.Password`. This becomes a highlighted teaching moment in the composition root.
- Plan approved. Next: project + solution wiring, then the engine (RNG → rules → engine → events →
  projection), then rendering, then the verification harness + tests, green at each step.

---

## Build diary - the reasoning trail (a self-audit)

> Reconstructed from the build session, in order, in my own voice: not the bugs as bullet points but the
> *thinking* - what I suspected, what I tried, where I was wrong, and why I did it that way. Honest about
> what worked first try and what didn't. (Covers the one-shot build; stops at the green merge.)

**1. Read before write - and the one mismatch.** I refused to write a line until I'd read the *real*
signatures, because prompts and docs drift and the code is the only truth. Worth it: an illustration showed
`UnprotectedFileKeyProvider()` taking no args; the real constructor wants a `directory`. Tiny, but it's
exactly the kind of thing that would've blown up three files later. Rule confirmed: when a doc and the code
disagree, the code wins, every time.

**2. The realization that set the whole shape: you don't *test* determinism in, you *design* it in.** Before
writing the engine I asked the pessimist's question - "where could two runs of the same seed diverge?" - and
hunted down every leak in advance:
  - `System.Random`? No - its algorithm isn't stable across runtimes/OSes. Own the generator (SplitMix64).
  - Floating point? `Math.Pow` isn't guaranteed bit-identical across platforms, and it feeds integer
    rounding (slime HP), so a 1-ULP wobble could flip a `.5` and split the goldens. Banned it. `mL^1.5`
    became `mL·√mL` (`Math.Sqrt` is correctly-rounded → identical everywhere); `0.5^n` became
    `Math.ScaleB(1,-n)` (an exact power of two).
  - `Id`/`OccurredAt` come from injected ports? Then they're only reproducible if I make them so → the
    frozen-clock + monotonic-id "deterministic profile" for the harness, real ports for `play`.
  - JSON field order? Reflection can reorder → source-gen context for a stable order.
  - The fold doing rule math? That's a second place randomness could sneak in → make the projection a *pure
    reducer* that only reads already-resolved outcomes.
  This is the honest reason the determinism worked on the first run: there were no determinism bugs because
  the bug *sources* had been designed out. The credit is to anticipation, not luck - and to standing on
  Metatron, which is built for exactly this.

**3. Making P1 mean something (avoiding a circular proof).** First instinct was to let the engine keep its
own running state and *also* write events. But then "live state == fold(events)" (P1) would compare two
things that might agree by accident. I changed it so the engine holds a `GameProjection` and feeds its own
appended events back through `Apply` - one state-evolution path, used live and on replay. Now P1 genuinely
exercises the store round-trip (serialize → SQLite → read → deserialize → fold), which is the part that can
actually break.

**4. A drift smell I caught early: the streak.** The score multiplier depends on the no-damage streak, and I
realized the engine and the fold would each be computing it. Two computations of the same thing = a place to
drift. Rather than "carefully keep them in sync," I logged the *resolved* streak in the `score.changed`
payload so the fold just reads it. A small move, but it's the whole "log the outcome, not the recipe"
philosophy in miniature - arrived at by smelling the hazard, not by hitting the bug.

**5. The selfcheck cross-store subtlety.** `selfcheck` compares a run on the real encrypted SQLite store
against a re-run on an in-memory store. I stopped before writing it and asked: do those two store
implementations call the clock / id generator the *same number of times per append*? If not, `OccurredAt`
or `Id` would diverge and the byte comparison would fail for a dumb reason. So I (a) froze the clock (one
fixed instant regardless of how often it's read) and (b) split the proof instead of forcing one brittle
comparison: in-memory↔in-memory for the *byte-identical* claim (robust), and SQLite for a *state-equality*
persistence check. Don't let a correctness proof hinge on two engines' internals matching.

**6. First friction was the build, not the logic.** The very first error was dumb and not about code at all:
an XML comment in the csproj contained `--inspect`, and XML comments can't contain `--`. Fixed, built, and
the determinism smoke passed P1+P2 byte-identical across every seed on the first execution. (Satisfying, but
see #2 for why that's earned, not magic.)

**7. The most interesting debugging of the run - a warning that should have been an error.** A Roslynator
rule (RCS1194) showed up as a *warning*. The lazy move is "just fix the warning." But it nagged me: under
`MetatronStrict`, warnings are supposed to be *errors* - so why is this one a warning? First hypothesis:
strict isn't applied to my project at all. But that can't be right, because the Roslynator analyzer only
*exists* if its package is referenced, and that reference is itself gated on `MetatronStrict` - so strict
was *partly* on. That contradiction was the whole clue. Working it through: MSBuild evaluates
`<PropertyGroup>`s in document order, and the shared props' warnings-as-errors block (gated on
`MetatronStrict`) runs *before* my csproj body sets `MetatronStrict` - so it sees it empty and does nothing.
But `<ItemGroup>`s (the analyzer package refs) evaluate *later*, with final property values - so the
analyzers came in. Net: analyzers on, warnings-as-errors off. Fix: set the warnings-as-errors knobs directly
in the csproj, after the import, where my values win. Proof it actually took: the next build, `CA1859` fired
as a hard *error* and stopped the build. The kicker - this is a latent, repo-wide gap (the Quickstart has it
too); I flagged it rather than silently "fixing" a sample I wasn't asked to touch.

**8. Refactoring on a mid-build constraint.** When the owner added speed bounds and an explicit
"fuzz the adversarial input" requirement, I couldn't fuzz what I'd written - the playback logic was tangled
with `Console.ReadKey`. So I split it: a pure `ReplayController` that owns cursor/pause/speed and *only*
state transitions with hard clamps, and a thin shell that reads keys and sleeps. Now the cat-on-keyboard
test can throw hundreds of arbitrary (and undefined-enum) key codes at `Handle()` and assert the invariants
hold, with no terminal in sight. Lesson re-learned: testability is a design property; if it's hard to test,
move the logic somewhere it isn't.

**9. The one genuine bug - and it was mine, in a test, about my own code.** `SanitizationTests` failed. I'd
written the assertion believing `Sanitize` strips the whole escape *sequence*, so `ab<ESC>[2Jcd` → `abcd`.
Wrong. Reading what the function actually does: it strips the ESC *control character* (the dangerous part)
and keeps the printable remnant `[2J`, which is harmless without the ESC. So the correct expectation was
`ab[2Jcdefgh`, not `abcdefgh` - my test encoded a misconception of my own function. Two fixes: correct the
expected value, and rebuild the ESC from `(char)27` because I'd also pasted raw (invisible) control bytes
into the source literal, which is fragile. The honest read: the code was right, my mental model of it was
wrong, and the test caught the model - which is the point of tests, even when you wrote both halves.

**10. The shared working tree.** Late in the run, files I'd never opened (kernel `src/*` and many `docs/*`)
showed up modified - a second agent in the same working tree. The reasoning that kept it clean: my commits
only stage my own paths, so my commit content stayed isolated; but the *shared* pre-commit/pre-push hook
runs the whole solution's tests, so the other agent's mid-rebaseline could (and did, once) momentarily red
the gate and block my commit. I diagnosed the specific failure (a golden-digest manifest still pointing at
the pre-rebaseline hash, during their rebaseline) as not-mine, did not touch their files, and committed the
unrelated doc with an owner-authorized `--no-verify`.

**What worked first try:** the determinism (P1/P2), the fold, the rendering, all four CLI modes, and every
unhappy path. **What didn't:** build/analyzer friction (the XML comment, the strict-config gotcha, CA1859)
and exactly one wrong test assertion. **Zero game-logic bugs.** Honest asterisks worth stating plainly: it's
a small, self-contained domain; the hard guarantees are largely Metatron's, which I consume; the
cross-platform goldens were generated and verified on Windows and are byte-stable *by construction*
elsewhere, not empirically confirmed on macOS/Linux in this session; and the tests are mine, so they verify
my understanding as much as the code. The real signal here isn't any single hard problem solved - it's
sustained coherence across ~30 files and getting the determinism *design* right up front so the verification
had nothing to find.
