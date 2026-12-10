# How Metatron is made

Metatron is written 100% by AI agents: its code, its tests and its documents, this page included. One human directs
them: Jeff Weinstein (Architekt909), the maintainer. The agents write; he directs, decides and reviews the results.

This page says how that works. It covers who does what, and how a change is written, checked, reviewed and landed.
It says what the tests catch and what they miss, and which machines run them. It is for anyone who wants to judge the
library, and for anyone who wants to build software the same way.

## Why agents write it

The maintainer gives three reasons:

1. **An experiment.** He wanted to find out if agents can build a library of this kind at all: encrypted storage, an
   exact replay, and a log that shows when someone changes it.
2. **Time.** He did not have the time to write it himself.
3. **It works so far.** The experiment has gone well, and he wants to continue it.

## Who does what

**The maintainer** directs the work. He decides what Metatron is for and what it leaves out. He makes the decisions
about money, about actions that cannot be undone, and about facts only he knows. He reads and approves the documents:
for example, he read and approved the README. He does not read the code: no human reads a code change before it
lands. He does not make the engineering decisions either: the agents make them, and record why.

**The agents** are Claude models from Anthropic, running in Claude Code. They write the design records, the code,
the tests and the documents. They also run the reviews, the test runs and the landings. One agent session, the lead,
takes a piece of work from the maintainer. It hands parts of the work to other agents, each with one role (see
[The send-off](#the-send-off)).

**A model from a second vendor** reviews the pull requests that change code outside the tests (see
[How a change is reviewed](#how-a-change-is-reviewed)).

**A shared log.** An agent learns nothing between sessions. So each session records its decisions, the maintainer's
corrections and its lessons in a shared, append-only log. The agents search that log for past faults and past
decisions when they plan a change. The log is itself built on Metatron.

Before this page was added, 601 of the 614 commits in the private history that are not merges carried a `Co-Authored-By:
Claude` trailer. Nine more are agent commits that lack it. The other four are the maintainer's own commits from June and
August 2026: they added design records, blog drafts and the setup of the Claude GitHub app, and changed no code. The
public repository starts with a fresh history, so this page is where that record is now.

## How a change is made

Each change starts as a piece of work for the lead: an order from the maintainer, or an item on the work queue. Facts
about the change choose one of three sizes. A feeling about the change never does.

| Size | The change is this size when | Its steps |
| --- | --- | --- |
| **Small** | It changes at most two files outside the tests and about 40 lines at most. It touches no data-handling path, no landing or release script, no stored format and no published interface. | A written brief, a test that fails before the fix, and the pull-request review. |
| **Normal** | It is neither Small nor Risky. | The send-off below, without the result review. |
| **Risky** | It changes how the user's data is written or erased, the order of durable writes, a stored format, or the landing and release scripts. | The whole send-off, with the result review. |

A change of only documents takes none of these steps. This page is such a change.

### The send-off

These are the steps of a Normal or a Risky change, in order:

1. **The sketch.** The lead writes what is asked, an outline that may be wrong, the scope, and what it leaves out on
   purpose. The sketch rests on output from tools (a command and what it printed), not on memory.
2. **The impact pack.** A strong reader agent, which may not edit anything, walks the code before anyone changes it.
   It lists every caller, every promise that a comment, a spec or a test makes, the past faults on these files from
   the shared log, and every number the change touches. Each claim cites a file and a line. The pack ends with a list
   of the form "this breaks unless ...".
3. **The builder's own list.** A fresh builder agent gets the facts of the pack, but not its conclusions. It writes
   its own list of what could break.
4. **The challenges.** The builder then reads the reader's list and writes a challenge for each difference. The reader
   answers each challenge, with proof. The builder's brief tells it that the brief may be wrong, and that proving it
   wrong is part of the job.
5. **The plan.** The builder writes three tables. The first holds every number and the one place that sets it. The
   second puts every part of the change against five questions: it fails partway; it cannot read; it runs twice; the
   data changed after it was read; two copies run at once. The third holds every promise the change will write, each
   tied to the line of code that keeps it.
6. **The plan check.** A fresh judge agent, an Opus model that wrote none of the work, checks the plan before any code
   exists.
7. **Tests first.** A separate test-writer agent writes the proving tests from the builder's contract. Each one fails
   on the code as it is. The test writer also writes a second, differently built proof on a held branch that the
   builder never sees. The builder may not change one byte of a proving test.
8. **The build.** The builder writes the code in small commits.
9. **The hand-over check.** The lead checks the hand-over from git and from the test run's own results file, never
   from the builder's report. Each proving test failed before the change and passes after it. The builder changed no
   proving test and stayed inside its files. The format check passes.
10. **Tests, round 2.** The test writer adds the tests that need the new code, and updates the existing tests that
    must follow the change. It weakens no assertion that still applies.
11. **The result review (Risky only).** The judge uses the change the way a user would, in a throwaway copy, and
    compares what it does with what was asked.
12. **The pull-request review**, then the landing.

The lead writes the design record (an architecture decision record, or ADR), never the builder. A repair after a
review takes the steps of its own size. Two things stop the work and go to the maintainer: more than two rounds of
repairs on one change, and a question of scope.

### The sentence rule

Every sentence that a change adds is checked against one rule. That covers a code comment, an error message and a page
like this one. Each sentence must be:

- **local:** it speaks only of the code or the state it sits beside;
- **present:** it says what is, not what will be;
- **derived:** its numbers and names come from the code, a file or a command.

A sentence that breaks the rule is deleted, not reworded.

## How a change is reviewed

Each pull request gets one review, unless it holds only documents, only tests or only a version change. OpenAI's
Codex command-line tool runs it, with the model `gpt-6.2-astra` at its `xhigh` reasoning setting, in a read-only
sandbox on a checkout of the change. The reviewer's
instructions come from the base branch, so a pull request cannot change its own reviewer's instructions. When Codex
cannot give a review, a Claude model (Fable) reviews the change from the same instructions. The review is posted on the
pull request. It is not run again after a fix commit.

Each finding answers three questions:

- What has to happen first for the fault to show: normal use, or a rare event such as a crash between two steps?
- What is left afterwards: lasting harm, or harm that heals itself?
- Does the fix cost more than the fault?

A finding is **must-fix** when normal use causes it, or when a rare event leaves lasting harm. One exception: when
normal use causes harm that heals itself, and the fix costs more than the fault, the finding is not must-fix. Lost
data, and erased data that stays readable, are must-fix however rare they are. The lead grades each must-fix finding
against this bar, and a must-fix finding is repaired before the change lands. A lesser finding is recorded in the
shared log and does not block the landing. Neither does a fault that was there before the change.

## How a change lands

No person and no agent pushes to `main` by hand. A push to a branch runs nothing. A landing script starts a GitHub
Actions workflow on self-hosted runners, on the maintainer's own machines:

- For a change to more than documents, the Windows PC and the Mac each run the full suite. The PC also runs the
  format check and a report of vulnerable packages.
- For a change of only documents, the Mac runs the full suite once.

The workflow marks the commit with a status named `suite`. A GitHub rule on `main` refuses a commit without a
successful `suite` status. When the status is a success, the script pushes that exact commit to `main`.

The suite has a fixed budget: its test run takes less than 2 minutes on each machine. A test that a run measures as too
slow moves to the slow list (`Category=Release`), which runs at each release. On 2026-12-10 a landing ran 3,099 tests on
the Mac, and `scripts/check` in a clone of the public repository ran 2,823 on Windows. The clone runs fewer because the
tests of the maintainer's export and release tooling stay private with that tooling. Some tests apply to one operating system only, and skip on
the others with a reason.

When a landed change raises the version number, the landing publishes the four packages and a GitHub release. The
release starts two more workflows. One runs the slow tests on the Mac and on a Linux machine. The other runs the Linux
key-store tests (see [Where it is tested](#where-it-is-tested-and-why)).

A nightly workflow runs the slow tests on the Mac, as a soak.

Dependabot opens weekly pull requests for NuGet package updates. Dependabot and the vulnerable-package report only
report: neither blocks a landing.

A test that fails and then passes on a second run counts as a failure. Nobody lands on the second run alone, and
nobody adds a sleep or a retry loop to make a test pass.

The public repository has no CI (continuous integration) service, and none is planned. You do not need the
maintainer's machines: [CONTRIBUTING.md](../CONTRIBUTING.md) says how to check a change on your own machine.

## How correctness is checked

The repository has five test projects and two helper programs under [`tests/`](../tests/). These are the kinds of test
in them:

- **Tests through the public surface,** against real encrypted SQLite files. They enter where a consumer enters, not
  through internal classes.
- **Contract tests.** The rules for appending and reading, snapshots and checkpoints are written once, and run against
  both the SQLite store and the in-memory doubles
  ([`tests/Metatron.Tests/Contracts/`](../tests/Metatron.Tests/Contracts/)). So a fast test double cannot drift from
  the real store without a failing test.
- **Property-based tests** with CsCheck, in 27 test files. For example: replay to event N by four routes must agree;
  a change at position *k* breaks the chain at exactly *k*; a flip of any encrypted byte fails loudly.
- **A fuzz harness.** It flips, cuts and splices the SQLite file, the encrypted blobs, the compressed frames, the chain
  hashes and the trace lines. The result must always be a typed exception, never wrong data.
- **The replay oracle and its golden traces.** A recorded run is replayed, and the trace it gives is compared byte for
  byte with a committed file.
- **Determinism goldens.** A chain-hash golden, a key-name golden and a digest list must give the same bytes on every
  operating system. Encrypted output is left out on purpose: its random nonce makes the bytes differ on each run.
- **Old databases.** Database files that older versions wrote are kept as fixtures, and the tests open them.
- **Event evolution (upcasting).** Old event shapes must read back as the new ones.
- **Public API files.** The public surface of each package is recorded in a file. An unplanned addition, removal or
  signature change fails until someone records it on purpose.
- **Architecture tests** with NetArchTest, and a banned-API analyzer. They keep input and output, the clock and
  randomness out of the pure core. The build treats every warning as an error.
- **Cross-process tests.** A helper program ([`tests/Metatron.ForkRepro`](../tests/Metatron.ForkRepro/)) runs as several
  operating-system processes that append to one file at the same time. One test stops it partway through a migration.
- **A trimmed and native AOT (ahead-of-time compiled) consumer**
  ([`tests/Metatron.TrimConsumer`](../tests/Metatron.TrimConsumer/)). Scripts publish it both ways and run it, on
  demand.
- **Key-store contract tests.** One contract runs against each key provider: the Windows Data Protection API (DPAPI),
  the macOS Keychain, Linux libsecret and the file provider. Other tests check that a provider refuses to work, with a
  clear error, when its key store is locked.
- **Sample-game goldens.** Seeded games replay to committed logs and states. Ink & Echo also checks its
  [screen transcripts](screen-transcript-goldens.md).
- **Documentation citations.** A test fails when a document names a test that does not exist.
- **Soak tests** (`Category=Stress`), on demand.
- **Mutation testing** with Stryker.NET, on demand. It puts small bugs into the code and counts how many the tests
  catch. The last recorded scores are 92.40% for the core and 96.46% for the SQLite adapter's core guarantees.

[`docs/specs/metatron-test-battery.md`](specs/metatron-test-battery.md) describes these in detail.

### What the tests do not catch

- **The cryptography has had no expert review.** Metatron uses standard primitives from established libraries. Nobody
  with that expertise has reviewed how it combines them. Read
  [What the cryptography does and does not give you](../README.md#what-the-cryptography-does-and-does-not-give-you)
  before you rely on it.
- **No human reads the code.** Every code change is checked by the second vendor's AI review, the tests and the AI
  audits below. Nobody reads a change line by line before it lands.
- **The writers and the tests share a model family.** Claude agents write the code, and Claude agents write the tests.
  A test checks what its writer thought of, so the two can share a blind spot. The held tests, the judge and the
  second vendor's review make that less likely. They do not remove it. The round-4 audit (below) shows the risk. The
  Claude reviewer confirmed all 29 of its own findings, and an independent check found 14 of them to be new defects.
  Three more real defects came only from other vendors' models.
- **The macOS Keychain tests skip at a landing.** The Mac runner has no unlocked Keychain. So the Keychain contract
  tests skip there, after they check that the provider refuses with a clear error. During release hardening they ran
  in an interactive session on the Mac. The DPAPI tests run at each landing on the PC. The Linux libsecret tests run at
  each release, in a throwaway keyring: 25 of 25 passed for version 0.54.3.
- **No test cuts the power.** The tests check that the durable settings are on and that each flush call succeeds. The
  effect of a power loss cannot be seen from a test.
- **Some races cannot be reproduced from outside.** Mutation testing leaves 8 real mutants in the core that no test
  kills. One example is a compare-and-swap retry that only a race between threads can reveal. The README also lists a
  native crash in the encrypted SQLite code under heavy connection churn (see
  [Known issues and limitations](../README.md#known-issues-and-limitations)).

### Audits by many models before the release

Before the public release, the library went through five rounds of a cross-model audit. In each round, a panel of
reviewer personas read the code and the documents. The personas include a security officer, a reliability engineer, a
game developer and a newcomer, and models from several vendors played each one, read-only. From round 2 on, each
finding was checked against the code and treated as false until shown true, before any fix. Each code fix started
with a test that failed.

| Round | Date | Panel | Result |
| --- | --- | --- | --- |
| 1 | 2026-06-16 | 9 personas, 4 model families (Anthropic, OpenAI, xAI, Google) | 96 unique findings: 41 code fixes, 29 fixes to the documents |
| 2 | 2026-06-18 | 22 personas, 5 model families (DeepSeek added), on 3 machines | 106 reviews, 457 raw findings, 89 unique, 8 code fixes |
| 3 | 2026-06-19 | 22 personas, 5 model families, on 3 machines | 110 reviews, 399 raw findings, 57 unique, 2 code bugs |
| 4 | 2026-07-12 | 22 personas, 6 models from 5 labs | 122 reviews, 14 new defects, and 3 more that only the other vendors' models found |
| 5 | 2026-12-09 | The Irin: 19 personas on 4 seats (GPT-6.2 Astra, Kimi K3.1 Pro, Gemini 4 Carbon, grok-4.7) | 76 reviews, 1,056 raw findings, 166 unique, 30 must-fix defects, all fixed in 0.55.8 to 0.61.0 |

From 2026-12-09 the panel is called the Irin. It has the same 22 personas and five seats: Claude Fable 5.2, OpenAI's
GPT-6.2 Astra, xAI's grok-4.7, Google's Gemini 4 Carbon and Moonshot's Kimi K3.1 Pro, an open-weights model. A trial on
round 4's commit chose the last two: their findings held up against the code far more often than those of the seats
they replace (35 of 40 for Kimi, against 3 of 21 for DeepSeek). Round 5 ran 19 of the personas on four seats: the Claude seat stayed
empty, because Claude wrote the code. [How it was audited](audit-method.md) has the numbers.
[Summoning the Irin](audit-method.md#summoning-the-irin-round-5-onward) says how a round is summoned.

## Where it is tested, and why

| Machine | What it runs |
| --- | --- |
| A Windows PC (x64) | The full suite at each landing of code, the format check and the vulnerable-package report. |
| An Apple MacBook Pro with an Apple M4 Max chip (arm64, macOS) | The full suite at each landing, and the only run for a change of only documents. The slow tests at each release. The nightly soak. |
| A Linux virtual machine in Microsoft Azure | The slow tests and the Linux key-store tests at each release. It switches itself off when it is idle, and the landing wakes it. |

There are four reasons to run on all three operating systems:

- **Native code.** The encrypted SQLite library is native code, with a separate build for each operating system and
  processor.
- **Key stores.** Each operating system has its own key store: DPAPI on Windows, the Keychain on macOS, the Secret
  Service (libsecret) on Linux.
- **Exact replay.** Replay must give the same bytes on every operating system and processor. During release hardening
  in June 2026, a Debian Linux x64 server joined the PC and the Mac. The determinism goldens matched byte for byte on
  Windows x64, Linux x64 and macOS arm64. The trimmed and native AOT builds of the test consumer ran green on all
  three.
- **Disks.** Durable writes behave differently on each system. The benchmarks found that a plain `fsync` on macOS
  does not force a physical flush; that needs `F_FULLFSYNC` (see [benchmarks.md](benchmarks.md)). A test checks that
  Metatron turns `F_FULLFSYNC` on by default.

## Which models, and how that can change

| Role | Model |
| --- | --- |
| Writing the code, the tests and the documents | Claude models from Anthropic, in Claude Code. The commit trailers name Opus 4.8, Opus 5, Fable 5 and Opus 5.5; the commits since 2026-11-01 that carry a trailer name Opus 5.5. |
| The judge (plan check and result review) | A fresh Opus model that wrote none of the work. |
| The pull-request review | OpenAI's `gpt-6.2-astra`, through the Codex command-line tool. Claude Fable when Codex cannot run. |
| The pre-release audits | The Irin: Claude Fable 5.2, GPT-6.2 Astra, grok-4.7, Gemini 4 Carbon and Kimi K3.1 Pro. Rounds 1 to 4 used models from Anthropic, OpenAI, Google, xAI and DeepSeek. |

The models are not fixed. A model changes when a measured comparison shows that another one does the work better.
Such a comparison is running now, on another of the maintainer's projects: it compares two models on the same real
work.

## Who uses it today

- The maintainer uses Metatron in several of his own projects.
- Another open-source project of the maintainer's, coming soon, is built on the same kernel.
- The two sample games and the 22 small samples in [`samples/`](../samples/) use it.

## What this means for you

Doubts are fair. Models wrote this library, and models wrote its tests. That is a good reason to check before you
trust it. Here is what you can check yourself:

- **Run the checks.** `scripts/check` formats, builds and runs the full suite on your own machine. It needs only the
  .NET 10 SDK ([CONTRIBUTING.md](../CONTRIBUTING.md)).
- **Read the tests.** The property tests and the golden files in [`tests/`](../tests/) show what the library promises.
- **Read the decisions.** Each design decision has a record in [`docs/adr/`](adr/), with its reasons.
- **Know the limits.** The README lists the
  [cryptography's limits](../README.md#what-the-cryptography-does-and-does-not-give-you) and the
  [known issues](../README.md#known-issues-and-limitations). If your data is high-stakes, have an expert review the
  parts you rely on.
- **Report what you find.** [SECURITY.md](../SECURITY.md) gives the private way to report a vulnerability.

If you want to build software this way, these are the parts of the process above that carry the most weight:

- A model from a different vendor reviews each change.
- One agent writes the failing tests before another writes the code, and a held proof stays out of the builder's sight.
- The lead checks each hand-over from git and from the test results, not from the agent's report.
- Every brief rests on output from tools, with a file and a line, not on memory.
- A shared log carries decisions and lessons from one session to the next.
- The tests run on every operating system and processor the library ships for.
