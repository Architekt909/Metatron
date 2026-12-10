using Metatron.Serialization;

namespace Metatron.Samples.UnknownKind;

// A consumer event type. Metatron owns no concrete event types except RawUnknownEvent; consumers define
// theirs as records implementing IEvent and register them under a stable `kind`. Value equality (free on a
// record) is what lets the round-trip assertion compare by content.
internal sealed record GreetingAdded(string Text, int Volume) : IEvent;
