using Metatron;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The loudly-named insecure <see cref="UnprotectedFileKeyProvider"/>. It emits a one-time runtime warning through the
/// <see cref="ILogSink"/> port when it is actually used (ADR-0040): the class name warns at compile time, and the
/// warning surfaces an accidental production wiring at runtime. With no sink wired it stays silent. Its key files
/// are minted first-writer-wins, and a name that is not a legal file name is stored under a hashed file name.
/// </summary>
public sealed class UnprotectedFileKeyProviderTests
{
    [Fact]
    public void Using_the_insecure_provider_logs_a_one_time_warning_via_the_sink()
    {
        using var dir = new TempDirectory("metatron-unprotected-keys-");
        var sink = new InMemoryLogSink();
        var provider = new UnprotectedFileKeyProvider(dir.Path, sink);

        // No warning until the provider is actually used (construction alone is not the risk).
        sink.Entries.Should().BeEmpty("constructing the provider has not yet exposed a key");

        var first = provider.GetOrCreateKey("alpha");
        first.Should().HaveCount(32, "the provider still mints a real key");

        // Exactly one Warning, naming the risk and pointing at the secure providers.
        sink.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should()
                .ContainEquivalentOf("UnprotectedFileKeyProvider")
                .And.ContainEquivalentOf("insecure")
                .And.ContainEquivalentOf("DpapiKeyProvider");

        // Subsequent key access (more names, repeats) must NOT re-warn — it is a one-time signal.
        provider.GetOrCreateKey("alpha");
        provider.GetOrCreateKey("beta");
        provider.GetOrCreateKey("gamma", 16);
        sink.Entries.Where(e => e.Level == LogLevel.Warning).Should().HaveCount(1, "the warning fires once, not per key");
    }

    [Fact]
    public void Without_a_sink_the_provider_is_silent_and_unchanged()
    {
        // With no sink wired the provider has nowhere to warn: it must not throw, and it still mints real, stable keys.
        using var dir = new TempDirectory("metatron-unprotected-keys-");
        var provider = new UnprotectedFileKeyProvider(dir.Path);
        var key = provider.GetOrCreateKey("alpha");
        key.Should().HaveCount(32);
        provider.GetOrCreateKey("alpha").Should().Equal(key, "the same name returns the same key");
    }

    [Fact]
    public async Task Concurrent_first_mints_of_one_name_converge_on_the_key_on_disk()
    {
        // Several fresh providers race to mint the same key in one empty directory. The atomic no-clobber publish lets
        // exactly one creator win; every loser must converge on the winner's key rather than keep its own, so all
        // callers hold the one key the file holds, whatever the interleaving.
        const int racers = 8;
        using var dir = new TempDirectory("metatron-unprotected-keys-");
        using var start = new ManualResetEventSlim();
        var mints = Enumerable.Range(0, racers)
            .Select(_ => Task.Factory.StartNew(
                () =>
                {
                    start.Wait();
                    return new UnprotectedFileKeyProvider(dir.Path).GetOrCreateKey("k");
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))
            .ToArray();

        start.Set();
        var keys = await Task.WhenAll(mints).WaitAsync(TimeSpan.FromSeconds(60));

        var onDisk = File.ReadAllBytes(Path.Combine(dir.Path, "k.key"));
        keys.Should().OnlyContain(k => k.SequenceEqual(onDisk), "every racer converges on the one key that was published");
    }

    [Fact]
    public void A_name_that_is_not_a_legal_file_name_is_stored_under_the_same_hashed_file_name_DPAPI_uses()
    {
        // A per-scope key name holds a ':', illegal in a Windows file name; '/' is illegal on every OS, so this case runs
        // the same everywhere. Storing such a name under its hash is what lets per-scope keys work on Windows.
        using var dir = new TempDirectory("metatron-unprotected-keys-");
        var provider = new UnprotectedFileKeyProvider(dir.Path);

        var key = provider.GetOrCreateKey("scope/with/slashes");

        provider.GetOrCreateKey("scope/with/slashes").Should().Equal(key, "the name maps to one file, so the key is stable");
        Directory.GetFiles(dir.Path).Select(Path.GetFileName).Should().ContainSingle()
            .Which.Should().MatchRegex(@"^mtkek-[0-9a-f]{64}\.key$", "the file is named by the hash, as the DPAPI provider names it");
    }
}
