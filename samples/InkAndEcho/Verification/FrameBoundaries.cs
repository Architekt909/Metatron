using InkAndEcho.Events;
using InkAndEcho.Projection;
using Metatron;
using Metatron.Security;
using Metatron.Serialization;

namespace InkAndEcho.Verification;

/*
  FrameBoundaries — which sequences are frames, defined once, for the replay command and the tests that assert
  against it (the screen-transcript golden and the time-travel test), so the golden cannot drift from the command.

  The rule: a frame is the last event of each turn, and the ending is a frame of its own. The engine writes the
  player's batch first and the Echo's answer second, and the live screen draws after both, so the last event of
  the turn is what the player saw.

  Turns are read from the payload, not inferred from kind and order. A turn writes as many `scribe.*` events as
  the player's action needs (taking the stairs writes a move and a descent; unlocking writes an unlock and a door),
  and no fixed set of kinds separates "starts a batch" from "continues one": `scribe.unlocked` is the first event
  of an unlock turn and the second event of a step-onto-a-door turn. Every turn-bearing event carries its turn
  number, and `CampaignState.TurnOf` is the switch the fold already uses to read it, so the frame selector and the
  fold cannot disagree about what a turn is.

  The tombstone law holds here too: a crypto-shredded payload is checked for before any typed read, exactly as the
  projection does, and contributes no turn. Its events extend the group they land in rather than opening one, so a
  torn-out chapter renders as the erasure it is instead of throwing — the log no longer knows how many turns
  happened in there, and this reports that rather than guessing.

  Four cases the rule handles by construction, each with a test:
    * A turn before the Echo wakes has no Echo event (it is dormant while turn <= GameRules.Lag), so its group ends
      on the player's own last event — which is precisely what the live screen showed.
    * A turn that writes several events is still one frame.
    * A catch appends `run.ended` after the Echo's close in the same turn, so the ending being its own frame yields
      two there: the turn, then the death. Deliberate — the death frame is the last thing live play draws.
    * An interrupted last turn (a crash between the player's batch and the Echo's reply) closes at end-of-log.

  The head: `chapter.entered` carries turn 0, so it is turn-bearing, and the fold to it is frame 1 — the board as it
  stood before the player moved, exactly the board the live loop draws before it accepts a key. What has no frame is
  `run.started` and `chapter.bound`, the two events that carry no turn at all.
*/
internal static class FrameBoundaries
{
    // The caller must have spoken the Oath first, and this is the one thing about this method that can surprise
    // you. A payload that is not a tombstone but is not readable either - a forged one - throws out of
    // DeserializePayload below, so a book that fails the tamper check must never reach here. `replay` returns
    // ExitCodes.Divergence on a broken chain before selecting frames, which is what makes that safe.
    //
    // Deliberately a throw rather than a skip: silently dropping an unreadable event would silently drop a frame,
    // and a replay missing a frame nobody can see is worse than one that refuses. The verb documented to survive
    // damage is `inspect`, which folds one line at a time for exactly this reason; `replay` fails closed instead.
    //
    // Cost: one deserialize per event, once per invocation. That is dwarfed by what the caller then does - each
    // frame re-folds the whole log - and the number `replay` prints times only the folds, as its own comment says.
    internal static IReadOnlyList<long> Of(IEnumerable<EventEnvelope> log, IEventSerializer serializer)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(serializer);

        var frames = new List<long>();
        int? turn = null;   // the turn of the group being built; null until the first turn-bearing event
        long? open = null;  // the last sequence seen inside that group

        foreach (var @event in log)
        {
            if (string.Equals(@event.Kind, GameEventKind.RunEnded, StringComparison.Ordinal))
            {
                // The ending closes whatever turn was open and is then a frame in its own right, so a catch's
                // death screen is never folded away into the turn that caused it.
                if (open is { } closed)
                    frames.Add(closed);
                frames.Add(@event.Sequence);
                open = null;
                turn = null;
                continue;
            }

            var at = TurnOf(@event, serializer);
            if (at is { } reached)
            {
                if (turn is { } building && reached != building && open is { } finished)
                    frames.Add(finished);
                turn = reached;
                open = @event.Sequence;
            }
            else if (open is not null)
            {
                // Turn-less by nature (an object event, an unknown kind) or turn-less by erasure (a tombstone):
                // either way it belongs to the turn already open and extends it.
                open = @event.Sequence;
            }
        }

        if (open is { } last)
            frames.Add(last);

        return frames;
    }

    // The tombstone law, first, before any typed read — the same order CampaignState.Apply uses and for the same
    // reason: a shredded payload is bytes nobody can read, and reaching for its turn would throw.
    private static int? TurnOf(EventEnvelope @event, IEventSerializer serializer) =>
        ShreddedPayload.IsShredded(@event.Payload)
            ? null
            : CampaignState.TurnOf(serializer.DeserializePayload(@event.Kind, @event.Payload));
}
