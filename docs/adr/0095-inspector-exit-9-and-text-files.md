# ADR-0095 - The inspector tells a missing chain key from tampering (exit 9), and a text file or folder from an encrypted database

**Status:** Accepted
**Date:** 2026-09-28
**Extends:** ADR-0039 (CLI error taxonomy) decisions 1 and 2, and ADR-0093 (every input ends in a documented exit
code). ADR-0039 receives a dated pointer to this record instead of an edit. Codes `0`–`8` keep their meaning.
**Builds on:** ADR-0016 (the inspector), ADR-0052 (keyed hash chain, the head anchor).

## Context

Two newcomers were given a fresh export of the repository and asked to evaluate it from its README, one on Windows
and one on Linux. Both ran `metatron verify` on the Quickstart's database without its chain key, as a newcomer does,
and both were told "FAIL - chain hash mismatch at sequence 1", exit `3`: the code for tampering. The database was
intact. A monitoring script would have raised a false alarm, and a newcomer reads it as the library's own sample
being corrupt. `verify --head` without the key said "recorded head sequence 4, found 4", which contradicts itself.

A key holder's check must never be talked out of its key. `ChainHash` is public, so anyone with write access and no
key can change a payload, recompute every link and the head anchor unkeyed, or garble them so that nothing
recomputes under any key. To a verifier holding the writer's key, such a forgery looks exactly like "this key does
not fit the chain" or "this chain is unkeyed". A tool that answered that with "the key is wrong" or "run without
the key" would steer the one person able to detect the forgery into a check that passes it.

The same runs found two open-classification slips. ADR-0039 decision 2 sends any file with a non-SQLite header of
100 bytes or more to "looks encrypted" (`5`); a plain text file, such as a README, is that, so the tool asked for a
key a text file cannot have. A folder was reported as "database not found" (`4`), although it exists.

## Decision

1. **Exit `9` means one thing: the chain is keyed and no chain key was given.** A keyed chain (ADR-0052) is a chain of
   message authentication codes (MACs): each link and the head anchor recompute only under the key the writer used,
   and a chance match has probability 2⁻²⁵⁶. When verification finds a mismatch that depends on the key, the tool
   asks the chain itself:
   - **No key given.** If a link or the anchor recomputes unkeyed, the chain is unkeyed and the mismatch is damage,
     exit `3`. If nothing recomputes unkeyed, the chain appears keyed, exit `9`, and the tool says the writer's key
     is needed. Nothing is lost by this: the check with the key then gives the real verdict.
   - **A key given.** Every chain or anchor mismatch is exit `3`, whatever else recomputes. When something recomputes
     under the key, the key is proved to be the writer's and the tool reports the mismatch as damage. When nothing
     does, the tool reports the failed check and names both causes, the safe reading first: the log was changed, or
     this is not the key the writer used; a check with the writer's key that fails means the log was changed. It
     never says the chain is unkeyed and never advises running without the key.

   Neither existing code fits `9`: `5` tells the caller to pass `--password`, and `7` (no chain) to pass
   `--allow-legacy`.
2. **A text file and a folder are "not a Metatron database", exit `6`.** Before the "looks encrypted" answer, the tool
   reads the first 4 KB: strict UTF-8 with no NUL and no control characters other than tab, line feed, vertical tab,
   form feed, carriage return and escape is text. Random-looking bytes pass that test with a probability below
   10⁻³⁰, so an encrypted database is still `5`. A folder is named as a folder, exit `6`.
3. **`--head` says what differs.** An anchor that disagrees with an unmoved head is reported as a MAC mismatch at that
   sequence, not as a sequence mismatch, and it is weighed the same way (1), using only the two newest links, so
   `--head` stays constant-time. A `--head` pass without a key carries the same "the chain is unkeyed" caveat as a
   full verify, because an unkeyed anchor is one anybody can recompute.

## Consequences

- A script that treated `3` as "tampering" no longer gets a false alarm for a missing key; it must handle `9`
  ("supply the writer's chain key"). Inputs whose code changed: a keyed chain verified without its key, `3` → `9`; a
  text file `5` → `6`; a folder `4` → `6`. Documented in the CHANGELOG (0.48.0), the adoption-surface spec and
  `--help`.
- **The accepted cost of decision 1: a wrong key reads as a failed check, exit `3`.** So does a key given for an
  unkeyed chain. The alternative, a "wrong key" code, is exactly what a forger without the key can manufacture, and a
  key holder must be able to trust a failed check more than a helpful guess. The message names the second cause, so an
  operator who passed the wrong key finds out without a false accusation, and the check with the writer's key settles
  it: `0` means the key was the mistake, `3` means the log was changed.
- One documented misreading remains, and only without a key: an unkeyed chain damaged in every link checked and in
  its anchor reads as keyed (`9`, not `3`). No accident produces that, and it hides nothing: whoever can rewrite every
  row of an unkeyed chain can simply recompute it, which is why ADR-0052 recommends a keyed chain.
- A foreign binary that is not text still reads as "looks encrypted" (`5`). Without the key that ambiguity is
  inherent (ADR-0039 decision 2).
