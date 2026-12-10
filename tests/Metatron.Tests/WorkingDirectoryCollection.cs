namespace Metatron.Tests;

/// <summary>
/// Runs the test classes that set the process's working directory alone, with no other test in flight. The working
/// directory is one value for the whole process, and other classes resolve relative paths against it, so a class that
/// sets it for a fact joins this collection.
/// </summary>
[CollectionDefinition("WorkingDirectory", DisableParallelization = true)]
public sealed class WorkingDirectorySerialization; // name is irrelevant to xUnit; the "WorkingDirectory" string is the key
