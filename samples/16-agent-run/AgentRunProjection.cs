using System.Text.Json;
using Metatron.Projections;

namespace Metatron.Samples.AgentRun;

// Folds an agent run's event stream into its current state — the "where is this run right now?" read model.
// This is the flight-recorder payoff: the run's state at any point is a deterministic fold, so crash+resume
// and step-by-step time-travel are the same operation (fold the events up to a sequence), not bespoke code.
internal sealed class AgentRunProjection : IProjection
{
    public string Name => "demo.agent-run";

    public long Position { get; private set; }

    // The run's lifecycle status, advanced by the lifecycle events.
    public string Status { get; private set; } = "not-started";

    // How many tool calls the agent has issued so far.
    public int ToolCalls { get; private set; }

    // The final answer, set only when the run finishes (null until then).
    public string? FinalAnswer { get; private set; }

    public void Reset()
    {
        Status = "not-started";
        ToolCalls = 0;
        FinalAnswer = null;
        Position = 0;
    }

    public void Apply(EventEnvelope @event)
    {
        // Fold dispatch on the stable `kind`. Each step advances the run's observable state; an unknown kind
        // is ignored (forward-compatible). The model's "thought" payload is opaque and intentionally not folded
        // into asserted state — its content is nondeterministic (see the TraceMask in Program.cs).
        switch (@event.Kind)
        {
            case AgentRunKinds.RunStarted:
                Status = "running";
                break;
            case AgentRunKinds.ToolCalled:
                ToolCalls++;
                break;
            case AgentRunKinds.RunFinished:
                Status = "finished";
                using (var doc = JsonDocument.Parse(@event.Payload))
                    FinalAnswer = doc.RootElement.GetProperty("answer").GetString();
                break;
            default:
                break; // AgentRunKinds.Thought, ToolObserved and any unknown kind: no folded-state change.
        }

        Position = @event.Sequence;
    }
}
