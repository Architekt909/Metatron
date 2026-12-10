namespace InkAndEcho.Engine;

// The player's verbs. Each one maps to a specific append (see TurnEngine.BuildPlayerBatch). The game is
// move-only: a human and the bot only ever Step (or wait, shred, or choose the ending); the rest are seams the
// tests drive by hand.
internal enum PlayerVerb
{
    Move,     // a pure step: scribe.moved only, no world reaction. The primitive the snare/lens tests drive by hand.
    Step,     // the gameplay move: a Move that reacts to the tile it lands on — auto-take/unlock/press/descend in
              // one turn. This is the whole "no verbs, just walk" model; the human input layer and the bot only Step.
    Press,    // press a plate by id, with no move: the snare tests contest a plate the Echo is about to press
    Wait,
    Shred,
    UnlockLens, // unlock a lens by name: the explicit seam the lens tests drive (play unlocks by ink threshold)
    WalkAway, // the ending: leave the book (and the vault) intact and readable forever
    // The ending: the Rite of Revocation. Destroys the key-encryption key of every chapter scope still
    // standing in this book, vault included. On a full seed-6 campaign, 763 of 1,706 payloads become
    // unreadable. It does not reach a copy taken elsewhere before the rite that carries its own keystore -
    // that copy folds intact, and no key-erasure scheme can reach keys you no longer hold. The run stream is
    // never shredded by design, so the skeleton (turns, chapters, the outcome) still folds afterwards. Say
    // "every page still bound", never "every copy".
    Rite,
}

// One chosen action for a turn. Dx/Dy carry a Move delta (or the chapter number for Shred); Target names a
// plate or lens id. The static factories keep call sites readable.
internal readonly record struct PlayerAction(PlayerVerb Verb, int Dx, int Dy, string Target)
{
    internal static PlayerAction Move(int dx, int dy) => new(PlayerVerb.Move, dx, dy, string.Empty);

    internal static PlayerAction Step(int dx, int dy) => new(PlayerVerb.Step, dx, dy, string.Empty);

    internal static PlayerAction Wait { get; } = new(PlayerVerb.Wait, 0, 0, string.Empty);

    internal static PlayerAction Press(string plateKey) => new(PlayerVerb.Press, 0, 0, plateKey);

    internal static PlayerAction Shred(int chapter) => new(PlayerVerb.Shred, chapter, 0, string.Empty);

    internal static PlayerAction UnlockLens(string lens) => new(PlayerVerb.UnlockLens, 0, 0, lens);

    internal static PlayerAction WalkAway { get; } = new(PlayerVerb.WalkAway, 0, 0, string.Empty);

    internal static PlayerAction Rite { get; } = new(PlayerVerb.Rite, 0, 0, string.Empty);
}
