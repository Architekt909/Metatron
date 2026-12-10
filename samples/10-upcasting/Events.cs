using Metatron.Serialization;

namespace Metatron.Samples.Upcasting;

#region scenario-shapes
// The historical shape, stored under "note.added.v1" before the schema grew an Author. Published kinds are
// forever, so v1 payloads still exist in old logs and must keep reading (ADR-0001/0010).
internal sealed record NoteAddedV1(string Text) : IEvent;

// The current shape, stored under the new kind "note.added.v2". Reads of either kind ultimately produce this:
// v1 through the registered upcaster, v2 directly.
internal sealed record NoteAddedV2(string Text, string Author) : IEvent;
#endregion
