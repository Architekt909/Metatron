namespace Metatron.Maintenance;

/// <summary>
/// The outcome of <see cref="ICompactionMaintenance.ArchiveSegment"/> (Metatron ADR-0007): where the archive is and
/// what it holds.
/// </summary>
/// <param name="Path">The absolute path of the archive file.</param>
/// <param name="FromSequence">The lower bound of the requested range (inclusive).</param>
/// <param name="ToSequence">The sequence of the highest event the archive holds, or 0 when it holds none.</param>
/// <param name="EventCount">The number of events in the archive.</param>
/// <param name="FileBytes">The archive file size in bytes.</param>
public sealed record ArchiveResult(string Path, long FromSequence, long ToSequence, long EventCount, long FileBytes);
