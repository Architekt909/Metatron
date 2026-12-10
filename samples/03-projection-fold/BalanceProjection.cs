using System.Text.Json;
using Metatron.Projections;

namespace Metatron.Samples.ProjectionFold;

// A read model folded from the log: a running balance per account. State is in-memory and fully rebuildable
// — exactly what makes the log the source of truth. A real consumer might back this with a SQLite table; the
// contract (Reset + Apply, Position tracks the last folded Sequence) is identical either way.
internal sealed class BalanceProjection : IProjection
{
    private readonly Dictionary<string, decimal> _balances = new(StringComparer.Ordinal);

    public string Name => "ledger.balances";

    public long Position { get; private set; }

    public void Reset()
    {
        _balances.Clear();
        Position = 0;
    }

    // Switch on the stable `kind` to decide credit vs debit — never on a buried magic flag (one behavior per
    // kind). The amount is read from the opaque payload here, at the consumer boundary where its meaning lives.
    public void Apply(EventEnvelope @event)
    {
        using var doc = JsonDocument.Parse(@event.Payload);
        var amount = doc.RootElement.GetProperty("amount").GetDecimal();
        var delta = @event.Kind switch
        {
            LedgerKinds.Deposited => amount,
            LedgerKinds.Withdrawn => -amount,
            _ => 0m, // an unknown kind contributes nothing — forward-compatible, never throws (ADR-0001).
        };
        _balances[@event.StreamId] = _balances.GetValueOrDefault(@event.StreamId) + delta;
        Position = @event.Sequence; // advance the watermark to the applied event's sequence.
    }

    public decimal BalanceOf(string account) => _balances.GetValueOrDefault(account);

    public IEnumerable<(string Account, decimal Balance)> Snapshot() =>
        _balances.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (kv.Key, kv.Value));
}
