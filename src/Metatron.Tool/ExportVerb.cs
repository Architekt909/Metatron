using System.Globalization;
using System.Text;
using Metatron.Sqlite;
using Metatron.Trace;
using Microsoft.Data.Sqlite;

namespace Metatron.Tool;

// `metatron export`: writes every event as the NDJSON trace (ADR-0002), to stdout or to --output FILE. Rows are
// read and written one at a time, so the size of the log never bounds the memory the export needs.
internal static class ExportVerb
{
    // The files SQLite keeps beside a database: the write-ahead log, its shared-memory index, and the rollback
    // journal. Writing over any of them damages the database as surely as writing over the file itself.
    private static readonly string[] SidecarSuffixes =
        [SqliteSidecar.WalSuffix, SqliteSidecar.SharedMemorySuffix, SqliteSidecar.RollbackJournalSuffix];

    // An export to a new or ordinary file is written under this suffix and renamed onto the file only once it is
    // complete, so a failure part way through never leaves a half-written file under the name the operator asked for.
    private const string PartialSuffix = ".partial";

    // UTF-8 without a BOM: the NDJSON trace's encoding.
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // Linux file systems are case-sensitive; the Windows and macOS defaults are not, and there a path that differs
    // only in case names the same file. The resolved folders already carry the case on disk (realpath and the Windows
    // final path both return it), but a sidecar that does not exist yet has no case on disk to compare. The cost of
    // folding case: on a case-sensitive APFS volume, an output such as Events.db-journal beside events.db is refused
    // although it names a different file. That false refusal is accepted; the reverse would be a missed sidecar.
    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    // `fileIdentityForTests` is a test-only seam: it stands in for FileIdentity.Read for every file identity the export
    // reads (the output, its partial file, the database and each sidecar). Null in production.
    public static int Run(
        SqliteConnection connection, string dbPath, CliOptions options, TextWriter stdout, TextWriter stderr, bool sourceEncrypted,
        Func<string, FileEntry>? fileIdentityForTests = null)
    {
        var toFile = options.TryGet("output", out var path);
        var allowPlaintext = options.Has("allow-plaintext-export");
        var force = options.Has("force");

        // Exporting an encrypted store produces decoded, plaintext NDJSON — turning an encrypted ledger into clear
        // text in a terminal, a file, or (worst) a CI log that gets archived in the open (ADR-0039). Mirror the
        // library's ArchiveSegment(allowPlaintextExport:) guard: require an explicit acknowledgement, and refuse the
        // stdout target (the easiest place to leak it) unless --force is also given. A plaintext store is exempt —
        // its data is already in the clear at rest, so the export reveals nothing new.
        if (sourceEncrypted)
        {
            if (!allowPlaintext)
            {
                throw new CliError(ExitCode.Failure,
                    "metatron: refusing to export an ENCRYPTED database as PLAINTEXT: the NDJSON would contain "
                    + "decoded events in the clear. Pass --allow-plaintext-export to acknowledge, and protect the "
                    + "output yourself (e.g. an encrypted volume). For a file, add --output FILE; to stdout, also "
                    + "add --force.");
            }

            if (!toFile && !force)
            {
                throw new CliError(ExitCode.Failure,
                    "metatron: refusing to write a PLAINTEXT export of an encrypted database to stdout (a terminal "
                    + "or CI log is the easiest place to leak it). Use --output FILE, or add --force to write the "
                    + "clear text to stdout anyway.");
            }
        }

        // Counts the rows the export writes with a placeholder payload, for the summary below.
        var placeholders = new PlaceholderTally();
        if (!toFile)
        {
            NdjsonEventFormat.WriteAll(stdout, EventReader.ReadAll(connection, placeholders));
            return ExitCode.Ok;
        }

        var kind = CheckOutputPath(path, dbPath, fileIdentityForTests ?? FileIdentity.Read);
        var exported = kind == OutputKind.Direct
            ? WriteDirect(path, EventReader.ReadAll(connection, placeholders))
            : WriteThroughPartialFile(path, EventReader.ReadAll(connection, placeholders), replacing: kind == OutputKind.RegularFile, stderr);

        // A direct output may be this process's own stdout (--output /dev/stdout), where the summary would land inside
        // the NDJSON, so it goes to stderr then. A placeholder payload is not the event's payload, so the summary says
        // how many rows carry one.
        var summary = kind == OutputKind.Direct ? stderr : stdout;
        summary.WriteLine(placeholders.Rows == 0
            ? string.Create(CultureInfo.InvariantCulture, $"Exported {exported} event(s) to {path}.")
            : string.Create(CultureInfo.InvariantCulture, $"Exported {exported} event(s) to {path}. {placeholders.Rows} of them carry a ")
                + "placeholder payload, which the tool cannot decode (an encrypted payload, or a consumer's own codec).");
        return ExitCode.Ok;
    }

    // Refuses, before any event is read, an --output that can only fail or would destroy something: a directory, the
    // database or one of its sidecars (under the final name or, when the export is staged, the partial one), an existing
    // file the export cannot tell from them, or an existing file this process cannot write. The inspector is read-only by
    // contract, and opening an output truncates it. Returns how the output is written (see OutputTarget).
    private static OutputKind CheckOutputPath(string path, string dbPath, Func<string, FileEntry> readEntry)
    {
        if (Directory.Exists(path))
            throw CliError.Usage($"metatron: cannot export to '{path}': it is a directory. Name a file with --output.");

        var (kind, reached) = OutputTarget.Classify(path, readEntry);
        var partial = StagingPath(path);
        var output = CheckAgainstDatabase(path, reached, dbPath, readEntry);
        var staged = kind == OutputKind.Direct
            ? new OutputCheck(OutputVerdict.Clear, UnreadFile: null)
            : CheckAgainstDatabase(partial, readEntry(partial), dbPath, readEntry);

        if (output.Verdict == OutputVerdict.IsDatabase || staged.Verdict == OutputVerdict.IsDatabase)
        {
            throw CliError.Usage(
                kind == OutputKind.Direct
                    ? $"metatron: refusing to export to '{path}': it is the database being exported, or one of its sidecar files, "
                        + "and writing there would destroy it. Choose a different --output file."
                    : $"metatron: refusing to export to '{path}': it (or '{partial}', which the export writes first) is the "
                        + "database being exported, or one of its sidecar files, and writing there would destroy it. Choose a different "
                        + "--output file.");
        }

        if (output.Verdict == OutputVerdict.CannotTell)
            throw CannotTell(path, path, output.UnreadFile!, dbPath);
        if (staged.Verdict == OutputVerdict.CannotTell)
            throw CannotTell(path, partial, staged.UnreadFile!, dbPath);

        // A staged export replaces an existing file by renaming onto it, which a read-only file does not stop on every
        // platform; opening it for writing first (without truncating it) keeps a read-only output refused everywhere.
        // A direct output needs no probe: it is opened before any event is read, and that open reports the same errors.
        if (kind == OutputKind.RegularFile)
        {
            try
            {
                using var probe = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (UnauthorizedAccessException)
            {
                throw new CliError(ExitCode.Failure, $"metatron: cannot write to '{path}': permission denied.");
            }
            catch (IOException ex)
            {
                throw new CliError(ExitCode.Failure, $"metatron: cannot write to '{path}': {ex.Message}");
            }
        }

        return kind;
    }

    // The refusal of an existing `checkedPath` (the output, or the partial file the export writes first) that the export
    // cannot tell from the database, because the file identity of `unreadFile` cannot be read. None of these texts advises
    // removing a file: any file it names may be the database itself under another name.
    private static CliError CannotTell(string path, string checkedPath, string unreadFile, string dbPath)
    {
        var refusal = $"metatron: refusing to export to '{path}': the tool cannot read the file identity of '{unreadFile}'";
        if (!string.Equals(unreadFile, checkedPath, StringComparison.Ordinal))
        {
            return CliError.Usage(
                refusal + $", a file of the database being exported, so it cannot tell whether '{checkedPath}' is that file. "
                + "Nothing was written. Choose an --output that does not exist yet.");
        }

        return string.Equals(checkedPath, path, StringComparison.Ordinal)
            ? CliError.Usage(
                refusal + $", so it cannot tell that file from the database '{dbPath}' or its sidecar files. Nothing was "
                + "written. Choose an --output that does not exist yet, in a folder this account can read.")
            : CliError.Usage(
                refusal + $", where the export is staged, so it cannot tell that file from the database '{dbPath}' or its "
                + $"sidecar files. Nothing was written, and '{checkedPath}' is as it was. Choose another --output name.");
    }

    // Writes the events straight to a link, device or pipe (OutputKind.Direct). No staging applies: a failure part way
    // through leaves what was already written, as a shell redirection would.
    private static long WriteDirect(string path, IEnumerable<EventEnvelope> events)
    {
        try
        {
            // FileMode.Create truncates the regular file a link points to, and creates the file a dangling link names,
            // as a shell's `>` does; a device or pipe cannot be truncated, and .NET ignores the error that truncating
            // one returns. FileShare.ReadWrite takes no lock on a device other processes share. The stream is opened
            // before the first event is read, so an output that cannot be opened fails before the export starts.
            using var writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), Utf8NoBom);
            return WriteEvents(writer, events);
        }
        catch (DirectoryNotFoundException)
        {
            throw new CliError(ExitCode.Failure, $"metatron: cannot write to '{path}': its folder does not exist.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new CliError(ExitCode.Failure, $"metatron: cannot write to '{path}': permission denied.");
        }
        catch (IOException ex)
        {
            throw new CliError(ExitCode.Failure, $"metatron: cannot write to '{path}': {ex.Message}");
        }
    }

    // Writes the events to <path>.partial, flushes it to disk, and renames it onto path once every event is written.
    // The partial file is created before the try, so a refused create deletes nothing; a failure inside the try deletes
    // the entry at the partial file's name and leaves path as it was. When that delete fails too (another program holds
    // the file), a line on stderr names the leftover before the failure is reported. When it replaces an existing file,
    // the partial file takes that file's permissions: on Unix its mode bits are copied before any event is written, so
    // the export of a private file is never readable by others while it is being written; on Windows File.Replace
    // carries the replaced file's attributes and access control list over to the replacement. The owner and any hard
    // links to the old file are not kept: the export is a new file under the old name.
    private static long WriteThroughPartialFile(string path, IEnumerable<EventEnvelope> events, bool replacing, TextWriter stderr)
    {
        var partial = StagingPath(path);
        var stream = CreateStagingFile(path, partial);
        try
        {
            long exported;
            using (stream)
            {
                if (replacing && !OperatingSystem.IsWindows())
                    File.SetUnixFileMode(stream.SafeFileHandle, File.GetUnixFileMode(path));

                using (var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: -1, leaveOpen: true))
                    exported = WriteEvents(writer, events);

                // The rename must not publish a file whose bytes are only in the operating system's cache: a power
                // loss after the rename would leave a truncated export under the final name.
                stream.Flush(flushToDisk: true);
            }

            if (replacing && OperatingSystem.IsWindows())
                File.Replace(partial, path, destinationBackupFileName: null);
            else
                File.Move(partial, path, overwrite: true);
            return exported;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            RemoveStagingFile(partial, stderr);
            throw new CliError(ExitCode.Failure, ex is UnauthorizedAccessException
                ? $"metatron: cannot write to '{path}': permission denied."
                : $"metatron: cannot write to '{path}': {ex.Message}");
        }
        catch
        {
            // A damaged row (reported as corrupt data) or any other failure part way through: no output under path.
            RemoveStagingFile(partial, stderr);
            throw;
        }
    }

    // Deletes the staging file of a failed export. When it cannot be deleted, the user is told: it holds the rows written
    // before the failure, decoded plaintext for an encrypted store, and its name refuses the next export until it is gone.
    private static void RemoveStagingFile(string partial, TextWriter stderr)
    {
        if (!FileCleanup.TryDelete(partial))
        {
            stderr.WriteLine(
                $"metatron: the export failed and could not delete '{partial}'. It holds the events written before the "
                + "failure, which are decoded plaintext when the store is encrypted. Delete it once no program has it open.");
        }
    }

    // The name the export stages `path` under: the output's name plus PartialSuffix.
    private static string StagingPath(string path) => path + PartialSuffix;

    // Creates the staging file `partial` only where nothing is at its name, so the export never opens or writes a file it
    // did not create. CreateNew is the line that decides: the operating system refuses to create a name that
    // exists (DurableFileSystem.IsNameTaken). A link or a folder at the name is refused before it, so a link is never
    // followed, dangling or not (FileInfo.LinkTarget, as OutputTarget reads one), and a folder, which Windows reports as a
    // denied access, gets the same refusal.
    private static FileStream CreateStagingFile(string path, string partial)
    {
        try
        {
            if (new FileInfo(partial).LinkTarget is not null || Directory.Exists(partial))
                throw StagingNameTaken(path, partial);
            return new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (DirectoryNotFoundException)
        {
            throw new CliError(ExitCode.Failure, $"metatron: cannot write to '{path}': its folder does not exist.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new CliError(ExitCode.Failure,
                $"metatron: cannot write to '{path}': permission denied creating '{partial}' beside it, where the export is staged.");
        }
        catch (IOException ex) when (DurableFileSystem.IsNameTaken(ex))
        {
            throw StagingNameTaken(path, partial);
        }
        catch (IOException ex)
        {
            throw new CliError(ExitCode.Failure, $"metatron: cannot write to '{path}': {ex.Message}");
        }
    }

    // The refusal of a staging name that is already taken. The export cannot tell whose file it is: the user's own, one
    // an interrupted export left, or the staging file of an export that is still running. So the advice keeps the file
    // first, and offers its removal only for a leftover that no running export still writes.
    private static CliError StagingNameTaken(string path, string partial) =>
        CliError.Usage(
            $"metatron: refusing to export to '{path}': '{partial}' already exists. The export stages its output under that "
            + "name and creates it only when nothing is there, so nothing was written. If the file is yours, keep it: move "
            + "it aside or choose another --output. If an interrupted export left it and no other "
            + $"export to '{path}' is running, remove it and run the export again.");

    // Writes every event as one NDJSON line and returns how many were written.
    private static long WriteEvents(TextWriter writer, IEnumerable<EventEnvelope> events)
    {
        long count = 0;
        NdjsonEventFormat.WriteAll(writer, Counted());
        return count;

        IEnumerable<EventEnvelope> Counted()
        {
            foreach (var @event in events)
            {
                count++;
                yield return @event;
            }
        }
    }

    // Whether `candidate` (the output, or its partial file) is the database file or one of its sidecars, as far as can be
    // told. Two checks, because either alone misses a case:
    // - Spelling: the candidate and every protected path are resolved by the operating system (ResolvedPath: every
    //   symbolic link, junction, mounted folder and device prefix on the way), then compared as strings. This is the
    //   only check that can see a sidecar SQLite has not created yet.
    // - Identity: when the candidate exists, it is compared by the operating system's file identity (FileIdentity: volume
    //   and file id on Windows, device and inode on POSIX) with the database and each existing sidecar. That catches the
    //   names a spelling cannot, such as a hard link. A candidate that is a device, pipe or
    //   socket is no database file. When an identity cannot be read (a FAT or exFAT volume, a share that reports none, a
    //   folder this account may not search), the candidate cannot be told from the database, and the answer names the
    //   file whose identity was not read.
    // Where the sidecars are depends on the system when the database path is itself a link. SQLite keeps them beside
    // the path it opened the database by: on Windows the path as given, whose folder it does not resolve (MEASURED,
    // Windows 11: opening links\link.db, a link to real\events.db, created links\link.db-wal and links\link.db-shm); on
    // Linux and macOS the path with every link followed (MEASURED, macOS 26: the -wal and -shm appeared beside
    // real/events.db). Both sets are protected on every system: an output that is refused only because it is where the
    // other system would put a sidecar is still a sidecar's name, and choosing another file costs nothing.
    private static OutputCheck CheckAgainstDatabase(string candidate, FileEntry candidateEntry, string dbPath, Func<string, FileEntry> readEntry)
    {
        var resolved = ResolvedPath.Of(candidate);
        var asGiven = Path.GetFullPath(dbPath);
        var database = ResolvedPath.Of(dbPath);
        string[] protectedPaths =
        [
            database,
            .. SidecarSuffixes.Select(suffix => ResolvedPath.Of(asGiven + suffix)),
            .. SidecarSuffixes.Select(suffix => ResolvedPath.Of(database + suffix)),
        ];
        if (protectedPaths.Any(path => string.Equals(resolved, path, PathComparison)))
            return new OutputCheck(OutputVerdict.IsDatabase, UnreadFile: null);

        switch (candidateEntry)
        {
            case { State: FileEntryState.Missing }:
            case { State: FileEntryState.Present, Kind: FileKind.Special }:
                return new OutputCheck(OutputVerdict.Clear, UnreadFile: null);
            case { State: FileEntryState.Unreadable } or { Id: null }:
                return new OutputCheck(OutputVerdict.CannotTell, candidate);
        }

        // Each file of the database that exists, by both of its spellings; a file with no entry is never the candidate.
        string? unread = null;
        foreach (var file in new[] { asGiven, database }.SelectMany(db => SidecarSuffixes.Select(suffix => db + suffix).Prepend(db)))
        {
            switch (FileIdentity.Compare(candidateEntry, readEntry(file)))
            {
                case FileSameness.Same:
                    return new OutputCheck(OutputVerdict.IsDatabase, UnreadFile: null);
                case FileSameness.Unknown:
                    unread ??= file;
                    break;
            }
        }

        return unread is null
            ? new OutputCheck(OutputVerdict.Clear, UnreadFile: null)
            : new OutputCheck(OutputVerdict.CannotTell, unread);
    }

    // What CheckAgainstDatabase found for one candidate.
    private enum OutputVerdict
    {
        // No file of the database is the candidate.
        Clear,

        // The candidate is the database file or one of its sidecars.
        IsDatabase,

        // The candidate exists, and a file identity needed to tell it from the database cannot be read.
        CannotTell,
    }

    // One answer of CheckAgainstDatabase. UnreadFile names the file whose identity could not be read, for CannotTell.
    private readonly record struct OutputCheck(OutputVerdict Verdict, string? UnreadFile);
}
