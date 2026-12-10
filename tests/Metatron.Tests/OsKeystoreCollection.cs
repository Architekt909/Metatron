namespace Metatron.Tests;

/// <summary>
/// Serializes every test class that talks to a real OS keystore (macOS Keychain, Linux libsecret / Secret
/// Service). Those providers all share ONE process-wide keystore reached over D-Bus/XPC, so running their
/// classes in parallel makes concurrent Secret Service calls collide — surfacing as intermittent
/// "secret_password_storev_sync reported failure" errors — and lets the fail-closed test's process-wide
/// <c>DBUS_SESSION_BUS_ADDRESS</c> perturbation leak into a sibling class. Assigning every keystore-touching
/// class to this one collection (with parallelization disabled) makes them run strictly sequentially, which is
/// what the real keystore requires. Verified on Linux under a headless gnome-keyring.
/// </summary>
[CollectionDefinition("OsKeystore", DisableParallelization = true)]
public sealed class OsKeystoreSerialization; // name is irrelevant to xUnit; the "OsKeystore" string is the key
