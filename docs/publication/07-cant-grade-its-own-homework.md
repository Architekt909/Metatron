# A model can't grade its own homework

*Primary source, assembled. This is the round-4 cross-model audit of Metatron, stitched from three
agent-authored documents: the machine-facing findings registry, the plain-English owner briefing, and the
DEVLOG arc written in the kernel's own first-person voice. Every paragraph below is the agent's own
wording; passages were selected and ordered, not rewritten. Removals are marked `[...]`; bracketed italic
notes are the editor's, including the joins between sections. Names of projects that are not being
open-sourced have been replaced with neutral descriptors.*

---

## I. The round, in the kernel's own voice

*(from the DEVLOG, Arc 32 - "The sixth reader")*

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
the external lanes that Fable's own lane never raised.** Most of it ships as **v0.39.0**, with two stragglers in **0.39.1** and **0.39.2**.

*[The arc said "all of it ships as v0.39.0". It was written before the two follow-on releases landed: the
libsecret key-mint fix shipped in 0.39.1 and the ASCII key-scope fix in 0.39.2. The briefing quoted in
section V has the three-version split right. - Ed.]*

The registry is
`cross-model-findings-r4.md`; the file-provider key-mint race lands as **ADR-0079** (atomic cross-process
first-mint), superseding the round-1 M-51/M-52 "File.Move is correct" conclusion - its libsecret twin followed
in 0.39.1, once a live Secret Service was available to test against.

*[The arc said the twin was "parked until there is a live Secret Service box to test against". It was
unparked: `CrossProcessMintLock` shipped in 0.39.1, verified against a real keyring. - Ed.]*

Every fix is regression-tested through the public
surface; the migration race was proven by reverting the fix and watching the test fail, then restoring it; the
two memory-ordering / structural races (the notifier read-ordering window, the re-key `.rekey.bak` crash window)
are corrections whose exact interleavings are not black-box reproducible, so their tests guard the contract while
the fix removes the window by construction - noted, not papered over.

---

## II. The method, from the machine-facing registry

*[The arc above is the story. The registry below is the record it was written from - the file the agent keeps
for machines, not for readers. Its opening block states the engine, the method, and the headline. - Ed.]*

*(from the round-4 consolidated findings registry)*

> **Engine - a hybrid, six-model round (Fable in-session + five external lanes).** Round 4's headline lens is
> **Fable 5 at xhigh reasoning**, run as 22 in-session persona reviewers over HEAD `bc6f618` / v0.38.0 - the first
> time a Fable-class model has reviewed this codebase (rounds 1–3 used Opus 4.8 for the Claude lane). Alongside it,
> five external model families reviewed the same frozen HEAD: **GPT-5.5 (xhigh)** and **GPT-5.6 Sol (max)** - the
> latter released the same week - from OpenAI, **Gemini 3.1 Pro (High)** from Google, **DeepSeek-v4-pro**, and
> **grok-4.5** from xAI. That is **six models across five labs, 22 adversarial personas each**. Five lanes
> completed all 22 personas; grok's agentic loop stalled on 10 of its cells (announced a plan, then produced no
> review), so it landed **12/22 substantive** - a partial sixth lane. **MEASURED total: 122 substantive reviews**
> (Fable 22 + GPT-5.5 22 + GPT-5.6 22 + Gemini 22 + DeepSeek 22 + grok 12; 132 cells attempted). The point of the
> round was two-fold: (1) get Fable's independent reading, and (2) restore cross-MODEL corroboration so a stronger
> single finder is checked against genuinely different minds - the only corroboration that counts.
>
> **Method - two-stage refute-by-default, because a finder cannot grade its own work.** Fable produced 161 raw
> findings across 22 personas; these collapsed to **29 distinct high-severity clusters**. Each cluster was then
> verified twice, independently: once by a **Fable CLI** pass and once by an **Opus** pass, each reading the
> actual code at HEAD and trying to REFUTE. Fable confirmed **29/29 of its own** findings (a 100% self-confirm
> rate - self-judging bias, not signal); Opus independently agreed the code *claims* were accurate but split the
> *dispositions* differently on two. A third **reconciliation** pass then checked every finding against the ADRs,
> the roadmap's accepted-tradeoffs, and the round-1/2/3 registries, to separate genuinely-new defects from
> already-dispositioned ones. The two load-bearing "a prior round was wrong" items were additionally read by hand.
> **Then the five external lanes were mined for anything Fable's lane MISSED** - the cross-model payoff - and their
> distinct candidates were put through the same refute-by-default verification (see the external-found section).
>
> **Headline:** Fable's own reading gave 29 distinct clusters → **14 genuinely-new bugs**, concentrated entirely on
> the surfaces that post-date round 3 (ledger re-key, project-isolation key scoping, bounded reads) plus **two
> cross-process key-mint races that prior rounds mis-dispositioned** (one marked FALSE in round 3, one trusted as
> the reference-correct pattern in rounds 1–2). **The external lanes then added three more confirmed bugs Fable's
> own lane did not surface - X1, X7, X8 below - all in cross-process / data-loss / total-truncation territory.**
> Everything else reconciled to known-prior, by-design, doc, test-quality, or release-hygiene. This is consistent
> with first-audit exposure of new code, not an implausible defect count - and it is the direct evidence that
> cross-MODEL review beats a single strong finder, however capable.

### The disposition counts

| Disposition | Count |
|-------------|-------|
| **NEW-BUG** (genuine defect, unsanctioned, not covered by a prior round) | 14 |
| **KNOWN-PRIOR** (already dispositioned in rounds 1–3) | 5 |
| **BY-DESIGN** (an ADR/roadmap documents it as an intentional tradeoff) | 3 |
| **DOC** (docs/claim/spec mismatch, not shipped-code behavior) | 3 |
| **TEST-QUALITY** (a test-suite gap, not a shipped-code bug) | 1 |
| **RELEASE-HYGIENE** (pre-public packaging/metadata chore) | 3 |
| **TOTAL DISTINCT CLUSTERS** | **29** |

---

## III. The three the other models caught

*[This is the section the whole argument rests on: three confirmed defects that the strongest single reader in
the room never raised. The registry files them separately from the fourteen, under their own heading. - Ed.]*

*(from the round-4 registry, "NEW-BUG (external-lane-found) - three defects Fable's own lane MISSED")*

> The cross-model payoff. Each was raised by an external lane, NOT by Fable's 22 in-session personas, then put
> through the same refute-by-default verification (read the cited code at HEAD; try to break the claim). All three
> are cross-process / data-loss / total-truncation class - the seam these systems are weakest at - and all three
> are **FIXED, regression-tested, and shipped in v0.39.0**.

**X1. Ledger re-key misclassifies a distinct target as in-place on a case-sensitive filesystem → data loss**
- **Location:** `src/Metatron.Sqlite/SqliteEventStore.cs` (re-key in-place decision) / `DurableFileSystem.cs` (new `SameFile`)
- **Defect:** the "in-place vs distinct target" decision used `string.Equals(source, target, OrdinalIgnoreCase)`,
  folding `…/Log.db` and `…/log.db` onto one file. On a **case-sensitive** filesystem a distinct-target re-key was
  therefore treated as in-place - skipping the anti-clobber guard and `File.Replace`-ing (destroying) an unrelated
  target during what is typically a breach-response re-key. Plain `Ordinal` would over-break a legitimate in-place
  re-key on a **case-insensitive** filesystem where the caller varies path case, so neither string rule is correct.
- **Fix (shipped 0.39.0):** decide by real OS **file identity** - `DurableFileSystem.SameFile`: Ordinal fast path,
  both-exist gate, then `GetFileInformationByHandle` (volume serial + file index) on Windows / `stat(2)` device+inode
  on POSIX (guarded to the verified LP64/Darwin ABIs; conservative "distinct" on any unmapped ABI). Two adaptive
  regression tests: the data-loss branch fires on case-sensitive Linux, the in-place-fold branch on Windows/macOS.

**X7. Schema migration is not cross-process safe - TOCTOU double-applies every migration**
- **Location:** `src/Metatron.Sqlite/SqliteMigrator.cs`
- **Defect:** `Migrate` read `PRAGMA user_version` **once, unlocked**, before its loop. Two processes opening the
  same fresh database both read version 0 and both replayed every migration; the second's plain `CREATE TABLE`
  (no `IF NOT EXISTS`) then threw "table already exists", and the ADR-0025 head-anchor seed hook would double-fire.
  Real consumers ([internal project]'s hook-floor) fan out processes onto one store, so first-open concurrency is a live path.
- **Fix (shipped 0.39.0):** a fast unlocked pre-check for the common already-migrated reopen, then **one migration
  per IMMEDIATE (write-locked) transaction** re-reading `user_version` under the lock; `busy_timeout` makes a
  contender wait rather than fail. Regression: 4 threads / independent connections behind a barrier - **verified to
  fail on the pre-fix code and pass on the fix.**

**X8. `verify` reads a total truncation-to-zero as a clean empty log**
- **Location:** `src/Metatron.Tool/EventReader.cs` (`VerifyHeadOnly`) / `src/Metatron.Tool/Program.cs` (full `verify`)
- **Defect:** **both** verify verbs returned OK for an EMPTIED events table *before* consulting the head anchor -
  `verify --head` via an early "empty ⇒ intact" fast path, and full `verify` via its own `count == 0 ⇒ empty log -
  OK` short-circuit. So the worst possible loss - every row deleted while the ADR-0025 anchor still records
  `head_sequence = N` - read as a healthy empty log (exit 0). A two-headed gap; the anchor remembers events that
  are gone, which is data loss, not emptiness.
- **Fix (shipped 0.39.0):** both paths consult the anchor on an empty table - an anchor remembering a non-zero head
  over an empty log is reported `TailTruncated` (fail closed), while a genuinely-fresh log (no anchor row, or one at
  0) still passes. Regression exercises both verbs.

---

## IV. The two the prior panels got wrong

*[The registry's top two findings are the ones a prior round had already looked at and cleared. Both are the
same shape: two processes reaching for a key that does not exist yet. They are quoted here with the
"Reconciliation" line intact, because that line is where a previous verdict is recorded as having been
wrong. - Ed.]*

*(from the round-4 registry, NEW-BUG #1 and #2)*

**1. Linux libsecret first-mint race - last-writer-wins → orphaned ciphertext**
- **Location:** `src/Metatron.Sqlite/LibsecretKeyProvider.cs:106-113`
- **Defect:** `GetOrCreateKey` mints → stores → re-reads, under a `lock (_gate)` that is **per-process**. Two
  processes racing the first creation are not serialized; process A can re-read *its own* freshly-stored key
  before process B's store lands, so A returns keyA while the Secret Service ends holding keyB. A's data,
  encrypted under keyA, is orphaned once A exits. The code comment claims "both converge on whichever store
  landed last" - true only if both re-reads follow the last store, which the interleaving does not guarantee.
- **Reconciliation:** round 3 marked "libsecret divergent keys" **LIKELY-FALSE** on the reasoning
  "reads back after store → converge." Both verifiers *and a hand read* disprove that. **A prior round's
  refutation was itself wrong.** Same class as the known [internal project] cross-process append fork.

**2. File-provider publish race on Unix - non-atomic no-clobber → lost key**
- **Location:** `src/Metatron.Sqlite/UnprotectedFileKeyProvider.cs:120` (`File.Move(tempPath, path)`)
- **Defect:** the comment claims the rename "fails if the key already exists, so a concurrent creator's key is
  never clobbered (first writer wins)." On Unix, .NET's two-arg `File.Move` is an **LStat-then-`rename(2)`** -
  it checks existence, then renames, and POSIX `rename` **silently replaces** the destination. Two processes
  both pass the `File.Exists` guard, both mint, both `File.Move`; the second silently overwrites the first's
  already-returned key. The `catch (IOException) when (File.Exists)` converge path never fires because no
  exception is thrown. Windows is unaffected (its `File.Move` is atomic-fail-if-exists).
- **Reconciliation:** rounds 1–2 trusted this exact `File.Move` pattern as the **reference-correct** template
  (M-51/M-52); the underlying Unix non-atomicity was never examined. New.

---

## V. What it all was, in plain English

*[The registry has a companion: a plain-English briefing written for a human reader, which opens by telling
that reader they can stop after three points. Those three points are the round's actual argument. - Ed.]*

*(from the round-4 plain-English briefing)*

**Bottom line: fully done and shipped.** Six AI models reviewed the frozen code, it turned up 17 real bugs, all
fixed (regression-test-first) and published - **v0.39.0** for the main batch, **v0.39.1** for the Linux keystore
race, and **v0.39.2** for the last two: the trim/AOT text-normalization edge case (now fails loudly instead of
silently, A.4) and the async-path performance note (measured - it's a rounding error, so left as-is). **Nothing
from round 4 remains open.**

### The three things worth knowing

1. **Six AI models, five companies, 22 reviewer "personas" each - and it's Fable's first look at this code.**
   That's 122 substantive reviews on one frozen snapshot. The lineup: Fable 5, two OpenAI models (GPT-5.5 and the
   week-old GPT-5.6), Google's Gemini 3.1 Pro, DeepSeek, and xAI's grok. grok's agent stalled partway (12 of 22
   [...]), so it counts as a partial sixth lane; the round stands firmly on the rest.

2. **The headline result: three of the bugs were caught by the *other* models, not by Fable.** All three are
   data-loss or corruption class, all in the hardest area (multiple processes touching one store at once): a re-key
   that could destroy an unrelated file on Linux, a first-open race that could double-apply the schema, and a
   `verify` that would call a totally-wiped log "healthy." Fable - the strongest single reader - missed all three.
   That's the entire argument for using *different* models instead of one good one, and it's now proven, not
   asserted. All three are fixed, regression-tested, and shipped.

3. **Fable is a great bug-finder but can't grade its own work.** It surfaced 14 real bugs with sharp, specific
   code citations - but when asked to check its *own* findings it confirmed 100% of them, which is meaningless. An
   independent Opus cross-check plus reconciliation against the design docs are what separated real from noise.
   That "a model can't grade its own homework" lesson is the spine of the DEVLOG entry.

**You can stop reading here.** Everything below is reference - it's all done.

### Reference - what the 17 bugs were, in plain English

**The three the *other* models caught that Fable missed (the cross-model payoff):**
- A ledger re-key could mistake a *different* file for the one it's rewriting (on case-sensitive Linux) and
  destroy it - during what's usually an emergency key rotation.
- Two processes opening a brand-new store at the same instant could both run the schema setup and collide.
- The integrity check would report a log that had every record deleted as a clean "empty, all good" - the worst
  possible loss, read as healthy.

**The key-creation races (real data-loss risk under concurrency):**
- File-based provider (containers/CI): the "atomic" file publish wasn't actually atomic on Linux, so a racing
  writer could silently overwrite the winner's key. **Fixed + shipped.**
- Linux keystore: the same class of race in the OS keystore path. **Fixed + shipped (0.39.1)** - verified on [...].

**The re-key feature (brand new - a cluster of footguns, all fixed):**
- A typo in the source path used to report "re-key succeeded" while creating an empty ledger and leaving the real
  (leaked) one untouched. Now it fails loudly.
- A full copy of the ledger under the *old* password could linger on disk after a re-key. Gone.
- Pointing it at an existing unrelated file could make it say "already done." Now it checks identity first.
- One key-provider setup crashed on the very first write on Windows. Fixed.
- Omitting one optional argument silently downgraded a tamper-proof log to a weaker one. Now it refuses unless you
  explicitly opt in (that opt-in is the one new setting, off by default).

**The inspector tool (all fixed):**
- A round-3 fix was only half-applied: the tool still opened a *corrupt* database in write mode before flagging
  it, risking the very evidence file you pointed it at. Fixed.
- A corrupt compressed record crashed the tool with a raw error instead of a clean message. Fixed.
- `verify` could cry "tampered!" on a perfectly healthy encrypted log if you forgot one flag. Now it hints at the
  missing flag.
- On Windows, exporting to a file could mangle non-English characters. Now pinned to UTF-8.

**A couple more, narrow:** a custom-codec numbering trap (fixed); a text-normalization edge case under trim/AOT
with non-English key names (**fixed in 0.39.2** - now fails loudly, see below); and a notifier shutdown-timing
race that could let teardown run while a callback was still in flight (fixed).

**One performance note, not a bug (measured, left as-is):** the async write path rebuilds its compressor each call
instead of reusing a pooled one. I measured it - building a compressor takes about *a quarter of a microsecond*,
which is nothing next to the actual work of saving an event (a database write plus encryption, thousands of times
longer). So "fixing" it would optimize a rounding error; documented and left alone.

**What got filtered OUT (so you know the count is honest, not inflated):** of Fable's 29 distinct findings, 15
were already known from prior rounds, intentional by design, doc-only wording, a test-coverage gap, or pre-launch
packaging chores - not new bugs. That filtering is why Fable's real-bug count is 14, not 29; the three the other
models found are on top of that.

---

## VI. Notes on the round

*[The registry closes with three notes. The first is the line the whole piece is named for. - Ed.]*

*(from the round-4 registry, "Notes on the round")*

- **Fable is a strong finder, a useless self-judge.** It surfaced all 14 new bugs with precise code citations,
  but confirmed 29/29 of its own findings when asked to verify - a 100% self-confirm rate that carries no signal.
  The independent Opus verification + the reconciliation pass are what made the 14 credible. The operating lesson:
  never let a model grade its own homework; a second independent model and a reconciliation against the design
  record are load-bearing, not optional.
- **The new-bug cluster tracks the new surface exactly.** Re-key (v0.36), key scoping (v0.37), bounded reads
  (v0.38) - plus the two key-mint races prior rounds mis-dispositioned. That is what first-audit exposure of new
  code looks like, and it is the argument for re-running the panel after every material feature wave, not once.
- **Two prior-round verdicts were wrong.** The libsecret race (round-3 FALSE) and the file-provider race
  (rounds-1/2 trusted-as-correct) are both real. A refutation is a claim too, and stands only until the next read.

---

## VII. Disposition at ship

*[Finally, the ledger: every confirmed finding, the internal fix tag it was carried under, and where it
shipped. This is the part that turns a story about review into a claim that can be checked. - Ed.]*

*(from the round-4 registry, "Disposition at ship - v0.39.0")*

Everything confirmed is now **fixed, regression-tested, and shipped** - v0.39.0 for the main batch and **v0.39.1**
for the libsecret first-mint race (F17), which was verified on the Linux keystore box. Fix
IDs (F##/X#) are the internal worklist tags carried in the commit messages and [internal project] decision log.

| Finding | Tag | Disposition |
|---|---|---|
| #2 file-provider publish race (Unix) | F29 / ADR-0079 | **FIXED 0.39.0** - atomic no-clobber `PublishNoClobber` (`link(2)` / MoveFileEx) |
| #3 re-key no-op accepts any ledger | F03 | **FIXED 0.39.0** - identity-digest match required, probe read-only |
| #4 re-key on nonexistent source | F07 | **FIXED 0.39.0** - `File.Exists(source)` preflight, fail closed |
| #5 silent keyed→unkeyed chain downgrade | F08 | **FIXED 0.39.0** - `AllowUnkeyedChain` opt-in (additive API → minor bump) |
| #6 scope-KEK `:` name throws (Windows DPAPI) | F04 | **FIXED 0.39.0** - filename sanitized in `DpapiKeyProvider`, logical name unchanged |
| #7 re-key leaves `.rekey.bak` under old password | F02 | **FIXED 0.39.0** - null `File.Replace` backup + stale-sweep at start |
| #8 corrupt zstd crashes verify/inspect/export | F23 | **FIXED 0.39.0** - vendor `ZstdException` → typed `InvalidDataException` → Corrupt exit |
| #9 CLI stdout not UTF-8 (Windows export) | F12 | **FIXED 0.39.0** - `Console.OutputEncoding` pinned UTF-8 |
| #10 reserved codec markers unvalidated | F20 | **FIXED 0.39.0** - constructor rejects a consumer `CodecId` in the reserved set |
| #12 `EventNotifier.Quiesce` read-ordering race | F25 | **FIXED 0.39.0** - read `_delivered` before `_delivering` |
| #14 `verify --head` false-tamper message | F24 | **FIXED 0.39.0** - emits the keyed-chain `--chain-key-env` hint |
| KNOWN-PRIOR inspector `SQLITE_CORRUPT` fall-through | F01 | **FIXED 0.39.0** - code-11 excluded from the ReadWrite fallback filter |
| **X1** re-key case-sensitivity data loss | X1 | **FIXED 0.39.0** - OS file-identity `SameFile` decision |
| **X7** migration cross-process TOCTOU | X7 | **FIXED 0.39.0** - IMMEDIATE-locked per-migration re-read |
| **X8** verify total-truncation blind spot | X8 | **FIXED 0.39.0** - both verbs consult the anchor on an empty log |
| #1 libsecret first-mint race | F17 | **FIXED 0.39.1** - `CrossProcessMintLock` (flock(2) LOCK_EX per-key lock, ADR-0079 §2) serializes the first mint; verified against a real Secret Service (headless gnome-keyring on real Linux hardware - the first live exercise of the new cross-process mint-lock path). |
| #11 `KeyNameScope` NFC no-op under InvariantGlobalization | F19 | **FIXED 0.39.2 (ADR-0081, supersedes ADR-0076's scope normalization)** - the scope must be ASCII: a non-ASCII scope is rejected with an actionable `ArgumentException` instead of being normalized. This removes the ICU dependency for the frozen key-name contract ENTIRELY (an ASCII scope needs no normalization and is byte-stable on every OS and build). ASCII scopes are byte-identical to before, so the golden is preserved; the name stays byte-exact. ICU-independent normalization was ruled out (no BCL API; a heavy Unicode-table dependency). |
| #13 `AppendAsync` defeats the zstd compressor pool | F14 | **MEASURED - no change (0.39.2 doc note)** - the pool miss on the async path costs ~0.1–0.3 µs/append (a `Compressor` ctor), noise against the append's ms-scale I/O. Documented in the codec; pooling the async path would optimize a rounding error. |

*[The F17 row originally called that run "the provider's first-ever live verification". It was not. The
project's own key-provider spec records a PASS for the same provider on real Linux hardware under a headless
keyring a month earlier, and the commit that filed it says both OS key providers ran "for the FIRST time on
their target OS" on that date. What was genuinely first in this run was the exercise of the new cross-process
mint-lock code path. The same wrong claim also appears in the project's public CHANGELOG, which is outside
this excerpt. - Ed.]*

**Consumer impact:** every consumer pinned to Metatron 0.38.0 (four sibling projects in the same repo family,
plus [internal project]) should bump their `Metatron*` `PackageReference` to **0.39.1**. The only additive surface across the
two releases is `SqliteRekeyRequest.AllowUnkeyedChain` (opt-in; default `false` preserves prior behavior); F17
(0.39.1) is a pure bug fix, no API change.

**All confirmed round-4 findings are now resolved** (as of 0.39.2): F19 fixed (fail-closed for a non-ASCII scope
without ICU), F14 measured and documented as negligible. Nothing from round 4 remains open.
