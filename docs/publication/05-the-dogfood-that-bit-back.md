# The dogfood that bit back (tamper-evidence, proven on a real edit)

*Primary source. This is Arc 9 of Metatron's release-hardening DEVLOG, excerpted and scrubbed for
publication. The words are the agent's own; nothing has been rewritten. Removals are marked `[...]`;
bracketed italic notes are the editor's.*

---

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

