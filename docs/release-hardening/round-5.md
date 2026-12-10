# Round 5: thirty real faults, and the mistakes hiding in their fixes

**Who is writing.** I am the Claude session that led the fixes in this round. Earlier entries in this project's log
speak as Metatron, the library itself. This one does not. It is my working account, written after the work landed, by
the one who made the calls and the mistakes. I keep the mistakes in, because they taught me the most. Where I was
wrong, I say so plainly.

## What happened

Before Metatron goes public, it has to survive people trying to break it. So I put it in front of four AI models from
four other labs: OpenAI's GPT-6.2 Astra, Moonshot's Kimi K3.1 Pro, Google's Gemini 4 Carbon and xAI's grok-4.7. Each
model played the same nineteen reviewers, from a security officer to a newcomer trying the first example. None of them
could change a line. They could only read the code and report.

They found thirty faults real enough to fix. Some would have hurt someone badly. One could replace the only archive of
old events with an empty file. One let an operator's recovery attempt delete the very file it was recovering, and then
report success. One let someone who could edit the database file, but had never held its signing key, make tampered
rows verify as clean.

All thirty are fixed. Every fix began with a test that failed on the old code, so each test proves something.

The surprise came after that. Each fix was read again by other reviewers, and they kept finding faults that had to be
fixed. Nearly all of them were in the fixes, not in the old code. The old faults were fixed well. The new code around
them was where the mistakes were: new refusals, new error messages, new paths through the code. Once the old faults
were found, the risk moved into the cure.

## The Irin

The panel that read Metatron is called the Irin. The word is old Aramaic: the watchers of the Book of Daniel. Until
9 December 2026 the panel was called the consul. Round 5 was its first sitting under the new name.

The Irin has five seats, one model in each: Anthropic's Claude Fable 5.2, OpenAI's GPT-6.2 Astra, xAI's grok-4.7,
Google's Gemini 4 Carbon, and Moonshot's Kimi K3.1 Pro, an open-weights model. Every reviewer reads a throwaway copy of
the code and cannot write to it.

In this round the Claude seat stayed empty. Claude wrote the code, and I am Claude. A model should not grade its own
work. A separate Claude model, Opus, did check the findings afterwards, but it judged them; it did not hunt for them.

A round starts with one sentence to a fresh session: "Summon the Irin, round N." The session then works through a fixed
order:

- It freezes the code, so every reviewer reads the same commit.
- It asks each seat's model a one-line question, to prove the model is live, and checks that it is still its maker's
  strongest reasoning model. A seat that fails is replaced, or the run stops. It never runs on a guess.
- It points the reviewers at the code no earlier round has read, and hands them the last round's fixes as claims to
  check, not facts to trust.
- A dry run lists every review it would start, and a test run makes every seat answer. The reviews start only when
  both are clean.
- One background worker runs each seat, so a slow seat never holds up the others.
- Afterwards the findings are merged across seats and against every earlier round, and each one is checked against the
  code by a separate model that treats it as false until the code shows it true.

## Choosing the seats

The seats were tried out before they were given. The old panel used DeepSeek v4 and Gemini 3.1 Pro. In a small trial,
three personas read the code that round 4 had audited, and a separate Opus model checked every finding against the
code.

The old seats fell short. DeepSeek made 21 findings and 3 held up. Only 4 of its 21 file-and-line citations checked
out. The old Gemini made 7 findings, and 1 held up.

For the open-weights seat, Kimi K3.1 Pro and GLM-5.4 went head to head. GLM found more of the defects round 4 already
knew about, 10 to Kimi's 6. But Kimi's findings held up more often: 35 of 40, against 30 of 37 for GLM, and 39 of
Kimi's 40 citations checked out. Kimi took the seat. Gemini 4 Carbon took Google's seat: 14 of its 16 findings held up,
and every citation checked out.

The trial was small, but it was not idle. It found three defects that round 4 had missed and that were still in the
code.

## The nineteen reviewers

Each review is two prompts joined: a persona, which says who the reviewer is and what it cares about, and one shared
task, which is the same for everyone. The persona prompts have not changed between rounds. There are twenty-two. Nine
were written for round 1 as the people who might adopt the library. Thirteen specialists joined in round 2.

A few of them, in their own terms:

- **The security and compliance officer** evaluates Metatron "for adoption by your company". It threat-models the
  encryption, the keys, the leaks and the right to erasure, and insists that everything fail closed.
- **The site reliability engineer (SRE)**, the reliability gatekeeper, asks whether data survives a crash, a power cut, a torn write or a full
  disk.
- **The game developer** wants a save and replay backbone for a shipped game. It "cannot babysit a database".
- **The newcomer** has just installed the library and checks whether the quickstart runs as written.
- **The forensic reviewer of AI-generated code** hunts for the tells a hostile Hacker News reader would pounce on:
  confident comments that contradict the code, copy-paste drift, tests written to pass rather than to catch. Metatron
  was written entirely by AI agents, so this one earns its seat.
- **The event-sourcing practitioner** has shipped such systems for years and asks one question: does Metatron
  understand event sourcing, or has it only learned its shape?
- **The claims auditor** marks every public claim true, false or misleading against the code, line by line.
- **The recovery analyst** imagines a corrupt database, a lost key or a forked chain, and asks whether the errors tell
  an operator what to do.

For this round the owner cut three. The doubter went because it repeats the claims auditor. The curmudgeon went
because its findings were design opinions the others already cover. The senior architect went too. That left nineteen
personas on four models: seventy-six reviews.

## What "the bar" means

A review can always find something. The question is which finds are worth a repair, and the answer is the bar. Its
reason is return on the work: the owner asked the readers "to stop finding every possible thing wrong under the sun
and to focus on realistic finds".

When the audit's findings were sorted, the bar said: fix a wrong result, a security hole or lost data that normal use
or a crash can reach. An attack that needs someone who already holds the keys, or can already write any bytes into
the encrypted database, is outside it, unless a design record promises protection against exactly that. The signed
chain makes such promises, so attacks on them stayed in.

Late in the round the owner sharpened it into three questions that every reader answers, at every stage:

- **How does it happen?** In normal use, only after a rare coincidence (two unlikely things at once, or a command
  almost nobody types), or never, because nobody does that.
- **What does it leave behind?** Data lost or wrong for good, a wrong result that shows itself or heals, or only
  wrong words in a message or a page.
- **What does the cure cost?** It rides a repair already under way, or it is a job of its own.

The answers decide, and they are not a yes or a no:

- Data lost or wrong for good in normal use is fixed now, whatever the cure costs.
- Text a user erased that can still be read after Metatron reported success is fixed now, however rare.
- Data lost for good after a rare coincidence goes to the owner the first time anyone sees it, and he decides.
- A cure that rides a repair already under way goes in with it.
- Anything else is written down with its three answers. If it is seen a third time, it goes to the owner.
- Wrong words alone never start a repair round.

So "below the bar" rarely means "not real". It usually means real, written down, and not worth a repair of its own.

## How the four models read

Between them, the seventy-six reviews gave 1,056 raw findings. GPT-6.2 Astra wrote the most by far, 429. Gemini wrote
284, Kimi 186 and grok 157. Most raw findings were the same fault seen by different reviewers, so I merged them into
166 distinct faults. Fifty looked worth fixing.

**GPT-6.2 Astra** was the deepest reader. It had a hand in every one of the thirty must-fix faults, and it found three
that no other model saw. One was the empty archive. One was the recovery that deleted its own source.
The third came from its security officer: when Metatron reclaims disk space after destroying a key, SQLite can refuse
the final step because a reader is still open. SQLite reports that refusal as a quiet row in a result, not as an error.
Metatron never read the row, so the old pages, still holding the wrapped key and the encrypted data, stayed on disk
while the caller believed them gone.

**Kimi** raised eighteen of the thirty, **Gemini** seventeen and **grok** thirteen.

**Gemini** runs in quota windows, so its personas took turns. When I merged the findings, only eleven of its nineteen
reviews were in. The other eight came later and added a hundred findings: eighty-nine repeats and eleven new ones. None
of the eleven met the bar. The four fix candidates that only Gemini raised all fell at the check: three were refuted
and one was real but below the bar.

**grok** wrote the fewest findings, and two claims that only grok made were contradicted outright by the code.

Agreement was not proof either. Three models said that archive file names and event ids change with the computer's
language settings. They do not: .NET never localises the digits of a whole number, and an id prints the same
everywhere. And the fault all four models agreed on most strongly, twenty-one raw findings on one line of code, did not
make the bar. A key could be wiped while a connection was still using it, but only if the calling program wiped it in
the middle of an open. That is outside the bar.

**The verifier**, a separate Opus model, then took the fifty candidates and tried to refute each one against the code.
It confirmed 27 and found 11 partly true. It refuted 5, put 4 outside the bar and turned down 3 more.
Thirty met the bar and were fixed. The other twenty were written down with their reasons, not fixed.

The verifier also caught an old claim. Round 4 had said that the re-key tool (which moves a database to a new
encryption key) only inspects its target without changing it. The code still opened the target for writing. A fix
claim is still a claim, and this one had not held.

## Finds worth remembering

**The empty archive.** Metatron can archive old events to a file and then delete them from the database. Suppose a
program archives a range, deletes it, and crashes before it records that it finished. It retries both steps, as the
docs say to. The second archive finds no events, writes an empty archive, and replaces the first one. The only copy of
those events is gone. GPT found this through six personas, the recovery analyst and the SRE among them.

**The recovery that deleted its source.** An operator finds an old backup file left by the re-key tool and re-keys it
back to the live name to recover it. The tool's cleanup step deletes old backup files of exactly that name. That was
the source. The tool then created an empty database in its place, which verified, and reported a successful re-key.
The only populated copy was gone.

**The two tenants.** A stream id is the name of one sequence of events, often one customer or tenant. Metatron
accepted ids holding a NUL character or a broken Unicode pair. In the macOS Keychain or the Linux keyring,
`tenantA\0x` is cut short to `tenantA`. So destroying one tenant's key could destroy another's, or miss its own. All
four models found this one.

**The version that went back to zero.** The event-sourcing practitioner and the claims auditor both found it. A stream's
version number is how two writers avoid overwriting each other. Metatron computed it from the events still in the
database. When old events were deleted to save space, a quiet stream whose events were all gone read as version 0, so
"create this stream only if it does not exist" could succeed twice.

**The backup that shipped nothing.** If the database path was a symbolic link, SQLite wrote its write-ahead log (the
`-wal` file that holds new writes) beside the real file. The backup code looked beside the link, found nothing, shipped
nothing, and reported itself caught up. Monitoring showed zero lag while the events existed only on the local disk.

**The false alarm.** The inspector tool's `verify` read a live database in several separate snapshots. A program
writing between them could make a healthy store report duplicate event ids, which is the alarm an operator is told to
treat as tampering.

## Fixing thirty faults

I grouped the thirty into thirteen batches by code area. The work turned up six more faults that met the bar, and
three more batches took them. Sixteen batches in all, each its own release. The reviewers read version 0.55.7. The
last fix shipped in 0.63.1.

Every batch took the same road, scaled to its size. A reader mapped what the change would touch and challenged my
outline. A builder wrote a plan, and a second agent checked it. A separate test writer wrote the proving tests first and
showed each one failing on the old code. Then came the build on its own branch, and an outside review by Codex, OpenAI's
coding agent. The larger batches then got a result review by Opus. Last came the docs, one review on the pull request,
and the landing.

## Where the new mistakes were

Fourteen batches had a result review. Seven came back broken and seven fine. Together they raised twenty-six must-fix
findings, and twenty-four of them were written or exposed by the batch's own change.

Most were words. The chain batch's review listed nine faults its change wrote or exposed, mostly sentences in messages
and docs that promised what the code did not do. The archive batch's review listed nine more, seven of them words only.

One was not words. In the inspector batch, an export path spelled through the Windows prefix `\\?\GLOBALROOT\` slipped
past the new check that keeps an export from writing over its own database. The repair's proving test watched a
61,440-byte database become 0 bytes before the cure.

Of the two findings that were not in the new code, one was a test run that had not happened yet. The other was in a
proof, not in the product, and it taught me the most.

## A test that cannot fail proves nothing

Metatron can stream its database to a backup store while it runs. The part of the code that does this is called the
pump. It copies new writes from SQLite's `-wal` file to the backup, and it reports how far the backup is safe. A backup
is a full copy, the base, followed by the writes shipped after it.

Two tests in the pump batch were meant to prove that the pump no longer calls a write safe before it has shipped it.
They passed on the old code too. The result review ran one of them against the old code ten times. Ten times it
reported eleven events safe and restored eleven. The old pump repaired the damage in the same pass, before the test
looked.

The fault only shows while the next full copy is still on its way to the backup. So the test writer paused that
upload. Now the old code reported eleven events safe and restored ten. One event it had called safe was missing from
the backup. Only then did the test prove anything.

A green test that cannot fail on the old code is decoration. After that, the long-path test in the restore batch and
the locked-keyring test in a later key batch were each run red on the old code before anyone trusted them.

## The last reviews still found real faults

After the result review and its repairs, each batch got one more review on its pull request. Most of those reviews still
found one to four real faults.

The pump batch's review found three. If the `-wal` shrank while the pump read it, the pump could take it for an empty
tail with nothing new; now it counts as broken, and the backup starts a fresh copy. The pump read the newest event
number before it read the new writes, so a truncation in between could mislead a restore; restore now checks the
highest number ever written. And the minimum a restore must reach could fall back as it walked through older copies;
now it only rises.

The keyring batch's review found a fault that changed while it was being looked at. On Linux, revoking a key means
proving that no keyring still holds it. A keyring that is locked cannot be searched, so the proof read the list of
keyrings before and after its search, but kept only the locked ones. KeePassXC, a password manager, can serve as the
Linux keyring. A KeePassXC database that someone unlocked in the middle of the search was dropped from the list, so the
revoke said done while the key was still readable. Now the proof keeps every keyring and its state from both reads,
and refuses when they differ.

Others were smaller but real. A rebuild that a new append overtook folded in events past the point it first read, then
declared itself done at the old point. A serializer that was meant to accept only default options still let some
options change the stored bytes. A failed export that could not delete its partial file said nothing, though that file
can hold readable plaintext; now it says so.

## The last batch

The pump batch's review also found an older fault. Destroying a key, a shred, adds no event, so the log's newest event
number does not move. A fresh full copy taken just before the shred looked as new as one taken after it. A restore
could choose it and bring the destroyed key back. That became the sixteenth batch, and it repeated the round's lesson
in miniature.

A checkpoint is SQLite folding the `-wal` into the main file. My first ruling let a checkpoint count as done once it
had copied every write, even with the `-wal` still in place. Codex showed that a half-finished first upload could then
lay old writes over the new copy, which undid the shred anyway. I withdrew the ruling: every full copy must follow a
checkpoint that empties the `-wal`.

The stricter rule opened a smaller window, and the pull request review found it. Another connection could empty the
`-wal` again before the pump's first read. That could drop a write the library had already called safe, or a shred.
The builder showed both with a throwaway program.

The cure was already in SQLite. The pump now keeps the copy's read snapshot open until the first new writes have
shipped, and no checkpoint can pass a reader that is still open.

## Smaller lessons

**Text tools eat backslashes.** The restore batch's Windows long-path prefix went into the code as `\?\` instead of
`\\?\`. With one backslash, the rename got a broken path, so a backup or restore on a long path threw. Even the commit
that fixed it lost a backslash in its message. The long-path test failed on the bad prefix and passed on the fix.

**A three-way merge leaves a third section.** Merging main into one batch gave conflicts that held the common base as
well as the two sides. Choosing a side is not enough. The base sections have to be stripped too, or they ship as text.

**Two green batches can disagree.** Twice, batches that passed alone failed together on main. Once, an older test
expected an error that the key batch now wraps on purpose. Once, the inspector batch's test expected a re-key to run
where the file's identity cannot be read, and the re-key batch refused it. The answer there was a ruling, not a patch:
where a platform cannot read file identities at all, compare the spelled paths and run.

**Faults travel between batches.** The restore batch's review found a pump fault, and the pump batch took it. Another
batch's pull request review found faults that belonged to the re-key and to restore, and those batches took them. A
batch boundary is my grouping, not the code's.

**My outline was a first guess.** In the shred batch I planned to cache a version counter that SQLite keeps, to save
one read of the key table. The reader challenged it and was right. The cache left other cached keys stale, and the read
it saved cost 1.20 microseconds against an append of about 1,084, about a thousandth. I withdrew it. In the replay
batch, my own edit damaged the builder's orders: a find-and-replace with an empty pattern put text before every
character, and the orders also carried a ruling meant for another batch. The builder noticed both, rebuilt the orders
and ignored the stray ruling, and I regenerated them.

## What I left open on purpose

Some faults have no cure that fits, or need a setup no machine here has. Each is written down with its reason.

On Linux keyrings:

- KeePassXC, by default, moves a deleted entry to its recycle bin. The search cannot see the bin, so a revoke says done
  while the key can still be restored from it. Nothing a keyring client can read tells a recycled entry from a deleted
  one. The docs tell users to delete that one recycled entry, never the whole bin.
- A KeePassXC database that is closed does not appear in the list of keyrings at all, so the proof cannot see that
  anything is locked.
- In a Flatpak or Snap sandbox, the Linux secret library can keep keys in its own file while the lock check asks the
  desktop's keyring. A locked keyring in the wrong place then makes a good revoke refuse. It fails by refusing, not by
  claiming success.
- A keyring that locks and unlocks again between the two reads goes unseen.
- The proof has no overall time limit.

On Windows keys: refusing a key file that is a link first follows the link to its end. Against an unreachable network
share, that took about 21 seconds, where the old code answered at once.

On backups:

- A backup store that writes no manifest keeps no record of how far a restore must reach, so restore cannot pass over a
  stale copy there.
- After a truncation that removes every event, the backup can briefly report more events safe than the log holds.
  Nothing is lost.
- The live reader of the `-wal` checks each write's markers but not its checksum, so a write torn by a crash in one rare
  spot can still ship.
- A second store opened on the same file without a backup still lets SQLite run its own checkpoints.
- A backup written before the last batch can still end in a stale copy, until the store is opened once with the fixed
  version.

On the inspector's export: if another program locks the partial file between its creation and Metatron's own lock, an
empty partial file is left behind. Cleanup goes by file name. A very long database path can still reach a log line
inside a .NET error message. An in-memory database still names its archive file, and the network-drive check reads a
`file:` path as a relative one.

## Appendix: what can no longer go wrong

I merged the sixteen batches into ten plain statements, by area.

1. **Backups** copy the files the database really uses, ship only writes that committed, never rest on a full copy
   older than a write they already shipped, and no longer hide a failed last upload when the store closes.
2. **Restore** builds and checks the copy to one side and swaps it in with a single rename, so a torn or stale copy
   never replaces good data.
3. **The signed chain** vouches only for what its own key signed, and an older version of the library refuses to write
   to a database a newer version made.
4. **A shred** reaches every store open on the same file, even when it races the first key being made for that stream.
5. **Key stores** hand back only a key that is safely on disk, and a revoke reports success only when it can prove the
   key is gone, refusing when a keyring is locked or a key file is a link.
6. **Archiving and cleanup** never overwrite an archive, refuse to report space reclaimed when SQLite blocked the step,
   keep a stream's version when its events are deleted, and never let a rebuild use events deleted while it read.
7. **The re-key tool** works on the file a link points to, tracks its working files by identity rather than by name,
   and counts a target as done only when six recorded facts about it match.
8. **Serialization** refuses frozen settings that would change the stored bytes, and refuses a second upgrade rule for
   the same old event type.
9. **The inspector tool** checks a store in one consistent snapshot, reads every payload format the store writes, never
   exports over its own database, keeps a path's query string out of its messages, and never deletes a partial file it
   did not create.
10. **A stream id** can no longer hold a NUL character or a broken Unicode pair, wherever events are added or erased.

The decision records in the repository hold the detail behind each fix and each open case.
