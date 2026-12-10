namespace Metatron.Serialization;

/// <summary>
/// Marker for a consumer-defined event payload that Metatron can (de)serialize polymorphically by its
/// stable kind. Metatron owns no concrete event types except <see cref="RawUnknownEvent"/>; consumers
/// register theirs in an <see cref="EventKindRegistry"/>. ADR-0002.
/// </summary>
public interface IEvent;
