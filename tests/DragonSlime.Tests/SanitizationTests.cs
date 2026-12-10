using DragonSlime.Composition;
using DragonSlime.Engine;
using DragonSlime.Projection;
using DragonSlime.Rendering;
using Metatron.Testing;

namespace DragonSlime.Tests;

/*
  Untrusted text (a hero name) is treated as hostile. These tests prove the C0/ESC/C1 stripping and length
  cap, and — the real payoff — that a name full of ANSI escapes cannot inject anything into a rendered frame.
  The ESC character is built from its code point (char)27 so the source has no invisible bytes.
*/
public sealed class SanitizationTests
{
    private const char Esc = (char)27;

    [Fact]
    public void Sanitize_strips_escape_and_control_characters()
    {
        // ESC + tab interleaved with text. Sanitize removes the CONTROL characters (the dangerous part); the
        // leftover printable "[2J" is harmless text and stays. Neutralizing ESC defangs the sequence.
        var dirty = "ab" + Esc + "[2Jcd\tefgh";
        Ansi.Sanitize(dirty, maxLength: 100).Should().Be("ab[2Jcdefgh");
    }

    [Fact]
    public void Sanitize_caps_length()
    {
        Ansi.Sanitize(new string('x', 1000), maxLength: 24).Should().HaveLength(24);
    }

    [Fact]
    public void Sanitize_keeps_ordinary_printable_text()
    {
        Ansi.Sanitize("Aria the Bold", maxLength: 100).Should().Be("Aria the Bold");
    }

    [Fact]
    public void A_malicious_hero_name_cannot_inject_ansi_into_a_frame()
    {
        var maliciousName = $"{Esc}[2J{Esc}[31mPWNED";

        var log = new InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var state = new GameProjection();
        var engine = new GameEngine(log, state, new DeterministicRng(1), "ds-1", 1, maliciousName);
        engine.Start();

        var writer = new StringWriter();
        var narration = TurnNarration.Build(engine.LastTurnEvents, new FlavorBank(new DeterministicRng(1)));
        TurnView.Render(writer, state, narration, SlimeFace.Normal, "footer", RenderOptions.Plain);

        writer.ToString().Should().NotContain(Esc.ToString(), "the renderer must sanitize the untrusted name");
    }
}
