namespace Metatron.Tests.Fakes;

/// <summary>
/// A process environment variable under a name no other test uses, set until the scope is disposed. The environment is
/// shared by every test in the process and xUnit runs test classes in parallel, so a fixed name would let one test read
/// or clear the value another test set.
/// </summary>
internal sealed class UniqueEnvironmentVariable : IDisposable
{
    public UniqueEnvironmentVariable(string value)
    {
        Name = $"METATRON_TEST_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(Name, value);
    }

    /// <summary>The variable's name, to pass to an option such as <c>--chain-key-env</c>.</summary>
    public string Name { get; }

    public void Dispose() => Environment.SetEnvironmentVariable(Name, null);
}
