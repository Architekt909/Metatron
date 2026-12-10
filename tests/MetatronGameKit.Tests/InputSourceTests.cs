using MetatronGameKit.Cli;

namespace MetatronGameKit.Tests;

/*
  The scripted input source is the one that makes a whole game driveable by a test or bot (redirected stdin).
  These tests prove it delivers characters in order and signals end-of-input with null — the contract the
  selfcheck / crash-resume harnesses rely on. (The interactive source wraps Console.ReadKey and is exercised
  by hand and by the CLI integration tests, not here — it has no seam that can be unit-tested without a real
  terminal.)
*/
public sealed class InputSourceTests
{
    [Fact]
    public void Scripted_source_yields_characters_in_order_then_null_at_eof()
    {
        IInputSource source = new ScriptedInputSource(new StringReader("ab"));

        source.Next().Should().Be(new InputKey('a', ConsoleKey.None));
        source.Next().Should().Be(new InputKey('b', ConsoleKey.None));
        source.Next().Should().BeNull();
    }

    [Fact]
    public void Scripted_source_passes_through_every_character_including_whitespace()
    {
        // The source delivers EVERY character; skipping non-command characters (spaces, newlines) is the
        // game's job in its own key map — exactly as a redirected script would arrive.
        IInputSource source = new ScriptedInputSource(new StringReader("a \n"));

        source.Next().Should().Be(new InputKey('a', ConsoleKey.None));
        source.Next().Should().Be(new InputKey(' ', ConsoleKey.None));
        source.Next().Should().Be(new InputKey('\n', ConsoleKey.None));
        source.Next().Should().BeNull();
    }

    [Fact]
    public void Scripted_source_on_empty_input_is_immediately_null()
    {
        IInputSource source = new ScriptedInputSource(new StringReader(string.Empty));
        source.Next().Should().BeNull();
    }
}
