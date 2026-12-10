using System.Globalization;
using System.Text.Json;
using Metatron.Projections;
using Metatron.Snapshots;

namespace Metatron.Samples.Quickstart;

// A per-account balance — the canonical "state is a fold over events" example. It stores no truth of its
// own: every balance is recomputed by replaying the log through Apply. Two event kinds drive it, dispatched
// with a switch (the idiomatic fold shape) — deposits credit, withdrawals debit.
internal sealed class BalanceProjection : IProjection, ISnapshotable
{
    private readonly Dictionary<string, decimal> _balances = [];

    public string Name => "demo.balances";

    // Sequence number of the last event folded in — how far this view has caught up.
    public long Position { get; private set; }

    // The folded balances, by account id. Read-only: the log is the only source of truth.
    public IReadOnlyDictionary<string, decimal> Balances => _balances;

    public void Reset()
    {
        _balances.Clear();
        Position = 0;
    }

    public void Apply(EventEnvelope @event)
    {
        using var doc = JsonDocument.Parse(@event.Payload);
        var amount = doc.RootElement.GetProperty("amount").GetDecimal();

        // Fold dispatch on the stable `kind` (ADR-0001/0010): a deposit credits, a withdrawal debits. An
        // unrecognized kind is ignored rather than throwing — a small taste of forward compatibility.
        var delta = @event.Kind switch
        {
            DemoKinds.Deposited => amount,
            DemoKinds.Withdrawn => -amount,
            _ => 0m,
        };
        _balances[@event.StreamId] = _balances.GetValueOrDefault(@event.StreamId) + delta;
        Position = @event.Sequence;
    }

    public byte[] CaptureState() =>
        JsonSerializer.SerializeToUtf8Bytes(new { Position, Balances = _balances });

    public void RestoreState(byte[] state)
    {
        using var doc = JsonDocument.Parse(state);
        Position = doc.RootElement.GetProperty(nameof(Position)).GetInt64();
        _balances.Clear();
        foreach (var entry in doc.RootElement.GetProperty(nameof(Balances)).EnumerateObject())
            _balances[entry.Name] = entry.Value.GetDecimal();
    }

    public override string ToString() =>
        string.Join(", ", _balances.OrderBy(b => b.Key, StringComparer.Ordinal)
            .Select(b => string.Create(CultureInfo.InvariantCulture, $"{b.Key}={b.Value}")));
}
