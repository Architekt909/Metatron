using System.Diagnostics;
using Metatron.Projections;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The ADR-0020 scripted verification: append under load → Litestream replicates (file replica, fully
/// local) → restore → the restored database passes <c>VerifyIntegrity</c> and replays to the exact head.
/// Uses an UNENCRYPTED at-rest database deliberately: Litestream is an external tool that opens the file as
/// plain SQLite, so it cannot replicate Metatron's page-encrypted (SQLite3MultipleCiphers) file — it errors
/// SQLITE_NOTADB. Encrypted off-box backup is Metatron's OWN built-in durable replication (ADR-0029), not
/// Litestream (ADR-0078 corrects ADR-0020's boundary; see docs/backup-litestream.md). The keyed tamper-evident
/// chain (ADR-0017) stays ON, so this still proves the chain survives Litestream replication byte-for-byte.
/// NOT part of any gate: it needs the external Litestream binary (Windows is not an officially supported
/// Litestream platform), so it runs ONLY via <c>scripts/verify-litestream.ps1|.sh</c>
/// (<c>METATRON_LITESTREAM=1</c>) on a box that has it — and returns immediately otherwise.
/// </summary>
public sealed class LitestreamInteropTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static bool Enabled =>
        string.Equals(Environment.GetEnvironmentVariable("METATRON_LITESTREAM"), "1", StringComparison.Ordinal);

    private static string LitestreamBinary =>
        Environment.GetEnvironmentVariable("METATRON_LITESTREAM_BIN") is { Length: > 0 } bin ? bin : "litestream";

    [SkippableFact]
    public void Litestream_replicates_and_restores_an_unencrypted_metatron_database_intact()
    {
        // Runner-honoured Skip (Xunit.SkippableFact) — record this cell as SKIPPED, never a silent green
        // Passed, when the scripted Litestream setup is absent. See class docs and scripts/verify-litestream.*.
        Skip.IfNot(Enabled, "Litestream interop runs only via scripts/verify-litestream.* (METATRON_LITESTREAM=1) on a box with the litestream binary.");

        const int totalEvents = 200;
        var work = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "metatron-litestream-" + Path.GetRandomFileName())).FullName;
        var dbPath = Path.Combine(work, "source.db");
        var replicaUrl = "file://" + Path.Combine(work, "replica").Replace('\\', '/');
        var restoredPath = Path.Combine(work, "restored.db");

        Process? litestream = null;
        try
        {
            var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });
            var chainKeys = new InMemoryKeyProvider();
            using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: chainKeys))
            {
                // Some history BEFORE replication starts, the rest while Litestream is running — the
                // "append under load" half of the ADR's loop.
                Append(store, 1, 50);

                litestream = Process.Start(new ProcessStartInfo
                {
                    FileName = LitestreamBinary,
                    Arguments = $"replicate \"{dbPath}\" \"{replicaUrl}\"",
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                });
                litestream.Should().NotBeNull("litestream must be startable (see scripts/verify-litestream.*)");

                // Litestream's replicate server logs continuously to stdout/stderr; DRAIN both streams so its
                // OS pipe buffer can never fill and block the process. An unread, full pipe silently STALLS
                // replication — the exact failure the first real run hit (the replica stopped advancing). The
                // captured text is surfaced if the wait below times out, so a genuine break stays diagnosable.
                var server = litestream!;
                var serverLog = new System.Text.StringBuilder();
                void Capture(object? _, DataReceivedEventArgs e) { if (e.Data is { } line) { lock (serverLog) { serverLog.AppendLine(line); } } }
                server.OutputDataReceived += Capture;
                server.ErrorDataReceived += Capture;
                server.BeginOutputReadLine();
                server.BeginErrorReadLine();

                Append(store, 51, totalEvents);

                // Poll until the replica can restore to the full head (Litestream syncs about once per
                // second; the ceiling only bounds a genuinely broken setup).
                WaitUntilRestoredHeadReaches(totalEvents, replicaUrl, work, TimeSpan.FromSeconds(90), serverLog);
            }

            Restore(replicaUrl, restoredPath);

            // The restored file is a complete, intact Metatron database: unencrypted at rest (see class docs —
            // Litestream cannot read an encrypted file), chain-verified end to end via the keyed chain, and
            // replaying to the exact same head state.
            var restoredFactory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = restoredPath, Pooling = false, AllowUnencryptedAtRest = true });
            using var restored = new SqliteEventStore(restoredFactory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: new InMemoryKeyProvider());

            restored.LastSequence.Should().Be(totalEvents);
            var report = restored.VerifyIntegrity();
            report.IsValid.Should().BeTrue(report.Failure ?? "chain must verify on the restored copy");

            var projection = new SummingProjection();
            new Replayer(restored).Rebuild(projection);
            projection.Sum.Should().Be(Enumerable.Range(1, totalEvents).Sum(i => (long)i));
            projection.Position.Should().Be(totalEvents);
        }
        finally
        {
            if (litestream is not null && !litestream.HasExited)
            {
                litestream.Kill(entireProcessTree: true);
                litestream.WaitForExit(10_000);
            }

            litestream?.Dispose();
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (IOException)
            {
                // best-effort temp cleanup
            }
        }
    }

    private static void Append(SqliteEventStore store, int from, int through)
    {
        for (var i = from; i <= through; i++)
            store.Append(new EventData { StreamId = "s" + (i % 4), Kind = "test.n.v1", Payload = $$"""{"n":{{i}}}""", SchemaVersion = 1 });
    }

    private static void WaitUntilRestoredHeadReaches(
        long head, string replicaUrl, string workDir, TimeSpan ceiling, System.Text.StringBuilder serverLog)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var probePath = Path.Combine(workDir, "probe-" + sw.ElapsedMilliseconds + ".db");
            try
            {
                Restore(replicaUrl, probePath);
                using var probe = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = probePath, Pooling = false, AllowUnencryptedAtRest = true }).Open();
                using var cmd = probe.CreateCommand();
                cmd.CommandText = "SELECT COALESCE(MAX(sequence), 0) FROM events;";
                if (Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) >= head)
                    return;
            }
            catch (InvalidOperationException)
            {
                // replica not restorable yet — keep waiting
            }
            finally
            {
                if (File.Exists(probePath))
                    File.Delete(probePath);
            }

            if (sw.Elapsed > ceiling)
            {
                string log;
                lock (serverLog) { log = serverLog.ToString(); }
                throw new TimeoutException(
                    $"Litestream replica never reached head {head} within {ceiling}." +
                    (log.Length > 0 ? "\n--- litestream output ---\n" + log : ""));
            }

            Thread.Sleep(1000);
        }
    }

    private static void Restore(string replicaUrl, string outputPath)
    {
        using var restore = Process.Start(new ProcessStartInfo
        {
            FileName = LitestreamBinary,
            Arguments = $"restore -o \"{outputPath}\" \"{replicaUrl}\"",
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        })!;
        // Drain both streams concurrently so a chatty restore can't block on a full pipe before it exits.
        var stderr = restore.StandardError.ReadToEndAsync();
        _ = restore.StandardOutput.ReadToEndAsync();
        if (!restore.WaitForExit(60_000))
        {
            restore.Kill(entireProcessTree: true);
            throw new InvalidOperationException("litestream restore did not exit within 60s.");
        }

        if (restore.ExitCode != 0)
            throw new InvalidOperationException($"litestream restore failed ({restore.ExitCode}): {stderr.GetAwaiter().GetResult()}");
    }
}
