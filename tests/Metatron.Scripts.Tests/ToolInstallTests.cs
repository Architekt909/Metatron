using System.Xml.Linq;
using Metatron.Scripts;

namespace Metatron.Scripts.Tests;

/// <summary>
/// The install-tool job's decisions: it reads the installed Metatron.Tool version first so it can name what it
/// replaces, and it installs from a configuration that admits only the package it just built.
/// </summary>
public sealed class ToolInstallTests
{
    // The shape `dotnet tool list --global` prints: ids in lower case, columns padded with spaces.
    private const string ListWithTool = """
        Package Id                     Version         Commands
        -----------------------------------------------------------
        dotnet-ef                      10.0.5          dotnet-ef
        metatron.tool                  0.45.0          metatron
        """;

    private const string ListWithoutTool = """
        Package Id                     Version         Commands
        -----------------------------------------------------------
        dotnet-ef                      10.0.5          dotnet-ef
        """;

    [Fact]
    public void The_installed_version_is_read_from_the_list_whatever_the_case_of_the_id()
    {
        ToolInstall.InstalledVersion(ListWithTool, "Metatron.Tool").Should().Be("0.45.0");
        ToolInstall.InstalledVersion(ListWithTool.ReplaceLineEndings("\r\n"), "Metatron.Tool").Should().Be("0.45.0");
    }

    [Fact]
    public void A_tool_that_is_not_listed_is_not_installed()
    {
        ToolInstall.InstalledVersion(ListWithoutTool, "Metatron.Tool").Should().BeNull();
        ToolInstall.InstalledVersion(string.Empty, "Metatron.Tool").Should().BeNull();
    }

    [Fact]
    public void Only_a_row_under_the_rule_counts_so_the_header_is_never_read_as_a_tool()
    {
        ToolInstall.InstalledVersion("Metatron.Tool 9.9.9 metatron", "Metatron.Tool").Should().BeNull("there is no table rule above the line");
    }

    [Theory]
    [InlineData("Metatron.Tool.0.47.0.nupkg", "0.47.0")]
    [InlineData("metatron.tool.1.0.0-rc.1.nupkg", "1.0.0-rc.1")]
    [InlineData("Metatron.Tool.0.47.0.snupkg", null)]
    [InlineData("Metatron.0.47.0.nupkg", null)]
    [InlineData("Metatron.Tool.Extra.0.47.0.nupkg", null)]
    public void The_packed_version_is_read_from_the_package_file_name(string fileName, string? version)
    {
        ToolInstall.PackedVersion(fileName, "Metatron.Tool").Should().Be(version);
    }

    [Fact]
    public void The_install_configuration_clears_every_other_source_and_names_only_the_package_folder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "a folder & <more>");

        var configuration = XDocument.Parse(ToolInstall.LocalOnlyNuGetConfig(folder)).Root!;

        var sources = configuration.Element("packageSources")!.Elements().ToList();
        sources.Select(e => e.Name.LocalName).Should().Equal("clear", "add");
        sources[1].Attribute("value")!.Value.Should().Be(folder, "the path survives XML escaping unchanged");
        configuration.Element("packageSourceMapping").Should().BeNull("a mapping would refuse the local source");
    }
}
