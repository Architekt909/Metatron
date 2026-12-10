using System.Globalization;

namespace InkAndEcho.Engine;

// The stream-id vocabulary. Streams are the unit of shredding, so their names are load-bearing: a chapter's
// player actions and its objects all live under "chNN…", which is exactly what a shred targets. `run` and
// `echo` are never shredded (you cannot erase the spine, or the Echo).
internal static class Streams
{
    internal const string Run = "run";
    internal const string Echo = "echo";

    // The object-stream suffixes: "door.<id>", "plate.<id>", "gate.<id>". They are part of every stored object
    // stream id and of the Echo's record of an interaction, so they are spelled here and nowhere else.
    internal const string DoorPrefix = "door.";
    internal const string PlatePrefix = "plate.";
    internal const string GatePrefix = "gate.";

    // A chapter's own action stream: ch01, ch02, … (zero-padded so ids sort and read cleanly).
    internal static string Chapter(int chapter) => "ch" + chapter.ToString("00", CultureInfo.InvariantCulture);

    // An object stream inside a chapter: ch01.door.main, ch01.plate.1, ch01.gate.1.
    internal static string Object(int chapter, string suffix) => Chapter(chapter) + "." + suffix;

    internal static string DoorSuffix(string id) => DoorPrefix + id;

    internal static string PlateSuffix(string id) => PlatePrefix + id;

    internal static string GateSuffix(string id) => GatePrefix + id;
}
