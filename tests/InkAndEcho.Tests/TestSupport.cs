using InkAndEcho.Cli;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using Metatron;
using Metatron.Sqlite;
using Metatron.Testing;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;

namespace InkAndEcho.Tests;

// A self-cleaning temp directory for the tests that touch real disk (the encrypted store, the vault).
internal sealed class TempDir : IDisposable
{
    internal string Root { get; }

    internal TempDir() => Root = Directory.CreateTempSubdirectory("ie-test-").FullName;

    internal string PathTo(string name) => System.IO.Path.Combine(Root, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class TestKeys
{
    // A REVOCABLE in-memory key store — the kit's headless stand-in for an OS keystore. Share ONE instance across a
    // test's open/reopen so keys persist like a real keystore; RevokeKey destroys a key so a later mint is a fresh,
    // unrelated one (the revocation contract).
    internal static DelegateKeyProvider Revocable() => HeadlessKeystore.Revocable();

    // The two keystore kinds `play` adapts to, as the choice the verb receives. Handing one in means the machine's
    // own keystore decides nothing: every machine runs both branches, and no fallback banner reaches stderr.
    internal static KeystoreSelector.KeystoreChoice RevocableChoice() => new(Revocable(), Revocable: true);

    internal static KeystoreSelector.KeystoreChoice FallbackChoice(string keyDirectory) =>
        KeystoreSelector.UnprotectedFallback(keyDirectory, TextWriter.Null);
}

// `play` on a keystore the test chose. With --quiet it writes nothing to stdout and, with a keystore handed in,
// nothing to stderr, so a test that plays this way needs no place in the console collection.
internal static class PlayVerb
{
    internal static Task<int> RunAsync(KeystoreSelector.KeystoreChoice keystore, params string[] args) =>
        PlayCommand.RunAsync(new CommandLine(args, InkAndEchoCli.ValueFlags), _ => keystore);
}

/*
  THE CONSOLE COLLECTION RULE, stated once. Console.Out, Error and In are process-wide, and xUnit runs test classes in
  parallel. So a class belongs in [Collection(ConsoleCapture.Collection)] when any of its tests SWAPS one of them (it
  captures output, or scripts input) or WRITES to one through the CLI (every usage error prints the usage text to
  stdout; a verb without --quiet prints its frames; a verb on the machine's keystore may print the fallback banner to
  stderr). A writer running beside a capturer lands its text in the capturer's StringWriter, and the capturer then
  fails for a reason that has nothing to do with it. A test that does neither - a pure function, a quiet `play` on a
  keystore the test hands in, the engine driven directly - stays out, so the serialized chain stays short.

  Every `demo` run stays in ONE class as well: the demo keeps its throwaway save at one path per PROCESS
  (DemoCommand), so two demos running at once in one test host delete each other's save.
*/
internal static class ConsoleCapture
{
    internal const string Collection = SharedConsole.Name;

    internal static Task<(int Exit, string Out, string Error)> RunAsync(string[] args, string? input = null) =>
        RunAsync(() => InkAndEchoCli.Run(args), input);

    // Run a verb with stdout and stderr captured and, when `input` is given, stdin scripted from it.
    internal static async Task<(int Exit, string Out, string Error)> RunAsync(Func<Task<int>> verb, string? input = null)
    {
        ArgumentNullException.ThrowIfNull(verb);
        var output = new StringWriter();
        var errors = new StringWriter();
        var outWas = Console.Out;
        var errWas = Console.Error;
        var inWas = Console.In;
        Console.SetOut(output);
        Console.SetError(errors);
        if (input is not null)
            Console.SetIn(new StringReader(input));
        try
        {
            var exit = await verb();
            return (exit, output.ToString(), errors.ToString());
        }
        finally
        {
            Console.SetOut(outWas);
            Console.SetError(errWas);
            if (input is not null)
                Console.SetIn(inWas);
        }
    }
}

// The bootstrap every engine-level test repeats: a fresh state, an engine on a log, the run started.
internal sealed class TestCampaign
{
    // More turns than any campaign plays: a real run ends (caught or walked away) far below it, so a bot loop that
    // reaches it is a softlock and fails rather than hanging the suite. ReplayParity keeps the same ceiling privately.
    internal const int TurnCeiling = 5000;

    private readonly IEventWriter _writer;
    private readonly ulong _seed;
    private readonly Action<string>? _shred;
    private readonly Action<string>? _revoke;

    private TestCampaign(IEventWriter writer, IEventLog log, CampaignState state, TurnEngine engine, ulong seed, Action<string>? shred, Action<string>? revoke)
    {
        _writer = writer;
        Log = log;
        State = state;
        Engine = engine;
        _seed = seed;
        _shred = shred;
        _revoke = revoke;
    }

    internal IEventLog Log { get; }

    internal CampaignState State { get; }

    internal TurnEngine Engine { get; }

    // On the in-memory log, under the deterministic profile: what the parity oracle and the goldens drive.
    internal static TestCampaign Start(ulong seed, string name = "Auto")
    {
        var log = new InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        return Start(log, log, seed, name);
    }

    // On a real encrypted store, with the shred wired (and the Rite's revoke when asked for), as `play` wires them.
    internal static TestCampaign StartOn(SqliteEventStore store, ulong seed, string name = "Auto", bool withRevoke = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        return Start(store, store, seed, name, store.Maintenance.ShredStreamKey, withRevoke ? store.Maintenance.RevokeScopeKey : null);
    }

    // The bot plays until `done` holds or the run ends; returns whether `done` holds.
    internal bool PlayUntil(Func<CampaignState, bool> done)
    {
        ArgumentNullException.ThrowIfNull(done);
        var guard = 0;
        while (!done(State) && !Engine.IsOver && guard++ < TurnCeiling)
            Engine.PlayTurn(AutoScribe.Decide(State, Engine.CurrentPage));
        return done(State);
    }

    // The bot plays the run to its end; returns whether it ended within the ceiling.
    internal bool PlayToTheEnd()
    {
        PlayUntil(_ => false);
        return Engine.IsOver;
    }

    // What a relaunch does: fold the log ALONE into a fresh state, build a fresh engine on it with the same seed and
    // wiring, and Resume, which completes a half-finished turn. The returned campaign plays on from there.
    internal TestCampaign Reboot()
    {
        var rebuilt = new CampaignState(EventRegistry.PostRebinding());
        foreach (var envelope in Log.ReadFrom(0))
            rebuilt.Apply(envelope);
        var engine = new TurnEngine(_writer, Log, EventRegistry.PreRebinding(), rebuilt, _seed, DeterministicProfile.RunId(_seed), _shred, _revoke);
        engine.Resume();
        return new TestCampaign(_writer, Log, rebuilt, engine, _seed, _shred, _revoke);
    }

    private static TestCampaign Start(
        IEventWriter writer, IEventLog log, ulong seed, string name, Action<string>? shred = null, Action<string>? revoke = null)
    {
        var state = new CampaignState(EventRegistry.PostRebinding());
        var engine = new TurnEngine(writer, log, EventRegistry.PreRebinding(), state, seed, DeterministicProfile.RunId(seed), shred, revoke);
        engine.Start(name);
        return new TestCampaign(writer, log, state, engine, seed, shred, revoke);
    }
}

// Seeds are independent - each run owns its log, and the sample holds no mutable static state - so a sweep over
// them may run in parallel and still prove exactly what the serial loop proved.
internal static class Sweep
{
    // Half the cores: xUnit runs other test classes beside a sweep, and a sweep that took every core would only move
    // the wait into them.
    internal static int Degree => Math.Max(1, Environment.ProcessorCount / 2);

    // The seeds from `from` to `to`, inclusive.
    internal static IEnumerable<ulong> Seeds(ulong from, ulong to)
    {
        for (var seed = from; seed <= to; seed++)
            yield return seed;
    }

    // Run `assert` over every item and return one line per item that failed, in input order, so a red run names every
    // failing seed instead of stopping at the first.
    internal static IReadOnlyList<string> FailuresOf<T>(IEnumerable<T> items, Action<T> assert)
    {
        ArgumentNullException.ThrowIfNull(assert);
        return items
            .AsParallel()
            .AsOrdered()
            .WithDegreeOfParallelism(Degree)
            .Select(item =>
            {
                try
                {
                    assert(item);
                    return null;
                }
                catch (Xunit.Sdk.XunitException ex)
                {
                    return $"{item}: {ex.Message}";
                }
            })
            .OfType<string>()
            .ToList();
    }
}

/*
  Books a class's tests read, prepared ONCE (per class, or for the console collection by ConsoleBooks) and all at the
  same time. Preparing a book - a quiet `play`, or
  the engine driven directly - writes to no Console stream, so the preparations run in parallel even for a class in
  the console collection: only what a test captures has to be serialized, not the recording it reads. A class in that
  collection that recorded its books inside its tests would make the whole serialized chain wait on every recording.
*/
public abstract class Bookshelf : IAsyncLifetime, IDisposable
{
    private readonly TempDir _temp = new();
    private readonly Dictionary<string, Func<string, Task>> _recipes = new(StringComparer.Ordinal);

    // The path of the book prepared under `name`.
    internal string PathOf(string name) => _temp.PathTo(name + ".db");

    public Task InitializeAsync() =>
        Task.WhenAll(_recipes.Select(recipe => Task.Run(() => recipe.Value(PathOf(recipe.Key)))));

    // The folder goes in Dispose, which xUnit calls after DisposeAsync.
    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _temp.Dispose();
        GC.SuppressFinalize(this);
    }

    // Register how the book `name` is prepared; it runs, beside the others, when the class starts.
    protected void Add(string name, Func<string, Task> prepare) => _recipes.Add(name, prepare);

    // `play --auto --quiet` of a seed, which must finish cleanly.
    protected static async Task Played(Func<string[], Task<int>> play, string db, ulong seed, params string[] extra)
    {
        ArgumentNullException.ThrowIfNull(play);
        string[] args = ["play", db, "--seed", seed.ToString(System.Globalization.CultureInfo.InvariantCulture), "--auto", "--quiet", .. extra];
        var exit = await play(args);
        if (exit != ExitCodes.Ok)
            throw new InvalidOperationException($"recording seed {seed} exited {exit}");
    }
}

// A seed-8 book recorded through `play` on the machine's own keystore, for the tests of one class that only read it.
// The machine's keystore on purpose: `inspect` and `replay` find a book's keys with KeystoreSelector and take no
// keystore from their caller, so a book written with any other keystore would not open under them.
public sealed class RecordedBook : Bookshelf
{
    // Seed 8: the short campaign that ends caught, the one the screen golden pins.
    internal const ulong Seed = 8;

    public RecordedBook() => Add("book", db => Played(args => InkAndEchoCli.Run(args), db, Seed));

    internal string Path => PathOf("book");

    internal static Task<int> RecordAsync(string db, ulong seed) =>
        InkAndEchoCli.Run(["play", db, "--seed", seed.ToString(System.Globalization.CultureInfo.InvariantCulture), "--auto", "--quiet"]);

    // The log as the verbs read it, through the same keystore; no banner, because this read is the test's own.
    internal static IReadOnlyList<EventEnvelope> ReadLog(string db)
    {
        var keys = KeystoreSelector.Select(db, TextWriter.Null);
        using var store = StoreComposition.Open(db, keys.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        return store.ReadFrom(0);
    }
}

// One way to damage a book, shared by every test that needs one. The shape matters: a TEXT value written into the
// BLOB `payload` column fails in the adapter, casting the column, before any projection or Oath is reached ("Unable
// to cast object of type 'System.String' to type 'System.Byte[]'"), while forged bytes read back and fail at the
// decrypt ("Encrypted payload blob is too short to carry nonce + tag"). Real tampering produces bytes, so bytes are
// what this writes, and two copies of it could not quietly disagree about which failure they test.
internal static class DamagedBook
{
    // Rewrite one event's payload through a second connection that shares the at-rest password — exactly the attack
    // the hash chain exists to catch. Bypassing Append means no legitimate chain hash is written for the new bytes,
    // so the stored hash no longer matches its content and BootOath names this sequence as the first wrong stitch.
    internal static void ForgePayload(string db, long sequence) =>
        ForgePayload(db, sequence, KeystoreSelector.Select(db, TextWriter.Null).Provider);

    // The same forgery on a book whose keys the test holds.
    internal static void ForgePayload(string db, long sequence, IKeyProvider keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var password = Convert.ToHexString(keys.GetOrCreateKey(StoreComposition.AtRestKeyName));
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = db, Password = password, Pooling = false });
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        // CAST TO BLOB: `payload` is a BLOB column. Writing TEXT into it is a different (and less realistic)
        // failure — see this type's header.
        cmd.CommandText = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"UPDATE events SET payload = CAST('{{\"forged\":true}}' AS BLOB) WHERE sequence = {sequence};");
        cmd.ExecuteNonQuery();
    }
}
