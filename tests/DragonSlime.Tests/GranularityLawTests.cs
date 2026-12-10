using DragonSlime.Rendering;
using DragonSlime.Verification;

namespace DragonSlime.Tests;

/*
  The granularity law (ADR-0001/0023): event payloads carry semantic state and resolved outcomes only —
  NEVER UI or flavor text. This test runs a session and asserts that not one line from the flavor bank ever
  appears in any payload. If flavor ever leaked into the log, goldens would churn and replay couldn't re-pick
  freely; this is the guardrail.
*/
public sealed class GranularityLawTests
{
    [Fact]
    public void No_flavor_line_ever_appears_in_a_payload()
    {
        var (events, _) = ReplayParity.CanonicalSession(seed: 20240615, heroName: "Auto");
        var everyPayload = string.Join("\n", events.Select(e => e.Payload));

        foreach (var flavorLine in FlavorBank.AllLines)
            everyPayload.Should().NotContain(flavorLine, $"flavor text must never be logged: \"{flavorLine}\"");
    }
}
