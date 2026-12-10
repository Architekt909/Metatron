namespace Metatron.Samples.TransactionalCheckpoint;

// The apply's deliberate failure in run #2. It has its own type so the sample's catch cannot mistake a genuine
// pump failure for the simulated crash.
internal sealed class SimulatedCrashException : Exception
{
    public SimulatedCrashException()
        : base("simulated crash mid-page")
    {
    }

    public SimulatedCrashException(string message)
        : base(message)
    {
    }

    public SimulatedCrashException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
