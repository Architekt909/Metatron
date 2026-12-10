using Metatron;
using Metatron.Sqlite;

namespace Metatron.Samples.AgentRun;

// A thin helper that records an agent run as a causally-linked event stream. It stamps each event with:
//   - StreamId      = the run id (the run is one stream),
//   - CorrelationId = the run id (which run this belongs to — opaque to Metatron, ADR-0011),
//   - CausationId   = the Id of the previous event in the run (the direct cause), null for the first.
// Metatron assigns the Id/Sequence/OccurredAt on append and returns the envelope, so the recorder learns
// each event's Id to chain the next one's CausationId.
internal sealed class RunRecorder(SqliteEventStore store, string runId)
{
    private string? _previousEventId;

    #region scenario-run-recorder
    public void Append(string kind, string payload)
    {
        var envelope = store.Append(new EventData
        {
            StreamId = runId,
            Kind = kind,
            Payload = payload,
            SchemaVersion = 1,
            CorrelationId = runId,
            CausationId = _previousEventId, // null for the first event; the prior event's Id thereafter
        });
        _previousEventId = envelope.Id;
    }
    #endregion
}
