# Screen-transcript goldens: your log already recorded the screen

*A short idea with a disproportionate payoff, demonstrated in the Ink & Echo sample.*

## The ordinary version of this idea

Event sourcing is usually explained in terms of state. You store what *happened* - `scribe.moved`,
`key.taken`, `chapter.shredded` - and you get the current state by folding those events. Replay the log and
the state comes back. That is the whole pitch, and it is a good one.

Now add one condition that costs nothing if you design for it:

> **Rendering is a pure function of state.**

Given the same state, the renderer produces the same output. No clock, no random tips, no terminal-width
probe, no locale-formatted numbers. Just state in, screen out.

The moment that is true, something quietly larger follows.

## The consequence

If state is a fold of the log, and the screen is a function of state, then **the screen is a function of the
log**. Your append-only log did not only record what happened to your data. It can reproduce, for any recorded
turn, **the exact screen that state renders to** - and it can do that for as long as the log exists.

One honesty note, because it is the kind of thing that quietly turns a true claim into a false one. "The frames
the player saw" and "the frames a replay produces" are not automatically the same sequence, and **which event you
fold to decides whether they are**. Ink & Echo got this wrong first: it folded to each player action, which is
*before* that turn's antagonist replies, so every replayed frame showed the world one move behind the world the
player had been looking at - and the sample carried a paragraph in four files explaining the discrepancy instead
of fixing it. Folding to the turn's LAST event instead costs nothing and makes the two agree: measured on seed 8,
the same frame went from "9 away, 13 behind" to "8 away, 12 behind", which is what the live screen printed.

They still differ in LENGTH, and that part is honest rather than fixable: the live game drew 41 frames and the
transcript holds 42, the extra one being the state after the final turn, which the live loop never draws because
the run ended on it. So decide which of the two you are asserting, say so - and if you want the player's
sequence, fold to the end of the turn, not to the start of it.

You did not add a feature to get this. You did not store a single screenshot. It was already there, implied
by two properties you had for other reasons.

## Why this is more than a nice thought

Because it makes visual regressions **trivially testable**, which they normally are not.

The usual way to test "does it still look right" is to store an image and compare pixels. That brings
perceptual thresholds, anti-aliasing differences, font rendering, platform drift, and a steady drip of
flaky failures that teams eventually learn to ignore - which is the worst outcome, since an ignored test is
worse than no test.

A text frame has none of that. It is a string. Comparing two strings is exact, instant, and **binary**:
identical or not. And when it is not, the diff is readable by a human, because it is made of the same
characters that were on the screen.

So the test is simply:

1. Record a session - a real one, at a pinned seed.
2. Replay it from the log, rebuilding each frame.
3. Compare the whole thing against a committed transcript, character for character.

That is a complete visual regression suite, and it is a text file.

## What it caught here

Ink & Echo had 139 tests before this one. They covered the fold, replay parity, crash resume, adversarial
input, tamper refusal, crypto-shredding, upcasting. All of them assert **data**.

None of them could see the screen.

To prove that was a real gap rather than a theoretical one, we widened the gap between the map and the HUD
panel from two spaces to three - a single character, on every line, changing how the whole game looks.

**All 139 existing tests passed.** The screen golden failed immediately, and said this:

```
Golden 'inkandecho-seed-8-frames.txt' diverges at character 63.
expected …4) ---\n###############################  +- INK & ECHO  1/6 --------+\n#*      #
actual   …4) ---\n###############################   +- INK & ECHO  1/6 --------+\n#*      #
```

You can see the extra space. That is the entire appeal.

## The shape of it, if you want to build one

The implementation is `tests/InkAndEcho.Tests/ScreenTranscriptTests.cs` and it is about forty lines. The
interesting parts are the decisions, not the code.

**Pin everything the renderer can see.** Not just the obvious seed - also any player-supplied text that
reaches the screen. Ink & Echo renders the scribe's name into the HUD, so an unpinned name rewrites every
single frame. The same goes for the clock and the id generator, which Metatron already makes injectable
precisely so replay stays exact.

**Resolve the terminal profile; never detect it.** If the fixture depends on whether the test host happened
to have a console attached, it will pass locally and fail somewhere else. Pass the profile in explicitly.

**Keep colour out of the fixture.** Escape codes make the diff unreadable for the person the failure is
meant to help. Test the palette separately.

**Put a header on each frame.** The live replay output has no separator between frames, which is correct
for a human watching it scroll and wrong for a golden. With a header, a failure says `frame 27`. Without one,
it says `character 41,882`.

**Put a floor under the frame count.** A transcript built by a broken frame-boundary predicate is empty -
and an empty golden compared against empty output *passes*, while asserting nothing at all. Assert you
captured at least a plausible number of frames before you compare anything.

**Pick the cheap session.** Ink & Echo's seed 8 is 42 frames and 57 KB. Seed 6 - a full six-chapter campaign -
is 680 frames, still hundreds of kilobytes. The long one does not catch meaningfully more, and nobody thanks you for a
megabyte of fixture.

And note what happened to that second number while this document sat still: it read 842 until the frame rule
changed, and nothing failed, because there is no seed-6 golden to disagree with it. A count you quote about a
fixture you did NOT commit is the easiest kind of number to get quietly wrong - the fix is to compute it from the
committed trace in a test, which is what this repo now does.

## The part that is a little strange

A transcript like this is a complete, exact, reconstructable record of what was on screen at every recorded
turn, in order, from the beginning of a session to the end of it. Not a summary, not a sample. Every turn.

That is unremarkable for a program and quite strange for anything else. If you drive the game with an
automated player - which Ink & Echo supports, since the whole game is scriptable through stdin - the log you
get back lets you rebuild that player's view of any turn it played, which you can replay, diff against
another run, or step through long after the run is over. Nothing was captured to make that possible; the
log was going to exist anyway.

There is no equivalent for a person. We settle for their recollection.

## See also

- `samples/InkAndEcho/README.md` - the game this is demonstrated in, and its `replay` verb.
- **ADR-0002** - the record → replay → assert golden oracle this builds on.
