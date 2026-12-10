using System.Diagnostics.CodeAnalysis;

namespace Metatron.Sqlite;

/// <summary>
/// Thrown when the operating system refuses a read or a write of a SQLite store's database file (or its write-ahead log
/// or rollback journal) after the store opened, with the cause in <see cref="Cause"/> (ADR-0096, ADR-0098). A consumer
/// can retry only on <see cref="StoreFileAccessCause.Locked"/>, or report
/// <see cref="StoreFileAccessCause.PermissionDenied"/> differently, by one property instead of by message text. The
/// message names the file and what to do; the SQLite error is the inner exception. Derives from
/// <see cref="IOException"/>, the type these failures have been since 0.49.0, so an existing <c>catch</c> of the base
/// type still catches it.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "The adapter raises this with a cause and a composed, actionable message; that is the only shape "
        + "used, and it is never serialized (mirrors StoreOpenException / StoreBusyException).")]
public sealed class StoreFileAccessException : IOException
{
    /// <summary>Creates the refused-access failure with its cause, an actionable message, and the driver error if any.</summary>
    public StoreFileAccessException(StoreFileAccessCause cause, string message, Exception? innerException)
        : base(message, innerException)
    {
        Cause = cause;
    }

    /// <summary>
    /// What refused the access, when the store has evidence of it; otherwise
    /// <see cref="StoreFileAccessCause.NotDetermined"/>.
    /// </summary>
    public StoreFileAccessCause Cause { get; }
}

/// <summary>
/// What made the operating system refuse access to a SQLite store's files, as far as the store has evidence of it
/// (ADR-0098); see <see cref="StoreFileAccessException.Cause"/> and <see cref="StoreOpenException.FileAccessCause"/>. The
/// store names a cause only from an error the operating system gave its own open or read of the file, which it attempts
/// on Windows alone; on Linux and macOS every refused access is <see cref="NotDetermined"/>. New members may be added in
/// a later version, so a <c>switch</c> over this type keeps a default arm.
/// </summary>
public enum StoreFileAccessCause
{
    /// <summary>
    /// The store has no evidence of the cause. Always the value on Linux and macOS, for an in-memory store and for a
    /// <c>file:</c> URI data source. On Windows, the value when the file opened and read cleanly by the time the store
    /// looked (a lock may have been released in between, or the disk or network share failed for a moment), and when the
    /// operating system's error was neither a lock nor a denied access. Also the value of
    /// <see cref="StoreOpenException.FileAccessCause"/> for every <see cref="StoreOpenException.Failure"/> other than
    /// <see cref="StoreOpenFailure.CannotOpen"/>, and for a path that cannot be opened for another reason, such as a
    /// missing directory or a directory where the file should be.
    /// </summary>
    NotDetermined,

    /// <summary>
    /// Windows only: another handle, usually another program such as a backup, sync or antivirus tool, has locked a byte
    /// range of the file (<c>ERROR_LOCK_VIOLATION</c>) or has the file open and shares no reading
    /// (<c>ERROR_SHARING_VIOLATION</c>). The refusal says nothing against the file itself, and the operation can succeed
    /// once that program lets go, so this is the one cause worth a retry.
    /// </summary>
    Locked,

    /// <summary>
    /// Windows only: the operating system denied this process access to the file (<c>ERROR_ACCESS_DENIED</c>), which
    /// nearly always means the file's or its folder's permissions and the account the process runs as. Windows reports
    /// a file that another program is in the middle of deleting the same way.
    /// </summary>
    PermissionDenied,
}
