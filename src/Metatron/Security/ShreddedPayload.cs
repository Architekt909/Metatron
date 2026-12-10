namespace Metatron.Security;

/// <summary>
/// The defined result of reading a crypto-shredded payload (Metatron ADR-0018): a single, documented,
/// greppable JSON constant — never garbage bytes, never a silent empty string. The envelope around it
/// (sequence, stream, kind, timestamps, causality metadata) stays fully readable; only the payload's
/// meaning is gone. Projections over logs that use shredding must tolerate this value (the replay
/// oracle's shredded-stream case proves replay stays deterministic when they do).
/// </summary>
public static class ShreddedPayload
{
    /// <summary>The exact payload string a shredded event reads back as.</summary>
    public const string Json = """{"metatron.shredded":true}""";

    /// <summary>True when <paramref name="payload"/> is the shredded marker.</summary>
    public static bool IsShredded(string payload) => string.Equals(payload, Json, StringComparison.Ordinal);
}
