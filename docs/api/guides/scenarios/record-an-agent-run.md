# Record an AI agent's run

You run an AI agent: it thinks, calls tools, reads results and answers. When it does something surprising, you want
to see exactly what it did, step by step. When it crashes, you want to resume. When you change its code, you want a
test that fails if a recorded run now plays out differently. Record the run as an event stream.

The code comes from [sample 16](https://github.com/Architekt909/Metatron/tree/main/samples/16-agent-run).

## Steps

### 1. Record each step as an event, linked to its cause

The whole run is one stream. Every event carries two ids from the envelope:

- `CorrelationId`: which run the event belongs to. Here it is the run id.
- `CausationId`: the id of the event that directly caused this one. Here it is the previous step.

A small recorder stamps both and remembers the id the store returned:

[!code-csharp[](../../../../samples/16-agent-run/RunRecorder.cs#scenario-run-recorder)]

The store assigns each event's id, sequence and time when it appends, and returns them in the envelope. Metatron
never reads the payload: the shape of a thought or a tool call is yours.

`ReadByCorrelation(runId)` later returns every event of the run, across streams, through an index.
`ReadById(causationId)` fetches the cause of an event, so you can follow a chain of causes back, step by step.

### 2. Resume after a crash

The log is on disk, so a new process reads the run's stream and folds it back into the run's state:

[!code-csharp[](../../../../samples/16-agent-run/Program.cs#scenario-resume)]

The fold is a plain loop over the stream's events:

[!code-csharp[](../../../../samples/16-agent-run/Program.cs#scenario-fold-stream)]

### 3. See what the agent knew at step N

Fold only the events up to a sequence:

[!code-csharp[](../../../../samples/16-agent-run/Program.cs#scenario-step)]

This is time travel for one stream. [Look at the past](time-travel.md) covers the whole-log version.

### 4. Turn the run into a regression test

Write the run as a trace and compare a later run against it. The model's wording differs on every honest run, so
the mask ignores the payloads of the `agent.thought.v1` kind and compares everything else:

[!code-csharp[](../../../../samples/16-agent-run/Program.cs#scenario-golden)]

[Test code that uses Metatron](test-your-code.md) shows how to commit the trace as a golden file.

## Pitfalls

- **Model output inside the fold.** The fold must give the same state every time, so it must never call the model.
  Record the model's output as an event when it happens, and fold the event.
- **Secrets in the envelope.** Prompts, tool inputs and outputs can hold code, keys or user data. Keep them in the
  payload, which payload encryption covers, and keep stream ids, kinds and metadata free of secrets.
- **Masking more than the model's output.** Mask only the kinds whose payload truly varies. Tool calls and their
  results should match exactly.
- **One run per stream.** A stream per run keeps a resume and a time travel cheap: they read one stream, not the
  whole log.

## Read next

- [An audit log someone can trust](audit-log.md): prove that nobody changed the run afterwards.
- [Forget a user's data](forget-a-users-data.md): remove one user's runs.
- The design: [ADR-0011](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0011-envelope-correlation-causation-metadata.md)
  (correlation and causation ids).
