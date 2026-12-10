using Metatron.Diagnostics;
using Metatron.Serialization;
using Metatron.Testing;

namespace Metatron.Tests;

/// <summary>
/// Diagnostics + observability (Metatron ADR-0001/0002/0018). The first-class diagnostic records are
/// IEvents a consumer can append to its OWN log so operational facts (a shred, a truncation, a degraded
/// write) are auditable, never silent — so they must serialize and round-trip like any event. Human
/// diagnostics go through ILogSink (never console in the core — enforced by BannedSymbols at build); the
/// in-memory sink captures them for assertion. Domain events and diagnostic logs are SEPARATE streams:
/// the log sink is not in the append/replay path, so replay can never depend on log verbosity.
/// </summary>
public sealed class DiagnosticsTests
{
    [Fact]
    public void Every_diagnostic_record_round_trips_through_the_serializer_so_it_can_be_audited()
    {
        var registry = new EventKindRegistry()
            .Register<ValidationRan>("metatron.validation-ran.v1")
            .Register<StreamKeyShredded>("metatron.stream-key-shredded.v1")
            .Register<SnapshotTaken>("metatron.snapshot-taken.v1")
            .Register<SegmentArchived>("metatron.segment-archived.v1")
            .Register<LogTruncated>("metatron.log-truncated.v1")
            .Register<LogRechained>("metatron.log-rechained.v1")
            .Register<PayloadRewritten>("metatron.payload-rewritten.v1")
            .Register<PayloadsRewritten>("metatron.payloads-rewritten.v1")
            .Register<DegradationOccurred>("metatron.degradation-occurred.v1");
        var serializer = new EventSerializer(registry);

        IEvent[] records =
        [
            new ValidationRan("verify", Passed: true),
            new StreamKeyShredded("acct-1"),
            new SnapshotTaken("balance", 5),
            new SegmentArchived(1, 4, "/tmp/seg-1-4.ndjson.zst"),
            new LogTruncated(5, 4),
            new LogRechained(10, Keyed: true),
            new PayloadRewritten(3, "compaction"),
            new PayloadsRewritten(3, 90, 40, "batched compaction"),
            new DegradationOccurred("ChannelEventSink", "writer failed"),
        ];

        // "Every" is checked, not assumed: the samples must cover each IEvent record the library ships in
        // Metatron.Diagnostics, so a record added later without a sample here fails by name instead of going untested.
        var shipped = typeof(ValidationRan).Assembly.GetExportedTypes()
            .Where(t => string.Equals(t.Namespace, typeof(ValidationRan).Namespace, StringComparison.Ordinal)
                && typeof(IEvent).IsAssignableFrom(t) && !t.IsAbstract);
        records.Select(r => r.GetType()).Should().BeEquivalentTo(shipped, "each diagnostic record needs a round-trip sample");

        foreach (var record in records)
        {
            var roundTripped = serializer.DeserializePayload(serializer.KindOf(record), serializer.SerializePayload(record));
            roundTripped.Should().Be(record);
        }
    }

    [Fact]
    public void The_in_memory_log_sink_captures_level_message_and_exception_in_order()
    {
        var sink = new InMemoryLogSink();
        var boom = new InvalidOperationException("boom");

        sink.Log(LogLevel.Debug, "starting up");
        sink.Log(LogLevel.Error, "append failed", boom);

        sink.Entries.Should().HaveCount(2);
        sink.Entries[0].Level.Should().Be(LogLevel.Debug);
        sink.Entries[0].Message.Should().Be("starting up");
        sink.Entries[0].Exception.Should().BeNull();
        sink.Entries[1].Level.Should().Be(LogLevel.Error);
        sink.Entries[1].Message.Should().Be("append failed");
        sink.Entries[1].Exception.Should().BeSameAs(boom);
    }
}
