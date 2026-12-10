using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Metatron.Tool;

// `metatron inspect`: lists events for a human reader.
internal static class InspectVerb
{
    // How many events `inspect` shows when --limit is not given; the usage text quotes this value.
    public const int DefaultLimit = 50;

    // The widest payload `inspect` prints on one line; a longer payload is cut and ends in the marker below.
    private const int PayloadPreviewChars = 80;
    private const string TruncationMarker = "...";

    public static int Run(SqliteConnection connection, CliOptions options, TextWriter stdout)
    {
        // --last counts back from the newest event, so option parsing refuses it beside --from or --limit; --stream
        // narrows either listing.
        var streamId = options.TryGet("stream", out var stream) ? stream : null;
        var events = options.Has("last")
            ? EventReader.ReadLatest(connection, options.GetLong("last", defaultValue: 1, min: 1), streamId)
            : EventReader.Read(
                connection,
                afterSequence: options.GetLong("from", defaultValue: 0, min: 0),
                limit: options.GetLong("limit", defaultValue: DefaultLimit, min: 1),
                streamId: streamId);

        foreach (var @event in events)
        {
            var payload = @event.Payload.Length > PayloadPreviewChars
                ? @event.Payload[..(PayloadPreviewChars - TruncationMarker.Length)] + TruncationMarker
                : @event.Payload;
            var correlation = @event.CorrelationId is null ? "" : $"  corr={@event.CorrelationId}";
            // Human-facing display: render the timestamp in the operator's local time zone and culture
            // (e.g. 6/14/2026 5:35:55 PM -04:00) so it reads at a glance. The machine-readable ISO form
            // is preserved by `export` (NDJSON), which must stay round-trippable; this is the eyeball view.
            var occurredLocal = @event.OccurredAt.ToLocalTime();
            stdout.WriteLine(string.Create(
                CultureInfo.CurrentCulture,
                $"#{@event.Sequence}  {occurredLocal:G} {occurredLocal:zzz}  [{@event.StreamId}]  "
                + $"{@event.Kind} v{@event.SchemaVersion}{correlation}  {payload.ReplaceLineEndings(" ")}"));
        }

        // An empty listing of a named stream has two causes an operator must tell apart: a stream with nothing past
        // --from, and a stream the log has never held, most often a mistyped name.
        if (events.Count == 0 && streamId is not null && !EventReader.StreamExists(connection, streamId))
            stdout.WriteLine($"stream '{streamId}' has no events in this log (there is no stream by that name).");

        stdout.WriteLine(string.Create(CultureInfo.CurrentCulture, $"{events.Count} event(s) shown."));
        return ExitCode.Ok;
    }
}
