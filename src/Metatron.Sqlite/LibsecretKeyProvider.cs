using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Metatron.Sqlite;

/// <summary>
/// Linux <see cref="IKeyProvider"/> backed by the freedesktop Secret Service via libsecret
/// (Metatron ADR-0014). Each key is a fresh CSPRNG value stored — base64-encoded, since Secret Service
/// passwords are NUL-terminated UTF-8 — as a secret in the user's default collection, attributed by the
/// key name under a Metatron schema. Same contract as <c>DpapiKeyProvider</c>: mint on first request per
/// name, return the same key thereafter, fail closed (no running Secret Service — e.g. a headless box
/// without a keyring daemon — throws; it never silently degrades to an unprotected store).
/// </summary>
/// <remarks>
/// Implemented against libsecret's non-variadic API (signatures per the GNOME libsecret documentation):
/// <c>secret_schema_newv</c>, <c>secret_password_storev_sync</c>, <c>secret_password_lookupv_sync</c>,
/// <c>secret_service_search_sync</c>, <c>secret_service_get_sync</c>; and, to read each collection's <c>Locked</c>
/// property live, GIO's <c>g_dbus_connection_call_sync</c> with <c>org.freedesktop.DBus.Properties.Get</c> and GLib's
/// fixed-argument <c>GVariant</c> calls. A machine without the native libraries fails closed with a
/// <see cref="CryptographicException"/> naming what to install.
/// The Secret Service <c>store</c> is replace-only (no atomic create-if-absent), so the first mint of a key is
/// serialized across processes by <see cref="CrossProcessMintLock"/> (ADR-0079, ADR-0118).
/// Behavior against a real Secret Service is verified in the Linux test tier (<c>KeyProviderContractTests</c>)
/// running under a headless <c>gnome-keyring</c>.
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed partial class LibsecretKeyProvider : IRevocableKeyProvider, IKeyLookup, IDisposable
{
    private readonly string _schemaName;
    private readonly Lock _gate = new();
    private MintLockLocation? _lockLocation; // where the first-mint lock lives; set at the first mint unless given
    private IntPtr _schema; // lazily created SecretSchema*; owned by this provider

    // The LibraryImport names below are the common sonames; the registered resolver maps each to an ordered
    // candidate list so a distro shipping a different ABI version (.so.1) or only the unversioned dev symlink
    // still loads. These constants are the canonical keys the resolver switches on; the nested Native class's
    // LibraryImport attributes reference these same constants (an attribute argument needs a compile-time
    // constant, and a private const of an enclosing class satisfies that from a nested class).
    private const string LibSecret = "libsecret-1.so.0";
    private const string LibGlib = "libglib-2.0.so.0";
    private const string LibGio = "libgio-2.0.so.0";
    private const string LibGobject = "libgobject-2.0.so.0";

    // Ordered soname candidates: the historical .so.0, the next ABI bump .so.1, then the unversioned name (the
    // *-dev symlink). NativeLibrary tries each until one resolves — robust to which the distro actually ships.
    private static readonly string[] LibSecretCandidates = [LibSecret, "libsecret-1.so.1", "libsecret-1.so"];
    private static readonly string[] LibGlibCandidates = [LibGlib, "libglib-2.0.so.1", "libglib-2.0.so"];
    private static readonly string[] LibGobjectCandidates = [LibGobject, "libgobject-2.0.so.1", "libgobject-2.0.so"];
    private static readonly string[] LibGioCandidates = [LibGio, "libgio-2.0.so.1", "libgio-2.0.so"];

    // Registers the soname-fallback resolver once, before any P/Invoke can run. Done from the static ctor (runs
    // at first use of the type) and deliberately kept out of the nested Native class, so registering the
    // resolver does not force Native's static init — which eagerly loads glib and would throw on a box with no
    // glib (e.g. Windows). Gated on Linux: off-Linux the instance ctor throws first and the library is never
    // loaded, so registration there is simply a harmless no-op we skip. No other type in Metatron.Sqlite
    // registers an assembly resolver (SQLitePCLRaw registers on its own assembly).
    static LibsecretKeyProvider()
    {
        if (OperatingSystem.IsLinux())
            NativeLibrary.SetDllImportResolver(typeof(LibsecretKeyProvider).Assembly, Resolve);
    }

    // Map the canonical name a LibraryImport asked for to its candidate list and load the first that resolves.
    // Anything else falls through to the default resolution (return 0 → the runtime's normal probing).
    private static IntPtr Resolve(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (string.Equals(libraryName, LibSecret, StringComparison.Ordinal))
            return LoadFirstAvailable(LibSecretCandidates);
        if (string.Equals(libraryName, LibGlib, StringComparison.Ordinal))
            return LoadFirstAvailable(LibGlibCandidates);
        if (string.Equals(libraryName, LibGio, StringComparison.Ordinal))
            return LoadFirstAvailable(LibGioCandidates);
        if (string.Equals(libraryName, LibGobject, StringComparison.Ordinal))
            return LoadFirstAvailable(LibGobjectCandidates);
        return IntPtr.Zero; // not ours — let the default resolver handle it
    }

    // Try each soname in order; return the first that loads, or 0 so the caller/runtime surfaces the miss.
    private static IntPtr LoadFirstAvailable(string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out var handle))
                return handle;
        }

        return IntPtr.Zero;
    }

    /// <summary>The default Secret Service schema id used when a consumer does not namespace its keys.</summary>
    public const string DefaultSchemaName = "org.metatron.keys";

    /// <summary>
    /// Creates a provider whose secrets live under <paramref name="schemaName"/> (a dotted schema id)
    /// in the user's default Secret Service collection.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">Not running on Linux.</exception>
    public LibsecretKeyProvider(string schemaName = DefaultSchemaName)
    {
        ArgumentException.ThrowIfNullOrEmpty(schemaName);
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("LibsecretKeyProvider requires Linux (it stores keys in the Secret Service).");
        _schemaName = schemaName;
    }

    /// <summary>
    /// Creates a provider like <see cref="LibsecretKeyProvider(string)"/> whose first mints lock in
    /// <paramref name="lockLocation"/> instead of the current user's location.
    /// </summary>
    internal LibsecretKeyProvider(string schemaName, MintLockLocation lockLocation)
        : this(schemaName) => _lockLocation = lockLocation;

    /// <inheritdoc/>
    public byte[] GetOrCreateKey(string name, int sizeInBytes = KeyMaterial.DefaultKeyBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);

        lock (_gate)
        {
            var schema = GetSchema();

            // Fast path — the key already exists: a plain read needs no cross-process lock. Validate the
            // read-back length: a secret that decodes to the wrong number of bytes (corruption, or a
            // replaced/tampered entry) must fail closed, not silently weaken the key.
            if (TryLookup(schema, name, out var existing))
                return KeyMaterial.RequireLength(existing, sizeInBytes, "Secret Service (libsecret) item");

            // First mint: serialized across processes by CrossProcessMintLock (ADR-0079, ADR-0118), because the Secret
            // Service store is replace-only with no atomic create-if-absent. The in-process `lock` above handles
            // same-process thread-safety. The lock location is resolved here, at the first mint, so a read never looks
            // up the user database.
            using var mintLock = CrossProcessMintLock.Acquire(_lockLocation ??= MintLockLocation.ForCurrentUser(), _schemaName, name);

            // Re-read under the lock: another process may have won the mint while we waited for the lock. Only
            // mint if the key is still absent, so the winner's key is the one everyone converges on.
            if (TryLookup(schema, name, out var minted))
                return KeyMaterial.RequireLength(minted, sizeInBytes, "Secret Service (libsecret) item");

            // A null lookup also comes from a locked keyring whose unlock prompt was dismissed, and a locked collection may
            // hide its item from the search too. Storing now would put a second key beside the one that item holds and
            // orphan everything encrypted under it.
            ProveNoItemHoldsThisName(schema, name, AbsenceClaim.KeyAbsent);

            var key = RandomNumberGenerator.GetBytes(sizeInBytes);
            Store(schema, name, key);
            return TryLookup(schema, name, out var stored)
                ? KeyMaterial.RequireLength(stored, sizeInBytes, "Secret Service (libsecret) item")
                : throw new CryptographicException("Secret Service accepted the key but could not read it back; failing closed.");
        }
    }

    /// <inheritdoc/>
    public bool CanLookUp => true;

    /// <inheritdoc/>
    /// <remarks>Reads the secret with <c>secret_password_lookupv_sync</c> and creates nothing: no secret and, unlike a
    /// first mint, no cross-process lock file (ADR-0100). A set <c>GError</c> (no session bus, no Secret Service) throws
    /// through the same guard as <see cref="GetOrCreateKey"/>. A null password alone does not prove absence, because a
    /// dismissed unlock prompt gives one too: absence is reported only when a search that unlocks nothing also finds no
    /// item, and the collections read just before and just after that search agree and include none that reads as locked
    /// or cannot be read. An item with no password throws.</remarks>
    public bool TryGetKey(string name, int sizeInBytes, [NotNullWhen(true)] out byte[]? key)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);

        lock (_gate)
        {
            var schema = GetSchema();
            if (TryLookup(schema, name, out var existing))
            {
                key = KeyMaterial.RequireLength(existing, sizeInBytes, "Secret Service (libsecret) item");
                return true;
            }

            // A null password with no error is what libsecret also returns when the item exists but its collection is
            // locked and the unlock prompt was dismissed: secret_password_lookup asks to unlock, a dismissed prompt is not
            // a GError, and nothing comes back. Reporting that as absent could send a caller off to provision a replacement
            // for a key it holds. So ask a second question that needs no unlock.
            ProveNoItemHoldsThisName(schema, name, AbsenceClaim.KeyAbsent);

            key = null;
            return false;
        }
    }

    /// <inheritdoc/>
    public bool CanRevoke => true;

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <exception cref="CryptographicException">The Secret Service clear, search or collection read failed, an item still
    /// holds the name after the clear, a collection that may hide an item is locked, or the collections changed between
    /// the reads around the search (failing closed).</exception>
    /// <remarks>Returns only when, after the clear, a search that unlocks nothing finds no item under the name, and the
    /// collections read just before and just after that search agree and include none that reads as locked or cannot be
    /// read. In KeePassXC with its recycle bin on (the default), the clear moves the item to the bin, where no Secret
    /// Service client can see it, so this returns while the key stays restorable from KeePassXC: permanently delete that
    /// one recycled entry (or turn the recycle bin off for the database that holds Metatron keys).</remarks>
    public void RevokeKey(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        lock (_gate)
        {
            var schema = GetSchema();
            Clear(schema, name);

            // The clear's own result cannot prove absence: it is false both for "nothing matched" and for an item in a
            // locked collection, which the clear leaves in place. So absence is decided after every clear.
            ProveNoItemHoldsThisName(schema, name, AbsenceClaim.KeyGone);
        }
    }

    private static void Clear(IntPtr schema, string name)
    {
        var (attributes, allocations) = Native.NewAttributeTable(name);
        try
        {
            // secret_password_clearv_sync returns true if it removed a matching secret, false if none matched or on
            // error; the GError out-param tells an error apart, and a non-null error fails closed via ThrowIfError.
            _ = Native.SecretPasswordClearvSync(schema, attributes, IntPtr.Zero, out var error);
            Native.ThrowIfError(error, "secret_password_clearv_sync");
        }
        finally
        {
            Native.FreeAttributeTable(attributes, allocations);
        }
    }

    /// <summary>Releases the native schema handle.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_schema != IntPtr.Zero)
            {
                Native.SecretSchemaUnref(_schema);
                _schema = IntPtr.Zero;
            }
        }
    }

    // Builds the SecretSchema once: one string attribute ("name") identifies each key. Caller holds _gate. This is the first
    // touch of the native libraries on every path, so a machine without them surfaces here, as one exception type for
    // creating, looking up and revoking alike. (A second call retries, because the schema was never stored.)
    private IntPtr GetSchema()
    {
        if (_schema != IntPtr.Zero)
            return _schema;

        try
        {
            _schema = CreateSchema();
            return _schema;
        }
        catch (Exception ex) when (IsMissingNative(ex))
        {
            // The contract for an unreachable keystore is CryptographicException.
            throw new CryptographicException(DescribeMissingNativeDependency(), ex);
        }
    }

    private IntPtr CreateSchema()
    {
        var attributeTypes = Native.NewStringKeyTable();
        var nameAttribute = Marshal.StringToCoTaskMemUTF8("name");
        try
        {
            // secret_schema_newv copies what it needs from the table.
            Native.GHashTableInsert(attributeTypes, nameAttribute, (IntPtr)Native.SecretSchemaAttributeString);
            var schema = Native.SecretSchemaNewv(_schemaName, flags: Native.SecretSchemaNone, attributeTypes);
            if (schema == IntPtr.Zero)
                throw new CryptographicException("libsecret could not create the Metatron key schema; failing closed.");
            return schema;
        }
        finally
        {
            Native.GHashTableUnref(attributeTypes);
            Marshal.FreeCoTaskMem(nameAttribute);
        }
    }

    // A native library or entry point that is not there. A TypeInitializationException is the same failure, raised from
    // the Native class's static loads of glib and gobject.
    private static bool IsMissingNative(Exception ex) =>
        ex is DllNotFoundException or EntryPointNotFoundException
            or TypeInitializationException { InnerException: DllNotFoundException or EntryPointNotFoundException };

    // Names the library that is actually missing, by trying each set of names again. The loader's own text goes in the
    // inner exception: it is long, varies by distribution, and does not say what to install.
    private static string DescribeMissingNativeDependency()
    {
        foreach (var (library, candidates) in new[] { ("libsecret", LibSecretCandidates), ("GLib", LibGlibCandidates), ("GObject", LibGobjectCandidates), ("GIO", LibGioCandidates) })
        {
            if (LoadFirstAvailable(candidates) == IntPtr.Zero)
            {
                return $"The Secret Service keystore cannot be used on this machine: the native library {library} could not be " +
                    $"loaded (tried {string.Join(", ", candidates)}). Install it (the libsecret-1-0 package on Debian and Ubuntu " +
                    "also brings GLib), or configure a key provider this machine supports. Failing closed: no key material " +
                    "without the OS keystore.";
            }
        }

        return "The Secret Service keystore cannot be used on this machine: the installed libsecret or GLib does not export a " +
            "function this provider calls. Upgrade them, or configure a key provider this machine supports. Failing closed: no key " +
            "material without the OS keystore.";
    }

    /// <summary>The words a revoke refusal carries when the search found nothing but a collection may hide the key.</summary>
    internal const string CannotProveGone = "cannot prove the key is gone";

    /// <summary>The words a mint or lookup refusal carries when the search found nothing but a collection may hide the key.</summary>
    internal const string CannotProveAbsent = "cannot prove the key is absent";

    /// <summary>The words a refusal carries when the two collection reads around the search disagree.</summary>
    internal const string CollectionsChangedDuringCall = "the Secret Service's collections changed during the call";

    // What the caller is about to report when no item holds the name: that the key is gone (a revoke), or absent (a lookup
    // that answers false, or a mint that stores a new key).
    private enum AbsenceClaim
    {
        KeyGone,
        KeyAbsent,
    }

    // Returns only when no item holds this name: a search finds none, the collections read just before and just after it
    // agree (the same collections, each in the same lock state), and none of them reads as locked or cannot be read. A
    // locked collection may hide its items from the search, so an empty search beside one proves nothing; and a
    // collection that appears, goes, locks or unlocks between the two reads may have hidden an item from the search, so
    // the proof refuses then too. A collection hides an item from this proof only when it locks after the first read and
    // unlocks again before the second. An item the search does find throws first, with the words for that case, whatever
    // the collections' states.
    private static void ProveNoItemHoldsThisName(IntPtr schema, string name, AbsenceClaim claim)
    {
        var before = ReadCollectionLocks();
        if (ItemExists(schema, name))
        {
            throw new CryptographicException(claim == AbsenceClaim.KeyGone
                ? "The Secret Service still holds an item under this name after the clear: its keyring is locked, or "
                    + "another process stored a key under the name since. Unlock the keyring and retry the revoke. "
                    + "Failing closed: the key may still be recoverable."
                : $"The Secret Service holds an item for key '{name}' but returned no password: its keyring is locked, or the "
                    + "unlock prompt was dismissed. Unlock the keyring and retry. Failing closed: the key exists, so it is neither "
                    + "reported as absent nor replaced.");
        }

        var after = ReadCollectionLocks();
        var changes = DescribeLockChanges(before, after);
        if (changes.Count > 0)
        {
            var changed = string.Join(", ", changes);
            throw new CryptographicException(claim == AbsenceClaim.KeyGone
                ? $"The Secret Service shows no item under '{name}' after the clear, but Metatron {CannotProveGone}: "
                    + $"{CollectionsChangedDuringCall} ({changed}), so the search may have missed an item a collection hid. "
                    + "Retry the revoke. Failing closed: the key may still be recoverable."
                : $"The Secret Service shows no item under '{name}', but Metatron {CannotProveAbsent}: {CollectionsChangedDuringCall} "
                    + $"({changed}), so the search may have missed an item a collection hid. Retry. Failing closed: the key may "
                    + "exist in a collection the search did not see.");
        }

        var hidden = after.Where(collection => collection.MayHideItems).ToList();
        if (hidden.Count == 0)
            return;

        var collections = string.Join(", ", hidden.Select(collection => collection.Unreadable is null
            ? $"'{collection.Path}'"
            : $"'{collection.Path}' (its Locked state could not be read: {collection.Unreadable})"));
        throw new CryptographicException(claim == AbsenceClaim.KeyGone
            ? $"The Secret Service shows no item under '{name}' after the clear, but Metatron {CannotProveGone}: a locked "
                + $"collection may hide its items from search, and these collections are locked or could not be read: {collections}. "
                + "Unlock them, or fix what stopped a read, and retry the revoke. Failing closed: the key may still be recoverable."
            : $"The Secret Service shows no item under '{name}', but Metatron {CannotProveAbsent}: a locked collection may hide "
                + $"its items from search, and these collections are locked or could not be read: {collections}. Unlock them, or "
                + "fix what stopped a read, and retry. Failing closed: the key may exist in a locked collection.");
    }

    // Whether the search finds any item with this schema and name. secret_service_search_sync with no flags neither
    // unlocks anything nor loads a secret; it returns locked and unlocked items alike from the collections the service
    // searches, but a service may leave a locked collection's items out, so an empty result alone never proves absence
    // (ProveNoItemHoldsThisName). The NULL service is the library's own default proxy. One match is enough.
    private static bool ItemExists(IntPtr schema, string name)
    {
        var (attributes, allocations) = Native.NewAttributeTable(name);
        try
        {
            var items = Native.SecretServiceSearchSync(IntPtr.Zero, schema, attributes, Native.SecretSearchNone, IntPtr.Zero, out var error);
            Native.ThrowIfError(error, "secret_service_search_sync");
            if (items == IntPtr.Zero)
                return false; // an empty GList is a NULL pointer: nothing matched

            Native.FreeItemList(items);
            return true;
        }
        finally
        {
            Native.FreeAttributeTable(attributes, allocations);
        }
    }

    private static bool TryLookup(IntPtr schema, string name, out byte[] key)
    {
        var (attributes, allocations) = Native.NewAttributeTable(name);
        try
        {
            var password = Native.SecretPasswordLookupvSync(schema, attributes, IntPtr.Zero, out var error);
            Native.ThrowIfError(error, "secret_password_lookupv_sync");

            if (password == IntPtr.Zero)
            {
                key = [];
                return false; // genuinely not found (no error) — first request for this name
            }

            try
            {
                var base64 = Marshal.PtrToStringUTF8(password)
                    ?? throw new CryptographicException("Secret Service returned an unreadable secret; failing closed.");
                try
                {
                    key = Convert.FromBase64String(base64);
                }
                catch (FormatException ex)
                {
                    // Every key this provider writes is base64 (Store, below); a value that fails to decode was
                    // never written by Metatron — a corrupt entry, or a foreign secret stored under the same
                    // schema and name by something else. Fail closed like every other read-back guard on this path.
                    throw new CryptographicException(
                        $"the stored secret for key '{name}' is not valid base64: corrupt or not written by Metatron; failing closed.", ex);
                }

                return true;
            }
            finally
            {
                Native.SecretPasswordFree(password);
            }
        }
        finally
        {
            Native.FreeAttributeTable(attributes, allocations);
        }
    }

    private static void Store(IntPtr schema, string name, byte[] key)
    {
        var (attributes, allocations) = Native.NewAttributeTable(name);
        try
        {
            // collection NULL = the user's default collection; the label is what keyring UIs display.
            var ok = Native.SecretPasswordStorevSync(
                schema, attributes, IntPtr.Zero, $"Metatron key '{name}'", Convert.ToBase64String(key), IntPtr.Zero, out var error);
            Native.ThrowIfError(error, "secret_password_storev_sync");
            if (ok == 0)
                throw new CryptographicException("secret_password_storev_sync reported failure without an error; failing closed.");
        }
        finally
        {
            Native.FreeAttributeTable(attributes, allocations);
        }
    }

    /// <summary>
    /// The raw libsecret/glib surface (signatures per the GNOME libsecret documentation; entry points are
    /// the non-variadic *v functions precisely because varargs don't cross P/Invoke). Touched only after
    /// the ctor's Linux guard, so library loading never runs elsewhere.
    /// </summary>
    private static partial class Native
    {
        // libsecret ABI constants this provider's single schema needs: SECRET_SCHEMA_NONE (no special schema
        // flags) and SECRET_SCHEMA_ATTRIBUTE_STRING (the first member of SecretSchemaAttributeType — the only
        // attribute kind this schema uses).
        internal const uint SecretSchemaNone = 0;
        internal const int SecretSchemaAttributeString = 0;

        // SECRET_SEARCH_NONE (SecretSearchFlags): return the first match, unlock nothing, load no secret.
        internal const uint SecretSearchNone = 0;

        // GError layout: { GQuark domain (u32), gint code (i32), gchar* message } — the message pointer starts
        // right after the two 4-byte fields.
        private const int GErrorMessageOffset = 8;

        // glib is loaded directly (not via a LibraryImport) for g_str_hash/g_str_equal, so it uses the outer
        // class's soname fallback explicitly rather than the import resolver. Lazily initialized on first touch
        // of Native — which only happens after the instance ctor's Linux guard, so this never loads off-Linux.
        private static readonly IntPtr Glib = LoadFirstAvailable(LibGlibCandidates) is var h && h != IntPtr.Zero
            ? h
            : throw new DllNotFoundException(
                $"Could not load glib; tried {string.Join(", ", LibGlibCandidates)}. Install libglib-2.0 (it ships with libsecret).");

        // g_str_hash / g_str_equal are exported functions passed as the hash table's callbacks.
        private static readonly IntPtr StrHash = NativeLibrary.GetExport(Glib, "g_str_hash");
        private static readonly IntPtr StrEqual = NativeLibrary.GetExport(Glib, "g_str_equal");

        // g_object_unref, passed as the destroy callback that frees each SecretItem in a search's GList. Loaded like glib,
        // from its own library: GObject is not one of the LibraryImport names above.
        private static readonly IntPtr ObjectUnref = NativeLibrary.GetExport(
            LoadFirstAvailable(LibGobjectCandidates) is var g && g != IntPtr.Zero
                ? g
                : throw new DllNotFoundException($"Could not load gobject; tried {string.Join(", ", LibGobjectCandidates)}."),
            "g_object_unref");

        [LibraryImport(LibSecret, EntryPoint = "secret_schema_newv", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial IntPtr SecretSchemaNewv(string name, uint flags, IntPtr attributeNamesAndTypes);

        [LibraryImport(LibSecret, EntryPoint = "secret_schema_unref")]
        internal static partial void SecretSchemaUnref(IntPtr schema);

        [LibraryImport(LibSecret, EntryPoint = "secret_password_storev_sync", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int SecretPasswordStorevSync(IntPtr schema, IntPtr attributes, IntPtr collection,
            string label, string password, IntPtr cancellable, out IntPtr error);

        [LibraryImport(LibSecret, EntryPoint = "secret_password_lookupv_sync")]
        internal static partial IntPtr SecretPasswordLookupvSync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

        // GList* secret_service_search_sync(SecretService*, const SecretSchema*, GHashTable*, SecretSearchFlags,
        // GCancellable*, GError**). Returns a transfer-full list of SecretItem, or NULL for no match.
        [LibraryImport(LibSecret, EntryPoint = "secret_service_search_sync")]
        internal static partial IntPtr SecretServiceSearchSync(IntPtr service, IntPtr schema, IntPtr attributes, uint flags, IntPtr cancellable, out IntPtr error);

        [LibraryImport(LibSecret, EntryPoint = "secret_password_free")]
        internal static partial void SecretPasswordFree(IntPtr password);

        [LibraryImport(LibSecret, EntryPoint = "secret_password_clearv_sync")]
        internal static partial int SecretPasswordClearvSync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

        [LibraryImport(LibGlib, EntryPoint = "g_hash_table_new")]
        private static partial IntPtr GHashTableNew(IntPtr hashFunc, IntPtr keyEqualFunc);

        [LibraryImport(LibGlib, EntryPoint = "g_hash_table_insert")]
        internal static partial void GHashTableInsert(IntPtr hashTable, IntPtr key, IntPtr value);

        [LibraryImport(LibGlib, EntryPoint = "g_hash_table_unref")]
        internal static partial void GHashTableUnref(IntPtr hashTable);

        // void g_list_free_full(GList*, GDestroyNotify): frees the list and calls the notify on each element.
        [LibraryImport(LibGlib, EntryPoint = "g_list_free_full")]
        private static partial void GListFreeFull(IntPtr list, IntPtr destroyNotify);

        [LibraryImport(LibGlib, EntryPoint = "g_error_free")]
        private static partial void GErrorFree(IntPtr error);

        internal static IntPtr NewStringKeyTable() => GHashTableNew(StrHash, StrEqual);

        internal static void FreeItemList(IntPtr items) => GListFreeFull(items, ObjectUnref);

        // One attribute identifies a key: { "name": <key name> }. The table holds borrowed pointers (no
        // destroy notifiers), so the unmanaged strings stay alive until FreeAttributeTable.
        internal static (IntPtr Table, IntPtr[] Allocations) NewAttributeTable(string name)
        {
            var table = NewStringKeyTable();
            var keyPtr = Marshal.StringToCoTaskMemUTF8("name");
            var valuePtr = Marshal.StringToCoTaskMemUTF8(name);
            GHashTableInsert(table, keyPtr, valuePtr);
            return (table, [keyPtr, valuePtr]);
        }

        internal static void FreeAttributeTable(IntPtr table, IntPtr[] allocations)
        {
            GHashTableUnref(table);
            foreach (var allocation in allocations)
                Marshal.FreeCoTaskMem(allocation);
        }

        internal static void ThrowIfError(IntPtr error, string operation)
        {
            if (error == IntPtr.Zero)
                return;

            throw new CryptographicException($"Secret Service {operation} failed: {TakeErrorMessage(error)}. Failing closed: no key material without the OS keystore.");
        }

        // Reads a GError's message and frees the GError.
        internal static string TakeErrorMessage(IntPtr error)
        {
            if (error == IntPtr.Zero)
                return "(no error was reported)";

            var message = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, GErrorMessageOffset)) ?? "(no message)";
            GErrorFree(error);
            return message;
        }
    }
}
