using System.Diagnostics.CodeAnalysis;

namespace Metatron.Sqlite;

/// <summary>
/// Thrown when a SQLite store's database cannot be opened, with the reason in <see cref="Failure"/>, so a consumer
/// can tell a wrong key from a bad path from a refused network share by one property instead of by message text or
/// SQLite result codes. The message is actionable on its own; the underlying driver error, when there is one, is the
/// inner exception. Derives from <see cref="InvalidOperationException"/>, which the wrong-key and network-share cases
/// have always been, so an existing <c>catch</c> of the base type still catches them.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "The adapter raises this with a reason and a composed, actionable message; that is the only "
        + "shape used, and it is never serialized (mirrors StoreBusyException / IncompleteRestoreException).")]
public sealed class StoreOpenException : InvalidOperationException
{
    /// <summary>Creates the open failure with its reason, an actionable message, and the driver error if any.</summary>
    public StoreOpenException(StoreOpenFailure failure, string message, Exception? innerException)
        : this(failure, StoreFileAccessCause.NotDetermined, message, innerException)
    {
    }

    /// <summary>
    /// Creates the open failure with its reason, what refused access to the file (for
    /// <see cref="StoreOpenFailure.CannotOpen"/>), an actionable message, and the driver error if any.
    /// </summary>
    public StoreOpenException(StoreOpenFailure failure, StoreFileAccessCause fileAccessCause, string message, Exception? innerException)
        : base(message, innerException)
    {
        Failure = failure;
        FileAccessCause = fileAccessCause;
    }

    /// <summary>Why the database could not be opened.</summary>
    public StoreOpenFailure Failure { get; }

    /// <summary>
    /// For <see cref="StoreOpenFailure.CannotOpen"/>, what refused access to the file when the store has evidence of it
    /// (ADR-0098): <see cref="StoreFileAccessCause.Locked"/> when another program holds it, so a retry can succeed, and
    /// <see cref="StoreFileAccessCause.PermissionDenied"/> when this process may not open it. Only Windows gives that
    /// evidence. <see cref="StoreFileAccessCause.NotDetermined"/> otherwise, and for every other <see cref="Failure"/>.
    /// </summary>
    public StoreFileAccessCause FileAccessCause { get; }
}

/// <summary>Why a SQLite store's database could not be opened; see <see cref="StoreOpenException.Failure"/>.</summary>
public enum StoreOpenFailure
{
    /// <summary>
    /// The file is not a SQLite database, or it is encrypted and the key is wrong or missing. SQLite cannot tell the
    /// two apart: a page read with the wrong key looks exactly like a file that is not a database. Also a SQLite database
    /// at a nonzero schema version this release knows that has no events table, so it holds no Metatron log; the path
    /// may name another program's database.
    /// </summary>
    NotADatabaseOrWrongKey,

    /// <summary>
    /// The path could not be opened at all: its directory is missing, a directory sits where the file should be, or
    /// this process may not read or write there. Also the operating system refusing to read the file: another process
    /// has locked it, or the disk or network share failed. The message names the cause, and
    /// <see cref="StoreOpenException.FileAccessCause"/> tells a lock and a missing permission apart where the operating
    /// system gives the evidence (Windows).
    /// </summary>
    CannotOpen,

    /// <summary>
    /// The path appears to be on a network file system, where SQLite's write-ahead log can corrupt the database, and
    /// the options refuse to open it in that mode. The message names the settings that allow it.
    /// </summary>
    NetworkFilesystem,

    /// <summary>
    /// A read-only open (<see cref="SqliteDatabaseOptions.ReadOnly"/>, Metatron ADR-0101) found a log that needs crash
    /// recovery first: a rollback journal left by an interrupted writer, or a write-ahead-log index it cannot rebuild.
    /// Only a writable open can finish that. Nothing was changed.
    /// </summary>
    RecoveryRequired,
}
