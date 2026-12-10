# Contributing to Metatron

Thank you for your interest. Metatron is a small **event-sourcing foundation** with a deliberately narrow scope.
It owns the append-only log, fold and replay, the encrypted SQLite storage, key handling, serialization by a
stable `kind` string, and the replay oracle. It owns **nothing about any application's domain.** Please read this
page and the design documents before you invest in a change.

AI agents build Metatron under the direction of its maintainer. [How Metatron is made](docs/how-metatron-is-made.md)
says how a change is written, checked, reviewed and landed.

## Scope: does it belong here?

The test: can you describe the change using **only** the words *events, log, replay, encryption, keys, trace,
serialization, ports*, with **no noun from an application's domain** (such as `Memory`, `Plan` or `Task`)?

- **Yes:** it may belong in Metatron. Open an issue to discuss it before you build it.
- **It needs to know what a "Memory" or a "Plan" is:** it belongs in the application that uses Metatron.

The architecture tests fail the build if a domain type leaks into the core. A change that widens the scope needs a
design discussion first, so please do not send a large pull request for a new subsystem unasked.

## Design decisions are immutable ADRs

The reasons behind the design live in numbered architecture decision records (ADRs) under `docs/adr/`. An ADR is
never edited: a **changed** decision is a **new** ADR that supersedes the old one. Read the relevant ADR before you
change systems code. If your change alters a documented contract, update the matching spec in `docs/specs/` and
add a plain-language entry to `docs/chronicles.md`, in the **same** commit.

Two rules never change:

- A published `kind` string is **permanent**. To change a payload's shape, add a new suffix (`.v2`) and an
  upcaster; never rename a `kind`. Other applications depend on it.
- The append-only log has **no update or delete path**. The only changes to written events go through the guarded
  maintenance door.

## Check a change before you send it

This public repository has no continuous integration (CI) service. You check a change on your own machine with
`scripts/check`, below. Before a code change lands on `main`, the maintainer's own CI runs the full suite (the same
test filter `check` uses).

### One command checks a pull request

Before you open a pull request, run:

```sh
bash scripts/check.sh          # macOS / Linux (or Git Bash on Windows)
pwsh scripts/check.ps1         # PowerShell 7 (Windows)
```

Run it with no arguments. `--help` prints its usage; `--push-plan` exists for the pre-push hook; any other
argument is refused with exit code 2, from either launcher. It runs three steps in order and stops at the first
one that fails, naming it:

1. **Format verify** (`scripts/format.*`). Formatting is checked, not left to taste. To fix a failure, run
   `bash scripts/format.sh` (or `pwsh scripts/format.ps1`) and run the check again. The repository uses LF line
   endings everywhere. Some Windows tools write CRLF (an editor that ignores `.editorconfig`, or PowerShell's
   `Add-Content`); the check then reports `ENDOFLINE`, and the same format command fixes it.
2. **Build** (`scripts/build.*`): zero errors and **zero warnings**. In the strict projects, warnings are errors.
3. **The full suite** (`scripts/test-full.*`): unit, property (CsCheck), SQLite integration, architecture
   (NetArchTest), and the golden replay oracle. The two cross-process hash-chain tests are slow tests
   (`Category=Release`), so they run with the slow-test command below, not here.

It needs only the **.NET 10 SDK** (see *Install* in the README).

### What the full suite leaves out, and how to run it

Three groups of tests do not run in `check`, on purpose:

- **The slow tests** (`Category=Release`): tests measured too slow for an everyday run. Run them with
  `dotnet test Metatron.slnx -c Release --filter Category=Release` when your change touches what they cover.
- **The soaks** (`Category=Stress`): long endurance tests at scale, too slow for every change. Run them with
  `bash scripts/soak.sh` (or `pwsh scripts/soak.ps1`) when your change touches concurrency, the append path or
  storage.
- **The fail-closed key-store test** (`Category=FailClosed`). It points D-Bus at a dead address to prove that the
  Linux key store refuses to fall back to weaker storage. That would disturb other tests in the same process, so
  it runs alone:

  ```sh
  dotnet test Metatron.slnx --filter "Category=FailClosed"
  ```

  It checks something only on Linux; on other systems it passes without checking anything. The other test projects
  each print "No test matches the given testcase filter"; that is expected, because only one project has the test.

Do not run a bare `dotnet test Metatron.slnx`. It runs all three groups above in the same pass as everything else.

### The git hooks

Turn on the repository's hooks once per clone: `git config core.hooksPath .githooks`.

- **pre-commit** verifies formatting, builds, compiles the script jobs your change touches, and runs the fast tests
  of only the test projects your staged change can reach (`scripts/test-affected.*`; deleted and renamed files
  count). A commit that changes only documentation runs no tests.
- **pre-push** runs `scripts/check.cs`. A push that only deletes branches or tags sends no code, so it checks
  nothing.

## Tests are required

- To fix a bug, first add a **failing regression test** that enters through the same public surface the caller
  uses (`IEventLog`, `IEventSink`, `IProjection`, replay). Then make it pass.
- Assert **observable behaviour**, not implementation. A test must survive any refactor that keeps behaviour.
- Inject `IClock` and `IIdGenerator` wherever time or ids are read. The core bans the system clock and
  `Guid.NewGuid`.
- A flaky test is a real defect. Never skip it, retry it until it passes, or quarantine it. Never weaken an
  assertion or relax a gate to get a pass.

## Commits and pull requests

- Commit format: `<type>: <summary>`, where the type is one of `feat fix refactor test docs chore perf style build
  ci revert`. Then a blank line, then what changed, why, and the effect on behaviour.
- Keep a change focused: touch only what it names, with no unrelated refactors.
- Justify any new dependency in the commit message.
- License: by contributing, you agree that your contribution is licensed under the repository's MIT license.

## Security issues

Please **do not** open a public issue for a vulnerability. [`SECURITY.md`](SECURITY.md) gives the private way to
report one.
