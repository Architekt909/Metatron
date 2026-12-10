# Look at the past: time travel

You want the state as it was at some earlier moment: the board at turn 30, an account before a bad transfer, what
an agent knew at step 3. The log keeps every event in order, so you can fold the events up to any point and get the
exact state of that moment. This is called time travel, or replay to a sequence.

The code comes from [sample 04](https://github.com/Architekt909/Metatron/tree/main/samples/04-time-travel) and from
the sample game Slime & Sequence.

## The idea

Every event has a sequence: its place in the whole log, starting at 1. The state "as of sequence N" is what you get
when you fold events 1 to N and stop. Folding is deterministic, so the answer is the same every time you ask. It is
the real past state, not an estimate.

## Steps

### A throwaway view of the past

<xref:Metatron.Projections.Replayer.RebuildEphemeral*> makes a fresh projection with the function you pass, folds the
events up to `throughSequence` into it, and returns it. Nothing else changes:

[!code-csharp[](../../../../samples/04-time-travel/Program.cs#scenario-rebuild-ephemeral)]

Use this for a question you ask once, such as a tooltip that shows "your score one turn ago".

### Rewind a view you already have

<xref:Metatron.Projections.Replayer.RebuildTo*> rebuilds an existing projection to a sequence. A plain `Rebuild`
brings it back to the head:

[!code-csharp[](../../../../samples/04-time-travel/Program.cs#scenario-rebuild-to)]

### A game feature: the death recap

Slime & Sequence shows the hero's state one turn before the fatal turn. It finds the first event of the last turn
and rebuilds a throwaway state to the event before it:

[!code-csharp[](../../../../samples/DragonSlime/Cli/PlayCommand.cs#scenario-death-recap)]

Undo, kill cams and replays work the same way: pick a sequence, rebuild to it, draw.

### One stream at one point

The `Replayer` folds the whole log. To see one stream at a past point, read that stream and fold its events up to the
sequence yourself. [Record an AI agent's run](record-an-agent-run.md) shows this.

## Pitfalls

- **A fold that is not deterministic.** Time travel is exact only when `Apply` uses no clock, no random numbers and
  no network. Metatron cannot check this inside your code.
- **A truncated log.** If old events were removed with maintenance, a rebuild that needs them throws
  `TruncatedHistoryException` instead of returning a state with a missing start. Pass your snapshot store to
  `RebuildTo` or `RebuildEphemeral` so the rebuild can start from a snapshot that covers the removed events. See
  [Keep the database small](keep-the-database-small.md).
- **A sequence past the head.** That is allowed and gives the head state.
- **Rebuilding often on a long log.** Each rebuild folds from the start, or from the newest snapshot at or below the
  target when you pass a snapshot store. Save snapshots now and then if you rewind often.

## Read next

- [Inspect a database](inspect-a-database.md): look at the raw events behind a state from the command line.
- [Save a game](save-a-game.md): snapshots for faster loads.
- The design: [ADR-0009](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0009-replay-to-sequence-time-travel.md).
