using System.Xml.Linq;

namespace Metatron.Scripts;

/// <summary>
/// The decisions of the <c>install-tool</c> job that can be checked without installing anything: which version of a
/// global tool is installed, which version a freshly packed package is, and the NuGet configuration that makes the
/// install use that package and nothing else.
/// </summary>
public static class ToolInstall
{
    private const string PackageExtension = ".nupkg";

    /// <summary>
    /// The installed version of <paramref name="packageId"/> in the output of <c>dotnet tool list --global</c>, or
    /// null when it is not installed. The output is a table: a header row, a row of dashes, then one row per tool
    /// with the package id, the version and the commands separated by spaces. The id is matched without regard to
    /// case, because the list prints ids in lower case.
    /// </summary>
    public static string? InstalledVersion(string listOutput, string packageId)
    {
        ArgumentNullException.ThrowIfNull(listOutput);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);

        var rows = listOutput.Split('\n').Select(line => line.Trim()).SkipWhile(line => !IsRule(line)).Skip(1);
        return rows
            .Select(row => row.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(cells => cells.Length >= 2 && string.Equals(cells[0], packageId, StringComparison.OrdinalIgnoreCase))
            .Select(cells => cells[1])
            .FirstOrDefault();
    }

    /// <summary>
    /// The version in a package file name such as <c>Metatron.Tool.0.47.0.nupkg</c> (or <c>…0.47.0-rc.1.nupkg</c>),
    /// or null when the name is not a package of <paramref name="packageId"/>. NuGet names a package file
    /// <c>&lt;id&gt;.&lt;version&gt;.nupkg</c>, and a symbol package ends in <c>.snupkg</c>, so it never matches.
    /// </summary>
    public static string? PackedVersion(string fileName, string packageId)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);

        var prefix = packageId + ".";
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(PackageExtension, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var version = fileName[prefix.Length..^PackageExtension.Length];

        // A version starts with a digit; anything else is a longer id that merely shares the prefix (Metatron.Tool.Extra).
        return version.Length > 0 && char.IsAsciiDigit(version[0]) ? version : null;
    }

    /// <summary>
    /// A NuGet configuration whose only package source is <paramref name="packageFolder"/>. Given to the install
    /// with <c>--configfile</c>, it replaces every other configuration, so the tool can come only from the package
    /// just built: no other feed can offer a package with the same id and version, and no configuration in a parent
    /// folder or the user's profile, such as a package source mapping, can refuse the folder.
    /// </summary>
    public static string LocalOnlyNuGetConfig(string packageFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageFolder);
        var configuration = new XElement(
            "configuration",
            new XElement(
                "packageSources",
                new XElement("clear"),
                new XElement("add", new XAttribute("key", "metatron-local-build"), new XAttribute("value", packageFolder))));
        return new XDocument(configuration).ToString();
    }

    private static bool IsRule(string line) => line.Length > 0 && line.All(c => c == '-');
}
