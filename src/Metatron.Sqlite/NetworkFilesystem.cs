using System.Collections.Frozen;

namespace Metatron.Sqlite;

/// <summary>
/// The outcome of a network-filesystem probe (ADR-0028 as amended by ADR-0045). Distinguishing
/// <see cref="Indeterminate"/> (the probe errored — an exotic mount where <c>DriveInfo</c> threw, so we could
/// neither confirm nor deny network) from <see cref="Local"/> (probed cleanly, definitely not network) lets the
/// WAL guard fail closed on uncertainty when the consumer opts in, instead of always treating an unprobeable
/// path as safe-local.
/// </summary>
internal enum NetworkProbeResult
{
    /// <summary>Probed cleanly and the path is NOT on a known network filesystem.</summary>
    Local,

    /// <summary>The path is on a known network filesystem (UNC / DriveType.Network / a network format name).</summary>
    Network,

    /// <summary>The probe could not determine the filesystem (it threw). Neither proven local nor proven network.</summary>
    Indeterminate,
}

/// <summary>
/// Best-effort detection of whether a database path lives on a network filesystem (SMB/CIFS/NFS/…), where
/// SQLite's write-ahead log is unsafe — "WAL does not work over a network filesystem" (SQLite docs), because WAL
/// coordinates readers and the writer through shared memory the network layer does not provide. Uses only managed
/// <see cref="System.IO.DriveInfo"/> + <see cref="System.IO.Path"/> — cross-platform and trim/AOT-clean, with no
/// native interop to annotate (ADR-0027): on Windows a UNC path or a <see cref="System.IO.DriveType.Network"/>
/// root; on Unix the containing mount's <see cref="System.IO.DriveType.Network"/> or a known network filesystem
/// format. Detection is advisory; the conservative format list never misclassifies a local filesystem
/// (ext4/xfs/btrfs/apfs/ntfs/tmpfs/…) as network. A probe that errors returns
/// <see cref="NetworkProbeResult.Indeterminate"/> (not silently "local"), so the WAL guard can fail closed on
/// uncertainty when the consumer opts in (ADR-0045); by default it still proceeds (fail-open) so a
/// detection hiccup never blocks a local store.
/// </summary>
internal static class NetworkFilesystem
{
    // Known network filesystem type names (lower-cased), matched against DriveInfo.DriveFormat on Unix. Covers
    // the families SQLite calls out (NFS/SMB/CIFS) plus common variants; deliberately conservative — only true
    // network filesystems — so a local filesystem is never flagged (a false positive would break local callers).
    private static readonly FrozenSet<string> NetworkFormats = FrozenSet.Create(
        StringComparer.Ordinal,
        "nfs", "nfs4", "cifs", "smb", "smbfs", "smb2", "smb3", "afpfs", "9p",
        "ncpfs", "glusterfs", "ceph", "davfs", "fuse.sshfs", "fuse.cifs", "fuse.smbnetfs");

    /// <summary>True if <paramref name="driveFormat"/> names a known network filesystem (case-insensitive).</summary>
    internal static bool IsNetworkFormat(string? driveFormat) =>
        !string.IsNullOrEmpty(driveFormat) && NetworkFormats.Contains(driveFormat.ToLowerInvariant());

    /// <summary>
    /// The network-filesystem WAL guard (ADR-0028, ADR-0045), run by <see cref="SqliteConnectionFactory"/> before any
    /// connection opens. SQLite's write-ahead log is unsafe over a network filesystem (SMB/CIFS/NFS) and can silently
    /// corrupt the log, so WAL on a path detected to be on one is refused. Only WAL is at risk, so the probe runs only
    /// for <see cref="SqliteJournalMode.Wal"/>. The probe is tri-state:
    /// <list type="bullet">
    /// <item><see cref="NetworkProbeResult.Network"/>: refuse, unless <c>AllowWalOnNetworkFilesystem</c> opts out, which
    /// logs a hard warning instead.</item>
    /// <item><see cref="NetworkProbeResult.Local"/>: proceed (the common case).</item>
    /// <item><see cref="NetworkProbeResult.Indeterminate"/>: the probe errored (an exotic or locked mount, an
    /// unplaceable path). By DEFAULT proceed with a warning (fail-open, so a detection hiccup never blocks a local
    /// store); with <c>FailClosedOnNetworkProbeError</c>, refuse the uncertain case too, again unless
    /// <c>AllowWalOnNetworkFilesystem</c> opts out.</item>
    /// </list>
    /// </summary>
    /// <exception cref="StoreOpenException">WAL would run on a detected (or, in strict mode, possible)
    /// network filesystem without the explicit opt-out.</exception>
    internal static void EnforceWalGuard(SqliteDatabaseOptions options)
    {
        // A read-only connection ignores JournalMode and uses the mode the file already has, so the option says nothing about
        // whether it will run WAL. An encrypted file hides its mode until a connection opens, and opening one is what this
        // guard exists to prevent, so a read-only open is held to the WAL rule whatever JournalMode says (ADR-0101).
        if (options.JournalMode != SqliteJournalMode.Wal && !options.ReadOnly)
            return;

        // The data source as the refusals and the log lines below show it: a `file:` URI's query can carry a key.
        var shown = FileNamedDataSource.ForMessage(options.DataSource);
        NetworkProbeResult probe;
        string networkDetail;
        if (options.NetworkProbeForTests is { } networkProbe)
        {
            probe = networkProbe(options.DataSource);
            networkDetail = "test-forced network classification";
        }
        else
        {
            probe = IsLikelyNetwork(options.DataSource, out networkDetail);
        }

        if (probe == NetworkProbeResult.Network)
        {
            if (!options.AllowWalOnNetworkFilesystem)
            {
                throw new StoreOpenException(
                    StoreOpenFailure.NetworkFilesystem,
                    $"Refusing to open '{shown}' in WAL journal mode: it appears to be on a network " +
                    $"filesystem ({networkDetail}). SQLite's write-ahead log is unsafe over a network filesystem " +
                    "(SMB/CIFS/NFS) and can silently corrupt the log. Use a local disk, or set " +
                    "SqliteDatabaseOptions.JournalMode = SqliteJournalMode.Truncate with LockingMode = " +
                    "SqliteLockingMode.Exclusive (the recommended network-share profile), or set " +
                    "AllowWalOnNetworkFilesystem = true to proceed anyway at your own risk.",
                    innerException: null);
            }

            options.LogSink?.Log(
                LogLevel.Warning,
                $"Opening '{shown}' in WAL journal mode on a network filesystem ({networkDetail}); " +
                "WAL is unsafe over SMB/CIFS/NFS and may corrupt the log. Proceeding because " +
                "AllowWalOnNetworkFilesystem = true. Prefer JournalMode = Truncate + LockingMode = Exclusive.");
        }
        else if (probe == NetworkProbeResult.Indeterminate && options.FailClosedOnNetworkProbeError
                 && !options.AllowWalOnNetworkFilesystem)
        {
            // The opt-in strict mode: an unprobeable path could be a network mount the managed probe can't
            // classify, so fail closed rather than risk a silently-corrupting WAL on a hidden network share.
            throw new StoreOpenException(
                StoreOpenFailure.NetworkFilesystem,
                $"Refusing to open '{shown}' in WAL journal mode: the network-filesystem probe could " +
                $"not determine the filesystem ({networkDetail}), and FailClosedOnNetworkProbeError = true requires " +
                "certainty that the path is local. SQLite's WAL is unsafe over a network filesystem (SMB/CIFS/NFS). " +
                "If the path is local, set FailClosedOnNetworkProbeError = false (the default) to proceed; if it may " +
                "be a network share, use SqliteDatabaseOptions.JournalMode = SqliteJournalMode.Truncate with " +
                "LockingMode = SqliteLockingMode.Exclusive (the recommended network-share profile); or set " +
                "AllowWalOnNetworkFilesystem = true to proceed anyway at your own risk.",
                innerException: null);
        }
        else if (probe == NetworkProbeResult.Indeterminate && !options.FailClosedOnNetworkProbeError)
        {
            // Default fail-open path: surface the uncertainty as a diagnostic (no throw) so an operator on
            // exotic infra can notice and opt into strict mode, but never block a legitimate local store.
            options.LogSink?.Log(
                LogLevel.Warning,
                $"Opening '{shown}' in WAL journal mode: the network-filesystem probe could not " +
                $"determine the filesystem ({networkDetail}). Proceeding (fail-open). If this path may be on a " +
                "network share, set FailClosedOnNetworkProbeError = true to refuse uncertain cases, or use " +
                "JournalMode = Truncate + LockingMode = Exclusive.");
        }
    }

    /// <summary>
    /// Classifies whether <paramref name="dataSource"/> resolves to a path on a network filesystem. Advisory.
    /// Returns <see cref="NetworkProbeResult.Network"/> on a confirmed network location,
    /// <see cref="NetworkProbeResult.Local"/> when it probed cleanly and the path is not network, and
    /// <see cref="NetworkProbeResult.Indeterminate"/> when the probe errored (so the guard can fail closed on
    /// uncertainty if opted in — ADR-0045). <paramref name="detail"/> describes the match/uncertainty for
    /// the guard's diagnostic message, including the probe error's type and message when it errored.
    /// </summary>
    internal static NetworkProbeResult IsLikelyNetwork(string dataSource, out string detail)
    {
        detail = "";
        // In-memory and unset paths are never on a filesystem at all — definitively local for guard purposes.
        if (string.IsNullOrEmpty(dataSource) || SqliteConnectionFactory.IsInMemory(dataSource))
            return NetworkProbeResult.Local;

        try
        {
            var full = Path.GetFullPath(dataSource);

            if (OperatingSystem.IsWindows())
            {
                // A verbatim or device path to a drive (\\?\C:\…, \\.\C:\…) names a file on that drive, so the drive
                // decides, exactly as for C:\…. Any other path that starts with two backslashes is a UNC path
                // (\\server\share\…, \\?\UNC\server\share\…), a network location by definition, or a device path to
                // something the probe cannot place (\\?\Volume{…}\…, \\?\GLOBALROOT\…, which can reach a share); both
                // are treated as network, the side that keeps WAL off a share.
                var onDrive = WindowsPathSpelling.DrivePath(full) ?? full;
                if (onDrive.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    detail = onDrive.StartsWith(WindowsPathSpelling.VerbatimUncPrefix, StringComparison.OrdinalIgnoreCase)
                        || !(onDrive.StartsWith(WindowsPathSpelling.VerbatimPrefix, StringComparison.Ordinal)
                             || onDrive.StartsWith(WindowsPathSpelling.DevicePrefix, StringComparison.Ordinal))
                        ? "UNC path"
                        : "a device path that names no drive letter";
                    return NetworkProbeResult.Network;
                }

                var root = Path.GetPathRoot(onDrive);
                if (!string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Network)
                {
                    detail = $"drive '{root}' is DriveType.Network";
                    return NetworkProbeResult.Network;
                }

                return NetworkProbeResult.Local;
            }

            // Unix: find the mounted filesystem whose mount point is the longest path-boundary prefix of the
            // resolved path, then classify that mount. (Longest-prefix so a nested mount like '/mnt/share' wins
            // over '/'.) DriveInfo enumerates mounts cross-platform; per-mount property reads are guarded because
            // an unreadable mount can throw — a read that throws makes the classification uncertain, not "local".
            DriveInfo? containing = null;
            var bestLength = -1;
            foreach (var drive in DriveInfo.GetDrives())
            {
                // A mount whose name cannot be read cannot contain the path as far as the probe can tell, so it is
                // skipped; if the path then matches no mount at all, the result is Indeterminate below.
                string mount;
                try { mount = drive.Name; }
                catch { continue; }

                if (IsPathUnderMount(full, mount) && mount.Length > bestLength)
                {
                    containing = drive;
                    bestLength = mount.Length;
                }
            }

            if (containing is not null)
            {
                DriveType type;
                string format;
                try
                {
                    type = containing.DriveType;
                    format = containing.DriveFormat;
                }
                catch (Exception ex)
                {
                    // The mount matched but its type/format could not be read (an exotic/locked mount). We cannot
                    // prove it is local — report Indeterminate so a strict consumer fails closed (ADR-0045). Any
                    // error means the same thing here, so every exception is caught; its type and message go into
                    // the detail so the operator reading the refusal can see why the probe failed.
                    detail = $"mount '{containing.Name}' filesystem type could not be determined ({Describe(ex)})";
                    return NetworkProbeResult.Indeterminate;
                }

                if (type == DriveType.Network || IsNetworkFormat(format))
                {
                    detail = $"mount '{containing.Name}' is {(string.IsNullOrEmpty(format) ? type.ToString() : format)}";
                    return NetworkProbeResult.Network;
                }

                return NetworkProbeResult.Local;
            }

            // No mount matched the path at all (unusual — '/' should always match). We could not place the path
            // on any known mount, so we cannot prove it local: Indeterminate, not a silent "local" (ADR-0045).
            detail = "no mount point matched the database path";
            return NetworkProbeResult.Indeterminate;
        }
        catch (Exception ex)
        {
            // The probe itself threw (e.g. Path.GetFullPath on a malformed path, DriveInfo.GetDrives failing).
            // We learned nothing — Indeterminate so a strict consumer can fail closed; by default the guard still
            // proceeds (fail-open) so a hiccup never blocks a local store (ADR-0045). Every exception means the same
            // thing here; its type and message go into the detail.
            detail = $"the network-filesystem probe could not complete ({Describe(ex)})";
            return NetworkProbeResult.Indeterminate;
        }
    }

    // The probe error as the guard's diagnostic shows it: the exception type and its message.
    private static string Describe(Exception ex) => $"{ex.GetType().Name}: {ex.Message}";

    // True if 'full' lives under mount point 'mount', matching on a path boundary so '/mnt/share' does not
    // spuriously match '/mnt/shareXYZ'. The root mount "/" is a prefix of every absolute path.
    private static bool IsPathUnderMount(string full, string mount)
    {
        if (!full.StartsWith(mount, StringComparison.Ordinal))
            return false;
        if (full.Length == mount.Length)
            return true;
        if (mount.EndsWith('/'))
            return true;
        return full[mount.Length] == '/';
    }
}
