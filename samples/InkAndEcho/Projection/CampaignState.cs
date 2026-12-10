using System.Globalization;
using InkAndEcho.Bookbinder;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using Metatron;
using Metatron.Projections;
using Metatron.Security;
using Metatron.Serialization;
using Metatron.Snapshots;

namespace InkAndEcho.Projection;

/*
  CampaignState — the whole game state as ONE fold over the log (an IProjection). It is the composite the
  engine reads, the margin-scrub rebuilds, and the parity oracle snapshots. It composes the three sub-folds
  (scribe, echo, board) and owns the run-level facts (seed, turn, outcome).

  The tombstone law lives here, and it is the single most important line in the projection layer:

      if (ShreddedPayload.IsShredded(@event.Payload)) return;   // before any typed deserialization

  A shredded payload is the literal marker {"metatron.shredded":true}. That marker is valid JSON, so if we
  deserialized it as, say, a scribe.moved we'd silently get a default-valued record (turn 0, delta 0,0) and
  corrupt the fold. Checking IsShredded first — before we ever hand the bytes to the serializer — is what makes
  a shred honest: the event is treated as if it were never written, which (with the per-chapter aggregates in
  the sub-folds) is exactly equivalent to the live provenance-undo.
*/
internal sealed class CampaignState(IEventSerializer serializer) : IProjection, ISnapshotable
{
    private readonly IEventSerializer _serializer = serializer;
    private ScribeProjection _scribe = new();
    private EchoProjection _echo = new();
    private ChapterBoard _board = new();

    public string Name => "ink-and-echo.campaign";

    public long Position { get; private set; }

    internal ulong Seed { get; private set; }

    internal string ScribeName { get; private set; } = string.Empty;

    internal int Turn { get; private set; }

    // For crash recovery (fold-phase detection): the highest turn a player action reached, and the highest an
    // Echo close reached. A gap (player > echo, with the Echo active) means a turn's echo phase is missing.
    internal int MaxPlayerTurn { get; private set; }

    internal int MaxEchoTurn { get; private set; }

    internal string Outcome { get; private set; } = string.Empty;

    // True once the Rebinding beat (edition.rebound) has been folded — the write edition is now v2.
    internal bool ReboundActive { get; private set; }

    // True once the final chapter has been completed — the Archivist offers the ending (walk away, or the Rite).
    internal bool FinalPageReached { get; private set; }

    internal bool RunEnded => Outcome.Length > 0;

    internal ScribeProjection Scribe => _scribe;

    internal EchoProjection Echo => _echo;

    internal ChapterBoard Board => _board;

    public void Reset()
    {
        Position = 0;
        Seed = 0;
        ScribeName = string.Empty;
        Turn = 0;
        MaxPlayerTurn = 0;
        MaxEchoTurn = 0;
        Outcome = string.Empty;
        ReboundActive = false;
        FinalPageReached = false;
        _scribe = new ScribeProjection();
        _echo = new EchoProjection();
        _board = new ChapterBoard();
    }

    public void Apply(EventEnvelope @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        Position = @event.Sequence;

        // The tombstone law — first, before any typed deserialization. See the file header for why.
        if (ShreddedPayload.IsShredded(@event.Payload))
            return;

        var evt = _serializer.DeserializePayload(@event.Kind, @event.Payload);

        // Run-level facts + the current turn (the highest turn any turn-bearing event has reached).
        switch (evt)
        {
            case RunStarted rs:
                Seed = rs.Seed;
                ScribeName = rs.ScribeName;
                break;
            case RunEnded re:
                Outcome = re.Outcome;
                break;
            case EditionRebound:
                ReboundActive = true;
                break;
            case ChapterCompleted cc when cc.Chapter >= GameRules.Chapters:
                FinalPageReached = true; // the last page — the ending choice is now available
                break;
            default:
                break;
        }

        if (TurnOf(evt) is { } turn && turn > Turn)
            Turn = turn;
        if (PlayerTurnOf(evt) is { } playerTurn && playerTurn > MaxPlayerTurn)
            MaxPlayerTurn = playerTurn;
        if (EchoTurnOf(evt) is { } echoTurn && echoTurn > MaxEchoTurn)
            MaxEchoTurn = echoTurn;

        _scribe.Apply(evt);
        _echo.Apply(evt);
        _board.Apply(evt);
    }

    // ===== Snapshot (ADR-0090) =====
    //
    // The version is the only thing standing between a shape change and a plausible-but-wrong restore: a blob whose
    // StateVersion does not match is never restored (ADR-0064), and play folds the log from zero instead, which is
    // always correct. Nothing can enforce remembering to bump it, so here is the list: bump it when any field written
    // by CaptureState below is added, removed, reordered or retyped; when EchoActionKind is reordered (the blob stores
    // its number); or when a fold's logic changes such that the same events would produce different state. The
    // Rebinding is not an example - it changes which serializer writes, not what the fold holds - but a change to
    // what ScribeProjection.Apply does with a move would be. Version 2: MaxEchoTurn counts echo.lost as an Echo close.
    // Version 3: EncryptedSnapshotStore binds each blob to its row as associated data. The fields are unchanged, but
    // no blob sealed before the binding can open, and the new version is what keeps the boot from choosing one (and
    // from reporting a resume that then folds from zero).
    public int StateVersion => 3;

    // A magic header, so a blob from somewhere else is refused as damaged rather than read as fields. Cheap, and the
    // difference between "this is not our data" and a stack trace from the middle of a reader.
    private const uint Magic = 0x494E4B45; // `INKE` in ASCII

    public byte[] CaptureState()
    {
        var w = new SnapshotWriter();
        w.Int(unchecked((int)Magic));
        w.Int(StateVersion);
        w.Long(Position);
        w.ULong(Seed);
        w.Text(ScribeName);
        w.Int(Turn);
        w.Int(MaxPlayerTurn);
        w.Int(MaxEchoTurn);
        w.Text(Outcome);
        w.Bool(ReboundActive);
        w.Bool(FinalPageReached);
        _scribe.Write(w);
        _echo.Write(w);
        _board.Write(w);
        return w.ToArray();
    }

    // Four of these fields are not in StateSnapshot(), and they are the ones that would fail quietly: MaxPlayerTurn
    // and MaxEchoTurn tell crash recovery which phases of the interrupted turn still need running; ReboundActive
    // selects the write serializer; FinalPageReached gates the ending. A blob that dropped any of them would pass a
    // snapshot-string comparison and break the next resume.
    public void RestoreState(byte[] state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var r = new SnapshotReader(state);
        if (unchecked((uint)r.Int()) != Magic)
            throw new InvalidOperationException("That snapshot was not written by this game.");
        var version = r.Int();
        if (version != StateVersion)
            throw new InvalidOperationException($"That snapshot is version {version}; this game writes {StateVersion}.");

        Position = r.Long();
        Seed = r.ULong();
        ScribeName = r.Text();
        Turn = r.Int();
        MaxPlayerTurn = r.Int();
        MaxEchoTurn = r.Int();
        Outcome = r.Text();
        ReboundActive = r.Bool();
        FinalPageReached = r.Bool();
        _scribe.Read(r, Seed);
        _echo.Read(r);
        _board.Read(r);
        r.ExpectEnd();
    }

    // The shadow's tile this turn, or null when it is not a threat (see ScribeProjection.ShadowAt). Derived, so it
    // is deliberately absent from StateSnapshot(): there is no second pursuer's state to compare, and the thing it
    // causes - a death - is an event in the log, which the parity oracle already compares.
    internal Point? Shadow => _scribe.ShadowAt(Turn);

    // The canonical, single-line snapshot the parity oracle and the goldens compare on. Every sub-fold sorts
    // its collections, so this string is a pure function of the log — byte-identical on every platform.
    internal string StateSnapshot() =>
        string.Create(CultureInfo.InvariantCulture,
            $"seq={Position} seed={Seed} name={ScribeName} turn={Turn} outcome={(Outcome.Length == 0 ? "-" : Outcome)} | {_scribe.Snapshot()} | {_echo.Snapshot()} | {_board.Snapshot()}");

    // The turn a turn-bearing event reached (null for the two turn-less spine events, run.started/chapter.bound).
    //
    // Internal, not private, because Verification/FrameBoundaries.cs asks the same question when it decides which
    // sequences are frames - "the last event of turn N" needs to know N. One switch, two callers: a second copy
    // would drift, and a frame selector that disagrees with the fold about what a turn is shows the wrong frames.
    internal static int? TurnOf(IEvent evt) => evt switch
    {
        ChapterEntered e => e.Turn,
        ChapterCompleted e => e.Turn,
        ChapterShredded e => e.Turn,
        LensPurchased e => e.Turn,
        EditionRebound e => e.Turn,
        VaultRestored e => e.Turn,
        RunEnded e => e.Turn,
        ScribeMovedV2 e => e.Turn,
        ScribeUnlocked e => e.Turn,
        ScribeTook e => e.Turn,
        ScribePressed e => e.Turn,
        ScribeDescended e => e.Turn,
        DoorOpened e => e.Turn,
        PlatePressed e => e.Turn,
        GateMoved e => e.Turn,
        EchoActed e => e.Turn,
        EchoDrifted e => e.Turn,
        EchoStalled e => e.Turn,
        EchoLost e => e.Turn,
        ParadoxBloomed e => e.Turn,
        _ => null,
    };

    // The turn of a player action (a batch the player wrote); null for spine/echo events.
    private static int? PlayerTurnOf(IEvent evt) => evt switch
    {
        ScribeMovedV2 e => e.Turn,
        ScribeUnlocked e => e.Turn,
        ScribeTook e => e.Turn,
        ScribePressed e => e.Turn,
        ScribeDescended e => e.Turn,
        ChapterShredded e => e.Turn,
        LensPurchased e => e.Turn,
        _ => null,
    };

    // The turn of an Echo close (acted / drifted / stalled / lost / paradox); null otherwise. Every close counts,
    // so crash recovery sees a held cursor or a lost spell as a completed phase: a missing arm would make Resume
    // re-run a finished turn, whose deduplicated close would then fold a second time.
    private static int? EchoTurnOf(IEvent evt) => evt switch
    {
        EchoActed e => e.Turn,
        EchoDrifted e => e.Turn,
        EchoStalled e => e.Turn,
        EchoLost e => e.Turn,
        ParadoxBloomed e => e.Turn,
        _ => null,
    };
}
