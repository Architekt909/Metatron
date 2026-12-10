using Metatron.Scripts;

namespace Metatron.Scripts.Tests;

/// <summary>
/// The private temporary folder that install-tool, prove-new-test and run-samples work in: always fresh, always
/// private to the one run, and always removed, whether the run succeeds or fails.
/// </summary>
public sealed class TemporaryFolderTests
{
    [Fact]
    public void Each_folder_is_new_empty_and_under_the_temp_folder()
    {
        using var first = TemporaryFolder.Create("metatron-scripts-test-");
        using var second = TemporaryFolder.Create("metatron-scripts-test-");

        first.Path.Should().NotBe(second.Path);
        Path.GetFileName(first.Path).Should().StartWith("metatron-scripts-test-");
        Path.GetDirectoryName(first.Path).Should().Be(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar));
        Directory.EnumerateFileSystemEntries(first.Path).Should().BeEmpty();
    }

    [Fact]
    public void Disposing_removes_the_folder_and_everything_in_it_including_read_only_files()
    {
        var folder = TemporaryFolder.Create("metatron-scripts-test-");
        var nested = Directory.CreateDirectory(Path.Combine(folder.Path, "a", "b")).FullName;
        var readOnly = Path.Combine(nested, "locked.txt");
        File.WriteAllText(readOnly, "x");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);

        folder.Dispose();

        Directory.Exists(folder.Path).Should().BeFalse();
    }

    [Fact]
    public void Disposing_a_folder_that_is_already_gone_is_harmless()
    {
        var folder = TemporaryFolder.Create("metatron-scripts-test-");
        Directory.Delete(folder.Path);

        var dispose = folder.Dispose;

        dispose.Should().NotThrow();
    }
}
