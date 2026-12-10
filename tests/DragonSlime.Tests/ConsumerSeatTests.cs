using DragonSlime.Composition;
using DragonSlime.Projection;
using DragonSlime.Verification;
using Metatron.Projections;
using Metatron.Sqlite;
using Metatron.Testing;

namespace DragonSlime.Tests;

/*
  The consumer-seat scenario: drive Metatron's PUBLIC API exactly as the game does, end to end, against a
  REAL encrypted SQLite file — the three uses in one test. Write a full session, "quit", reopen the
  encrypted file in a fresh store and fold it (state machine + save system), then time-travel to the
  midpoint (replay debugger).
*/
public sealed class ConsumerSeatTests
{
    [Fact]
    public void A_session_survives_the_encrypted_store_then_resumes_and_time_travels()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dragonslime-seat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = Path.Combine(dir, "seat.db");

        try
        {
            GameProjection live;
            long lastSequence;

            // 1) Drive a full session into a real, encrypted-at-rest SQLite store.
            using (var store = StoreComposition.Open(db, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
            {
                live = ReplayParity.RunSession(13, "Seat", DeterministicProfile.SessionId(13), store);
                lastSequence = store.LastSequence;
            }

            lastSequence.Should().BeGreaterThan(0);

            // 2) Reopen the encrypted file in a fresh store and fold it back (the save-system lesson).
            using (var reopened = StoreComposition.Open(db, new SystemClock(), new GuidIdGenerator()))
            {
                var folded = new GameProjection();
                new Replayer(reopened).Rebuild(folded);

                folded.StateSnapshot().Should().Be(live.StateSnapshot(),
                    "folding the reopened encrypted log must reproduce the live state");
                reopened.LastSequence.Should().Be(lastSequence);

                // 3) Time-travel to the midpoint (the same primitive inspect and the death recap use): the state there is
                // exactly the fold of the log's prefix up to it, not merely a fold that stopped at the right sequence.
                var midpoint = lastSequence / 2;
                var asOfMid = new Replayer(reopened).RebuildEphemeral(() => new GameProjection(), midpoint);
                asOfMid.Position.Should().Be(midpoint);
                var prefix = ReplayOracle.Fold(reopened.ReadFrom(0).Where(e => e.Sequence <= midpoint), () => new GameProjection());
                asOfMid.StateSnapshot().Should().Be(prefix.StateSnapshot(), "time travel lands on the prefix fold's state");
                asOfMid.StateSnapshot().Should().NotBe(folded.StateSnapshot(), "the midpoint is a different moment from the end");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
