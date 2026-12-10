using Metatron.Scripts;

namespace Metatron.Scripts.Tests;

/// <summary>
/// Running another program. The child is `dotnet` itself, the one program every contributor has, invoked in ways that
/// need no project: printing its version, and failing on an unknown command.
/// </summary>
public sealed class CommandTests
{
    [Fact]
    public async Task Capture_returns_the_exit_code_and_what_the_program_wrote()
    {
        var result = await Command.Of("dotnet", "--version").CaptureAsync();

        result.Succeeded.Should().BeTrue();
        result.StandardOutput.Trim().Should().MatchRegex(@"^\d+\.\d+\.\d+");
    }

    [Fact]
    public async Task A_failing_program_passes_its_own_exit_code_on()
    {
        var result = await Command.Of("dotnet", "no-such-command-anywhere").CaptureAsync();

        result.ExitCode.Should().NotBe(ExitCodes.Success);
    }

    [Fact]
    public async Task A_program_that_is_not_installed_is_a_named_failure_with_exit_127()
    {
        var run = () => Command.Of("metatron-no-such-program-" + Guid.NewGuid().ToString("N")).CaptureAsync();

        var failure = (await run.Should().ThrowAsync<ScriptFailedException>()).Which;
        failure.ExitCode.Should().Be(ExitCodes.ToolMissing);
        failure.Message.Should().Contain("metatron-no-such-program-").And.Contain("PATH");
    }

    [Fact]
    public async Task Tee_keeps_every_line_and_writes_the_transcript_as_it_goes()
    {
        var transcript = Path.Combine(Path.GetTempPath(), $"metatron-scripts-tee-{Guid.NewGuid():N}.log");
        try
        {
            var result = await Command.Of("dotnet", "--version").TeeAsync(transcript);

            result.Succeeded.Should().BeTrue();
            (await File.ReadAllTextAsync(transcript)).Should().Be(result.StandardOutput);
            result.StandardOutput.Trim().Should().MatchRegex(@"^\d+\.\d+\.\d+");
        }
        finally
        {
            File.Delete(transcript);
        }
    }

    [Fact]
    public async Task An_environment_change_reaches_the_child_and_never_the_script()
    {
        // A child that prints the variable shows what it really received. The name is unique to this test, so no
        // parallel test can see or disturb it.
        using var probe = ProbeApp.Create();
        var printer = probe.EnvironmentPrinter();
        var name = "METATRON_SCRIPTS_TEST_" + Guid.NewGuid().ToString("N");

        var child = await Command.Of("dotnet", "run", "--file", printer, "--", name)
            .WithEnvironment(name, "set-for-the-child").CaptureAsync();

        child.Succeeded.Should().BeTrue(child.StandardError);
        child.StandardOutput.Should().Be("set-for-the-child", "the child sees the value set for it");
        Environment.GetEnvironmentVariable(name).Should().BeNull("the script's own environment never changes");
    }

    [Fact]
    public async Task Removing_a_variable_hides_it_from_the_child_and_leaves_the_script_untouched()
    {
        using var probe = ProbeApp.Create();
        var printer = probe.EnvironmentPrinter();
        var name = "METATRON_SCRIPTS_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, "inherited");
        try
        {
            var inherited = await Command.Of("dotnet", "run", "--file", printer, "--", name).CaptureAsync();
            var removed = await Command.Of("dotnet", "run", "--file", printer, "--", name).WithEnvironment(name, null).CaptureAsync();

            inherited.StandardOutput.Should().Be("inherited", "precondition: without a change the child inherits the variable");
            removed.StandardOutput.Should().Be("<unset>", "a variable removed for the child is not in its environment");
            Environment.GetEnvironmentVariable(name).Should().Be("inherited", "removing it for the child never touches the script");
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void Arguments_are_kept_one_by_one_and_shown_quoted_when_they_hold_spaces()
    {
        var command = Command.Of("git", "commit", "-m", "two words").With("--quiet");

        command.Arguments.Should().Equal("commit", "-m", "two words", "--quiet");
        command.ToString().Should().Be("git commit -m \"two words\" --quiet");
    }
}
