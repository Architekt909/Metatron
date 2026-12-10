using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Metatron.Sqlite;

/// <summary>
/// macOS <see cref="IKeyProvider"/> backed by the user's Keychain (Metatron ADR-0014). Each key is a
/// fresh CSPRNG value stored as a generic-password item (service = the configured service name,
/// account = the key name); the raw key never touches disk in the clear — the Keychain owns at-rest
/// protection. Same contract as <c>DpapiKeyProvider</c>: mint on first request per name, return the same
/// key thereafter, fail closed (a locked or unavailable Keychain throws — it never silently degrades).
/// </summary>
/// <remarks>
/// Implemented directly against Security.framework's <c>SecItemCopyMatching</c>/<c>SecItemAdd</c>
/// (signatures per Apple's documentation). If two processes race the first request, the loser's
/// <c>SecItemAdd</c> returns <c>errSecDuplicateItem</c> and re-reads the winner's key, so both converge
/// on one key. The macOS code paths cannot execute on the Windows developer box, so their runtime behavior is
/// verified on a real Mac — see docs/specs/metatron-key-providers.md for the verification record (ADR-0014).
/// </remarks>
[SupportedOSPlatform("macos")]
public sealed partial class MacKeychainKeyProvider : IRevocableKeyProvider, IKeyLookup
{
    private readonly string _service;

    /// <summary>The default Keychain service name used when a consumer does not namespace its keys.</summary>
    public const string DefaultService = "Metatron";

    /// <summary>
    /// Creates a provider whose items live under <paramref name="service"/> in the user's Keychain.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">Not running on macOS.</exception>
    public MacKeychainKeyProvider(string service = DefaultService)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("MacKeychainKeyProvider requires macOS (it stores keys in the Keychain).");
        _service = service;
    }

    /// <inheritdoc/>
    public byte[] GetOrCreateKey(string name, int sizeInBytes = KeyMaterial.DefaultKeyBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);

        // Validate the read-back length: a Keychain item that unexpectedly holds the wrong
        // number of bytes (corruption, or a replaced/tampered entry) must fail closed, not silently weaken the
        // key. The minted key below is the right size by construction, so only read-back paths are checked.
        if (TryCopyExisting(name, out var existing))
            return KeyMaterial.RequireLength(existing, sizeInBytes, "macOS Keychain item");

        var key = RandomNumberGenerator.GetBytes(sizeInBytes);
        var status = AddKey(name, key);
        if (status == Native.ErrSecDuplicateItem)
        {
            // Another process won the first-creation race between our lookup and our add: converge on the
            // winner's key instead of failing — first writer wins, both callers end up with one key.
            return TryCopyExisting(name, out var winner)
                ? KeyMaterial.RequireLength(winner, sizeInBytes, "macOS Keychain item")
                : throw new CryptographicException("Keychain item appeared then vanished during creation; refusing to guess.");
        }

        return status == Native.ErrSecSuccess
            ? key
            : throw new CryptographicException($"Keychain SecItemAdd failed with OSStatus {status}; failing closed rather than continuing without OS-protected key material.");
    }

    /// <inheritdoc/>
    public bool CanLookUp => true;

    /// <inheritdoc/>
    /// <remarks>Copies the item with <c>SecItemCopyMatching</c> and creates nothing (ADR-0100). Only
    /// <c>errSecItemNotFound</c> is absence; every other OSStatus (a locked or unavailable Keychain) throws, and so
    /// does an item of the wrong length.</remarks>
    public bool TryGetKey(string name, int sizeInBytes, [NotNullWhen(true)] out byte[]? key)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);

        if (!TryCopyExisting(name, out var existing))
        {
            key = null;
            return false;
        }

        key = KeyMaterial.RequireLength(existing, sizeInBytes, "macOS Keychain item");
        return true;
    }

    /// <inheritdoc/>
    public bool CanRevoke => true;

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <exception cref="CryptographicException">The Keychain item could not be deleted (failing closed).</exception>
    public void RevokeKey(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        var status = DeleteKey(name);
        // Idempotent: deleting an item that is already gone satisfies the post-condition, so errSecItemNotFound
        // is success. Any other non-success status fails closed — never report a revoke that did not happen.
        if (status is not (Native.ErrSecSuccess or Native.ErrSecItemNotFound))
            throw new CryptographicException(
                $"Keychain SecItemDelete failed with OSStatus {status} revoking key '{name}'; the key may still exist. Failing closed.");
    }

    // Deletes the generic-password item (service, name). No return-data/match-limit keys are needed for a
    // delete query — the class + service + account identify exactly the item to remove.
    private int DeleteKey(string name)
    {
        using var query = KeychainQuery.ForItem(_service, name);
        return Native.SecItemDelete(query.Handle);
    }

    // Looks up the generic-password item (service, name) and copies its data out. False = not found;
    // any other failure throws — fail closed, never a silent fallback.
    private bool TryCopyExisting(string name, out byte[] key)
    {
        // Query: class=generic-password, service+account identify the item, return its data, one match.
        using var query = KeychainQuery.ForLookup(_service, name);
        var status = Native.SecItemCopyMatching(query.Handle, out var result);
        if (status == Native.ErrSecItemNotFound)
        {
            key = [];
            return false;
        }

        if (status != Native.ErrSecSuccess)
            throw new CryptographicException($"Keychain SecItemCopyMatching failed with OSStatus {status}; failing closed.");

        try
        {
            key = Native.CopyData(result);
            return true;
        }
        finally
        {
            Native.CFRelease(result);
        }
    }

    private int AddKey(string name, byte[] key)
    {
        using var query = KeychainQuery.ForAdd(_service, name, key);
        return Native.SecItemAdd(query.Handle, IntPtr.Zero);
    }

    // Builds the generic-password (service, account) query/attributes dictionary every Keychain call needs,
    // optionally extended with the extra key/value pairs a lookup (return-data + match-limit) or an add
    // (value-data) requires, and owns every CoreFoundation object this call itself created — the service and
    // account CFStrings, an owned extra value (e.g. the value data for an add), and the dictionary — so one
    // Dispose releases exactly those: the dictionary first, then the strings and value it retained. It
    // never releases a shared exported constant (e.g. kCFBooleanTrue, kSecMatchLimitOne): those are not owned
    // and this type never creates them.
    private readonly struct KeychainQuery : IDisposable
    {
        private readonly IntPtr _service;
        private readonly IntPtr _account;
        private readonly IntPtr _ownedExtraValue;

        internal IntPtr Handle { get; }

        private KeychainQuery(IntPtr handle, IntPtr service, IntPtr account, IntPtr ownedExtraValue)
        {
            Handle = handle;
            _service = service;
            _account = account;
            _ownedExtraValue = ownedExtraValue;
        }

        internal static KeychainQuery ForItem(string service, string account) =>
            Build(service, account, extraKeys: [], extraValues: [], ownedExtraValue: IntPtr.Zero);

        internal static KeychainQuery ForLookup(string service, string account) =>
            Build(service, account,
                extraKeys: [Native.KSecReturnData, Native.KSecMatchLimit],
                extraValues: [Native.KCFBooleanTrue, Native.KSecMatchLimitOne],
                ownedExtraValue: IntPtr.Zero);

        internal static KeychainQuery ForAdd(string service, string account, byte[] key)
        {
            var data = Native.CreateData(key);
            return Build(service, account, extraKeys: [Native.KSecValueData], extraValues: [data], ownedExtraValue: data);
        }

        private static KeychainQuery Build(string service, string account, IntPtr[] extraKeys, IntPtr[] extraValues, IntPtr ownedExtraValue)
        {
            var serviceRef = Native.CreateString(service);
            var accountRef = Native.CreateString(account);
            var keys = new IntPtr[3 + extraKeys.Length];
            var values = new IntPtr[3 + extraValues.Length];
            keys[0] = Native.KSecClass;
            keys[1] = Native.KSecAttrService;
            keys[2] = Native.KSecAttrAccount;
            values[0] = Native.KSecClassGenericPassword;
            values[1] = serviceRef;
            values[2] = accountRef;
            extraKeys.CopyTo(keys, 3);
            extraValues.CopyTo(values, 3);
            var dictionary = Native.CreateDictionary(keys, values);
            return new KeychainQuery(dictionary, serviceRef, accountRef, ownedExtraValue);
        }

        public void Dispose()
        {
            Native.CFRelease(Handle);
            Native.CFRelease(_service);
            Native.CFRelease(_account);
            if (_ownedExtraValue != IntPtr.Zero)
                Native.CFRelease(_ownedExtraValue);
        }
    }

    /// <summary>
    /// The raw Security.framework / CoreFoundation surface. Signatures per Apple's documentation
    /// (SecItemAdd(CFDictionaryRef, CFTypeRef*) → OSStatus; generic-password items keyed by
    /// kSecClass/kSecAttrService/kSecAttrAccount/kSecValueData). The kSec*/kCF* constants are exported
    /// globals: CFStringRef cells are dereferenced once at load; the dictionary callback structs are
    /// passed by address. Touched only after the ctor's macOS guard, so loading never runs elsewhere.
    /// </summary>
    private static partial class Native
    {
        private const string SecurityLib = "/System/Library/Frameworks/Security.framework/Security";
        private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

        // UTF-8 encoding id for CFStringCreateWithCString (CFString.h kCFStringEncodingUTF8).
        private const uint Utf8 = 0x08000100;

        internal const int ErrSecSuccess = 0;
        internal const int ErrSecItemNotFound = -25300; // SecBase.h
        internal const int ErrSecDuplicateItem = -25299; // SecBase.h

        private static readonly IntPtr Security = NativeLibrary.Load(SecurityLib);
        private static readonly IntPtr CoreFoundation = NativeLibrary.Load(CoreFoundationLib);

        // CFStringRef globals: the export is the address of the global cell; read the ref out of it.
        internal static readonly IntPtr KSecClass = ReadConstant(Security, "kSecClass");
        internal static readonly IntPtr KSecClassGenericPassword = ReadConstant(Security, "kSecClassGenericPassword");
        internal static readonly IntPtr KSecAttrService = ReadConstant(Security, "kSecAttrService");
        internal static readonly IntPtr KSecAttrAccount = ReadConstant(Security, "kSecAttrAccount");
        internal static readonly IntPtr KSecValueData = ReadConstant(Security, "kSecValueData");
        internal static readonly IntPtr KSecReturnData = ReadConstant(Security, "kSecReturnData");
        internal static readonly IntPtr KSecMatchLimit = ReadConstant(Security, "kSecMatchLimit");
        internal static readonly IntPtr KSecMatchLimitOne = ReadConstant(Security, "kSecMatchLimitOne");
        internal static readonly IntPtr KCFBooleanTrue = ReadConstant(CoreFoundation, "kCFBooleanTrue");

        // Callback structs (not pointers): pass the exported address itself, no dereference.
        private static readonly IntPtr TypeDictionaryKeyCallBacks = NativeLibrary.GetExport(CoreFoundation, "kCFTypeDictionaryKeyCallBacks");
        private static readonly IntPtr TypeDictionaryValueCallBacks = NativeLibrary.GetExport(CoreFoundation, "kCFTypeDictionaryValueCallBacks");

        [LibraryImport(SecurityLib)]
        internal static partial int SecItemCopyMatching(IntPtr query, out IntPtr result);

        [LibraryImport(SecurityLib)]
        internal static partial int SecItemAdd(IntPtr attributes, IntPtr result);

        [LibraryImport(SecurityLib)]
        internal static partial int SecItemDelete(IntPtr query);

        [LibraryImport(CoreFoundationLib)]
        private static partial IntPtr CFDictionaryCreate(IntPtr allocator, [In] IntPtr[] keys, [In] IntPtr[] values, nint numValues, IntPtr keyCallBacks, IntPtr valueCallBacks);

        [LibraryImport(CoreFoundationLib, StringMarshalling = StringMarshalling.Utf8)]
        private static partial IntPtr CFStringCreateWithCString(IntPtr allocator, string cString, uint encoding);

        [LibraryImport(CoreFoundationLib)]
        private static partial IntPtr CFDataCreate(IntPtr allocator, [In] byte[] bytes, nint length);

        [LibraryImport(CoreFoundationLib)]
        private static partial nint CFDataGetLength(IntPtr data);

        [LibraryImport(CoreFoundationLib)]
        private static partial IntPtr CFDataGetBytePtr(IntPtr data);

        [LibraryImport(CoreFoundationLib, EntryPoint = "CFRelease")]
        internal static partial void CFRelease(IntPtr cf);

        internal static IntPtr CreateString(string value) =>
            CFStringCreateWithCString(IntPtr.Zero, value, Utf8);

        internal static IntPtr CreateData(byte[] bytes) =>
            CFDataCreate(IntPtr.Zero, bytes, bytes.Length);

        // The kCFType callbacks make the dictionary retain/release its keys and values, so our own
        // CFRelease of the inputs after creation (or after the call) cannot underflow them.
        internal static IntPtr CreateDictionary(IntPtr[] keys, IntPtr[] values) =>
            CFDictionaryCreate(IntPtr.Zero, keys, values, keys.Length, TypeDictionaryKeyCallBacks, TypeDictionaryValueCallBacks);

        internal static byte[] CopyData(IntPtr cfData)
        {
            var length = (int)CFDataGetLength(cfData);
            var bytes = new byte[length];
            Marshal.Copy(CFDataGetBytePtr(cfData), bytes, 0, length);
            return bytes;
        }

        private static IntPtr ReadConstant(IntPtr library, string symbol) =>
            Marshal.ReadIntPtr(NativeLibrary.GetExport(library, symbol));
    }
}
