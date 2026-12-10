# ADR-0094 - Each script is one C# file-based app; the .sh and .ps1 are launchers only

**Status:** Accepted; superseded in part by ADR-0099 (the launcher parity test and the `Launchers` class are gone; each job is still one C# file with two launchers)
**Date:** 2026-09-28
**Builds on:** ADR-0027 (the trim and AOT proofs), ADR-0086 and the other records whose checks the scripts run. It
changes how the repository's scripts are written, not what any of them checks.

## Context

The repository's scripts (the commit and push gates, the full suite, the soaks, the trim and AOT proofs, the tool
installer, the export builder) came in twins: `scripts/<job>.sh` for macOS and Linux, `scripts/<job>.ps1` for
Windows, each a full implementation, "meant to behave identically". Nothing checked that they did.

The pre-release audit (phase 2) measured it. Of 23 twin pairs, all 23 behaved differently somewhere, and 17 differed
in an exit code, an outcome, the input they accepted or the files they touched. Some of the differences were bugs a
contributor could hit in the first hour: `format.sh` rewrote files on any argument other than exactly `--verify`, so
a mistyped check changed the working tree; `bench.ps1` swallowed BenchmarkDotNet's short options; `test-affected.ps1`
reported "nothing staged" and passed when git itself failed; both `test-affected` twins ignored deleted files. One
pair had a hand-run parity proof; the other 22 had none.

Three routes were weighed. Keeping the twins and adding a parity test per pair detects divergence after the fact and
costs a harness per pair (the one that existed was 375 lines for one pair). PowerShell 7 everywhere deletes the
`.sh` half but asks every macOS and Linux contributor to install a second runtime. A .NET 10 file-based app needs
nothing a contributor does not already have: the SDK that builds the library runs `dotnet run --file x.cs`.

## Decision

1. **One job, one C# file.** Each job is `scripts/<job>.cs`, a .NET 10 file-based app, run with
   `dotnet run --file scripts/<job>.cs -- <args>`. Code the jobs share (running a program, parsing arguments, finding
   the repository root, each job's pure logic) lives in `scripts/Metatron.Scripts`, a small class library referenced
   with `#:project`, with its own test project. `scripts/Directory.Build.props` holds the scripts to the library's
   strict build and turns off native AOT and packing, which a script never needs.
2. **The launchers only launch.** `scripts/<job>.sh` and `scripts/<job>.ps1` stay, so no document or habit breaks, but
   each is exactly the canonical text in `Launchers`: a shebang or `#Requires -Version 7`, one comment line, and one
   line that hands every argument, unchanged, to the job. `LauncherParityTests` holds every launcher to that text.
   Two launchers that are both canonical cannot behave differently, because neither does anything but call the same
   program.
3. **Both spellings of an argument are accepted** (`--verify` and `-Verify`, `--count 5` and `-Count 5`), because one
   job now serves habits formed on both launchers. Anything undeclared is refused with exit code 2 and the usage
   text before the job does any work.
4. **A script that is deliberately not a job launcher says so** in its first lines with `# Not a job launcher:
   <reason>`. The maintainer's release and harness tooling uses it; none of it ships in the public export.
5. **Always `--file`.** The bare `dotnet run x.cs` form runs a project in the working directory, if there is one,
   instead of the file.
6. **The hooks are shims.** `.githooks/pre-commit` and the public `.githooks/pre-push` are a few lines of POSIX `sh`
   that run a job; the logic is C#.

## Consequences

- The kind of bug the audit found cannot recur: there is one implementation per job, so there is nothing for it to
  drift from. Each of the 13 script bugs the audit listed is fixed in the rewrite, most with a regression test in the
  scripts' test project.
- A job's first run compiles it. Measured on the maintainer's Windows machine: about 1.7 s for a new file, about
  0.9 s for a cached job that references the library, and a change to the library rebuilds it. Every job then spends
  seconds to minutes in `dotnet build` or `dotnet test`, so the launch cost is noise. The commit hook stays under its
  60-second budget (48.6 s measured on a one-line change).
- The file-based-app build cache is not invalidated by a change to an implicit build file alone (the SDK documents
  this). A stale job after such a change is rebuilt by `dotnet clean <job>.cs`. The commit hook compiles the jobs a
  commit touches, and every job when the library or `scripts/Directory.Build.props` changes, into a folder of its
  own, so a job that another hook is running is never overwritten.
- `dotnet format` in the SDK this repository builds with (10.0.401, measured) does not accept a file-based app, so
  the jobs are not in the solution's format pass. The format step runs `dotnet format whitespace --folder` over them
  as well; their code-style rules are enforced when they compile.
- Two runs of one job at the same moment (a commit hook while a push hook runs) can contend for the job's build
  output when it needs a rebuild. That fails the second run with a file-in-use error, never with a false result, and
  only right after a change to the job or the library.
