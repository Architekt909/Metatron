using System.Runtime.InteropServices;

namespace Metatron.Tests;

/// <summary>
/// Sets an environment variable so NATIVE code (libc <c>getenv</c>) observes it. On Unix, .NET's
/// <see cref="Environment.SetEnvironmentVariable(string, string?)"/> updates only the managed environment
/// cache — it does NOT call <c>setenv(3)</c> — so a native library that reads a variable through <c>getenv</c>
/// (here libsecret / GDBus reading <c>DBUS_SESSION_BUS_ADDRESS</c>) never sees the change. The libsecret
/// fail-closed test needs the native view to genuinely point at a dead bus, which this provides (verified on
/// the Linux box). No-op off Unix.
/// </summary>
internal static partial class NativeEnv
{
    public static void Set(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value); // managed view (for any .NET reader)
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            _ = SetEnv(name, value, overwrite: 1);       // native view (for getenv-based libraries)
    }

    public static void Restore(string name, string? original)
    {
        Environment.SetEnvironmentVariable(name, original);
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;

        if (original is null)
            _ = UnsetEnv(name);
        else
            _ = SetEnv(name, original, overwrite: 1);
    }

    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int SetEnv(string name, string value, int overwrite);

    [LibraryImport("libc", EntryPoint = "unsetenv", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int UnsetEnv(string name);
}
