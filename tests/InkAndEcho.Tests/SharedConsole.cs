namespace InkAndEcho.Tests;

/*
  The console collection (the rule is on ConsoleCapture) and the books its tests read.

  The tests in this collection run one at a time, so anything slow inside them lengthens the one serialized chain the
  whole suite waits on. Recording a book is slow and touches no Console stream, so every book the collection reads is
  prepared HERE, all at once, before its first test runs: the chain then waits on the slowest single recording rather
  than on every recording in turn.
*/
[CollectionDefinition(Name)]
public sealed class SharedConsole : ICollectionFixture<ConsoleBooks>
{
    internal const string Name = "console";
}

// Every book shelf the console collection's classes read, prepared together.
public sealed class ConsoleBooks : IAsyncLifetime, IDisposable
{
    internal RecordedBook Recorded { get; } = new();

    internal InspectBooks Inspect { get; } = new();

    internal BootLineBooks BootLine { get; } = new();

    internal ScriptBooks Script { get; } = new();

    internal RiteWarningBooks RiteWarning { get; } = new();

    internal VaultRestoreBooks VaultRestore { get; } = new();

    private IEnumerable<Bookshelf> Shelves => [Recorded, Inspect, BootLine, Script, RiteWarning, VaultRestore];

    public Task InitializeAsync() => Task.WhenAll(Shelves.Select(shelf => shelf.InitializeAsync()));

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        foreach (var shelf in Shelves)
            shelf.Dispose();
    }
}
