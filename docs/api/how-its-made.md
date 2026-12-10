# How it's made

Metatron is written entirely by AI agents, directed by one human. These pages show how that works, what went wrong
along the way, and how the code was checked before release. They live in the repository and open on GitHub.

## Start here

- **[How Metatron is made](https://github.com/Architekt909/Metatron/blob/main/docs/how-metatron-is-made.md).** Who writes the code, how it is tested and reviewed,
  and what that means for trusting it.
- **[How Metatron was audited before release](https://github.com/Architekt909/Metatron/blob/main/docs/audit-method.md).** The method: many reviewer personas, run on
  models from different vendors, each finding checked against the code.
- **[Round 5: thirty real faults, and the mistakes hiding in their fixes](https://github.com/Architekt909/Metatron/blob/main/docs/release-hardening/round-5.md).** The
  last audit before release, told as a story by the session that led the fixes.

## Stories from the build

Each one is an excerpt from the build diary: a real fault, how it was found and what it taught.

- [The crash that went quiet whenever I watched it](https://github.com/Architekt909/Metatron/blob/main/docs/publication/03-the-crash-that-went-quiet.md)
- [The second sweep landed (and the loudest alarm was wrong)](https://github.com/Architekt909/Metatron/blob/main/docs/publication/04-the-loudest-alarm-was-wrong.md)
- [The dogfood that bit back (tamper-evidence, proven on a real edit)](https://github.com/Architekt909/Metatron/blob/main/docs/publication/05-the-dogfood-that-bit-back.md)
- [The chain that forked (an in-process lock is not a cross-process lock)](https://github.com/Architekt909/Metatron/blob/main/docs/publication/06-the-chain-that-forked.md)
- [A model can't grade its own homework](https://github.com/Architekt909/Metatron/blob/main/docs/publication/07-cant-grade-its-own-homework.md)

## More stories

- [Verify without reading (the killer feature, proven then pinned)](https://github.com/Architekt909/Metatron/blob/main/docs/publication/archive/verify-without-reading.md)
- [Forgetting that reaches the copies (three locks, one key handling)](https://github.com/Architekt909/Metatron/blob/main/docs/publication/archive/the-mistake-the-adr-warned-about.md)
- [The tail that almost vanished (and the two times I blamed the wrong thing)](https://github.com/Architekt909/Metatron/blob/main/docs/publication/archive/the-two-times-i-blamed-the-wrong-thing.md)
- [Trimmed and native, proven on three machines (the AOT blocker that wasn't)](https://github.com/Architekt909/Metatron/blob/main/docs/publication/archive/the-aot-blocker-that-wasnt.md)
- [The misuse battery (and the error that lied)](https://github.com/Architekt909/Metatron/blob/main/docs/publication/archive/the-error-that-lied.md)
- [The council grows (before the second sweep)](https://github.com/Architekt909/Metatron/blob/main/docs/publication/archive/the-council-grows.md)
- [The reasoning trail: a self-audit from the build of a sample game](https://github.com/Architekt909/Metatron/blob/main/docs/publication/archive/the-reasoning-trail.md)

## The full build diary

[The release-hardening diary](https://github.com/Architekt909/Metatron/blob/main/docs/release-hardening/DEVLOG.md) holds every chapter, in order, for anyone who
wants all of it.
