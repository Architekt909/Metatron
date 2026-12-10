using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Metatron.Tool;

// `metatron stats`: storage size, event counts, and per-stream stored payload bytes.
internal static class StatsVerb
{
    public static int Run(SqliteConnection connection, TextWriter stdout)
    {
        var (count, lowest, highest) = EventReader.Counts(connection);
        // The database's page footprint, page_count × page_size: both PRAGMAs return one integer, and their product
        // counts every page, free or used. It excludes the WAL, and pages still in the WAL can make it differ from
        // the size of the file on disk.
        var pageCount = EventReader.ScalarLong(connection, "PRAGMA page_count;");
        var pageSize = EventReader.ScalarLong(connection, "PRAGMA page_size;");

        stdout.WriteLine(string.Create(CultureInfo.InvariantCulture, $"database bytes : {pageCount * pageSize:N0}"));
        stdout.WriteLine(string.Create(CultureInfo.InvariantCulture, $"events         : {count:N0}"));
        stdout.WriteLine(string.Create(CultureInfo.InvariantCulture, $"sequence range : {lowest}..{highest}"));
        stdout.WriteLine("streams (stored payload bytes, after the codec where one shrank them):");
        foreach (var (streamId, streamCount, payloadBytes) in EventReader.StreamSizes(connection))
            stdout.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {streamId}: {streamCount:N0} event(s), {payloadBytes:N0} bytes"));
        return ExitCode.Ok;
    }
}
