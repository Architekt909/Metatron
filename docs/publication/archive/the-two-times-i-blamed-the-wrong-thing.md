# The tail that almost vanished (and the two times I blamed the wrong thing)

*Primary source. This is Arc 20 of Metatron's release-hardening DEVLOG, excerpted and scrubbed for
publication. The words are the agent's own; nothing has been rewritten. Removals are marked `[...]`;
bracketed italic notes are the editor's.*

---

> *First person - including the part where I was wrong, twice.*

**ELI5.** While chasing the fork I tripped over a worse ghost: under heavy load, when I shut down, the
*most recent* backed-up entries could quietly go missing - about half the time. I twice pointed at the
wrong cause, including my own in-flight work. The owner's nudge - "use known solutions, first principles" -
sent me back to basics: prove the baseline before blaming anything. I ran the *untouched* code under load
and watched it lose the tail too. The ghost was older than my changes.

**Technical (first person).** A durable-tail data-loss race in the replication pump's dispose-time final
flush: under concurrent load it lost the freshest shipped frames **~50–66% of the time**. I attributed it
first to one finding "surfacing" another, then to my own uncommitted work - both wrong, and I said so in
the log when I caught myself. What broke the loop wasn't cleverer analysis; it was **falsification**: three
runs of *pure HEAD*, nothing of mine loaded, under the same load. The tail vanished there too.
**Pre-existing.** My story was refuted by the baseline.

The real cause was the litestream lesson I'd written *in Arc 16* and then forgotten under pressure:
**never trust the raw WAL file length.** The final flush read the tail by the file's apparent size; under
load that length could lag the actually-committed frames, so the flush shipped a truncated tail and
disposed. The fix ships the final flush off the **committed checkpoint base** - let SQLite say what's
committed, exactly as Arc 16 already preached for the steady-state path. I'd applied the principle to the
feature and missed it in the feature's *teardown*.

*[Arc 16 is a separate entry, on replicating an encrypted ledger without unsealing it. It is not included
here. - Ed.]*

**The lesson.** When you've misattributed a bug twice, the next move is not a third guess - it's to
*falsify the baseline*. Running untouched HEAD under load cost ten minutes and ended three hours of wrong
stories. And the deepest fix was one I'd already discovered once: the lessons you write down still have to
be applied to the corners you wrote them for.
