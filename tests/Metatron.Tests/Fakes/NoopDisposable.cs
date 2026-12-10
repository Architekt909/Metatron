namespace Metatron.Tests.Fakes;

/// <summary>
/// A shared no-op <see cref="IDisposable"/> for test <c>IEventNotifier</c> fakes whose
/// <c>Subscribe</c> (Metatron ADR-0068) is part of the port surface but never exercised by the test —
/// those fakes only assert <c>NotifyAppended</c> behavior, so a subscription that delivers nothing and
/// disposes to nothing is the correct minimal stand-in.
/// </summary>
internal sealed class NoopDisposable : IDisposable
{
    public static readonly NoopDisposable Instance = new();

    public void Dispose()
    {
        // Nothing to release — these fakes never deliver to a subscriber.
    }
}
