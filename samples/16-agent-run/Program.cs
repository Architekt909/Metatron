// Sample 16 — Agent run (the AI flight-recorder capstone of the core ladder, samples 01-16).
//
// This is what Metatron is for: recording an AI agent's run as an immutable, replayable log so you can
// resume it after a crash, inspect exactly what it was doing at any step, and regression-test its behavior.
// The whole run is one stream. Each event carries causality metadata (ADR-0011):
//   - CorrelationId = the run id (which run this event belongs to);
//   - CausationId   = the id of the event that directly triggered this one (so the chain of cause is explicit).
// We then exercise three flight-recorder powers end to end:
//   1. Crash + resume — close the process, reopen, fold ReadStream(runId) -> the full run state is back;
//   2. Time travel    — fold to step N -> the exact state as of that step;
//   3. Golden trace   — ReplayOracle round-trips the run as NDJSON, masking the model's nondeterministic output.
//
//   run:  dotnet run
using Metatron;
using Metatron.Projections;
using Metatron.Samples.AgentRun;
using Metatron.Sqlite;
using Metatron.Testing;

var root = Directory.CreateTempSubdirectory("metatron-sample-16-").FullName;
var dbPath = Path.Combine(root, "runs.db");
var options = new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true };
const string runId = "run-7";

try
{
    // --- "Process #1": record the agent run, then the process ends (store disposed). ---
    using (var store = new SqliteEventStore(new SqliteConnectionFactory(options), new SystemClock(), new GuidIdGenerator()))
    {
        var recorder = new RunRecorder(store, runId);
        recorder.Append(AgentRunKinds.RunStarted, """{"goal":"find the capital of France"}""");
        recorder.Append(AgentRunKinds.Thought, """{"text":"I should look this up with the atlas tool."}""");
        recorder.Append(AgentRunKinds.ToolCalled, """{"tool":"atlas","args":{"q":"capital of France"}}""");
        recorder.Append(AgentRunKinds.ToolObserved, """{"result":"Paris"}""");
        recorder.Append(AgentRunKinds.Thought, """{"text":"The atlas says Paris; I'm confident."}""");
        recorder.Append(AgentRunKinds.RunFinished, """{"answer":"Paris"}""");
        Console.WriteLine($"Recorded a {store.LastSequence}-event agent run on stream '{runId}'.");
    }

    // --- 1. Crash + resume: a brand-new process reopens the same database and folds the run back. ---
    AgentRunProjection resumed;
    IReadOnlyList<EventEnvelope> runEvents;
    using (var store = new SqliteEventStore(new SqliteConnectionFactory(options), new SystemClock(), new GuidIdGenerator()))
    {
        #region scenario-resume
        runEvents = store.ReadStream(runId);
        resumed = Fold(runEvents);
        #endregion
        Console.WriteLine($"Resumed after 'crash': status={resumed.Status}, toolCalls={resumed.ToolCalls}, answer={resumed.FinalAnswer}.");
    }

    // Verify the causality chain was recorded: every event is correlated to the run, and each event after
    // the first names its predecessor as the cause (CausationId == prior event's Id).
    var chainOk = runEvents.All(e => e.CorrelationId == runId);
    for (var i = 1; i < runEvents.Count; i++)
        chainOk &= runEvents[i].CausationId == runEvents[i - 1].Id;

    // --- 2. Time travel: inspect the run's state as of step 3 (run.started, thought, tool.called). ---
    // After 3 events: status running, 1 tool call, no answer yet. The same fold, over the events up to step 3.
    #region scenario-step
    var atStep3 = Fold(runEvents.Where(e => e.Sequence <= 3));
    #endregion
    Console.WriteLine($"Time-travel to step 3: status={atStep3.Status}, toolCalls={atStep3.ToolCalls}, answer={atStep3.FinalAnswer ?? "(none yet)"}.");

    // Also exercise the store-level ephemeral time-travel over the whole log (this run is the whole log here).
    using (var store = new SqliteEventStore(new SqliteConnectionFactory(options), new SystemClock(), new GuidIdGenerator()))
    {
        var ephemeralAt3 = new Replayer(store).RebuildEphemeral(() => new AgentRunProjection(), throughSequence: 3);
        chainOk &= ephemeralAt3.Status == atStep3.Status && ephemeralAt3.ToolCalls == atStep3.ToolCalls;
    }

    // --- 3. Golden trace: round-trip the run as NDJSON, masking the model's nondeterministic output. ---
    // A committed trace + AssertEquivalent is how you'd regression-test that replay behavior never drifts.
    #region scenario-golden
    var trace = ReplayOracle.ToTrace(runEvents);
    var fromTrace = ReplayOracle.FromTrace(trace);
    var mask = new TraceMask { MaskedPayloadKinds = [AgentRunKinds.Thought] }; // the LLM-output rule
    #endregion
    var traceOk = true;
    try
    {
        ReplayOracle.AssertEquivalent(runEvents, fromTrace, mask);
    }
    catch (InvalidOperationException ex)
    {
        traceOk = false;
        Console.Error.WriteLine($"Golden-trace round-trip diverged: {ex.Message}");
    }
    Console.WriteLine($"Golden trace: {fromTrace.Count} events round-tripped (model 'thought' payloads masked).");

    // Self-verify every capstone invariant.
    var ok = runEvents.Count == 6
        && chainOk
        && resumed.Status == "finished" && resumed.ToolCalls == 1 && resumed.FinalAnswer == "Paris"
        && atStep3.Status == "running" && atStep3.ToolCalls == 1 && atStep3.FinalAnswer is null
        && traceOk && fromTrace.Count == 6;
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 16 FAILED: events={runEvents.Count}, chainOk={chainOk}, resumedStatus={resumed.Status}, " +
            $"resumedTools={resumed.ToolCalls}, resumedAnswer={resumed.FinalAnswer}, step3Status={atStep3.Status}, " +
            $"step3Tools={atStep3.ToolCalls}, step3Answer={atStep3.FinalAnswer ?? "(null)"}, traceOk={traceOk}.");
        return 1;
    }

    Console.WriteLine("OK: the run resumed in full from the log, time-travel to step 3 was exact, and the golden trace round-tripped.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}

// Folding one stream's events in order reconstructs that run: resume and time travel are this one operation.
// (Replayer folds the whole log, while a run lives in one stream, so the sample applies the stream's events
// to a fresh projection itself.)
#region scenario-fold-stream
static AgentRunProjection Fold(IEnumerable<EventEnvelope> events)
{
    var run = new AgentRunProjection();
    foreach (var e in events)
        run.Apply(e);
    return run;
}
#endregion
