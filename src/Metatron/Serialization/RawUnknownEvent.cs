namespace Metatron.Serialization;

/// <summary>
/// What an unrecognised <c>kind</c> deserializes to, preserving the original JSON verbatim so old or
/// forward-version traces stay readable and round-trip losslessly. This is ADR-0002's forward-compatibility
/// guarantee: a new event kind needs zero Metatron change.
/// </summary>
/// <param name="Kind">The unrecognised stable kind string.</param>
/// <param name="RawJson">The original payload JSON, preserved exactly.</param>
public sealed record RawUnknownEvent(string Kind, string RawJson) : IEvent;
