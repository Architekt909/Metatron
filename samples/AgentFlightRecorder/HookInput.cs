using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

namespace Metatron.Samples.AgentFlightRecorder;

// One hook call, reduced to what the log keeps: the session it belongs to and a payload of allow-listed metadata.
internal sealed record HookEvent(string SessionId, string Payload);

// A failure the program explains in its own words. Its message never quotes the hook's input.
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Only this program throws it, always with its own message.")]
internal sealed class RecorderFailure(string message) : Exception(message);

internal static class HookInput
{
    internal const string Kind = "agent.hook.v1";

    // The only fields a record keeps. Every other field (the prompt, tool input and output, errors, the assistant's
    // message, paths, and any field a later version of a tool adds) is never copied, by name or by value.
    private static readonly string[] TextFields =
        ["hook_event_name", "tool_name", "tool_use_id", "prompt_id", "turn_id", "agent_id", "agent_type", "model", "source", "reason"];

    private const string DurationField = "duration_ms";

    // Names and ids are short. A longer value is not kept, so an oversized or hostile value cannot fill the log.
    private const int MaxValueLength = 256;

    internal static HookEvent Read(Stream input)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(input);
        }
        catch (JsonException)
        {
            throw new RecorderFailure("the hook input is not one JSON value.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new RecorderFailure("the hook input is not a JSON object.");

            var session = RequiredText(root, "session_id");
            RequiredText(root, "hook_event_name");
            return new HookEvent(session, Payload(root));
        }
    }

    private static string RequiredText(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && Keepable(value) is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text)
            ? text
            : throw new RecorderFailure($"the hook input has no usable {name}: it must be text of 1 to {MaxValueLength} printable characters.");

    // The allow-listed fields as a JSON object. An allowed field of the wrong type, too long, or holding a control
    // character is left out and named under "omitted", so a reader sees that the hook sent it.
    private static string Payload(JsonElement root)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            var omitted = new List<string>();
            writer.WriteStartObject();
            foreach (var name in TextFields)
            {
                if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
                    continue;
                if (Keepable(value) is { } text)
                    writer.WriteString(name, text);
                else
                    omitted.Add(name);
            }

            if (root.TryGetProperty(DurationField, out var duration) && duration.ValueKind != JsonValueKind.Null)
            {
                if (duration.ValueKind == JsonValueKind.Number && duration.TryGetInt64(out var milliseconds) && milliseconds >= 0)
                    writer.WriteNumber(DurationField, milliseconds);
                else
                    omitted.Add(DurationField);
            }

            if (omitted.Count > 0)
            {
                writer.WriteStartArray("omitted");
                foreach (var name in omitted)
                    writer.WriteStringValue(name);
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // The value as text when it is a string of at most MaxValueLength well-formed, non-control characters, else null.
    // Control characters are refused so that `show` never writes a terminal escape sequence a hook sent.
    private static string? Keepable(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
            return null;

        string? text;
        try
        {
            text = value.GetString();
        }
        catch (InvalidOperationException)
        {
            // An escape that is not valid UTF-16, such as a lone surrogate, cannot be read as text.
            return null;
        }

        if (text is not { Length: <= MaxValueLength })
            return null;

        var rest = text.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out var consumed) != OperationStatus.Done || Rune.IsControl(rune))
                return null;
            rest = rest[consumed..];
        }

        return text;
    }
}
