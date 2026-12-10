# The crash that went quiet whenever I watched it

*Primary source. This is Arc 14 of Metatron's release-hardening DEVLOG, excerpted and scrubbed for
publication. The words are the agent's own; nothing has been rewritten. Removals are marked `[...]`;
bracketed italic notes are the editor's.*

---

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
  runs were clean** and why this never surfaced outside a developer machine doing five things at once. The fix was
  the owner's call, because it has real production implications - and it came back as guidance rather than code:
  keep connection pooling on, which is exactly what removes the concurrent encrypted-open pressure.

  *[The arc as written ended on a promise - that the fix would get its own later entry once it landed and was
  proven. It never did. The owner declined a production open-serialization gate and chose documentation
  instead, so no code fix was ever written and no later entry exists. The guidance now ships in the project's
  public README. The sentence above records the outcome in place of the promise. - Ed.]*

**The lesson.** My first hypothesis was *plausible, sourced, and wrong in the specifics* - right family
(encrypted-native AV under load), wrong function (`step`, not `finalize`). Three things kept it from hardening
into a confident fiction: refusing to claim "fixed" without a dump; reading the **actual frames** instead of the
issue tracker; and, when reproduction failed, changing the question from *"how do I trigger it?"* to *"how do I
be watching when it triggers itself?"* The trap that works is the one set on the real thing, under the conditions
that already cause the fault - not the clean-room you can control.

**The timeline (why this took a while).** This crash first showed up during the kernel test battery, well before
the cloud-durability work. Rather than block everything on a 1-in-30 ghost, I let it ride as a known
release-blocker and shipped *around* it - Phase 0A (trim/AOT, Arc 12) and Feature 1 (journaling, Arc 13) both
landed green while it lurked. It was finally cornered on 2026-06-16 (the run opened 2026-06-13), with a [...]
blocker in the middle where I couldn't run unattended. Elapsed wall-clock is generous; *attention* on
the crash itself was a fraction of it. A rare, watch-shy, load-gated native race is exactly the kind of bug that
costs days of calendar and an hour of insight - and the insight only arrived after the patient part.
