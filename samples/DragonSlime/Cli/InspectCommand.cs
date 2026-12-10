using System.Globalization;
using DragonSlime.Composition;
using DragonSlime.Projection;
using Metatron.Projections;
using Metatron.Sqlite;

namespace DragonSlime.Cli;

/*
  `inspect <db> <sequence>` — the time-travel demo, distilled to one call:

        new Replayer(store).RebuildEphemeral(() => new GameProjection(), sequence)

  It rebuilds the exact game state as of any past sequence number and prints it. No live state is kept; the
  answer is recomputed from the log every time, identical on every run. This is the same primitive `play`
  uses for its death recap and `replay` uses for scrubbing.
*/
internal static class InspectCommand
{
    internal static int Run(CommandLine cmd)
    {
        if (cmd.Positionals.Count < 2)
            throw new UsageException("inspect needs: inspect <db> <sequence>");

        var dbPath = cmd.Positionals[0];
        if (!long.TryParse(cmd.Positionals[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sequence) || sequence < 0)
            throw new UsageException(string.Create(CultureInfo.InvariantCulture, $"sequence must be a non-negative integer (got '{cmd.Positionals[1]}')."));

        if (!File.Exists(dbPath))
        {
            Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"No database at '{dbPath}'."));
            return ExitCodes.Failure;
        }

        using var store = StoreComposition.Open(dbPath, new SystemClock(), new GuidIdGenerator());
        var last = store.LastSequence;
        if (sequence > last)
            throw new UsageException(string.Create(CultureInfo.InvariantCulture, $"sequence {sequence} is past the end of the log (it has {last} events)."));

        // Time-travel: fold sequences 1..sequence into a throwaway projection and read off the state.
        var state = new Replayer(store).RebuildEphemeral(() => new GameProjection(), sequence);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"State as of sequence {sequence} (of {last}):"));
        Console.WriteLine("  " + state.StateSnapshot());
        return ExitCodes.Ok;
    }
}
