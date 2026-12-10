namespace Metatron.Maintenance;

/// <summary>
/// Per-stream size accounting (Metatron ADR-0007): how many events a stream holds and how many bytes their
/// stored (post-compression) payloads occupy. Lets a consumer target the heaviest streams for retention.
/// </summary>
/// <param name="StreamId">The stream's opaque identifier.</param>
/// <param name="EventCount">The number of events in the stream.</param>
/// <param name="PayloadBytes">The total stored payload bytes across the stream's events.</param>
public sealed record StreamSize(string StreamId, long EventCount, long PayloadBytes);
