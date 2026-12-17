# Record an AI agent's run

You run an AI agent: it thinks, calls tools, reads results and answers. When it does something surprising, you want
to see exactly what it did, step by step. When it crashes, you want to resume. When you change its code, you want a
test that fails if a recorded run now plays out differently. Record the run as an event stream.

The code comes from [sample 16](https://github.com/Architekt909/Metatron/tree/main/samples/16-agent-run).

## Steps

### 1. Record each step as an event, linked to its cause

The whole run is one stream. Every event carries two ids from the envelope:

- `CorrelationId`: which run the event belongs to. Here it is the run id.
- `CausationId`: the id of the event that directly caused this one. Here it is the previous step.

A small recorder stamps both and remembers the id the store returned:

[!code-csharp[](../../../../samples/16-agent-run/RunRecorder.cs#scenario-run-recorder)]

The store assigns each event's id, sequence and time when it appends, and returns them in the envelope. Metatron
never reads the payload: the shape of a thought or a tool call is yours.

`ReadByCorrelation(runId)` later returns every event of the run, across streams, through an index.
`ReadById(causationId)` fetches the cause of an event, so you can follow a chain of causes back, step by step.

### 2. Resume after a crash

The log is on disk, so a new process reads the run's stream and folds it back into the run's state:

[!code-csharp[](../../../../samples/16-agent-run/Program.cs#scenario-resume)]

The fold is a plain loop over the stream's events:

[!code-csharp[](../../../../samples/16-agent-run/Program.cs#scenario-fold-stream)]

### 3. See what the agent knew at step N

Fold only the events up to a sequence:

[!code-csharp[](../../../../samples/16-agent-run/Program.cs#scenario-step)]

This is time travel for one stream. [Look at the past](time-travel.md) covers the whole-log version.

### 4. Turn the run into a regression test

Write the run as a trace and compare a later run against it. The model's wording differs on every honest run, so
the mask ignores the payloads of the `agent.thought.v1` kind and compares everything else:

[!code-csharp[](../../../../samples/16-agent-run/Program.cs#scenario-golden)]

[Test code that uses Metatron](test-your-code.md) shows how to commit the trace as a golden file.

## Pitfalls

- **Model output inside the fold.** The fold must give the same state every time, so it must never call the model.
  Record the model's output as an event when it happens, and fold the event.
- **Secrets in the envelope.** Prompts, tool inputs and outputs can hold code, keys or user data. Keep them in the
  payload, which payload encryption covers, and keep stream ids, kinds and metadata free of secrets.
- **Masking more than the model's output.** Mask only the kinds whose payload truly varies. Tool calls and their
  results should match exactly.
- **One run per stream.** A stream per run keeps a resume and a time travel cheap: they read one stream, not the
  whole log.

## Record a real Claude Code or Codex session

Sample 16 records an agent you write. The
[agent flight recorder](https://github.com/Architekt909/Metatron/tree/main/samples/AgentFlightRecorder) records an
agent you already use. Claude Code or Codex starts it from a hook, once for each event, and it appends one event of
the kind `agent.hook.v1` to an encrypted log. The stream id and the correlation id are the agent's session id. The
causation id stays empty, because a hook does not say what caused its event.

### What it records, and what it does not

The payload keeps only these fields of the hook's input: `hook_event_name`, `tool_name`, `tool_use_id`, `prompt_id`,
`turn_id`, `agent_id`, `agent_type`, `model`, `source`, `reason` and `duration_ms`. It copies no other field, by name
or by value. So the prompt, the tool's input and output, an error, the assistant's message, an attachment, the
transcript path and the working folder never reach the log.

Every field but `duration_ms` is kept only as a string of at most 256 characters with no control character, and
`duration_ms` only as a whole number of 0 or more. A field the hook sent in another form is left out, and its name
goes in the payload's `omitted` list. An input that is not a JSON object, or that has no usable `session_id` or
`hook_event_name`, records nothing.

### 1. Publish the program

From the repository's root folder, on macOS:

```sh
dotnet publish samples/AgentFlightRecorder -c Release -o ~/Tools/AgentFlightRecorder
```

On Windows:

```sh
dotnet publish samples/AgentFlightRecorder -c Release -o C:\Tools\AgentFlightRecorder
```

The program is `AgentFlightRecorder` in that folder (`AgentFlightRecorder.exe` on Windows). It keeps its log in a
home folder: `AgentFlightRecorder` in your local application data folder (`%LOCALAPPDATA%` on Windows,
`~/Library/Application Support` on macOS), or the folder you give with `--home <folder>`. On macOS and Linux, a home
that the program creates is open to its owner only.

The log's keys come from the operating system's key store. On a machine with no key store, add `--unprotected-key`
to every call: the keys are then unencrypted files in the home's `keys` folder. A `record` puts a `.gitignore` of `*` in
that folder when it has none, so that Git does not stage the key files.

On macOS, the Keychain gives a key only to the program file that created it. When you publish the recorder again and the
program file has changed, for example after a .NET update, macOS asks for your password before it gives out the key.
`record` stops after 5 seconds, so a hook that meets that window loses its event. After you publish again, run
`AgentFlightRecorder show` once in Terminal, with the same `--home` if you use one. If a window asks for access to the
key, enter your login password and choose **Always Allow**.

### 2. Add the hooks

`record` reads the hook's JSON from standard input and prints nothing. A failure is one line on standard error and
exit code 1, never exit code 2, which tells Claude Code to block the action the hook is about. A record that has not finished
after 5 seconds stops, so a log that another writer holds, or a key store that does not answer, cannot hold the agent
for long.

Change the program's path in the examples to your own. The examples use folders whose paths have no spaces.

**Claude Code**, in a settings file such as the project's `.claude/settings.json`. With `args`, Claude Code starts the
program itself, without a shell, so `command` is the full path of the program file. On macOS:

```json
{
  "hooks": {
    "SessionStart":       [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder", "args": ["record"], "timeout": 10 }] }],
    "UserPromptSubmit":   [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder", "args": ["record"], "timeout": 10 }] }],
    "PreToolUse":         [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder", "args": ["record"], "timeout": 10 }] }],
    "PostToolUse":        [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder", "args": ["record"], "timeout": 10 }] }],
    "PostToolUseFailure": [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder", "args": ["record"], "timeout": 10 }] }],
    "SubagentStart":      [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder", "args": ["record"], "timeout": 10 }] }],
    "SubagentStop":       [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder", "args": ["record"], "timeout": 10 }] }],
    "Stop":               [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder", "args": ["record"], "timeout": 10 }] }],
    "SessionEnd":         [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder", "args": ["record"], "timeout": 10 }] }]
  }
}
```

On Windows, each `command` is the `.exe`:

```json
"command": "C:/Tools/AgentFlightRecorder/AgentFlightRecorder.exe", "args": ["record"]
```

**Codex**, in `hooks.json` in the Codex home folder, or in a project's `.codex/hooks.json`, which Codex loads only for
a trusted project. A Codex `command` is one string: the program's path, then `record`. On macOS:

```json
{
  "hooks": {
    "SessionStart":     [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder record", "timeout": 10 }] }],
    "UserPromptSubmit": [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder record", "timeout": 10 }] }],
    "PreToolUse":       [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder record", "timeout": 10 }] }],
    "PostToolUse":      [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder record", "timeout": 10 }] }],
    "Stop":             [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder record", "timeout": 10 }] }],
    "SessionEnd":       [{ "hooks": [{ "type": "command", "command": "/Users/you/Tools/AgentFlightRecorder/AgentFlightRecorder record", "timeout": 3 }] }]
  }
}
```

On Windows, each `command` is the `.exe`, then `record`:

```json
"command": "C:/Tools/AgentFlightRecorder/AgentFlightRecorder.exe record"
```

Codex runs a new or changed hook only after you review and trust it: open `/hooks` in the Codex CLI, or **Review
hooks** in the desktop app. Until then Codex skips the hook, and nothing is recorded.

With `--home` or `--unprotected-key`, add them after `record`, in `args` for Claude Code and in the command string for
Codex.

### 3. Look at a session

`show` lists the sessions, and `show <session>` lists one session's events:

```text
$ AgentFlightRecorder show
5f0c2a9e-8d1b-4c7e-9a43-2b6f1e0d7c55  2026-12-17 09:31:03Z to 2026-12-17 09:31:03Z  5 events

$ AgentFlightRecorder show 5f0c2a9e-8d1b-4c7e-9a43-2b6f1e0d7c55
#1  2026-12-17 09:31:03Z  {"hook_event_name":"SessionStart","source":"startup"}
#2  2026-12-17 09:31:03Z  {"hook_event_name":"UserPromptSubmit","prompt_id":"p-1"}
#3  2026-12-17 09:31:03Z  {"hook_event_name":"PreToolUse","tool_name":"Read","tool_use_id":"toolu_01A","prompt_id":"p-1","model":"claude-opus-5-5"}
#4  2026-12-17 09:31:03Z  {"hook_event_name":"PostToolUse","tool_name":"Read","tool_use_id":"toolu_01A","prompt_id":"p-1","model":"claude-opus-5-5","duration_ms":41}
#5  2026-12-17 09:31:03Z  {"hook_event_name":"Stop","prompt_id":"p-1","model":"claude-opus-5-5"}
```

The log's order is the order in which the appends committed, not the order in which the hooks started. When an agent
runs tool calls in parallel, their events interleave: pair a call's `PreToolUse` and `PostToolUse` events by their
`tool_use_id`.

Claude Code reports a failed call as `PostToolUseFailure`. Codex has no such event: a command that failed arrives as an
ordinary `PostToolUse`, so a Codex session's log does not show which commands failed.

### 4. Verify it

```text
$ AgentFlightRecorder verify
OK: 5 events checked; the hash chain and its head are intact.
```

`verify` walks the keyed hash chain and checks its head, and exits with code 1 when the log fails. `show` and `verify`
open the log read-only, and on a home with no log they create nothing.

### What the log cannot tell you

- **Why.** A hook shows that an event happened, not why the model chose it.
- **What it missed.** A hook that failed, timed out or was killed leaves no event, and the log does not show the gap.
  The log is a record of what it received, not proof that nothing else happened.
- **Who.** An agent that runs as the same user can reach the key store and the log file. `verify` finds damage, and
  edits made without the key. It does not stop a local user, or an agent, who can use the key.

## Read next

- [An audit log someone can trust](audit-log.md): prove that nobody changed the run afterwards.
- [Forget a user's data](forget-a-users-data.md): remove one user's runs.
- The design: [ADR-0011](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0011-envelope-correlation-causation-metadata.md)
  (correlation and causation ids).
