using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Metatron.Sqlite;

// Reads each Secret Service collection's Locked property live, so a search that found nothing is not taken as proof of
// absence while a locked collection may hide its items (a service may leave a locked collection's items out of a search).
public sealed partial class LibsecretKeyProvider
{
    // The D-Bus names of the Secret Service API (freedesktop Secret Service specification): the service object lists its
    // collections in the Collections property (an array of object paths, "ao"), and each collection reports Locked ("b").
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    private const string ServiceInterface = "org.freedesktop.Secret.Service";
    private const string CollectionInterface = "org.freedesktop.Secret.Collection";

    // One listed collection at one read: its object path, whether its Locked property read true, and, when that property
    // could not be read, why. A collection may hide items from a search when it is locked or its state is unreadable.
    private sealed record CollectionLock(string Path, bool Locked, string? Unreadable)
    {
        public bool MayHideItems => Locked || Unreadable is not null;

        // The state two reads compare: a collection that changes it between them makes the proof refuse.
        public string State => Unreadable is not null ? "unreadable" : Locked ? "locked" : "unlocked";
    }

    // Returns every collection the session's Secret Service lists, each with its Locked state. Each property is read with
    // its own org.freedesktop.DBus.Properties.Get round trip, so the answer is the service's state now: libsecret's
    // collection objects cache the property and load every item, so they are not used. The connection, bus name and
    // object path are those of libsecret's own default service, the one the search asks. A failed read of the collection
    // list throws; a failed read of one collection's Locked state marks it unreadable. Cost: one call for the list and one
    // per collection.
    private static List<CollectionLock> ReadCollectionLocks()
    {
        try
        {
            // secret_service_get_sync returns a new reference to libsecret's shared default service (SECRET_SERVICE_NONE:
            // it opens no session and loads no collections), or NULL with the GError set.
            var service = Native.SecretServiceGetSync(Native.SecretServiceNone, IntPtr.Zero, out var error);
            Native.ThrowIfError(error, "secret_service_get_sync");
            try
            {
                // All three are owned by the service proxy, which stays alive until the unref below.
                var connection = Native.GDBusProxyGetConnection(service);
                var busName = Marshal.PtrToStringUTF8(Native.GDBusProxyGetName(service));
                var servicePath = Marshal.PtrToStringUTF8(Native.GDBusProxyGetObjectPath(service))!;

                return [.. ReadCollectionPaths(connection, busName, servicePath).Select(path => ReadLockedState(connection, busName, path))];
            }
            finally
            {
                Native.GObjectUnref(service);
            }
        }
        catch (Exception ex) when (IsMissingNative(ex))
        {
            throw new CryptographicException(DescribeMissingNativeDependency(), ex);
        }
    }

    // The service's Collections property: the object path of every collection it exports now.
    private static List<string> ReadCollectionPaths(IntPtr connection, string? busName, string servicePath)
    {
        var value = GetProperty(connection, busName, servicePath, ServiceInterface, "Collections", out var error);
        Native.ThrowIfError(error, $"{PropertiesInterface}.Get({ServiceInterface}.Collections)");
        try
        {
            if (Native.GVariantIsOfType(value, "ao") == 0)
                throw new CryptographicException("The Secret Service listed its collections as something other than object paths. Failing closed: no collection's lock state could be read.");

            // g_variant_get_objv returns a new array that the caller frees with g_free; its strings belong to the value.
            var array = Native.GVariantGetObjv(value, out var length);
            try
            {
                var paths = new List<string>((int)length);
                for (var i = 0; i < (int)length; i++)
                    paths.Add(Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(array, i * IntPtr.Size))!);
                return paths;
            }
            finally
            {
                Native.GFree(array);
            }
        }
        finally
        {
            Native.GVariantUnref(value);
        }
    }

    // One collection's Locked property.
    private static CollectionLock ReadLockedState(IntPtr connection, string? busName, string path)
    {
        var value = GetProperty(connection, busName, path, CollectionInterface, "Locked", out var error);
        if (value == IntPtr.Zero)
            return new CollectionLock(path, Locked: false, Native.TakeErrorMessage(error));

        try
        {
            if (Native.GVariantIsOfType(value, "b") == 0)
                return new CollectionLock(path, Locked: false, "the service answered with a value that is not a boolean");

            return new CollectionLock(path, Native.GVariantGetBoolean(value) != 0, Unreadable: null);
        }
        finally
        {
            Native.GVariantUnref(value);
        }
    }

    // Each collection whose state differs between two reads, one listed in only one of them included, as
    // "'<path>' <state before> then <state after>"; empty when the two reads agree.
    private static List<string> DescribeLockChanges(List<CollectionLock> before, List<CollectionLock> after)
    {
        var first = before.DistinctBy(collection => collection.Path).ToDictionary(collection => collection.Path, collection => collection.State, StringComparer.Ordinal);
        var second = after.DistinctBy(collection => collection.Path).ToDictionary(collection => collection.Path, collection => collection.State, StringComparer.Ordinal);
        return [.. first.Keys.Union(second.Keys, StringComparer.Ordinal)
            .Select(path => (Path: path, Before: first.GetValueOrDefault(path, "not listed"), After: second.GetValueOrDefault(path, "not listed")))
            .Where(change => change.Before != change.After)
            .Select(change => $"'{change.Path}' {change.Before} then {change.After}")];
    }

    // Calls org.freedesktop.DBus.Properties.Get(interfaceName, property) on objectPath and returns the property's value, a
    // new reference the caller unrefs; or returns NULL with error set (the caller reads and frees it). The reply type
    // "(v)" makes GDBus check the reply's shape and turn a mismatch into an error. The arguments tuple is floating and the
    // call consumes it, so it is not freed here.
    private static IntPtr GetProperty(IntPtr connection, string? busName, string objectPath, string interfaceName, string property, out IntPtr error)
    {
        var arguments = Native.GVariantNewTuple([Native.GVariantNewString(interfaceName), Native.GVariantNewString(property)], 2);
        var reply = Native.GDBusConnectionCallSync(connection, busName, objectPath, PropertiesInterface, "Get", arguments, "(v)",
            Native.GDBusCallFlagsNone, Native.DBusDefaultTimeout, IntPtr.Zero, out error);
        if (reply == IntPtr.Zero)
            return IntPtr.Zero;

        try
        {
            // The reply is the tuple (v): its one child is the variant box, and the box holds the property's value. Each
            // call returns a new reference.
            var box = Native.GVariantGetChildValue(reply, 0);
            try
            {
                return Native.GVariantGetVariant(box);
            }
            finally
            {
                Native.GVariantUnref(box);
            }
        }
        finally
        {
            Native.GVariantUnref(reply);
        }
    }

    // The GIO, GLib and GObject calls the Locked read needs. Each takes a fixed argument list (no varargs, which do not
    // cross P/Invoke), so g_variant_new and g_variant_get are never used. Signatures per the GLib and libsecret reference
    // documentation.
    private static partial class Native
    {
        // SECRET_SERVICE_NONE (SecretServiceFlags): get the service without opening a session or loading collections.
        internal const int SecretServiceNone = 0;

        // G_DBUS_CALL_FLAGS_NONE (GDBusCallFlags): no flags set.
        internal const int GDBusCallFlagsNone = 0;

        // timeout_msec -1: GDBus's default timeout.
        internal const int DBusDefaultTimeout = -1;

        // SecretService* secret_service_get_sync(SecretServiceFlags, GCancellable*, GError**): a new reference the caller
        // releases with g_object_unref, or NULL with the error set.
        [LibraryImport(LibSecret, EntryPoint = "secret_service_get_sync")]
        internal static partial IntPtr SecretServiceGetSync(int flags, IntPtr cancellable, out IntPtr error);

        // GDBusConnection* g_dbus_proxy_get_connection(GDBusProxy*): owned by the proxy; not freed.
        [LibraryImport(LibGio, EntryPoint = "g_dbus_proxy_get_connection")]
        internal static partial IntPtr GDBusProxyGetConnection(IntPtr proxy);

        // const gchar* g_dbus_proxy_get_name(GDBusProxy*): the bus name the proxy talks to, owned by the proxy; not freed.
        [LibraryImport(LibGio, EntryPoint = "g_dbus_proxy_get_name")]
        internal static partial IntPtr GDBusProxyGetName(IntPtr proxy);

        // const gchar* g_dbus_proxy_get_object_path(GDBusProxy*): owned by the proxy; not freed.
        [LibraryImport(LibGio, EntryPoint = "g_dbus_proxy_get_object_path")]
        internal static partial IntPtr GDBusProxyGetObjectPath(IntPtr proxy);

        // GVariant* g_dbus_connection_call_sync(GDBusConnection*, const gchar* bus_name, const gchar* object_path,
        // const gchar* interface_name, const gchar* method_name, GVariant* parameters, const GVariantType* reply_type,
        // GDBusCallFlags, gint timeout_msec, GCancellable*, GError**): the reply, a new reference the caller unrefs, or
        // NULL with the error set. A GVariantType* is its type string, so the reply type is passed as one.
        [LibraryImport(LibGio, EntryPoint = "g_dbus_connection_call_sync", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial IntPtr GDBusConnectionCallSync(IntPtr connection, string? busName, string objectPath,
            string interfaceName, string methodName, IntPtr parameters, string replyType, int flags, int timeoutMsec,
            IntPtr cancellable, out IntPtr error);

        // GVariant* g_variant_new_string(const gchar*): a floating reference, consumed by the tuple it is put in.
        [LibraryImport(LibGlib, EntryPoint = "g_variant_new_string", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial IntPtr GVariantNewString(string value);

        // GVariant* g_variant_new_tuple(GVariant* const* children, gsize n_children): a floating reference that takes
        // over the floating children; consumed by the call it is passed to.
        [LibraryImport(LibGlib, EntryPoint = "g_variant_new_tuple")]
        internal static partial IntPtr GVariantNewTuple(IntPtr[] children, nuint count);

        // GVariant* g_variant_get_child_value(GVariant*, gsize index): a new reference the caller unrefs.
        [LibraryImport(LibGlib, EntryPoint = "g_variant_get_child_value")]
        internal static partial IntPtr GVariantGetChildValue(IntPtr value, nuint index);

        // GVariant* g_variant_get_variant(GVariant*): the value inside a "v", a new reference the caller unrefs.
        [LibraryImport(LibGlib, EntryPoint = "g_variant_get_variant")]
        internal static partial IntPtr GVariantGetVariant(IntPtr value);

        // gboolean g_variant_is_of_type(GVariant*, const GVariantType*): nonzero when the value has the type string's type.
        [LibraryImport(LibGlib, EntryPoint = "g_variant_is_of_type", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int GVariantIsOfType(IntPtr value, string type);

        // gboolean g_variant_get_boolean(GVariant*): the value of a "b".
        [LibraryImport(LibGlib, EntryPoint = "g_variant_get_boolean")]
        internal static partial int GVariantGetBoolean(IntPtr value);

        // const gchar** g_variant_get_objv(GVariant*, gsize* length): a new array of the "ao" value's paths, which the
        // caller frees with g_free; the strings are the value's own, valid until it is unreffed.
        [LibraryImport(LibGlib, EntryPoint = "g_variant_get_objv")]
        internal static partial IntPtr GVariantGetObjv(IntPtr value, out nuint length);

        [LibraryImport(LibGlib, EntryPoint = "g_variant_unref")]
        internal static partial void GVariantUnref(IntPtr value);

        [LibraryImport(LibGlib, EntryPoint = "g_free")]
        internal static partial void GFree(IntPtr memory);

        [LibraryImport(LibGobject, EntryPoint = "g_object_unref")]
        internal static partial void GObjectUnref(IntPtr instance);
    }
}
