# Ink & Echo: the Echo walks your trail, a chapter is shredded, and the log still verifies.
#
# What it shows: seed 5, the last 13 turns of chapter 1. The Echo (E) follows the scribe's own trail twelve
# turns behind, and the two pass on either side of one wall before the scribe takes the stairs. On the
# first step of chapter 2 the scribe shreds chapter 1: the Echo loses the trail, stumbles onto the new
# floor right beside the scribe, and wanders off blind. Then `metatron verify` checks the same book's
# hash chain and passes, though chapter 1 can no longer be read.
#
# Re-render, from the repository root, with VHS (https://github.com/charmbracelet/vhs) 0.12 or later:
#
#     vhs docs/media/ink-and-echo.tape
#
# The run is deterministic: the seed and the typed keys fix every frame. The first 95 turns are played
# hidden, through a pipe, and the game resumes from its log for the visible part. The `verify` step reads
# the book's keys from its `book.db.keys` folder, which the game uses only when no OS key store is
# available (it says so on stderr). So render where the OS key store cannot be reached, for example over
# SSH on macOS, or on Linux without a Secret Service. The book is written to a temporary folder and deleted.

Output docs/media/ink-and-echo.gif

Require dotnet
Require xxd

Set Shell "bash"
Set FontFamily "JetBrainsMonoNL Nerd Font Mono"
Set FontSize 16
Set Width 992
Set Height 700
Set Padding 18
Set Theme "Catppuccin Mocha"
Set Framerate 20
Set TypingSpeed 40ms
Set WaitTimeout 300s

# Setup, not recorded: a neutral prompt, Release builds, `metatron` on hand, and chapter 1 played up to
# turn 95 through a pipe. Then the game is relaunched on the same book, which resumes from the log.
Hide
Type "export PS1='$ ' BASH_SILENCE_DEPRECATION_WARNING=1 && clear" Enter
Type `dotnet build samples/InkAndEcho -c Release -v q -nologo >/dev/null 2>&1 && dotnet build src/Metatron.Tool -c Release -v q -nologo >/dev/null 2>&1; echo "BUILD""DONE"` Enter
Wait+Screen /BUILDDONE/
Type `G="$PWD/samples/InkAndEcho/bin/Release/net10.0/InkAndEcho"; alias metatron="$PWD/src/Metatron.Tool/bin/Release/net10.0/Metatron.Tool"; B=$(mktemp -d); cd "$B"` Enter
Type `printf '%s' 'llllllllllllkkhhkkkkkklljjllkkllkkhhkkhhjjhhkkhhhhkkllllllkkkklllljjlllljjjjjjlllllljjjjhhjjjjj' | "$G" play book.db --seed 5 --quiet 2>/dev/null; echo "PRE""FIX"` Enter
Wait+Screen /PREFIX/
Type `clear; "$G" play book.db 2>/dev/null` Enter
Sleep 2.5s
Show

# Chapter 1, turns 95 to 107: down, around, and up the parallel corridor to the stairs while the Echo
# comes down the other one.
Sleep 400ms
Set TypingSpeed 170ms
Type "jhhkkkkkkkkll"
# "You take the stairs down." Any key dismisses it.
Sleep 1.1s
Enter
Sleep 500ms
# Shred chapter 1.
Type "s"
Sleep 2.5s
Enter
Sleep 400ms
# Run from the lost Echo.
Set TypingSpeed 200ms
Type "kkkkk"
Sleep 500ms

# Quit, not recorded: q leaves the book (its log keeps every turn), any key dismisses the goodbye line,
# and q again declines the offer of a new book. Take care with that last key: anything but Q or Escape at
# the "Press ENTER for a new book" prompt deletes this book and starts another.
Hide
Type "q"
Sleep 600ms
Enter
Sleep 600ms
Type "q"
Sleep 600ms
Type `export BOOK_KEY=$(xxd -p -c 64 book.db.keys/inkandecho-atrest.key | tr a-f A-F) CHAIN_KEY=$(xxd -p -c 64 book.db.keys/metatron-chain.key); clear` Enter
Sleep 500ms
Show

# The same book: its hash chain still verifies.
Set TypingSpeed 18ms
Type "metatron verify book.db --password-env BOOK_KEY --chain-key-env CHAIN_KEY"
Sleep 300ms
Enter
Sleep 2.5s

# Clean up, not recorded.
Hide
Type `cd - >/dev/null; rm -rf "$B"` Enter
Sleep 300ms
