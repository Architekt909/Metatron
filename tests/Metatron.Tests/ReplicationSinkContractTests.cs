using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The <see cref="IDurableReplicationSink"/> contract (Metatron ADR-0029), asserted over EVERY implementation by one
/// theory per behaviour: a fresh sink is empty; a base round-trips and a second put replaces it; appended frame runs
/// read back concatenated in append order; generations are isolated and listed ascending (oldest-first); the
/// completeness manifest (ADR-0053) round-trips; and an id that is not a single safe path segment is refused by every
/// member that takes one. The shipped <see cref="FileSystemReplicationSink"/> and the in-memory test double must never
/// silently diverge.
/// </summary>
public sealed class ReplicationSinkContractTests
{
    public static TheoryData<string> Sinks => new() { InMemory, FileSystem };

    private const string InMemory = "InMemory";
    private const string FileSystem = "FileSystem";

    [Theory]
    [MemberData(nameof(Sinks))]
    public async Task A_sink_round_trips_generations_bases_and_frames(string kind)
    {
        using var subject = SinkUnderTest.Create(kind);
        var sink = subject.Sink;

        (await sink.ListGenerationsAsync()).Should().BeEmpty("nothing is replicated yet");
        (await sink.OpenBaseAsync("0001")).Should().BeNull("an unknown generation has no base");
        (await sink.ReadFramesAsync("0001")).Should().BeEmpty("an unknown generation has no frames");

        // The base is STREAMED in and out (ADR-0072): put it from a stream, read it back through OpenBaseAsync.
        await sink.PutBaseAsync("0001", new MemoryStream([1, 2, 3]));
        await sink.AppendFramesAsync("0001", new byte[] { 10, 11 });
        await sink.AppendFramesAsync("0001", new byte[] { 12 });
        await sink.PutBaseAsync("0002", new MemoryStream([4, 5]));

        (await ReadBaseBytesAsync(sink, "0001")).Should().Equal(new byte[] { 1, 2, 3 }, "the base round-trips");
        (await sink.ReadFramesAsync("0001")).Should().Equal(new byte[] { 10, 11, 12 }, "frame runs concatenate in append order");
        (await ReadBaseBytesAsync(sink, "0002")).Should().Equal(new byte[] { 4, 5 }, "a second generation is isolated");
        (await sink.ReadFramesAsync("0002")).Should().BeEmpty("frames appended to one generation never leak into another");
        (await sink.ListGenerationsAsync()).Should().Equal(new[] { "0001", "0002" }, "generations list ascending (oldest-first)");
    }

    [Theory]
    [MemberData(nameof(Sinks))]
    public async Task A_second_base_put_replaces_the_first(string kind)
    {
        using var subject = SinkUnderTest.Create(kind);
        var sink = subject.Sink;

        await sink.PutBaseAsync("0001", new MemoryStream([1, 2, 3]));
        await sink.PutBaseAsync("0001", new MemoryStream([9]));

        (await ReadBaseBytesAsync(sink, "0001")).Should().Equal(new byte[] { 9 }, "PutBaseAsync replaces any prior base for the generation");
        (await sink.ListGenerationsAsync()).Should().Equal(new[] { "0001" }, "replacing a base does not add a generation");
    }

    [Theory]
    [MemberData(nameof(Sinks))]
    public async Task The_manifest_round_trips_is_replaced_by_a_later_put_and_is_per_generation(string kind)
    {
        using var subject = SinkUnderTest.Create(kind);
        var sink = subject.Sink;

        (await sink.ReadManifestAsync("0001")).Should().BeNull("an unknown generation has no manifest");

        await sink.PutBaseAsync("0001", new MemoryStream([1]));
        await sink.PutBaseAsync("0002", new MemoryStream([2]));
        (await sink.ReadManifestAsync("0001")).Should().BeNull("a base alone records no completeness watermark");

        await sink.PutManifestAsync("0001", new ReplicationManifest { HeadSequence = 7 });
        (await sink.ReadManifestAsync("0001")).Should().Be(new ReplicationManifest { HeadSequence = 7 }, "the manifest round-trips");

        await sink.PutManifestAsync("0001", new ReplicationManifest { HeadSequence = 9 });
        (await sink.ReadManifestAsync("0001")).Should().Be(new ReplicationManifest { HeadSequence = 9 }, "a later manifest replaces the earlier one");
        (await sink.ReadManifestAsync("0002")).Should().BeNull("a manifest belongs to one generation only");
    }

    // Ids that are not one safe path segment on every platform: empty, the two relative-directory names, a separator
    // and an embedded NUL. (Characters invalid only on Windows are left out, because the file sink follows the host's
    // file-name rules and they are legal names on Linux and macOS.)
    public static TheoryData<string, string> UnsafeIds => new()
    {
        { InMemory, "" }, { InMemory, "." }, { InMemory, ".." }, { InMemory, "sub/dir" }, { InMemory, "nul\0byte" },
        { FileSystem, "" }, { FileSystem, "." }, { FileSystem, ".." }, { FileSystem, "sub/dir" }, { FileSystem, "nul\0byte" },
    };

    [Theory]
    [MemberData(nameof(UnsafeIds))]
    public async Task Every_member_that_takes_a_generation_refuses_an_unsafe_id_and_writes_nothing(string kind, string generation)
    {
        using var subject = SinkUnderTest.Create(kind);
        var sink = subject.Sink;
        var members = new (string Member, Func<Task> Call)[]
        {
            ("PutBaseAsync", () => sink.PutBaseAsync(generation, new MemoryStream([1]))),
            ("AppendFramesAsync", () => sink.AppendFramesAsync(generation, new byte[] { 1 })),
            ("OpenBaseAsync", () => sink.OpenBaseAsync(generation)),
            ("ReadFramesAsync", () => sink.ReadFramesAsync(generation)),
            ("PutManifestAsync", () => sink.PutManifestAsync(generation, new ReplicationManifest { HeadSequence = 1 })),
            ("ReadManifestAsync", () => sink.ReadManifestAsync(generation)),
        };

        foreach (var (member, call) in members)
        {
            (await call.Should().ThrowAsync<ArgumentException>($"{member} must fail closed on an id that is not one safe path segment"))
                .Which.ParamName.Should().Be("generation", $"{member} names the offending argument");
        }

        (await sink.ListGenerationsAsync()).Should().BeEmpty("a refused call writes nothing");
    }

    [Fact]
    public async Task A_null_generation_id_is_refused_by_both_sinks()
    {
        foreach (var kind in new[] { InMemory, FileSystem })
        {
            using var subject = SinkUnderTest.Create(kind);
            var put = () => subject.Sink.PutBaseAsync(null!, new MemoryStream([1]));
            await put.Should().ThrowAsync<ArgumentNullException>($"{kind}: a null id is refused").WithParameterName("generation");
        }
    }

    [Fact]
    public async Task A_file_sink_manifest_that_does_not_parse_reads_as_absent()
    {
        // FileSystemReplicationSink stores the watermark as decimal text. A damaged file must read as "no manifest"
        // (the unguarded legacy restore), never throw: a corrupt watermark must not be more fatal than a missing one.
        using var directory = new TempDirectory("metatron-replica-");
        var sink = new FileSystemReplicationSink(directory.Path);
        await sink.PutManifestAsync("0001", new ReplicationManifest { HeadSequence = 7 });

        // The manifest is the only file the put wrote into the generation's directory; damage it in place.
        var manifestFile = Directory.GetFiles(Path.Combine(directory.Path, "0001")).Should().ContainSingle().Subject;
        await File.WriteAllTextAsync(manifestFile, "not-a-sequence");

        (await sink.ReadManifestAsync("0001")).Should().BeNull("an unparseable manifest is treated as absent");
    }

    // Reads a generation's base back through the streamed port (ADR-0072) into bytes for assertion.
    private static async Task<byte[]?> ReadBaseBytesAsync(IDurableReplicationSink sink, string generation)
    {
        var stream = await sink.OpenBaseAsync(generation);
        if (stream is null)
            return null;
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            return buffer.ToArray();
        }
    }

    // One sink under test, with the temporary directory the file sink writes to (deleted on dispose).
    private sealed class SinkUnderTest : IDisposable
    {
        private readonly TempDirectory? _directory;

        private SinkUnderTest(IDurableReplicationSink sink, TempDirectory? directory)
        {
            Sink = sink;
            _directory = directory;
        }

        public IDurableReplicationSink Sink { get; }

        public static SinkUnderTest Create(string kind)
        {
            if (kind == InMemory)
                return new SinkUnderTest(new InMemoryReplicationSink(), directory: null);
            if (kind == FileSystem)
            {
                var directory = new TempDirectory("metatron-replica-");
                return new SinkUnderTest(new FileSystemReplicationSink(directory.Path), directory);
            }

            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown sink kind.");
        }

        public void Dispose() => _directory?.Dispose();
    }
}
