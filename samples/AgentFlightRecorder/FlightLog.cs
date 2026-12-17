using System.Globalization;
using Metatron.Sqlite;

namespace Metatron.Samples.AgentFlightRecorder;

// The encrypted log in a home folder. Its keys live in the operating system's key store, or with --unprotected-key in
// plain files under the home's keys folder.
internal static class FlightLog
{
    private const string DatabaseFile = "flight-log.db";
    private const string DatabaseKeyName = "agent-flight-log";
    private const int KeyBytes = 32;
    private const int PageSize = 500;
    private const string KeysFolder = "keys";

    internal static string DefaultHome()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return string.IsNullOrEmpty(root)
            ? throw new RecorderFailure("this user has no local application data folder; pass --home <folder>.")
            : Path.Combine(root, "AgentFlightRecorder");
    }

    internal static void Record(string home, bool unprotectedKey, HookEvent hookEvent)
    {
        CreateHome(home);
        var keys = SelectKeys(home, unprotectedKey);
        using var keyStoreHandle = keys as IDisposable;
        var database = Path.Combine(home, DatabaseFile);

        // Both keys exist before the file does. A record that finds the file therefore only looks its keys up, and never
        // creates a key that would not open a log written with another. Records racing to create the first log get the
        // same keys: the providers keep the first key written and hand it to every caller.
        var isNew = !LogExists(database, home);
        byte[] key;
        if (isNew)
        {
            key = keys.GetOrCreateKey(DatabaseKeyName, KeyBytes);
            keys.GetOrCreateKey(SqliteEventStore.ChainKeyName, KeyBytes);
        }
        else
        {
            key = ExistingKey(keys, database);
        }

        IgnoreKeyFiles(home);
        using var store = Open(database, key, keys, readOnly: false, neverMintKeys: !isNew);

        // The session is both the stream and the correlation id. No causation id: a hook does not say what caused it.
        store.Append(new EventData
        {
            StreamId = hookEvent.SessionId,
            CorrelationId = hookEvent.SessionId,
            Kind = HookInput.Kind,
            Payload = hookEvent.Payload,
            SchemaVersion = 1,
        });
    }

    internal static void Show(string home, bool unprotectedKey, string? session, TextWriter output)
    {
        var database = ExistingDatabase(home);
        var keys = SelectKeys(home, unprotectedKey);
        using var keyStoreHandle = keys as IDisposable;
        using var store = OpenExisting(database, keys);

        if (session is not null)
        {
            var events = store.ReadStream(session);
            if (events.Count == 0)
                throw new RecorderFailure($"the log has no session '{session}'.");
            foreach (var stored in events)
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"#{stored.Sequence}  {stored.OccurredAt:u}  {stored.Payload}"));
            return;
        }

        // One pass over the whole log in pages, keeping each session's first and last time and its count, in the order
        // the sessions first appear.
        var sessions = new OrderedDictionary<string, (DateTimeOffset First, DateTimeOffset Last, int Count)>(StringComparer.Ordinal);
        for (var page = store.ReadFrom(0, PageSize); page.Count > 0; page = store.ReadFrom(page[^1].Sequence, PageSize))
        {
            foreach (var stored in page)
            {
                sessions[stored.StreamId] = sessions.TryGetValue(stored.StreamId, out var seen)
                    ? (seen.First, stored.OccurredAt, seen.Count + 1)
                    : (stored.OccurredAt, stored.OccurredAt, 1);
            }
        }

        if (sessions.Count == 0)
            output.WriteLine("The log holds no events.");
        foreach (var (id, (first, last, count)) in sessions)
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{id}  {first:u} to {last:u}  {count} {(count == 1 ? "event" : "events")}"));
    }

    internal static bool Verify(string home, bool unprotectedKey, TextWriter output)
    {
        var database = ExistingDatabase(home);
        var keys = SelectKeys(home, unprotectedKey);
        using var keyStoreHandle = keys as IDisposable;
        using var store = OpenExisting(database, keys);

        // The whole-log walk: every row's keyed hash from its predecessor, then the head anchor, which catches a cut tail.
        var report = store.VerifyIntegrity();
        if (report.IsValid)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"OK: {report.CheckedCount} events checked; the hash chain and its head are intact."));
            return true;
        }

        Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"AgentFlightRecorder: the log failed its check at sequence {report.FirstDivergenceSequence}: {report.Failure}"));
        return false;
    }

    // Owner-only on macOS and Linux when this program creates the folder. A folder that already exists keeps its own
    // permissions.
    private static void CreateHome(string home)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(home);
            else
                Directory.CreateDirectory(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RecorderFailure($"could not create the home folder '{home}' ({ex.GetType().Name}).");
        }
    }

    private static IKeyProvider SelectKeys(string home, bool unprotectedKey) => KeyProviderSelector.Select(new KeyProviderSelectorOptions
    {
        KeyDirectory = Path.Combine(home, KeysFolder),
        MacKeychainService = "AgentFlightRecorder",
        LinuxSecretSchema = "org.metatron.AgentFlightRecorder",
        Posture = unprotectedKey ? KeyProviderSelector.UnprotectedPosture : null,
    });

    private static string ExistingDatabase(string home)
    {
        var database = Path.Combine(home, DatabaseFile);
        return LogExists(database, home) ? database : throw new RecorderFailure($"there is no log in '{home}'.");
    }

    // False only when the operating system says the log's file or its home is not there. File.Exists also says false for
    // a home this user cannot read, and a log there must not be taken for no log.
    private static bool LogExists(string database, string home)
    {
        try
        {
            File.GetAttributes(database);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            throw new RecorderFailure($"this user may not read the home folder '{home}', so whether it holds a log is unknown.");
        }
    }

    // Keeps Git from staging the key files: a keys folder that the key provider made gets a .gitignore of "*". A
    // .gitignore that is there already stays as it is.
    private static void IgnoreKeyFiles(string home)
    {
        var ignore = Path.Combine(home, KeysFolder, ".gitignore");
        if (!Directory.Exists(Path.GetDirectoryName(ignore)))
            return;
        try
        {
            using var file = new FileStream(ignore, FileMode.CreateNew, FileAccess.Write);
            file.Write("*\n"u8);
        }
        catch (IOException) when (File.Exists(ignore))
        {
            // It is there already, made by an earlier record or by the person.
        }
    }

    // Read-only, so that `show` and `verify` never create a log or a key.
    private static SqliteEventStore OpenExisting(string database, IKeyProvider keys) =>
        Open(database, ExistingKey(keys, database), keys, readOnly: true, neverMintKeys: true);

    private static byte[] ExistingKey(IKeyProvider keys, string database) =>
        keys is IKeyLookup { CanLookUp: true } lookup && lookup.TryGetKey(DatabaseKeyName, KeyBytes, out var key)
            ? key
            : throw new StoreKeyMissingException(DatabaseKeyName, database);

    private static SqliteEventStore Open(string database, byte[] key, IKeyProvider keys, bool readOnly, bool neverMintKeys) => new(
        new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = database,
            RawKey = key,
            ReadOnly = readOnly,
            NeverMintKeys = neverMintKeys,
        }),
        new SystemClock(),
        new GuidIdGenerator(),
        chainKeyProvider: keys);
}
