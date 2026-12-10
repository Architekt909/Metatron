using Metatron.Scripts;

namespace Metatron.Scripts.Tests;

/// <summary>
/// The warning scan behind verify-trim and verify-aot: any trim (IL2xxx) or AOT (IL3xxx) analyzer diagnostic in the
/// publish output fails the proof, and nothing else does.
/// </summary>
public sealed class TrimConsumerProofTests
{
    [Fact]
    public void Trim_and_AOT_analyzer_diagnostics_are_found_line_by_line()
    {
        const string transcript =
            "  Determining projects to restore...\r\n"
            + "C:\\src\\Program.cs(12,5): warning IL2026: Using member 'X' which has 'RequiresUnreferencedCodeAttribute'\r\n"
            + "ILC : AOT analysis warning IL3050: Y requires dynamic code\n"
            + "  Metatron.TrimConsumer -> C:\\out\\\n";

        TrimConsumerProof.FindAnalyzerWarnings(transcript).Should().Equal(
            "C:\\src\\Program.cs(12,5): warning IL2026: Using member 'X' which has 'RequiresUnreferencedCodeAttribute'",
            "ILC : AOT analysis warning IL3050: Y requires dynamic code");
    }

    [Fact]
    public void A_code_in_lower_case_still_counts()
    {
        TrimConsumerProof.FindAnalyzerWarnings("warning il2104: assembly produced trim warnings").Should().HaveCount(1);
    }

    [Theory]
    [InlineData("  Metatron.TrimConsumer -> C:\\out\\Metatron.TrimConsumer.dll")]
    [InlineData("warning IL20260: a five-digit code is not an analyzer code")]
    [InlineData("warning IL1005: the IL1xxx range is not the trim or AOT analyzer")]
    [InlineData("error NETSDK1047: Assets file doesn't have a target")]
    [InlineData("the FIL2026 build id")]
    public void Other_output_is_not_a_trim_or_AOT_diagnostic(string line)
    {
        TrimConsumerProof.FindAnalyzerWarnings(line).Should().BeEmpty();
    }

    [Fact]
    public void A_clean_publish_has_nothing_to_report()
    {
        TrimConsumerProof.FindAnalyzerWarnings(string.Empty).Should().BeEmpty();
    }
}
