namespace Metatron.Maintenance;

/// <summary>
/// One entry of a batched payload rewrite (<see cref="ICompactionMaintenance.RewritePayloads"/>, Metatron
/// ADR-0086): replace the stored payload of the event at <paramref name="Sequence"/> with
/// <paramref name="NewPayload"/>, preserving the event's id, sequence, occurred-at, kind, and schema version —
/// exactly the single-row <see cref="ICompactionMaintenance.RewritePayload"/> contract.
/// </summary>
/// <param name="Sequence">The 1-based log position of the event whose payload is replaced.</param>
/// <param name="NewPayload">The replacement payload (opaque JSON, stored under the row's codec and stream key).</param>
public sealed record PayloadRewrite(long Sequence, string NewPayload);
