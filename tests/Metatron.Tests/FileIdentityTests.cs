using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// <see cref="FileIdentity.Compare(string, string, Func{string, FileEntry})"/> decides whether two paths name one file by the operating system's file identity,
/// not by a string compare (Metatron ADR-0075), so it follows each filesystem's real case rule. Each case rule has its
/// own test, so neither depends on which machine runs the suite: the case-insensitive one is tagged Platform=Windows
/// (`scripts/test-full.cs --windows-only` runs it on Windows) and the case-sensitive one runs on Linux.
/// </summary>
public sealed class FileIdentityTests
{
    [Fact]
    public void An_exact_path_is_the_same_file_and_two_distinct_files_are_not()
    {
        using var dir = new TempDirectory("metatron-file-identity-", create: true);
        var first = Path.Combine(dir.Path, "first.db");
        var second = Path.Combine(dir.Path, "second.db");
        File.WriteAllBytes(first, [1, 2, 3]);
        File.WriteAllBytes(second, [4, 5, 6]);

        FileIdentity.Compare(first, first, FileIdentity.Read).Should().Be(FileSameness.Same, "an exact path is trivially the same file");
        FileIdentity.Compare(first, second, FileIdentity.Read).Should().Be(FileSameness.Different, "two distinct existing files are never the same file");
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void On_a_case_insensitive_filesystem_a_case_varied_path_is_the_same_file()
    {
        Skip.IfNot(TempDirectoryIsCaseInsensitive(), "needs a case-insensitive filesystem for the temp directory");
        using var dir = new TempDirectory("metatron-file-identity-", create: true);
        var lower = Path.Combine(dir.Path, "ledger.db");
        File.WriteAllBytes(lower, [1, 2, 3]);

        FileIdentity.Compare(lower, Path.Combine(dir.Path, "LEDGER.DB"), FileIdentity.Read)
            .Should().Be(FileSameness.Same, "the filesystem folds the case-varied name onto the one file");
    }

    [SkippableFact]
    public void On_a_case_sensitive_filesystem_a_case_varied_sibling_is_a_different_file()
    {
        Skip.If(TempDirectoryIsCaseInsensitive(), "needs a case-sensitive filesystem for the temp directory");
        using var dir = new TempDirectory("metatron-file-identity-", create: true);
        var lower = Path.Combine(dir.Path, "ledger.db");
        var upper = Path.Combine(dir.Path, "LEDGER.DB");
        File.WriteAllBytes(lower, [1, 2, 3]);

        FileIdentity.Compare(lower, upper, FileIdentity.Read).Should().Be(FileSameness.Different, "a case-varied path that does not exist is not the file");

        // Two files whose names differ ONLY in case are genuinely distinct here: the data-loss case a case-blind
        // compare gets wrong.
        File.WriteAllBytes(upper, [7, 8, 9]);
        FileIdentity.Compare(lower, upper, FileIdentity.Read).Should().Be(FileSameness.Different, "a case-varied sibling is a different file, never the same one");
    }

    /// <summary>
    /// Whether the filesystem holding the system temp directory folds file-name case: a file created under a lower-case
    /// name is then visible under the upper-case one.
    /// </summary>
    internal static bool TempDirectoryIsCaseInsensitive()
    {
        using var dir = new TempDirectory("metatron-case-probe-", create: true);
        File.WriteAllBytes(Path.Combine(dir.Path, "probe"), []);
        return File.Exists(Path.Combine(dir.Path, "PROBE"));
    }
}
