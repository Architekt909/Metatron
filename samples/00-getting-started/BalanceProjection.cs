using System.Text.Json;
using Metatron.Projections;

namespace Metatron.Samples.GettingStarted;

#region projection
// The state is one balance per account. Nothing stores it: the Replayer computes it by calling Reset once, then
// Apply for each event in sequence order.
internal sealed class BalanceProjection : IProjection
{
    private readonly Dictionary<string, decimal> _balances = new(StringComparer.Ordinal);

    public string Name => "ledger.balances"; // a stable name: snapshots and checkpoints are saved under it

    public long Position { get; private set; } // the sequence of the last event folded in; 0 when empty

    public void Reset()
    {
        _balances.Clear();
        Position = 0;
    }

    // Apply must give the same state for the same events: no clock, no random numbers, no network call here.
    public void Apply(EventEnvelope @event)
    {
        // Check the kind before reading the payload: an event of another kind may have no "amount".
        if (@event.Kind is LedgerKinds.Deposited or LedgerKinds.Withdrawn)
        {
            using var payload = JsonDocument.Parse(@event.Payload);
            var amount = payload.RootElement.GetProperty("amount").GetDecimal();
            var change = @event.Kind is LedgerKinds.Deposited ? amount : -amount;
            _balances[@event.StreamId] = _balances.GetValueOrDefault(@event.StreamId) + change;
        }

        // A kind this projection does not know changes nothing, but the fold still moves past it.
        Position = @event.Sequence;
    }

    public decimal BalanceOf(string account) => _balances.GetValueOrDefault(account);
}
#endregion
