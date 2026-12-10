# ADR-0121: a stream id holds no NUL and no unpaired surrogate

**Status:** Accepted
**Date:** 2026-12-09
**Supersedes in part:** [ADR-0103](0103-crypto-shred-a-key-scope-within-a-stream.md): point 4's premise "A stream id is
an arbitrary non-blank string" (line 49), and the rejected alternative's clause "a stream id can be anything" (line
80). Both conclusions still hold, for a reason that changes: a text encoding with a U+0000 separator could no longer equal
a newly accepted stream id, but rows that older builds wrote may still hold such ids, so the BLOB encoding of a pair
stays. The rest of ADR-0103 stands.
[ADR-0066](0066-consumer-idempotency-key.md): its sentence "A retry carrying the same key hits the constraint and
returns a **defined idempotent result** (the existing sequence, a no-op success), never a duplicate row and never a
generic error" (line 11), for a retry whose stream id this ADR refuses. The rest of ADR-0066 stands.

## Context

A stream id names a stream's key in four places: the key-table row (TEXT), the additional authenticated data (AAD,
the id's UTF-8 bytes), the in-memory key cache (the .NET string), and the external key-encryption key (KEK) name
`metatron-scope-kek:<id>`. Up to 0.55.7, the only checks on a stream id were blank checks, so an id could hold U+0000
(NUL) or a UTF-16 surrogate that is not half of a well-formed pair.

Two encodings lose information on such ids.

1. `Encoding.UTF8` writes the bytes of U+FFFD for an unpaired surrogate. `"s-" + U+D83D` and `"s-" + U+D83E` give the
   same AAD. A log written by 0.55.7 stores such an id with U+FFFD in its place: its stream reads back, and decrypts,
   under the U+FFFD spelling. Two streams whose ids differ only in an unpaired surrogate shared one data key, so a shred
   of one destroyed the other's key, while the cache could keep the other's key live under its own spelling.
2. The libsecret and Keychain providers pass a key name to the native store as a NUL-terminated UTF-8 C string. So
   `RevokeScopeKey("tenantA" + U+0000 + "x")` on Linux or macOS named the KEK of stream `"tenantA"`.

Ordinary code reaches both. A stream id built by cutting a display name inside a non-BMP character ends in a lone high
surrogate, and JSON input can carry `"\u0000"`. ADR-0103 point 4 says the key address "cannot collide"; for these ids
it could.

## Decision

1. **One rule decides what can name a stream.** `EventData.ValidateStreamId(streamId, paramName)` is new and public,
   beside `EventData.ValidateKeyScope`. It throws `ArgumentNullException` for null, and `ArgumentException` for an
   empty string, a string that holds U+0000, or a string that holds a surrogate that is not half of a well-formed pair.
   Every other string passes: whitespace-only, U+FFFD, U+FFFF, other control characters, and well-formed pairs. The
   compiler fills `paramName` with the caller's argument expression.
2. **Every append refuses such an id.** `EventData.ValidateForAppend` applies the same private rule right after its
   blank check, and throws `ArgumentException` with `ParamName` `data`. Both stores already call it on every append
   overload, single, versioned and batch, before any key is minted or any row is written (`SqliteEventStore` and
   `InMemoryEventLog` alike). The async overloads run the same appends. A batch checks every event before it writes
   the first, so one such id refuses the whole batch.
3. **The four erasure calls refuse the same ids.** `ShredStreamKey(scope)` and `RevokeScopeKey(scope)` call
   `ValidateStreamId` in place of their old null-or-empty check. `ShredKeyScope(streamId, keyScope)` and
   `RevokeKeyScope(streamId, keyScope)` call it after their whitespace check. The call comes after the read-only check
   and before the shred or revoke, so a refused id writes no tombstone and revokes no KEK. A read-only store still
   refuses first, as read-only.
4. **Each entry keeps its blank rule.** An append still refuses a whitespace-only id with its old message.
   `ShredStreamKey` and `RevokeScopeKey` still accept one; the two pair calls still refuse one.
5. **The message names the fault, not the id.** It names the field or argument, the offending code unit as
   `U+XXXX`, and its index in UTF-16 code units. `ParamName` holds the caller's argument expression, so a caller who
   passes the id as a literal puts that literal's source text in the exception. For `"s-" + U+D83D` a door says "A stream id must not hold U+0000 or an
   unpaired UTF-16 surrogate; it holds U+D83D at index 2." When an id holds both faults, the lower index is reported.
6. **Nothing else validates.** Reads, the payload rewrite, the offline re-key and the key providers are unchanged.
   A row already stored is read and decoded as before, whatever its stream id holds.
7. **The rule uses the framework's decoder.** A vectorised `IndexOf` finds the NUL and `IndexOfAnyInRange` over
   U+D800 to U+DFFF finds each surrogate; `Rune.DecodeFromUtf16` judges each one, and any status but `Done` is an
   unpaired surrogate. .NET 10 has no `Utf16.IsValid`. The rule refuses; it never strips, replaces or normalizes.

## Why

- With no NUL and no unpaired surrogate, a stream id's UTF-8 bytes and its C-string form are whole and distinct for
  distinct ids. The key row, the AAD, the cache and the KEK name then agree, as ADR-0103 point 4 requires.
- Refusing at the one gate every append already passes removes the cause once. A fix at each lossy encoder would
  leave the next encoder open.
- Replacing a bad unit would make the same collision under another name, so the rule refuses.
- An erasure call under such an id names a key address that another stream may hold. Refusing it protects that
  stream.
- U+FFFD stays legal. A stream an older build wrote under a lone surrogate reads back with U+FFFD in its place, and its
  owner must still be able to append to it.
- The adapter must reach the rule, and the core already exposes `ValidateKeyScope` the same way. A public member
  needs no `InternalsVisibleTo` from the core to the adapter.

## Accepted residual

A stream that 0.55.7 or an older build wrote under an id that holds U+0000 stays readable, and `RewritePayload` still
rewrites its events by sequence. No erasure call can name it any more: all four refuse its id. A stream such a build
wrote under a lone surrogate is refused under that spelling too; the spelling the store reads back, with U+FFFD,
passes the rule.

Two streams that such a build wrote under ids differing only in an unpaired surrogate already share one stored
spelling. This change cannot split them.

The libsecret and Keychain providers still pass a key name to the native store as a NUL-terminated C string
(`LibsecretKeyProvider` and `MacKeychainKeyProvider`). A NUL-bearing stream id that an older build stored
under one of them keeps the external key it was given, which may be the KEK of the stream named by the text before
the NUL. The reads, the rewrite and the offline re-key still hand stored stream ids to the provider as they are.
This change does not cure that; it is a separate fix.

An append that an older build committed with an `IdempotencyKey` under such an id, and whose caller never saw the
result, is refused with `ArgumentException` when it is retried after the upgrade. The event stays stored. The caller
reads the stream to learn that it committed. Running the duplicate lookup before the rule would bind an id the rule
refuses, so the check stays first.

## Consequences

- (+) Two different stream ids that this build accepts get different key rows, AADs, cache entries and KEK names.
- (+) The in-memory double refuses the same ids with the same message, so a test against it sees what a SQLite store
  would do.
- (-) A consumer that cuts strings inside a surrogate pair, or passes NUL through from its input, now gets
  `ArgumentException` at the append. It must fix the id, for example by cutting on a `Rune` boundary.
- (-) The erasure and retry residuals above.
- (=) Each append scans its stream id once more: two vectorised searches, and the decoder runs only from the first
  surrogate. An id that passes allocates nothing. Not measured.
- (=) Proof: `tests/Metatron.Tests/StreamIdValidationTests.cs`, including a database written by 0.55.7
  (`tests/Metatron.Tests/Fixtures/LegacyDatabases/stream-ids-0.55.7.db`) that still reads, verifies, rewrites and
  appends, and refuses erasure by its NUL stream id. Its NUL ids are short; a long tail after a NUL may have been
  stored cut short by SQLite, and such a row then fails verification.
- **Versioning:** one public member, `EventData.ValidateStreamId`; no stored-format change. A minor bump on `0.x`,
  all four packages in lockstep.
