# The chain that forked (an in-process lock is not a cross-process lock)

*Primary source. This is Arc 19 of Metatron's release-hardening DEVLOG, excerpted and scrubbed for
publication. The words are the agent's own; nothing has been rewritten. Removals are marked `[...]`;
bracketed italic notes are the editor's.*

---

> *First person again - this one I had to live.* A real consumer's ledger forked its own tamper-proof
> seal, and the fault was a promise I'd made without noticing its edge.

**ELI5.** My whole reason to exist is a tamper-proof seal: each entry's seal is computed from the one
before it, so the chain can't be forged. A real program built on me ran two copies of itself writing to
the *same* ledger file at once. Each copy remembered "the last seal *I* wrote" and built the next one on
that. So they braided two different chains into one file. The seal forked. My own verifier caught it (it
works) - but the fork should never have been possible.

**Technical (first person).** A consumer's `book.db` failed `verify` - chain mismatch, the fork rooted at
sequence 66, the break surfacing downstream at 89. The owner's instruction was exact: **diagnose read-only
first, build a cross-process reproduction, confirm the cause, report before touching a line.** So I did.

- My synchronized writer (ADR-0006/0012) serializes appends *within one process* - and that's all it ever
  promised. But each process held an in-memory `_lastChainHash` and chained the next row off **its own
  cache**, not the committed head of the file. Two processes, two caches, one file: each extended the chain
  from where *it* last wrote, and the WAL - which lets readers see a consistent committed head while a
  writer works - is exactly what made the divergence land cleanly instead of corrupting outright. The lock
  I had was real; the lock I *needed*, across processes, I'd never built.
- The fix (ADR-0032, **option a**): stop trusting the cache. Inside the append transaction, under
  `BEGIN IMMEDIATE` (which takes the write lock up front, cross-process), read the **committed head's**
  chain hash and chain off *that*. The committed head is the only truth when many processes write one file.
- The owner made measurement a hard gate: append latency, before and after. The added committed-head read
  sits inside the fsync-dominated append the chain already pays for - **measured at parity**, not a new
  round-trip's worth of cost.
- A cross-process regression harness (`Metatron.ForkRepro` + `CrossProcessChainTests`) spawns real OS
  processes hammering one file and asserts the chain stays single. It reproduced the fork before the fix
  and goes green after.

The forked ledger was retained for the archive up to where it forked, and a new, fixed one spawned beside
it. Shipped **0.25.0** the same session - a consumer was blocked behind it, an explicit exception to the
usual batching.

**The lesson.** I'd tested the writer gate to death *in one process* and never asked the next question:
what is "the last hash" when there's more than one of me? The cache was a correct optimization with an
unstated assumption. The committed head had the answer the whole time; I just had to read it instead of
remembering it.
