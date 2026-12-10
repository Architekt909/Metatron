namespace Metatron.Sqlite;

/// <summary>The two good outcomes of a no-clobber publish (<see cref="DurableFileSystem.PublishNoClobber"/>).</summary>
internal enum PublishOutcome
{
    /// <summary>This call created the name.</summary>
    Created,

    /// <summary>The name already existed; the existing file is untouched.</summary>
    AlreadyExisted,
}
