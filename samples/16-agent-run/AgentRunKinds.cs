namespace Metatron.Samples.AgentRun;

// The agent run's event kinds, named once and shared by the recorder (Program.cs) and the fold
// (AgentRunProjection). A published kind is a forever contract, so it is written in one place, never retyped.
internal static class AgentRunKinds
{
    internal const string RunStarted = "run.started.v1";

    // The model's reasoning. Legitimately nondeterministic, so the golden trace masks its payload.
    internal const string Thought = "agent.thought.v1";

    internal const string ToolCalled = "tool.called.v1";
    internal const string ToolObserved = "tool.observed.v1";
    internal const string RunFinished = "run.finished.v1";
}
