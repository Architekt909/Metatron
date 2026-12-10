using DragonSlime.Cli;
using DragonSlime.Engine;
using DragonSlime.Events;
using DragonSlime.Projection;
using DragonSlime.Rendering;
using DragonSlime.Verification;
using Metatron;

namespace DragonSlime.Tests;

/*
  The battle log, as the player reads it on screen: each row leads with a plain statement of what happened and its
  number, in the outcome's colour, then the grey flavour line. These tests drive the real path (events, then
  TurnNarration.Build, then TurnView.Render) and read the rendered frame.
*/
public sealed class TurnNarrationTests
{
    private const char Esc = (char)27;
    private const string RowPrefix = "   > ";
    private const string ContinuationIndent = "       "; // the row indent plus two spaces, so it reads as a continuation
    private const int ScreenColumns = 80;

    // The bank's lines, plus the one flavor line the narration carries itself (a slime that misses).
    private static readonly string[] Flavours = [.. FlavorBank.AllLines, "its attack flops harmlessly."];

    private static readonly (string Outcome, string Statement, AnsiColor Color)[] Cases =
    [
        ("attack", "You hit for 11.", AnsiColor.Yellow),
        ("crit", "Crit hit for 22.", AnsiColor.BrightYellow),
        ("glance", "Weak hit for 6.", AnsiColor.Yellow),
        ("potion", "Full heal.", AnsiColor.BrightGreen),
        ("slime-hit", "You take 13 damage.", AnsiColor.Red),
        ("mitigated", "You take 6 damage, halved.", AnsiColor.Red),
        ("dodge", "You dodge.", AnsiColor.BrightBlue),
        ("miss", "The slime misses.", AnsiColor.BrightBlue),
        ("level-up", "You reach level 5.", AnsiColor.Cyan),
    ];

    // The game-over pool, so the test fails if the death turn's narration carries a flavour of any other category.
    private static readonly IReadOnlyList<string> GameOverFlavours = FlavorBank.LinesOf(FlavorCategory.GameOver);

    public static TheoryData<string> OutcomeNames
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var c in Cases)
                data.Add(c.Outcome);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(OutcomeNames))]
    public void Plain_row_states_the_outcome_and_its_number_then_the_flavour(string outcome)
    {
        var statement = Cases.Single(c => c.Outcome == outcome).Statement;
        var rows = LogEntry(outcome, color: false);

        string.Concat(rows).Should().NotContain(Esc.ToString(), "plain text mode carries no escape codes");
        rows[0].Should().StartWith(RowPrefix + statement, "the row leads with what just happened");
        Flavours.Should().Contain(FlavourOf(rows, RowPrefix.Length + statement.Length), "every turn shows one whole flavour line");
    }

    [Theory]
    [MemberData(nameof(OutcomeNames))]
    public void Colour_row_paints_the_outcome_in_its_colour_and_the_flavour_grey(string outcome)
    {
        var (_, statement, color) = Cases.Single(c => c.Outcome == outcome);
        var rows = LogEntry(outcome, color: true);

        var paintedStatement = RowPrefix + Ansi.Paint(statement, color, enabled: true);
        rows[0].Should().StartWith(paintedStatement, "the outcome carries its own colour");
        var flavour = rows.Length == 1 ? rows[0][paintedStatement.Length..].TrimStart(' ') : rows[1].TrimStart(' ');
        Flavours.Should().Contain(
            line => flavour == Ansi.Paint(line, AnsiColor.Gray, true),
            "after the outcome comes one flavour line, grey and apart from the outcome's colour");
    }

    [Fact]
    public void A_row_that_fits_keeps_the_outcome_and_the_flavour_on_one_line()
    {
        // The slime's miss carries a fixed flavour line, so the expected row is exact rather than a pool member.
        const string row = RowPrefix + "The slime misses. its attack flops harmlessly.";

        LogEntry("miss", color: false).Should().Equal(row);
        LogEntry("miss", color: true).Should().Equal(
            RowPrefix + Ansi.Paint("The slime misses.", AnsiColor.BrightBlue, enabled: true)
            + " " + Ansi.Paint("its attack flops harmlessly.", AnsiColor.Gray, enabled: true));
    }

    [Fact]
    public void Every_log_row_of_real_sessions_fits_the_screen()
    {
        for (ulong seed = 1; seed <= 40; seed++)
        {
            var (events, _) = ReplayParity.CanonicalSession(seed, heroName: "Aria");
            var player = new ReplayPlayer(events);
            for (var turn = 0; turn < player.TurnCount; turn++)
            {
                var frame = new StringWriter();
                TurnView.Render(frame, player.StateAt(turn), player.NarrationAt(turn), player.FaceAt(turn), "footer", RenderOptions.Plain);
                foreach (var row in LogRows(frame))
                    row.Length.Should().BeLessThanOrEqualTo(ScreenColumns, "seed {0} turn {1} row \"{2}\" must not wrap", seed, turn, row);
            }
        }
    }

    [Fact]
    public void A_row_too_long_for_the_screen_puts_the_whole_flavour_on_its_own_indented_line()
    {
        // Thirty three-digit crits walk the whole crit flavour pool; its longest lines cannot fit beside the statement.
        const string statement = RowPrefix + "Crit hit for 120.";
        var cosmetic = new FlavorBank(new DeterministicRng(3));
        var entries = new List<string[]>();
        for (var pick = 0; pick < 30; pick++)
        {
            var frame = new StringWriter();
            TurnView.Render(frame, Session(), TurnNarration.Build([HeroActed(HeroAction.Crit, 120, crit: true)], cosmetic), SlimeFace.Normal, "footer", RenderOptions.Plain);
            entries.Add(LogRows(frame));
        }

        entries.Should().OnlyContain(e => e.All(r => r.Length <= ScreenColumns), "no row wraps on an 80-column terminal");
        entries.Should().OnlyContain(e => e[0].StartsWith(statement, StringComparison.Ordinal));
        entries.Should().OnlyContain(
            e => Flavours.Contains(FlavourOf(e, statement.Length)),
            "every flavour line shows whole, whether beside the outcome or under it");

        var wrapped = entries.Where(e => e.Length > 1).ToList();
        wrapped.Should().NotBeEmpty("the pool holds flavour lines too long to sit beside the statement");
        wrapped.Should().OnlyContain(e => e[0] == statement, "a wrapped outcome row carries the outcome alone");
        wrapped.Should().OnlyContain(e => e[1].StartsWith(ContinuationIndent, StringComparison.Ordinal) && !char.IsWhiteSpace(e[1][ContinuationIndent.Length]));
        entries.Should().Contain(e => e.Length == 1 && e[0].Length > statement.Length, "a flavour line that fits stays on the outcome row");
    }

    [Theory]
    [InlineData(false, 17, "You take 17 damage.")]
    [InlineData(true, 9, "You take 9 damage, halved.")]
    public void The_killing_blow_states_its_damage_and_carries_the_game_over_flavour(bool mitigated, int damage, string statement)
    {
        var blow = SlimeActed(new SlimeActedPayload(Hit: true, Damage: damage, DodgedByHero: false, Mitigated: mitigated));
        var died = Env(GameEventKind.HeroDied, GamePayloads.Write(new HeroDiedPayload(FinalLevel: 3, FinalScore: 40, SlimesDefeated: 2)).Json);
        var narration = TurnNarration.Build([HeroActed(HeroAction.Attack, 5, crit: false), blow, died], new FlavorBank(new DeterministicRng(1)));
        var frame = new StringWriter();
        TurnView.Render(frame, Session(), narration, SlimeFace.Normal, "footer", RenderOptions.Plain);
        var rows = LogRows(frame);

        narration[^1].Outcome.Should().Be(statement);
        narration[^1].OutcomeColor.Should().Be(AnsiColor.Red);
        rows.Should().Contain(r => r.StartsWith(RowPrefix + statement, StringComparison.Ordinal), "the death turn still says how much the blow did");
        GameOverFlavours.Should().Contain(narration[^1].Flavor, "the game-over flavour rides on the damage line");
        rows.Should().OnlyContain(r => r.Length <= ScreenColumns);
    }

    [Fact]
    public void Every_flavour_line_fits_under_the_outcome_on_an_80_column_screen()
    {
        Flavours.Should().OnlyContain(f => ContinuationIndent.Length + f.Length <= ScreenColumns, "no flavour line needs a second wrap");
    }

    private static string[] LogEntry(string outcome, bool color)
    {
        IReadOnlyList<EventEnvelope> events = outcome switch
        {
            "attack" => [HeroActed(HeroAction.Attack, 11, crit: false)],
            "crit" => [HeroActed(HeroAction.Crit, 22, crit: true)],
            "glance" => [HeroActed(HeroAction.Crit, 6, crit: false)],
            "potion" => [HeroActed(HeroAction.Potion, 0, crit: false)],
            "slime-hit" => [SlimeActed(new SlimeActedPayload(Hit: true, Damage: 13, DodgedByHero: false, Mitigated: false))],
            "mitigated" => [SlimeActed(new SlimeActedPayload(Hit: true, Damage: 6, DodgedByHero: false, Mitigated: true))],
            "dodge" => [SlimeActed(new SlimeActedPayload(Hit: true, Damage: 0, DodgedByHero: true, Mitigated: false))],
            "miss" => [SlimeActed(new SlimeActedPayload(Hit: false, Damage: 0, DodgedByHero: false, Mitigated: false))],
            "level-up" => [Env(GameEventKind.HeroLeveled, GamePayloads.Write(new HeroLeveledPayload(NewLevel: 5, NewMaxHp: 200)).Json)],
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "no such outcome case"),
        };

        var frame = new StringWriter();
        var narration = TurnNarration.Build(events, new FlavorBank(new DeterministicRng(1)));
        TurnView.Render(frame, Session(), narration, SlimeFace.Normal, "footer", new RenderOptions(Color: color, ClearScreen: false));
        return LogRows(frame);
    }

    private static GameProjection Session() => ReplayParity.CanonicalSession(seed: 7, heroName: "Aria").State;

    // The battle-log rows of a rendered frame: from the first "   > " row to the first blank row. A wrapped turn
    // contributes its outcome row and then its flavour row.
    private static string[] LogRows(StringWriter frame) =>
        [.. frame.ToString().Split('\n').Select(r => r.TrimEnd('\r'))
            .SkipWhile(r => !r.StartsWith(RowPrefix, StringComparison.Ordinal))
            .TakeWhile(r => r.Length > 0)];

    // The flavour of one turn's rows: the rest of the outcome row, or the whole second row when it wrapped.
    private static string FlavourOf(string[] rows, int outcomeEnd) =>
        rows.Length == 1 ? rows[0][outcomeEnd..].TrimStart(' ') : rows[1].TrimStart(' ');

    private static EventEnvelope HeroActed(HeroAction action, int damage, bool crit) =>
        Env(GameEventKind.HeroActed, GamePayloads.Write(new HeroActedPayload(action, Roll: 1.0, damage, crit, Dodged: false, Mitigated: false)).Json);

    private static EventEnvelope SlimeActed(SlimeActedPayload payload) =>
        Env(GameEventKind.SlimeActed, GamePayloads.Write(payload).Json);

    private static EventEnvelope Env(string kind, string payload) => new()
    {
        Id = "e1",
        Sequence = 1,
        OccurredAt = DateTimeOffset.UnixEpoch,
        StreamId = "s",
        Kind = kind,
        Payload = payload,
        SchemaVersion = GameEventKind.SchemaVersion,
    };
}
