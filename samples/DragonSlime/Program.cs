using DragonSlime.Cli;

// Metatron has no Main of its own (it's a pure library) — the consumer owns the entry point. Ours is a
// one-liner: hand argv to the CLI, which dispatches play / replay / selfcheck / inspect behind a top-level
// exception boundary (so a bad command or a hostile database becomes a clean message + exit code, never a
// stack trace). All the interesting wiring is in Composition; all the rules are in Engine.
return DragonSlimeCli.Run(args);
