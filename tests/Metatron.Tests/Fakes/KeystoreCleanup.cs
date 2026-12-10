using System.ComponentModel;
using System.Diagnostics;

namespace Metatron.Tests.Fakes;

/// <summary>
/// Best-effort removal of the keys that the OS-keystore tests write to the machine's real Keychain (macOS) or Secret
/// Service (Linux). Every test key lives under a unique test namespace, never under a consumer's real service, so a
/// key this misses is harmless: the helpers never fail a test, they only avoid leaving clutter behind.
/// </summary>
internal static class KeystoreCleanup
{
    // How long one cleanup tool may run before the cleanup stops waiting for it and ends it.
    private const int ToolTimeoutMs = 5_000;

    /// <summary>
    /// Delete each named key: on macOS from the Keychain service <paramref name="macService"/>, on Linux from the
    /// Secret Service schema <paramref name="linuxSchema"/>. Does nothing on other platforms (Windows DPAPI keys are
    /// files under the test's temporary directory, which cleans itself).
    /// </summary>
    internal static void Purge(string macService, string linuxSchema, IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (OperatingSystem.IsMacOS())
        {
            foreach (var name in names)
                TryRun("security", "delete-generic-password", "-s", macService, "-a", name);
        }
        else if (OperatingSystem.IsLinux())
        {
            foreach (var name in names)
                ClearLibsecret(linuxSchema, name);
        }
    }

    /// <summary>Delete one Secret Service item by schema and name with <c>secret-tool clear</c>.</summary>
    internal static void ClearLibsecret(string schema, string name) =>
        TryRun("secret-tool", "clear", "xdg:schema", schema, "name", name);

    // Runs a cleanup tool and swallows only "the tool is not installed" (Win32Exception) and "the process could not
    // start" (InvalidOperationException). A tool still running at the timeout is ended, so a hung keystore prompt
    // cannot outlive the test run.
    private static void TryRun(string fileName, params string[] arguments)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(info);
            if (process is not null && !process.WaitForExit(ToolTimeoutMs))
                process.Kill(entireProcessTree: true);
        }
        catch (Win32Exception)
        {
            // The tool is not installed on this machine, so there is nothing to remove through it.
        }
        catch (InvalidOperationException)
        {
            // The process could not start, or it exited between the timeout and the kill.
        }
    }
}
