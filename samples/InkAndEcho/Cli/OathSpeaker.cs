using InkAndEcho.Rendering;
using Metatron.Sqlite;
using MetatronGameKit.Composition;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Cli;

// The boot Oath, spoken the same way by every verb that opens a book: verify the tamper-evident chain, then say
// the result in the book's voice unless --quiet. What a broken Oath means is each verb's own call — play and
// replay refuse the book, inspect reports and proceeds — so this returns the result and decides nothing.
internal static class OathSpeaker
{
    internal static BootOath.OathResult Speak(SqliteEventStore store, TerminalProfile profile)
    {
        ArgumentNullException.ThrowIfNull(store);
        var oath = BootOath.Verify(store);
        if (!profile.Quiet)
            Console.WriteLine(FlavorBank.OathLine(oath));
        return oath;
    }
}
