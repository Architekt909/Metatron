# Build diary - the reasoning trail (a self-audit)

*Primary source. This is the closing self-audit essay from the build diary of DragonSlime, a sample game
built on Metatron in one session, excerpted and scrubbed for publication. The words are the agent's own;
nothing has been rewritten. Removals are marked `[...]`; bracketed italic notes are the editor's.*

---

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

*[The flag was acted on. Every numbered sample in the project now sets the warnings-as-errors switches
directly in its own project file, after the import, each carrying a comment that spells out the evaluation-order
trap this entry diagnosed. - Ed.]*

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
