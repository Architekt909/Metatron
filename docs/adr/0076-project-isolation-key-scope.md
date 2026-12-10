# ADR-0076 - Metatron: project-isolation key-name scoping

**Status:** Accepted · the "scope is NFC-normalized" decision is **superseded by ADR-0081** (the scope must be
ASCII; normalization is removed). Everything else here stands.
**Date:** 2026-06-21
**Builds on:** ADR-0001 (domain-agnostic core / opaque payloads), ADR-0014 (cross-platform key providers),
ADR-0031 (delegate key provider - the decorator precedent), ADR-0017/ADR-0025 (tamper-evident chain + head
anchor - the frozen canonical-encoding discipline mirrored here), ADR-0018/ADR-0061 (crypto-shredding /
per-stream key wrap + KEK double-wrap), ADR-0069 (AAD scope-binding for wrapped keys - orthogonal to key NAMES).

## Context
Every key a Metatron store needs is resolved THROUGH an `IKeyProvider` by a logical NAME: the chain HMAC key
(`metatron-chain`), the crypto-shredding payload master (`metatron-payload-master`), and the per-scope
external KEKs (`metatron-scope-kek:<stream-scope>`). The OS-keystore providers (ADR-0014) map that name to a
keystore entry: a `<name>.key` file under DPAPI, a `kSecAttrAccount` under the macOS Keychain, a Secret
Service attribute under Linux libsecret. The name is the ONLY thing that distinguishes one logical key from
another in the store.

That is a cross-project leak waiting to happen. A consumer ([internal project] finding C43) discovered that two Books
belonging to two DIFFERENT projects, opened on the same machine, resolve the SAME key names - so on
macOS/Linux they land on the SAME keystore entries, and one project's process can reach another project's
keys. The clean fix is project-scoped key names. But "namespace key names by an arbitrary scope" has nothing
to do with any consumer's domain - it is pure key-NAME plumbing - so hand-rolling it in the consumer would
force the NEXT consumer to re-invent it. This is the same mechanism/policy split as the ledger re-key
key-version decision (ADR-0075): the consumer owns the POLICY (what a scope IS - for [internal project], a project
identity; the legacy-global vs new-scoped Book lifecycle), the foundation owns the MECHANISM (the
deterministic, collision-proof, valid-everywhere name transform).

A namespacing transform is only safe if it has three properties at once, which is why this needs a
foundation decision rather than a `string.Concat`:
1. It must be **frozen and byte-stable across processes, OSes, and architectures** - a Book keyed under a
   scope can only reopen if the same `(scope, name)` resolves to the same keystore name everywhere, forever.
2. It must be **collision-proof** - `(scope "a", name "b-c")` must never map to the same name as
   `(scope "a-b", name "c")`, or two distinct logical keys would share one keystore entry.
3. It must remain a **valid keystore identifier on every platform** - the tightest constraint is the Windows
   DPAPI provider, which stores `<name>.key` and rejects `Path.GetInvalidFileNameChars()`; the runtime
   scope-KEK name `metatron-scope-kek:<scope>` already contains a `:`, illegal in a Windows filename.

A naive `scope + separator + name` scheme fails all three for an arbitrary caller scope (a project path
carries `/`, `\`, `:`; NFC-vs-NFD bytes differ across OSes; the `:` is an illegal filename char).

## Decision
Add ONE additive, opt-in primitive - a key-provider decorator that namespaces every key name by a
caller-supplied scope before delegating - built from two pieces:

- **`Metatron.Security.KeyNameScope.Resolve(string scope, string name)`** (pure, in the core, public): the
  FROZEN mapping. It NFC-normalizes the scope, then takes `SHA-256` over a domain-tagged, length-framed
  encoding and returns `"mtks1-" + lowercase-hex(digest)`:
  ```
  digest = SHA256( len32be("metatron:keyscope:v1\0") ‖ "metatron:keyscope:v1\0"
                 ‖ len32be(NFC(scope)) ‖ NFC(scope)
                 ‖ len32be(name)       ‖ name )      // all bytes UTF-8, lengths 4-byte big-endian
  result = "mtks1-" + ToHexStringLower(digest)        // 70 chars, drawn only from [a-z0-9-]
  ```
  This mirrors the `ChainHash` (ADR-0017/0025) frozen-encoding discipline exactly: a leading
  domain-separation tag, a 4-byte big-endian length prefix on every variable field. It is pinned by a
  known-answer golden so any framing drift fails the build.

- **`Metatron.Sqlite.ScopedKeyProvider`** (sealed `IRevocableKeyProvider`, beside the other concrete
  providers): the decorator. It wraps `(IKeyProvider inner, string scope)` and routes BOTH name-bearing entry
  points - `GetOrCreateKey` and `RevokeKey` - through `KeyNameScope.Resolve(scope, name)` before delegating.
  `CanRevoke` reflects the inner provider's real capability, so the store's runtime revocation gate
  (`payloadKeyProvider as IRevocableKeyProvider is { CanRevoke: true }`) observes the truth through the
  decorator. There is NO path by which an unscoped name reaches the inner provider - the silent unscoped key
  is exactly the leak this closes.

Why the scheme satisfies all three properties at once:
- **Byte-stable**: SHA-256 over big-endian-framed UTF-8 has no platform-dependent encoding;
  `ToHexStringLower` is culture-invariant.
- **Collision-proof**: the domain tag + per-field length prefixes make adjacent fields un-re-splittable
  (the `-` lives INSIDE a length-framed field, never a delimiter), exactly as `("ab","c") ≠ ("a","bc")` for
  the chain frame.
- **Valid everywhere**: `mtks1-` + 64 lowercase hex is a valid Windows filename, `kSecAttrAccount`, and
  libsecret attribute, well within every length limit; the `:` in the scope-KEK name is consumed harmlessly
  into the digest. Lowercase-only output also side-steps the case-folding collision a readable scheme would
  risk on a case-insensitive filesystem.
- **NFC-normalized scope**: a project-path scope returned decomposed (NFD) on macOS but composed (NFC) on
  Windows/Linux would otherwise split one project into two key namespaces; normalizing the scope (the name
  stays byte-exact - Metatron's own names are ASCII) closes that, baked into the frozen `v1`.

`KeyNameScope` never sees key MATERIAL - only the name - so there is nothing secret to zero. AAD scope-binding
(ADR-0069) is orthogonal: that AAD is computed inside the store from the STREAM scope and bound into the
AES-GCM tag, never stored, and is independent of the key NAME the provider receives - the two never collide.

Scope validation is fail-fast: an empty/whitespace scope is refused at construction and in `Resolve`
(`ArgumentException`). A silent identity decorator - a "scoped" provider that quietly namespaces nothing - is
the footgun a permissive empty scope would be, so it fails loud instead.

## Consequences
- (+) A consumer can give each project its own key namespace by wrapping its existing provider in one
  `ScopedKeyProvider` - Books under different scopes land on disjoint keystore entries, closing C43. [internal project]
  builds its project-isolation policy over this mechanism; the next consumer inherits it for free.
- (+) Purely ADDITIVE and opt-in. A provider you do NOT wrap is byte-for-byte unchanged - no existing Book's
  keystore mapping moves. The decorator is an `IRevocableKeyProvider`, so propagating crypto-erasure
  (ADR-0061) keeps working and is itself scoped: a revoke under scope A can never destroy scope B's key.
- (−) **The headline footgun, stated plainly:** wrapping the provider of a LIVE, previously-unscoped Book in
  a `ScopedKeyProvider` makes that Book unopenable, because its key names no longer resolve to the keys it was
  minted under. This is correct fail-closed behavior, NOT a bug - but a consumer migrating an existing Book
  under a scope must re-key it (ADR-0075 `RekeyAsync`) or start a fresh scoped Book; it must never silently
  swap a live ledger's provider for a scoped one and expect the old data back. Auto-scoping the DEFAULT
  provider would brick every existing consumer's mapping the same way a naive migration would - which is
  exactly why scoping is an opt-in wrapper a consumer chooses, never a default.
- (=) No schema change, no migration, no on-disk format change. `KeyNameScope` changes only the NAME the
  provider receives, never stored bytes, the chain encoding, wrap codecs, or the SQLite layer. Once a consumer
  ships a `mtks1-`-keyed Book, the `v1` mapping is a cross-consumer compatibility contract (like a published
  `kind`): a future `v2` must resolve old keys under `v1` or ship with a re-key - never silently rename.

**Versioning:** additive public API → minor bump.
