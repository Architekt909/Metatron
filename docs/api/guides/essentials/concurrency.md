# Two writers, one stream

When two writers decide something from the same state at the same moment, the second decision can rest on a state
that is already out of date. Append with an expected version, and the store accepts exactly one of the two. The
other gets a <xref:Metatron.ConcurrencyException>, reloads, decides again and retries.

## When you need it

A plain `Append` checks no version: the last writer wins. That is right for events that record facts nobody can contradict, such as "the
user clicked Save". It is wrong when the event depends on a decision made from earlier state: two requests that
each spend the last 10 credits of an account must not both succeed. For those, pass the version you read.

## The stream version

A stream's version is the sequence of its last event in the whole log, not a count of its events. Other streams'
events share the same sequence numbers, so the version of one stream can jump from 2 to 7. A stream with no events
is at version 0. Get the version from `store.StreamVersion(streamId)`, or from the `Sequence` of the event an
append returned. Never compute it yourself.

## Append with an expected version

`Append(data, expectedStreamVersion)` checks the version and appends in one atomic step. That holds against a
writer in another process too. When the stream has moved on, it writes nothing and throws `ConcurrencyException`,
which carries `StreamId`, `ExpectedStreamVersion` and `ActualStreamVersion`.

In sample 05, two writers read the same cart at version 0. The first one wins; the second one's append is refused:

[!code-csharp[](../../../../samples/05-optimistic-concurrency/Program.cs#conflict)]

## Reload and retry

Metatron has no automatic retry, because only your code knows whether its decision still holds. On a conflict:

1. read the stream again (or rebuild the projection the decision came from);
2. decide again from the new state, because the right answer may now be "no";
3. append with the new version.

[!code-csharp[](../../../../samples/05-optimistic-concurrency/Program.cs#retry)]

Put a limit on the number of retries. When other writers keep appending to the same stream, a retry loop with no
limit can run for a long time.

## Retry after an unclear failure: the idempotency key

Sometimes you cannot tell whether an append committed: the process stopped, or the call failed after the write.
Set `IdempotencyKey` on the `EventData` to an id that you reuse for every retry of the same append. If an event with
that key is already in the stream, a single-event append writes nothing and returns the stored event. The key is checked
before the version, so a retry of an append that did commit returns that event instead of a conflict.

## Contention is not a conflict

<xref:Metatron.StoreBusyException> is a different failure. It means another connection, usually a writer in another
process, held the database lock for longer than the busy timeout (`SqliteDatabaseOptions.BusyTimeoutMs`). Nothing
was written and your state is not stale: wait, then retry the same call. [Errors and what to do](errors.md) lists
it with the others.

## Things to know

- A batch append, `Append(IReadOnlyList<EventData>)`, is all or nothing, but it has no expected-version form.
- Several threads can share one store: the store already serializes its own appends. The expected version guards
  the decision your code makes from what it read, which no lock inside the store can see.

The deeper reasons are in
[ADR-0013](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0013-expected-version-append.md) (the
expected-version append) and
[ADR-0033](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0033-stream-version-is-the-head-sequence.md)
(why a version is a sequence, not a count).
