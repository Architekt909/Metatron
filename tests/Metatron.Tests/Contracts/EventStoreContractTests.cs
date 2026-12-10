using CsCheck;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests.Contracts;

/// <summary>
/// A store under test (the public <see cref="IEventWriter"/> + <see cref="IEventLog"/> seam a consumer holds)
/// plus the disposable that owns its resources — the SQLite temp file, or nothing for the in-memory double.
/// </summary>
internal interface IEventStoreContext : IDisposable
{
    IEventWriter Writer { get; }
    IEventLog Log { get; }
}

/// <summary>
/// Cross-implementation contract for the append/read port (Metatron ADR-0001/0005/0013). Every invariant
/// here is authored ONCE and inherited by BOTH <see cref="SqliteEventStoreContractTests"/> and
/// <see cref="InMemoryEventStoreContractTests"/>, so the real store and the in-memory double a consumer
/// tests against can never silently diverge. Tests enter only through the public ports — never a leaf.
/// </summary>
public abstract class EventStoreContractTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Create a fresh, empty store driven by the given deterministic clock + id generator.</summary>
    private protected abstract IEventStoreContext NewStore(IClock clock, IIdGenerator ids);

    private IEventStoreContext NewStore() => NewStore(new ManualClock(Origin), new MonotonicIdGenerator());

    private static EventData Data(int i, string? stream = null) => new()
    {
        StreamId = stream ?? "stream-" + (i % 3),
        Kind = "test.kind.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    // ─── Append & sequencing ──────────────────────────────────────────────────────────────

    [Fact]
    public void Append_assigns_a_globally_monotonic_one_based_sequence()
    {
        using var ctx = NewStore();
        ctx.Writer.Append(Data(0)).Sequence.Should().Be(1);
        ctx.Writer.Append(Data(1)).Sequence.Should().Be(2);
        ctx.Writer.Append(Data(2)).Sequence.Should().Be(3);
        ctx.Log.LastSequence.Should().Be(3);
    }

    [Fact]
    public void Append_stamps_id_and_time_and_round_trips_every_field_including_optionals()
    {
        using var ctx = NewStore();
        var data = new EventData
        {
            StreamId = "s-1",
            Kind = "test.kind.v1",
            Payload = """{"hello":"world"}""",
            SchemaVersion = 4,
            CorrelationId = "corr-1",
            CausationId = "cause-1",
            Metadata = """{"actor":"alice"}""",
        };

        var env = ctx.Writer.Append(data);

        env.Id.Should().Be("evt-1");        // MonotonicIdGenerator stamps evt-{n}
        env.Sequence.Should().Be(1);
        env.OccurredAt.Should().Be(Origin);  // from the injected clock, never wall-clock
        env.StreamId.Should().Be(data.StreamId);
        env.Kind.Should().Be(data.Kind);
        env.Payload.Should().Be(data.Payload);
        env.SchemaVersion.Should().Be(4);
        env.CorrelationId.Should().Be("corr-1");
        env.CausationId.Should().Be("cause-1");
        env.Metadata.Should().Be("""{"actor":"alice"}""");

        // The returned envelope is built from the input, so it alone proves nothing was stored: every read path
        // must hand back the same envelope, optionals included.
        var reads = new (string Path, IReadOnlyList<EventEnvelope?> Events)[]
        {
            ("ReadFrom", ctx.Log.ReadFrom()),
            ("ReadFrom(limit)", ctx.Log.ReadFrom(0, 1)),
            ("ReadStream", ctx.Log.ReadStream("s-1")),
            ("ReadLatest", ctx.Log.ReadLatest(1)),
            ("ReadStreamLatest", ctx.Log.ReadStreamLatest("s-1", 1)),
            ("ReadByCorrelation", ctx.Log.ReadByCorrelation("corr-1")),
            ("ReadById", [ctx.Log.ReadById(env.Id)]),
            ("ReadBySequence", [ctx.Log.ReadBySequence(env.Sequence)]),
        };
        foreach (var (path, events) in reads)
            events.Should().ContainSingle(path).Which.Should().BeEquivalentTo(env, path);
    }

    [Fact]
    public void OccurredAt_comes_from_the_clock_and_is_monotonic_as_the_clock_advances()
    {
        var clock = new ManualClock(Origin);
        using var ctx = NewStore(clock, new MonotonicIdGenerator());

        var first = ctx.Writer.Append(Data(0));
        clock.Advance(TimeSpan.FromSeconds(5));
        var second = ctx.Writer.Append(Data(1));

        first.OccurredAt.Should().Be(Origin);
        second.OccurredAt.Should().Be(Origin + TimeSpan.FromSeconds(5));
        second.OccurredAt.Should().BeOnOrAfter(first.OccurredAt);
    }

    [Trait("Category", "Property")]
    [Fact]
    [Trait("Category", "Release")] // 42 s on the Mac, suite of 2026-11-09
    public void Property_sequences_are_contiguous_strictly_increasing_and_id_order_matches_sequence_order()
    {
        Gen.Int[1, 60].Sample(n =>
        {
            using var ctx = NewStore();
            var envs = new List<EventEnvelope>(n);
            for (var i = 0; i < n; i++)
                envs.Add(ctx.Writer.Append(Data(i)));

            // Sequence is 1..n contiguous; the id stamped under the same gate advances in lockstep, so the
            // append (= id) order is exactly the sequence order — never reordered (ADR-0012).
            var sequencesOk = envs.Select(e => e.Sequence).SequenceEqual(Enumerable.Range(1, n).Select(i => (long)i));
            var idsOk = envs.Select(e => e.Id).SequenceEqual(Enumerable.Range(1, n).Select(i => "evt-" + i));
            return sequencesOk && idsOk;
        });
    }

    // ─── Optimistic concurrency / stream version (ADR-0013) ─────────────────────────────────

    [Fact]
    public void StreamVersion_is_zero_for_an_unseen_stream_then_tracks_only_that_streams_head_sequence()
    {
        using var ctx = NewStore();
        ctx.Log.StreamVersion("a").Should().Be(0);

        ctx.Writer.Append(Data(0, "a")); // sequence 1
        ctx.Writer.Append(Data(1, "a")); // sequence 2
        ctx.Writer.Append(Data(2, "b")); // sequence 3

        // The version is the global sequence of each stream's LAST event (ADR-0033), so "a" reads 2 and
        // "b" reads 3 — a per-stream count would have read 2 and 1. An unseen stream is at 0.
        ctx.Log.StreamVersion("a").Should().Be(2);
        ctx.Log.StreamVersion("b").Should().Be(3);
        ctx.Log.StreamVersion("c").Should().Be(0);
    }

    [Fact]
    public void Expected_version_zero_enforces_create_once_then_a_stale_expectation_throws()
    {
        using var ctx = NewStore();

        // version 0 == "this stream must not exist yet": the first write wins.
        ctx.Writer.Append(Data(0, "s"), expectedStreamVersion: 0).Sequence.Should().Be(1);

        // A second create-once attempt is stale (actual is now 1) and must fail loudly with the deltas.
        var act = () => ctx.Writer.Append(Data(1, "s"), expectedStreamVersion: 0);
        act.Should().Throw<ConcurrencyException>()
            .Where(e => e.StreamId == "s" && e.ExpectedStreamVersion == 0 && e.ActualStreamVersion == 1);
    }

    [Fact]
    public void Expected_version_append_succeeds_at_the_current_version_and_advances_it_by_one()
    {
        using var ctx = NewStore();
        for (var v = 0; v < 5; v++)
        {
            ctx.Writer.Append(Data(v, "s"), expectedStreamVersion: v).Sequence.Should().Be(v + 1);
            ctx.Log.StreamVersion("s").Should().Be(v + 1);
        }
    }

    [Fact]
    public void A_stale_expected_version_changes_nothing()
    {
        using var ctx = NewStore();
        ctx.Writer.Append(Data(0, "s"));
        var before = ctx.Log.LastSequence;

        var act = () => ctx.Writer.Append(Data(1, "s"), expectedStreamVersion: 0);

        act.Should().Throw<ConcurrencyException>();
        ctx.Log.LastSequence.Should().Be(before);          // no row leaked in
        ctx.Log.StreamVersion("s").Should().Be(1);
    }

    // ─── Read path (ADR-0005) ──────────────────────────────────────────────────────────────

    [Fact]
    public void ReadFrom_returns_everything_in_ascending_order_and_round_trips_all_fields()
    {
        var clock = new ManualClock(Origin);
        using var ctx = NewStore(clock, new MonotonicIdGenerator());
        var appended = new List<EventEnvelope>();
        for (var i = 0; i < 5; i++)
        {
            appended.Add(ctx.Writer.Append(Data(i)));
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        var read = ctx.Log.ReadFrom();

        read.Select(e => e.Sequence).Should().BeInAscendingOrder();
        read.Should().BeEquivalentTo(appended, o => o.WithStrictOrdering());
    }

    [Fact]
    public void ReadFrom_treats_after_sequence_as_exclusive()
    {
        using var ctx = NewStore();
        for (var i = 0; i < 4; i++)
            ctx.Writer.Append(Data(i));

        ctx.Log.ReadFrom(afterSequence: 2).Select(e => e.Sequence).Should().Equal(3L, 4L);
        ctx.Log.ReadFrom(afterSequence: 4).Should().BeEmpty();      // at head → empty
        ctx.Log.ReadFrom(afterSequence: 99).Should().BeEmpty();     // beyond head → empty, never throws
    }

    [Trait("Category", "Property")]
    [Fact]
    [Trait("Category", "Release")] // 63 s on the Mac, suite of 2026-11-09
    public void Property_paging_with_a_limit_composes_to_the_whole_log_with_no_gaps_or_overlaps()
    {
        Gen.Select(Gen.Int[0, 50], Gen.Int[1, 16]).Sample((total, pageSize) =>
        {
            using var ctx = NewStore();
            for (var i = 0; i < total; i++)
                ctx.Writer.Append(Data(i));

            // Walk the log a bounded page at a time, exactly as a projection catch-up would.
            var paged = new List<long>(total);
            long cursor = 0;
            while (true)
            {
                var page = ctx.Log.ReadFrom(cursor, pageSize);
                if (page.Count == 0)
                    break;
                page.Count.Should().BeLessThanOrEqualTo(pageSize);
                paged.AddRange(page.Select(e => e.Sequence));
                cursor = page[^1].Sequence;
            }

            // The concatenation of pages is exactly 1..total — no gap, no duplicate, no overlap.
            return paged.SequenceEqual(Enumerable.Range(1, total).Select(i => (long)i));
        });
    }

    [Fact]
    public void ReadFrom_with_a_non_positive_limit_is_empty()
    {
        using var ctx = NewStore();
        ctx.Writer.Append(Data(0));
        ctx.Log.ReadFrom(0, 0).Should().BeEmpty();
        ctx.Log.ReadFrom(0, -3).Should().BeEmpty();
        ctx.Log.ReadFrom(0, int.MinValue).Should().BeEmpty();   // not SQLite's "negative LIMIT = unbounded"
        ctx.Log.ReadFrom(0, int.MaxValue).Select(e => e.Sequence).Should().Equal(1L); // a limit past the head reads to it
    }

    [Fact]
    public void ReadStream_filters_by_ordinal_stream_id_in_ascending_order()
    {
        using var ctx = NewStore();
        ctx.Writer.Append(Data(0, "alpha"));
        ctx.Writer.Append(Data(1, "beta"));
        ctx.Writer.Append(Data(2, "alpha"));

        ctx.Log.ReadStream("alpha").Select(e => e.Sequence).Should().Equal(1L, 3L);
        ctx.Log.ReadStream("beta").Select(e => e.Sequence).Should().Equal(2L);
        ctx.Log.ReadStream("ALPHA").Should().BeEmpty();    // ordinal, case-sensitive
        ctx.Log.ReadStream("missing").Should().BeEmpty();
    }

    [Fact]
    public void ReadStream_treats_after_sequence_as_exclusive_within_the_stream()
    {
        using var ctx = NewStore();
        ctx.Writer.Append(Data(0, "s"));   // seq 1
        ctx.Writer.Append(Data(1, "s"));   // seq 2
        ctx.Writer.Append(Data(2, "s"));   // seq 3

        ctx.Log.ReadStream("s", afterSequence: 1).Select(e => e.Sequence).Should().Equal(2L, 3L);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("with space")]
    [InlineData("ünïçødé-🔑")]
    [InlineData("looks/like/a/path")]
    [InlineData("""{"json":"ish"}""")]
    public void ReadStream_round_trips_unusual_but_legal_stream_ids(string streamId)
    {
        // Opaque, non-blank stream ids round-trip exactly (ADR-0001). Empty/whitespace are NOT legal — see
        // Append_rejects_a_null_blank_or_whitespace_stream_id_or_kind below.
        using var ctx = NewStore();
        ctx.Writer.Append(Data(0, streamId));
        ctx.Writer.Append(Data(1, "other"));

        ctx.Log.ReadStream(streamId).Should().ContainSingle()
            .Which.StreamId.Should().Be(streamId);
        ctx.Log.StreamVersion(streamId).Should().Be(1); // version = the (sole) event's sequence
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    [InlineData("\n")]
    public void Append_rejects_a_null_blank_or_whitespace_stream_id_or_kind(string? blank)
    {
        // Contract for both implementations: StreamId and Kind must be non-blank. `required` only forces them to be
        // SET at compile time; "" and whitespace satisfy it, and a null gets past it at runtime (reflection, `null!`).
        // Each is refused before any storage is touched, with an ArgumentException naming the offending field, so a
        // null never reaches the SQLite NOT NULL constraint as a raw provider error, and nothing is written.
        using var ctx = NewStore();

        var badStream = new EventData { StreamId = blank!, Kind = "k", Payload = "{}", SchemaVersion = 1 };
        var badKind = new EventData { StreamId = "s", Kind = blank!, Payload = "{}", SchemaVersion = 1 };

        ((Action)(() => ctx.Writer.Append(badStream))).Should().Throw<ArgumentException>().WithMessage("*StreamId must be*");
        ((Action)(() => ctx.Writer.Append(badStream, 0))).Should().Throw<ArgumentException>().WithMessage("*StreamId must be*");
        ((Action)(() => ctx.Writer.Append(badKind))).Should().Throw<ArgumentException>().WithMessage("*Kind must be*");
        ((Action)(() => ctx.Writer.Append(badKind, 0))).Should().Throw<ArgumentException>().WithMessage("*Kind must be*");

        ctx.Log.LastSequence.Should().Be(0, "a rejected append writes nothing");
    }

    [Fact]
    public void ReadLatest_returns_the_newest_tail_in_ascending_order()
    {
        using var ctx = NewStore();
        for (var i = 0; i < 5; i++)
            ctx.Writer.Append(Data(i));

        ctx.Log.ReadLatest(2).Select(e => e.Sequence).Should().Equal(4L, 5L);
        ctx.Log.ReadLatest(99).Select(e => e.Sequence).Should().Equal(1L, 2L, 3L, 4L, 5L); // clamps to total
        ctx.Log.ReadLatest(int.MaxValue).Select(e => e.Sequence).Should().Equal(1L, 2L, 3L, 4L, 5L);
        ctx.Log.ReadLatest(0).Should().BeEmpty();
        ctx.Log.ReadLatest(-1).Should().BeEmpty();
        ctx.Log.ReadLatest(int.MinValue).Should().BeEmpty();
    }

    [Fact]
    public void ReadStreamLatest_returns_the_newest_tail_of_one_stream_ascending_bounded_and_isolated()
    {
        using var ctx = NewStore();
        ctx.Writer.Append(Data(0, "target")); // seq 1
        ctx.Writer.Append(Data(1, "target")); // seq 2
        ctx.Writer.Append(Data(2, "target")); // seq 3
        for (var i = 0; i < 20; i++)
            ctx.Writer.Append(Data(i, "noise")); // seq 4..23 — the newest GLOBAL rows belong to another stream

        // Newest two of "target" ONLY, ascending — never a "noise" row, and never short because globally-newer
        // rows belong elsewhere (the exact case global ReadLatest gets wrong, ADR-0077).
        var latest = ctx.Log.ReadStreamLatest("target", 2);
        latest.Select(e => e.Sequence).Should().Equal(2L, 3L);
        latest.Should().OnlyContain(e => e.StreamId == "target");

        ctx.Log.ReadStreamLatest("target", 99).Select(e => e.Sequence).Should().Equal(1L, 2L, 3L); // min(count, len)
        ctx.Log.ReadStreamLatest("target", 0).Should().BeEmpty();
        ctx.Log.ReadStreamLatest("target", -1).Should().BeEmpty();  // not SQLite's "negative LIMIT = unbounded"
        ctx.Log.ReadStreamLatest("missing", 5).Should().BeEmpty();
        ctx.Log.ReadStreamLatest("TARGET", 5).Should().BeEmpty();   // ordinal, case-sensitive
    }

    [Fact]
    public void Stream_reads_reject_a_null_stream_id()
    {
        using var ctx = NewStore();
        ((Action)(() => ctx.Log.ReadStream(null!))).Should().Throw<ArgumentNullException>().WithParameterName("streamId");
        ((Action)(() => ctx.Log.ReadStreamLatest(null!, 3))).Should().Throw<ArgumentNullException>().WithParameterName("streamId");
    }

    [Fact]
    public void An_empty_store_reads_empty_everywhere_and_has_last_sequence_zero()
    {
        using var ctx = NewStore();
        ctx.Log.LastSequence.Should().Be(0);
        ctx.Log.ReadFrom().Should().BeEmpty();
        ctx.Log.ReadFrom(0, 10).Should().BeEmpty();
        ctx.Log.ReadStream("anything").Should().BeEmpty();
        ctx.Log.ReadLatest(5).Should().BeEmpty();
        ctx.Log.ReadStreamLatest("anything", 5).Should().BeEmpty();   // ADR-0077
        ctx.Log.ReadBySequence(1).Should().BeNull();                  // ADR-0077
        ctx.Log.StreamVersion("anything").Should().Be(0);
    }

    [Fact]
    public void Append_rejects_a_null_event_data_on_both_overloads()
    {
        using var ctx = NewStore();
        ((Action)(() => ctx.Writer.Append((EventData)null!))).Should().Throw<ArgumentNullException>().WithParameterName("data");
        ((Action)(() => ctx.Writer.Append(null!, 0))).Should().Throw<ArgumentNullException>().WithParameterName("data");
        ctx.Log.LastSequence.Should().Be(0, "a rejected append writes nothing");
    }

    // ─── Batch append (ADR-0056) ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void Batch_append_assigns_contiguous_sequences_and_returns_envelopes_in_order()
    {
        using var ctx = NewStore();
        var batch = new[] { Data(0, "a"), Data(1, "b"), Data(2, "a") };

        var envelopes = ctx.Writer.Append(batch);

        envelopes.Select(e => e.Sequence).Should().Equal(1L, 2L, 3L);
        envelopes.Select(e => e.StreamId).Should().Equal("a", "b", "a");
        ctx.Log.LastSequence.Should().Be(3);
        ctx.Log.ReadFrom().Should().BeEquivalentTo(envelopes, o => o.WithStrictOrdering());
    }

    [Fact]
    public void Batch_append_produces_the_same_log_as_appending_the_same_events_one_by_one()
    {
        // Determinism: the single writer assigns sequence the same way regardless of arrival shape, so one
        // batch of N is observably identical to N single appends through the public read port (ADR-0056).
        using var batched = NewStore();
        using var singly = NewStore();
        var data = Enumerable.Range(0, 12).Select(i => Data(i)).ToList();

        batched.Writer.Append(data);
        foreach (var d in data)
            singly.Writer.Append(d);

        batched.Log.ReadFrom().Should().BeEquivalentTo(singly.Log.ReadFrom(), o => o.WithStrictOrdering());
    }

    [Fact]
    public void Batch_append_is_all_or_nothing_when_an_event_is_invalid()
    {
        using var ctx = NewStore();
        ctx.Writer.Append(Data(0)); // seq 1 — a pre-existing event the failed batch must leave untouched

        var bad = new[]
        {
            Data(1),
            new EventData { StreamId = "s", Kind = "  ", Payload = "{}", SchemaVersion = 1 }, // blank Kind
            Data(2),
        };

        ((Action)(() => ctx.Writer.Append(bad))).Should().Throw<ArgumentException>();
        ctx.Log.LastSequence.Should().Be(1, "a failed batch is all-or-nothing — none of its events are written");
        ctx.Log.ReadFrom().Should().ContainSingle().Which.Sequence.Should().Be(1);
    }

    [Fact]
    public void Batch_append_of_an_empty_list_is_a_no_op()
    {
        using var ctx = NewStore();
        ctx.Writer.Append([]).Should().BeEmpty();
        ctx.Log.LastSequence.Should().Be(0, "an empty batch consumes no sequence and writes nothing");
    }

    [Fact]
    public void Batch_append_rejects_a_null_batch_and_a_null_element()
    {
        using var ctx = NewStore();
        ((Action)(() => ctx.Writer.Append((IReadOnlyList<EventData>)null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => ctx.Writer.Append(new EventData[] { Data(0), null! }))).Should().Throw<ArgumentNullException>();
        ctx.Log.LastSequence.Should().Be(0, "a rejected batch writes nothing");
    }

    [Trait("Category", "Property")]
    [Fact]
    [Trait("Category", "Release")] // 47 s on the Mac, suite of 2026-11-09
    public void Property_batch_and_single_appends_interleave_into_one_contiguous_sequence()
    {
        // A mix of single and batch appends (a 0 in the sizes array means a single append) still yields a
        // globally contiguous 1..N sequence with no gaps or duplicates (ADR-0056).
        Gen.Int[0, 6].Array[1, 8].Sample(batchSizes =>
        {
            using var ctx = NewStore();
            var total = 0;
            var counter = 0;
            foreach (var size in batchSizes)
            {
                if (size == 0)
                {
                    ctx.Writer.Append(Data(counter++));
                    total += 1;
                }
                else
                {
                    var batch = Enumerable.Range(0, size).Select(_ => Data(counter++)).ToList();
                    ctx.Writer.Append(batch);
                    total += size;
                }
            }

            return ctx.Log.ReadFrom().Select(e => e.Sequence)
                .SequenceEqual(Enumerable.Range(1, total).Select(i => (long)i));
        });
    }

    // ─── Consumer idempotency key (ADR-0066) ───────────────────────────────────────────────────────────

    private static EventData Keyed(string stream, string key, int i = 0) => new()
    {
        StreamId = stream,
        Kind = "test.kind.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
        IdempotencyKey = key,
    };

    [Fact]
    public void Idempotent_append_returns_the_existing_event_instead_of_writing_a_duplicate()
    {
        using var ctx = NewStore();
        var first = ctx.Writer.Append(Keyed("s", "req-1", 0));

        // A retry carries the same (stream, key) but a "different" payload — it still dedups and returns the
        // ORIGINAL event (its sequence/id/payload), never a second row (ADR-0066).
        var retry = ctx.Writer.Append(Keyed("s", "req-1", 999));

        retry.Sequence.Should().Be(first.Sequence);
        retry.Id.Should().Be(first.Id);
        retry.Payload.Should().Be(first.Payload);
        ctx.Log.LastSequence.Should().Be(1, "the retry is a defined no-op — no second row");
    }

    [Fact]
    public void Distinct_idempotency_keys_produce_distinct_events()
    {
        using var ctx = NewStore();
        var a = ctx.Writer.Append(Keyed("s", "k1"));
        var b = ctx.Writer.Append(Keyed("s", "k2"));
        b.Sequence.Should().Be(a.Sequence + 1);
        ctx.Log.LastSequence.Should().Be(2);
    }

    [Fact]
    public void A_null_idempotency_key_never_dedups_so_keyless_appends_coexist()
    {
        using var ctx = NewStore();
        ctx.Writer.Append(Data(0, "s"));   // no key
        ctx.Writer.Append(Data(1, "s"));   // no key — must NOT collide with the first
        ctx.Log.LastSequence.Should().Be(2);
    }

    [Fact]
    public void Idempotency_keys_are_scoped_per_stream()
    {
        using var ctx = NewStore();
        var a = ctx.Writer.Append(Keyed("stream-a", "same"));
        var b = ctx.Writer.Append(Keyed("stream-b", "same"));
        // The same key in a different stream is a distinct event — the unique constraint is (stream, key).
        b.Sequence.Should().Be(a.Sequence + 1);
        ctx.Log.LastSequence.Should().Be(2);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void A_blank_idempotency_key_is_rejected(string blank)
    {
        using var ctx = NewStore();
        ((Action)(() => ctx.Writer.Append(Keyed("s", blank)))).Should().Throw<ArgumentException>().WithMessage("*IdempotencyKey must be*");
        ctx.Log.LastSequence.Should().Be(0, "a rejected append writes nothing");
    }

    [Fact]
    public void Idempotent_append_on_the_expected_version_path_dedups_instead_of_a_false_conflict()
    {
        using var ctx = NewStore();
        var first = ctx.Writer.Append(Keyed("s", "req"), expectedStreamVersion: 0);

        // The retry's expected version (0) is now stale (the stream advanced to 1), but the key says "same
        // append" — it must DEDUP and return the existing event, NOT throw ConcurrencyException (ADR-0066: the
        // idempotency check runs before the version check).
        var retry = ctx.Writer.Append(Keyed("s", "req"), expectedStreamVersion: 0);

        retry.Sequence.Should().Be(first.Sequence);
        ctx.Log.LastSequence.Should().Be(1);
    }

    [Fact]
    public void Batch_append_enforces_idempotency_key_uniqueness_all_or_nothing()
    {
        using var ctx = NewStore();
        ctx.Writer.Append(Keyed("s", "dup")); // seq 1 — already-committed key

        // A batch reusing the committed key fails (batch does not dedup-skip), all-or-nothing — nothing written.
        var batch = new[] { Data(1, "s"), Keyed("s", "dup", 2) };
        ((Action)(() => ctx.Writer.Append(batch))).Should().Throw<InvalidOperationException>().WithMessage("*idempotency*");
        ctx.Log.LastSequence.Should().Be(1, "the failed batch wrote nothing");
    }

    [Fact]
    public void Batch_append_rejects_a_key_duplicated_within_the_batch()
    {
        using var ctx = NewStore();
        var batch = new[] { Keyed("s", "x", 0), Keyed("s", "x", 1) };
        ((Action)(() => ctx.Writer.Append(batch))).Should().Throw<InvalidOperationException>().WithMessage("*idempotency*");
        ctx.Log.LastSequence.Should().Be(0, "the failed batch wrote nothing");
    }

    [Trait("Category", "Property")]
    [Fact]
    [Trait("Category", "Release")] // 16 s on the Mac, suite of 2026-11-09
    public void Property_retrying_a_keyed_append_is_write_once()
    {
        // Any number of retries of the same (stream, key) append collapse to exactly ONE row at one sequence.
        Gen.Int[1, 20].Sample(retries =>
        {
            using var ctx = NewStore();
            var data = Keyed("s", "req");
            var sequences = new HashSet<long>();
            for (var i = 0; i < retries; i++)
                sequences.Add(ctx.Writer.Append(data).Sequence);
            return sequences.Count == 1 && ctx.Log.LastSequence == 1;
        });
    }

    // ─── Correlation / causation read ports (ADR-0057) ─────────────────────────────────────────────────

    private static EventData Correlated(string stream, string? correlationId, int i = 0) => new()
    {
        StreamId = stream,
        Kind = "test.kind.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
        CorrelationId = correlationId,
    };

    [Fact]
    public void ReadByCorrelation_returns_all_events_of_one_correlation_across_streams_in_order()
    {
        using var ctx = NewStore();
        ctx.Writer.Append(Correlated("a", "flow-1", 0)); // seq 1
        ctx.Writer.Append(Correlated("b", "flow-2", 1)); // seq 2
        ctx.Writer.Append(Correlated("c", "flow-1", 2)); // seq 3

        ctx.Log.ReadByCorrelation("flow-1").Select(e => e.Sequence).Should().Equal(1L, 3L);
        ctx.Log.ReadByCorrelation("flow-2").Select(e => e.Sequence).Should().Equal(2L);
        ctx.Log.ReadByCorrelation("missing").Should().BeEmpty();
    }

    [Fact]
    public void ReadByCorrelation_never_returns_null_correlation_events()
    {
        using var ctx = NewStore();
        ctx.Writer.Append(Correlated("s", correlationId: null, 0)); // no correlation — must be excluded
        ctx.Writer.Append(Correlated("s", "c", 1));
        ctx.Log.ReadByCorrelation("c").Select(e => e.Sequence).Should().Equal(2L);
    }

    [Fact]
    public void ReadById_returns_the_single_event_or_null_when_absent()
    {
        using var ctx = NewStore();
        var e1 = ctx.Writer.Append(Data(0));
        var e2 = ctx.Writer.Append(Data(1));

        ctx.Log.ReadById(e1.Id).Should().BeEquivalentTo(e1);
        ctx.Log.ReadById(e2.Id).Should().BeEquivalentTo(e2);
        ctx.Log.ReadById("no-such-id").Should().BeNull();
    }

    [Fact]
    public void ReadBySequence_returns_the_event_at_that_position_or_null_outside_the_log()
    {
        using var ctx = NewStore();
        var e1 = ctx.Writer.Append(Data(0));
        var e2 = ctx.Writer.Append(Data(1));

        ctx.Log.ReadBySequence(1).Should().BeEquivalentTo(e1);
        ctx.Log.ReadBySequence(2).Should().BeEquivalentTo(e2);
        ctx.Log.ReadBySequence(3).Should().BeNull();    // one past the head
        ctx.Log.ReadBySequence(0).Should().BeNull();    // 1-based: sequence 0 never exists
        ctx.Log.ReadBySequence(-1).Should().BeNull();   // negative never exists, never throws

        // The by-sequence twin returns the SAME envelope ReadById does for that event (ADR-0077).
        ctx.Log.ReadBySequence(e1.Sequence).Should().BeEquivalentTo(ctx.Log.ReadById(e1.Id));
    }

    [Fact]
    public void Correlation_and_id_reads_reject_null_arguments()
    {
        using var ctx = NewStore();
        ((Action)(() => ctx.Log.ReadByCorrelation(null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => ctx.Log.ReadById(null!))).Should().Throw<ArgumentNullException>();
    }

    [Trait("Category", "Property")]
    [Fact]
    [Trait("Category", "Release")] // 29 s on the Mac, suite of 2026-11-09
    public void Property_bounded_and_stream_reads_are_slices_of_the_full_log()
    {
        // Every bounded and per-stream read is anchored to ReadFrom(0), the full ascending log: ReadStream is its
        // per-stream subsequence, ReadStreamLatest(s, k) that subsequence's k-tail, ReadLatest(k) its k-suffix,
        // ReadFrom(after, limit) its capped forward page, and ReadBySequence its point lookup. Each parameter runs
        // from 0 to one past the longest log, so empty, partial, exact and oversized requests are all generated.
        const int MaxLogLength = 40;
        static IEnumerable<long> Seqs(IEnumerable<EventEnvelope> events) => events.Select(e => e.Sequence);

        var gen =
            from streams in Gen.Int[0, 4].List[0, MaxLogLength]
            from k in Gen.Int[0, MaxLogLength + 1]
            from after in Gen.Long[0, MaxLogLength + 1]
            from limit in Gen.Int[0, MaxLogLength + 1]
            select (streams, k, after, limit);

        gen.Sample(x =>
        {
            using var ctx = NewStore();
            foreach (var s in x.streams)
                ctx.Writer.Append(Data(0, "s" + s));

            var all = ctx.Log.ReadFrom(0);

            if (!Seqs(ctx.Log.ReadLatest(x.k)).SequenceEqual(Seqs(all.Skip(Math.Max(0, all.Count - x.k)))))
                return false;

            var expectedPage = all.Where(e => e.Sequence > x.after).Take(x.limit);
            if (!Seqs(ctx.Log.ReadFrom(x.after, x.limit)).SequenceEqual(Seqs(expectedPage)))
                return false;

            // Every stream id the generator can produce, including ones this log never wrote (read as empty).
            for (var pick = 0; pick <= 4; pick++)
            {
                var stream = "s" + pick;
                var expectedStream = all.Where(e => string.Equals(e.StreamId, stream, StringComparison.Ordinal)).ToList();
                if (!Seqs(ctx.Log.ReadStream(stream)).SequenceEqual(Seqs(expectedStream)))
                    return false;
                var expectedTail = expectedStream.Skip(Math.Max(0, expectedStream.Count - x.k));
                if (!Seqs(ctx.Log.ReadStreamLatest(stream, x.k)).SequenceEqual(Seqs(expectedTail)))
                    return false;
            }

            // ReadBySequence(seq) hits every position; one past the head is null.
            for (long seq = 1; seq <= all.Count; seq++)
            {
                if (ctx.Log.ReadBySequence(seq)?.Sequence != seq)
                    return false;
            }

            return ctx.Log.ReadBySequence(all.Count + 1) is null;
        });
    }
}

/// <summary>Runs the <see cref="EventStoreContractTests"/> battery against the in-memory double.</summary>
public sealed class InMemoryEventStoreContractTests : EventStoreContractTests
{
    private sealed class Context(InMemoryEventLog log) : IEventStoreContext
    {
        public IEventWriter Writer => log;
        public IEventLog Log => log;
        public void Dispose() { }   // nothing to release
    }

    private protected override IEventStoreContext NewStore(IClock clock, IIdGenerator ids) =>
        new Context(new InMemoryEventLog(clock, ids));
}

/// <summary>Runs the <see cref="EventStoreContractTests"/> battery against the real WAL SQLite store.</summary>
public sealed class SqliteEventStoreContractTests : EventStoreContractTests
{
    private sealed class Context(TempEventStore fixture) : IEventStoreContext
    {
        public IEventWriter Writer => fixture.Store;
        public IEventLog Log => fixture.Store;
        public void Dispose() => fixture.Dispose();
    }

    private protected override IEventStoreContext NewStore(IClock clock, IIdGenerator ids) =>
        new Context(new TempEventStore(clock, ids));
}
