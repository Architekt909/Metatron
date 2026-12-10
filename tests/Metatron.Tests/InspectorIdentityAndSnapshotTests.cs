using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tool;
using Metatron.Trace;
using static Metatron.Tests.Fakes.InspectorCli;

namespace Metatron.Tests;

/// <summary>
/// The <c>metatron</c> inspector against a log a writer changes while verify reads it, against every payload codec
/// marker a Metatron writer stores, and against an <c>--output</c> that reaches the database through links; and
/// <see cref="FileIdentity"/>, which export and the re-key read. verify compares counts from one read of the log; a
/// marker from 6 to 255 is a consumer's own codec, shown as a placeholder and never damage, while a marker below 0 or
/// above 257 is damage; an output that is the database under another name is refused; and a file identity that cannot
/// be read is "cannot tell", which export and the re-key refuse, never "a different file".
/// </summary>
public sealed partial class InspectorIdentityAndSnapshotTests
{
    // The first and last ids open to a consumer's own codec, as the byte IPayloadCodec.CodecId is.
    private const byte FirstCustom = (byte)PayloadCodecMarker.FirstCustom;
    private const byte LastCustom = (byte)PayloadCodecMarker.LastCustom;

    // The text of the statement verify counts distinct event ids with (VerifyVerb.Run).
    private const string DistinctIdCount = "COUNT(DISTINCT id)";

    // The verify message for a log with fewer distinct ids than rows.
    private const string DuplicateIds = "duplicate event ids";

    private const string NotOnWindows =
        "A Linux and macOS fact: Windows lets only an administrator, or a user in Developer Mode, create a symbolic link.";

    private const string CannotCreateLink = "This account cannot create the link the fact needs here.";

    private const string OnlyOnWindows = "A Windows fact: it uses Windows file ids, hard links and path spellings.";

    // The st_mode file types (sys/stat.h) a statx buffer carries in these facts: a regular file and a FIFO.
    private const ushort RegularFileMode = 0x8000;  // S_IFREG
    private const ushort FifoMode = 0x1000;         // S_IFIFO

    // The ledger passwords of the re-key facts.
    private const string OldLedgerPassword = "inspector-identity-old";
    private const string NewLedgerPassword = "inspector-identity-new";

    // A run of decimal digits: one number in a line of output.
    private static readonly Regex DecimalNumber = new("[0-9]+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    [Fact]
    public void R01_verify_finds_no_duplicate_ids_when_an_append_commits_between_its_counts()
    {
        const int seeded = 5;
        using var db = new TempDbPath();
        var factory = SeedStore(db.DbFile, seeded);

        var (exit, _, stderr, distinctCounts) = VerifyWhileAWriterCommits(db.DbFile, [], () => AppendOne(db.DbFile, chainKeyProvider: null));

        distinctCounts.Should().Be(1, "verify counts distinct ids once, and the append runs as that count starts");
        EventCount(factory).Should().Be(seeded + 1, "the append committed while verify was reading");
        stderr.Should().NotContain(DuplicateIds, "every id in the log is unique; stderr was: {0}", stderr);
        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
    }

    [Fact]
    public void R02_verify_finds_no_duplicate_ids_when_a_truncation_commits_between_its_counts()
    {
        const int seeded = 6;
        const long keepFrom = 4;
        using var db = new TempDbPath();
        var factory = SeedStore(db.DbFile, seeded);

        var (exit, _, stderr, distinctCounts) = VerifyWhileAWriterCommits(db.DbFile, [], () => TruncateBelow(db.DbFile, keepFrom, chainKeyProvider: null));

        distinctCounts.Should().Be(1, "verify counts distinct ids once, and the truncation runs as that count starts");
        EventCount(factory).Should().Be(seeded - (keepFrom - 1), "the truncation committed while verify was reading");
        stderr.Should().NotContain(DuplicateIds, "every id in the log is unique; stderr was: {0}", stderr);
        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
    }

    [Fact]
    public void R03_verify_still_reports_a_really_repeated_id_with_both_counts()
    {
        const int seeded = 5;
        using var db = new TempDbPath();
        var factory = SeedStore(db.DbFile, seeded);
        // The UNIQUE index on id goes with the loosened table, so row 2 can take row 1's id.
        SqliteRaw.Exec(factory, LoosenEventsTable + "UPDATE events SET id = (SELECT id FROM events WHERE sequence = 1) WHERE sequence = 2;");

        var (exit, _, stderr) = Run("verify", db.DbFile);

        exit.Should().Be(ExitCode.VerifyProblems, "stderr was: {0}", stderr);
        var duplicateLine = stderr.Split('\n').Should().ContainSingle(line => line.Contains(DuplicateIds, StringComparison.Ordinal)).Which;
        // The line's numbers: the row count and the distinct-id count it reports.
        DecimalNumber.Matches(duplicateLine).Select(match => long.Parse(match.Value, CultureInfo.InvariantCulture))
            .Should().BeEquivalentTo(new long[] { seeded, seeded - 1 }, "the log holds {0} rows and {1} distinct ids", seeded, seeded - 1);
    }

    [Fact]
    public void R04_verify_of_a_keyed_chain_without_its_key_needs_the_key_when_an_append_commits_between_its_counts()
    {
        const int seeded = 4;
        using var db = new TempDbPath();
        var keys = new InMemoryKeyProvider();
        var factory = SeedStore(db.DbFile, seeded, chainKeyProvider: keys);

        var (exit, _, stderr, distinctCounts) = VerifyWhileAWriterCommits(db.DbFile, [], () => AppendOne(db.DbFile, keys));

        distinctCounts.Should().Be(1, "verify counts distinct ids once, and the append runs as that count starts");
        EventCount(factory).Should().Be(seeded + 1, "the append committed while verify was reading");
        ShouldShowNoStackTrace(stderr);
        stderr.Should().NotContain(DuplicateIds, "every id in the log is unique; stderr was: {0}", stderr);
        exit.Should().Be(ExitCode.ChainKeyNeeded, "the chain is keyed and no key was given; stderr was: {0}", stderr);
    }

    [Fact]
    public void R05_every_verb_reads_a_log_whose_payloads_a_consumer_codec_encoded()
    {
        const int appended = 4;
        using var db = new TempDbPath();
        var factory = PlaintextFactory(db.DbFile);
        using (var store = new SqliteEventStore(
            factory, new ManualClock(Origin), new MonotonicIdGenerator(), payloadCodec: new ConsumerCodec(FirstCustom), compressionMinBytes: 0))
        {
            for (var i = 1; i <= appended; i++)
                store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = $$"""{"n":{{i}}}""", SchemaVersion = 1 });
        }

        Enumerable.Range(1, appended).Select(sequence => SqliteRaw.ReadPayloadCodec(factory, sequence))
            .Should().AllBeEquivalentTo((long)FirstCustom, "with no threshold the store encodes every payload with its codec");
        var placeholder = EventReader.CustomCodecPlaceholder(FirstCustom);

        var (verifyExit, _, verifyErr) = Run("verify", db.DbFile);
        verifyErr.Should().NotContain("FAIL", "a consumer's codec is not damage");
        verifyExit.Should().Be(ExitCode.Ok, "stderr was: {0}", verifyErr);

        var (inspectExit, inspectOut, inspectErr) = Run("inspect", db.DbFile);
        inspectExit.Should().Be(ExitCode.Ok, "stderr was: {0}", inspectErr);
        inspectOut.Should().Contain(placeholder);

        var output = db.DbFile + ".ndjson";
        try
        {
            var (exportExit, exportOut, exportErr) = Run("export", db.DbFile, "--output", output);

            exportExit.Should().Be(ExitCode.Ok, "stderr was: {0}", exportErr);
            var exported = NdjsonEventFormat.ReadAll(new StringReader(File.ReadAllText(output)));
            exported.Should().HaveCount(appended).And.OnlyContain(@event => @event.Payload == placeholder);
            ShouldCountPlaceholderRows(exportOut, output, exported.Count(@event => @event.Payload == placeholder));
        }
        finally
        {
            File.Delete(output);
            File.Delete(output + ".partial");
        }
    }

    // The markers a Metatron writer stores that the keyless tool cannot decode, each with the payload text the reading
    // verbs show for it.
    public static TheoryData<long, string> MarkersShownAsAPlaceholder() => new()
    {
        { PayloadCodecMarker.EncryptedCompressedAad, EventReader.EncryptedPlaceholder },
        { PayloadCodecMarker.FirstCustom, EventReader.CustomCodecPlaceholder(PayloadCodecMarker.FirstCustom) },
        { PayloadCodecMarker.LastCustom, EventReader.CustomCodecPlaceholder(PayloadCodecMarker.LastCustom) },
        { PayloadCodecMarker.EncryptedVerbatimLabelled, EventReader.EncryptedPlaceholder },
        { PayloadCodecMarker.EncryptedCompressedLabelled, EventReader.EncryptedPlaceholder },
    };

    [Theory]
    [MemberData(nameof(MarkersShownAsAPlaceholder))]
    public void R06_a_marker_from_the_writers_range_reads_as_its_placeholder_in_every_verb(long marker, string placeholder)
    {
        const long altered = 2;
        using var db = new TempDbPath();
        SqliteRaw.SetPayloadCodec(SeedStore(db.DbFile, 3), altered, marker);

        var (inspectExit, inspectOut, inspectErr) = Run("inspect", db.DbFile);
        inspectExit.Should().Be(ExitCode.Ok, "stderr was: {0}", inspectErr);
        inspectOut.Should().Contain(placeholder);

        var (exportExit, exportOut, exportErr) = Run("export", db.DbFile);
        exportExit.Should().Be(ExitCode.Ok, "stderr was: {0}", exportErr);
        NdjsonEventFormat.ReadAll(new StringReader(exportOut)).Should().ContainSingle(@event => @event.Sequence == altered)
            .Which.Payload.Should().Be(placeholder);

        // The marker is part of what the chain hashes, so the chain may fail here; only a codec problem is asserted.
        var (_, _, verifyErr) = Run("verify", db.DbFile);
        CodecFailures(verifyErr).Should().BeEmpty("a marker a Metatron writer stores is not damage");
    }

    // The markers just outside the range a Metatron writer stores: below the verbatim marker, above the last
    // key-scoped one.
    public static TheoryData<long> MarkersOutsideTheWritersRange() =>
        new() { PayloadCodecMarker.Verbatim - 1, PayloadCodecMarker.EncryptedCompressedLabelled + 1 };

    [Theory]
    [MemberData(nameof(MarkersOutsideTheWritersRange))]
    public void R06_a_marker_below_0_or_above_257_is_damage_in_every_verb(long marker)
    {
        const long altered = 2;
        using var db = new TempDbPath();
        SqliteRaw.SetPayloadCodec(SeedStore(db.DbFile, 3), altered, marker);
        var codecWords = string.Create(CultureInfo.InvariantCulture, $"payload codec {marker}");
        var sequenceWords = string.Create(CultureInfo.InvariantCulture, $"sequence {altered}");

        foreach (var verb in new[] { "inspect", "export" })
        {
            var (exit, _, stderr) = Run(verb, db.DbFile);
            exit.Should().Be(ExitCode.Corrupt, "{0} cannot read the row; stderr was: {1}", verb, stderr);
            stderr.Should().Contain(codecWords).And.Contain(sequenceWords);
        }

        var (_, _, verifyErr) = Run("verify", db.DbFile);
        CodecFailures(verifyErr).Should().ContainSingle().Which.Should().Contain(codecWords);
    }

    // The codec ids at the edges of the ones open to a consumer: the compression slot and the custom range.
    public static TheoryData<byte> CodecIdsOpenToAConsumer() => new() { PayloadCodecMarker.Zstd, FirstCustom, LastCustom };

    [Theory]
    [MemberData(nameof(CodecIdsOpenToAConsumer))]
    public void R07_the_store_takes_a_codec_on_the_compression_slot_and_on_6_to_255(byte codecId)
    {
        using var db = new TempDbPath();

        var open = () => new SqliteEventStore(
            PlaintextFactory(db.DbFile), new ManualClock(Origin), new MonotonicIdGenerator(), payloadCodec: new ConsumerCodec(codecId)).Dispose();

        open.Should().NotThrow("codec id {0} is open to a consumer's codec", codecId);
    }

    [Fact]
    public void R08_a_file_id_info_is_compared_in_all_128_bits_and_a_none_id_is_no_identity()
    {
        const ulong volume = 0x0123_4567_89AB_CDEF;
        var lowHalf = new UInt128(0, 0x1111_2222_3333_4444);
        var highHalfToo = new UInt128(0x5555_6666_7777_8888, 0x1111_2222_3333_4444);

        var low = FileIdentity.FromFileIdInfo(FileIdInfo(volume, lowHalf));
        var high = FileIdentity.FromFileIdInfo(FileIdInfo(volume, highHalfToo));

        low.Should().Be(new FileId(volume, lowHalf));
        high.Should().Be(new FileId(volume, highHalfToo));
        FileIdentity.Compare(FileEntry.Present(FileKind.FileOrDirectory, low), FileEntry.Present(FileKind.FileOrDirectory, high))
            .Should().Be(FileSameness.Different, "two ids that share their low 64 bits are two files");
        FileIdentity.Compare(
                FileEntry.Present(FileKind.FileOrDirectory, FileIdentity.FromFileIdInfo(FileIdInfo(volume, highHalfToo))),
                FileEntry.Present(FileKind.FileOrDirectory, high))
            .Should().Be(FileSameness.Same);
        FileIdentity.FromFileIdInfo(FileIdInfo(volume, UInt128.Zero)).Should().BeNull("a file id of 0 is no id ([MS-FSCC] 2.1.10)");
        FileIdentity.FromFileIdInfo(FileIdInfo(volume, UInt128.MaxValue)).Should().BeNull("a file id of all ones is no id ([MS-FSCC] 2.1.10)");
        var shortBuffer = () => FileIdentity.FromFileIdInfo(new byte[FileIdentity.FileIdInfoBytes - 1]);
        shortBuffer.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void R09_a_statx_answer_is_read_only_when_it_holds_the_type_and_the_inode()
    {
        const uint major = 259;
        const uint minor = 3;
        const ulong inode = 0x0000_00AB_CDEF_0123;
        var device = ((ulong)major << 32) | minor;

        FileIdentity.ParseStatx(Statx(FileIdentity.StatxType, RegularFileMode, major, minor, inode))
            .Should().Be(FileEntry.Unreadable, "statx filled no inode");
        FileIdentity.ParseStatx(Statx(FileIdentity.StatxType | FileIdentity.StatxIno, RegularFileMode, major, minor, inode))
            .Should().Be(FileEntry.Present(FileKind.FileOrDirectory, new FileId(device, inode)));
        FileIdentity.ParseStatx(Statx(FileIdentity.StatxType | FileIdentity.StatxIno, FifoMode, major, minor, inode))
            .Should().Be(FileEntry.Present(FileKind.Special, new FileId(device, inode)));
    }

    [SkippableFact]
    public void R10_export_refuses_an_output_whose_file_identity_cannot_be_read()
    {
        using var db = new TempDbPath();
        SeedStore(db.DbFile, 3);
        var output = db.DbFile + ".hardlink.ndjson";
        try
        {
            Skip.IfNot(TryCreateHardLink(output, db.DbFile), CannotCreateLink);
            var before = File.ReadAllBytes(db.DbFile);

            var (exit, _, stderr) = ExportWithFileIdentity(db.DbFile, output, Override(output, FileEntry.Unreadable));

            exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
            stderr.Should().Contain(Path.GetFileName(output)).And.Contain("cannot read the file identity").And.Contain("Nothing was written");
            stderr.Should().NotContainEquivalentOf("remove", "the output may be the database under another name");
            File.ReadAllBytes(db.DbFile).Should().Equal(before, "export must never write over the database it reads");
            File.Exists(output + ".partial").Should().BeFalse();
        }
        finally
        {
            File.Delete(output);
        }
    }

    [Fact]
    public void R10_export_refuses_an_output_whose_partial_file_identity_cannot_be_read()
    {
        using var db = new TempDbPath();
        SeedStore(db.DbFile, 3);
        var output = db.DbFile + ".previous.ndjson";
        var partial = output + ".partial";
        File.WriteAllText(output, "previous export\n");
        File.WriteAllText(partial, "interrupted export\n");
        try
        {
            var before = File.ReadAllBytes(db.DbFile);

            var (exit, _, stderr) = ExportWithFileIdentity(
                db.DbFile, output, Override(partial, FileEntry.Present(FileKind.FileOrDirectory, id: null)));

            exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
            stderr.Should().Contain(".partial").And.Contain("cannot read the file identity");
            File.ReadAllBytes(db.DbFile).Should().Equal(before, "export must never write over the database it reads");
            File.ReadAllText(output).Should().Be("previous export\n", "nothing was written");
            File.ReadAllText(partial).Should().Be("interrupted export\n", "nothing was written");
        }
        finally
        {
            File.Delete(output);
            File.Delete(partial);
        }
    }

    [Fact]
    public void R10_export_refuses_an_existing_output_when_the_database_file_identity_cannot_be_read()
    {
        using var db = new TempDbPath();
        SeedStore(db.DbFile, 3);
        var output = db.DbFile + ".previous.ndjson";
        File.WriteAllText(output, "previous export\n");
        try
        {
            var before = File.ReadAllBytes(db.DbFile);

            var (exit, _, stderr) = ExportWithFileIdentity(
                db.DbFile, output, Override(db.DbFile, FileEntry.Present(FileKind.FileOrDirectory, id: null)));

            exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
            stderr.Should().Contain(Path.GetFileName(db.DbFile)).And.Contain("a file of the database");
            stderr.Should().NotContainEquivalentOf("remove", "the output may be the database under another name");
            File.ReadAllBytes(db.DbFile).Should().Equal(before, "export must never write over the database it reads");
            File.ReadAllText(output).Should().Be("previous export\n", "nothing was written");
            File.Exists(output + ".partial").Should().BeFalse();
        }
        finally
        {
            File.Delete(output);
        }
    }

    [Fact]
    public void R11_export_writes_an_output_that_is_a_device_or_pipe_with_no_file_identity()
    {
        const int seeded = 3;
        using var db = new TempDbPath();
        SeedStore(db.DbFile, seeded);
        var output = db.DbFile + ".device.ndjson";
        try
        {
            var (exit, _, stderr) = ExportWithFileIdentity(db.DbFile, output, Override(output, FileEntry.Present(FileKind.Special, id: null)));

            exit.Should().Be(ExitCode.Ok, "a device or pipe is never the database; stderr was: {0}", stderr);
            NdjsonEventFormat.ReadAll(new StringReader(File.ReadAllText(output))).Should().HaveCount(seeded);
            File.Exists(output + ".partial").Should().BeFalse("a device or pipe is written in place");
        }
        finally
        {
            File.Delete(output);
        }
    }

    [SkippableFact]
    public void R12_export_refuses_a_symbolic_link_to_a_hard_link_of_the_database()
    {
        Skip.If(OperatingSystem.IsWindows(), NotOnWindows);
        using var db = new TempDbPath();
        SeedStore(db.DbFile, 3);
        var hardLink = db.DbFile + ".hardlink";
        var symbolicLink = db.DbFile + ".symlink.ndjson";
        try
        {
            Skip.IfNot(TryCreateHardLink(hardLink, db.DbFile), CannotCreateLink);
            Skip.IfNot(TryCreateSymbolicLink(symbolicLink, hardLink), CannotCreateLink);
            var before = File.ReadAllBytes(db.DbFile);

            var (exit, _, stderr) = Run("export", db.DbFile, "--output", symbolicLink);

            File.ReadAllBytes(db.DbFile).Should().Equal(before, "export must never write over the database it reads");
            exit.Should().Be(ExitCode.UsageError, "the link reaches a second name of the database; stderr was: {0}", stderr);
        }
        finally
        {
            File.Delete(symbolicLink);
            File.Delete(hardLink);
        }
    }

    [Fact]
    public async Task R13_a_rekey_to_an_existing_target_whose_file_identity_cannot_be_read_is_refused_and_changes_nothing()
    {
        using var source = new TempDbPath();
        using var target = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");
        using (var store = OpenLedger(source.DbFile, OldLedgerPassword, oldVault))
            store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = """{"n":1}""", SchemaVersion = 1 });
        byte[] unrelated = [1, 2, 3, 4, 5, 6, 7, 8];
        File.WriteAllBytes(target.DbFile, unrelated);
        var sourceBefore = File.ReadAllBytes(source.DbFile);

        var rekey = () => Rekey(source.DbFile, target.DbFile, oldVault, newVault, Override(target.DbFile, FileEntry.Unreadable));

        (await rekey.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("cannot tell whether the target").And.Contain("Nothing was changed");
        File.ReadAllBytes(source.DbFile).Should().Equal(sourceBefore, "the source is untouched");
        File.ReadAllBytes(target.DbFile).Should().Equal(unrelated, "the target is untouched");
        File.Exists(target.DbFile + ".rekey.partial").Should().BeFalse("the refusal comes before any working file");
    }

    [Fact]
    public async Task R14_an_in_place_rekey_spelled_as_the_source_runs_when_no_file_identity_can_be_read()
    {
        const int appended = 2;
        using var path = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");
        using (var store = OpenLedger(path.DbFile, OldLedgerPassword, oldVault))
        {
            for (var i = 1; i <= appended; i++)
                store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = $$"""{"n":{{i}}}""", SchemaVersion = 1 });
        }

        var result = await Rekey(path.DbFile, path.DbFile, oldVault, newVault, _ => FileEntry.Unreadable);

        result.Performed.Should().BeTrue("a target spelled exactly as the source is the source, with no identity read");
        using var reopened = OpenLedger(path.DbFile, NewLedgerPassword, newVault);
        reopened.ReadFrom(0).Should().HaveCount(appended, "the ledger opens under the new password and keys");
    }

    [Fact]
    public void R15_a_path_with_no_entry_reads_as_missing()
    {
        using var dir = new TempDirectory("metatron-file-identity-", create: true);

        FileIdentity.Read(Path.Combine(dir.Path, "absent.db")).Should().Be(FileEntry.Missing);
        FileIdentity.Read(Path.Combine(dir.Path, "absent", "absent.db")).Should().Be(FileEntry.Missing, "a missing folder holds no entry");
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")] // skips on Windows, so the Unix file-mode calls are never reached there
    public void R15_a_file_in_a_folder_this_account_cannot_search_reads_as_unreadable()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix file modes do not exist on Windows.");
        Skip.If(Environment.IsPrivilegedProcess, "This process may search a folder it has no permission on (it runs as root).");
        using var dir = new TempDirectory("metatron-file-identity-", create: true);
        var folder = Path.Combine(dir.Path, "closed");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "ledger.db");
        File.WriteAllBytes(file, [1, 2, 3]);
        File.SetUnixFileMode(folder, UnixFileMode.None);
        try
        {
            FileIdentity.Read(file).Should().Be(FileEntry.Unreadable, "whether the file exists cannot be told without search permission");
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [SkippableFact]
    [Trait("Platform", "Windows")] // a Windows fact: it skips elsewhere
    public void R16_on_windows_a_held_file_reads_its_identity_and_a_hard_link_to_it_is_the_same_file()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), OnlyOnWindows);
        using var dir = new TempDirectory("metatron-file-identity-", create: true);
        var held = Path.Combine(dir.Path, "held.db");
        var link = Path.Combine(dir.Path, "held-link.db");
        var other = Path.Combine(dir.Path, "other.db");
        var rekeyLock = Path.Combine(dir.Path, "ledger.db.rekey.lock");
        File.WriteAllBytes(held, [1, 2, 3]);
        File.WriteAllBytes(other, [4, 5, 6]);
        Skip.IfNot(TryCreateHardLink(link, held), CannotCreateLink);
        using var holder = new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        // Held as the re-key holds its single-flight lock: no sharing, deleted on close.
        using var lockHolder = new FileStream(rekeyLock, FileMode.Create, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);

        var heldEntry = FileIdentity.Read(held);
        var lockEntry = FileIdentity.Read(rekeyLock);

        heldEntry.State.Should().Be(FileEntryState.Present, "a handle that reads only attributes meets no sharing mode");
        heldEntry.Id.Should().NotBeNull("an NTFS file has a 128-bit file id");
        FileIdentity.Compare(held, link, FileIdentity.Read).Should().Be(FileSameness.Same, "a hard link is a second name of the file");
        FileIdentity.Compare(held, other, FileIdentity.Read).Should().Be(FileSameness.Different);
        lockEntry.State.Should().Be(FileEntryState.Present, "a held re-key lock is an entry");
        lockEntry.Id.Should().NotBeNull("a held re-key lock has a file id");
    }

    [SkippableFact]
    [Trait("Platform", "Windows")] // a Windows fact: it skips elsewhere
    public void R17_on_windows_export_refuses_a_globalroot_spelling_of_a_hard_link_to_the_database_and_still_writes_to_nul()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), OnlyOnWindows);
        using var db = new TempDbPath();
        SeedStore(db.DbFile, 3);
        var link = db.DbFile + ".hardlink.ndjson";
        try
        {
            Skip.IfNot(TryCreateHardLink(link, db.DbFile), CannotCreateLink);
            var before = File.ReadAllBytes(db.DbFile);

            // \GLOBALROOT\??\ is the object manager's directory of DOS device names, so each spelling reaches the link by
            // its drive path: one through the \\?\ prefix, one through the \\.\ prefix.
            foreach (var spelling in new[] { @"\\?\GLOBALROOT\??\" + link, @"\\.\GLOBALROOT\??\" + link })
            {
                var (exit, _, stderr) = Run("export", db.DbFile, "--output", spelling);

                File.ReadAllBytes(db.DbFile).Should().Equal(before, "export through {0} must never write over the database it reads", spelling);
                exit.Should().Be(ExitCode.UsageError, "{0} reaches a second name of the database; stderr was: {1}", spelling, stderr);
                stderr.Should().Contain("is the database being exported");
                File.Exists(link + ".partial").Should().BeFalse("the refusal comes before anything is written");
            }

            var (nulExit, _, nulErr) = Run("export", db.DbFile, "--output", @"\\.\NUL");
            nulExit.Should().Be(ExitCode.Ok, "the NUL device is written in place; stderr was: {0}", nulErr);
        }
        finally
        {
            File.Delete(link);
            File.Delete(link + ".partial");
        }
    }

    // verify's FAIL lines that name a payload codec.
    private static IEnumerable<string> CodecFailures(string verifyErr) =>
        verifyErr.Split('\n').Where(line => line.Contains("verify: FAIL", StringComparison.Ordinal) && line.Contains("payload codec", StringComparison.Ordinal));

    // Asserts token S: export's summary line says how many exported rows carry a placeholder payload, after the
    // output path it names.
    private static void ShouldCountPlaceholderRows(string exportOut, string output, int placeholderRows)
    {
        var summary = exportOut.Split('\n').Should().ContainSingle(line => line.Contains("Exported", StringComparison.Ordinal)).Which;
        summary.Should().Contain("placeholder payload").And.Contain(output);
        var afterOutput = summary[(summary.IndexOf(output, StringComparison.Ordinal) + output.Length)..];
        // The numbers after the output path; the path itself can hold digits.
        DecimalNumber.Matches(afterOutput).Select(match => int.Parse(match.Value, CultureInfo.InvariantCulture))
            .Should().Contain(placeholderRows, "the summary counts the rows shown as a placeholder");
    }

    // Runs verify on the inspector's own read-only connection, and runs `write` through another connection once, as
    // verify's distinct-id count starts. SQLite calls a trace callback as a statement first begins executing
    // (sqlite3_trace). Returns verify's exit code and output, and how many statements counted distinct ids.
    private static (int Exit, string Stdout, string Stderr, int DistinctCounts) VerifyWhileAWriterCommits(
        string dbFile, string[] options, Action write)
    {
        var parsed = CliOptions.Parse("verify", [dbFile, .. options]);
        using var connection = DatabaseOpener.Open(dbFile, password: null);
        var distinctCounts = 0;
        ExceptionDispatchInfo? writeFailure = null;
        SQLitePCL.raw.sqlite3_trace(connection.Handle!, (object _, string sql) =>
        {
            if (!sql.Contains(DistinctIdCount, StringComparison.Ordinal) || ++distinctCounts > 1)
                return;

            // An exception must not unwind through SQLite's native frames; it is kept and thrown once verify returns.
            try
            {
                write();
            }
            catch (Exception ex)
            {
                writeFailure = ExceptionDispatchInfo.Capture(ex);
            }
        }, null);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = VerifyVerb.Run(connection, parsed, stdout, stderr);
        writeFailure?.Throw();
        return (exit, stdout.ToString(), stderr.ToString(), distinctCounts);
    }

    // Appends one event through a store of its own, as a second writer on the file does, and closes it. Its ids
    // carry their own prefix, so they never repeat a seeded id.
    private static void AppendOne(string dbFile, IKeyProvider? chainKeyProvider)
    {
        using var store = new SqliteEventStore(
            PlaintextFactory(dbFile), new ManualClock(Origin), new MonotonicIdGenerator("late-"), chainKeyProvider: chainKeyProvider);
        store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = """{"late":true}""", SchemaVersion = 1 });
    }

    // Truncates the events below `keepFrom` through a store of its own and closes it. The numeric overload takes the
    // caller's word that snapshots cover the prefix it drops.
    private static void TruncateBelow(string dbFile, long keepFrom, IKeyProvider? chainKeyProvider)
    {
        using var store = new SqliteEventStore(
            PlaintextFactory(dbFile), new ManualClock(Origin), new MonotonicIdGenerator("late-"), chainKeyProvider: chainKeyProvider);
        store.Maintenance.TruncateBelow(keepFrom, coveredThroughSequence: keepFrom - 1);
    }

    private static long EventCount(SqliteConnectionFactory factory)
    {
        using var connection = factory.Open();
        using var count = connection.CreateCommand();
        // One integer: the number of rows in the events table.
        count.CommandText = "SELECT COUNT(*) FROM events;";
        return (long)count.ExecuteScalar()!;
    }

    // Gives an existing file a second name, with CreateHardLinkW on Windows and ln(1) elsewhere; false when refused.
    private static bool TryCreateHardLink(string link, string existing)
    {
        if (OperatingSystem.IsWindows())
            return CreateHardLinkW(link, existing, IntPtr.Zero);

        var start = new ProcessStartInfo("ln") { RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(existing);
        start.ArgumentList.Add(link);
        using var ln = Process.Start(start) ?? throw new InvalidOperationException("could not start ln");
        _ = ln.StandardError.ReadToEnd();
        ln.WaitForExit();
        return ln.ExitCode == 0;
    }

    // Creates `link` as a symbolic link to `target`, or returns false when this account may not create one.
    private static bool TryCreateSymbolicLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // A FILE_ID_INFO buffer holding `volume` and `file` at the offsets FileIdentity reads them from.
    private static byte[] FileIdInfo(ulong volume, UInt128 file)
    {
        var buffer = new byte[FileIdentity.FileIdInfoBytes];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(FileIdentity.FileIdInfoVolumeOffset), volume);
        BinaryPrimitives.WriteUInt128LittleEndian(buffer.AsSpan(FileIdentity.FileIdInfoFileIdOffset), file);
        return buffer;
    }

    // A statx buffer as a call that returned 0 fills it: the mask of the fields filled, the mode, the inode and the
    // device numbers, at the offsets FileIdentity reads them from.
    private static byte[] Statx(uint mask, ushort mode, uint devMajor, uint devMinor, ulong inode)
    {
        var buffer = new byte[FileIdentity.StatxBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(FileIdentity.StatxMaskOffset), mask);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(FileIdentity.StatxModeOffset), mode);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(FileIdentity.StatxInoOffset), inode);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(FileIdentity.StatxDevMajorOffset), devMajor);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(FileIdentity.StatxDevMinorOffset), devMinor);
        return buffer;
    }

    // FileIdentity.Read, except that a path with the file name of `file` reads as `entry`. Matched by name, because the
    // export reads some paths resolved (on macOS, /private/var/... for /var/...).
    private static Func<string, FileEntry> Override(string file, FileEntry entry)
    {
        var name = Path.GetFileName(file);
        return path => string.Equals(Path.GetFileName(path), name, StringComparison.Ordinal) ? entry : FileIdentity.Read(path);
    }

    // Runs export to `output` on the inspector's own connection, reading every file identity with `readEntry`, and
    // returns the exit code and output as the CLI entry point reports them: a refusal's message goes to stderr.
    private static (int Exit, string Stdout, string Stderr) ExportWithFileIdentity(string dbFile, string output, Func<string, FileEntry> readEntry)
    {
        var options = CliOptions.Parse("export", [dbFile, "--output", output]);
        using var connection = DatabaseOpener.Open(dbFile, password: null);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            var exit = ExportVerb.Run(connection, dbFile, options, stdout, stderr, sourceEncrypted: false, readEntry);
            return (exit, stdout.ToString(), stderr.ToString());
        }
        catch (CliError refusal)
        {
            return (refusal.ExitCode, stdout.ToString(), stderr.ToString() + refusal.Message);
        }
    }

    // An encrypted ledger store whose chain and payload keys come from `vault`.
    private static SqliteEventStore OpenLedger(string path, string password, TestKeyVault vault) =>
        new(new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path, Password = password, Pooling = false }),
            new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: vault.NonRevocable(), payloadKeyProvider: vault.NonRevocable());

    // Re-keys `source` (old password and vault) into `target` (new password and vault), reading every file identity the
    // re-key compares with `readEntry`.
    private static Task<SqliteRekeyResult> Rekey(
        string source, string target, TestKeyVault oldVault, TestKeyVault newVault, Func<string, FileEntry> readEntry) =>
        SqliteEventStore.RekeyAsync(new SqliteRekeyRequest
        {
            Source = new SqliteDatabaseOptions { DataSource = source, Password = OldLedgerPassword },
            CurrentChainKeyProvider = oldVault.NonRevocable(),
            CurrentPayloadKeyProvider = oldVault.NonRevocable(),
            Target = new SqliteDatabaseOptions { DataSource = target, Password = NewLedgerPassword, FileIdentityForTests = readEntry },
            NewChainKeyProvider = newVault.NonRevocable(),
            NewPayloadKeyProvider = newVault.NonRevocable(),
        }, new ManualClock(Origin), new MonotonicIdGenerator());

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);

    // A consumer's own payload codec on any id: it stores a payload's bytes reversed, and reverses them back.
    private sealed class ConsumerCodec(byte codecId) : IPayloadCodec
    {
        public byte CodecId => codecId;

        public byte[] Encode(ReadOnlySpan<byte> plaintext) => Reverse(plaintext);

        public byte[] Decode(ReadOnlySpan<byte> encoded) => Reverse(encoded);

        private static byte[] Reverse(ReadOnlySpan<byte> bytes)
        {
            var reversed = bytes.ToArray();
            Array.Reverse(reversed);
            return reversed;
        }
    }
}
