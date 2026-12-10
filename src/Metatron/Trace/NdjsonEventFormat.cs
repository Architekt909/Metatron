using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Metatron.Trace;

/// <summary>
/// Serializes events to and from the line-delimited JSON (NDJSON) diagnostic trace (ADR-0002 #1):
/// greppable, tail-able, diffable — one <see cref="EventEnvelope"/> per line. Pure text in/out (no file
/// access); the composition root provides the concrete writer/reader and decides the encryption/local-only
/// posture. Output is compact and stable so committed replay-oracle goldens are byte-stable per line.
/// </summary>
public static class NdjsonEventFormat
{
    // Source-generated metadata (MetatronJsonContext) makes the envelope path trim- AND AOT-safe: the
    // JsonTypeInfo<EventEnvelope> Serialize/Deserialize overloads used below carry no RequiresUnreferencedCode,
    // unlike the reflection-based (object, Type)/(string, Type) ones. The context is constructed with the
    // trace's options (rather than the [JsonSourceGenerationOptions] attribute) because the relaxed encoder
    // can't be expressed there. These options are frozen: changing any of them changes every trace line and
    // breaks the committed goldens (ADR-0019, verified by the oracle suite).
    private static readonly MetatronJsonContext Context = new(new JsonSerializerOptions(JsonSerializerDefaults.General)
    {
        WriteIndented = false,
        // Relaxed escaping keeps the trace human-readable/greppable (ADR-0002). Safe here: the NDJSON is a
        // local diagnostic file, never markup, so escaping <, >, &, " for a web page is unnecessary.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // Trace format policy (ADR-0011): optional envelope fields are omitted when null, so lines written
        // before a field existed stay byte-identical forever (absent ⇒ null on read). Required fields are
        // never null, making this a no-op for them — it only governs optional additions.
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    });

    /// <summary>Serializes one envelope to a single compact JSON line (no trailing newline).</summary>
    public static string ToLine(EventEnvelope @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        return JsonSerializer.Serialize(@event, Context.EventEnvelope);
    }

    /// <summary>Parses one NDJSON line back into an envelope.</summary>
    public static EventEnvelope FromLine(string line)
    {
        ArgumentException.ThrowIfNullOrEmpty(line);
        return JsonSerializer.Deserialize(line, Context.EventEnvelope)
            ?? throw new FormatException("NDJSON line did not deserialize to an event.");
    }

    /// <summary>Writes each event as its own NDJSON line to <paramref name="writer"/>.</summary>
    public static void WriteAll(TextWriter writer, IEnumerable<EventEnvelope> events)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(events);
        foreach (var @event in events)
        {
            // Terminate with an explicit LF rather than writer.WriteLine — whose NewLine defaults to
            // Environment.NewLine (CRLF on Windows). The NDJSON trace/cold-archive is a cross-platform
            // determinism witness and must be byte-identical on every OS; read-back (ReadLine) already
            // tolerates both \n and \r\n, so this is purely a write-side byte-stability fix.
            writer.Write(ToLine(@event));
            writer.Write('\n');
        }
    }

    /// <summary>
    /// Reads all NDJSON lines from <paramref name="reader"/> into events. Empty lines are skipped; a line holding
    /// only whitespace is not empty and fails to parse.
    /// </summary>
    public static IReadOnlyList<EventEnvelope> ReadAll(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var events = new List<EventEnvelope>();
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length > 0)
                events.Add(FromLine(line));
        }

        return events;
    }
}
