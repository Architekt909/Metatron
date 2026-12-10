# Slime & Sequence: the last fight of a saved session, then a rewind through the log.
#
# What it shows: `replay` of one recorded session from turn 18 to the hero's death. A Dribble falls (its kill
# screen shows the dead slime with X eyes), a Brute leaves the hero at 1 HP, a potion heals, a critical strike
# ends that Brute (a kill screen with a level-up), a Slime falls, and a second Brute, down to 9 HP, kills the
# hero. Then seven Left presses rewind the replay, turn by turn, to the 1 HP moment. Every frame is folded
# from the log, so the replay is exact.
#
# Re-render, from the repository root, with VHS (https://github.com/charmbracelet/vhs) 0.12 or later:
#
#     SLIME_SESSION=/path/to/session vhs docs/media/slime-and-sequence.tape
#
# SLIME_SESSION is a folder that holds `session.db` and its `.dragonslime-keys/` folder, as `play` leaves
# them (name the save `session.db`). The session is not committed: `play` picks a random seed, and this
# repository never commits a database or key material (see .gitignore). The GIF was recorded from a session
# with seed 14599233781143205297 (27 turns, 72 events). Another session plays a different fight: adjust the
# Right count (the turn to start from) and the Left count (how far to rewind) to fit it.
# The tape copies the session to a temporary folder first, because opening a database can write to it.

Output docs/media/slime-and-sequence.gif

Require dotnet

Set Shell "bash"
Set FontFamily "JetBrainsMonoNL Nerd Font Mono"
Set FontSize 18
Set Width 980
Set Height 530
Set Padding 18
Set Theme "Catppuccin Mocha"
Set Framerate 20
Set TypingSpeed 40ms
Set WaitTimeout 300s

# Setup, not recorded: a neutral prompt, a Release build, a private copy of the session, and the replay
# opened paused (--step) so the Right presses land on an exact turn. One Down press slows the replay to
# 1050 ms a turn, so each kill screen (half a kill turn's interval) stays up for 525 ms.
Hide
Type "export PS1='$ ' BASH_SILENCE_DEPRECATION_WARNING=1 && clear" Enter
Type `dotnet build samples/DragonSlime -c Release -v q -nologo >/dev/null 2>&1; echo "BUILD""DONE"` Enter
Wait+Screen /BUILDDONE/
Type 'S=$(mktemp -d) && cp -R "$SLIME_SESSION/." "$S/" && G="$PWD/samples/DragonSlime/bin/Release/net10.0/DragonSlime" && cd "$S" && clear' Enter
Sleep 500ms
Type '"$G" replay session.db --step' Enter
Sleep 2s
Set TypingSpeed 30ms
Right 18
Sleep 300ms
Down
Sleep 300ms
Space
Sleep 100ms
Show

# The last fight plays, one turn every 1050 ms, through nine turns to the hero's death, then holds on it.
Sleep 9.6s
Sleep 2.2s

# Rewind: each Left folds the log to one turn earlier. Stop on the turn the hero had 1 HP left.
Set TypingSpeed 220ms
Left 7
Sleep 2.6s

# Clean up, not recorded.
Hide
Type "q"
Type 'cd - >/dev/null && rm -rf "$S"' Enter
Sleep 300ms
