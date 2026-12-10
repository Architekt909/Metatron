using MetatronGameKit.Cli;

namespace MetatronGameKit.Tests;

// Pins the process exit-code contract every game in the kit shares. Code 3 must match `metatron verify`'s
// divergence code so an in-game integrity refusal and the external tool report the same number.
public sealed class ExitCodesTests
{
    [Fact]
    public void Exit_code_contract_is_stable()
    {
        ExitCodes.Ok.Should().Be(0);
        ExitCodes.Usage.Should().Be(1);
        ExitCodes.Failure.Should().Be(2);
        ExitCodes.Divergence.Should().Be(3);
    }
}
