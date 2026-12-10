using System.Text.Json.Serialization;

namespace Metatron.Trace;

/// <summary>
/// Source-generated System.Text.Json metadata for the framework's <em>entire</em> own JSON surface — exactly
/// one type, <see cref="EventEnvelope"/> (the NDJSON trace / replay-oracle line, ADR-0002 / ADR-0019).
/// Source generation resolves the type at compile time, so the envelope path is trim- and AOT-safe and a
/// trimmed or single-file consumer keeps byte-identical trace output. Consumer <em>payload</em> types stay
/// reflective by design — Metatron never knows them at compile time (ADR-0001 opacity) — and are the
/// consumer's own source-gen responsibility; see <see cref="Metatron.Serialization.IEventSerializer"/>.
/// The trace options (compact, relaxed escaping, omit-nulls) are supplied at construction in
/// <see cref="NdjsonEventFormat"/> rather than via <c>[JsonSourceGenerationOptions]</c>, because the relaxed
/// encoder cannot be expressed in that attribute.
/// </summary>
[JsonSerializable(typeof(EventEnvelope))]
internal sealed partial class MetatronJsonContext : JsonSerializerContext;
